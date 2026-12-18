(() => {
  const root = document.getElementById("panel-root");
  const banner = document.getElementById("conn-banner");

  let config = null;
  let ws = null;
  let reconnectTimer = null;
  let lastKnownState = {}; // full accumulated state, so a config rebuild (a layout save) can repaint correctly right away

  const els = {}; // control id -> { el, kind, ... }
  const sectionEls = {}; // section id -> { box, title, inner, editBadge?, placementOverlay?, resizeHandle? }

  function wsUrl() {
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    return `${proto}//${location.host}/ws`;
  }

  function connect() {
    ws = new WebSocket(wsUrl());
    ws.onopen = () => {
      banner.hidden = true;
    };
    ws.onclose = () => {
      banner.hidden = false;
      banner.textContent = "Disconnected from PC - retrying...";
      scheduleReconnect();
    };
    ws.onerror = () => {
      try { ws.close(); } catch (e) {}
    };
    ws.onmessage = (evt) => {
      const msg = JSON.parse(evt.data);
      if (msg.type === "config") {
        // Rebuilds every time, not just the first - so a layout change made
        // in Edit mode (by this device or another) shows up immediately on
        // every connected tablet, no reload needed.
        config = msg.config;
        buildUI(config);
        if (Object.keys(lastKnownState).length) applyState(lastKnownState);
        if (lastBodiesMsg) applyBodies(lastBodiesMsg.system, lastBodiesMsg.bodies);
        // buildUI just wiped panel-root (and every badge in it) - put them
        // straight back if Edit mode was on, rather than waiting for the
        // next poll tick (bindings) or leaving Edit mode's own badges
        // missing.
        if (editModeOn) {
          refreshBindOverlay();
          renderEditBadges();
          // Resync the draft to whatever was actually just saved (this
          // save included, if it came from this device) rather than
          // trusting the mid-drag local copy any further.
          placementGrid = { ...(config.grid || { rows: 12, cols: 10 }) };
          placementControls = config.controls.map(c => ({ ...c }));
          placementSections = (config.sections || []).map(s => ({ ...s }));
          renderPlacementOverlays();
        }
      } else if (msg.type === "state") {
        Object.assign(lastKnownState, msg.values);
        applyState(msg.values);
      } else if (msg.type === "bodies") {
        applyBodies(msg.system, msg.bodies);
      }
    };
  }

  function scheduleReconnect() {
    if (reconnectTimer) return;
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      connect();
    }, 1000);
  }

  function send(obj) {
    // Edit mode is for rearranging the panel itself, never for flying the
    // ship - a real vJoy press/axis-move reaching the game while you're
    // just dragging a button to a new spot would be a control gap, not a
    // feature, so nothing goes out to the game while it's on. (editModeOn
    // is declared further down this file, but by the time any control can
    // actually call send() the whole script has already run once, so it
    // already has its real value here regardless of declaration order.)
    if (editModeOn) return;
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(obj));
    }
  }

  // ---------- UI construction ----------
  // Every control sits on one shared grid (config.grid.rows x .cols) at its
  // own grid_row/grid_col/grid_row_span/grid_col_span - there's no other
  // layout logic here at all. Position/size come entirely from config.json,
  // normally set via the placement/resize overlay or the grid picker
  // rather than by hand.

  function buildUI(cfg) {
    root.innerHTML = "";
    for (const k in sectionEls) delete sectionEls[k];
    const grid = cfg.grid || { rows: 12, cols: 10 };
    root.style.setProperty("--grid-rows", grid.rows);
    root.style.setProperty("--grid-cols", grid.cols);

    (cfg.sections || []).forEach(s => {
      const se = buildSectionBox(s);
      root.appendChild(se.box);
      sectionEls[s.id] = se;
    });

    cfg.controls.forEach(c => {
      let el;
      if (c.type === "axis") el = buildAxisSlider(c);
      else if (c.type === "axis_preset") el = buildAxisPreset(c);
      else if (c.type === "toggle") el = buildToggle(c);
      else if (c.type === "readout") el = buildReadout(c);
      else if (c.type === "body_list") el = buildBodyList(c);
      else if (c.type === "alert") el = buildAlert(c);
      else el = buildMomentary(c);

      el.style.gridRow = `${c.grid_row} / span ${c.grid_row_span || 1}`;
      el.style.gridColumn = `${c.grid_col} / span ${c.grid_col_span || 1}`;

      // A member control (section_id set) lands inside its section's own
      // nested grid, using grid_row/grid_col relative to THAT section's
      // top-left corner - a loose control (the default, unchanged from
      // before sections existed) lands directly on the overall grid.
      const home = (c.section_id && sectionEls[c.section_id]) ? sectionEls[c.section_id].inner : root;
      home.appendChild(el);
    });
  }

  // A titled container box, placed on the overall grid exactly like a
  // control (its own grid_row/grid_col/grid_row_span/grid_col_span), with a
  // nested CSS grid inside (.section-inner, sized from the section's own
  // span via --section-rows/--section-cols) for member controls to sit on.
  function buildSectionBox(s) {
    const box = document.createElement("div");
    box.className = "section-box";
    box.dataset.sectionId = s.id;
    box.style.gridRow = `${s.grid_row} / span ${s.grid_row_span || 1}`;
    box.style.gridColumn = `${s.grid_col} / span ${s.grid_col_span || 1}`;

    const title = document.createElement("div");
    title.className = "section-title";
    // The title's own text lives in a distinct child span, not the title
    // div's bare textContent - Edit mode appends a whole-title-bar
    // placement-overlay straight into `title` itself (see
    // renderPlacementOverlays), so re-rendering a template title (see
    // "template labels" above) can't use `title.textContent = ...` without
    // wiping that overlay back out on every live-state tick.
    const titleText = makeLabelSpan(s.label);
    titleText.className = "section-title-text";
    title.appendChild(titleText);
    box.appendChild(title);

    const inner = document.createElement("div");
    inner.className = "section-inner";
    inner.dataset.sectionId = s.id;
    inner.style.setProperty("--section-rows", s.grid_row_span || 1);
    inner.style.setProperty("--section-cols", s.grid_col_span || 1);
    box.appendChild(inner);

    return { box, title, titleText, inner };
  }

  // orientation ("vertical", default, or "horizontal") picks which way the
  // track runs and which pointer coordinate a drag reads; label_position
  // ("start", default, or "end") picks which end of the track the Label
  // sits at - the live % readout always takes the OTHER end, so this one
  // setting swaps both together (see ControlDef.LabelPosition's own
  // comment for why: a thumb dragging in from the "start" end otherwise
  // covers the number the whole time you're touching the slider). Both are
  // purely which CSS classes get applied plus which pointer axis onMove
  // reads - the vjoy value sent is identical either way, and the DOM order
  // (label, track, pct) never changes, only their flex `order` via CSS.
  function buildAxisSlider(control) {
    const horizontal = control.orientation === "horizontal";
    const labelAtEnd = control.label_position === "end";

    const wrap = document.createElement("div");
    wrap.className = "throttle-wrap" +
      (horizontal ? " throttle-horizontal" : " throttle-vertical") +
      (labelAtEnd ? " throttle-label-end" : "");

    const label = document.createElement("div");
    label.className = "throttle-label";
    label.textContent = control.label;

    const track = document.createElement("div");
    track.className = "throttle-track";
    const fill = document.createElement("div");
    fill.className = "throttle-fill";
    track.appendChild(fill);

    const pct = document.createElement("div");
    pct.className = "throttle-pct";
    pct.textContent = "0%";

    wrap.appendChild(label);
    wrap.appendChild(track);
    wrap.appendChild(pct);

    let dragging = false;

    // Vertical: bottom of the track is 0%, top is 100% (a real throttle
    // quadrant's convention) - inverted relative to raw screen Y, which
    // grows downward. Horizontal: left is 0%, right is 100%, which already
    // matches raw screen X, no inversion needed.
    function valueFromClient(clientX, clientY) {
      const rect = track.getBoundingClientRect();
      const v = horizontal
        ? (clientX - rect.left) / rect.width
        : 1 - (clientY - rect.top) / rect.height;
      return Math.max(0, Math.min(1, v));
    }

    function setVisual(v) {
      if (horizontal) fill.style.width = `${v * 100}%`;
      else fill.style.height = `${v * 100}%`;
      pct.textContent = `${Math.round(v * 100)}%`;
    }

    function onMove(clientX, clientY) {
      const v = valueFromClient(clientX, clientY);
      setVisual(v);
      send({ id: control.id, cmd: "axis", value: v });
    }

    // spring_return controls (a spring-loaded lever on a real throttle
    // housing) snap straight back to 0 the instant you let go, rather than
    // staying wherever you left it.
    function release() {
      dragging = false;
      if (control.spring_return) {
        setVisual(0);
        send({ id: control.id, cmd: "axis", value: 0 });
      }
    }

    track.addEventListener("touchstart", (e) => {
      dragging = true;
      onMove(e.touches[0].clientX, e.touches[0].clientY);
      e.preventDefault();
    }, { passive: false });
    track.addEventListener("touchmove", (e) => {
      if (!dragging) return;
      onMove(e.touches[0].clientX, e.touches[0].clientY);
      e.preventDefault();
    }, { passive: false });
    track.addEventListener("touchend", release);
    track.addEventListener("touchcancel", release);

    // mouse support, for testing on a desktop browser
    track.addEventListener("mousedown", (e) => { dragging = true; onMove(e.clientX, e.clientY); });
    window.addEventListener("mousemove", (e) => { if (dragging) onMove(e.clientX, e.clientY); });
    window.addEventListener("mouseup", release);

    els[control.id] = { kind: "axis", setVisual, el: wrap, labelEl: label };
    return wrap;
  }

  // A plain tap button that sets an axis directly to a fixed value (see
  // ControlDef.SetAxisValue) - no ED keybind or vjoy_button involved at
  // all, it just pushes the same vJoy axis the matching "axis" slider
  // drives, the same way a physical detent would. Deliberately no
  // active/highlight state (see the panel's own README for why) - it's
  // just a button, same visual every time (unless fire_on_release is set,
  // see wireFireOnRelease below, in which case it does get a highlight
  // while armed).
  // A plain text span holding a control's own label - kept as a distinct
  // child rather than the button's own textContent, because Edit mode
  // appends its own children straight onto the same button element (a
  // bind-badge, an edit-pencil-badge, the whole-body placement-overlay -
  // see renderEditBadges/renderPlacementOverlays) to sit visually on top of
  // it. A template label (see "template labels" above) or a state's
  // label needs to re-render on every live-state tick without periodically
  // wiping those siblings back out - `el.textContent = ...` would replace
  // ALL of an element's children with one bare text node, badges and all.
  function makeLabelSpan(text) {
    const span = document.createElement("span");
    span.className = "control-label-text";
    span.textContent = text;
    return span;
  }

  function buildAxisPreset(control) {
    const btn = document.createElement("div");
    btn.className = "toggle-btn axis-preset-btn";
    const labelEl = makeLabelSpan(control.label);
    btn.appendChild(labelEl);
    if (control.fire_on_release) {
      wireFireOnRelease(btn, control);
    } else {
      btn.addEventListener("touchstart", (e) => {
        send({ id: control.id, cmd: "tap" });
        e.preventDefault();
      }, { passive: false });
      btn.addEventListener("click", () => send({ id: control.id, cmd: "tap" }));
    }

    els[control.id] = { kind: "axis_preset", el: btn, labelEl };
    return btn;
  }

  // Shared "hold to arm, fire on release" wiring for any toggle/axis_preset
  // control with fire_on_release set - nothing is sent to vJoy while held,
  // so you can wait as long as you like and let go at the exact moment you
  // want the tap to land, instead of it firing the instant you touch down.
  // Mirrors buildMomentary's own isHeld guard (touchend/touchcancel and
  // mouseup/mouseleave all count as "release") so a finger dragged off the
  // edge can't leave the control stuck "armed" - it always fires on
  // whichever release event actually arrives, same as momentary does.
  function wireFireOnRelease(btn, control) {
    let isHeld = false;
    const down = (e) => {
      if (isHeld) return;
      isHeld = true;
      btn.classList.add("armed");
      e && e.preventDefault();
    };
    const up = (e) => {
      if (!isHeld) return;
      isHeld = false;
      btn.classList.remove("armed");
      send({ id: control.id, cmd: "tap" });
      e && e.preventDefault();
    };
    btn.addEventListener("touchstart", down, { passive: false });
    btn.addEventListener("touchend", up, { passive: false });
    btn.addEventListener("touchcancel", up, { passive: false });
    btn.addEventListener("mousedown", down);
    btn.addEventListener("mouseup", up);
    btn.addEventListener("mouseleave", up);
  }

  function buildToggle(control) {
    const btn = document.createElement("div");
    btn.className = "toggle-btn";
    const labelEl = makeLabelSpan(control.label);
    btn.appendChild(labelEl);
    if (control.fire_on_release) {
      wireFireOnRelease(btn, control);
    } else {
      btn.addEventListener("touchstart", (e) => {
        send({ id: control.id, cmd: "tap" });
        e.preventDefault();
      }, { passive: false });
      btn.addEventListener("click", () => send({ id: control.id, cmd: "tap" }));
    }

    els[control.id] = {
      kind: "toggle",
      setActive: (active) => btn.classList.toggle("active", !!active),
      el: btn,
      labelEl,
    };
    return btn;
  }

  function buildMomentary(control) {
    const btn = document.createElement("div");
    btn.className = "momentary-btn";
    const labelEl = makeLabelSpan(control.label);
    btn.appendChild(labelEl);

    // isHeld tracks whether THIS button actually saw a down - "mouseup" and
    // "mouseleave" both fire on whatever element the cursor happens to be
    // over at that moment, with or without a matching mousedown on that
    // same element first (a plain hover-then-leave with the mouse button
    // never pressed at all still fires mouseleave). Without this guard,
    // just moving the mouse across a row of these sends a real vJoy
    // release for every button the cursor passed over.
    let isHeld = false;
    const down = (e) => {
      if (isHeld) return;
      isHeld = true;
      send({ id: control.id, cmd: "down" });
      btn.classList.add("held");
      e && e.preventDefault();
    };
    const up = (e) => {
      if (!isHeld) return;
      isHeld = false;
      send({ id: control.id, cmd: "up" });
      btn.classList.remove("held");
      e && e.preventDefault();
    };

    btn.addEventListener("touchstart", down, { passive: false });
    btn.addEventListener("touchend", up, { passive: false });
    btn.addEventListener("touchcancel", up, { passive: false });
    btn.addEventListener("mousedown", down);
    btn.addEventListener("mouseup", up);
    btn.addEventListener("mouseleave", up);

    els[control.id] = { kind: "momentary", el: btn, labelEl };
    return btn;
  }

  // A read-only display tile - shows one live game-data field (see
  // DATA_FIELDS further down), nothing more. No vjoy_button/vjoy_axis, no
  // touch handlers at all: Edit mode's pencil/drag/resize overlays still
  // work on it like any other control (they're type-agnostic), but the
  // tile itself never sends anything to the game.
  function buildReadout(control) {
    const wrap = document.createElement("div");
    wrap.className = "readout-tile";

    const label = document.createElement("div");
    label.className = "readout-label";
    label.textContent = control.label;

    const value = document.createElement("div");
    value.className = "readout-value";
    value.textContent = "—";

    wrap.appendChild(label);
    wrap.appendChild(value);

    const setValue = (raw) => { value.textContent = formatReadoutValue(control, raw); };

    els[control.id] = { kind: "readout", setValue, el: wrap, labelEl: label };
    return wrap;
  }

  // A placement-only banner that's blank/dim most of the time and lights
  // up red with its label the instant its own single when_field/when_value
  // condition matches the live game state - e.g. "⚠ IN DANGER" while
  // in_danger is true. Deliberately the same field-equals-value shape a
  // control state's condition already uses (see stateConditionMatches),
  // just standing alone as a control's whole reason to exist rather than
  // switching another control's label/binding. No vjoy_button/vjoy_axis,
  // no touch interaction - purely a read-only indicator, like a readout,
  // but shown/hidden rather than always-on-screen text.
  function buildAlert(control) {
    const wrap = document.createElement("div");
    wrap.className = "alert-tile";

    const text = document.createElement("div");
    text.className = "alert-text";
    text.textContent = control.label;
    wrap.appendChild(text);

    // Re-evaluated on every applyState tick (not gated behind "did this
    // control's own field appear in this particular diff" - see the
    // lastKnownState comment on the label-templating code above; the same
    // "a rarely-changing field must survive an unrelated later broadcast"
    // reasoning applies here, so this always checks the full accumulated
    // picture rather than just the current message's changed fields). Only
    // toggles visibility - the text itself, template or not, is already
    // kept current by applyState's own generic labelEl-templating block
    // further down (labelEl below is exactly what that block updates).
    function refresh(fullState) {
      const active = stateConditionMatches({ when_field: control.when_field, when_value: control.when_value }, fullState);
      wrap.classList.toggle("active", active);
    }

    els[control.id] = { kind: "alert", el: wrap, labelEl: text, refresh };
    return wrap;
  }

  // "—" for anything not known yet (field not broadcast, or explicitly
  // cleared to null - e.g. no nav target right now). Numbers use the
  // control's own decimals + optional unit suffix (both set automatically
  // from DATA_FIELDS when the control's data field is chosen, see
  // openControlForm); anything else (a system name, a pilot rank, ...) is
  // shown as plain text.
  function formatReadoutValue(control, raw) {
    if (raw === undefined || raw === null || raw === "") return "—";
    if (typeof raw === "number") {
      const val = control.decimals ? raw.toFixed(control.decimals) : String(Math.round(raw));
      return control.unit ? `${val} ${control.unit}` : val;
    }
    return String(raw);
  }

  // ---------- body intel: worth-mapping planets in the current system ----------
  // Content comes entirely from the server's "bodies" broadcasts (see
  // applyBodies below), never from anything stored on the control itself -
  // this widget has no data_field/binding of its own, just placement and a
  // Label (which can itself be a template, e.g. "Bodies to Map:
  // {nav_current_system}" - see "template labels" above).
  function buildBodyList(control) {
    const wrap = document.createElement("div");
    wrap.className = "body-list-tile";

    const header = document.createElement("div");
    header.className = "body-list-header";
    const labelEl = makeLabelSpan(control.label);
    labelEl.className = "body-list-title";
    header.appendChild(labelEl);

    // Double-tap "Reset" -> "Confirm Reset?" -> tap again, same pattern as
    // the edit form's own Delete button - wiping the whole accumulated
    // cache (see BodyIntelTracker.ResetCache) can't be one accidental tap.
    // Lives right on the panel itself, not tucked inside Edit mode - this
    // is a normal play action (done right after selling exploration data
    // at a station), not a layout change.
    const resetBtn = document.createElement("button");
    resetBtn.type = "button";
    resetBtn.className = "body-list-reset";
    resetBtn.textContent = "Reset";
    header.appendChild(resetBtn);
    let resetConfirmTimer = null;
    resetBtn.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
      if (editModeOn) return; // same "not while rearranging the panel" rule as any other tap - see send()
      if (resetBtn.dataset.confirm === "1") {
        clearTimeout(resetConfirmTimer);
        resetBtn.dataset.confirm = "0";
        resetBtn.textContent = "Reset";
        send({ cmd: "reset_intel" });
      } else {
        resetBtn.dataset.confirm = "1";
        resetBtn.textContent = "Confirm Reset?";
        resetConfirmTimer = setTimeout(() => {
          resetBtn.dataset.confirm = "0";
          resetBtn.textContent = "Reset";
        }, 3000);
      }
    });

    const rows = document.createElement("div");
    rows.className = "body-list-rows";

    wrap.appendChild(header);
    wrap.appendChild(rows);

    const setBodies = (system, bodies) => {
      rows.innerHTML = "";
      if (!system) {
        rows.appendChild(makeBodyListEmptyRow("No system data yet."));
        return;
      }
      if (!bodies || bodies.length === 0) {
        rows.appendChild(makeBodyListEmptyRow("Nothing worth mapping here."));
        return;
      }
      // Already alphabetical from the server (BodyIntelTracker.CurrentSystemBodies) -
      // sorted again here too since it costs nothing and means this widget
      // is correct even if that ever changes.
      const sorted = [...bodies].sort((a, b) => a.name.localeCompare(b.name));
      for (const b of sorted) {
        const row = document.createElement("div");
        row.className = "body-list-row" + (b.mapped ? " mapped" : "");
        const check = document.createElement("span");
        check.className = "body-list-check";
        check.textContent = b.mapped ? "✓" : "";
        const name = document.createElement("span");
        name.className = "body-list-name";
        name.textContent = b.name;
        row.appendChild(check);
        row.appendChild(name);
        if (b.reason) {
          const reason = document.createElement("span");
          reason.className = "body-list-reason";
          reason.textContent = b.reason;
          row.appendChild(reason);
        }
        rows.appendChild(row);
      }
    };
    setBodies(null, null); // placeholder until the first "bodies" message arrives

    els[control.id] = { kind: "body_list", el: wrap, labelEl, setBodies };
    return wrap;
  }

  function makeBodyListEmptyRow(text) {
    const empty = document.createElement("div");
    empty.className = "body-list-empty";
    empty.textContent = text;
    return empty;
  }

  // Last "bodies" message received - kept so a config rebuild (buildUI, e.g.
  // a layout save from any tablet) can repaint every body_list widget right
  // away instead of showing empty until the next server broadcast, same
  // reasoning as lastKnownState/applyState.
  let lastBodiesMsg = null;

  function applyBodies(system, bodies) {
    lastBodiesMsg = { system, bodies };
    for (const id in els) {
      const handle = els[id];
      if (handle.kind === "body_list" && handle.setBodies) handle.setBodies(system, bodies);
    }
  }

  // ---------- applying live state from the server ----------

  function applyState(values) {
    if (!config) return;
    for (const control of config.controls) {
      const handle = els[control.id];
      if (!handle) continue;

      // A stateful control's label/binding can change with the live game
      // state (see ControlDef.States) - resolved once here and reused
      // below for feedback-highlighting too (effective.feedback/
      // invert_feedback), same as a non-stateful control's own fields
      // (effective === control when it has no states, or none match).
      const effective = control.states && control.states.length > 0
        ? evaluateControlState(control, values) : control;

      // The label re-renders whenever it can actually change: either this
      // control has states (so the label can switch with them, and needs
      // to revert to the base one the instant a condition stops matching -
      // effective.label is control.label itself then, not a no-op skip),
      // or the label text embeds a "{field_name}" template (see "template
      // labels" above), independent of states entirely. Every control kind
      // now keeps its label text in its own dedicated labelEl - never the
      // handle's outer `el` - so this never touches Edit mode's badges/
      // overlays, which get appended straight onto `el` alongside it.
      if (handle.labelEl && (control.states?.length > 0 || hasTemplate(effective.label))) {
        // Deliberately resolved against lastKnownState (the full
        // accumulated picture), not the `values` this particular call
        // received - a "state" broadcast is a DIFF (see
        // PanelHub.BroadcastAsync/StatusReader.ReadOnce's own "diff"
        // convention), so a template referencing a field that simply
        // hasn't changed since some earlier message (nav_current_system is
        // the common case: it only changes on a jump, so most later
        // broadcasts - Status.json ticks, a different journal field -
        // never carry it again) would otherwise never resolve, even though
        // its value is already known. lastKnownState is always at least as
        // complete as `values` by the time applyState runs - see both call
        // sites in ws.onmessage.
        const rendered = hasTemplate(effective.label) ? renderTemplate(effective.label, lastKnownState) : effective.label;
        if (handle.labelEl.textContent !== rendered) handle.labelEl.textContent = rendered;
      }

      if (control.type === "axis" && Object.prototype.hasOwnProperty.call(values, control.id)) {
        handle.setVisual(values[control.id]);
      }

      if (control.type === "toggle" && effective.feedback && Object.prototype.hasOwnProperty.call(values, effective.feedback)) {
        let active = !!values[effective.feedback];
        if (effective.invert_feedback) active = !active;
        handle.setActive(active);
      }

      if (control.type === "readout" && control.data_field && Object.prototype.hasOwnProperty.call(values, control.data_field)) {
        handle.setValue(values[control.data_field]);
      }

      // Always re-checked against lastKnownState (not gated behind the
      // current diff, same reasoning as the label templating above) - a
      // banner has to correctly go dark again the instant its own field
      // flips back false too, not just light up.
      if (control.type === "alert" && handle.refresh) {
        handle.refresh(lastKnownState);
      }
    }

    // Section titles support the same "{field_name}" templating as a
    // control's label (see "template labels" above) - sections have no
    // states/feedback/binding of their own, so this is the only thing
    // applyState ever needs to do for one.
    for (const s of (config.sections || [])) {
      if (!hasTemplate(s.label)) continue;
      const se = sectionEls[s.id];
      if (!se || !se.titleText) continue;
      // Same lastKnownState-not-values reasoning as the control label
      // rendering above.
      const rendered = renderTemplate(s.label, lastKnownState);
      if (se.titleText.textContent !== rendered) se.titleText.textContent = rendered;
    }
  }

  // ---------- live "check bindings" overlay (main view) ----------
  // A small green/red dot per control, live while Edit mode is on - so you
  // can tab into ED, bind things one at a time, and watch them turn green
  // here without leaving Edit mode after each one. Deliberately just
  // found/not-found for now (green/red) - it doesn't yet know what each
  // control is *supposed* to be bound to, so it can't flag "bound, but to
  // the wrong thing" as a third color; that needs config.json to carry an
  // expected action name per control, which is a separate, bigger change
  // than this.

  const bindOverlayNote = document.getElementById("bind-overlay-note");
  let bindOverlayTimer = null;
  const BIND_OVERLAY_POLL_MS = 3500;

  function setBindOverlayNote(text) {
    if (text) {
      bindOverlayNote.textContent = text;
      bindOverlayNote.hidden = false;
    } else {
      bindOverlayNote.hidden = true;
    }
  }

  function clearBindBadges() {
    Object.values(els).forEach(handle => {
      if (handle.badge) {
        handle.badge.remove();
        handle.badge = null;
      }
    });
  }

  function setBindBadge(handle, ok) {
    if (!handle || !handle.el) return;
    if (!handle.badge) {
      handle.badge = document.createElement("div");
      handle.badge.className = "bind-badge";
      handle.el.appendChild(handle.badge);
    }
    handle.badge.className = `bind-badge ${ok ? "ok" : "err"}`;
    handle.badge.textContent = ok ? "✓" : "✕";
  }

  async function refreshBindOverlay() {
    if (!config) return;
    try {
      const res = await fetch("/api/bindings-check", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(config.controls),
      });
      const result = await res.json();

      if (!result.folder_found) {
        clearBindBadges();
        setBindOverlayNote(`Couldn't find your ED bindings folder at: ${result.folder}`);
        return;
      }
      if (result.note) {
        setBindOverlayNote(result.note);
      } else {
        setBindOverlayNote(null);
      }

      (result.results || []).forEach(r => setBindBadge(els[r.id], !!r.found));
    } catch (e) {
      setBindOverlayNote("Couldn't reach the bindings check - is the PC app still running?");
    }
  }

  function startBindOverlay() {
    refreshBindOverlay();
    bindOverlayTimer = setInterval(refreshBindOverlay, BIND_OVERLAY_POLL_MS);
  }

  function stopBindOverlay() {
    if (bindOverlayTimer) { clearInterval(bindOverlayTimer); bindOverlayTimer = null; }
    clearBindBadges();
    setBindOverlayNote(null);
  }

  // ---------- Edit mode (main view) ----------
  // Down to a single toggle now, covering everything that used to be three
  // separate ones: a pencil badge per control (tap it to add/edit/delete,
  // same form the "+ Add Control" toolbar button uses), the drag-to-move/
  // drag-to-resize overlay, and the live green/red bindings-check badges
  // (see just above). All three always went together in practice, so
  // there's no reason to flip multiple switches just to rearrange the
  // panel or see whether ED has picked up your bindings yet.

  const editModeToggle = document.getElementById("edit-mode-toggle");
  const editModeToolbar = document.getElementById("edit-mode-toolbar");
  let editModeOn = false;

  function clearEditBadges() {
    Object.values(els).forEach(handle => {
      if (handle.editBadge) { handle.editBadge.remove(); handle.editBadge = null; }
    });
    Object.values(sectionEls).forEach(se => {
      if (se.editBadge) { se.editBadge.remove(); se.editBadge = null; }
    });
  }

  function renderEditBadges() {
    clearEditBadges();
    if (!config) return;
    config.controls.forEach(c => {
      const handle = els[c.id];
      if (!handle || !handle.el) return;
      const badge = document.createElement("div");
      badge.className = "edit-pencil-badge";
      badge.textContent = "✎";
      const openIt = (e) => {
        e.preventDefault();
        e.stopPropagation(); // don't also fire the control underneath
        quickEditControl(c.id);
      };
      badge.addEventListener("touchstart", openIt, { passive: false });
      badge.addEventListener("click", openIt);
      handle.el.appendChild(badge);
      handle.editBadge = badge;
    });
    (config.sections || []).forEach(s => {
      const se = sectionEls[s.id];
      if (!se || !se.box) return;
      const badge = document.createElement("div");
      badge.className = "edit-pencil-badge";
      badge.textContent = "✎";
      const openIt = (e) => {
        e.preventDefault();
        e.stopPropagation();
        quickEditSection(s.id);
      };
      badge.addEventListener("touchstart", openIt, { passive: false });
      badge.addEventListener("click", openIt);
      se.box.appendChild(badge);
      se.editBadge = badge;
    });
  }

  // A fresh copy straight from the server, not whatever the main view's
  // `config` last happened to be, in case another device saved a change
  // since - shared by the quick-edit pencil, the "+ Add Control" toolbar
  // button, and the Grid Size form, so each of them always edits/persists
  // against the very latest layout rather than a stale local copy. Also
  // refreshes draftButtonCount from the joystick's own actual configured
  // button count (see openControlForm's "vJoy button" dropdown), so that
  // never goes stale either if vJoyConf was reconfigured since page load.
  async function loadFreshDraft() {
    try {
      const res = await fetch("/api/config");
      const cfg = await res.json();
      draftControls = cfg.controls.map(c => ({ ...c }));
      draftGrid = { ...(cfg.grid || { rows: 12, cols: 10 }) };
      draftSections = (cfg.sections || []).map(s => ({ ...s }));
    } catch (e) {
      draftControls = config ? config.controls.map(c => ({ ...c })) : [];
      draftGrid = config ? { ...(config.grid || { rows: 12, cols: 10 }) } : { rows: 12, cols: 10 };
      draftSections = config ? (config.sections || []).map(s => ({ ...s })) : [];
    }
    try {
      const vjRes = await fetch("/api/vjoy-info");
      const vjInfo = await vjRes.json();
      if (vjInfo.button_count > 0) draftButtonCount = vjInfo.button_count;
    } catch (e) {
      // keep whatever draftButtonCount already was (the module-level
      // fallback, or the last successful fetch) - not fatal, the dropdown
      // just won't reflect a vJoyConf change made since the last success.
    }
  }

  // Persists the current draft immediately and clears it. On success, the
  // server's own broadcast rebuilds the panel (and reapplies whichever
  // overlays are on) - nothing more to do here.
  async function saveDraftNow() {
    const result = await persistLayout(draftGrid, draftControls, draftSections);
    draftControls = null;
    draftGrid = null;
    draftSections = null;
    if (!result.ok) {
      setBindOverlayNote(`Couldn't save: ${result.error}`);
    }
  }

  async function quickEditControl(controlId) {
    await loadFreshDraft();
    const idx = draftControls.findIndex(c => c.id === controlId);
    if (idx === -1) { draftControls = null; draftGrid = null; draftSections = null; return; }
    openControlForm(idx, saveDraftNow);
  }

  async function quickAddControl() {
    await loadFreshDraft();
    openControlForm(undefined, saveDraftNow);
  }

  async function quickEditSection(sectionId) {
    await loadFreshDraft();
    const idx = draftSections.findIndex(s => s.id === sectionId);
    if (idx === -1) { draftControls = null; draftGrid = null; draftSections = null; return; }
    openSectionForm(idx, saveDraftNow);
  }

  async function quickAddSection() {
    await loadFreshDraft();
    openSectionForm(undefined, saveDraftNow);
  }

  // ---------- placement/resize overlay (main view) ----------
  // Direct manipulation instead of the tap-two-corners grid picker: drag a
  // control anywhere open on the grid, or drag its corner handle to resize
  // it. Own draft copy of grid+controls (placementGrid/placementControls),
  // separate from draftGrid/draftControls, so this can never collide with
  // a concurrently-open add/edit/grid-size form even though those share the
  // same server-side layout. Every move/resize snaps to whole grid cells as
  // you drag and is rejected outright (control just doesn't move/resize
  // past that point, with a brief red flash) the instant it would overlap
  // another control or leave the grid - so whatever you drop is always
  // already valid - and persists the moment you let go, exactly like the
  // pencil form does. Turned on/off together with the pencil badges above,
  // by the same single Edit mode toggle - see startEditMode/stopEditMode
  // further down.

  let placementGrid = null;
  let placementControls = null;
  let placementSections = null;
  // { kind: "control"|"section", idx, mode: "move"|"resize", startClientX/Y,
  // startRow/Col/RowSpan/ColSpan, metrics, overlay, containerSectionId }
  // (containerSectionId is control-drags only - see switchDragContainer)
  let activeDrag = null;

  function clearPlacementOverlays() {
    Object.values(els).forEach(handle => {
      if (handle.placementOverlay) { handle.placementOverlay.remove(); handle.placementOverlay = null; }
    });
    Object.values(sectionEls).forEach(se => {
      if (se.placementOverlay) { se.placementOverlay.remove(); se.placementOverlay = null; }
      if (se.resizeHandle) { se.resizeHandle.remove(); se.resizeHandle = null; }
    });
  }

  function computeCellMetrics() {
    const rect = root.getBoundingClientRect();
    const cs = getComputedStyle(root);
    const padL = parseFloat(cs.paddingLeft) || 0;
    const padT = parseFloat(cs.paddingTop) || 0;
    const padR = parseFloat(cs.paddingRight) || 0;
    const padB = parseFloat(cs.paddingBottom) || 0;
    const cols = placementGrid.cols;
    const rows = placementGrid.rows;
    return {
      left: rect.left + padL,
      top: rect.top + padT,
      cellW: (rect.width - padL - padR) / cols,
      cellH: (rect.height - padT - padB) / rows,
    };
  }

  // Same idea as computeCellMetrics, but sized from one section's own inner
  // grid area (its own row/col span) instead of the overall panel grid -
  // used while a control being dragged is currently "inside" that section.
  function computeSectionCellMetrics(sectionId) {
    const se = sectionEls[sectionId];
    const section = placementSections && placementSections.find(s => s.id === sectionId);
    if (!se || !section) return null;
    const rect = se.inner.getBoundingClientRect();
    const cs = getComputedStyle(se.inner);
    const padL = parseFloat(cs.paddingLeft) || 0;
    const padT = parseFloat(cs.paddingTop) || 0;
    const padR = parseFloat(cs.paddingRight) || 0;
    const padB = parseFloat(cs.paddingBottom) || 0;
    return {
      left: rect.left + padL,
      top: rect.top + padT,
      cellW: (rect.width - padL - padR) / section.grid_col_span,
      cellH: (rect.height - padT - padB) / section.grid_row_span,
    };
  }

  // Which section's inner grid (if any) is visually under a given point -
  // used while dragging a control's whole body around to decide whether
  // it's currently "over" a section it could be dropped into. Deliberately
  // walks the FULL element stack at that point (not just the topmost hit),
  // because the dragged control's own overlay is what's actually on top at
  // its current position - the section box underneath it, if any, is
  // further down that same stack, not occluded from this check even though
  // it's occluded visually.
  function sectionUnderPoint(clientX, clientY) {
    const stack = document.elementsFromPoint(clientX, clientY);
    for (const el of stack) {
      const inner = el.classList.contains("section-inner") ? el : el.closest(".section-inner");
      if (inner) return inner.dataset.sectionId;
    }
    return null;
  }

  // Reparents a control's DOM node to wherever it's now actually supposed
  // to live (the overall grid, or a specific section's inner grid) - a
  // no-op if it's already there. Deliberately called only once a candidate
  // position has already been validated for the new container (see
  // onDragMove), never at the moment a drag merely crosses a section's
  // boundary - reparenting on hover alone, before knowing the drop is even
  // valid there, would leave a control rendered with grid coordinates that
  // make no sense in whatever container it just got moved into.
  function ensureControlHome(controlId, sectionId) {
    const handle = els[controlId];
    if (!handle || !handle.el) return;
    const wantHome = sectionId ? sectionEls[sectionId].inner : root;
    if (handle.el.parentElement !== wantHome) wantHome.appendChild(handle.el);
  }

  // Shared by controls and sections alike - both are just a row/col/
  // row_span/col_span rectangle, in whichever coordinate space applies
  // (the overall grid for a loose control or a section; a section's own
  // local grid for one of its members).
  function rectsOverlap(a, b) {
    const aRowEnd = a.grid_row + a.grid_row_span - 1, bRowEnd = b.grid_row + b.grid_row_span - 1;
    const aColEnd = a.grid_col + a.grid_col_span - 1, bColEnd = b.grid_col + b.grid_col_span - 1;
    return a.grid_row <= bRowEnd && b.grid_row <= aRowEnd && a.grid_col <= bColEnd && b.grid_col <= aColEnd;
  }

  function placementIsValid(candidate, idx) {
    if (candidate.section_id) {
      const section = placementSections && placementSections.find(s => s.id === candidate.section_id);
      if (!section) return false;
      if (candidate.grid_row < 1 || candidate.grid_col < 1) return false;
      if (candidate.grid_row + candidate.grid_row_span - 1 > section.grid_row_span) return false;
      if (candidate.grid_col + candidate.grid_col_span - 1 > section.grid_col_span) return false;
      return !placementControls.some((c, i) => i !== idx && c.section_id === candidate.section_id && rectsOverlap(candidate, c));
    }
    if (candidate.grid_row < 1 || candidate.grid_col < 1) return false;
    if (candidate.grid_row + candidate.grid_row_span - 1 > placementGrid.rows) return false;
    if (candidate.grid_col + candidate.grid_col_span - 1 > placementGrid.cols) return false;
    if (placementControls.some((c, i) => i !== idx && !c.section_id && rectsOverlap(candidate, c))) return false;
    return !(placementSections || []).some(s => rectsOverlap(candidate, s));
  }

  // A section resize is rejected if it would cut off any control that's
  // currently a member of it (sections are manually sized - see
  // SectionDef - so shrinking one is a deliberate action, not something
  // that should silently maroon whatever's inside it outside the box).
  function sectionPlacementIsValid(candidate, idx) {
    if (candidate.grid_row < 1 || candidate.grid_col < 1) return false;
    if (candidate.grid_row + candidate.grid_row_span - 1 > placementGrid.rows) return false;
    if (candidate.grid_col + candidate.grid_col_span - 1 > placementGrid.cols) return false;
    const stillFitsMembers = placementControls.every(c => {
      if (c.section_id !== candidate.id) return true;
      return c.grid_row + (c.grid_row_span || 1) - 1 <= candidate.grid_row_span &&
             c.grid_col + (c.grid_col_span || 1) - 1 <= candidate.grid_col_span;
    });
    if (!stillFitsMembers) return false;
    if (placementSections.some((s, i) => i !== idx && rectsOverlap(candidate, s))) return false;
    return !placementControls.some(c => !c.section_id && rectsOverlap(candidate, c));
  }

  function applyControlPosition(handle, c) {
    handle.el.style.gridRow = `${c.grid_row} / span ${c.grid_row_span}`;
    handle.el.style.gridColumn = `${c.grid_col} / span ${c.grid_col_span}`;
  }

  function applySectionPosition(se, s) {
    se.box.style.gridRow = `${s.grid_row} / span ${s.grid_row_span}`;
    se.box.style.gridColumn = `${s.grid_col} / span ${s.grid_col_span}`;
    se.inner.style.setProperty("--section-rows", s.grid_row_span);
    se.inner.style.setProperty("--section-cols", s.grid_col_span);
  }

  function renderPlacementOverlays() {
    clearPlacementOverlays();
    if (!placementControls) return;
    placementControls.forEach((c, idx) => {
      const handle = els[c.id];
      if (!handle || !handle.el) return;

      const overlay = document.createElement("div");
      overlay.className = "placement-overlay";

      const grip = document.createElement("div");
      grip.className = "resize-handle";
      grip.textContent = "⤡";
      overlay.appendChild(grip);

      const startMove = (clientX, clientY) => {
        activeDrag = {
          kind: "control", idx, mode: "move", overlay,
          startClientX: clientX, startClientY: clientY,
          startRow: c.grid_row, startCol: c.grid_col,
          rowSpan: c.grid_row_span, colSpan: c.grid_col_span,
          containerSectionId: c.section_id || null,
          metrics: c.section_id ? computeSectionCellMetrics(c.section_id) : computeCellMetrics(),
        };
        overlay.classList.add("dragging");
      };
      const startResize = (clientX, clientY) => {
        activeDrag = {
          kind: "control", idx, mode: "resize", overlay,
          startClientX: clientX, startClientY: clientY,
          row: c.grid_row, col: c.grid_col,
          startRowSpan: c.grid_row_span, startColSpan: c.grid_col_span,
          containerSectionId: c.section_id || null,
          metrics: c.section_id ? computeSectionCellMetrics(c.section_id) : computeCellMetrics(),
        };
        overlay.classList.add("dragging");
      };

      // stopPropagation here (not just on the grip) matters: this overlay is
      // a CHILD of the control it covers, so being on top only wins hit-
      // testing - without this, the event still bubbles up afterward and
      // the control's own touchstart/mousedown (a real button press) fires
      // right along with the drag starting.
      overlay.addEventListener("mousedown", (e) => {
        e.preventDefault(); e.stopPropagation(); startMove(e.clientX, e.clientY);
      });
      overlay.addEventListener("touchstart", (e) => {
        e.preventDefault(); e.stopPropagation(); startMove(e.touches[0].clientX, e.touches[0].clientY);
      }, { passive: false });

      grip.addEventListener("mousedown", (e) => {
        e.preventDefault(); e.stopPropagation(); startResize(e.clientX, e.clientY);
      });
      grip.addEventListener("touchstart", (e) => {
        e.preventDefault(); e.stopPropagation(); startResize(e.touches[0].clientX, e.touches[0].clientY);
      }, { passive: false });

      handle.el.appendChild(overlay);
      handle.placementOverlay = overlay;
    });

    // Sections get the same move/resize treatment, but the move-overlay
    // only covers the title bar (a child of .section-title, not of the
    // whole box) - the box's interior has to stay clickable for its own
    // member controls' drag handles and pencil badges, which sit right on
    // top of it. The resize grip sits in the box's own corner instead, same
    // as a control's.
    (placementSections || []).forEach((s, idx) => {
      const se = sectionEls[s.id];
      if (!se || !se.box) return;

      const overlay = document.createElement("div");
      overlay.className = "placement-overlay";

      const startMove = (clientX, clientY) => {
        activeDrag = {
          kind: "section", idx, mode: "move", overlay,
          startClientX: clientX, startClientY: clientY,
          startRow: s.grid_row, startCol: s.grid_col,
          rowSpan: s.grid_row_span, colSpan: s.grid_col_span,
          metrics: computeCellMetrics(),
        };
        overlay.classList.add("dragging");
      };
      const startResize = (clientX, clientY) => {
        activeDrag = {
          kind: "section", idx, mode: "resize", overlay,
          startClientX: clientX, startClientY: clientY,
          row: s.grid_row, col: s.grid_col,
          startRowSpan: s.grid_row_span, startColSpan: s.grid_col_span,
          metrics: computeCellMetrics(),
        };
        overlay.classList.add("dragging");
      };

      overlay.addEventListener("mousedown", (e) => {
        e.preventDefault(); e.stopPropagation(); startMove(e.clientX, e.clientY);
      });
      overlay.addEventListener("touchstart", (e) => {
        e.preventDefault(); e.stopPropagation(); startMove(e.touches[0].clientX, e.touches[0].clientY);
      }, { passive: false });
      se.title.appendChild(overlay);

      const grip = document.createElement("div");
      grip.className = "resize-handle";
      grip.textContent = "⤡";
      grip.addEventListener("mousedown", (e) => {
        e.preventDefault(); e.stopPropagation(); startResize(e.clientX, e.clientY);
      });
      grip.addEventListener("touchstart", (e) => {
        e.preventDefault(); e.stopPropagation(); startResize(e.touches[0].clientX, e.touches[0].clientY);
      }, { passive: false });
      se.box.appendChild(grip);

      se.placementOverlay = overlay;
      se.resizeHandle = grip;
    });
  }

  // Which grid cell a point falls in, given a metrics object (see
  // computeCellMetrics/computeSectionCellMetrics) - used only to re-anchor
  // a drag the instant it crosses a section boundary (see
  // switchDragContainer), never for the final placement itself (that's
  // still whatever onDragMove's own delta-from-anchor math and
  // placementIsValid land on).
  function pointToCell(metrics, clientX, clientY) {
    return {
      row: Math.max(1, Math.floor((clientY - metrics.top) / metrics.cellH) + 1),
      col: Math.max(1, Math.floor((clientX - metrics.left) / metrics.cellW) + 1),
    };
  }

  // Called the instant a control drag's cursor crosses into or out of a
  // section's box (see sectionUnderPoint) - switches which coordinate
  // space subsequent drag math uses (that section's own local grid, or the
  // overall grid) and re-anchors the drag to whatever cell the cursor is
  // ACTUALLY over right now in that new space, so the control keeps
  // tracking the cursor continuously across the boundary instead of
  // jumping to a fixed corner and only catching up as the drag continues
  // (which also matters for correctness, not just feel - a fixed corner
  // can easily be occupied by something else already, e.g. re-entering the
  // overall grid at a hardcoded row/col 1,1 kept colliding with whatever
  // control already lives there). Deliberately does NOT touch the DOM -
  // see ensureControlHome, called only once a valid position in the new
  // container is actually found.
  function switchDragContainer(d, newSectionId, clientX, clientY) {
    d.containerSectionId = newSectionId;
    d.metrics = newSectionId ? computeSectionCellMetrics(newSectionId) : computeCellMetrics();
    const cell = pointToCell(d.metrics, clientX, clientY);
    d.startClientX = clientX;
    d.startClientY = clientY;
    d.startRow = cell.row;
    d.startCol = cell.col;

    // Highlight whichever section (if any) is about to receive the drop -
    // purely a visual "you're over this one" cue, independent of whether
    // dropping here will actually turn out to be valid.
    Object.entries(sectionEls).forEach(([id, se]) => {
      se.box.classList.toggle("drop-hover", id === newSectionId);
    });
  }

  function onDragMove(clientX, clientY) {
    if (!activeDrag) return;
    const d = activeDrag;
    if (d.kind === "section") { onSectionDragMove(clientX, clientY); return; }

    // Only a "move" grab (the control's own body) can cross a section
    // boundary - a "resize" grab (its corner grip) only ever changes span
    // within whichever container it's already in.
    const hoverSectionId = d.mode === "move" ? sectionUnderPoint(clientX, clientY) : d.containerSectionId;
    if (hoverSectionId !== d.containerSectionId) switchDragContainer(d, hoverSectionId, clientX, clientY);

    const deltaCols = Math.round((clientX - d.startClientX) / d.metrics.cellW);
    const deltaRows = Math.round((clientY - d.startClientY) / d.metrics.cellH);
    const c = placementControls[d.idx];
    const bounds = d.containerSectionId ? placementSections.find(s => s.id === d.containerSectionId) : placementGrid;
    if (!bounds) return; // the section this was tracking is gone - shouldn't happen, just don't throw

    let candidate;
    if (d.mode === "move") {
      const maxRow = d.containerSectionId ? bounds.grid_row_span : bounds.rows;
      const maxCol = d.containerSectionId ? bounds.grid_col_span : bounds.cols;
      const row = Math.max(1, Math.min(maxRow - d.rowSpan + 1, d.startRow + deltaRows));
      const col = Math.max(1, Math.min(maxCol - d.colSpan + 1, d.startCol + deltaCols));
      candidate = { ...c, grid_row: row, grid_col: col, grid_row_span: d.rowSpan, grid_col_span: d.colSpan, section_id: d.containerSectionId || undefined };
    } else {
      const maxRowSpan = d.containerSectionId ? (bounds.grid_row_span - d.row + 1) : (bounds.rows - d.row + 1);
      const maxColSpan = d.containerSectionId ? (bounds.grid_col_span - d.col + 1) : (bounds.cols - d.col + 1);
      const rowSpan = Math.max(1, Math.min(maxRowSpan, d.startRowSpan + deltaRows));
      const colSpan = Math.max(1, Math.min(maxColSpan, d.startColSpan + deltaCols));
      candidate = { ...c, grid_row: d.row, grid_col: d.col, grid_row_span: rowSpan, grid_col_span: colSpan, section_id: d.containerSectionId || undefined };
    }

    if (placementIsValid(candidate, d.idx)) {
      placementControls[d.idx] = candidate;
      ensureControlHome(c.id, candidate.section_id);
      applyControlPosition(els[c.id], candidate);
      d.overlay.classList.remove("invalid");
    } else {
      d.overlay.classList.add("invalid");
    }
  }

  function onSectionDragMove(clientX, clientY) {
    const d = activeDrag;
    const deltaCols = Math.round((clientX - d.startClientX) / d.metrics.cellW);
    const deltaRows = Math.round((clientY - d.startClientY) / d.metrics.cellH);
    const s = placementSections[d.idx];

    let candidate;
    if (d.mode === "move") {
      const row = Math.max(1, Math.min(placementGrid.rows - d.rowSpan + 1, d.startRow + deltaRows));
      const col = Math.max(1, Math.min(placementGrid.cols - d.colSpan + 1, d.startCol + deltaCols));
      candidate = { ...s, grid_row: row, grid_col: col, grid_row_span: d.rowSpan, grid_col_span: d.colSpan };
    } else {
      const rowSpan = Math.max(1, Math.min(placementGrid.rows - d.row + 1, d.startRowSpan + deltaRows));
      const colSpan = Math.max(1, Math.min(placementGrid.cols - d.col + 1, d.startColSpan + deltaCols));
      candidate = { ...s, grid_row: d.row, grid_col: d.col, grid_row_span: rowSpan, grid_col_span: colSpan };
    }

    if (sectionPlacementIsValid(candidate, d.idx)) {
      placementSections[d.idx] = candidate;
      applySectionPosition(sectionEls[s.id], candidate);
      d.overlay.classList.remove("invalid");
    } else {
      d.overlay.classList.add("invalid");
    }
  }

  async function onDragEnd() {
    if (!activeDrag) return;
    const d = activeDrag;
    if (d.kind === "section") { await onSectionDragEnd(); return; }

    d.overlay.classList.remove("dragging", "invalid");
    Object.values(sectionEls).forEach(se => se.box.classList.remove("drop-hover"));
    activeDrag = null;

    const result = await persistLayout(placementGrid, placementControls, placementSections);
    if (!result.ok) setBindOverlayNote(`Couldn't save: ${result.error}`);
    // On success the server's own broadcast rebuilds the panel and
    // reapplies this overlay (see the ws "config" handler) - nothing more
    // to do here. On failure the visual position already moved locally;
    // the next rebuild (or toggling the mode off/on) will resync it.
  }

  async function onSectionDragEnd() {
    const d = activeDrag;
    d.overlay.classList.remove("dragging", "invalid");
    activeDrag = null;

    const result = await persistLayout(placementGrid, placementControls, placementSections);
    if (!result.ok) setBindOverlayNote(`Couldn't save: ${result.error}`);
  }

  window.addEventListener("mousemove", (e) => onDragMove(e.clientX, e.clientY));
  window.addEventListener("mouseup", onDragEnd);
  window.addEventListener("touchmove", (e) => {
    if (!activeDrag) return;
    e.preventDefault();
    onDragMove(e.touches[0].clientX, e.touches[0].clientY);
  }, { passive: false });
  window.addEventListener("touchend", onDragEnd);
  window.addEventListener("touchcancel", onDragEnd);

  // Single on/off pair for Edit mode as a whole now - pencil badges, the
  // drag/resize overlay, and the live bindings-check badges all come on and
  // go off together.
  function startEditMode() {
    editModeOn = true;
    editModeToggle.classList.add("active");
    editModeToolbar.hidden = false;
    renderEditBadges();
    if (config) {
      placementGrid = { ...(config.grid || { rows: 12, cols: 10 }) };
      placementControls = config.controls.map(c => ({ ...c }));
      placementSections = (config.sections || []).map(s => ({ ...s }));
    }
    renderPlacementOverlays();
    startBindOverlay();
  }
  function stopEditMode() {
    editModeOn = false;
    editModeToggle.classList.remove("active");
    editModeToolbar.hidden = true;
    clearEditBadges();
    activeDrag = null;
    placementGrid = null;
    placementControls = null;
    placementSections = null;
    clearPlacementOverlays();
    stopBindOverlay();
  }

  editModeToggle.addEventListener("click", () => {
    if (editModeOn) { stopEditMode(); return; }
    startEditMode();
  });

  // ---------- control add/edit/grid-size state ----------
  // Shared by the quick-edit pencil, the "+ Add Control" toolbar button,
  // and the Grid Size form (all defined further below) - each of those
  // loads a fresh draft via loadFreshDraft(), does its own thing with it,
  // and persists via saveDraftNow()/persistLayout() rather than a separate
  // full-screen "Save Layout" step.

  const FEEDBACK_FIELDS = [
    "", "docked", "landed", "landing_gear_down", "shields_up", "supercruise",
    "flight_assist_off", "hardpoints_deployed", "in_wing", "lights_on", "cargo_scoop_deployed",
    "silent_running", "scooping_fuel", "srv_handbrake", "srv_turret_view", "srv_turret_retracted",
    "srv_drive_assist", "fsd_mass_locked", "fsd_charging", "fsd_cooldown", "low_fuel", "overheating",
    "has_lat_long", "in_danger", "being_interdicted", "in_main_ship", "in_fighter", "in_srv",
    "hud_analysis_mode", "night_vision", "altitude_from_average_radius", "fsd_jump",
    "srv_high_beam", "map_open",
    // Flags2 - on-foot/multicrew/thermal states. Mostly irrelevant while
    // flying your own ship, genuinely useful if you ever play on-foot content.
    "on_foot", "in_taxi", "in_multicrew", "on_foot_in_station", "on_foot_on_planet",
    "aim_down_sight", "low_oxygen", "low_health", "cold", "hot", "very_cold", "very_hot",
    "glide_mode", "on_foot_in_hangar", "on_foot_social_space", "on_foot_exterior",
    "breathable_atmosphere", "telepresence_multicrew", "physical_multicrew",
    "fsd_hyperdrive_charging", "supercruise_overdrive", "supercruise_assist",
  ];
  const AXIS_NAMES = ["X", "Y", "Z", "RX", "RY", "RZ", "SL0", "SL1"];

  // Every live game-data field a "readout" control can display, and how to
  // format it - unit/decimals are applied automatically from here when you
  // pick a field (see openControlForm's save handler), so the form itself
  // only asks "which field", never "how many decimal places". Keys have to
  // match exactly what StatusReader/JournalReader/JournalPollService
  // broadcast server-side (see their own comments for what each one means
  // and where it comes from - Status.json vs. the journal vs. NavRoute.json).
  const DATA_FIELDS = [
    { key: "nav_current_system", label: "Current system" },
    { key: "nav_destination_name", label: "Current destination" },
    { key: "nav_target_system", label: "Nav route: target system" },
    { key: "nav_jumps_remaining", label: "Nav route: jumps remaining" },
    { key: "nav_distance_ly", label: "Nav route: distance to destination", unit: "ly", decimals: 1 },
    { key: "scan_ship", label: "Scanner: target ship type" },
    { key: "scan_pilot_name", label: "Scanner: target pilot name" },
    { key: "scan_pilot_rank", label: "Scanner: target pilot rank" },
    { key: "scan_faction", label: "Scanner: target faction" },
    { key: "scan_legal_status", label: "Scanner: target legal status" },
    { key: "scan_shield_pct", label: "Scanner: target shield %", unit: "%" },
    { key: "scan_hull_pct", label: "Scanner: target hull %", unit: "%" },
    { key: "scan_bounty", label: "Scanner: target bounty", unit: "CR" },
    { key: "balance", label: "Credit balance", unit: "CR" },
    { key: "fuel_main", label: "Fuel (main tank)", unit: "t", decimals: 1 },
    { key: "fuel_reservoir", label: "Fuel (reservoir)", unit: "t", decimals: 2 },
    { key: "cargo", label: "Cargo", unit: "t", decimals: 1 },
    { key: "fire_group", label: "Current firegroup" },
    { key: "legal_state", label: "Legal state" },
    { key: "gui_focus_name", label: "Active GUI panel/screen" },
    { key: "body_name", label: "Current body name" },
    { key: "heading", label: "Heading", unit: "°" },
    { key: "altitude", label: "Altitude", unit: "m", decimals: 0 },
    { key: "oxygen", label: "Oxygen (on foot)", unit: "%", decimals: 0 },
    { key: "health", label: "Health (on foot)", unit: "%", decimals: 0 },
    { key: "temperature", label: "Temperature (on foot)", unit: "K", decimals: 0 },
    { key: "gravity", label: "Gravity (on foot)", unit: "G", decimals: 2 },
    { key: "selected_weapon", label: "Selected weapon (on foot)" },
  ];

  // Curated field list the "Active when" condition picker on a control
  // state offers (see openControlForm's states UI, further down) - every
  // plain boolean flag from FEEDBACK_FIELDS (kind "bool", condition is just
  // "is true"/"is false"), plus the two small named enums a state condition
  // can usefully match one exact value of. Server-side (PanelHub) doesn't
  // actually restrict when_field to this list at all - any key the live
  // state dict carries works - this is just what the UI offers up front.
  const CONDITION_FIELDS = [
    ...FEEDBACK_FIELDS.filter(f => f).map(f => ({ key: f, kind: "bool" })),
    {
      key: "gui_focus_name", kind: "enum",
      options: [
        { value: "no_focus", label: "No focus" },
        { value: "internal_panel", label: "Internal panel" },
        { value: "external_panel", label: "External panel" },
        { value: "comms_panel", label: "Comms panel" },
        { value: "role_panel", label: "Role panel" },
        { value: "station_services", label: "Station services" },
        { value: "galaxy_map", label: "Galaxy map" },
        { value: "system_map", label: "System map" },
        { value: "orrery", label: "Orrery" },
        { value: "fss_mode", label: "FSS mode" },
        { value: "saa_mode", label: "SAA mode" },
        { value: "codex", label: "Codex" },
      ],
    },
    {
      key: "legal_state", kind: "enum",
      options: ["Clean", "IllegalCargo", "Speeding", "Wanted", "Hostile", "PassengerWanted", "Warrant", "Allied", "Thargoid"]
        .map(v => ({ value: v, label: v })),
    },
  ];

  // ---------- template labels: "{field_name}" in a label/title ----------
  // Lets any control label or section title embed a live game-data value
  // directly - "Map mode {gui_focus_name}" renders as "Map mode galaxy_map"
  // and stays live from then on, same as a readout tile, just inline in
  // text you write yourself instead of a dedicated field+unit+decimals
  // picker. Purely cosmetic (same as everything else in this file) - it
  // never reaches the server at all, config.json just stores the raw
  // "{...}" text verbatim and PanelHub never looks at Label's contents.
  // Not restricted to any particular field list - same "any key the live
  // state dict carries works" spirit as a state's when_field.
  const TEMPLATE_FIELD_RE = /\{([a-zA-Z0-9_]+)\}/g;

  function hasTemplate(str) {
    return typeof str === "string" && /\{[a-zA-Z0-9_]+\}/.test(str);
  }

  // A field that isn't in `values` yet (nothing broadcast this session) or
  // whose value is null is left as the literal "{field_name}" text rather
  // than disappearing into blank/"null" - that reads as "still waiting on
  // data" (or "you mistyped the field name"), not as a rendering bug.
  function renderTemplate(str, values) {
    return str.replace(TEMPLATE_FIELD_RE, (whole, key) => {
      if (!Object.prototype.hasOwnProperty.call(values, key)) return whole;
      const v = values[key];
      if (v === null || v === undefined) return whole;
      return typeof v === "boolean" ? (v ? "true" : "false") : String(v);
    });
  }

  // Same field-equals-value check as PanelHub.ConditionMatches server-side -
  // see that comment for why booleans compare as lowercase "true"/"false"
  // and everything else via plain string equality.
  function stateConditionMatches(s, values) {
    if (!s.when_field) return false;
    if (!Object.prototype.hasOwnProperty.call(values, s.when_field)) return false;
    const v = values[s.when_field];
    if (v === null || v === undefined) return false;
    return String(v).toLowerCase() === String(s.when_value ?? "").toLowerCase();
  }

  // The control's label/binding as they actually are RIGHT NOW, given the
  // live game state - see PanelHub.ResolveEffective, its exact server-side
  // twin (this one only ever drives what gets RENDERED; the server
  // re-resolves independently, from its own live state, at the moment a tap
  // actually lands - see PanelHub.HandleActionAsync - so a client that's
  // cosmetically a tick behind can never cause the wrong thing to fire).
  function evaluateControlState(control, values) {
    if (!control.states || control.states.length === 0) return control;
    for (const s of control.states) {
      if (!stateConditionMatches(s, values)) continue;
      return {
        ...control,
        label: s.label ?? control.label,
        vjoy_axis: s.vjoy_axis ?? control.vjoy_axis,
        vjoy_button: s.vjoy_button ?? control.vjoy_button,
        feedback: s.feedback ?? control.feedback,
        invert_feedback: s.invert_feedback ?? control.invert_feedback,
        set_axis_value: s.set_axis_value ?? control.set_axis_value,
        fire_on_release: s.fire_on_release ?? control.fire_on_release,
      };
    }
    return control;
  }

  const formOverlay = document.getElementById("control-form-overlay");
  const formEl = document.getElementById("control-form");

  let draftControls = null; // working copy while a form/grid-size edit is open; null otherwise
  let draftGrid = null;     // { rows, cols }
  let draftSections = null; // working copy of sections, same lifetime as draftControls/draftGrid
  let draftButtonCount = 32; // fallback until the first loadFreshDraft() fetches the real count

  // ---------- control add/edit form ----------
  // Placement itself is no longer decided from this form at all - a new
  // control just lands on the first free 1x1 cell (firstFreeCell below),
  // and an existing control keeps whatever cell(s) it already occupies;
  // either way, the drag/resize toggle on the main view (see further up)
  // is how you actually move or resize it afterward. That replaced the old
  // tap-two-corners grid picker this form used to open via a "Choose
  // Placement" button - direct dragging turned out to just be easier.

  // Only loose controls (no section_id) occupy overall-grid space - a
  // section member's grid_row/grid_col are relative to its OWN section, not
  // comparable to an overall-grid cell at all. A section's own box does
  // reserve its footprint here, same as a control would.
  function cellTaken(row, col, excludeIdx) {
    const hitsControl = draftControls.some((c, i) => {
      if (i === excludeIdx || c.section_id) return false;
      const rowEnd = c.grid_row + (c.grid_row_span || 1) - 1;
      const colEnd = c.grid_col + (c.grid_col_span || 1) - 1;
      return row >= c.grid_row && row <= rowEnd && col >= c.grid_col && col <= colEnd;
    });
    if (hitsControl) return true;
    return (draftSections || []).some(s => {
      const rowEnd = s.grid_row + s.grid_row_span - 1;
      const colEnd = s.grid_col + s.grid_col_span - 1;
      return row >= s.grid_row && row <= rowEnd && col >= s.grid_col && col <= colEnd;
    });
  }

  function firstFreeCell(excludeIdx) {
    for (let r = 1; r <= draftGrid.rows; r++) {
      for (let c = 1; c <= draftGrid.cols; c++) {
        if (!cellTaken(r, c, excludeIdx)) return { row: r, col: c, rowSpan: 1, colSpan: 1 };
      }
    }
    return { row: 1, col: 1, rowSpan: 1, colSpan: 1 }; // grid's full - land on 1,1, Confirm will flag the conflict
  }

  // Lowest-numbered vJoy button not already claimed by another control -
  // used to pre-fill the "vJoy button" dropdown so you don't have to open
  // it and hunt for a free one yourself just to make a reasonable choice.
  function firstFreeButton(excludeIdx) {
    const used = new Set(
      draftControls
        .filter((c, i) => i !== excludeIdx && c.vjoy_button != null)
        .map(c => c.vjoy_button)
    );
    for (let b = 1; b <= draftButtonCount; b++) {
      if (!used.has(b)) return b;
    }
    return 1; // every button's already used - land on 1, same as firstFreeCell's full-grid fallback
  }

  // The control's "id" is purely an internal key (a WebSocket message
  // routes on it, config.json is keyed by it) - nothing a person should
  // ever have to type or think about. A new control's id is generated from
  // its label right when you save, and never shown in the form at all;
  // editing an existing control keeps its original id even if you change
  // the label, so nothing that already references it (a saved layout, a
  // in-flight WebSocket message) gets invalidated mid-edit.
  function slugify(label) {
    const base = label.toLowerCase().trim().replace(/[^a-z0-9]+/g, "_").replace(/^_+|_+$/g, "");
    return base || "control";
  }

  function generateId(label, excludeIdx) {
    const base = slugify(label);
    const taken = new Set(draftControls.filter((c, i) => i !== excludeIdx).map(c => c.id));
    if (!taken.has(base)) return base;
    let n = 2;
    while (taken.has(`${base}_${n}`)) n++;
    return `${base}_${n}`;
  }

  function generateSectionId(label, excludeIdx) {
    const base = slugify(label);
    const taken = new Set(draftSections.filter((s, i) => i !== excludeIdx).map(s => s.id));
    if (!taken.has(base)) return base;
    let n = 2;
    while (taken.has(`${base}_${n}`)) n++;
    return `${base}_${n}`;
  }

  // Is an NxN area starting at (row, col) free of every loose control and
  // every other section? Used to auto-place a newly added section - same
  // "reserves its footprint" rule cellTaken applies for a single cell.
  function sectionAreaFree(row, col, size, excludeIdx) {
    if (row + size - 1 > draftGrid.rows || col + size - 1 > draftGrid.cols) return false;
    const cand = { grid_row: row, grid_col: col, grid_row_span: size, grid_col_span: size };
    const hitsControl = draftControls.some(c => {
      if (c.section_id) return false;
      return rectsOverlap(cand, { grid_row: c.grid_row, grid_col: c.grid_col, grid_row_span: c.grid_row_span || 1, grid_col_span: c.grid_col_span || 1 });
    });
    if (hitsControl) return false;
    return !draftSections.some((s, i) => i !== excludeIdx && rectsOverlap(cand, s));
  }

  // Default new-section size: try 4x4 first (comfortable room for a
  // handful of controls), shrinking down if the grid's too small or
  // already too full - same "just land somewhere, the drag/resize handles
  // sort out the rest" spirit as firstFreeCell's own full-grid fallback.
  function firstFreeSectionArea() {
    for (const size of [4, 3, 2, 1]) {
      for (let r = 1; r + size - 1 <= draftGrid.rows; r++) {
        for (let c = 1; c + size - 1 <= draftGrid.cols; c++) {
          if (sectionAreaFree(r, c, size, undefined)) {
            return { grid_row: r, grid_col: c, grid_row_span: size, grid_col_span: size };
          }
        }
      }
    }
    return { grid_row: 1, grid_col: 1, grid_row_span: 1, grid_col_span: 1 }; // grid's full - land on 1,1, Confirm will flag the conflict
  }

  // Deleting a section shouldn't delete what's inside it - convert every
  // member's section-relative position back into an absolute one, anchored
  // at the section's own current position, and clear its section_id, so it
  // simply lands back on the overall grid exactly where it visually was
  // (guaranteed not to overlap anything else there, since that whole
  // rectangle was reserved by the section a moment ago and nothing else was
  // sitting on it).
  function unassignSectionMembers(section) {
    draftControls.forEach(c => {
      if (c.section_id !== section.id) return;
      c.grid_row = section.grid_row + c.grid_row - 1;
      c.grid_col = section.grid_col + c.grid_col - 1;
      c.section_id = undefined;
    });
  }

  // onSaved is called (and awaited) right after a successful save (or
  // delete) - the quick-edit pencil, the "+ Add Control" toolbar button,
  // and Delete all persist immediately via this, there's no separate
  // list-level "Save Layout" step any more.
  function openControlForm(idx, onSaved) {
    const existing = idx === undefined ? null : draftControls[idx];
    const draft = existing ? { ...existing } : {
      id: "", type: "toggle", label: "",
      ...firstFreeCell(undefined),
    };
    if (existing) {
      draft.grid_row = existing.grid_row; draft.grid_col = existing.grid_col;
      draft.grid_row_span = existing.grid_row_span || 1; draft.grid_col_span = existing.grid_col_span || 1;
    } else {
      draft.grid_row = draft.row; draft.grid_col = draft.col;
      draft.grid_row_span = draft.rowSpan; draft.grid_col_span = draft.colSpan;
    }

    formEl.innerHTML = `
      <h3>${existing ? "Edit" : "Add"} Control</h3>

      <!-- Base is always the first tab and always exists; one more tab per
           ControlDef.States entry, plus a trailing "+ Add State" tab.
           Switching tabs re-fills the SAME label/binding fields below with
           whichever tab's own values (see loadTab/stashTab) - only the
           condition ("Active when") row is state-tab-only. Hidden entirely
           for axis/readout, which don't support states at all. -->
      <div id="f-states-section">
        <label>States (context-dependent label/binding)</label>
        <div class="states-tabbar" id="f-states-tabbar"></div>
        <div id="f-state-condition-fields">
          <label>Active when</label>
          <select id="f-state-field"></select>
          <select id="f-state-value"></select>
        </div>
        <button class="edit-btn edit-btn-secondary" type="button" id="f-state-delete">Delete this state</button>
      </div>

      <label>Label</label>
      <input type="text" id="f-label">
      <div class="field-hint" id="f-label-hint"></div>
      <label>Type</label>
      <select id="f-type">
        <option value="toggle">Toggle (tap on/off)</option>
        <option value="momentary">Momentary (held while touched)</option>
        <option value="axis">Axis (slider)</option>
        <option value="axis_preset">Axis Preset (tap to set an axis to a fixed %, no ED binding needed)</option>
        <option value="readout">Readout (display live game data, read-only)</option>
        <option value="body_list">Body Intel List (worth-mapping planets in the current system)</option>
        <option value="alert">Alert Banner (lights up red when a condition is true, e.g. in danger)</option>
      </select>

      <div id="f-axis-fields">
        <label>vJoy axis</label>
        <select id="f-axis"></select>
      </div>

      <div id="f-axis-only-fields">
        <div class="checkbox-row">
          <input type="checkbox" id="f-spring-return">
          <label for="f-spring-return">Spring-loaded (snaps back to 0 the instant you let go)</label>
        </div>
        <label>Orientation</label>
        <select id="f-orientation">
          <option value="vertical">Vertical (drag up/down)</option>
          <option value="horizontal">Horizontal (drag left/right)</option>
        </select>
        <label>Label position</label>
        <select id="f-label-position"></select>
        <div class="field-hint">The live % readout always sits at the opposite end from the Label - useful if your thumb dragging in from one side ends up covering the number.</div>
      </div>

      <div id="f-axis-preset-fields">
        <label>Set axis to this % when tapped</label>
        <input type="number" id="f-axis-preset-pct" min="0" max="100" placeholder="e.g. 75">
      </div>

      <div id="f-fire-on-release-fields">
        <div class="checkbox-row">
          <input type="checkbox" id="f-fire-on-release">
          <label for="f-fire-on-release">Fire on release (hold to arm, no ED input yet - the tap only lands the instant you let go, for precise timing)</label>
        </div>
      </div>

      <div id="f-button-fields">
        <label>vJoy button</label>
        <select id="f-button"></select>
        <label>Feedback field (optional - lights this button up from Status.json)</label>
        <select id="f-feedback"></select>
        <div class="checkbox-row">
          <input type="checkbox" id="f-invert">
          <label for="f-invert">Invert feedback (the flag means "off")</label>
        </div>
      </div>

      <div id="f-readout-fields">
        <label>Data field to display</label>
        <select id="f-data-field"></select>
      </div>

      <div id="f-alert-fields">
        <label>Light up when</label>
        <select id="f-alert-field"></select>
        <select id="f-alert-value"></select>
        <div class="field-hint">The Label above is what the banner shows once lit - e.g. "⚠ IN DANGER" or "⚠ INTERDICTED".</div>
      </div>

      <div class="form-error" id="f-error"></div>
      <div class="form-actions">
        <button class="edit-btn edit-btn-secondary" id="f-cancel">Cancel</button>
        ${existing ? '<button class="edit-btn edit-btn-danger" id="f-delete">Delete</button>' : ""}
        <button class="edit-btn edit-btn-primary" id="f-save">${existing ? "Update" : "Add"}</button>
      </div>
    `;

    // Live preview for "{field_name}" template labels (see "template
    // labels" in app.js's own comments) - shows what the label would
    // render as RIGHT NOW, using whatever this tablet last heard over the
    // websocket (lastKnownState), or the plain how-to tip when the label
    // has no template in it at all. loadTab (below) also calls this
    // whenever it re-fills #f-label programmatically (switching tabs
    // doesn't fire an "input" event on its own).
    const labelInput = formEl.querySelector("#f-label");
    const labelHintEl = formEl.querySelector("#f-label-hint");
    function updateLabelHint() {
      const val = labelInput.value;
      labelHintEl.textContent = hasTemplate(val)
        ? `Preview right now: "${renderTemplate(val, lastKnownState)}"`
        : 'Tip: use {field_name} to show live data in the label, e.g. "Map mode {gui_focus_name}".';
    }
    labelInput.addEventListener("input", updateLabelHint);

    const axisSel = formEl.querySelector("#f-axis");
    AXIS_NAMES.forEach(a => { const o = document.createElement("option"); o.value = a; o.textContent = a; axisSel.appendChild(o); });

    // Label position wording depends on which orientation is picked (top/
    // bottom for vertical, left/right for horizontal) - same "start"/"end"
    // value either way (see ControlDef.LabelPosition), just relabeled so it
    // reads naturally, re-synced whenever Orientation changes.
    const orientationSel = formEl.querySelector("#f-orientation");
    const labelPositionSel = formEl.querySelector("#f-label-position");
    function syncLabelPositionOptions() {
      const horizontal = orientationSel.value === "horizontal";
      const prev = labelPositionSel.value || "start";
      labelPositionSel.innerHTML = "";
      const opts = horizontal
        ? [{ value: "start", label: "Left (today's default)" }, { value: "end", label: "Right" }]
        : [{ value: "start", label: "Top (today's default)" }, { value: "end", label: "Bottom" }];
      opts.forEach(o => { const el = document.createElement("option"); el.value = o.value; el.textContent = o.label; labelPositionSel.appendChild(el); });
      labelPositionSel.value = prev;
    }
    orientationSel.addEventListener("change", syncLabelPositionOptions);

    const fbSel = formEl.querySelector("#f-feedback");
    FEEDBACK_FIELDS.forEach(f => { const o = document.createElement("option"); o.value = f; o.textContent = f || "(none)"; fbSel.appendChild(o); });

    const dataFieldSel = formEl.querySelector("#f-data-field");
    DATA_FIELDS.forEach(f => { const o = document.createElement("option"); o.value = f.key; o.textContent = f.label; dataFieldSel.appendChild(o); });

    // Alert banner condition - exact same CONDITION_FIELDS-driven
    // field/value pair as a control state's "Active when" row below (see
    // stateFieldSel/stateValueSel and syncStateValueOptions), just its own
    // separate pair of <select>s since an alert isn't a state and doesn't
    // share the states tab UI at all.
    const alertFieldSel = formEl.querySelector("#f-alert-field");
    CONDITION_FIELDS.forEach(f => { const o = document.createElement("option"); o.value = f.key; o.textContent = f.key; alertFieldSel.appendChild(o); });
    const alertValueSel = formEl.querySelector("#f-alert-value");
    function syncAlertValueOptions() {
      const field = CONDITION_FIELDS.find(f => f.key === alertFieldSel.value) || CONDITION_FIELDS[0];
      alertValueSel.innerHTML = "";
      const opts = field.kind === "bool" ? [{ value: "true", label: "true" }, { value: "false", label: "false" }] : field.options;
      opts.forEach(o => { const el = document.createElement("option"); el.value = o.value; el.textContent = o.label; alertValueSel.appendChild(el); });
    }
    alertFieldSel.addEventListener("change", syncAlertValueOptions);

    // vJoy button dropdown: every button the joystick is actually
    // configured with right now (draftButtonCount, fetched live from vJoy -
    // never hardcoded), each one labeled with whichever other control
    // already uses it so you can see at a glance what's genuinely free.
    // Doesn't stop you picking an already-used one on purpose - it just
    // tells you so up front instead of you having to go find out yourself.
    const btnSel = formEl.querySelector("#f-button");
    for (let b = 1; b <= draftButtonCount; b++) {
      const usedBy = draftControls.find((c, i) => i !== idx && c.vjoy_button === b);
      const o = document.createElement("option");
      o.value = String(b);
      o.textContent = usedBy ? `Button ${b} — used by ${usedBy.label}` : `Button ${b}`;
      btnSel.appendChild(o);
    }

    // ---------- states: tabs (see the "States" div at the top of the form) ----------
    // Base is always tab -1 (draft itself); every ControlDef.States entry is
    // one more tab (draftStates). Only one shared set of label/binding
    // fields exists in the DOM - switching tabs stashes whatever's currently
    // typed into whichever tab you're leaving (stashTab), then re-fills the
    // same fields from whichever tab you're entering (loadTab). Only
    // meaningful for toggle/momentary/axis_preset - see syncTypeFields below.
    const stateFieldSel = formEl.querySelector("#f-state-field");
    CONDITION_FIELDS.forEach(f => { const o = document.createElement("option"); o.value = f.key; o.textContent = f.key; stateFieldSel.appendChild(o); });
    const stateValueSel = formEl.querySelector("#f-state-value");
    function syncStateValueOptions() {
      const field = CONDITION_FIELDS.find(f => f.key === stateFieldSel.value) || CONDITION_FIELDS[0];
      stateValueSel.innerHTML = "";
      const opts = field.kind === "bool" ? [{ value: "true", label: "true" }, { value: "false", label: "false" }] : field.options;
      opts.forEach(o => { const el = document.createElement("option"); el.value = o.value; el.textContent = o.label; stateValueSel.appendChild(el); });
    }
    stateFieldSel.addEventListener("change", syncStateValueOptions);

    let draftStates = existing ? (existing.states || []).map(s => ({ ...s })) : [];
    let currentTab = -1; // -1 = Base (draft itself)

    function generateStateId() {
      const taken = new Set(draftStates.map(s => s.id));
      let n = 1;
      while (taken.has(`state_${n}`)) n++;
      return `state_${n}`;
    }

    // A new state starts as a copy of whatever's currently in the shared
    // fields (base, or another already-open tab) - so by default it changes
    // nothing, and you only need to edit whichever field(s) actually differ
    // for that state, same spirit as duplicating a slide to edit one thing.
    function makeStateDefaults() {
      const type = formEl.querySelector("#f-type").value;
      const s = {
        id: generateStateId(),
        when_field: CONDITION_FIELDS[0].key,
        when_value: CONDITION_FIELDS[0].kind === "bool" ? "true" : CONDITION_FIELDS[0].options[0].value,
        label: formEl.querySelector("#f-label").value.trim() || draft.label,
      };
      if (type === "axis_preset") {
        const pct = parseFloat(formEl.querySelector("#f-axis-preset-pct").value);
        s.set_axis_value = isNaN(pct) ? 0.75 : pct / 100;
        s.fire_on_release = formEl.querySelector("#f-fire-on-release").checked;
      } else {
        s.vjoy_button = parseInt(formEl.querySelector("#f-button").value, 10) || firstFreeButton(idx);
        if (type === "toggle") s.fire_on_release = formEl.querySelector("#f-fire-on-release").checked;
        s.feedback = fbSel.value || undefined;
        s.invert_feedback = formEl.querySelector("#f-invert").checked;
      }
      return s;
    }

    function loadTab(tab) {
      currentTab = tab;
      const src = tab === -1 ? draft : draftStates[tab];
      formEl.querySelector("#f-label").value = src.label || "";
      updateLabelHint();
      axisSel.value = src.vjoy_axis || draft.vjoy_axis || "X";
      formEl.querySelector("#f-axis-preset-pct").value =
        src.set_axis_value != null ? Math.round(src.set_axis_value * 100) : "";
      formEl.querySelector("#f-fire-on-release").checked = !!src.fire_on_release;
      btnSel.value = String(src.vjoy_button ?? firstFreeButton(idx));
      fbSel.value = src.feedback || "";
      formEl.querySelector("#f-invert").checked = !!src.invert_feedback;

      const onState = tab !== -1;
      formEl.querySelector("#f-state-condition-fields").hidden = !onState;
      formEl.querySelector("#f-state-delete").hidden = !onState;
      if (onState) {
        stateFieldSel.value = src.when_field || CONDITION_FIELDS[0].key;
        syncStateValueOptions();
        stateValueSel.value = src.when_value ?? "";
      }
      renderStateTabs();
    }

    function stashTab(tab) {
      const dst = tab === -1 ? draft : draftStates[tab];
      if (!dst) return;
      dst.label = formEl.querySelector("#f-label").value.trim();
      const type = formEl.querySelector("#f-type").value;
      if (type === "axis_preset") {
        const pct = parseFloat(formEl.querySelector("#f-axis-preset-pct").value);
        if (!isNaN(pct)) dst.set_axis_value = pct / 100;
        dst.fire_on_release = formEl.querySelector("#f-fire-on-release").checked;
      } else if (type === "toggle" || type === "momentary") {
        const btn = parseInt(formEl.querySelector("#f-button").value, 10);
        if (!isNaN(btn)) dst.vjoy_button = btn;
        if (type === "toggle") dst.fire_on_release = formEl.querySelector("#f-fire-on-release").checked;
        dst.feedback = fbSel.value || undefined;
        dst.invert_feedback = formEl.querySelector("#f-invert").checked;
      }
      if (tab !== -1) {
        dst.when_field = stateFieldSel.value;
        dst.when_value = stateValueSel.value;
      }
    }
    // Covers the fields that are never per-tab, for every type - the vJoy
    // axis dropdown is shared DOM (#f-axis) but "which axis" is a base-only
    // property even for axis_preset (a state can override the SET VALUE,
    // never which axis it targets - see PanelHub.Validate), so it belongs
    // here rather than in stashTab. "axis"/"readout" never show the states
    // UI at all (currentTab always stays -1 for them), so this always
    // targets `draft` for those two - same effect as the old direct-from-
    // DOM reads, just funneled through the same one function so the save
    // handler below can read every type's fields from `draft` uniformly,
    // regardless of which tab (if any) happens to be open right now.
    function stashBaseOnlyFields() {
      const type = formEl.querySelector("#f-type").value;
      if (type === "axis") {
        draft.vjoy_axis = axisSel.value;
        draft.spring_return = formEl.querySelector("#f-spring-return").checked;
        draft.orientation = orientationSel.value;
        draft.label_position = labelPositionSel.value;
      } else if (type === "axis_preset") {
        draft.vjoy_axis = axisSel.value;
      } else if (type === "readout") {
        draft.data_field = dataFieldSel.value;
      } else if (type === "alert") {
        draft.when_field = alertFieldSel.value;
        draft.when_value = alertValueSel.value;
      }
    }

    function renderStateTabs() {
      const bar = formEl.querySelector("#f-states-tabbar");
      bar.innerHTML = "";
      const mk = (text, cls, onClick) => {
        const b = document.createElement("button");
        b.type = "button"; b.className = cls; b.textContent = text;
        b.addEventListener("click", onClick);
        return b;
      };
      bar.appendChild(mk("Base", "state-tab" + (currentTab === -1 ? " active" : ""), () => { stashTab(currentTab); loadTab(-1); }));
      draftStates.forEach((s, i) => {
        bar.appendChild(mk(s.label || `State ${i + 1}`, "state-tab" + (currentTab === i ? " active" : ""), () => { stashTab(currentTab); loadTab(i); }));
      });
      bar.appendChild(mk("+ Add State", "state-tab state-tab-add", () => {
        stashTab(currentTab);
        draftStates.push(makeStateDefaults());
        loadTab(draftStates.length - 1);
      }));
    }

    formEl.querySelector("#f-state-delete").addEventListener("click", () => {
      if (currentTab === -1) return;
      draftStates.splice(currentTab, 1);
      loadTab(-1);
    });

    formEl.querySelector("#f-type").value = draft.type;
    formEl.querySelector("#f-spring-return").checked = !!draft.spring_return;
    orientationSel.value = draft.orientation === "horizontal" ? "horizontal" : "vertical";
    syncLabelPositionOptions();
    labelPositionSel.value = draft.label_position === "end" ? "end" : "start";
    dataFieldSel.value = draft.data_field || DATA_FIELDS[0].key;
    alertFieldSel.value = draft.when_field || CONDITION_FIELDS[0].key;
    syncAlertValueOptions();
    alertValueSel.value = draft.when_value ?? "true";
    // Pre-fills every shared field from the Base tab, and renders the tab
    // bar - covers everything the old direct pre-fill used to do.
    loadTab(-1);

    function syncTypeFields() {
      const t = formEl.querySelector("#f-type").value;
      formEl.querySelector("#f-axis-fields").hidden = !(t === "axis" || t === "axis_preset");
      formEl.querySelector("#f-axis-only-fields").hidden = t !== "axis";
      formEl.querySelector("#f-axis-preset-fields").hidden = t !== "axis_preset";
      formEl.querySelector("#f-fire-on-release-fields").hidden = !(t === "toggle" || t === "axis_preset");
      formEl.querySelector("#f-button-fields").hidden = !(t === "toggle" || t === "momentary");
      formEl.querySelector("#f-readout-fields").hidden = t !== "readout";
      formEl.querySelector("#f-alert-fields").hidden = t !== "alert";
      // A live "axis" slider switching what it drives mid-drag would be
      // actively dangerous, and a readout has no binding to switch at all -
      // states are only offered for the three tap/hold "it does something"
      // types (see PanelHub.Validate's matching check).
      formEl.querySelector("#f-states-section").hidden = !(t === "toggle" || t === "momentary" || t === "axis_preset");
    }
    formEl.querySelector("#f-type").addEventListener("change", syncTypeFields);
    syncTypeFields();

    formEl.querySelector("#f-cancel").addEventListener("click", closeControlForm);

    // Same two-tap "Delete" → "Confirm Delete?" pattern the old Edit
    // Layout list's Remove button used - a plain Delete tap can't be an
    // accidental single mis-tap, since it takes a second tap within 3s to
    // actually go through.
    if (existing) {
      const deleteBtn = formEl.querySelector("#f-delete");
      deleteBtn.dataset.confirm = "0";
      deleteBtn.addEventListener("click", async () => {
        if (deleteBtn.dataset.confirm === "1") {
          draftControls.splice(idx, 1);
          closeControlForm();
          if (onSaved) await onSaved();
        } else {
          deleteBtn.dataset.confirm = "1";
          deleteBtn.textContent = "Confirm Delete?";
          setTimeout(() => {
            if (deleteBtn.isConnected) {
              deleteBtn.dataset.confirm = "0";
              deleteBtn.textContent = "Delete";
            }
          }, 3000);
        }
      });
    }

    formEl.querySelector("#f-save").addEventListener("click", async () => {
      const type = formEl.querySelector("#f-type").value;
      const errorEl = formEl.querySelector("#f-error");

      // Flush whatever's currently on-screen (Base, or a state tab - only
      // one shared set of DOM fields exists) back into its own model
      // object first. Every other tab's edits already got flushed the
      // moment you switched away from it (see loadTab/stashTab above) -
      // this just covers whichever tab is still open right now. Covers
      // axis/readout too, via stashBaseOnlyFields - those never show the
      // states UI, so currentTab is always -1 for them and stashTab alone
      // wouldn't touch their type-specific fields.
      stashTab(currentTab);
      stashBaseOnlyFields();

      const label = (draft.label || "").trim();
      if (!label) { errorEl.textContent = "Label is required."; return; }
      // The id is an internal implementation detail, not something to type
      // in - a new control gets one generated from its label right here
      // (deduped against everything else already in the layout); editing
      // keeps the control's existing id untouched, even if the label
      // changes, so nothing referencing it gets invalidated mid-edit.
      const id = existing ? existing.id : generateId(label, idx);

      const updated = {
        id, label, type,
        // section_id itself is never set from this form - see the "Drag
        // onto the section" placement overlay instead - it just has to
        // survive an edit of a control that already happens to be a
        // member of one.
        section_id: draft.section_id,
        grid_row: draft.grid_row, grid_col: draft.grid_col,
        grid_row_span: draft.grid_row_span, grid_col_span: draft.grid_col_span,
      };
      if (type === "axis") {
        updated.vjoy_axis = draft.vjoy_axis;
        updated.spring_return = !!draft.spring_return;
        // Both left unset (rather than always writing "vertical"/"start")
        // when they're just the default - keeps config.json uncluttered
        // for every axis control that never touched these, same spirit as
        // WriteJsonOpts dropping nulls server-side.
        if (draft.orientation === "horizontal") updated.orientation = "horizontal";
        if (draft.label_position === "end") updated.label_position = "end";
      } else if (type === "axis_preset") {
        updated.vjoy_axis = draft.vjoy_axis;
        if (draft.set_axis_value == null || isNaN(draft.set_axis_value) ||
            draft.set_axis_value < 0 || draft.set_axis_value > 1) {
          errorEl.textContent = "Set-to % must be a number between 0 and 100.";
          return;
        }
        updated.set_axis_value = draft.set_axis_value;
        updated.fire_on_release = !!draft.fire_on_release;
      } else if (type === "toggle") {
        if (!draft.vjoy_button || draft.vjoy_button < 1) {
          errorEl.textContent = "vJoy button must be a number, 1 or higher.";
          return;
        }
        updated.vjoy_button = draft.vjoy_button;
        updated.fire_on_release = !!draft.fire_on_release;
        if (draft.feedback) { updated.feedback = draft.feedback; updated.invert_feedback = !!draft.invert_feedback; }
      } else if (type === "readout") {
        const fieldKey = draft.data_field;
        const meta = DATA_FIELDS.find(f => f.key === fieldKey) || DATA_FIELDS[0];
        updated.data_field = fieldKey;
        updated.unit = meta.unit || undefined;
        updated.decimals = meta.decimals || 0;
      } else if (type === "body_list") {
        // Placement + a Label only (which can itself be a template, e.g.
        // "Bodies to Map: {nav_current_system}") - its actual content comes
        // entirely from live "bodies" broadcasts, never anything stored on
        // the control itself.
      } else if (type === "alert") {
        if (!draft.when_field) { errorEl.textContent = "Pick a field for the banner to watch."; return; }
        updated.when_field = draft.when_field;
        updated.when_value = draft.when_value ?? "true";
      } else { // momentary
        if (!draft.vjoy_button || draft.vjoy_button < 1) {
          errorEl.textContent = "vJoy button must be a number, 1 or higher.";
          return;
        }
        updated.vjoy_button = draft.vjoy_button;
        if (draft.feedback) { updated.feedback = draft.feedback; updated.invert_feedback = !!draft.invert_feedback; }
      }

      // States: only persisted for the three types that actually support
      // them (see PanelHub.Validate) - a leftover states list from before
      // a mid-edit type switch (e.g. this control was "toggle" with
      // states, then got switched to "axis" in this same edit) is simply
      // dropped rather than sent, since it wouldn't be valid for the new
      // type anyway. Each state's own fields were already flushed into
      // draftStates by stashTab, above.
      if (type === "toggle" || type === "momentary" || type === "axis_preset") {
        for (const s of draftStates) {
          if (!s.label || !s.label.trim()) {
            errorEl.textContent = `State "${s.id}" needs a label.`;
            return;
          }
          if (type === "axis_preset") {
            if (s.set_axis_value != null && (isNaN(s.set_axis_value) || s.set_axis_value < 0 || s.set_axis_value > 1)) {
              errorEl.textContent = `State "${s.label}" needs a set-to % between 0 and 100.`;
              return;
            }
          } else if (s.vjoy_button != null && s.vjoy_button < 1) {
            errorEl.textContent = `State "${s.label}" needs a valid vJoy button (1 or higher).`;
            return;
          }
        }
        updated.states = draftStates.map(s => ({ ...s }));
      }

      // Overlap is a cheap safety net - a new control's first-free-cell
      // already avoided one, and an existing control's cell(s) can't
      // change from this form at all any more (that's what the drag/resize
      // toggle on the main view is for), so this should never actually
      // trigger in practice. Skipped entirely for a control that's a
      // section member: its position is untouched by this form, and its
      // small section-relative numbers aren't comparable to a loose
      // control's overall-grid ones anyway (see rectsOverlap's own
      // coordinate-space assumptions).
      const overlapWith = updated.section_id ? null : draftControls.find((c, i) => {
        if (i === idx || c.section_id) return false;
        const rowEnd = c.grid_row + (c.grid_row_span || 1) - 1;
        const colEnd = c.grid_col + (c.grid_col_span || 1) - 1;
        const uRowEnd = updated.grid_row + updated.grid_row_span - 1;
        const uColEnd = updated.grid_col + updated.grid_col_span - 1;
        return updated.grid_row <= rowEnd && c.grid_row <= uRowEnd && updated.grid_col <= colEnd && c.grid_col <= uColEnd;
      });
      if (overlapWith) { errorEl.textContent = `Placement overlaps "${overlapWith.label}" - choose a different area.`; return; }

      if (idx === undefined) draftControls.push(updated);
      else draftControls[idx] = updated;

      closeControlForm();
      if (onSaved) await onSaved();
    });

    formOverlay.hidden = false;
  }

  function closeControlForm() {
    formOverlay.hidden = true;
    formEl.innerHTML = "";
  }

  // ---------- section add/edit form ----------
  // Deliberately tiny compared to the control form - a section is just a
  // labeled box, nothing about vJoy/game data applies to it. Placement
  // itself works the same way it does for a control: a new section lands
  // on the first free area (firstFreeSectionArea), and moving/resizing an
  // existing one only happens via the placement overlay's drag handles on
  // the main view - never from this form.
  function openSectionForm(idx, onSaved) {
    const existing = idx === undefined ? null : draftSections[idx];
    const draft = existing ? { ...existing } : { id: "", label: "", ...firstFreeSectionArea() };

    formEl.innerHTML = `
      <h3>${existing ? "Edit" : "Add"} Section</h3>
      <label>Label</label>
      <input type="text" id="fs-label">
      <div class="field-hint" id="fs-label-hint"></div>
      <div class="form-error" id="fs-error"></div>
      <div class="form-actions">
        <button class="edit-btn edit-btn-secondary" id="fs-cancel">Cancel</button>
        ${existing ? '<button class="edit-btn edit-btn-danger" id="fs-delete">Delete</button>' : ""}
        <button class="edit-btn edit-btn-primary" id="fs-save">${existing ? "Update" : "Add"}</button>
      </div>
    `;

    formEl.querySelector("#fs-label").value = draft.label;

    // Same live template preview as the control form's Label field - see
    // that form's own comment for why (hasTemplate/renderTemplate, "template
    // labels" above).
    const fsLabelInput = formEl.querySelector("#fs-label");
    const fsLabelHintEl = formEl.querySelector("#fs-label-hint");
    function updateFsLabelHint() {
      const val = fsLabelInput.value;
      fsLabelHintEl.textContent = hasTemplate(val)
        ? `Preview right now: "${renderTemplate(val, lastKnownState)}"`
        : 'Tip: use {field_name} to show live data in the title, e.g. "Map mode {gui_focus_name}".';
    }
    fsLabelInput.addEventListener("input", updateFsLabelHint);
    updateFsLabelHint();

    formEl.querySelector("#fs-cancel").addEventListener("click", closeControlForm);

    // Same two-tap "Delete" -> "Confirm Delete?" pattern the control form
    // uses. Deleting a section never deletes its member controls - see
    // unassignSectionMembers - they just land back on the overall grid.
    if (existing) {
      const deleteBtn = formEl.querySelector("#fs-delete");
      deleteBtn.dataset.confirm = "0";
      deleteBtn.addEventListener("click", async () => {
        if (deleteBtn.dataset.confirm === "1") {
          unassignSectionMembers(draftSections[idx]);
          draftSections.splice(idx, 1);
          closeControlForm();
          if (onSaved) await onSaved();
        } else {
          deleteBtn.dataset.confirm = "1";
          deleteBtn.textContent = "Confirm Delete?";
          setTimeout(() => {
            if (deleteBtn.isConnected) {
              deleteBtn.dataset.confirm = "0";
              deleteBtn.textContent = "Delete";
            }
          }, 3000);
        }
      });
    }

    formEl.querySelector("#fs-save").addEventListener("click", async () => {
      const label = formEl.querySelector("#fs-label").value.trim();
      const errorEl = formEl.querySelector("#fs-error");
      if (!label) { errorEl.textContent = "Label is required."; return; }

      const id = existing ? existing.id : generateSectionId(label, idx);
      const updated = {
        id, label,
        grid_row: draft.grid_row, grid_col: draft.grid_col,
        grid_row_span: draft.grid_row_span, grid_col_span: draft.grid_col_span,
      };

      if (idx === undefined) draftSections.push(updated);
      else draftSections[idx] = updated;

      closeControlForm();
      if (onSaved) await onSaved();
    });

    formOverlay.hidden = false;
  }

  // POSTs a given grid+controls pair. Shared by the main-view quick-edit
  // pencil, the placement/resize overlay, and the Grid Size form below -
  // each keeps its own draft state (so none of them can clobber another's
  // in-progress edit) and just calls this to persist. The server broadcasts
  // the new config to every connected client (including this one) right
  // after a successful save, which rebuilds the panel view automatically.
  async function persistLayout(grid, controls, sections) {
    try {
      const res = await fetch("/api/config", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        // sections always sent explicitly, even when empty/unchanged by
        // whichever caller this is - omitting the key entirely would have
        // the server fall back to an empty list and silently wipe every
        // section on a save that had nothing to do with them (e.g. Grid
        // Size), which is exactly the kind of silent data loss this app
        // has already burned someone on once.
        body: JSON.stringify({ grid, controls, sections: sections || [] }),
      });
      const result = await res.json();
      return result.ok ? { ok: true } : { ok: false, error: result.error };
    } catch (e) {
      return { ok: false, error: "Couldn't reach the PC app to save." };
    }
  }

  // ---------- grid size form ----------
  // Its own tiny modal (reuses .control-form-overlay/.control-form styling)
  // rather than a field inside the control form - grid size is a property
  // of the whole panel, not of any one control. Shrinking past a control
  // that would no longer fit is caught server-side by the same Validate()
  // that already guards every other layout change, and reported here the
  // same way the control form reports a save failure.

  const gridSizeOverlay = document.getElementById("grid-size-overlay");
  const gsRowsInput = document.getElementById("gs-rows");
  const gsColsInput = document.getElementById("gs-cols");
  const gsError = document.getElementById("gs-error");

  async function openGridSizeForm() {
    await loadFreshDraft();
    gsRowsInput.value = draftGrid.rows;
    gsColsInput.value = draftGrid.cols;
    gsError.textContent = "";
    gridSizeOverlay.hidden = false;
  }

  function closeGridSizeForm() {
    gridSizeOverlay.hidden = true;
    draftControls = null;
    draftGrid = null;
    draftSections = null;
  }

  document.getElementById("gs-cancel").addEventListener("click", closeGridSizeForm);
  document.getElementById("gs-save").addEventListener("click", async () => {
    const rows = parseInt(gsRowsInput.value, 10);
    const cols = parseInt(gsColsInput.value, 10);
    if (!rows || rows < 1 || !cols || cols < 1) {
      gsError.textContent = "Rows and columns must both be numbers, 1 or higher.";
      return;
    }
    draftGrid.rows = rows;
    draftGrid.cols = cols;
    const result = await persistLayout(draftGrid, draftControls, draftSections);
    if (!result.ok) {
      gsError.textContent = `Couldn't save: ${result.error}`;
      return;
    }
    draftControls = null;
    draftGrid = null;
    draftSections = null;
    gridSizeOverlay.hidden = true;
  });

  document.getElementById("add-control-btn").addEventListener("click", quickAddControl);
  document.getElementById("add-section-btn").addEventListener("click", quickAddSection);
  document.getElementById("grid-size-btn").addEventListener("click", openGridSizeForm);

  connect();
})();
