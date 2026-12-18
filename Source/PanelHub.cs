using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using EdTouchPanel.Models;
using EdTouchPanel.VJoy;

namespace EdTouchPanel;

/// <summary>
/// Tracks connected browser sockets, routes actions from the touch UI into
/// vJoy, and broadcasts live game state back out to every connected tablet.
/// </summary>
public sealed class PanelHub
{
    private static readonly TimeSpan TogglePulseDuration = TimeSpan.FromMilliseconds(90);
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions WriteJsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // keep config.json as tidy as when you hand-edit it
    };

    private static readonly HashSet<string> ValidAxisNames = ["X", "Y", "Z", "RX", "RY", "RZ", "SL0", "SL1"];
    private static readonly HashSet<string> ValidTypes = ["axis", "axis_preset", "toggle", "momentary", "readout", "body_list", "alert"];

    private readonly ConcurrentDictionary<Guid, WebSocket> _clients = new();
    private readonly object _configLock = new();
    private Dictionary<string, ControlDef> _controls;
    private readonly AppConfig _config;
    private readonly string _configPath;
    private readonly VJoyBridge _vjoy;
    private readonly StatusReader _status;
    private readonly JournalReader _journal;
    private readonly NavRouteReader _navRoute;
    private readonly BodyIntelTracker _bodyIntel;
    private readonly ILogger<PanelHub> _log;

    // Values for controls we fully control ourselves (currently just axes -
    // we always know what we last told vJoy, there's nothing to read back).
    private readonly ConcurrentDictionary<string, object> _localState = new();

    public PanelHub(AppConfig config, VJoyBridge vjoy, StatusReader status, JournalReader journal,
        NavRouteReader navRoute, BodyIntelTracker bodyIntel, ILogger<PanelHub> log, string configPath)
    {
        _config = config;
        _controls = config.Controls.ToDictionary(c => c.Id);
        _vjoy = vjoy;
        _status = status;
        _journal = journal;
        _navRoute = navRoute;
        _bodyIntel = bodyIntel;
        _log = log;
        _configPath = configPath;
    }

    public async Task HandleConnectionAsync(WebSocket socket, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        _clients[id] = socket;
        _log.LogInformation("Tablet connected ({Count} total)", _clients.Count);

        await SendFullStateAsync(socket, ct);

        var buffer = new byte[8192];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;
                if (ms.Length == 0) continue;

                await HandleActionAsync(ms.ToArray());
            }
        }
        catch (WebSocketException ex)
        {
            _log.LogWarning(ex, "Tablet socket error");
        }
        finally
        {
            _clients.TryRemove(id, out _);
            _log.LogInformation("Tablet disconnected ({Count} remaining)", _clients.Count);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); }
                catch { /* best effort */ }
            }
        }
    }

    private async Task HandleActionAsync(byte[] payload)
    {
        ActionMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<ActionMessage>(payload, JsonOpts);
        }
        catch (JsonException)
        {
            return;
        }
        if (msg is null) return;

        // Not tied to any particular control - the body_list widget's own
        // Reset button sends this, but it doesn't need (or validate) an id
        // the way every other action below does, since it isn't asking a
        // specific ControlDef to do anything.
        if (msg.Cmd == "reset_intel")
        {
            _bodyIntel.ResetCache();
            _log.LogInformation("Body-intel cache reset by tablet request");
            await BroadcastBodiesAsync();
            return;
        }

        if (msg.Id is null) return;

        var controls = _controls; // snapshot: reference reads are atomic, safe even if a save swaps this concurrently
        if (!controls.TryGetValue(msg.Id, out var control))
        {
            _log.LogWarning("Unknown control id from client: {Id}", msg.Id);
            return;
        }

        // States (see ControlDef.States) mean the button/axis-preset this
        // physical screen control actually fires can change with the live
        // game state - resolved fresh, right here, from the CURRENT state,
        // never from whatever a client happened to be showing when the tap
        // landed (a client is only ever cosmetically ahead/behind by however
        // long the last state broadcast took to arrive - this is the one
        // place that has to be right regardless of that lag).
        var effective = ResolveEffective(control);

        switch (msg.Cmd)
        {
            case "axis" when control.Type == "axis":
                var value = msg.Value ?? 0.0;
                _vjoy.SetAxis(control.VjoyAxis!, value);
                _localState[control.Id] = value;
                await BroadcastAsync(new Dictionary<string, object> { [control.Id] = value });
                break;

            case "tap" when control.Type == "axis_preset":
                await ApplyAxisValueAsync(effective.VjoyAxis!, effective.SetAxisValue ?? 0.0);
                break;

            case "tap" when control.Type == "toggle":
                _ = _vjoy.PulseButtonAsync(effective.VjoyButton!.Value, TogglePulseDuration);
                break;

            case "down" when control.Type == "momentary":
                _vjoy.PressButton(effective.VjoyButton!.Value);
                break;

            case "up" when control.Type == "momentary":
                _vjoy.ReleaseButton(effective.VjoyButton!.Value);
                break;

            default:
                _log.LogWarning("Unhandled cmd {Cmd} for control {Id} (type {Type})",
                    msg.Cmd, msg.Id, control.Type);
                break;
        }
    }

    /// <summary>All the fields a control's states are allowed to override,
    /// resolved against the CURRENT live game state - see ControlDef.States.
    /// Walks States in order and returns the first whose condition matches,
    /// with every non-null field on it layered over the base control's own;
    /// falls back to the control itself, untouched, when nothing matches (or
    /// it has no states at all - the overwhelmingly common case, and the
    /// only reason this doesn't allocate a whole new object for every
    /// stateless control on every tap).</summary>
    private ControlDef ResolveEffective(ControlDef c)
    {
        if (c.States.Count == 0) return c;

        var state = CurrentState();
        foreach (var s in c.States)
        {
            if (!ConditionMatches(s, state)) continue;
            return new ControlDef
            {
                Id = c.Id,
                Type = c.Type,
                Label = s.Label ?? c.Label,
                VjoyAxis = s.VjoyAxis ?? c.VjoyAxis,
                VjoyButton = s.VjoyButton ?? c.VjoyButton,
                SpringReturn = c.SpringReturn,
                Feedback = s.Feedback ?? c.Feedback,
                InvertFeedback = s.InvertFeedback ?? c.InvertFeedback,
                SetAxisValue = s.SetAxisValue ?? c.SetAxisValue,
                FireOnRelease = s.FireOnRelease ?? c.FireOnRelease,
                DataField = c.DataField,
                Unit = c.Unit,
                Decimals = c.Decimals,
                GridRow = c.GridRow,
                GridCol = c.GridCol,
                GridRowSpan = c.GridRowSpan,
                GridColSpan = c.GridColSpan,
                SectionId = c.SectionId,
                States = c.States,
            };
        }
        return c;
    }

    /// <summary>Same field-equals-value check on both sides of the wire -
    /// see app.js's matching evaluateStates() for the client-side twin that
    /// decides which label to render. Booleans compare as lowercase
    /// "true"/"false" (matching how JS stringifies a bool, and how the
    /// edit-mode UI writes when_value), everything else via its own
    /// invariant-culture ToString() (an int like gui_focus compares as
    /// plain digits, a string like legal_state compares case-insensitively).</summary>
    private static bool ConditionMatches(ControlStateDef s, IReadOnlyDictionary<string, object> state)
    {
        if (string.IsNullOrEmpty(s.WhenField)) return false;
        if (!state.TryGetValue(s.WhenField, out var v) || v is null) return false;
        var actual = v is bool b ? (b ? "true" : "false") : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        return string.Equals(actual, s.WhenValue, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The full merged live game-state dict - Status.json's fields,
    /// the journal's, and anything we control ourselves (axis positions) -
    /// same merge SendFullStateAsync sends a freshly-connected tablet, and
    /// what ResolveEffective checks a state's condition against.</summary>
    private Dictionary<string, object> CurrentState()
    {
        var values = new Dictionary<string, object>(_status.LastState);
        foreach (var (k, v) in _localState) values[k] = v;
        foreach (var (k, v) in _journal.LastState) values[k] = v!;
        return values;
    }

    /// <summary>Called by the background status-poll loop whenever
    /// Status.json changes.</summary>
    public Task BroadcastAsync(Dictionary<string, object> values) => BroadcastRawAsync(
        JsonSerializer.SerializeToUtf8Bytes(new StateMessage { Values = values }, JsonOpts));

    /// <summary>Pushes the CURRENT system's worth-mapping body list (see
    /// BodyIntelTracker) to every connected tablet - called by
    /// JournalPollService whenever BodyIntelTracker.TakeChanged() says
    /// something actually changed, and by the reset_intel action above for
    /// an immediate update rather than waiting for the next poll tick.</summary>
    public Task BroadcastBodiesAsync() => BroadcastRawAsync(BuildBodiesMessageBytes());

    private byte[] BuildBodiesMessageBytes() => JsonSerializer.SerializeToUtf8Bytes(new BodiesMessage
    {
        System = _bodyIntel.CurrentSystem,
        Bodies = _bodyIntel.CurrentSystemBodies().ToList(),
    }, JsonOpts);

    /// <summary>Sets a vJoy axis directly to a given value (see
    /// ControlDef.SetAxisValue - an "axis_preset" tap button) and pushes it
    /// to every connected tablet as if it had come from a slider drag on
    /// that same axis - because as far as any client's slider is concerned,
    /// this IS just another axis update, it just didn't originate from a
    /// touch this time. Updates every "axis"-type control that happens to
    /// share this same vJoy axis (normally just one).</summary>
    private async Task ApplyAxisValueAsync(string axisName, double value)
    {
        _vjoy.SetAxis(axisName, value);

        var matching = _controls.Values
            .Where(c => c.Type == "axis" && string.Equals(c.VjoyAxis, axisName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matching.Count == 0)
        {
            _log.LogWarning("A control set vJoy axis {Axis} to {Value:P0}, but no \"axis\" control in the " +
                             "current layout targets that axis, so no slider will show it.", axisName, value);
            return;
        }

        var updates = new Dictionary<string, object>();
        foreach (var c in matching)
        {
            _localState[c.Id] = value;
            updates[c.Id] = value;
        }
        await BroadcastAsync(updates);
    }

    public AppConfig CurrentConfig => _config;

    /// <summary>Validates and applies a new grid size + control layout from
    /// the Edit Layout UI: rejects it outright (no partial apply) if
    /// anything's wrong - including two controls overlapping on the grid -
    /// otherwise persists to config.json and pushes the new layout to
    /// every connected tablet immediately, no restart needed.</summary>
    public async Task<(bool ok, string? error)> TryUpdateLayoutAsync(LayoutUpdate update)
    {
        var error = Validate(update);
        if (error is not null) return (false, error);

        lock (_configLock)
        {
            _config.Grid = update.Grid;
            _config.Controls = update.Controls;
            _config.Sections = update.Sections;
            _controls = update.Controls.ToDictionary(c => c.Id);
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, WriteJsonOpts));
        }

        _log.LogInformation("Layout updated ({Count} controls on a {Rows}x{Cols} grid) and saved to config.json",
            update.Controls.Count, update.Grid.Rows, update.Grid.Cols);
        await BroadcastRawAsync(JsonSerializer.SerializeToUtf8Bytes(new ConfigMessage { Config = _config }, JsonOpts));
        return (true, null);
    }

    private static string? Validate(LayoutUpdate update)
    {
        var grid = update.Grid;
        var controls = update.Controls;
        var sections = update.Sections;

        if (grid.Rows < 1 || grid.Cols < 1) return "Grid must be at least 1x1.";
        if (controls.Count == 0) return "Need at least one control.";

        // ---- sections: each one occupies a rectangle on the overall grid,
        // exactly like a control does, and can't overlap another section
        // (member controls are checked separately below, in the section's
        // own local coordinate space). ----
        var seenSectionIds = new HashSet<string>();
        foreach (var s in sections)
        {
            if (string.IsNullOrWhiteSpace(s.Id)) return "Every section needs an id.";
            if (!seenSectionIds.Add(s.Id)) return $"Duplicate section id: {s.Id}";
            if (string.IsNullOrWhiteSpace(s.Label)) return $"Section {s.Id} needs a label.";
            if (s.GridRowSpan < 1 || s.GridColSpan < 1)
                return $"Section {s.Id} needs a row/column span of at least 1.";
            if (s.GridRow < 1 || s.GridCol < 1 || s.GridRow + s.GridRowSpan - 1 > grid.Rows || s.GridCol + s.GridColSpan - 1 > grid.Cols)
                return $"Section {s.Id}'s placement falls outside the {grid.Rows}x{grid.Cols} grid.";
        }
        var sectionsById = sections.ToDictionary(s => s.Id);

        for (var i = 0; i < sections.Count; i++)
        {
            for (var j = i + 1; j < sections.Count; j++)
            {
                if (RectsOverlap(sections[i].GridRow, sections[i].GridCol, sections[i].GridRowSpan, sections[i].GridColSpan,
                        sections[j].GridRow, sections[j].GridCol, sections[j].GridRowSpan, sections[j].GridColSpan))
                    return $"Sections \"{sections[i].Label}\" and \"{sections[j].Label}\" overlap on the grid.";
            }
        }

        // ---- controls ----
        var seenIds = new HashSet<string>();
        var seenButtons = new HashSet<int>();
        var seenAxes = new HashSet<string>();

        foreach (var c in controls)
        {
            if (string.IsNullOrWhiteSpace(c.Id)) return "Every control needs an id.";
            if (!seenIds.Add(c.Id)) return $"Duplicate control id: {c.Id}";
            if (string.IsNullOrWhiteSpace(c.Label)) return $"Control {c.Id} needs a label.";
            if (!ValidTypes.Contains(c.Type)) return $"Control {c.Id} has an invalid type: {c.Type}";

            if (c.Type == "axis")
            {
                if (c.VjoyAxis is null || !ValidAxisNames.Contains(c.VjoyAxis.ToUpperInvariant()))
                    return $"Control {c.Id} needs a valid vjoy_axis (X, Y, Z, RX, RY, RZ, SL0, SL1).";
                if (!seenAxes.Add(c.VjoyAxis.ToUpperInvariant()))
                    return $"vJoy axis {c.VjoyAxis} is used by more than one control.";
                // Purely cosmetic (see ControlDef.Orientation/LabelPosition's
                // own comments) - null/empty means the pre-existing default
                // for each, so only a genuinely wrong non-empty value is
                // rejected here.
                if (!string.IsNullOrEmpty(c.Orientation) && c.Orientation is not ("vertical" or "horizontal"))
                    return $"Control {c.Id} has an invalid orientation: {c.Orientation} (must be vertical or horizontal).";
                if (!string.IsNullOrEmpty(c.LabelPosition) && c.LabelPosition is not ("start" or "end"))
                    return $"Control {c.Id} has an invalid label_position: {c.LabelPosition} (must be start or end).";
            }
            else if (c.Type == "axis_preset")
            {
                // Deliberately NOT added to seenAxes - an axis_preset is
                // meant to share its target axis with the "axis" slider
                // driving the same physical axis (and/or other presets on
                // it), that's the whole point.
                if (c.VjoyAxis is null || !ValidAxisNames.Contains(c.VjoyAxis.ToUpperInvariant()))
                    return $"Control {c.Id} needs a valid vjoy_axis (X, Y, Z, RX, RY, RZ, SL0, SL1).";
                if (c.SetAxisValue is not double sav || sav < 0.0 || sav > 1.0)
                    return $"Control {c.Id} needs a set_axis_value between 0.0 and 1.0.";
            }
            else if (c.Type == "readout")
            {
                // Read-only display tile - no vjoy_button/vjoy_axis at all,
                // just a game-data field to show.
                if (string.IsNullOrWhiteSpace(c.DataField))
                    return $"Control {c.Id} needs a data_field to display.";
            }
            else if (c.Type == "body_list")
            {
                // Placement-only, like a section - no vjoy_button/vjoy_axis/
                // data_field at all. Its content (which bodies, mapped or
                // not) comes entirely from BodyIntelTracker at render time,
                // not from anything stored on the control itself.
            }
            else if (c.Type == "alert")
            {
                // Placement + a single condition, no vjoy_button/vjoy_axis at
                // all - see ControlDef.WhenField's own comment. Reuses the
                // exact same "field equals value" shape a state's condition
                // already uses; nothing new for the server to evaluate at
                // press-time since an alert never fires anything.
                if (string.IsNullOrWhiteSpace(c.WhenField))
                    return $"Control {c.Id} needs a when_field to watch.";
            }
            else // toggle / momentary
            {
                if (c.VjoyButton is not int btn || btn < 1)
                    return $"Control {c.Id} needs a valid vjoy_button (1 or higher).";
                if (!seenButtons.Add(btn))
                    return $"vJoy button {btn} is used by more than one control.";
            }

            // ---- states: context-dependent label/binding overrides (see
            // ControlDef.States/ControlStateDef). Only meaningful for the
            // three "you press it, it does something" types - a readout has
            // no binding to switch, and a live "axis" slider switching which
            // physical axis it drives mid-drag would be actively dangerous. ----
            if (c.States.Count > 0 && c.Type is not ("toggle" or "momentary" or "axis_preset"))
                return $"Control {c.Id} is a \"{c.Type}\" - states are only supported on toggle, momentary, and axis_preset controls.";

            var seenStateIds = new HashSet<string>();
            foreach (var s in c.States)
            {
                if (string.IsNullOrWhiteSpace(s.Id)) return $"Control {c.Id} has a state with no id.";
                if (!seenStateIds.Add(s.Id)) return $"Control {c.Id} has duplicate state id: {s.Id}";
                if (string.IsNullOrWhiteSpace(s.WhenField)) return $"Control {c.Id}'s state \"{s.Id}\" needs a condition field.";
                if (string.IsNullOrWhiteSpace(s.WhenValue)) return $"Control {c.Id}'s state \"{s.Id}\" needs a condition value.";
                if (string.IsNullOrWhiteSpace(s.Label)) return $"Control {c.Id}'s state \"{s.Id}\" needs a label.";

                if (c.Type == "axis_preset")
                {
                    if (s.VjoyButton is not null)
                        return $"Control {c.Id}'s state \"{s.Id}\" can't set a vjoy_button - {c.Id} is an axis_preset control.";
                    if (s.SetAxisValue is double sav2 && (sav2 < 0.0 || sav2 > 1.0))
                        return $"Control {c.Id}'s state \"{s.Id}\" needs a set_axis_value between 0.0 and 1.0.";
                }
                else // toggle / momentary
                {
                    if (s.VjoyAxis is not null || s.SetAxisValue is not null)
                        return $"Control {c.Id}'s state \"{s.Id}\" can't set vjoy_axis/set_axis_value - {c.Id} is a {c.Type} control.";
                    // A state re-stating its OWN control's already-claimed
                    // button is a no-op, not a conflict - only a genuinely
                    // different button needs to be unique.
                    if (s.VjoyButton is int sBtn)
                    {
                        if (sBtn < 1) return $"Control {c.Id}'s state \"{s.Id}\" needs a valid vjoy_button (1 or higher).";
                        if (sBtn != c.VjoyButton && !seenButtons.Add(sBtn))
                            return $"vJoy button {sBtn} (control {c.Id}'s state \"{s.Id}\") is used by more than one control/state.";
                    }
                }
            }

            if (c.GridRowSpan < 1 || c.GridColSpan < 1)
                return $"Control {c.Id} needs a row/column span of at least 1.";

            // A control inside a section is bounded by THAT section's own
            // size, in the section's own local (still 1-based) coordinate
            // space - not the overall grid. A loose control (no SectionId)
            // works exactly as it always has.
            if (c.SectionId is not null)
            {
                if (!sectionsById.TryGetValue(c.SectionId, out var section))
                    return $"Control {c.Id} is assigned to a section that doesn't exist: {c.SectionId}";
                if (c.GridRow < 1 || c.GridCol < 1 ||
                    c.GridRow + c.GridRowSpan - 1 > section.GridRowSpan || c.GridCol + c.GridColSpan - 1 > section.GridColSpan)
                    return $"Control {c.Id}'s placement falls outside its section \"{section.Label}\" " +
                           $"({section.GridRowSpan}x{section.GridColSpan}).";
            }
            else
            {
                if (c.GridRow < 1 || c.GridCol < 1 || c.GridRow + c.GridRowSpan - 1 > grid.Rows || c.GridCol + c.GridColSpan - 1 > grid.Cols)
                    return $"Control {c.Id}'s placement falls outside the {grid.Rows}x{grid.Cols} grid.";
            }
        }

        // Overlap among everything that actually occupies overall-grid
        // space: loose controls against each other, and loose controls
        // against sections (a section reserves its footprint on the main
        // grid just like a control does - nothing else may sit on top of
        // it). Controls WITH a SectionId never take part here at all: their
        // footprint is entirely inside their section's already-reserved
        // rectangle, not the overall grid.
        var loose = controls.Where(c => c.SectionId is null).ToList();
        for (var i = 0; i < loose.Count; i++)
        {
            for (var j = i + 1; j < loose.Count; j++)
            {
                if (RectsOverlap(loose[i], loose[j]))
                    return $"{loose[i].Id} and {loose[j].Id} overlap on the grid.";
            }
        }
        foreach (var c in loose)
        {
            foreach (var s in sections)
            {
                if (RectsOverlap(c.GridRow, c.GridCol, c.GridRowSpan, c.GridColSpan, s.GridRow, s.GridCol, s.GridRowSpan, s.GridColSpan))
                    return $"{c.Id} overlaps section \"{s.Label}\" on the grid.";
            }
        }

        // Overlap among members of the SAME section, checked in that
        // section's own local coordinate space.
        foreach (var group in controls.Where(c => c.SectionId is not null).GroupBy(c => c.SectionId!))
        {
            var members = group.ToList();
            for (var i = 0; i < members.Count; i++)
            {
                for (var j = i + 1; j < members.Count; j++)
                {
                    if (RectsOverlap(members[i], members[j]))
                        return $"{members[i].Id} and {members[j].Id} overlap inside section \"{sectionsById[group.Key].Label}\".";
                }
            }
        }

        return null;
    }

    private static bool RectsOverlap(ControlDef a, ControlDef b) =>
        RectsOverlap(a.GridRow, a.GridCol, a.GridRowSpan, a.GridColSpan, b.GridRow, b.GridCol, b.GridRowSpan, b.GridColSpan);

    private static bool RectsOverlap(int aRow, int aCol, int aRowSpan, int aColSpan, int bRow, int bCol, int bRowSpan, int bColSpan)
    {
        var aRowEnd = aRow + aRowSpan - 1;
        var bRowEnd = bRow + bRowSpan - 1;
        var aColEnd = aCol + aColSpan - 1;
        var bColEnd = bCol + bColSpan - 1;
        return aRow <= bRowEnd && bRow <= aRowEnd && aCol <= bColEnd && bCol <= aColEnd;
    }

    private async Task SendFullStateAsync(WebSocket socket, CancellationToken ct)
    {
        // Same reasoning as CurrentState() elsewhere: the journal's one-time
        // startup scan (and NavRoute.json's own last read) already happened
        // by the time most tablets connect, so a brand new connection needs
        // to be handed what's already known, not just future changes.
        var values = CurrentState();
        values["nav_distance_ly"] = JournalPollService.ComputeDistanceLy(_journal.StarPos, _navRoute.FinalWaypoint)!;

        var stateBytes = JsonSerializer.SerializeToUtf8Bytes(new StateMessage { Values = values }, JsonOpts);
        await socket.SendAsync(stateBytes, WebSocketMessageType.Text, true, ct);

        var configBytes = JsonSerializer.SerializeToUtf8Bytes(new ConfigMessage { Config = _config }, JsonOpts);
        await socket.SendAsync(configBytes, WebSocketMessageType.Text, true, ct);

        await socket.SendAsync(BuildBodiesMessageBytes(), WebSocketMessageType.Text, true, ct);
    }

    private async Task BroadcastRawAsync(byte[] bytes)
    {
        if (_clients.IsEmpty) return;
        var dead = new List<Guid>();
        foreach (var (id, socket) in _clients)
        {
            if (socket.State != WebSocketState.Open) { dead.Add(id); continue; }
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (Exception)
            {
                dead.Add(id);
            }
        }
        foreach (var id in dead) _clients.TryRemove(id, out _);
    }

    private sealed class ActionMessage
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("cmd")] public string? Cmd { get; set; }
        [JsonPropertyName("value")] public double? Value { get; set; }
    }

    private sealed class StateMessage
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "state";
        [JsonPropertyName("values")] public Dictionary<string, object> Values { get; set; } = new();
    }

    private sealed class ConfigMessage
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "config";
        [JsonPropertyName("config")] public AppConfig Config { get; set; } = new();
    }

    private sealed class BodiesMessage
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "bodies";
        [JsonPropertyName("system")] public string? System { get; set; }
        [JsonPropertyName("bodies")] public List<BodyRecord> Bodies { get; set; } = new();
    }
}
