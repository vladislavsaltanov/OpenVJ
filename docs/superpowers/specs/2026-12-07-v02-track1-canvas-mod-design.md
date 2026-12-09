# OpenVJ v0.2 — Track 1: Canvas Geometry, Modulation UX, Reroute & Undo/Redo Design

**Date:** 2026-12-07
**Branch:** `feat/v02-canvas-mod`
**Scope:** Roadmap v0.2 Track 1 (`OpenVJ.Core`, `OpenVJ.Control`, `OpenVJ.Desktop`, `tests/OpenVJ.Tests`). GPU rendering (`D3D12` / `SkiaRenderBackend`) is untouched.

---

## 1. Goals and Non-Goals

### Goals
1. Make 15–30 node DAGs visually legible through adaptive Bezier curves, backward-routing detours, dark cable casings, `PortKind` stroke hierarchy, and active-node cable highlighting/dimming.
2. Add a universal `Reroute` node (`core.reroute`, `NodeKind.Reroute`) that works in both video (`PortKind.Video`) and control (`Scalar` / `Spectrum` / `Trigger`) domains and collapses completely at compile time with zero runtime overhead.
3. Expose modulated parameters (plus user-pinned parameters via `SceneNode.ExposedParams`) directly on the left edge of `NodeCard` with parameter labels, and add a pin toggle button next to parameters in `NodeParamsPopup`.
4. Extend `ControlEdge` with `bool Invert = false` (preserving `RangeMin`, `RangeMax`, `Amount`, `Offset`, `Curve`, `Bipolar`, `Bypass` and `scene/3` compatibility) and surface compact `Min / Max / Invert` controls in `ControlEdgeRouteViewModel` / `NodeParamsPopup` when clicking a wire or route badge.
5. Add per-deck (`Deck A`, `Deck B`) immutable-snapshot `Undo / Redo` (`SceneHistory`) with gesture transactions, 500 ms `MergeKey` coalescing, preset-load reversibility, `TextBox` focus protection, and gesture-first `Esc`/`Ctrl+Z` cancellation.

### Non-Goals
- Multi-input video effects (`Image Math`, `Masked Blend`, etc.) — Track 2.
- `ParamType.Gradient` / `GradientEditorControl` — Track 3 (though `SceneHistory`'s `BeginGesture` / `CommitGesture` API supports future controls directly).
- Live node mini-previews (`128x72`) — Track 4.
- GPU render backend / `SkiaRenderBackend` / `RenderLoop` hot-path changes.

---

## 2. Architecture Overview

Following OpenVJ's **Functional Core, Imperative Shell** rule:
- **`OpenVJ.Core` (`net10.0`):** owns `NodeKind.Reroute`, `ControlEdge.Invert`, `SceneNode.ExposedParams`, `SceneHistory`, dual-domain `Reroute` validation in `SceneGraph.Create`, video `Reroute` collapsing in `SceneCompiler`, and `scene/3` serialization in `ScenePresetSerializer`.
- **`OpenVJ.Control` (`net10.0`):** owns control `Reroute` collapsing and zero-alloc `Invert` baking in `ControlGraphEvaluator.CompiledControlPlan`.
- **`OpenVJ.Desktop`:** owns pure `CableGeometry` curve math and hit-testing, `EdgeLayer` casing/hierarchy/highlight rendering, `NodeCard` reroute & exposed-pin visuals, `NodeParamsViewModel` / `NodeParamsPopup` pin toggles & `Min/Max/Invert` controls, `NodeCanvasViewModel` / `ShellViewModel` per-deck `SceneHistory` orchestration, and `MainWindow` Undo/Redo hotkeys.

---

## 3. Core Data Model & Compilation (`OpenVJ.Core`)

### 3.1 `NodeKind.Reroute` & `RerouteCatalog`
- Add `NodeKind.Reroute` to `src/OpenVJ.Core/Scene/NodeKind.cs`.
  - `IsControl()` remains `ControlSource or ControlProcessor` (`Reroute` is adaptive, not intrinsically control-only).
  - `IsVideo()` remains `Source or Effect or Merge or Output` (`Reroute` only acts as video when wired into the video domain).
- Constant `RerouteEffectId = "core.reroute"` in `SceneGraph` (or `OutputNodeCatalog` / `RerouteNode`).
- Domain resolution (`ResolveRerouteDomain(SceneNode[], SceneEdge[], ControlEdge[])`):
  - A `Reroute` node has at most **1 incoming cable total** across `Edges` and `ControlEdges`.
  - If wired by a `SceneEdge`, its domain is `PortKind.Video`; it cannot accept or emit `ControlEdge`s.
  - If wired by a `ControlEdge`, its domain is the `PortKind` of the resolved upstream producer port (walking upstream across any chained `Reroute`s); it cannot accept or emit `SceneEdge`s, and its `FromPortId` / `ToTargetId` canonical port id is `"in"` / `"out"`.
  - An unwired `Reroute` (no incoming edge) cannot emit `SceneEdge`s or `ControlEdge`s, or if outgoing edges exist without an incoming edge, `SceneGraph.Create` rejects it with `SceneValidationException` (ensuring every active reroute has a well-defined domain and source, while standalone freshly dropped `Reroute` nodes with 0 incoming and 0 outgoing edges are valid).
  - Cycle detection: both `Edges` Kahn pass and `ValidateControlEdges` Kahn pass include `Reroute` nodes automatically so transitive cycles through `Reroute` chains throw `SceneValidationException`.
  - Parameter modulation targeting a `Reroute` node is rejected (`Reroute` has no editable parameters).

### 3.2 `SceneCompiler` Collapsing (Video `Reroute`)
- In `SceneCompiler.Compile(SceneGraph graph)`:
  - Build a lookup mapping each video `Reroute` node index to its upstream real video producer node index (walking `Edges` through any chain of `Reroute` nodes; throwing `SceneValidationException` if a cycle or missing producer is encountered, though `SceneGraph.Create` already prevents cycles).
  - Video `Reroute` nodes are **excluded** from `ExecutionPlan.Steps` and do not allocate `SlotCount` or `GraphScheduler` effect instances. Each `ExecutionPlan.Steps[i].NodeIndex` continues to index `graph.Nodes`, while downstream `InputSteps` resolve directly to the real upstream producer step index.
  - Specifically:
    - If `Source -> Reroute1 -> Reroute2 -> EffectA`, `ExecutionPlan.Steps` contains `[Source, EffectA]` (plus any other non-reroute nodes), and `EffectA.InputSteps[0]` points directly to `Source`'s step index.
    - If a `Reroute` has no upstream real producer (dangling input), any consumer connected to it sees `-1` (unwired) on that input port.
    - `terminalProducerStep` for `Output` also resolves through `Reroute`s to the real producer step so `lastConsumer[terminalProducerStep]` stays pinned.

### 3.3 `ControlEdge.Invert` & `SceneNode.ExposedParams`
- `ControlEdge` (`src/OpenVJ.Core/Scene/ControlEdge.cs`):
  - Add `bool Invert = false` as an optional trailing parameter on `ControlEdge` record (after `Bypass = false`) so existing positional callers remain source-compatible.
- `SceneNode` (`src/OpenVJ.Core/Scene/SceneNode.cs`):
  - Add `IReadOnlyList<string>? ExposedParams = null` to `SceneNode` record + `public static IReadOnlyList<string> EmptyExposedParams { get; } = ImmutableArray<string>.Empty;`.
  - `SceneNode.Freeze()` freezes `ExposedParams` into a deduplicated ordinal `ImmutableArray<string>` (or `EmptyExposedParams` when null/empty).
- `ScenePresetSerializer` (`scene/3`):
  - Read optional `"invert"` (`bool`, default `false`) on each control edge in `ReadControlEdges`; write `"invert": true` only when `edge.Invert` is `true`.
  - Read optional `"exposedParams"` (`string[]`, default empty) on each node in `ReadNode`; write `"exposedParams": [...]` only when `node.ExposedParams` is non-null and `Count > 0`.
  - Existing `scene/2` and `scene/3` JSON files deserialize identically with `Invert = false` and `ExposedParams = EmptyExposedParams`.

### 3.4 `SceneHistory` (`src/OpenVJ.Core/Scene/SceneHistory.cs`)
- Pure, deterministic, UI-independent snapshot stack with ring capacity `100` (configurable via constructor for tests, default `100`).
- Entry: `public sealed record SceneHistoryEntry(SceneGraph Graph, string? MergeKey, long TimestampMs, string? Label);`
- State:
  - `_undo`: bounded ring/list of prior committed snapshots (current graph is held explicitly as `Current`, plus `_redo` stack of undone states).
  - `_gestureBaseline`: optional `(SceneGraph Graph, string? Label)` captured by `BeginGesture`.
- Behavior:
  - `Reset(SceneGraph initial)`: clears undo, redo, and active gesture; sets `Current = initial`.
  - `Record(SceneGraph next, long timestampMs, string? mergeKey = null, string? label = null)`:
    - No-op if `ReferenceEquals(next, Current)` or `GraphEquals(next, Current)`.
    - Clears `_redo`.
    - If `mergeKey is not null` and `_undo.Count > 0` and `_lastEntry` has the same `mergeKey` and `timestampMs - _lastTimestampMs <= 500`, updates `_lastTimestampMs` and `Current = next` without pushing a new undo snapshot (so the pre-burst baseline remains at the top of `_undo`, and `Redo` restores `next`).
    - Otherwise pushes `(Current, mergeKey, timestampMs, label)` to `_undo` (evicting oldest if `Count == Capacity`), sets `Current = next`.
  - `BeginGesture(SceneGraph baseline, string? label = null)`: stores baseline if not already in a gesture.
  - `CommitGesture(SceneGraph next, long timestampMs, string? label = null)`:
    - Ends gesture; if `next` differs from baseline, clears `_redo`, pushes `(baseline, MergeKey: null, timestampMs, label ?? baselineLabel)` to `_undo`, and sets `Current = next`.
  - `CancelGesture()`: discards active gesture baseline without pushing.
  - `TryUndo(out SceneGraph graph)`: discards any uncommitted gesture baseline without pushing, pops top of `_undo`, pushes `(Current, null, 0, top.Label)` to `_redo`, and sets `Current = top.Graph`.
  - `TryRedo(out SceneGraph graph)`: pops top of `_redo`, pushes `(Current, null, 0, top.Label)` to `_undo`, sets `Current = top.Graph`.
  - `GraphEquals`: fast structural equality helper (`ReferenceEquals` fast path, then node/edge/control-edge sequence + `Params`/`Assets`/`ExposedParams`/`Position` value equality) so no-op drags or repeated loads never pollute history.

---

## 4. Control Evaluation (`OpenVJ.Control`)

- In `ControlGraphEvaluator.CompiledControlPlan.Build(graph, catalog, deckTag)`:
  - Resolve `Reroute` chains before building steps:
    - Map every `Reroute` node in the control domain to its upstream real `(ProducerStep, ProducerPortIndex)` pair by walking `ControlEdges` upstream through any chained `Reroute` nodes.
    - When building `VideoEdgeTarget`, `ControlParamEdge`, or `ControlInputScale`, resolve `edge.FromInstanceId` through that lookup so `SourceSlot` points directly to the real producer's output slot, while keeping the terminal edge's modulation parameters (`RangeMin`, `RangeMax`, `Curve`, `Invert`, `Bipolar`, `Amount`, `Offset`). If any collapsed edge along the `Reroute` chain has `Bypass == true`, the resolved edge is skipped as bypassed.
    - No `StepState` is allocated for `NodeKind.Reroute`, keeping `Evaluate` 0-alloc and lock-free.
  - Add `bool Invert` to `VideoEdgeTarget`, `ControlParamEdge`, and `ControlInputScale`.
  - Evaluation formula (zero-alloc):
    ```csharp
    float windowed = ModMap.Window(raw, edge.RangeMin, edge.RangeMax);
    float shaped = ModMap.Apply(edge.Curve, windowed);
    if (edge.Invert)
        shaped = 1f - shaped;
    float delta = ModMap.Signed(shaped, edge.Bipolar) * edge.Scale + edge.OffsetScale;
    ```
    (And for control-to-control `ControlInputScale`, `identity` requires `!edge.Invert`; when non-identity, applies `Window -> Curve -> Invert -> Signed/Amount/Offset` identically.)

---

## 5. UI, Cable Geometry & History Integration (`OpenVJ.Desktop`)

### 5.1 `CableGeometry` (`src/OpenVJ.Desktop/Ui/CableGeometry.cs`)
Pure static class (no Avalonia `DrawingContext` dependency in math methods, using `(double X, double Y)` or `System.Numerics.Vector2` / simple value structs so `OpenVJ.Tests` can test every branch headlessly):
- **Control cables (`IsControl == true`, horizontal flow `X1 -> X2`):**
  - Forward (`dx = X2 - X1 >= 0`):
    - `t = Math.Clamp(dx * 0.5 + Math.Abs(dy) * 0.12, 28.0, 180.0)`
    - 1 cubic Bezier: `P0=(X1,Y1)`, `C1=(X1 + t, Y1)`, `C2=(X2 - t, Y2)`, `P3=(X2,Y2)`.
  - Backward (`dx < 0`):
    - 2-segment cubic detour through midpoint `M = (midX, midY)`:
      - `midX = (X1 + X2) * 0.5`
      - If `Math.Abs(dy) >= 56.0`, `midY = (Y1 + Y2) * 0.5`.
      - If `Math.Abs(dy) < 56.0`, route cleanly around the card height: `midY = (Y1 + Y2) * 0.5 + (Y1 <= Y2 ? 48.0 : -48.0)`.
      - Segment 1: `P0=(X1,Y1)`, `C1=(X1 + stub, Y1)`, `C2=(midX + tx, midY)`, `P3=(midX, midY)`, where `tx = Math.Clamp(Math.Abs(dx) * 0.18 + 18.0, 18.0, 60.0)`.
      - Segment 2: `P0=(midX, midY)`, `C1=(midX - tx, midY)`, `C2=(X2 - stub, Y2)`, `P3=(X2,Y2)`.
      - Both segments meet with continuous horizontal tangent `(-tx, 0)` at `M`, avoiding sharp kinks and clearing intermediate cards cleanly.
- **Video cables (`IsControl == false`, vertical flow `Y1 -> Y2`):**
  - Forward (`dy = Y2 - Y1 >= 0`):
    - `t = Math.Clamp(dy * 0.5 + Math.Abs(dx) * 0.12, 28.0, 180.0)`
    - 1 cubic Bezier: `P0=(X1,Y1)`, `C1=(X1, Y1 + t)`, `C2=(X2, Y2 - t)`, `P3=(X2,Y2)`.
  - Backward (`dy < 0`):
    - Symmetric vertical-axis 2-segment $C^1$ detour through `M=(midX, midY)`:
      - `midY = (Y1 + Y2) * 0.5`; if `Math.Abs(dx) < 88.0`, `midX = (X1 + X2) * 0.5 + (X1 <= X2 ? 96.0 : -96.0)`, else `(X1 + X2) * 0.5`.
      - `stub = Math.Clamp(Math.Abs(dy) * 0.25 + 24.0, 28.0, 84.0)`, `ty = Math.Clamp(Math.Abs(dy) * 0.18 + 18.0, 18.0, 60.0)`.
      - Segment 1: `P0=(X1, Y1)`, `C1=(X1, Y1 + stub)`, `C2=(midX, midY + ty)`, `P3=(midX, midY)`.
      - Segment 2: `P0=(midX, midY)`, `C1=(midX, midY - ty)`, `C2=(X2, Y2 - stub)`, `P3=(X2, Y2)`.
- `EdgeViewModel.PointAt(t)` and `EdgeViewModel.DistanceTo(x, y)` delegate to `CableGeometry` so hit-testing (hover, click-to-edit, right-click cut, palette drop-on-edge, double-click `Reroute`) matches the exact drawn curve!

### 5.2 `EdgeLayer` Visual Hierarchy & Casing
- Draw a dark semi-transparent casing (`#CC080808`, `penThickness + 2.5 px`) underneath each cable before drawing the colored stroke (except bypassed dimmed cables use subtler `#88080808`).
- Stroke thickness hierarchy by `PortKind`:
  - `Video`: `2.6 px` (`#7A7A7A` normal, `#B8C8D8` hover/active, `#E8E8E8` selected, `#447A7A7A` dimmed when another node is active).
  - `Spectrum`: `2.1 px` (`#E2B74F` normal, `#F6D46B` hover/active, `#FFF0A8` selected, `#4DE2B74F` dimmed).
  - `Scalar` / `Trigger`: `1.7 px` (`#4FD1C5` normal, `#8EF2E8` hover/active, `#B8FFF6` selected, `#4D4FD1C5` dimmed).
- Active-node highlight: when `ActiveNodeId` (`Selected ?? HoveredNode`) is set, edges touching `ActiveNodeId` draw in full/bright state on top (or second pass so active cables render cleanly over dimmed ones), while unrelated cables dim smoothly.

### 5.3 `Reroute` Node UX
- `NodeViewModel`:
  - When `Kind == NodeKind.Reroute`, `Width = 22`, `Height = 22` (compact circular node centered around the dot), `IsReroute = true`.
  - Domain color follows resolved `PortKind` (`Video` = monochrome `#A8A8A8`, `Spectrum` = `#E2B74F`, `Scalar`/`Trigger` = `#4FD1C5`, unwired = `#6E6E6E`).
  - Double-clicking any video or control cable in `NodeCanvas.OnViewportPressed` inserts a `Reroute` at the click point (`SceneEdit.InsertRerouteOnEdge`), preserving modulation properties on the outgoing control edge (`Reroute -> Target`) while keeping `Source -> Reroute` as unity pass-through.
  - `NodeQuickSearchViewModel` (`Tab`) and context menu include `Reroute (Точка перегиба)` with aliases `"reroute точка перегиб перелом dot"`.
  - Deleting a `Reroute` (`SceneEdit.RemoveRerouteReconnecting` or `DeleteSelected` when `Selected.Kind == NodeKind.Reroute`) bridges its single incoming cable to all outgoing cables before removing the node (falling back to `RemoveNode` if unwired), so removing a waypoint never breaks a live chain.

### 5.4 Exposed Parameter Pins on `NodeCard` & `ControlEdge` Remap UX
- **`NodeViewModel` exposed pins**:
  - For `Effect` and `Merge` cards, `ControlInputs` always keeps the aggregate `"__param__"` socket on top/center (when no exposed pins exist, or alongside them at top) PLUS one `ControlPortPin` per exposed/modulated parameter target (`id = "param:<paramId>"` or `paramId` directly since `Effect` has no control-node signal ports; using `paramId` directly keeps `ControlEdge.ToTargetId` 1:1!).
  - Exposed parameter list = ordered union of `node.ExposedParams` and distinct `ToTargetId` values from incoming `ControlEdges` targeting `node.InstanceId`.
  - `NodeViewModel.ComputeHeight(node, exposedPins)` grows dynamically (`max(NodeHeight, 26 + exposedPins.Count * 16)`) so each pin sits cleanly on the left border with a compact `• ParamName` label inside the card.
  - Dropping a `Scalar`/`Trigger` control cable directly onto an exposed parameter pin wires `ControlEdge.ForParam(fromId, fromPortId, toId, paramId, 0)` immediately **without** opening `OpenControlTargetPicker`!
- **`NodeParamsPopup` pin toggle & `Min / Max / Invert` controls**:
  - `ParamViewModel` gains `IsPinned` (`bool`) + `TogglePinCommand` (`PathIcon` pin button next to the slider in `NodeParamsPopup.axaml`).
  - `ControlEdgeRouteViewModel` gains `bool Invert`, `DoubleMin` / `DoubleMax` or compact `Invert` toggle alongside `RangeMin / RangeMax` (`Min / Max / Invert`) in both parameter route cards and the `ForControlEdge` wire-click popup.
  - Single-clicking a control cable on the canvas (when not panning) selects the edge (`SelectEdge`) and opens `OpenControlEdgeParams` (`ForControlEdge`) for immediate `Min / Max / Invert` editing; double-clicking any cable inserts a `Reroute` (`InsertRerouteOnEdge`).

### 5.5 Per-Deck `Undo / Redo` Orchestration
- `ShellViewModel` owns two `SceneHistory` instances (`_historyA`, `_historyB`), indexed by active `EditDeck` (`Deck.A` / `Deck.B`), plus a `TimeProvider` (default `TimeProvider.System`, injectable for tests!).
- `NodeCanvasViewModel` exposes:
  - `SceneCommitted(SceneGraph next, string? mergeKey, string? label)` / gesture hooks `BeginGraphGesture(label)` / `CommitGraphGesture(label)` / `CancelGraphGesture()` — or delegates directly to an `ISceneHistorySink` / `SceneHistory` passed or wired by `ShellViewModel`.
  - Actually, wiring `SceneHistory` via `ShellViewModel` (with `Nodes.LoadSnapshot(graph)` when applying Undo/Redo so applying Undo/Redo updates `_graph`, sends `SceneChanged` to `ViewportSession`, does NOT re-push into `SceneHistory`, closes `Params` if its target node/edge vanished, and clears stale selection) keeps `NodeCanvasViewModel` and `ShellViewModel` decoupled and easy to test!
- Gesture coverage:
  - `NodeCard` drag (`BeginDrag` -> `BeginGesture`, `EndDrag` -> `CommitGesture`).
  - `ParamSlider` pointer drag (value & band edges: `BeginGesture` on press, live `FrameCommand` during drag, `CommitGesture` on release) and wheel/keyboard steps (`MergeKey = $"param:{nodeId}:{paramId}"`, 500 ms window).
  - `ColorPickerControl` SV/Hue/Alpha drag (`BeginGesture` on press, `CommitGesture` on release) and HEX commit (single step).
  - Preset load (`ApplyPresetFile` / `LoadPreset`): pushes a reversible step onto active deck history; switching decks swaps active history without losing the other deck's stack; switching banks resets the active deck's history to the selected bank's graph.
- Hotkeys in `MainWindow.OnKeyDown` / `NodeCanvas.OnKeyDown`:
  - `Ctrl+Z` / `Cmd+Z`: Undo; `Ctrl+Shift+Z` / `Ctrl+Y` / `Cmd+Shift+Z`: Redo.
  - Guarded by `!IsEditingText()` (covers all `TextBox` controls including search, HEX, numeric fields).
  - Before executing Undo: if `NodeCanvas.HasActiveInteraction` (`PendingEdge != null`, `_quickSearch.IsOpen`, or `ControlTargetPicker` open), cancel that interaction first and mark handled without mutating the graph.

---

## 6. Verification Plan
- `tests/OpenVJ.Tests`:
  - `SceneHistoryTests`: 100-entry ring cap, Undo/Redo stacks, `BeginGesture`/`CommitGesture`/`CancelGesture`, 500 ms `MergeKey` coalescing, structural edits never coalesce, `GraphEquals` no-op guard.
  - `SceneGraphRerouteTests` & `SceneCompilerRerouteTests`: video `Reroute`, control `Reroute`, chained `Reroute`s, domain mismatch rejection, cycle rejection through `Reroute`, zero-step collapse in `SceneCompiler`.
  - `ScenePresetTests`: `scene/3` round-trip with `Invert`, `ExposedParams`, `NodeKind.Reroute`, and backward compatibility with legacy `scene/3` / `scene/2` JSON.
  - `ControlGraphEvaluatorTests`: `Invert` math, `Reroute` collapsing, zero-alloc frame evaluation.
  - `CableGeometryTests`: forward Bezier tangent clamping `[28, 180]`, backward 2-segment detour (`dx < 0` control, `dy < 0` video), `PointAt` & `DistanceTo` accuracy.
  - `NodeCanvasHistoryTests` / `NodeCanvasViewModelTests`: `ExposedParams` pin generation, direct drop onto exposed pin, `InsertRerouteOnEdge` preserving modulation params, `RemoveReroute` reconnecting chain, gesture undo/redo closing stale `Params`.
- Final gate: `dotnet build OpenVJ.sln -c Release` (`0 Error(s)`) and targeted + full `dotnet test tests/OpenVJ.Tests`.
