using System.Text.Json;
using System.Text.Json.Serialization;

namespace EdTouchPanel;

/// <summary>
/// Answers "which planets in my current system are worth DSS-mapping, and
/// have I mapped them yet" - the same job a separate tool like Elite
/// Observatory does, done from the same journal we're already tailing for
/// nav/scan-target state (see JournalReader).
///
/// "Worth mapping" is deliberately a plain, fixed rule rather than a credit-
/// value estimate: a body is flagged the moment its class/terraform state is
/// first revealed (an "AutoScan" Scan event from the FSS discovery scan
/// already carries this - you don't need to fly there or use the DSS just to
/// find out a body qualifies) if it's terraformable, or if it's one of the
/// three body types that are always high-value regardless of terraforming
/// (Earth-like, water, or ammonia world). "Mapped" is a separate, later
/// signal - SAAScanComplete, which fires exactly when you finish a DSS
/// surface scan of a body, whichever method you used (probes or the
/// composition scanner).
///
/// Unlike everything else this app tracks, this needs to survive BETWEEN
/// sessions, not just within one - explored systems from a previous play
/// session should still show their bodies next time you fly through, not
/// look freshly unscanned. So this keeps its own small on-disk cache
/// (systems -> worth-mapping bodies -> mapped y/n), loaded once at startup
/// and written on every change, entirely separate from config.json. It's
/// cleared only by an explicit reset (see ResetCache) - the intended
/// workflow is: explore for a while (across as many play sessions as you
/// like), sell the exploration data at a station, hit Reset so the list
/// starts clean for the next trip.
/// </summary>
public sealed class BodyIntelTracker
{
    private static readonly HashSet<string> HighValueClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Earthlike body", "Water world", "Ammonia world",
    };

    private static readonly Dictionary<string, string> FriendlyClassName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Earthlike body"] = "Earth-like world",
        ["Water world"] = "Water world",
        ["Ammonia world"] = "Ammonia world",
    };

    private readonly string _cachePath;
    private readonly ILogger<BodyIntelTracker>? _log;
    private readonly object _lock = new();

    // system name -> body name -> what we know about it. Only ever holds
    // bodies that qualified as worth-mapping at some point - anything that
    // doesn't qualify is never added at all, so "is this body in the cache"
    // and "is this body worth mapping" are the same question.
    private Dictionary<string, Dictionary<string, CachedBody>> _systems = new();
    private string? _currentSystem;
    private bool _changed;

    public BodyIntelTracker(string cachePath, ILogger<BodyIntelTracker>? log = null)
    {
        _cachePath = cachePath;
        _log = log;
        Load();
    }

    /// <summary>Current system per the last Location/FSDJump event seen -
    /// null until the first one arrives (e.g. journal tailing only just
    /// started, or the game isn't running yet).</summary>
    public string? CurrentSystem { get { lock (_lock) return _currentSystem; } }

    /// <summary>Worth-mapping bodies for the CURRENT system only, sorted
    /// alphabetically by their short display name (system-name prefix
    /// stripped) - literal alphabetical order, not natural/numeric, so
    /// "10 a" sorts before "2 a", matching what was actually asked for:
    /// easy to scan by eye for the one you're looking for, not sorted by
    /// orbital distance.</summary>
    public IReadOnlyList<BodyRecord> CurrentSystemBodies()
    {
        lock (_lock)
        {
            if (_currentSystem is null || !_systems.TryGetValue(_currentSystem, out var bodies))
                return Array.Empty<BodyRecord>();

            return bodies
                .Select(kv => new BodyRecord
                {
                    Name = ShortenBodyName(kv.Key, _currentSystem),
                    Reason = kv.Value.Reason,
                    Mapped = kv.Value.Mapped,
                })
                .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Same "diff" convention as JournalReader.Poll()/NavRouteReader.Poll()
    /// - returns true (and clears the flag) at most once per actual change,
    /// so JournalPollService's existing 800ms loop can check this right
    /// after journal.Poll() (which is what actually invoked HandleEvent,
    /// synchronously, for anything new this tick) instead of running a
    /// second poll loop of its own.</summary>
    public bool TakeChanged()
    {
        lock (_lock)
        {
            if (!_changed) return false;
            _changed = false;
            return true;
        }
    }

    /// <summary>Called for every journal line JournalReader parses,
    /// regardless of whether JournalReader itself recognizes it - see
    /// JournalReader's onEvent hook. Ignores anything that isn't one of the
    /// three events this class cares about.</summary>
    public void HandleEvent(JsonElement root)
    {
        if (!root.TryGetProperty("event", out var evEl)) return;

        switch (evEl.GetString())
        {
            case "Location":
            case "FSDJump":
                if (root.TryGetProperty("StarSystem", out var sysEl) && sysEl.ValueKind == JsonValueKind.String)
                {
                    var newSystem = sysEl.GetString();
                    lock (_lock)
                    {
                        // This is the fix for the panel showing a stale
                        // system's bodies (title AND list) after a jump
                        // until the next Scan/SAAScanComplete happened to
                        // fire a broadcast of its own: entering a system
                        // IS a change CurrentSystemBodies() cares about,
                        // even when nothing has been scanned there yet (in
                        // which case the correct "new" answer is an empty
                        // list, not whatever the previous system's list
                        // happened to be) - so this has to flip _changed
                        // itself, not just wait for a body event to do it.
                        if (newSystem != _currentSystem)
                        {
                            _currentSystem = newSystem;
                            _changed = true;
                        }
                    }
                }
                break;

            case "Scan":
                HandleScan(root);
                break;

            case "SAAScanComplete":
                HandleMapped(root);
                break;
        }
    }

    /// <summary>A Scan event fires for every body - not just planets (stars
    /// and belt clusters get one too) - and can fire more than once for the
    /// same body (an automatic FSS "AutoScan" first, then a closer
    /// "Detailed" one later); either shape carries the same PlanetClass/
    /// TerraformState fields once it's a planet, so ScanType is never
    /// checked here, only "does this have a PlanetClass at all" (stars have
    /// StarType instead, belt clusters have neither).</summary>
    private void HandleScan(JsonElement root)
    {
        if (!root.TryGetProperty("PlanetClass", out var pcEl) || pcEl.ValueKind != JsonValueKind.String) return;
        var planetClass = pcEl.GetString()!;
        var terraformState = root.TryGetProperty("TerraformState", out var tfEl) && tfEl.ValueKind == JsonValueKind.String
            ? tfEl.GetString() : null;

        var (worth, reason) = EvaluateWorth(planetClass, terraformState);
        if (!worth) return;

        if (!root.TryGetProperty("BodyName", out var bnEl) || bnEl.ValueKind != JsonValueKind.String) return;
        var bodyName = bnEl.GetString()!;

        // Scan events carry their own StarSystem - more authoritative for
        // THIS specific body than whatever we last tracked from
        // Location/FSDJump, so prefer it when present.
        string? system = root.TryGetProperty("StarSystem", out var starSysEl) && starSysEl.ValueKind == JsonValueKind.String
            ? starSysEl.GetString()
            : CurrentSystem;
        if (string.IsNullOrEmpty(system)) return;

        lock (_lock)
        {
            if (!_systems.TryGetValue(system, out var bodies))
                _systems[system] = bodies = new Dictionary<string, CachedBody>();

            // Re-scanning an already-known body updates its reason (in case
            // an earlier partial scan under-reported it - shouldn't really
            // happen, but cheap to keep correct) without disturbing whatever
            // Mapped already says.
            if (bodies.TryGetValue(bodyName, out var existing)) existing.Reason = reason;
            else bodies[bodyName] = new CachedBody { Reason = reason, Mapped = false };

            _changed = true;
        }
        Save();
    }

    private void HandleMapped(JsonElement root)
    {
        if (!root.TryGetProperty("BodyName", out var bnEl) || bnEl.ValueKind != JsonValueKind.String) return;
        var bodyName = bnEl.GetString()!;
        var system = CurrentSystem;
        if (string.IsNullOrEmpty(system)) return;

        lock (_lock)
        {
            // A body that was never flagged worth-mapping isn't tracked at
            // all - most bodies you DSS-map are perfectly ordinary ones this
            // list was never going to show, and that's fine, there's
            // nothing to update.
            if (!_systems.TryGetValue(system, out var bodies) || !bodies.TryGetValue(bodyName, out var existing)) return;
            if (existing.Mapped) return; // already known - avoid a pointless disk write
            existing.Mapped = true;
            _changed = true;
        }
        Save();
    }

    private static (bool worth, string reason) EvaluateWorth(string planetClass, string? terraformState)
    {
        var highValue = HighValueClasses.Contains(planetClass);
        var terraformable = !string.IsNullOrEmpty(terraformState);

        if (highValue && terraformable) return (true, $"Terraformable {FriendlyClassName[planetClass]}");
        if (highValue) return (true, FriendlyClassName[planetClass]);
        if (terraformable) return (true, "Terraformable");
        return (false, "");
    }

    /// <summary>Bodies are logged with their full name, e.g. "Wredguia YZ-A
    /// c1-2 4 a" - the system name is almost always a prefix of it, and
    /// showing it again on every row of a panel titled with that same
    /// system name is pure noise, so it's stripped for display. Falls back
    /// to the full name on the rare body whose name doesn't follow that
    /// pattern (a hand-named body from an earlier first-discovery tag,
    /// mainly) rather than mangling it.</summary>
    private static string ShortenBodyName(string bodyName, string? system)
    {
        if (!string.IsNullOrEmpty(system) && bodyName.StartsWith(system + " ", StringComparison.OrdinalIgnoreCase))
            return bodyName[(system.Length + 1)..];
        return bodyName;
    }

    /// <summary>Wipes every system's cache - the deliberate, commander-
    /// triggered reset (see the "Reset" button on the panel widget), not
    /// something that ever happens automatically. Meant to line up with
    /// selling exploration data at a station: everything you'd banked is
    /// cashed in at once, so the list starting over from empty at the same
    /// moment matches what actually just happened in the game.</summary>
    public void ResetCache()
    {
        lock (_lock)
        {
            _systems.Clear();
            _changed = true;
        }
        Save();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var file = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_cachePath),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (file?.Systems is not null) _systems = file.Systems;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _log?.LogWarning(ex, "Couldn't read {Path} - starting with an empty body-intel cache.", _cachePath);
        }
    }

    private void Save()
    {
        try
        {
            lock (_lock)
            {
                var file = new CacheFile { Systems = _systems };
                File.WriteAllText(_cachePath, JsonSerializer.Serialize(file, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    WriteIndented = true,
                }));
            }
        }
        catch (IOException ex)
        {
            _log?.LogWarning(ex, "Couldn't save {Path} - this system's body intel won't survive a restart.", _cachePath);
        }
    }

    private sealed class CacheFile
    {
        [JsonPropertyName("systems")]
        public Dictionary<string, Dictionary<string, CachedBody>> Systems { get; set; } = new();
    }

    private sealed class CachedBody
    {
        [JsonPropertyName("reason")]
        public string Reason { get; set; } = "";

        [JsonPropertyName("mapped")]
        public bool Mapped { get; set; }
    }
}

/// <summary>One row for the body_list panel - see BodyIntelTracker.CurrentSystemBodies.</summary>
public sealed class BodyRecord
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [JsonPropertyName("mapped")]
    public bool Mapped { get; set; }
}
