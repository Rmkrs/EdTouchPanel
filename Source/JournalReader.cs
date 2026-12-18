using System.Text.Json;

namespace EdTouchPanel;

/// <summary>
/// Tails Elite Dangerous's Journal.&lt;timestamp&gt;.log file (newline-delimited
/// JSON events, written to the same folder as Status.json) and turns the
/// handful of events we care about into the same kind of plain named-value
/// dictionary StatusReader produces, so PanelHub can broadcast them the
/// same way.
///
/// Unlike Status.json (a snapshot, rewritten in place), the journal is an
/// ever-growing log - a full session can run to tens of thousands of
/// lines. On startup (and whenever a newer Journal.*.log shows up, i.e. a
/// new game session) we scan that whole file once - fast, since it's just
/// one JSON object per line and we skip everything we don't recognize -
/// to recover "where am I right now" state (current position, current nav
/// target, current scan target), then only read newly appended bytes on
/// every poll after that.
///
/// Reference: https://elite-journal.readthedocs.io/en/latest/
/// </summary>
public sealed class JournalReader
{
    private readonly string _folder;
    private readonly ILogger<JournalReader>? _log;
    private readonly Action<JsonElement>? _onEvent;

    private string? _currentFile;
    private long _position;
    private bool _warnedMissing;

    private readonly Dictionary<string, object?> _state = new();

    /// <param name="onEvent">Optional hook invoked for EVERY journal line
    /// this reader successfully parses, regardless of whether ProcessEvent
    /// below recognizes it - lets a second, unrelated consumer (see
    /// BodyIntelTracker) watch its own events off the same tailed file
    /// without duplicating the file-rotation/seek-position tracking this
    /// class already does. Called synchronously, inside the same scope the
    /// parsed JsonDocument is disposed at the end of - don't hold onto the
    /// JsonElement past the call.</param>
    public JournalReader(string folder, ILogger<JournalReader>? log = null, Action<JsonElement>? onEvent = null)
    {
        _folder = folder;
        _log = log;
        _onEvent = onEvent;
    }

    /// <summary>Current ship position ([x,y,z] light-years) per the last
    /// Location/FSDJump event seen, or null if we haven't seen one yet this
    /// run (e.g. journal tailing only just started mid-session). Used by
    /// JournalPollService to compute distance-to-destination alongside
    /// NavRouteReader's waypoint position - not broadcast on its own.</summary>
    public double[]? StarPos { get; private set; }

    /// <summary>Everything known so far (nav_*/scan_* fields), regardless
    /// of whether it changed on the most recent Poll() - mirrors
    /// StatusReader.LastState. Needed so a tablet that connects AFTER the
    /// journal's one-time startup scan already happened (the normal case -
    /// that scan runs once, right at server startup) still gets the
    /// already-known values immediately, the same way a fresh connection
    /// already gets the last-known Status.json state rather than waiting
    /// for the next change.</summary>
    public IReadOnlyDictionary<string, object?> LastState => _state;

    /// <summary>Returns the fields that changed since the last call, or
    /// null if nothing changed - same "diff" convention as
    /// StatusReader.ReadOnce(). A value of null in the returned dictionary
    /// is meaningful (e.g. "no nav target any more"), not "missing".</summary>
    public Dictionary<string, object?>? Poll()
    {
        FileInfo? latest;
        try
        {
            latest = new DirectoryInfo(_folder)
                .GetFiles("Journal.*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (DirectoryNotFoundException)
        {
            if (!_warnedMissing)
            {
                _log?.LogWarning("Elite Dangerous save folder not found at {Folder} yet - will keep " +
                                  "checking. This is normal if the game isn't running.", _folder);
                _warnedMissing = true;
            }
            return null;
        }
        catch (IOException) { return null; }

        if (latest is null) return null;

        var changed = new Dictionary<string, object?>();

        if (latest.FullName != _currentFile)
        {
            // New (or first) session: scan this file from the start so we
            // recover current position/target/scan state, then remember
            // where we left off for next time.
            _currentFile = latest.FullName;
            _position = 0;
            ReadNewLines(changed);
        }
        else if (latest.Length > _position)
        {
            ReadNewLines(changed);
        }

        return changed.Count > 0 ? changed : null;
    }

    private void ReadNewLines(Dictionary<string, object?> changed)
    {
        string text;
        try
        {
            using var stream = new FileStream(_currentFile!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (_position > stream.Length) _position = 0; // file replaced under us - start over rather than seek past EOF
            stream.Seek(_position, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
            _position = stream.Position;
        }
        catch (IOException)
        {
            return; // ED can be mid-write; just try again next poll
        }

        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
            {
                _onEvent?.Invoke(doc.RootElement);
                ProcessEvent(doc.RootElement, changed);
            }
        }
    }

    private void ProcessEvent(JsonElement root, Dictionary<string, object?> changed)
    {
        if (!root.TryGetProperty("event", out var evEl)) return;

        switch (evEl.GetString())
        {
            // Both fire whenever we arrive somewhere with a known position -
            // Location on game load/respawn/carrier jump, FSDJump on every
            // hyperspace jump. Either way, this is our best fix on "where
            // the ship physically is right now" for the distance calc.
            case "Location":
            case "FSDJump":
                if (root.TryGetProperty("StarSystem", out var sysEl))
                    Set(changed, "nav_current_system", sysEl.GetString());
                if (root.TryGetProperty("StarPos", out var posEl) && posEl.ValueKind == JsonValueKind.Array)
                    StarPos = posEl.EnumerateArray().Select(e => e.GetDouble()).ToArray();
                break;

            // Fires when you target a system on a plotted route (or the
            // very next hop) - RemainingJumpsInRoute is a real, exact count
            // straight from the game, not something we compute ourselves.
            case "FSDTarget":
                Set(changed, "nav_target_system", root.TryGetProperty("Name", out var nEl) ? nEl.GetString() : null);
                Set(changed, "nav_jumps_remaining",
                    root.TryGetProperty("RemainingJumpsInRoute", out var rEl) ? rEl.GetInt32() : (int?)null);
                break;

            case "NavRouteClear":
                Set(changed, "nav_target_system", null);
                Set(changed, "nav_jumps_remaining", null);
                break;

            // Combat/scanner target - fields are revealed progressively as
            // your scanner completes each stage (see EliteJournal docs),
            // so only the ones present this event get updated; losing lock
            // (TargetLocked: false) clears everything back to unknown.
            case "ShipTargeted":
                var locked = root.TryGetProperty("TargetLocked", out var lEl) && lEl.GetBoolean();
                Set(changed, "scan_target_locked", locked);
                if (!locked)
                {
                    Set(changed, "scan_ship", null);
                    Set(changed, "scan_pilot_name", null);
                    Set(changed, "scan_pilot_rank", null);
                    Set(changed, "scan_shield_pct", null);
                    Set(changed, "scan_hull_pct", null);
                    Set(changed, "scan_faction", null);
                    Set(changed, "scan_legal_status", null);
                    Set(changed, "scan_bounty", null);
                    break;
                }
                Set(changed, "scan_ship", GetStr(root, "Ship_Localised") ?? GetStr(root, "Ship"));
                Set(changed, "scan_pilot_name", GetStr(root, "PilotName_Localised") ?? GetStr(root, "PilotName"));
                Set(changed, "scan_pilot_rank", GetStr(root, "PilotRank"));
                Set(changed, "scan_shield_pct", GetDouble(root, "ShieldHealth"));
                Set(changed, "scan_hull_pct", GetDouble(root, "HullHealth"));
                Set(changed, "scan_faction", GetStr(root, "Faction"));
                Set(changed, "scan_legal_status", GetStr(root, "LegalStatus"));
                Set(changed, "scan_bounty", GetLong(root, "Bounty"));
                break;
        }
    }

    private void Set(Dictionary<string, object?> changed, string key, object? value)
    {
        if (_state.TryGetValue(key, out var existing) && Equals(existing, value)) return;
        _state[key] = value;
        changed[key] = value;
    }

    private static string? GetStr(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    private static double? GetDouble(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;
    private static long? GetLong(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt64() : null;
}
