using System.Text.Json;

namespace EdTouchPanel;

/// <summary>
/// Reads Elite Dangerous's Status.json and turns its Flags/Flags2/GuiFocus
/// bitfields (plus its other plain fields) into a flat dictionary of named
/// values that config.json's "feedback"/"data_field"/state-condition keys
/// refer to.
///
/// Reference (cross-checked against two independent mirrors of the same
/// community-maintained spec):
///   https://elite-journal.readthedocs.io/en/latest/Status%20File.html
///   https://doc.elitedangereuse.fr/Status%20File/
///
/// This decodes every bit/field either source documents. Two Flags2 bits
/// (20 "Supercruise Overdrive", 21 "Supercruise Assist") appear on only one
/// of the two mirrors - they're read defensively here (SUPERCRUISE_OVERDRIVE/
/// SUPERCRUISE_ASSIST below) since reading a bit that turns out to always be
/// 0 costs nothing, but treat them as unconfirmed until seen live.
///
/// Status.json gets rewritten by the game (frequently, and on every
/// relevant change) while you're in-game. It does NOT contain a literal
/// throttle percentage - see the README for why that's fine in this
/// architecture (we already know the throttle value because we're the
/// one setting it). It also does NOT contain any continuous distance-to-
/// target/ETA figure - see the README's "About distance/ETA to a planet"
/// note for what we use instead (nav_distance_ly, from the journal/route,
/// not Status.json).
/// </summary>
public sealed class StatusReader
{
    // --- Flags bitfield (main "Flags" field, 32 bits) ---
    private const uint FLAG_DOCKED = 1u << 0;
    private const uint FLAG_LANDED = 1u << 1;
    private const uint FLAG_LANDING_GEAR_DOWN = 1u << 2;
    private const uint FLAG_SHIELDS_UP = 1u << 3;
    private const uint FLAG_SUPERCRUISE = 1u << 4;
    private const uint FLAG_FLIGHT_ASSIST_OFF = 1u << 5;
    private const uint FLAG_HARDPOINTS_DEPLOYED = 1u << 6;
    private const uint FLAG_IN_WING = 1u << 7;
    private const uint FLAG_LIGHTS_ON = 1u << 8;
    private const uint FLAG_CARGO_SCOOP_DEPLOYED = 1u << 9;
    private const uint FLAG_SILENT_RUNNING = 1u << 10;
    private const uint FLAG_SCOOPING_FUEL = 1u << 11;
    private const uint FLAG_SRV_HANDBRAKE = 1u << 12;
    private const uint FLAG_SRV_TURRET_VIEW = 1u << 13;
    private const uint FLAG_SRV_TURRET_RETRACTED = 1u << 14;
    private const uint FLAG_SRV_DRIVE_ASSIST = 1u << 15;
    private const uint FLAG_FSD_MASS_LOCKED = 1u << 16;
    private const uint FLAG_FSD_CHARGING = 1u << 17;
    private const uint FLAG_FSD_COOLDOWN = 1u << 18;
    private const uint FLAG_LOW_FUEL = 1u << 19;
    private const uint FLAG_OVERHEATING = 1u << 20;
    private const uint FLAG_HAS_LAT_LONG = 1u << 21;
    private const uint FLAG_IN_DANGER = 1u << 22;
    private const uint FLAG_BEING_INTERDICTED = 1u << 23;
    private const uint FLAG_IN_MAIN_SHIP = 1u << 24;
    private const uint FLAG_IN_FIGHTER = 1u << 25;
    private const uint FLAG_IN_SRV = 1u << 26;
    private const uint FLAG_HUD_ANALYSIS_MODE = 1u << 27;
    private const uint FLAG_NIGHT_VISION = 1u << 28;
    private const uint FLAG_ALTITUDE_FROM_AVERAGE_RADIUS = 1u << 29;
    private const uint FLAG_FSD_JUMP = 1u << 30;
    private const uint FLAG_SRV_HIGH_BEAM = 1u << 31;

    // --- Flags2 bitfield (on-foot/multicrew/thermal, ~20-22 bits) ---
    private const uint FLAG2_ON_FOOT = 1u << 0;
    private const uint FLAG2_IN_TAXI = 1u << 1;
    private const uint FLAG2_IN_MULTICREW = 1u << 2;
    private const uint FLAG2_ON_FOOT_IN_STATION = 1u << 3;
    private const uint FLAG2_ON_FOOT_ON_PLANET = 1u << 4;
    private const uint FLAG2_AIM_DOWN_SIGHT = 1u << 5;
    private const uint FLAG2_LOW_OXYGEN = 1u << 6;
    private const uint FLAG2_LOW_HEALTH = 1u << 7;
    private const uint FLAG2_COLD = 1u << 8;
    private const uint FLAG2_HOT = 1u << 9;
    private const uint FLAG2_VERY_COLD = 1u << 10;
    private const uint FLAG2_VERY_HOT = 1u << 11;
    private const uint FLAG2_GLIDE_MODE = 1u << 12;
    private const uint FLAG2_ON_FOOT_IN_HANGAR = 1u << 13;
    private const uint FLAG2_ON_FOOT_SOCIAL_SPACE = 1u << 14;
    private const uint FLAG2_ON_FOOT_EXTERIOR = 1u << 15;
    private const uint FLAG2_BREATHABLE_ATMOSPHERE = 1u << 16;
    private const uint FLAG2_TELEPRESENCE_MULTICREW = 1u << 17;
    private const uint FLAG2_PHYSICAL_MULTICREW = 1u << 18;
    private const uint FLAG2_FSD_HYPERDRIVE_CHARGING = 1u << 19;
    // Unconfirmed - see class doc comment above.
    private const uint FLAG2_SUPERCRUISE_OVERDRIVE = 1u << 20;
    private const uint FLAG2_SUPERCRUISE_ASSIST = 1u << 21;

    // GuiFocus values that mean "some kind of map is open"
    private static readonly HashSet<int> GuiFocusMapValues = [6, 7, 8]; // Galaxy Map, System Map, Orrery

    // Every documented GuiFocus value, named - used both for the "gui_focus_name"
    // field below and as the option list a control's state condition can pick
    // from client-side (see app.js's CONDITION_FIELDS).
    private static readonly Dictionary<int, string> GuiFocusNames = new()
    {
        [0] = "no_focus",
        [1] = "internal_panel",
        [2] = "external_panel",
        [3] = "comms_panel",
        [4] = "role_panel",
        [5] = "station_services",
        [6] = "galaxy_map",
        [7] = "system_map",
        [8] = "orrery",
        [9] = "fss_mode",
        [10] = "saa_mode",
        [11] = "codex",
    };

    private readonly string _path;
    private readonly ILogger<StatusReader>? _log;
    private DateTime _lastWriteUtc = DateTime.MinValue;
    private Dictionary<string, object> _lastState = new();
    private bool _warnedMissing;

    public StatusReader(string? path, ILogger<StatusReader>? log = null)
    {
        _path = path ?? FindDefaultStatusPath();
        _log = log;
    }

    public static string FindDefaultStatusPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Saved Games", "Frontier Developments", "Elite Dangerous", "Status.json");
    }

    public IReadOnlyDictionary<string, object> LastState => _lastState;

    /// <summary>Returns the normalized state dict if the file changed since
    /// the last call, otherwise null.</summary>
    public Dictionary<string, object>? ReadOnce()
    {
        FileInfo info;
        try
        {
            info = new FileInfo(_path);
            if (!info.Exists)
            {
                if (!_warnedMissing)
                {
                    _log?.LogWarning("Status.json not found at {Path} yet - will keep checking. " +
                                      "This is normal if the game isn't running.", _path);
                    _warnedMissing = true;
                }
                return null;
            }
        }
        catch (IOException)
        {
            return null;
        }

        var writeUtc = info.LastWriteTimeUtc;
        if (writeUtc == _lastWriteUtc) return null;

        string raw;
        try
        {
            raw = File.ReadAllText(_path);
        }
        catch (IOException)
        {
            // The game writes this file frequently and can be caught mid-write;
            // just skip this tick and try again next poll.
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            _lastWriteUtc = writeUtc;
            _lastState = Normalize(doc.RootElement);
            return _lastState;
        }
    }

    /// <summary>Exposed for StatusReaderTests - lets a test feed a synthetic
    /// Status.json payload through the exact same decode path ReadOnce()
    /// uses, without needing a real file on disk.</summary>
    internal static Dictionary<string, object> NormalizeForTest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Normalize(doc.RootElement);
    }

    private static Dictionary<string, object> Normalize(JsonElement root)
    {
        uint flags = root.TryGetProperty("Flags", out var f) ? (uint)f.GetInt64() : 0;
        uint flags2 = root.TryGetProperty("Flags2", out var f2) ? (uint)f2.GetInt64() : 0;
        int guiFocus = root.TryGetProperty("GuiFocus", out var g) ? g.GetInt32() : 0;

        var pips = new List<int>();
        if (root.TryGetProperty("Pips", out var p) && p.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in p.EnumerateArray()) pips.Add(item.GetInt32());
        }
        else
        {
            pips = [0, 0, 0];
        }

        bool Has(uint bit) => (flags & bit) != 0;
        bool Has2(uint bit) => (flags2 & bit) != 0;

        // ---- fields beyond the Flags/Flags2/GuiFocus/Pips bitfields above -
        // plain values Status.json already carries. All optional: many of
        // these only appear in the file under specific circumstances (on
        // foot, on a planet surface, with a nav target selected, etc.) or on
        // older saves/betas, so every one of these is read defensively and
        // comes through as null rather than a missing key. ----
        string? destinationName = null, destinationSystem = null, destinationBody = null;
        if (root.TryGetProperty("Destination", out var dest) && dest.ValueKind == JsonValueKind.Object)
        {
            destinationName = dest.TryGetProperty("Name", out var dn) ? dn.GetString() : null;
            destinationSystem = dest.TryGetProperty("System", out var ds) ? ds.GetRawText() : null;
            destinationBody = dest.TryGetProperty("Body", out var db) ? db.GetRawText() : null;
        }

        long? balance = root.TryGetProperty("Balance", out var bal) && bal.ValueKind == JsonValueKind.Number
            ? bal.GetInt64() : null;

        double? fuelMain = null, fuelReservoir = null;
        if (root.TryGetProperty("Fuel", out var fuel) && fuel.ValueKind == JsonValueKind.Object)
        {
            fuelMain = fuel.TryGetProperty("FuelMain", out var fm) ? fm.GetDouble() : null;
            fuelReservoir = fuel.TryGetProperty("FuelReservoir", out var fr) ? fr.GetDouble() : null;
        }

        double? cargo = root.TryGetProperty("Cargo", out var cg) && cg.ValueKind == JsonValueKind.Number
            ? cg.GetDouble() : null;

        int? fireGroup = root.TryGetProperty("FireGroup", out var fgEl) && fgEl.ValueKind == JsonValueKind.Number
            ? fgEl.GetInt32() : null;

        string? legalState = root.TryGetProperty("LegalState", out var lsEl) ? lsEl.GetString() : null;

        double? latitude = root.TryGetProperty("Latitude", out var latEl) && latEl.ValueKind == JsonValueKind.Number
            ? latEl.GetDouble() : null;
        double? longitude = root.TryGetProperty("Longitude", out var lonEl) && lonEl.ValueKind == JsonValueKind.Number
            ? lonEl.GetDouble() : null;
        double? heading = root.TryGetProperty("Heading", out var hdgEl) && hdgEl.ValueKind == JsonValueKind.Number
            ? hdgEl.GetDouble() : null;
        double? altitude = root.TryGetProperty("Altitude", out var altEl) && altEl.ValueKind == JsonValueKind.Number
            ? altEl.GetDouble() : null;
        string? bodyName = root.TryGetProperty("BodyName", out var bnEl) ? bnEl.GetString() : null;
        double? planetRadius = root.TryGetProperty("PlanetRadius", out var prEl) && prEl.ValueKind == JsonValueKind.Number
            ? prEl.GetDouble() : null;

        // On-foot only.
        double? oxygen = root.TryGetProperty("Oxygen", out var oxEl) && oxEl.ValueKind == JsonValueKind.Number
            ? oxEl.GetDouble() : null;
        double? health = root.TryGetProperty("Health", out var hpEl) && hpEl.ValueKind == JsonValueKind.Number
            ? hpEl.GetDouble() : null;
        double? temperature = root.TryGetProperty("Temperature", out var tmpEl) && tmpEl.ValueKind == JsonValueKind.Number
            ? tmpEl.GetDouble() : null;
        double? gravity = root.TryGetProperty("Gravity", out var gravEl) && gravEl.ValueKind == JsonValueKind.Number
            ? gravEl.GetDouble() : null;
        string? selectedWeapon = root.TryGetProperty("SelectedWeapon", out var swEl) ? swEl.GetString() : null;

        return new Dictionary<string, object>
        {
            // Flags
            ["docked"] = Has(FLAG_DOCKED),
            ["landed"] = Has(FLAG_LANDED),
            ["landing_gear_down"] = Has(FLAG_LANDING_GEAR_DOWN),
            ["shields_up"] = Has(FLAG_SHIELDS_UP),
            ["supercruise"] = Has(FLAG_SUPERCRUISE),
            ["flight_assist_off"] = Has(FLAG_FLIGHT_ASSIST_OFF),
            ["hardpoints_deployed"] = Has(FLAG_HARDPOINTS_DEPLOYED),
            ["in_wing"] = Has(FLAG_IN_WING),
            ["lights_on"] = Has(FLAG_LIGHTS_ON),
            ["cargo_scoop_deployed"] = Has(FLAG_CARGO_SCOOP_DEPLOYED),
            ["silent_running"] = Has(FLAG_SILENT_RUNNING),
            ["scooping_fuel"] = Has(FLAG_SCOOPING_FUEL),
            ["srv_handbrake"] = Has(FLAG_SRV_HANDBRAKE),
            ["srv_turret_view"] = Has(FLAG_SRV_TURRET_VIEW),
            ["srv_turret_retracted"] = Has(FLAG_SRV_TURRET_RETRACTED),
            ["srv_drive_assist"] = Has(FLAG_SRV_DRIVE_ASSIST),
            ["fsd_mass_locked"] = Has(FLAG_FSD_MASS_LOCKED),
            ["fsd_charging"] = Has(FLAG_FSD_CHARGING),
            ["fsd_cooldown"] = Has(FLAG_FSD_COOLDOWN),
            ["low_fuel"] = Has(FLAG_LOW_FUEL),
            ["overheating"] = Has(FLAG_OVERHEATING),
            ["has_lat_long"] = Has(FLAG_HAS_LAT_LONG),
            ["in_danger"] = Has(FLAG_IN_DANGER),
            ["being_interdicted"] = Has(FLAG_BEING_INTERDICTED),
            ["in_main_ship"] = Has(FLAG_IN_MAIN_SHIP),
            ["in_fighter"] = Has(FLAG_IN_FIGHTER),
            ["in_srv"] = Has(FLAG_IN_SRV),
            ["hud_analysis_mode"] = Has(FLAG_HUD_ANALYSIS_MODE),
            ["night_vision"] = Has(FLAG_NIGHT_VISION),
            ["altitude_from_average_radius"] = Has(FLAG_ALTITUDE_FROM_AVERAGE_RADIUS),
            ["fsd_jump"] = Has(FLAG_FSD_JUMP),
            ["srv_high_beam"] = Has(FLAG_SRV_HIGH_BEAM),

            // Flags2
            ["on_foot"] = Has2(FLAG2_ON_FOOT),
            ["in_taxi"] = Has2(FLAG2_IN_TAXI),
            ["in_multicrew"] = Has2(FLAG2_IN_MULTICREW),
            ["on_foot_in_station"] = Has2(FLAG2_ON_FOOT_IN_STATION),
            ["on_foot_on_planet"] = Has2(FLAG2_ON_FOOT_ON_PLANET),
            ["aim_down_sight"] = Has2(FLAG2_AIM_DOWN_SIGHT),
            ["low_oxygen"] = Has2(FLAG2_LOW_OXYGEN),
            ["low_health"] = Has2(FLAG2_LOW_HEALTH),
            ["cold"] = Has2(FLAG2_COLD),
            ["hot"] = Has2(FLAG2_HOT),
            ["very_cold"] = Has2(FLAG2_VERY_COLD),
            ["very_hot"] = Has2(FLAG2_VERY_HOT),
            ["glide_mode"] = Has2(FLAG2_GLIDE_MODE),
            ["on_foot_in_hangar"] = Has2(FLAG2_ON_FOOT_IN_HANGAR),
            ["on_foot_social_space"] = Has2(FLAG2_ON_FOOT_SOCIAL_SPACE),
            ["on_foot_exterior"] = Has2(FLAG2_ON_FOOT_EXTERIOR),
            ["breathable_atmosphere"] = Has2(FLAG2_BREATHABLE_ATMOSPHERE),
            ["telepresence_multicrew"] = Has2(FLAG2_TELEPRESENCE_MULTICREW),
            ["physical_multicrew"] = Has2(FLAG2_PHYSICAL_MULTICREW),
            ["fsd_hyperdrive_charging"] = Has2(FLAG2_FSD_HYPERDRIVE_CHARGING),
            ["supercruise_overdrive"] = Has2(FLAG2_SUPERCRUISE_OVERDRIVE),
            ["supercruise_assist"] = Has2(FLAG2_SUPERCRUISE_ASSIST),

            // GuiFocus
            ["map_open"] = GuiFocusMapValues.Contains(guiFocus),
            ["gui_focus"] = guiFocus,
            ["gui_focus_name"] = GuiFocusNames.TryGetValue(guiFocus, out var gfn) ? gfn : "unknown",

            ["pips"] = pips,
            ["fire_group"] = fireGroup!,
            ["legal_state"] = legalState!,
            ["nav_destination_name"] = destinationName!,
            ["nav_destination_system"] = destinationSystem!,
            ["nav_destination_body"] = destinationBody!,
            ["balance"] = balance!,
            ["fuel_main"] = fuelMain!,
            ["fuel_reservoir"] = fuelReservoir!,
            ["cargo"] = cargo!,
            ["latitude"] = latitude!,
            ["longitude"] = longitude!,
            ["heading"] = heading!,
            ["altitude"] = altitude!,
            ["body_name"] = bodyName!,
            ["planet_radius"] = planetRadius!,
            ["oxygen"] = oxygen!,
            ["health"] = health!,
            ["temperature"] = temperature!,
            ["gravity"] = gravity!,
            ["selected_weapon"] = selectedWeapon!,
        };
    }
}
