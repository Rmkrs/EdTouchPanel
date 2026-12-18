# ED Touch Panel (C# / .NET 10)

A configurable touchscreen "left hand" control panel for Elite Dangerous
that runs on your Samsung tablet over Wi-Fi, while your right hand stays
on your flight stick. It never touches your PC's window focus, so your
stick keeps working exactly as it does today (see "Why this design" at
the bottom).

Throttle, hardpoints, cargo scoop, landing gear, lights, silent running,
night vision, galaxy map, SRV handbrake, and a 4-way docking-thrust pad
are included by default and all fully configurable in `config.json` -
add, remove, or relabel controls there, no code changes needed.

## Why vJoy, in the end

We looked at three ways to actuate the game from the touch UI: vJoy (a
virtual joystick driver), synthetic keyboard input (`SendInput`, no
driver at all), and a custom microcontroller presenting as a real USB
HID joystick (also no third-party driver). All three would have worked
for the buttons. Where it mattered was the throttle: vJoy and the
hardware option both give a true continuous analog axis and are
resilient to a stray focus blip (the game just reads whatever level the
device is sitting at), while the keyboard route can only snap between
Elite Dangerous's fixed throttle presets and drops a keystroke entirely
if focus moves at the wrong instant. Between vJoy and rolling your own
hardware, vJoy wins on effort: it's the exact same trick without
needing a board and firmware, and its current build (BrunnerInnovation's
v2.2.2.0) is EV-certificate signed and passed Microsoft's driver
attestation program specifically for Windows 10/11 - not the unsigned
2019-era release its age might suggest.

## How it works

```
[Tablet browser]  <--WiFi/WebSocket-->  [ASP.NET Core app on your PC]  -->  [vJoy virtual joystick]  -->  Elite Dangerous
                                                    ^
                                                    |
                                           [Status.json from the game]
```

- You tap/drag on the tablet. The PC turns that into a vJoy axis/button
  change via a direct P/Invoke call into vJoy's native driver DLL.
  Elite Dangerous reads vJoy exactly like it reads your X-56 or HOTAS -
  it's just another joystick device to the game.
- A background service continuously reads the game's `Status.json` and
  pushes live state to every connected tablet, so buttons light up / the
  throttle bar reflects reality, not just what you last tapped.

## Project layout

```
EdTouchPanel/
  Program.cs             top-level bootstrap: DI, static files, /ws + /api endpoints
  PanelHub.cs             tracks connected sockets, routes actions <-> vJoy, broadcasts state, saves layout edits
  StatusPollService.cs    background loop that watches Status.json
  StatusReader.cs         Status.json Flags/Flags2/GuiFocus + plain fields -> named values
  JournalPollService.cs   background loop that tails the journal + watches NavRoute.json
  JournalReader.cs        journal events (nav target, jumps remaining, scanner target) -> named fields
  NavRouteReader.cs       NavRoute.json's final waypoint, for the distance-to-destination calc
  EdBindingsChecker.cs    read-only check against ED's own Custom.X.Y.binds file
  VJoy/VJoyNative.cs      P/Invoke declarations for vJoyInterface.dll
  VJoy/VJoyBridge.cs      mock-fallback wrapper around VJoyNative
  Models/ControlDef.cs    config.json's shape (ControlDef + ControlStateDef + SectionDef)
  config.example.json    the starting template - copied to config.json (elsewhere - see below) on first run only
  wwwroot/                the touch UI (served as-is to the tablet)
```

**Where config.json actually lives:** deliberately *not* next to the exe.
It's at `%LOCALAPPDATA%\EdTouchPanel\config.json` - your control layout, vJoy
assignments, and everything you've customized through the panel's own Edit
mode or by hand. The very first time the app runs anywhere, if there's
nothing there yet, it copies `config.example.json` to create one and never
touches it again after that, no matter how many times you rebuild or
replace the rest of the app's files afterward.

This used to live in the build output folder (`bin/Debug/net10.0/`) next to
the exe, which turned out to be a real problem: that folder is exactly the
kind of thing a Visual Studio "Clean Solution", switching build
configurations, or deleting `bin`/`obj` to unstick a broken build treats as
disposable - and wiping it silently destroyed a real, customized layout
with no way back (this actually happened - painfully). `%LOCALAPPDATA%` is
the standard Windows location for exactly this kind of per-user app data:
completely outside the project/build folder, so nothing short of
deliberately deleting it there can touch it - not a rebuild, not even
deleting and re-cloning the whole project folder. If you're upgrading from
an older version that still has a `config.json` sitting next to the exe,
the app copies it to its new home automatically the first time you run
this version - console output says so when it happens. The old file next
to the exe is left in place afterward, untouched, as a harmless spare -
it's just never read again from that point on, so double-check your
layout still looks right at its new location.

**Updating later:** every update to this app (a new zip, a `git pull`,
whatever) only ever touches code and `config.example.json` - never
`config.json`, wherever it lives. So updating never wipes out your own
layout, placements, or vJoy assignments - you can always safely pull in a
new version and rebuild without backing anything up first.

## Setup

### 1. vJoy - already done
You've installed **BrunnerInnovation/vJoy v2.2.2.0** and configured
Device 1 with 16 buttons (Windows' Game Controllers test panel showing
all 16 buttons and six axes confirms it's alive). Nothing further
needed here.

### 2. Install the .NET 10 SDK (or just the runtime, if only running the published exe)
https://dotnet.microsoft.com/download/dotnet/10.0 - .NET 10 is the
current LTS (released Nov 2025, supported into 2028).

### 3. Run it
From the `EdTouchPanel` folder:
```
dotnet run -c Release
```
It prints a URL like `http://192.168.1.23:8765`, and should now say
`vJoy mode: LIVE` rather than MOCK, since the driver's installed.

**Or ship it as a single .exe**, no .NET install needed on the target
machine at all:
```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
The result lands in `bin/Release/net10.0/win-x64/publish/EdTouchPanel.exe`
- copy that one file (plus `config.example.json` next to it, and the
  `wwwroot` folder) to wherever you want it to live, and just double-click
  it - it creates `config.json` at `%LOCALAPPDATA%\EdTouchPanel\config.json`
  the first time it runs (see "Where config.json actually lives" above -
  deliberately not next to the exe itself).

### 4. Connect the tablet
On the Samsung tablet, connect to the **same Wi-Fi network** as the PC,
open Chrome, and go to the URL the server printed. For a full-screen,
app-like feel: Chrome menu -> "Add to Home screen", then launch it from
there (hides the browser address bar).

If it won't load, check the PC's firewall - Windows will usually prompt
to allow the app through on first run; choose **Private networks**.

### 5. Bind the controls inside Elite Dangerous
Options -> Controls -> pick/duplicate a **Custom** preset -> for each
panel control, bind the matching vJoy input shown on the panel itself
(turn on Edit mode and tap a control's pencil badge - its edit form shows
its own `Button N` / `Axis X` - see "Adding your own controls" below). There's no
separate table to keep in sync any more; whatever the panel shows *is*
what you bind to in-game, because that's the same number the panel's own
editor wrote into `config.json`.

The starting layout this repo ships with binds like this, if you want a
reference while you're setting ED's side up for the first time:

| Panel control     | vJoy input      | Bind to this ED action                    |
|--------------------|-----------------|--------------------------------------------|
| Throttle           | Axis X          | Throttle Axis                               |
| Flight Assist      | Button 1        | Flight Assist Toggle On/Off                 |
| Hardpoints         | Button 2        | Deploy Hardpoint Toggle                     |
| Cargo Scoop        | Button 3        | Cargo Scoop Toggle                          |
| Landing Gear       | Button 4        | Landing Gear Toggle                         |
| Lights             | Button 5        | Ship Spotlight Toggle                       |
| Silent Running     | Button 6        | Silent Running Toggle - **unconfirmed, see below** |
| Night Vision       | Button 7        | Night Vision Toggle                         |
| Galaxy Map         | Button 8        | Galaxy Map Open/Close                       |
| SRV Handbrake      | Button 9        | Buggy Handbrake Toggle (yes, ED's own internal name really is spelled "AutoBreakBuggyButton") |
| Up / Down / Left / Right | Buttons 10-13 | Up Thrust / Down Thrust / Left Thrust / Right Thrust - **not on the physical X-56 either, see below** |
| Boost / Honk       | Button 14       | **Both** "Boost" and "Discovery Scan (Honk)" - bind the same vJoy button to both ED actions, same as the physical throttle button does |
| Next Page          | Button 15       | **Both** "Cycle Next Page" and "FSS: Tune Radio Right" |
| Prev Page          | Button 16       | **Both** "Cycle Previous Page" and "FSS: Tune Radio Left" |
| System Map         | Button 17       | System Map Open/Close                       |
| Supercruise        | Button 18       | Supercruise                                 |
| Hyperspace         | Button 19       | Hyperspace                                  |
| Heatsink           | Button 20       | Deploy Heat Sink Launcher                   |
| Next Fire Grp      | Button 21       | Cycle Fire Group Next                       |
| Prev Fire Grp      | Button 22       | Cycle Fire Group Previous                   |
| Enter FSS          | Button 23       | Enter FSS Mode (Full Spectrum Scanner)      |
| Next Jump          | Button 24       | Select Next Jump/Route System                |
| Next Panel         | Button 26       | **Both** "Cycle Next Panel" and "SAA: Next Genus" (surface scanner signal cycling) |
| Prev Panel         | Button 27       | **Both** "Cycle Previous Panel" and "SAA: Previous Genus" |

All 27 assignments above (except Silent Running, flagged) were confirmed
by directly parsing your actual `Custom.4.2.binds` file - not guessed from
the reference card images - so the ED action names are exact matches for
your bindings, not approximations. A few rows genuinely bind **two**
different ED actions to the one vJoy button, because that's exactly what
your physical X-56 already does on that same key (context-sensitive: one
meaning in normal flight, a different one in FSS/SAA mode) - ED allows
binding one input to multiple actions, so just repeat the bind step for
both listed actions when you get to those rows.

Two things below are flagged rather than silently decided - read them
before wiring up Silent Running and the Up/Down/Left/Right thrust buttons.
("75% Throttle" used to be in this table too, bound to Button 25 - it no
longer needs any ED keybind at all, so Button 25 is free again. See
"The 75% throttle problem" below for how it works now instead.)

- **Silent Running (Button 6)**: your bindings file has no action
  anywhere with "silent" in its name, on any device - I checked twice.
  The only unclaimed button near where Silent Running normally sits on
  an X-56 throttle is an action called `ToggleButtonUpInput` on Throttle
  Joy_6, which is a suspiciously generic name for it to have if that's
  really what it is. I can't confirm this one from the file alone -
  please check in ED itself (Options -> Controls -> search "Silent
  Running") and let me know what it's actually bound to, so Button 6 can
  be corrected if needed.
- **Up/Down/Left/Right thrust (Buttons 10-13)**: these were already in
  the panel from earlier, one discrete button per direction. Your real
  X-56, though, uses two **continuous analog axes** for this
  (`VerticalThrustRaw` on Throttle RY, `LateralThrustRaw` on Throttle RX)
  - not four separate button presses, and none of those four vJoy buttons
  are bound to anything on your physical stick at all right now. Two
  options: keep the four buttons as-is (simpler, but coarser than true
  analog thrust), or I add two small vertical/horizontal slider controls
  driving vJoy axes instead (matches your physical setup, but is a bigger
  UI change than a button). Let me know which you'd prefer.

Buttons 28-32 on the vJoy device are spare - configured but unused, so
adding a control later doesn't mean reopening vJoyConf again right away.
Past that, reopen vJoyConf and raise "Number of Buttons" - non-destructive,
existing bindings stay intact.

**After any vJoyConf change (raising the button count, adding an axis,
etc.), restart EdTouchPanel itself**, not just ED. The app only claims
("acquires") the vJoy device once, when it starts up - it has no way of
knowing vJoyConf reconfigured the device underneath it, so it keeps
using whatever button/axis count the device had at that moment. Until
you restart it, presses on any button past the *old* count come back as
"vJoy rejected SetBtn(...)" warnings in the console, even though ED and
tools like Windows' own Game Controllers panel see the new, correct
count just fine (they always ask the driver fresh, they don't have a
stale reference like our own process does). ED itself doesn't need to
be closed for this - it isn't involved in vJoy's device configuration at
all, only in reading whichever bindings you've set up.

This one manual bind-per-control step in ED can't be removed without our
app writing to your bindings file directly, which we deliberately don't
do (see "Why the app doesn't write ED's bindings file" below) - but it's
a one-time thing per control, not something you'll be redoing.

### 6. Play in Borderless/Windowed mode
Not strictly required by this setup, but still good practice: run
Elite Dangerous in **Borderless Windowed** rather than exclusive
Fullscreen. It has nothing to do with the panel (which never steals PC
focus anyway, see below) - it's just generally the safer mode for
running any second app/monitor alongside the game.

## Adding your own controls

Everything below lives on the normal panel view itself, as a single toggle
button in the corner - there's no separate full-screen "Edit Layout" page
any more; the panel underneath is always visible while you're changing it.
Every change saves immediately and pushes to every connected tablet right
away, no separate "Save" step.

### The pencil icon: Edit mode
Turn on Edit mode and every control gets three things at once: a small
pencil badge in its top-left corner, a drag layer covering the rest of it
with a resize handle in its bottom-right corner, and a live green ✓ / red ✕
binding-status badge in its top-right corner (see "Live binding status"
below) - except a read-only "readout" tile (see "Readout controls" below),
which has no vJoy button or axis to check in the first place, so it only
gets the pencil and drag/resize, no binding badge. These used to be
separate toggles - one for adding/editing/deleting controls, one for
dragging them around, one for checking ED bindings - but they were never
really used independently of each other, so they're one switch now.

Tap a control's pencil badge and its edit form opens - type, label, which
vJoy axis/button it uses, and feedback field where that applies. Saving
writes straight back to `config.json` on the PC, because the number you
see in the editor *is* the number that gets saved and is exactly what you
then bind to in ED.

There's no "id" field to fill in - that was always just an internal key
(what a WebSocket message routes on, what `config.json` uses to identify a
control), never something you should have had to think up yourself. A new
control gets one generated from its label automatically the moment you
save; editing keeps a control's original id even if you rename its label
afterward, so nothing already pointing at it - a running WebSocket
message, `config.json` itself - gets invalidated mid-edit.

For a toggle/momentary control's vJoy button, the form doesn't ask you to
type a number at all - it's a dropdown, populated live from however many
buttons vJoyConf currently has configured on the device (queried straight
from vJoy itself, so it's never out of date with a "Number of Buttons"
change the way a fixed hint in the UI would be). Any button already used
by another control shows right there in the list ("Button 12 - used by
Heatsink") so you can see at a glance what's genuinely free without going
and checking `config.json` by hand - it doesn't stop you picking an
already-used one if you actually want two controls doing the same thing,
it's just there so you know. Opening the form to add a brand new control
pre-selects the lowest free button automatically; editing an existing
control pre-selects its own button (and, correctly, doesn't call that its
own "used by" control).

While Edit mode is on, a small toolbar also appears with two more buttons:
  - **+ Add Control** opens the same edit form for a brand new control -
    give it a label and a type, same as editing an existing one (no id to
    make up, see below). Placement isn't asked for here at all: a new
    control just lands on the first free 1x1 cell, and you drag it wherever
    you actually want it afterward (below) - turned out to be much less
    fuss than choosing a spot up front.
  - **⊞ Grid Size** opens a small "Rows x Columns" form for the panel's
    overall grid (12x10 out of the box). Shrinking it so an existing
    control would no longer fit is rejected with an error rather than
    silently displacing anything.

An existing control's edit form also has a **Delete** button - tap it once
and it turns into "Confirm Delete?" for a few seconds; tap again within
that window to actually remove it, or leave it alone and it reverts back
to "Delete" on its own. That's the safety net against a single accidental
tap removing a control you meant to keep.

The editor refuses to save if two controls claim the same vJoy button,
overlap on the grid, or a control is missing a label - the exact class of
silent mismatch that used to be easy to introduce by hand-editing JSON.
Two controls sharing the same vJoy axis is fine, though, and expected -
that's exactly how an Axis Preset (below) is meant to be set up.

Placement itself isn't decided from this form any more - see move/resize
just below, which replaced the old tap-two-corners picker entirely because
dragging turned out to just be easier.

### Move and resize by hand
The same Edit mode toggle also covers this - drag anywhere on a control's
body (not its pencil badge) to move it. It snaps to whole grid cells as
you go, and simply won't move onto a cell another control already occupies
(a brief red outline while you're over one shows it's rejecting the drop);
let go on an open spot and it saves immediately. Drag the corner handle
instead to resize it, same snapping and overlap rule, top-left corner
staying put while the bottom-right one follows your finger. This is the
only way to reposition or resize a control now, new or existing alike -
see just above for how a brand new control gets its starting spot.

### Sections: grouping controls into labeled boxes
A section is a titled container box you can place on the grid alongside
your controls - "Navigation", "Weapons", whatever grouping makes sense to
you. Add one with the "+ Add Section" toolbar button (right next to "+ Add
Control") in Edit mode; it lands on the first open area with room for a
default 4x4 box, then you resize/move it exactly like a control - drag its
title bar to move the whole box (and everything in it) at once, drag its
corner handle to resize it. Its own pencil badge opens a tiny form for just
a label and delete, since nothing about vJoy/game data applies to the box
itself.

Putting a control inside a section is drag-only, same physical motion as
moving it anywhere else: drag a control's body onto a section's box and it
becomes a member from that point on, following the section around
afterward - you'll see the box's border light up green while you're
hovering over it as a "drop here" cue. Drag a member back out onto open
grid space to release it again. A section can't be shrunk smaller than
whatever's currently inside it (that resize is simply rejected, same as any
other invalid drag), and deleting a section never deletes its members -
they're handed back to the overall grid at whatever position they were
last in, so it's always safe to delete a container without losing what was
in it.

This replaces the old free-text "group" field on a control (which was
purely cosmetic, just a note-to-self) - a section is the same "these things
belong together" idea, just one that actually keeps everything moving as a
unit.

### Slider orientation and label position
An `"axis"` slider's pencil form has two more options, right below
Spring-loaded: **Orientation** (Vertical, the original drag-up/down look,
or Horizontal - drag left/right instead, for a throttle mounted sideways
along an edge of the layout) and **Label position**, which swaps which end
of the track the title and the live % readout each sit at. They default to
today's look (vertical, label at the top) so nothing about an existing
layout changes on its own.

Label position exists for a specific, physical reason: if your thumb
always approaches a slider from the same end (say, from the bottom, on a
tablet propped up in front of you), whichever readout lives at that end is
covered by your own hand for as long as you're actually dragging - so
however precisely the slider is responding, you can't see the number while
you do it. Flipping Label position moves the % readout to the *other* end
- out from under your thumb - and the title just goes along for the ride to
whichever end it left behind. Same idea for a horizontal slider: pick
whichever side your thumb doesn't come from.

### States: context-dependent labels/bindings
A control's pencil form can now hold more than one "version" of itself,
tied to what's actually happening in the game right now - so one physical
button stays in exactly the same spot on the panel, but shows a different
label and fires a different vJoy button (or drives a different axis
preset value) depending on the live game state. The motivating case: a
button that fires "Chaff" normally, but shows "Retract Hardpoints" and
fires a different button while hardpoints are actually deployed - or
"Open Galaxy Map"/"Close Galaxy Map" on the same key, depending on whether
it's already open. The layout stays compact and nothing ever moves; only
what's printed on the button and what it does when tapped changes.

Only meaningful for **toggle**, **momentary**, and **axis_preset** - a
live **axis** slider switching which physical axis it drives mid-drag
would be actively dangerous, and a **readout** has no binding to switch
in the first place, so neither type offers a States section at all.

In the editor, opening a control that supports states shows a small tab
bar above the usual Label/binding fields - "Base" plus one tab per state,
plus a trailing "+ Add State". Switching tabs re-fills the *same* fields
below with whichever tab's own values - a state is just the base
control's own shape, with a condition attached and only the fields that
actually differ filled in (typically just the label, plus one vjoy_button
or set_axis_value). Add a state, pick which live field it should watch
and what value counts as a match (a boolean field like `supercruise` or
`hardpoints_deployed` against true/false, or an enum field like
`gui_focus_name` against one of its named values - e.g. `galaxy_map`), set
the label/binding this state should use instead, and save. "Delete this
state" on a state's own tab removes it. States are checked top-to-bottom;
the first one whose condition matches wins, and the control's own
Label/binding are used whenever none of them do (or the list is empty).

Two things worth understanding about how this actually resolves, since
the same check runs in two different places for two different reasons:
  - **What actually fires is always resolved server-side, fresh, at the
    instant you tap** - the C# app re-checks every state's condition
    against its own live, current copy of the game state right inside the
    button-press handler, completely independent of whatever the tablet
    happens to be displaying at that moment. A tablet that's a network
    tick behind (its label hasn't caught up to a state change yet) can
    never cause the *wrong* thing to fire - worst case it's tapped a
    moment before its label visually updates, and the button does exactly
    what its (about-to-catch-up) label was about to say.
  - The **label you see** is a separate, purely cosmetic client-side
    check, re-evaluated every time the tablet receives a live-state update
    - it exists only so the button's text is right *before* you tap it,
    not to decide what happens when you do.

The raw config.json shape, for hand-editing: a control gets an optional
`"states"` array, each entry `{ "id", "when_field", "when_value", "label",
... }` where every field except the condition (`when_field`/`when_value`)
is nullable and means "inherit the base control's own value" when left
out. An `"axis_preset"` state may set `"label"`, `"set_axis_value"`, and
`"fire_on_release"` (never `"vjoy_button"` - that would mean switching
which physical axis is affected, which states don't do); a `"toggle"` or
`"momentary"` state may set `"label"`, `"vjoy_button"`, `"feedback"`, and
`"invert_feedback"` (for `"toggle"` only, also `"fire_on_release"`; never
`"vjoy_axis"`/`"set_axis_value"`). `"when_field"` is any key from the same
live game-data dict a `"feedback"` or readout `"data_field"` already
refers to - not restricted to the editor's own curated dropdown list. A
state's `"vjoy_button"`, if different from its own control's base one,
is checked for uniqueness the same as every other button in the layout -
restating the control's own already-claimed button is fine (that's a
no-op, not a conflict), but claiming one that belongs to a different
control (or a different state) is rejected the same as any other
duplicate-button save.

### Template labels: live game data inside a label/title
Any label - a control's, or a section's title - can embed a live game-data
value directly in its text with `{field_name}`, e.g. a control labeled
`Map mode {gui_focus_name}` renders on the panel as `Map mode galaxy_map`
once a `GuiFocus` value comes in, and keeps itself current from then on,
the same way a state's label switches or a readout tile updates - just
inline, in text you write yourself, rather than needing a dedicated
control. This works identically for a control's own Label field and for a
section's title, and it composes with States: a state's own label can
itself contain a `{field_name}` template (e.g. the "Chaff"/"Retract
Hardpoints" button above could instead read "Deploy {gui_focus_name}").

`{field_name}` is any key from the same live game-data dict a `feedback`,
readout `data_field`, or a state's `when_field` already reads from - not a
separate, smaller list. If the field hasn't been seen yet this session (ED
isn't running, or that particular event/flag hasn't fired since launch) or
its current value is `null`, the template is left as the literal
`{field_name}` text rather than going blank - that reads as "still waiting
on data" (or "you mistyped the field name"), not as something broken. A
boolean field renders as `true`/`false`; anything else renders as
whatever `ToString()` on its JSON value looks like (a number, or a plain
string like a system name).

While editing a Label field (control or section), a hint just underneath
it shows either the plain how-to tip, or - once the text you've typed
contains a `{...}` - a live "Preview right now" of what it would actually
render as, using whatever this tablet last heard over the websocket. This
is purely a preview for your own benefit while typing; it has no effect on
what gets saved.

Like everything else on this page, this is entirely client-side and
cosmetic - `config.json` stores the raw `"Map mode {gui_focus_name}"` text
verbatim, and the C# app never looks inside a Label string at all. Nothing
about *what a control does when pressed* is affected by a template in its
label - only what's printed on it.

### Live binding status
Part of the same Edit mode toggle now (it used to be its own separate
checkmark icon) - every control gets a small green ✓ or red ✕ badge in its
top-right corner, and it re-checks automatically every few seconds against
whichever `Custom.X.Y.binds` file Elite Dangerous wrote most recently -
telling you whether ED currently has *anything* bound to that control's
vJoy input. It never writes anything. The idea is to turn on Edit mode,
tab into ED, work through binding whichever buttons are still red, and
watch them turn green on their own as you go - the pencil badges and
drag/resize handles are right there at the same time if you also want to
add a control or move something while you're at it. It's deliberately just
green/red for now, not a green/orange/red mismatch check - it can tell you
*whether* something is bound, but not yet whether it's bound to the
*right* thing, since that needs config.json to also record which ED
action each control is supposed to end up bound to (not just its vJoy
number), which isn't there yet.

A couple of things worth knowing about either version of this check:
  - It can only tell you about bindings that already exist. It can't tell
    the panel which button to press while you're still in ED's own "press
    a button to bind" screen - that number has to already be decided
    (that's what config.json / the editor is for). See "Why the app
    doesn't auto-discover ED's bindings" below for why this direction
    doesn't work the other way around.
  - The slider axes (`SL0`/`SL1`) are translated to ED's `Joy_UAxis` /
    `Joy_VAxis` as a best-effort guess, flagged as such in the UI - X, Y,
    Z, RX, RY, RZ are confirmed directly from a real bindings file, the
    sliders aren't. If it says "not bound" for a slider axis you know you
    *did* bind, that's most likely why - the raw action name shown for
    anything it does find is always the ground truth either way.

### Readout controls: live game data on the panel
A fifth control type alongside axis/axis_preset/toggle/momentary -
`"readout"`. It's read-only: no vJoy button or axis at all, nothing you can
tap, just a small tile that displays one live game-data field and updates
itself the moment that field changes, same as everything else on the panel.

Picking it in the editor shows one dropdown - "Data field to display" -
listing everything currently available:

  - **Navigation** (from the journal + `NavRoute.json`, not Status.json -
    see below): current system, current destination, the plotted route's
    target system, jumps remaining (an exact count straight from the game,
    not an estimate), and distance to destination in light-years (computed
    from the ship's and destination's real positions - also exact, just not
    something the game hands you directly, so this app does the math).
  - **Scanner target** (also from the journal): whatever ship you currently
    have locked with your scanner - its type, the pilot's name and rank,
    shield/hull percentage, faction, legal status, and bounty. Fields fill
    in progressively as your scanner completes each stage, same as the
    game's own HUD, and clear back to "-" the moment you lose the lock.
  - **Ship vitals** (from Status.json): credit balance, main tank fuel,
    reservoir fuel, cargo mass, current firegroup, legal state (Clean,
    Wanted, Hostile, ...), and the active GUI panel/screen (galaxy map,
    system map, station services, ...).
  - **Surface/on-foot** (from Status.json, only populated while actually
    on a planet surface or on foot): current body name, heading, altitude,
    and - on foot only - oxygen, health, temperature, gravity, and
    selected weapon.

Unit and decimal places are picked automatically from whichever field you
choose (light-years to 1 decimal, percentages with none, credits as a bare
number, etc.) - there's nothing else to configure. A field with nothing to
show yet (no scanner lock, no route plotted, journal tailing only just
started and hasn't seen a position update this session) reads "-" rather
than a blank or stale value.

One real limitation, worth knowing up front: **a literal "time to
destination" isn't something Elite Dangerous exposes anywhere** - not in
Status.json, not in the journal. The cockpit HUD renders it from the flight
computer's own internal simulation, which never gets written to a file, so
there's no live number to read the way there is for jumps-remaining or
distance. Distance-in-ly and jumps-remaining are both real, exact numbers;
an ETA would have to be a self-computed estimate extrapolated from typical
jump duration, and this app deliberately doesn't add one - showing a
fabricated number next to genuinely exact ones would be easy to mistake for
something the game actually told you.

Where the data itself comes from: `JournalReader.cs` tails Elite
Dangerous's `Journal.<timestamp>.log` (an ever-growing event log, separate
from Status.json's live snapshot) for the handful of events that carry
navigation and scanner data - `FSDTarget`, `FSDJump`, `Location`,
`NavRouteClear`, `ShipTargeted` - and `NavRouteReader.cs` watches
`NavRoute.json` (written whenever you plot a route on the galaxy map) for
the plotted route's final waypoint. `JournalPollService.cs` combines the
two into the distance-in-ly figure and broadcasts anything that changed,
the same way `StatusPollService.cs` already did for Status.json - just on
its own slower poll (800ms; none of this changes anywhere near as often as
Status.json does, so polling it every 200ms would be pure waste).

### Body intel: which planets in this system are worth mapping
A sixth control type - `"body_list"`. Unlike every other control, it isn't
bound to a single field or a single vJoy input at all: it's a small panel
that answers "which planets in the system I'm in right now are actually
worth flying to and DSS-mapping" - the same job a separate tool like Elite
Observatory does - listed alphabetically, with a green check in front of
whichever ones you've already mapped, so you're never re-scanning the list
from the top just to find the one you haven't done yet.

**"Worth mapping" is a fixed, simple rule, not a credit-value estimate:** a
body qualifies the moment its class/terraform state is first revealed - the
FSS discovery scan already carries this in its `Scan` journal event, you
don't need to fly there or use the DSS just to find out a body qualifies -
if it's **terraformable**, or if it's one of the three body types that are
always high-value regardless of terraforming: an **Earth-like world**,
**water world**, or **ammonia world**. Everything else (the large majority
of bodies in most systems) never makes the list at all.

**"Mapped" is a separate, later signal** - the journal's `SAAScanComplete`
event, which fires exactly when you finish a full DSS surface scan of a
body, however you did it (probes or the composition scanner up close).
Nothing else marks a body mapped - in particular, this is about whether
*you* mapped it this playthrough, not Elite Dangerous's own galaxy-wide
"has anyone ever mapped this" flag, which a body can already have set from
another commander entirely and says nothing about your own checklist.

The panel widget itself has no fields to configure beyond placement and a
Label - which, like any other control's, can be a [template](#template-
labels-live-game-data-inside-a-labeltitle), so a title like `Bodies:
{nav_current_system}` stays correct as you travel without you ever touching
it again. Its content - which bodies, and whether each is checked off -
comes entirely from the server, live, the same way a readout's value does.

**This remembers what you've found between play sessions, not just within
one** - unlike everything else this app tracks. A small cache file
(`body_intel.json`, next to `config.json` in the same per-user app-data
folder) accumulates worth-mapping bodies as you discover them, system by
system, across as many sessions as you like, so flying back through an
already-explored system still shows its bodies rather than looking freshly
unscanned. It's cleared only by an explicit **Reset** button built into the
widget itself (same double-tap "Confirm Reset?" safety as the edit form's
Delete button) - the intended rhythm is: explore for a while, sell the
exploration data at a station's Universal Cartographics contact, tap
Reset, and the list starts clean for the next trip, matching what the game
itself just did with your banked discoveries.

One honest limitation: this only knows about a system from the moment you
first FSS-scan it (or re-scan it) **while this app has been running and
tailing the journal** - it doesn't read Elite Dangerous's own historical
"have I been here before" records, and it doesn't scan old journal files
from previous sessions at startup either (deliberately - that would mean
reading potentially years of logs just to start up). A system you fully
mapped weeks ago, before you ever installed this feature, looks unscanned
until you fly through it again.

### Alert banners: a tile that lights up when something's wrong
A seventh control type - `"alert"`. Blank and dim most of the time; the
instant one live game-data field equals one value you picked, it flashes
red with its Label text and keeps pulsing until the condition stops being
true again. No vJoy button or axis, nothing to tap - purely a warning
light, e.g. "⚠ IN DANGER" while `in_danger` is true, or "⚠ INTERDICTED!"
while `being_interdicted` is true.

Picking it in the editor shows "Light up when" - a field/value pair, the
exact same picker a control [state](#states-context-dependent-labelsbindings)'s
own "Active when" condition uses (any boolean flag
`StatusReader.cs` produces - `in_danger`, `being_interdicted`, `low_fuel`,
`overheating`, and everything else in that list - or `gui_focus_name`/
`legal_state` matched against one of their named values). The Label field
is what the banner actually shows once lit, and - like any other control's
- can be a [template](#template-labels-live-game-data-inside-a-labeltitle),
so e.g. `⚠ {legal_state}` could show the actual legal-state text rather
than a fixed word.

Since it's just placement plus a single condition, reusing exactly the
same live-state dictionary every other control already reads from, wiring
up a new one is entirely a config.json/editor change - nothing new was
needed anywhere server-side to add `low_fuel` or `overheating` warnings
alongside the danger/interdiction ones, and the same is true for whatever
boolean flag you want a banner for next.

### Status.json decode coverage
`StatusReader.cs` now decodes everything either of the two reference specs
document (see that file's own header comment for links and unconfirmed-bit
caveats) - not just the subset the original build needed. This matters
for both `"feedback"` (a toggle/momentary lighting up to match a live
flag) and a state's `"when_field"` (see "States" above): anything listed
here is a valid value for either.

  - **`Flags`** (32 bits, ship/SRV flight state) - all 32 are decoded:
    docked, landed, landing_gear_down, shields_up, supercruise,
    flight_assist_off, hardpoints_deployed, in_wing, lights_on,
    cargo_scoop_deployed, silent_running, scooping_fuel, srv_handbrake,
    srv_turret_view, srv_turret_retracted, srv_drive_assist,
    fsd_mass_locked, fsd_charging, fsd_cooldown, low_fuel, overheating,
    has_lat_long, in_danger, being_interdicted, in_main_ship, in_fighter,
    in_srv, hud_analysis_mode, night_vision,
    altitude_from_average_radius, fsd_jump, srv_high_beam.
  - **`Flags2`** (on-foot/multicrew/thermal state - previously unparsed
    entirely) - on_foot, in_taxi, in_multicrew, on_foot_in_station,
    on_foot_on_planet, aim_down_sight, low_oxygen, low_health, cold, hot,
    very_cold, very_hot, glide_mode, on_foot_in_hangar,
    on_foot_social_space, on_foot_exterior, breathable_atmosphere,
    telepresence_multicrew, physical_multicrew, and
    fsd_hyperdrive_charging. Two further bits (supercruise_overdrive,
    supercruise_assist) are read defensively but appear on only one of
    the two reference specs - treat them as unconfirmed until seen live.
  - **`GuiFocus`** (previously read raw, now also named) -
    `"gui_focus_name"` is one of: no_focus, internal_panel,
    external_panel, comms_panel, role_panel, station_services,
    galaxy_map, system_map, orrery, fss_mode, saa_mode, codex.
    `"map_open"` (used by the shipped galaxy-map button's feedback) is a
    small derived convenience on top of this - true whenever
    `gui_focus_name` is `galaxy_map`, `system_map`, or `orrery`, unchanged
    from before this decode pass.
  - **Plain fields, not previously read at all**: `fire_group`,
    `legal_state`, `nav_destination_system`/`nav_destination_body` (the
    raw `Destination.System`/`Destination.Body` ids, distinct from the
    already-existing `nav_destination_name`), `latitude`/`longitude`/
    `heading`/`altitude`/`body_name`/`planet_radius` (surface flight),
    and `oxygen`/`health`/`temperature`/`gravity`/`selected_weapon`
    (on-foot). All optional/defensive - absent (not just `null`) on any
    Status.json that doesn't currently carry them, same as everything
    else this app reads.

### The manual way: editing config.json directly
Still there if you'd rather - the editor just reads and writes the same
file. Top-level `"grid": { "rows": 12, "cols": 10 }` sets the grid size.
Each control needs `"grid_row"`, `"grid_col"` (1-based, top-left cell)
and `"grid_row_span"` / `"grid_col_span"` (defaults to 1 each) - the app
refuses to start two controls on overlapping cells. Beyond that, each
control is one of:

Top-level `"sections"` is a list of labeled boxes (see "Sections" above),
each `{ "id", "label", "grid_row", "grid_col", "grid_row_span",
"grid_col_span" }` - same 1-based placement convention as a control, and
likewise checked for overlap against every other section and every control
that isn't one of its own members. A control opts into a section with
`"section_id"` (matching a section's `"id"`) - when set, that control's own
`"grid_row"`/`"grid_col"` are read relative to the section's own top-left
corner instead of the overall grid, and bounded by the section's size
rather than the whole grid's. Leave `"section_id"` out (the default) for a
control that sits directly on the overall grid, exactly as before sections
existed.

- **`"type": "axis"`** - a slider, sends 0.0-1.0 continuously.
  Needs `"vjoy_axis"` (`"X"`, `"Y"`, `"Z"`, `"RX"`, `"RY"`, `"RZ"`,
  `"SL0"`, `"SL1"`). Optionally `"spring_return": true` - the slider snaps
  back to 0 the instant you let go instead of staying wherever you left it,
  mimicking a spring-loaded lever on a real throttle housing. Optionally
  `"orientation"` - `"vertical"` (default, drag up/down) or `"horizontal"`
  (drag left/right). Optionally `"label_position"` - `"start"` (default:
  Label at the top for vertical, left for horizontal - today's look) or
  `"end"` (bottom/right). The live % readout always takes whichever end the
  Label *isn't*, so this one setting swaps both at once - useful when your
  thumb drags in from the same end the % readout used to live at, hiding it
  the whole time you're actually dragging. Editor form calls this "Label
  position" and shows it as Top/Bottom or Left/Right depending on whichever
  Orientation is picked, since "start"/"end" alone doesn't say which side
  without also knowing the orientation.
- **`"type": "axis_preset"`** - a plain tap button that sets an axis
  directly to a fixed value, no ED keybind involved at all. Needs
  `"vjoy_axis"` (same axis names as above - normally the *same* axis an
  `"axis"` control elsewhere in the layout is already driving, since the
  whole point is to push that same physical axis to a preset value) and
  `"set_axis_value"` (0.0-1.0). See "The 75% throttle problem" below for
  why this exists and how it's different from a real toggle/momentary.
  Optionally `"fire_on_release": true` - see below. Optionally
  `"states"` - see "States" above.
- **`"type": "toggle"`** - a tap sends a brief press+release "keypress"
  pulse to vJoy (matching how ED toggle bindings expect input).
  Needs `"vjoy_button"` (a plain number in the JSON - the editor's own
  form shows this as a dropdown built from vJoy's live button count
  rather than a number you type, see "The pencil icon: Edit mode" above; the
  shipped config now uses 1-27, so vJoyConf's "Number of Buttons" needs
  raising to at least that many, 32 gives you some headroom).
  Optionally `"fire_on_release": true` on either `"toggle"` or
  `"axis_preset"` - instead of firing the instant you touch it, the
  control arms silently while held (a highlight shows it's primed) and
  only actually fires - the button pulse, or the axis preset - the
  moment you let go. Useful for anything you want to time precisely: hold
  it down, watch for the right moment, then release to fire, rather than
  it going off the instant you tap.
  Optionally `"feedback"`: the name of a boolean field produced by
  `StatusReader.cs` (see "Status.json decode coverage" above for the full
  list) to light the button up when that's true. Add `"invert_feedback":
  true` if the feedback flag means the opposite of "on" (this is used for
  Flight Assist, since the game's flag is literally "Flight Assist is
  OFF"). Optionally `"states"` - see "States" above.
- **`"type": "momentary"`** - held only while touched (press on
  touch-down, release on touch-up). Needs `"vjoy_button"`. Give the four
  directions of a docking-thrust pad their own `grid_row`/`grid_col` in a
  plus shape - there's no dedicated "D-pad" concept any more, it's just
  four ordinary momentary controls placed next to each other. Optionally
  `"states"` - see "States" above.
- **`"type": "readout"`** - read-only, no vJoy button or axis at all. Needs
  `"data_field"` (which live game-data field to display - see "Readout
  controls" above for the full list and where each one comes from).
  Optionally `"unit"` (a cosmetic suffix like `"ly"` or `"CR"`) and
  `"decimals"` (numeric fields only) - the editor's form sets both of these
  for you automatically from whichever field you pick, so you'd only touch
  them by hand here.
- **`"type": "body_list"`** - read-only, no vJoy button or axis, no other
  fields at all beyond placement and `"label"` - see "Body intel" above.
  Its content comes entirely from live "bodies" broadcasts, never anything
  stored on the control itself.
- **`"type": "alert"`** - read-only, no vJoy button or axis. Needs
  `"when_field"` and `"when_value"` (the same field-equals-value condition
  a state's `"when_field"`/`"when_value"` uses, see "States" above) - the
  banner lights up with its `"label"` text exactly while that condition
  holds, and stays blank/dim otherwise. See "Alert banners" above.

If you go past however many buttons vJoyConf currently has configured,
reopen it and raise "Number of Buttons" - non-destructive, your existing
bindings stay intact.

## Why the app doesn't auto-discover ED's bindings

The original idea for this feature was to have the app read ED's
`Custom.X.Y.binds` file and figure out on its own which vJoy button/axis
each control should use - no `vjoy_button` numbers in `config.json` at
all. It doesn't work: to bind something in ED, you press whatever the
panel sends *while ED's controls screen is watching for it* - so the
panel has to already know the number at that exact moment. Reading the
file can only tell you about bindings that already exist; it can't tell
you what to press to create one that doesn't exist yet. Whichever side
decides the number has to decide it before any binding exists, and ED's
own capture flow requires that to be our side.

So the number has to live somewhere as the fixed source of truth, and
that's what the panel's own pencil/add-control editor is for - it's the
one place the number gets decided, visibly, instead of being buried in a
hand-edited JSON file with a separate README table that can silently
drift out of sync. "Live binding status" (above) is the other half:
read-only confirmation, after the fact, that what you bound in ED actually
matches what the editor expects.

## Why the app doesn't write ED's bindings file

The other way to remove the manual per-control bind step in ED would be
for the app to write the vJoy binding into `Custom.X.Y.binds` directly,
skipping ED's capture screen entirely. Deliberately not doing this: it
means code we wrote edits your live game config automatically, and we've
already seen first-hand (see "About the throttle feedback" section
history / your own backed-up Bindings folder) that a mismatched preset
can silently overwrite bindings you care about. It's not off the table
if you ever want it, but it's a bigger, riskier change than anything
else in this app and should be a deliberate decision with real
safeguards (backup-before-write, only ever touching the Secondary slot
for actions we manage, a diff shown before applying) - not something to
bolt on quietly.

## About the throttle feedback specifically

Elite Dangerous's `Status.json` does not publish a literal throttle
percentage - so the throttle bar reflects the value the panel itself
last sent, not a read-back from the game. In practice this is a
non-issue for manual flying, since the panel is the only thing setting
that axis. The one case where it can drift from what's actually
happening is if something else takes over your throttle (Supercruise
Assist, a docking computer) - `StatusReader.cs` does expose those flags
(see `supercruise`, `docked`), so it's straightforward to have the UI
show "auto-pilot has control" in that case if you want to extend it;
it's just not wired up by default.

## The 75% throttle problem (and "axis_preset" in general)

An early version of "75% Throttle" was bound in ED to a "Set Speed 75%"
preset action - press it and the ship's actual speed snaps to 75%, no axis
movement involved at all. But per the section above, the panel's own
throttle slider only ever shows whatever the panel itself last set the
vJoy axis to - so without help, pressing that button would change your
real in-game speed while the slider on the panel just sat there, now
showing the wrong thing. The first fix was a toggle/momentary control that
also carried a `sets_throttle_to` value, faking the slider in sync with
whatever ED's preset action did. It worked, but it never sat right: it
needed its own separate ED keybind *and* a client-side assumption about
what that keybind does, two things that had to agree with each other by
hand.

The cleaner fix, and how it works now: **`"type": "axis_preset"`** is a
plain tap button that sets a vJoy axis directly to a fixed value -
`"75% Throttle"` just targets the *same* `"vjoy_axis"` the real throttle
slider drives (`"X"`), with `"set_axis_value": 0.75`. Tapping it pushes
that axis straight to 75%, exactly the way a physical detent on a real
throttle housing would - Elite Dangerous just sees the axis move, because
that's all a detent ever was in the first place. **There's no ED keybind
at all involved any more** - nothing to press-to-bind in ED's controls
screen, nothing that can drift out of sync with what the panel assumes,
and the axis update broadcasts to every connected tablet's slider exactly
like a real drag would. Add as many of these as you like, all sharing the
same axis (25%, 50%, 100%, Full Stop, ...) - the editor deliberately
allows more than one control on the same `vjoy_axis` for exactly this
case. The pencil/add-control edit form's Type dropdown has "Axis Preset"
for adding one yourself.

## Why P/Invoke straight into vJoyInterface.dll, and not the vendor's C# wrapper

vJoy's SDK ships a `vJoyInterfaceWrap.dll` that's meant to save you from
writing P/Invoke declarations yourself. It's a C++/CLI "mixed-mode"
assembly built for the classic .NET Framework CLR, though, and
assemblies like that generally don't load inside modern .NET
(Core/5-10) processes. Calling the plain native `vJoyInterface.dll`
directly (what `VJoy/VJoyNative.cs` does) works identically on .NET
Framework and on .NET 10, and is exactly what other language bindings
(e.g. Python's `pyvjoy`) do under the hood too.

## Why this design (vs. running it on your HDMI monitor)

Tapping a window on the same PC as the game makes Windows switch OS
foreground focus to that window - and several long-running Elite
Dangerous community threads report the game can stop reading
joystick/HOTAS input once it loses focus that way, in both fullscreen
and windowed modes. Doing this over the tablet sidesteps the problem
entirely: you're touching a completely different device, so the PC's
foreground window never changes. Combined with vJoy - which Elite
Dangerous just sees as another joystick device, at the driver level,
regardless of which window is focused - your physical stick is never at
risk of going unresponsive because of the panel.
