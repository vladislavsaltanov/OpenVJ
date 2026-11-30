# Editable Modulation Band Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** make the green modulation band on a parameter slider draggable, with band edges and `Сила`/`Сдвиг` changing each other.

**Architecture:** the band stays a derived view of the route's `Amount`/`Offset`; UI-only inversion maps a dragged bound back to those two fields. No evaluator, `ControlEdge` or preset-format change. `ParamSlider` hit-tests its edge ticks and executes a command with the new bound; `ParamViewModel` applies the inverse to the selected route; `Tick()` already recomputes the band after any route edit.

**Tech Stack:** .NET 10, Avalonia 12, xUnit; existing `RelayCommand`, `ModulationMath`, `ParamSlider`, `NodeParamsViewModel`.

**Spec:** `docs/superpowers/specs/2026-11-30-output-range-routing-design.md`

## Global Constraints

- No changes to `ControlEdge`, evaluator, serializer or preset schema.
- No new dependencies; no allocation on the render thread (UI-only code).
- Keep existing `Сила` slider and add `Сдвиг` to the parameter-card route editor.
- Verify with `dotnet test tests/OpenVJ.Tests --nologo --no-restore` and the full solution suite in both configurations.

## Review Focus

- Negative `Amount`: an inverted edge must not produce a negative width — pinned by the inversion test.
- Declaration clipping: a bound dragged past the parameter's min/max must clamp — pinned by the inversion test.
- Pointer on the track vs on an edge tick: only a tick starts an edge drag — pinned by hit-test tests.
- Multiple routes: dragging edits the selected route; other routes may keep the union band wider — pinned by the VM test with two routes.
- Bipolar inversion: `±` must keep the band centre — pinned by the bipolar round-trip test.

---

### Task 1: Band inversion maths

**Files:**
- Modify: `src/OpenVJ.Desktop/Ui/ModulationMath.cs:20-39`
- Test: `tests/OpenVJ.Tests/Ui/ModulationMathTests.cs` (new `[Fact]`s)

**Interfaces:**
- Consumes: `ModMap.Scale`, `ModMap.Signed`, `ControlEdge` fields.
- Produces: `internal static (float Amount, float Offset) InvertBand(double baseValue, double declaredMin, double declaredMax, double lo, double hi, bool bipolar)`; amounts clamped to 0..2, offsets to -1..1.

- [x] **Step 1: Write failing tests** in `ModulationMathTests.cs`:

```csharp
[Fact]
public void InvertBand_UnipolarRoundTrips() {
    var (amount, offset) = ModulationMath.InvertBand(0.5f, 0f, 1f, 0.5, 1.0, false);
    Assert.Equal(0.5f, amount, 4);
    Assert.Equal(0f, offset, 4);
    ControlEdge edge = new("c", "value", "e", "amount", Amount: amount, Offset: offset, Bipolar: false);
    Assert.Equal((0f, 0.5f), ModulationMath.DeltaRange(edge, 0f, 1f));
}

[Fact]
public void InvertBand_BipolarKeepsCentre() {
    var (amount, offset) = ModulationMath.InvertBand(0.5f, 0f, 1f, 0.25, 0.75, true);
    Assert.Equal(0.5f, amount, 4);
    Assert.Equal(0f, offset, 4);
}

[Fact]
public void InvertBand_ClampsToDeclaration() {
    var (amount, offset) = ModulationMath.InvertBand(0.9f, 0f, 1f, 1.4, 1.8, false);
    Assert.Equal(0f, amount, 4);
    Assert.Equal(0.1f, offset, 4); // 1 - 0.9
}
```

- [x] **Step 2: Run tests, expect compile failure** (`InvertBand` missing).
- [x] **Step 3: Implement `InvertBand`** next to `DeltaRange`: clamp `lo`/`hi` into `[declaredMin, declaredMax]`, swap if inverted, `span = max - min`; unipolar `Offset = (lo - base) / span`, `Amount = (hi - lo) / span`; bipolar `Offset = ((lo + hi) / 2 - base) / span`, `Amount = (hi - lo) / span`; clamp results.
- [x] **Step 4: Run targeted tests — expect PASS.**
- [x] **Step 5: Commit** with message `feat(ui): invert modulation band into route depth and offset`.

### Task 2: Slider edge hit-test and drag command

**Files:**
- Modify: `src/OpenVJ.Desktop/Ui/ParamSlider.cs:15-215`
- Modify: `src/OpenVJ.Desktop/Ui/RelayCommand.cs` (add generic `RelayCommand<T>`)
- Test: `tests/OpenVJ.Tests/Ui/ParamSliderGeometryTests.cs`

**Interfaces:**
- Consumes: `ValueToX`, `XToValue`.
- Produces: `internal static int HitBandEdge(double x, double loX, double hiX, double tolerance = 6)` returning `-1` (low), `+1` (high), `0` (none); `public readonly record struct BandEdgeChange(bool IsLow, double Value)`; `ParamSlider.BandEdgeChangedCommand` of type `ICommand?`.

- [x] **Step 1: Write failing tests** in `ParamSliderGeometryTests.cs`:

```csharp
[Fact]
public void BandEdgesAreHitOnlyNearTheTicks() {
    Assert.Equal(-1, ParamSlider.HitBandEdge(60, 60, 140, 6));
    Assert.Equal(1, ParamSlider.HitBandEdge(140, 60, 140, 6));
    Assert.Equal(0, ParamSlider.HitBandEdge(100, 60, 140, 6));
    Assert.Equal(0, ParamSlider.HitBandEdge(double.NaN, 60, 140, 6));
}
```

- [x] **Step 2: Run tests, expect compile failure.**
- [x] **Step 3: Implement** `HitBandEdge`, `BandEdgeChange`, the styled `ICommand? BandEdgeChangedCommand` property, and pointer handling: on press near a finite band edge capture the pointer and suppress `Value` editing; on move execute the command with `XToValue` of the pointer; on release/capture-lost stop. Non-edge presses keep current behaviour.
- [x] **Step 4: Run targeted tests — expect PASS.**
- [x] **Step 5: Commit** with message `feat(ui): drag band edges on the parameter slider`.

### Task 3: Wire the band to the route editor

**Files:**
- Modify: `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs:325-470,610-780`
- Modify: `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml:203-218,267-273`
- Test: `tests/OpenVJ.Tests/Ui/ModulationViewModelTests.cs`

**Interfaces:**
- Consumes: `ModulationMath.InvertBand`, `ParamSlider.BandEdgeChange`, `RelayCommand<T>`.
- Produces: `ParamViewModel.BandEdgeChangedCommand` (`ICommand`), `ControlEdgeRouteViewModel.IsSelected` (bool), `ControlEdgeRouteViewModel.SetBandBounds(double lo, double hi)` (internal).

- [x] **Step 1: Write failing tests** in `ModulationViewModelTests.cs`:

```csharp
[Fact]
public void DraggingBandHighUpdatesStrengthAndBand() {
    ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(1f));
    param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.8));
    Assert.Equal(0.3, param.IncomingRoutes[0].Amount, 3);
    Assert.Equal(0.0, param.IncomingRoutes[0].Offset, 3);
    param.Tick(0.25, 120, null);
    Assert.Equal(0.8, param.BandHi, 3);
}

[Fact]
public void DraggingBandLowOnBipolarKeepsCentre() {
    ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(1f));
    param.IncomingRoutes[0].Bipolar = true;
    param.Tick(0.25, 120, null); // band is 0.25..0.75 with bipolar depth 0.5
    param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(true, 0.25));
    Assert.Equal(0.5, param.IncomingRoutes[0].Amount, 3);
    Assert.Equal(0f, param.IncomingRoutes[0].Offset, 3);
}
```

- [x] **Step 2: Run tests, expect compile failure.**
- [x] **Step 3: Implement** route selection (`IsSelected`, set from every route setter; first route selected at construction), `SetBandBounds` using `InvertBand` + `Update`, and `ParamViewModel.BandEdgeChangedCommand` applying the change to the selected route (fall back to the first route). Bind the command and a tooltip on `ui:ParamSlider`, and add a `Сдвиг` slider row to the parameter-card route template next to `Сила`.
- [x] **Step 4: Run targeted tests — expect PASS.**
- [x] **Step 5: Run full Debug and Release suites; commit** with message `feat(ui): link band edges with strength and offset`.

## Execution

Native inline execution in this session (owner said "да, делай" after the TDD proposal). Each task ends with a commit; a fresh reviewer checks the whole slice at the end.

Verification: targeted 14/14 + 6/6 + 15/15, then review fixes 40/40 and strength clamp 41/41; full Debug and Release 746/746 (384 core + 362 Windows).
Deviation: `ControlEdgeRouteViewModel.SetBandBounds` takes `(lo, hi, baseValue, min, max)` so the
view model can supply the declaration; plan's shorter signature was incomplete.
