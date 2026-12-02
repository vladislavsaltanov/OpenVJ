# Modulation slider visuals + floating inspector

## Intent

Modulation routes are edited as numbers — Сила / Окно / Ремап — and nothing on the parameter
slider shows what those numbers do. Make the motion visible where the user looks: a reachable-range
band and a live marker on every modulated Float parameter, plus a route scope that shows the routed
signal after Window and Remap. At the same time, free the inspector from the right column: it gets
its own window with sensible size limits, so the cards never have to fit a 298 px popup.

Visual direction: approved mockup B ("аналоговая подача") —
`.superpowers/brainstorm/52-1795966599/content/modulation-b-polished.html` (local, git-ignored).
Language: near-black panel, hairline tracks, square thumb, warm cream live marker, amber = audio
domain, teal = signal domain. Sentence-case labels, mono only for numbers, no ALL-CAPS, no
gradients or glows beyond the live marker.

## Goals

- Band on a modulated parameter track: union of the reachable parameter values of all active
  (non-muted) routes, clamped to the parameter declaration.
- Live marker: current modulated value (base + sum of route deltas), animated between updates.
- Route card scope: ~2 s of the routed signal, faded ghost of the raw source shape, domain accent,
  mute dims, a double end-tick when the route wants more than the parameter allows.
- Floating inspector: independent window, min 320×320, max 560×760 (also capped by the screen work
  area), remembers its size and position for the session, stays usable while the preview runs.
- No layout overflow anywhere between 320 and 560 px: ellipsis for source names and frequencies,
  `minmax(0,1fr)` grids, tabular numerals, no fixed columns that can outgrow the panel.

## Non-goals

- Redesigning node cards or their 2 px live meter.
- Per-route band colors (the parameter band is aggregate and neutral-warm; the route card carries
  the domain color).
- Audio-path or recording changes; persisting inspector geometry across restarts.
- Dragging routes between nodes.

## Approaches considered

### Inspector hosting

- **A. Bigger popup inside the right column.** Keep the modal scrim, raise the 298 px width and
  600 px height. Rejected: still bounded by the 380 px column; cannot satisfy "arbitrary size".
- **B. Window-wide Avalonia overlay.** Move the popup to the root grid so it can exceed the column.
  Rejected: `ViewportHost` is a native child HWND (`NativeControlHost`). Avalonia content cannot
  draw above a native child window (airspace); the existing settings and params overlays are docked
  to the right column for exactly this reason. A scrim over the preview would be pierced by the
  HWND.
- **C. Owned floating tool window (chosen).** The inspector becomes a `Window` owned by the main
  window, `ShowInTaskbar = false`, hosting the existing `NodeParamsPopup`. Native move/resize;
  `MinWidth = 320`, `MinHeight = 320`, `MaxWidth = 560`, `MaxHeight = 760` and clamped to the
  primary screen work area. Opens near the right edge, top-aligned; the session remembers size
  and position. A separate top-level window is a separate HWND, so it floats above the native
  viewport correctly. Opening another node updates the same window; closing it hides it.
  No scrim: the canvas and the preview stay usable while the inspector is open.

### Live data

- **A. Pure UI prediction for periodic sources only.** Rejected alone: audio / MIDI / envelope
  routes would show no live value.
- **B. Engine telemetry only (current snapshot rate, ~8 Hz).** Rejected alone: too coarse to draw a
  smooth waveform for the hero case (LFO).
- **C. Hybrid, one signal source per route (chosen).**
  - Periodic generators (`ctrl.sine`, `ctrl.random`): the UI evaluates the same pure shapes from the
    phase/rate/shape/seed parameters at timer rate (30 fps) and derives both the scope and the live
    marker from it. Tempo sync uses the current BPM when available.
  - Everything else (audio in / audio react / MIDI in / math / mix): engine telemetry, sampled into
    the scope history at snapshot rate (~8 Hz) and held between samples.
  - To make the second group truthful, the engine publishes a snapshot of **every control output
    port**, not just the primary one: `instanceId/portId → value` (e.g. `ctrl.audio_react` has
    `envelope` and `trigger`; `ctrl.audio_in` has `spectrum` and `level`). Snapshot runs at the
    existing report rate, off the hot path.

## Decisions

- **Band math** uses the engine's own route pipeline, `ModMap.Window → Apply → Signed × Scale`, with
  `Scale = Amount × (Max − Min) × (Bipolar ? 0.5 : 1)` and `Offset × (Max − Min)`. For each route the
  reachable delta is evaluated at the window endpoints (curves are monotone), then the parameter band
  is `clamp(base + [minΔ, maxΔ])` unioned across routes and clamped to `[Min, Max]`.
- **Live marker** = base + Σ current route deltas, clamped. For periodic sources the delta comes from
  the UI evaluation; otherwise from the newest per-port sample.
- **Mute** removes a route's band, marker contribution and scope activity; the card stays in place,
  dimmed, with the Mute chip active.
- **Clipping**: when the requested high end exceeds the declaration, the band ends at the parameter
  maximum and the end-tick is drawn double-width.
- **Domain color**: route accent follows the source (`ctrl.audio_*` amber, other control nodes teal).
  The parameter band is aggregate and neutral-warm.
- **Layout**: route control rows stay one per row at every width; sliders take the remaining space.
  Source and frequency truncate with ellipsis. No responsive reflow into columns.
- **Timer**: one `DispatcherTimer` at 30 fps owned by the inspector window view, started when the
  window is shown and stopped when it hides; it calls `NodeParamsViewModel.Tick(time, bpm)`. The
  view models stay dispatcher-free and headless-testable; no per-route timers.
- **Inspector window** is created lazily on first open and reused; its content is the existing
  `NodeParamsPopup`. Closing via its ✕ or the system close. Node selection updates the data context.

## Implementation map

- Engine / telemetry
  - `ControlGraphEvaluator`: keep the output-port ids in the compiled step; add
    `SnapshotPortOutputs(Dictionary<string, float>)` keyed `instanceId + "/" + portId`.
  - `DeckPair` / `SceneRenderer` / `RenderLoop`: capture the port snapshot next to `ControlLevels`
    and add `ControlPortLevels` to `FrameMetrics`; `MainWindow` forwards it to
    `NodeCanvasViewModel.UpdateControlPortLevels`.
  - Extract the random hash into a public pure helper shared by the evaluator and the UI.
- UI math (headless-testable)
  - `ModulationMath`: route delta range, aggregate band, live delta, LFO/random sampling, percent
    geometry.
- Controls
  - `ParamSlider` (custom drawn): hairline track, base fill, band, window ticks, square thumb,
    live marker; pointer drag/capture, arrow/Home/End keys, visible focus ring; no SkiaSharp types
    outside the host.
  - `RouteScope` (custom drawn): routed polyline, raw ghost, baseline, double clip tick when asked,
    muted/empty states.
- ViewModels
  - `ParamViewModel`: `BandLo`, `BandHi`, `LiveValue`, `HasModulation`; recompute on route edits and
    timer ticks.
  - `ControlEdgeRouteViewModel`: source descriptor (effect id / port / params), `ScopeSamples`,
    port level, mute; feeds both the scope and the deltas.
  - `NodeParamsViewModel`: timer, BPM source, port-level intake, start/stop with open/close.
- Shell
  - Replace the in-column modal popup with the owned `InspectorWindow`; move the open path from
    `Shell.axaml` to code-behind; keep the same DataContext and close command; remember geometry.
  - Restyle `NodeParamsPopup.axaml` param rows per mockup B: parameter block, route card with scope,
    compact control rows, truncation rules; remove the stock Slider for Float.
- Tests
  - Pure math: unipolar/bipolar ranges, collapsed window, clamping, multi-route union, LFO sampling.
  - Telemetry: per-port snapshot returns every port; audio_react envelope under FakeTimeProvider.
  - VM: mute removes the band; route edits recompute; timer lifecycle opens/closes.
  - Live: screenshot the inspector at 320/380/560 px, check no overflow; verify the marker moves and
    the scope follows shape/rate/remap edits.

## Verification

1. `dotnet build OpenVJ.sln` and `dotnet test OpenVJ.sln` green.
2. Open the inspector on Dither, wire Синус/LFO → Palette Size: band appears, marker sweeps, scope
   shows the sine after Window/Remap; change rate → scope frequency changes; change remap → shape
   bends; Mute → band/marker/scope go quiet; remove the node mid-flight → no crash.
3. Resize the inspector to its minimum and maximum: no clipped labels, values stay legible, vertical
   scroll works.
4. Record a short take while the inspector is open: the floating window does not disturb the native
   viewport/recording.
