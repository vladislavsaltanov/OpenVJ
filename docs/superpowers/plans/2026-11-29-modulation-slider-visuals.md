# Modulation Slider Visuals Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Show what a modulation route does to a parameter — reachable-range band, live marker, routed-signal scope — and move the inspector into a freely sized floating window.

**Architecture:** The engine publishes a per-port snapshot of every control-node output at the existing metrics rate; the inspector's view models combine those values with the same pure route math the engine uses (`ModMap`), and two custom-drawn Avalonia controls render the band and the scope. The inspector becomes an owned tool window so it can exceed the right column and float above the native viewport HWND.

**Tech Stack:** .NET 10, Avalonia 12 (custom `Control.Render`, styled properties, DispatcherTimer), Skia-free UI math in `OpenVJ.Desktop`, OpenVJ.Control (`Lfo`, `ModMap`), xUnit.

**Spec:** `docs/superpowers/specs/2026-11-29-modulation-slider-visuals-design.md`

## Global Constraints

- ABI quarantine: no Avalonia/Skia/platform types in `OpenVJ.Core` or `OpenVJ.Plugin.Contract`; UI math lives in `OpenVJ.Desktop`.
- Zero-alloc frame path: control telemetry is snapshotted only in `RenderLoop.Report` (~8 Hz), never inside `Evaluate`.
- UI never touches frames; it reads metrics and sends commands only.
- Inspector size limits: `MinWidth/MaxHeight = 320`, `MaxWidth = 560`, `MaxHeight = 760`, additionally capped by the primary screen work area.
- Visual language: sentence-case labels; mono (Consolas) only for numbers; amber `#E2B74F` for audio-domain routes, teal `#4FD1C5` for other control routes; no ALL-CAPS, gradients, or new dependencies.
- All new user-visible copy in Russian, matching the existing popup.
- Every commit ends with `Co-Authored-By: Claude Code <noreply@anthropic.com>`.
- Verify with `dotnet build OpenVJ.sln` and `dotnet test OpenVJ.sln` after every task.
- Context7 API notes (Avalonia docs; 12.0.5 not indexed, current docs served — smoke-test via build/live):
  `AffectsRender<T>` must be called in the static constructor; `Show(owner)` throws once a window is
  closed, so the inspector hides instead; two-way custom properties need
  `defaultBindingMode: BindingMode.TwoWay`; pointer drags need `e.Pointer.Capture(this)` and
  `OnPointerCaptureLost`; `DispatcherTimer` ticks on the UI thread; owned windows close with the owner
  (`ClosingBehavior.OwnerAndChildWindows`), so the owner must allow the close before it shuts down.

## Review Focus

- A bipolar route on a parameter near 0 or 1: the band and live marker must clamp to the declaration, never draw outside the track.
- A route whose window is closed (`RangeMin ≥ RangeMax`): the engine's `ModMap.Window` treats it as
  pass-through (no window), not as silence — the UI band must stay full and the marker must move, matching
  the frame path; no NaN geometry.
- Deleting the source node or muting/removing a route while the inspector is open: no stale texture/ref crash; band recomputes from the remaining routes.
- Silence (no audio, no MIDI) on a telemetry-driven route: band still shows the reachable range, marker parks, scope shows the empty state instead of a fake line.
- Inspector at 320 px on a small work area: no clipped labels or unreachable controls; vertical scrolling covers the content.

---

### Task 1: Shared random shape for the evaluator and the UI

**Files:**
- Create: `src/OpenVJ.Control/Modulation/RandomShape.cs`
- Modify: `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs` (replace the private `Hash01`)
- Test: `tests/OpenVJ.Tests/Control/RandomShapeTests.cs`

**Interfaces:**
- Produces: `public static class OpenVJ.Control.Modulation.RandomShape` with
  `public static float Value01(long cycleIndex, int seed)` and
  `public static double Evaluate(RandomMode mode, double phase, long cycleIndex, int seed)`.
  `Evaluate` returns the same values the evaluator writes today: Hold = `Value01(cycleIndex)`,
  Smooth = lerp between `cycleIndex` and `cycleIndex + 1`, Trigger = `Value01(cycleIndex) * (1 - phase)`.
- Consumes: `OpenVJ.Core.Modulation.RandomMode`.

- [ ] **Step 1: Write the failing tests**

`RandomShapeTests` asserts: `Value01` is deterministic for the same inputs, differs across indices, and stays in `[0,1)`; `Evaluate(Hold, phase: 0.5, 7, 3) == Value01(7, 3)`; `Evaluate(Trigger, phase: 0.25, 7, 3) == Value01(7, 3) * 0.75`; `Evaluate(Smooth, 0, 7, 3) == Value01(7, 3)` and `Evaluate(Smooth, 0.999, 7, 3) ≈ Value01(8, 3)`.

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~RandomShapeTests"`
Expected: FAIL, `RandomShape` not defined.

- [ ] **Step 3: Implement `RandomShape` and route the evaluator through it**

Move the splitmix64 body from `ControlGraphEvaluator.Hash01` into `RandomShape.Value01`; replace the evaluator's `EvalRandom` switch with `RandomShape.Evaluate(...)`. Delete the private `Hash01`.

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~RandomShapeTests"`
Expected: PASS. Also run the existing `ControlGraphEvaluatorTests` — random behavior must not change.

- [ ] **Step 5: Commit**

```bash
git add src/OpenVJ.Control/Modulation/RandomShape.cs src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs tests/OpenVJ.Tests/Control/RandomShapeTests.cs
git commit -m "feat(control): share the random shape between evaluator and UI"
```

---

### Task 2: Per-port control telemetry

**Files:**
- Modify: `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`
- Modify: `src/OpenVJ.Control/Banks/DeckPair.cs` (near `SnapshotControlOutputs`)
- Modify: `src/OpenVJ.Desktop/Rendering/SceneRenderer.cs` (near `SnapshotControlOutputs`)
- Modify: `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` (`FrameMetrics`, `Report`)
- Modify: `src/OpenVJ.Desktop/MainWindow.axaml.cs` (`OnMetrics`)
- Test: `tests/OpenVJ.Tests/Control/ControlPortTelemetryTests.cs`

**Interfaces:**
- Produces: `ControlGraphEvaluator.SnapshotPortOutputs(Dictionary<string, float> destination)` filling
  `instanceId + "/" + portId` keys for **every** output port of every compiled control step.
- Produces: `DeckPair.SnapshotControlPortOutputs(Deck deck, Dictionary<string, float> destination)` and
  `SceneRenderer.SnapshotControlPortOutputs(Dictionary<string, float> destination)` (edit-deck only).
- Produces: `FrameMetrics.ControlPortLevels` (`IReadOnlyDictionary<string, float>?`, last positional
  parameter, default `null`).
- Produces: `NodeCanvasViewModel.UpdateControlPortLevels(IReadOnlyDictionary<string, float>? levels)`.

- [ ] **Step 1: Write the failing test**

Build the same control graph the existing `ControlGraphEvaluatorTests` use for `ctrl.audio_react`; compile it, call `Evaluate` with a fake input, then `SnapshotPortOutputs(dict)`. Assert the dictionary contains both `"<node>/envelope"` and `"<node>/trigger"`, that `envelope` is in `[0,1]`, and that a second `Evaluate` updates the same keys.

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlPortTelemetryTests"`
Expected: FAIL, method missing.

- [ ] **Step 3: Implement the snapshot chain**

Store `string[] OutputPortIds` on `StepState` at compile time (fill from `desc.Outputs`). Implement `SnapshotPortOutputs` by walking steps/ports and reading `plan.SlotValues` (skip invalid slots). Mirror through `DeckPair` and `SceneRenderer`, add the `FrameMetrics` field and a second swapped buffer pair in `RenderLoop.Report`, and forward the dictionary in `MainWindow.OnMetrics` to `_shell.Nodes.UpdateControlPortLevels(...)`. Add the forwarder to `NodeCanvasViewModel` (`Params?.UpdatePortLevels(levels);` — the `NodeParamsViewModel` method lands in Task 6).

- [ ] **Step 4: Run the test and the full suite**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlPortTelemetryTests"` and `dotnet test OpenVJ.sln`.
Expected: PASS; no allocation regression tests break.

- [ ] **Step 5: Commit**

```bash
git add src/OpenVJ.Control src/OpenVJ.Desktop tests/OpenVJ.Tests/Control/ControlPortTelemetryTests.cs
git commit -m "feat(control): publish per-port control telemetry"
```

---

### Task 3: Pure modulation math

**Files:**
- Create: `src/OpenVJ.Desktop/Ui/ModulationMath.cs`
- Test: `tests/OpenVJ.Tests/Ui/ModulationMathTests.cs`

**Interfaces:**
- Produces:
  - `internal sealed record ControlSourceInfo(string InstanceId, string EffectId, IReadOnlyDictionary<string, ParamValue> Params);`
  - `internal static (float Min, float Max) ModulationMath.DeltaRange(in ControlEdge edge, float declaredMin, float declaredMax);`
  - `internal static float ModulationMath.Delta(in ControlEdge edge, float sourceValue, float declaredMin, float declaredMax);`
  - `internal static (double Lo, double Hi) ModulationMath.Band(double baseValue, double paramMin, double paramMax, IReadOnlyList<(float Min, float Max)> ranges);`
  - `internal static double ModulationMath.PeriodicValue(ControlSourceInfo source, double timeSeconds, double bpm, out double raw01);`
    — sine: shape/rateHz/tempoSynced/phase/bipolar through `Lfo.Evaluate`; random: mode/rateHz/tempoSynced/seed through `RandomShape.Evaluate`. Returns the engine-convention source value; `raw01` is the 0..1 shape for the ghost.
- Consumes: `OpenVJ.Control.Modulation.Lfo`, `RandomShape`, `ModMap`; `OpenVJ.Core.Modulation` enums.

- [ ] **Step 1: Write the failing tests**

Assert: a unipolar route (`Amount=0.5, Bipolar=false, Range 0..1`) on a `0..1` parameter yields `(0, 0.5)` deltas and a band `0..0.5` at base 0. A bipolar route yields `(-0.25, +0.25)` and a band clamped to `[-0.25, 0.25]`. A collapsed window (`RangeMin=RangeMax=0.5`) is a pass-through in the engine (`ModMap.Window` returns the raw value when `max <= min`), so it yields the same range as the default window. A route on a `-2..2` parameter uses the span 4. Two ranges union. `Band` clamps to `[Min, Max]`. `PeriodicValue` for a 1 Hz sine advances half a cycle over 0.5 s and respects `phase`; tempo-synced doubles the rate at 120 BPM versus 60 BPM; a sine source with an **empty params dictionary** falls back to the catalog defaults (shape Sine, rate 0.5 Hz, phase 0, unipolar).

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ModulationMathTests"`
Expected: FAIL.

- [ ] **Step 3: Implement `ModulationMath`**

Use `ModMap.Window`, `ModMap.Apply`, `ModMap.Signed`, `ModMap.Scale` exactly as `ControlGraphEvaluator` does; `DeltaRange` evaluates the window at `0` and `1` (curves are monotone) and folds `Offset * span`; `Band` unions and clamps. `PeriodicValue` maps `LfoShape` from the enum index and `RandomMode` likewise, using the source's params dictionary with declared defaults from `ControlNodeCatalog`.

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ModulationMathTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/OpenVJ.Desktop/Ui/ModulationMath.cs tests/OpenVJ.Tests/Ui/ModulationMathTests.cs
git commit -m "feat(ui): add pure modulation range and preview math"
```

---

### Task 4: `ParamSlider` custom control

**Files:**
- Create: `src/OpenVJ.Desktop/Ui/ParamSlider.cs`
- Test: `tests/OpenVJ.Tests/Ui/ParamSliderGeometryTests.cs`
- Modify: `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml` (float param row)

**Interfaces:**
- Produces: `public sealed class ParamSlider : Avalonia.Controls.Control` with styled properties
  `Minimum`, `Maximum`, `Value` (`BindingMode.TwoWay`), `Step`, `BandLo`, `BandHi`, `LiveValue` (NaN = absent),
  and `internal static double ValueToX(double value, double min, double max, double width)` /
  `internal static double XToValue(double x, double min, double max, double width)` with a 4.5 px track inset.
- Consumes: nothing from earlier tasks.

- [ ] **Step 1: Write the failing geometry tests**

Round-trip: `XToValue(ValueToX(v)) == v` for `v = min, mid, max`; values outside the range clamp; `ValueToX(min) == 4.5`, `ValueToX(max) == width - 4.5`; NaN band values do not map to an x.

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ParamSliderGeometryTests"`
Expected: FAIL.

- [ ] **Step 3: Implement the control**

Register `ValueProperty` with `defaultBindingMode: BindingMode.TwoWay` (docs: `AvaloniaProperty.Register<ParamSlider, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay)`). Render (in this order): 2 px track `#2B2B27`, base fill to `Value` `#47463F`, band fill `rgba(226,183,79,.12)` with 1 px top/bottom hairlines, window ticks `rgba(240,208,137,.5)`, live marker `#FFEFC9` 1 px with a 5 px dot, square 9×14 thumb `#EDE9DD`, focus ring `#7DE8DC` when focused. Handle `OnPointerPressed/Moved/Released` with `e.Pointer.Capture(this)`, `OnPointerCaptureLost` (stop dragging, restore cursor), and `Value = XToValue(...)`; `OnKeyDown` arrows by `Step` (or span/100 when Step ≤ 0), Home/End; set `Focusable = true`, invalidate on `OnGotFocus`/`OnLostFocus`. Call `AffectsRender` for every visual property in the static constructor.

- [ ] **Step 4: Replace the stock slider in the popup**

In `NodeParamsPopup.axaml` swap `<Slider Classes="param" .../>` for `<ui:ParamSlider .../>` bound to `Min`, `Max`, `Value`, `Step`, `BandLo`, `BandHi`, `LiveValue` (new VM properties arrive in Task 6; until then bind the first four only). Run `dotnet build src/OpenVJ.Desktop`.

- [ ] **Step 5: Run the tests and commit**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ParamSliderGeometryTests"`
Expected: PASS.

```bash
git add src/OpenVJ.Desktop/Ui/ParamSlider.cs src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml tests/OpenVJ.Tests/Ui/ParamSliderGeometryTests.cs
git commit -m "feat(ui): draw modulated parameter sliders"
```

---

### Task 5: `RouteScope` custom control

**Files:**
- Create: `src/OpenVJ.Desktop/Ui/RouteScope.cs`
- Test: `tests/OpenVJ.Tests/Ui/RouteScopeGeometryTests.cs`
- Modify: `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml` (route card)

**Interfaces:**
- Produces: `public sealed class RouteScope : Control` with styled properties
  `IReadOnlyList<float>? Samples` (0..1 routed), `IReadOnlyList<float>? RawSamples`, `Color Accent`,
  `bool Muted`, `bool ClipHigh`; `internal static Avalonia.Point SamplePoint(int index, int count, double value, double width, double height, double pad)`.
- Consumes: nothing from earlier tasks.

- [ ] **Step 1: Write the failing geometry tests**

For `count = 5`, index 0 maps to x `pad`, index 4 to `width - pad`; value 0 maps to `height - pad`, value 1 to `pad`; a single sample maps to the left edge; NaN value maps to the baseline (no NaN points).

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~RouteScopeGeometryTests"`
Expected: FAIL.

- [ ] **Step 3: Implement the control**

Render: background handled by XAML; a 1 px baseline at value 0 `#2A2418`; optional `RawSamples` as a dashed 1 px line at 25% opacity; `Samples` as a 1.3 px polyline in `Accent` with a 7% fill to the baseline; a 1.8 px dot at the last sample in `#FFEFC9` (hidden when `Muted`); when `ClipHigh`, draw a second 1 px end tick 2 px right of the last point. Empty/`Muted` state draws only the baseline. `AffectsRender` on all properties; no pointer input.

- [ ] **Step 4: Replace the route card markup**

Rebuild the incoming-route `DataTemplate` per the approved mockup: header (domain dot, source label with ellipsis, frequency, close), `<ui:RouteScope .../>`, then three `Grid ColumnDefinitions="38,*,Auto"` rows for Сила / Окно / Ремап plus the Mute/± chips. Bind only properties that exist at this point; leave the live bindings for Task 6.

- [ ] **Step 5: Run the tests and commit**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~RouteScopeGeometryTests"`
Expected: PASS.

```bash
git add src/OpenVJ.Desktop/Ui/RouteScope.cs src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml tests/OpenVJ.Tests/Ui/RouteScopeGeometryTests.cs
git commit -m "feat(ui): add the route scope control"
```

---

### Task 6: View-model wiring (band, live marker, scope, timer tick)

**Files:**
- Modify: `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs` (`ParamViewModel`, `ControlEdgeRouteViewModel`)
- Modify: `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (`OpenParams`, `UpdateControlPortLevels`, `CloseParams`)
- Modify: `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml` (live bindings + reach text)
- Test: `tests/OpenVJ.Tests/Ui/ModulationViewModelTests.cs`

**Interfaces:**
- Produces on `ParamViewModel`: `bool HasModulation`, `double BandLo`, `double BandHi`, `double LiveValue`
  (NaN when absent), and `internal void Tick(double timeSeconds, double bpm, IReadOnlyDictionary<string, float>? portLevels)`.
- Produces on `ControlEdgeRouteViewModel`: `ControlSourceInfo? Source`, `double CurrentDelta`,
  `(float Min, float Max) DeltaRange`, `IReadOnlyList<float>? RoutedSamples`, `IReadOnlyList<float>? RawSamples`,
  `bool ClipHigh`, `internal void Tick(...)`, plus a `SourceFrequencyText` for the header.
- Produces on `NodeParamsViewModel`: `public void Tick(double timeSeconds, double bpm)`,
  `public void UpdatePortLevels(IReadOnlyDictionary<string, float>? levels)`.
- Consumes: `ModulationMath`, `ControlSourceInfo`, per-port telemetry from Task 2.

- [ ] **Step 1: Write the failing VM tests**

Construct a `ParamViewModel` for a `0..1` float with one incoming `ControlEdge` from a `ctrl.sine` source. Assert: `HasModulation` is true; after `Tick`, `BandLo/BandHi` are the expected unipolar range; with a telemetry source (`ctrl.audio_react`, port `envelope`) and a port level of 0.75, `LiveValue` reflects the route delta; a telemetry source with **no** level in the dictionary (silence / deleted source) yields delta 0 and a parked marker without throwing; with two routes where one is bypassed, the band unions only the active one; setting `Bypass = true` removes the band (`BandLo/BandHi` NaN) and stops the scope; a closed window (`RangeMin == RangeMax`) leaves the band collapsed; editing `Amount` recomputes the band; removing the route from the collection (source deleted) recomputes to NaN and the scope empties.

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ModulationViewModelTests"`
Expected: FAIL.

- [ ] **Step 3: Implement the wiring**

`NodeCanvasViewModel.OpenParams` builds a `Dictionary<string, ControlSourceInfo>` from `_graph.Nodes` for the source ids of the incoming edges and passes it (plus declaration min/max) into the new optional `BuildRoutes`/`Create` parameters. `ParamViewModel.Tick` loops non-bypassed `IncomingRoutes`, accumulates delta and union (`ClipHigh = base + MaxDelta > paramMax || base + MinDelta < paramMin`); `ControlEdgeRouteViewModel.Tick` samples `PeriodicValue` for `ctrl.sine`/`ctrl.random`, otherwise reads `portLevels[edge.FromInstanceId + "/" + edge.FromPortId]` (missing key = no signal, delta 0), computes `ModulationMath.Delta`, appends to a 90-sample ring, and publishes `RoutedSamples`/`RawSamples`/`CurrentDelta`/`ClipHigh`; a bypassed route contributes nothing. Replace each sample list instance per tick (the control's `AffectsRender` fires on the property change). `NodeParamsViewModel.Tick` forwards to all params and is null-safe for the direct-edge inspector mode (`ForControlEdge` has no target declaration: show the scope, no band); `UpdatePortLevels` stores the dictionary and forwards. Add the `BandLo/BandHi/LiveValue` bindings and the reach text to the popup.

- [ ] **Step 4: Run the VM tests and the full suite**

Run: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ModulationViewModelTests"` and `dotnet test OpenVJ.sln`.
Expected: PASS; existing `NodeCanvasViewModelTests`/`ParamViewModelTests` still green (update constructors where signature defaults changed).

- [ ] **Step 5: Commit**

```bash
git add src/OpenVJ.Desktop/Ui tests/OpenVJ.Tests/Ui/ModulationViewModelTests.cs
git commit -m "feat(ui): drive the band, live marker and scope from route state"
```

---

### Task 7: Floating inspector window

**Files:**
- Create: `src/OpenVJ.Desktop/Ui/InspectorWindow.cs`
- Modify: `src/OpenVJ.Desktop/Ui/Shell.axaml` (remove the in-column modal popup, lines ~327-342)
- Modify: `src/OpenVJ.Desktop/MainWindow.axaml.cs` (own/attach the inspector)
- Test: none automated; live checklist below.

**Interfaces:**
- Produces: `internal sealed class InspectorWindow : Window` with
  `InspectorWindow(Window owner, Func<double> bpmProvider)`; `void ShowFor(NodeParamsViewModel? parameters)`;
  `void HideInspector()`; `void AllowClose()`; `event Action? CloseRequested`; constants
  `MinWidth = MinHeight = 320`, `MaxWidth = 560`, `MaxHeight = 760`.
- Consumes: `NodeParamsPopup`, `NodeCanvasViewModel.Params`/`IsParamsOpen`.
- Context7 constraint: `Show(owner)` throws after a window was closed, so the instance is **never**
  closed while the session runs — only hidden — and `Closing` cancels unless `AllowClose()` was called.

- [ ] **Step 1: Implement the window**

`ShowInTaskbar = false`, `CanResize = true`, `CanMinimize = false`, `CanMaximize = false`, default
decorations (native move/resize), dark background `#101010`, title "Параметры". Size: 400×640 default;
`MaxHeight = min(760, Screens.Primary?.WorkingArea.Height / owner.RenderScaling - 64 ?? 760)` and
`MaxWidth = min(560, Screens.Primary?.WorkingArea.Width / owner.RenderScaling - 64 ?? 560)` (Primary is
null-safe; `WorkingArea` is physical pixels, hence the scaling divide); `Manual` position
at the owner's right edge, 96 px below its top, converting DIPs to physical pixels with
`owner.RenderScaling` (Position is a `PixelPoint`). Content is a single `NodeParamsPopup` whose
`DataContext` is set on every show. `ShowFor` updates the DataContext and calls `Show(owner)` **only
if not already visible**. `Closing` cancels, hides and raises `CloseRequested` unless `AllowClose()`
was called; because the window object survives, size and position persist for the session. A
`DispatcherTimer` at 33 ms calls `_parameters?.Tick(_clock.Elapsed.TotalSeconds, _bpmProvider())`
only while visible; stop it on hide.

- [ ] **Step 2: Wire it from MainWindow**

Subscribe to `_shell.Nodes.PropertyChanged`; react to **both** `Params` and `IsParamsOpen` (the flag
stays `true` when switching from one node to another, while `Params` still raises), calling
`ShowFor(_shell.Nodes.Params)` or `HideInspector()`. On `CloseRequested` call
`_shell.Nodes.CloseParams()` (state first, then hide).
In the main window's `OnClosing`, call `_inspector?.AllowClose()` **before** the owner closes
(owned children close first). Remove the scrim + in-column border from `Shell.axaml`.

- [ ] **Step 3: Build and run the app**

Run: `dotnet build src/OpenVJ.Desktop` then `dotnet run --project src/OpenVJ.Desktop --no-build`.
Check: the gear opens the floating window; opening another node updates it; ✕ hides it; the preview keeps running; the window resizes down to 320 and up to 560/760; it can cover the preview without being painted over.

- [ ] **Step 4: Commit**

```bash
git add src/OpenVJ.Desktop/Ui/InspectorWindow.cs src/OpenVJ.Desktop/MainWindow.axaml.cs src/OpenVJ.Desktop/Ui/Shell.axaml
git commit -m "feat(ui): move the node inspector into a floating tool window"
```

---

### Task 8: Live verification and polish

**Files:**
- Possibly adjust `NodeParamsPopup.axaml`, `ParamSlider.cs`, `RouteScope.cs` for issues found live.

- [ ] **Step 1: Run the full checks**

`dotnet build OpenVJ.sln` → 0 errors; `dotnet test OpenVJ.sln` → all green.

- [ ] **Step 2: Live scenarios**

With `OPENVJ_PROBE=1 OPENVJ_METRICS_STDOUT=1`:
- Add Синус / LFO, wire it to Dither's Palette Size, open the inspector: band + marker + scope visible; change Частота, Форма, Фаза, Сила, Окно, Ремап and watch the scope react; Mute silences the band, marker and scope; remove the route/node while open — no crash.
- Add Аудио реакция → Palette Size, confirm the amber domain accent and a live envelope scope; in silence the marker parks and the band stays.
- Resize the inspector to 320×320 and 560×760, with a long source name and a long remap name; screenshot and check no clipping.
- Record a 2 s take (`OPENVJ_RECORD_SECONDS=2`) with the inspector open and confirm the native viewport/recording is unaffected by the floating window.

- [ ] **Step 3: Fix what the screenshots reveal, re-run tests, commit**

```bash
git add src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml src/OpenVJ.Desktop/Ui/ParamSlider.cs src/OpenVJ.Desktop/Ui/RouteScope.cs
git commit -m "fix(ui): polish modulation visuals after live verification"
```
