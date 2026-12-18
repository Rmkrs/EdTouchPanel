using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using EdTouchPanel.Models;

namespace EdTouchPanel;

/// <summary>
/// Read-only sanity check against Elite Dangerous's own Custom.X.Y.binds
/// file. This NEVER writes to that file - it only tells you, for each
/// configured control, whether ED currently has *something* bound to the
/// same vJoy button/axis your panel is configured to press, so you can
/// catch "forgot to bind this one" or "bound two panel buttons to the same
/// vJoy button" mistakes before they bite you in-game.
///
/// It deliberately does NOT try to auto-derive vjoy_button/vjoy_axis from
/// this file - the numbers are, and have to remain, decided up front in
/// config.json (see the "Edit Layout" feature). Trying to go the other way
/// runs into a chicken-and-egg problem: to bind something in ED you press
/// whatever our panel sends *while ED is capturing it*, so the number has
/// to already be fixed at that moment - it can't be discovered afterwards
/// from a file that doesn't have that entry yet.
/// </summary>
public sealed class EdBindingsChecker
{
    private readonly string? _configuredPath;
    private readonly ILogger<EdBindingsChecker> _log;

    public EdBindingsChecker(AppConfig config, ILogger<EdBindingsChecker> log)
    {
        _configuredPath = config.EdBindingsPath;
        _log = log;
    }

    public static string FindDefaultBindingsFolder()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Frontier Developments", "Elite Dangerous", "Options", "Bindings");
    }

    public BindingsCheckResult Check(IEnumerable<ControlDef> controls)
    {
        var folder = _configuredPath ?? FindDefaultBindingsFolder();

        if (!Directory.Exists(folder))
        {
            return new BindingsCheckResult
            {
                FolderFound = false,
                Folder = folder,
                Results = [],
            };
        }

        FileInfo? active;
        try
        {
            active = new DirectoryInfo(folder)
                .GetFiles("Custom.*.binds")
                .Where(f => !f.Name.EndsWith(".backup", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not list bindings folder {Folder}", folder);
            return new BindingsCheckResult { FolderFound = true, Folder = folder, Results = [] };
        }

        if (active is null)
        {
            return new BindingsCheckResult
            {
                FolderFound = true,
                Folder = folder,
                Results = [],
                Note = "No Custom.*.binds file found in that folder yet.",
            };
        }

        // Most-recently-written Custom.*.binds file is treated as "active" -
        // ED rewrites the file every time you save a change in the controls
        // screen, so this is a reasonable stand-in for "whichever preset
        // you're actually using right now" without needing to track ED's
        // own preset-selection state separately.
        Dictionary<string, List<string>> vjoyKeyToActions;
        try
        {
            vjoyKeyToActions = ParseVjoyBindings(active.FullName);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            // ED can be mid-write when we happen to read; this is transient,
            // not a real error - just say so and let the user hit refresh.
            return new BindingsCheckResult
            {
                FolderFound = true,
                Folder = folder,
                ActiveFile = active.Name,
                Results = [],
                Note = "Bindings file was busy (ED may have been saving it) - try again in a moment.",
            };
        }

        var results = new List<ControlBindingStatus>();
        foreach (var control in controls)
        {
            if (control.VjoyButton is int btn)
            {
                results.Add(BuildStatus(control, $"Joy_{btn}", vjoyKeyToActions, axisGuessed: false));
            }
            else if (control.VjoyAxis is string axis)
            {
                var (key, guessed) = AxisKeyFor(axis);
                results.Add(BuildStatus(control, key, vjoyKeyToActions, axisGuessed: guessed));
            }
        }

        return new BindingsCheckResult
        {
            FolderFound = true,
            Folder = folder,
            ActiveFile = active.Name,
            Results = results,
        };
    }

    private static ControlBindingStatus BuildStatus(
        ControlDef control, string vjoyKey, Dictionary<string, List<string>> vjoyKeyToActions, bool axisGuessed)
    {
        var status = new ControlBindingStatus
        {
            Id = control.Id,
            Label = control.Label,
            VjoyTarget = vjoyKey,
            AxisKeyGuessed = axisGuessed,
        };

        if (vjoyKeyToActions.TryGetValue(vjoyKey, out var actions) && actions.Count > 0)
        {
            status.Found = true;
            status.RawAction = actions[0];
            status.FriendlyAction = Humanize(actions[0]);
            status.Conflict = actions.Count > 1;
            if (status.Conflict)
                status.ConflictActions = actions.Skip(1).Select(Humanize).ToList();
        }

        return status;
    }

    /// <summary>Walks every top-level action element and records which vJoy
    /// key (if any) is bound to it via Primary/Secondary (buttons) or
    /// Binding (axes).</summary>
    private static Dictionary<string, List<string>> ParseVjoyBindings(string path)
    {
        var doc = XDocument.Load(path);
        var map = new Dictionary<string, List<string>>();

        var root = doc.Root;
        if (root is null) return map;

        foreach (var action in root.Elements())
        {
            var actionName = action.Name.LocalName;
            foreach (var slot in action.Elements())
            {
                if (slot.Name.LocalName is not ("Primary" or "Secondary" or "Binding")) continue;

                var device = (string?)slot.Attribute("Device");
                var key = (string?)slot.Attribute("Key");
                if (string.IsNullOrEmpty(key)) continue;
                if (!string.Equals(device, "vJoy", StringComparison.OrdinalIgnoreCase)) continue;

                if (!map.TryGetValue(key, out var list))
                    map[key] = list = [];
                list.Add(actionName);
            }
        }

        return map;
    }

    /// <summary>Buttons are confirmed as "Joy_<N>" (seen directly in a real
    /// bindings file). Axis key names are only confirmed for X/Y/Z/RX/RY/RZ
    /// (also seen directly - ED uses "Joy_XAxis" etc. for the physical
    /// stick's own axes, and there's no reason vJoy would differ). SL0/SL1
    /// are a best-effort guess at DirectInput's "slider" axes - flagged as
    /// such rather than asserted, per "if we don't know, we accept we don't
    /// know".</summary>
    private static (string key, bool guessed) AxisKeyFor(string axisName) => axisName.ToUpperInvariant() switch
    {
        "X" => ("Joy_XAxis", false),
        "Y" => ("Joy_YAxis", false),
        "Z" => ("Joy_ZAxis", false),
        "RX" => ("Joy_RXAxis", false),
        "RY" => ("Joy_RYAxis", false),
        "RZ" => ("Joy_RZAxis", false),
        "SL0" => ("Joy_UAxis", true),
        "SL1" => ("Joy_VAxis", true),
        _ => ($"Joy_{axisName}Axis", true),
    };

    private static readonly Regex HumanizeSplit = new("(?<!^)([A-Z])", RegexOptions.Compiled);

    /// <summary>Best-effort "ToggleCargoScoop" -> "Toggle Cargo Scoop". Purely
    /// cosmetic - if it looks a bit off for some action, that's fine, the
    /// raw name is shown alongside it too.</summary>
    private static string Humanize(string pascalCaseName) => HumanizeSplit.Replace(pascalCaseName, " $1").Trim();
}

public sealed class BindingsCheckResult
{
    [JsonPropertyName("folder_found")] public bool FolderFound { get; set; }
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("active_file")] public string? ActiveFile { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("results")] public List<ControlBindingStatus> Results { get; set; } = [];
}

public sealed class ControlBindingStatus
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("vjoy_target")] public string VjoyTarget { get; set; } = "";
    [JsonPropertyName("axis_key_guessed")] public bool AxisKeyGuessed { get; set; }
    [JsonPropertyName("found")] public bool Found { get; set; }
    [JsonPropertyName("raw_action")] public string? RawAction { get; set; }
    [JsonPropertyName("friendly_action")] public string? FriendlyAction { get; set; }
    [JsonPropertyName("conflict")] public bool Conflict { get; set; }
    [JsonPropertyName("conflict_actions")] public List<string>? ConflictActions { get; set; }
}
