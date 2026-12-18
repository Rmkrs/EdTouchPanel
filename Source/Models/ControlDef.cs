using System.Text.Json.Serialization;

namespace EdTouchPanel.Models;

/// <summary>
/// One button/slider on the panel. Field names are snake_case on purpose -
/// they're serialized as-is to the browser and mirror config.json exactly.
///
/// Placement on the panel is an explicit grid cell rectangle
/// (GridRow/GridCol/GridRowSpan/GridColSpan), not an auto-flowing layout -
/// see AppConfig.Grid for the overall grid size. This is deliberately the
/// only layout mechanism; there's no separate "column" or "dpad corner"
/// concept any more, so a docking-thrust pad is just four momentary
/// controls placed in a plus shape, like anything else.
/// </summary>
public sealed class ControlDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>"axis" | "axis_preset" | "toggle" | "momentary" | "readout"</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    /// <summary>Which vJoy axis this control drives - used by both "axis"
    /// (a live slider) and "axis_preset" (see SetAxisValue below). Multiple
    /// controls are allowed to target the same axis - that's the normal
    /// case for an axis_preset sitting alongside the "axis" slider for the
    /// same physical axis.</summary>
    [JsonPropertyName("vjoy_axis")]
    public string? VjoyAxis { get; set; }

    [JsonPropertyName("vjoy_button")]
    public int? VjoyButton { get; set; }

    /// <summary>"axis" only: snaps back to 0 the moment you let go, instead
    /// of staying wherever you left it - mimics a spring-loaded lever on a
    /// real throttle housing.</summary>
    [JsonPropertyName("spring_return")]
    public bool SpringReturn { get; set; }

    /// <summary>"axis" only: "vertical" (default - drag up/down, matches a
    /// real throttle quadrant) or "horizontal" (drag left/right). Null/empty
    /// means "vertical", so every control saved before this existed keeps
    /// its current look untouched. Purely how the slider is drawn and which
    /// way a drag is read - never changes what it's bound to or the value it
    /// sends.</summary>
    [JsonPropertyName("orientation")]
    public string? Orientation { get; set; }

    /// <summary>"axis" only: which end of the track the Label sits at -
    /// "start" (default: top for vertical, left for horizontal - today's
    /// look) or "end" (bottom/right). The live % readout always sits at
    /// whichever end the label ISN'T, so this one setting swaps both at
    /// once. Exists because a slider mounted where your thumb approaches
    /// from the "start" end hides the live % under your own finger the
    /// whole time you're dragging - flipping it to "end" puts the number
    /// where you can actually see it while you drag.</summary>
    [JsonPropertyName("label_position")]
    public string? LabelPosition { get; set; }

    /// <summary>Name of a StatusState property (see StatusReader) to reflect
    /// on this control, e.g. "cargo_scoop_deployed".</summary>
    [JsonPropertyName("feedback")]
    public string? Feedback { get; set; }

    [JsonPropertyName("invert_feedback")]
    public bool InvertFeedback { get; set; }

    /// <summary>"axis_preset" only: a plain tap button that sets VjoyAxis
    /// directly to this value (0.0-1.0) - e.g. a "75%" button that just
    /// pushes the same vJoy axis the throttle slider drives to 0.75, the
    /// same way a physical detent on a real throttle housing would. Doesn't
    /// involve any separate ED keybind at all: ED just sees the axis move,
    /// exactly as if the lever itself had been pushed there. Every
    /// connected tablet's matching "axis" slider updates to match, the same
    /// way it would for a real drag on that slider.</summary>
    [JsonPropertyName("set_axis_value")]
    public double? SetAxisValue { get; set; }

    /// <summary>"toggle" and "axis_preset" only: instead of firing the
    /// instant you touch it, the control arms silently while held and only
    /// fires once you let go - lets you hold it primed and release at the
    /// exact moment you want the tap (button pulse, or axis preset) to
    /// land, rather than the moment you first press. Purely a client-side
    /// timing choice: the server still just sees a plain "tap" command
    /// whenever it arrives, so nothing else about the control's behavior
    /// changes.</summary>
    [JsonPropertyName("fire_on_release")]
    public bool FireOnRelease { get; set; }

    /// <summary>"readout" only: which live game-data field to display (e.g.
    /// "nav_distance_ly", "balance") - see the README's "Readout fields"
    /// table for the full list. A plain, read-only tile: no vjoy_button/
    /// vjoy_axis, no touch interaction at all.</summary>
    [JsonPropertyName("data_field")]
    public string? DataField { get; set; }

    /// <summary>"readout" only: cosmetic suffix shown after the value, e.g.
    /// "ly" or "CR" - purely display, doesn't affect the underlying data.</summary>
    [JsonPropertyName("unit")]
    public string? Unit { get; set; }

    /// <summary>"readout" only: decimal places to show for a numeric field
    /// (ignored for text fields like a system name).</summary>
    [JsonPropertyName("decimals")]
    public int Decimals { get; set; }

    /// <summary>1-based top row this control occupies.</summary>
    [JsonPropertyName("grid_row")]
    public int GridRow { get; set; } = 1;

    /// <summary>1-based left column this control occupies.</summary>
    [JsonPropertyName("grid_col")]
    public int GridCol { get; set; } = 1;

    [JsonPropertyName("grid_row_span")]
    public int GridRowSpan { get; set; } = 1;

    [JsonPropertyName("grid_col_span")]
    public int GridColSpan { get; set; } = 1;

    /// <summary>Optional id of a SectionDef this control belongs to. When
    /// set, GridRow/GridCol/GridRowSpan/GridColSpan are interpreted relative
    /// to that section's own top-left corner (still 1-based) instead of the
    /// overall grid, and the control is bounded by the section's own size
    /// rather than AppConfig.Grid. Moving or resizing the section then
    /// carries every member along automatically, since a member's own
    /// stored position never changes - only the section's does. Null means
    /// this control sits directly on the overall grid, exactly as before
    /// sections existed. Supersedes the old free-text "group" field -
    /// this is the same "things that belong together" idea, just real
    /// enough to actually move as one.</summary>
    [JsonPropertyName("section_id")]
    public string? SectionId { get; set; }

    /// <summary>Optional list of context-dependent overrides - e.g. "Fire
    /// Chaff" on this button normally, but "Retract Hardpoints" while
    /// hardpoints_deployed is true. Checked in order, first matching
    /// condition wins; falls back to this control's own Label/binding
    /// fields above when none match (or the list is empty). Never touches
    /// placement (GridRow/GridCol/spans/SectionId) - a stateful control
    /// stays exactly where it is; only what it's labeled and what it does
    /// changes. Only meaningful for "toggle", "momentary", and
    /// "axis_preset" - see ControlStateDef.</summary>
    [JsonPropertyName("states")]
    public List<ControlStateDef> States { get; set; } = new();

    /// <summary>"alert" only: which live game-data field this banner
    /// watches, e.g. "in_danger" or "low_fuel" - same field-equals-value
    /// convention as a state's WhenField/WhenValue (see ControlStateDef),
    /// reused rather than duplicated. Purely placement + a single
    /// condition, exactly like a readout is placement + a data field - no
    /// vjoy_button/vjoy_axis, no touch interaction, and no States support
    /// of its own (a banner IS already a condition; a condition-on-a-
    /// condition isn't a real case yet).</summary>
    [JsonPropertyName("when_field")]
    public string? WhenField { get; set; }

    /// <summary>"alert" only: the value WhenField must equal (case-
    /// insensitive string compare, same as ControlStateDef.WhenValue) for
    /// this banner to show. A boolean flag like "in_danger" is matched
    /// against "true".</summary>
    [JsonPropertyName("when_value")]
    public string? WhenValue { get; set; }
}

/// <summary>One context-dependent variant of a control's label/binding -
/// see ControlDef.States. Every field except the condition (WhenField/
/// WhenValue) is nullable and means "inherit the base control's own value"
/// when null, so a state only needs to specify what's actually different
/// about it (usually just Label plus one binding field).
///
/// The condition is deliberately a single field-equals-value check, not a
/// compound expression - every real example so far (galaxy map open,
/// supercruise active, hardpoints deployed) is exactly that shape, and a
/// control can still have several states, evaluated top-to-bottom, to cover
/// several distinct situations. WhenField is a key from the same live
/// game-state dict StatusReader/JournalReader broadcast (the same field a
/// "feedback" or readout "data_field" already refers to) - a boolean field
/// (e.g. "supercruise") is matched against WhenValue "true"/"false";
/// "gui_focus_name" or "legal_state" are matched against one of their named
/// values (e.g. "galaxy_map", "Wanted"). See PanelHub.ConditionMatches for
/// the exact comparison, and app.js's CONDITION_FIELDS for the curated list
/// the edit-mode UI offers (WhenField isn't restricted to that list server-
/// side - any key present in the live state dict works).</summary>
public sealed class ControlStateDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("when_field")]
    public string WhenField { get; set; } = "";

    [JsonPropertyName("when_value")]
    public string WhenValue { get; set; } = "";

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("vjoy_axis")]
    public string? VjoyAxis { get; set; }

    [JsonPropertyName("vjoy_button")]
    public int? VjoyButton { get; set; }

    [JsonPropertyName("set_axis_value")]
    public double? SetAxisValue { get; set; }

    [JsonPropertyName("fire_on_release")]
    public bool? FireOnRelease { get; set; }

    [JsonPropertyName("feedback")]
    public string? Feedback { get; set; }

    [JsonPropertyName("invert_feedback")]
    public bool? InvertFeedback { get; set; }
}

/// <summary>A labeled container box on the panel - purely a grouping/layout
/// device, no vJoy/game-data involvement of its own. Occupies a rectangle
/// on the overall grid exactly like a control does (GridRow/GridCol/
/// GridRowSpan/GridColSpan, same 1-based convention); any ControlDef whose
/// SectionId matches this section's Id is positioned within that rectangle
/// instead of on the overall grid, so dragging or resizing the section
/// moves every member with it.</summary>
public sealed class SectionDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    /// <summary>1-based top row this section occupies on the overall grid.</summary>
    [JsonPropertyName("grid_row")]
    public int GridRow { get; set; } = 1;

    /// <summary>1-based left column this section occupies on the overall grid.</summary>
    [JsonPropertyName("grid_col")]
    public int GridCol { get; set; } = 1;

    [JsonPropertyName("grid_row_span")]
    public int GridRowSpan { get; set; } = 1;

    [JsonPropertyName("grid_col_span")]
    public int GridColSpan { get; set; } = 1;
}

public sealed class ServerSection
{
    [JsonPropertyName("port")]
    public int Port { get; set; } = 8765;
}

public sealed class GridSection
{
    [JsonPropertyName("rows")]
    public int Rows { get; set; } = 12;

    [JsonPropertyName("cols")]
    public int Cols { get; set; } = 10;
}

public sealed class AppConfig
{
    [JsonPropertyName("server")]
    public ServerSection Server { get; set; } = new();

    [JsonPropertyName("status_json_path")]
    public string? StatusJsonPath { get; set; }

    /// <summary>Folder containing Elite Dangerous's Custom.X.Y.binds files.
    /// Null = auto-detect the usual install location. Used only by the
    /// read-only "check bindings" feature - never written to.</summary>
    [JsonPropertyName("ed_bindings_path")]
    public string? EdBindingsPath { get; set; }

    [JsonPropertyName("grid")]
    public GridSection Grid { get; set; } = new();

    [JsonPropertyName("controls")]
    public List<ControlDef> Controls { get; set; } = new();

    [JsonPropertyName("sections")]
    public List<SectionDef> Sections { get; set; } = new();
}

/// <summary>Body shape for POST /api/config.</summary>
public sealed class LayoutUpdate
{
    [JsonPropertyName("grid")]
    public GridSection Grid { get; set; } = new();

    [JsonPropertyName("controls")]
    public List<ControlDef> Controls { get; set; } = new();

    [JsonPropertyName("sections")]
    public List<SectionDef> Sections { get; set; } = new();
}
