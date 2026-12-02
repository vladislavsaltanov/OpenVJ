# Final UI/UX Polish & Source Node Audio Output — Design Spec

**Date:** 2026-12-01  
**Branch:** `feat/phase1-mvp`  
**Status:** Approved scope (design + plan recorded for execution)

## Goals

1. **Right-column workspace breathing room:** allow collapsing the `EffectBrowser` palette above `NodeCanvas` to free 100% of the right column height for graph patching.
2. **Faster cable editing:** right-clicking any cable (both video and control cables) immediately disconnects it; double-clicking a control cable still opens its route parameters.
3. **Multi-modulator clarity (Option 1 — clean canvas + accordion inspector):**
   - Make multiple modulators feeding a single node/parameter readable on the canvas (socket count badge, fanned cable endpoints/labels, node hover/selection cable highlighting, modulated-target hints in the picker).
   - Replace the tall stacked modulator cards in `NodeParamsPopup` with a collapsible route accordion and visible route selection (`IsSelected`) bound to `ParamSlider` band editing.
4. **Source node audio output (`NodeKind.Source`):** expose right-edge `spectrum` (`PortKind.Spectrum`) and `level` (`PortKind.Scalar`) control outputs on input/source nodes (`Камера 1/2`, `Видеофайл`) so users can patch them directly into `ctrl.audio_react`, `ctrl.combine`, or effect parameters.

---

## 1. Collapsible Node Palette (`EffectBrowser`)

- **Files:** `src/OpenVJ.Desktop/Ui/ShellViewModel.cs`, `src/OpenVJ.Desktop/Ui/Shell.axaml`, `src/OpenVJ.Desktop/Ui/Shell.axaml.cs`.
- **ViewModel:**
  - `ShellViewModel.IsPaletteCollapsed` (`bool`, default `false`).
  - `ShellViewModel.TogglePaletteCommand` (`RelayCommand`).
  - `ShellViewModel.PaletteToggleLabel` (`"▸ Эффекты и узлы"` when collapsed, `"▾ Эффекты и узлы"` when expanded).
- **Layout:**
  - Add a compact `26 px` header bar above `EffectBrowser` in the right column of `Shell.axaml` containing the collapse toggle button (and subtle hint `+ Узел / Tab доступны на канвасе`).
  - When `IsPaletteCollapsed == true`, `EffectBrowser` and the horizontal `GridSplitter` hide (`IsVisible=False`), and `Shell.axaml.cs` sets Row 0 height to `0` (saving the previous star height, e.g. `0.38*`, to restore on expand) and Row 2 (`NodeCanvas`) to `*`.
  - Keep `NodeCanvas` quick creation (`+ Узел`, `Поиск (Tab)`, right-click menu) fully accessible while collapsed.

---

## 2. Instant Right-Click Cable Disconnect

- **Files:** `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml.cs`.
- **Behavior:**
  - In `OnViewportPressed`, when right-clicking on any hit cable (`model.HitTestEdge(...)`), call `model.DisconnectEdge(edge)` for **both** video and control edges instead of opening `OpenControlEdgeContextMenu`.
  - Double-clicking a control cable (`ClickCount == 2` on LMB) continues to call `model.OpenControlEdgeParams(controlEdge)`.
  - Remove the unused `OpenControlEdgeContextMenu` helper and update status/tooltip hints (`ПКМ по кабелю — удалить; ЛКМ×2 — параметры связи`).

---

## 3. Multi-Modulator UX (Canvas + Inspector)

### 3a. Canvas (`NodeViewModel`, `NodeCard`, `EdgeViewModel`, `EdgeLayer`, `NodeCanvasViewModel`)

- **Socket modulator badge (`NodeViewModel` + `NodeCard.axaml`):**
  - Track `IncomingControlCount` on `NodeViewModel` (updated alongside `BuildEdges`).
  - On video/merge nodes (`HasSingleControlInputBadge`, when `IncomingControlCount >= 2`), render a compact pill badge (`2`, `3`, ...) anchored next to the left-edge `__param__` socket so dense modulation is visible at a glance without enlarging the card.
- **Fanning & non-overlapping labels (`NodeCanvasViewModel.BuildEdges`, `EdgeViewModel`):**
  - Group incoming control edges targeting the same `(ToInstanceId, ToTargetId)`.
  - When count `n > 1` on `__param__`, distribute endpoint `Y2` over a small symmetric fan around `Height / 2` (e.g. `±min(12, (n-1)*4)` px) and stagger label `t` / vertical label offsets so `Label` strings (`Толщина ×0.45`, `Масштаб ×0.20`) never stack at the same coordinates.
- **Node-focus cable highlighting (`NodeCanvasViewModel` + `EdgeLayer`):**
  - Expose `ActiveNodeId` (from `SelectedNode` or `HoveredNode` on `NodeCanvasViewModel`) to `EdgeLayer`.
  - When `ActiveNodeId` is set, draw edges connected to that node with full crisp opacity/highlight pen and dim unrelated control cables (`Opacity ~0.35`) so multi-modulator routing reads immediately.
- **Target picker hints (`NodeCanvasViewModel.BuildControlTargetCandidates`):**
  - Mark parameters that already have incoming modulation in the dropdown label, e.g. `Радиус (● 2)`, while still allowing multiple modulators on the same parameter.

### 3b. Inspector Accordion & Route Selection (`NodeParamsPopup.axaml`, `NodeParamsViewModel.cs`)

- **Route view-model state (`ControlEdgeRouteViewModel`):**
  - Add `IsExpanded` (`bool`) and `SelectRouteCommand` (`ICommand`).
  - Expose compact header readouts already available or cheaply formatted: `SourceLabel`, `AmountText` (`×0.45`), `AccentBrush`, `Bypass` (Mute), `IsSelected`.
  - Default expansion rule in `ParamViewModel` ctor:
    - `IncomingRoutes.Count == 1`: `IsExpanded = true`, `IsSelected = true`.
    - `IncomingRoutes.Count > 1`: only the first non-bypassed (or index 0) route starts `IsSelected = true, IsExpanded = true`; remaining routes start collapsed (`IsExpanded = false`).
- **Accordion interaction:**
  - Clicking a route's compact header sets it as `ParamViewModel._selectedRoute` (`IsSelected = true` on that route, `false` on siblings) **and** toggles `IsExpanded`.
  - Clicking `Mute` or `✕` works directly from the compact header without expanding.
  - `NodeParamsPopup.axaml` binds border brush/background to `IsSelected` (e.g. `#4FD1C5` / `#132222` when selected vs `#223432` / `#0C1414`), visually linking the chosen route to the green band handles on `ParamSlider`.
- **Multi-route summary:**
  - When `IncomingRoutes.Count > 1`, show the route count and clip warning right next to `ReachText` (e.g. `2 мод. · 0.12 – 0.88` or `2 мод. · CLIP`).

---

## 4. Source Node Audio Output (`NodeKind.Source`)

### 4a. Core Contract & Graph Validation (`OpenVJ.Core`)

- **Shared port descriptors (`ControlNodeCatalog`):**
  - Add `public static IReadOnlyList<ControlPortDescriptor> SourceAudioOutputs { get; }`:
    1. `new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum)`
    2. `new ControlPortDescriptor("level", "Уровень", PortKind.Scalar)`
  - Add helper `ControlNodeCatalog.TryGetOutputs(SceneNode node, out IReadOnlyList<ControlPortDescriptor> outputs)` returning `desc.Outputs` for control nodes and `SourceAudioOutputs` for `NodeKind.Source`.
- **Validation (`src/OpenVJ.Core/Scene/SceneGraph.cs`):**
  - In `ValidateControlEdges`: allow `fromNode.Kind.IsControl() || fromNode.Kind == NodeKind.Source`.
  - Keep `toNode.Kind is NodeKind.Source or NodeKind.Output` forbidden (source nodes produce audio control signals; they do not accept control inputs).
  - Resolve `fromPortKind` via `ControlNodeCatalog.TryGetOutputs(fromNode, ...)` so `spectrum` (`PortKind.Spectrum`) can only wire into `PortKind.Spectrum` inputs (such as `ctrl.audio_react`), while `level` (`PortKind.Scalar`) can wire into any scalar/trigger input or effect parameter.

### 4b. Zero-Alloc Evaluation (`OpenVJ.Control` + `OpenVJ.Desktop`)

- **Control plan compilation (`src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`):**
  - Add `ControlNodeOp.SourceAudio`.
  - In `CompiledControlPlan.Build`: include `NodeKind.Source` nodes (when they have valid `SourceAudioOutputs`, or at minimum when referenced as `FromInstanceId` of a non-bypassed `ControlEdge` — including all `Source` nodes is tiny and also populates live port telemetry for UI meters).
  - `EvalSourceAudio(plan, ref step, dt, input)`:
    - Reads bands from `IModulationInput` (`TryGetBands` — and optionally per-source `TryGetBandsForSource(step.EffectId, out bands)` if a source-specific analyzer exists, falling back to `TryGetBands`).
    - Outputs slot `0` (`spectrum`, gain `1f`, valid = `hasBands`) and slot `1` (`level`, smoothed average band energy in `[0..1]`).
  - **File audio feed (Phase B within this slice, cleanly isolated):**
    - `ViewportSession` already creates `IAudioFileSource` for video files during offline render; for live file playback or offline render, expose file PCM bands through a `SourceAudioModulationInput` / `SpectrumAnalyzer` wrapper feeding `AudioModulationInput` so `Видеофайл -> Аудио реакция` works even when system WASAPI loopback is silent. If `IAudioFileSource` is unavailable (e.g., live camera), fall back seamlessly to the session `SpectrumAnalyzer` (`IModulationInput.TryGetBands`).

### 4c. Canvas & Pin UI (`NodeViewModel`, `NodeCanvasViewModel`, `NodeCard.axaml`)

- **`NodeViewModel.BuildControlPins`:**
  - When `node.Kind == NodeKind.Source`, call `DistributePins(ControlNodeCatalog.SourceAudioOutputs, cardHeight, centerX: cardWidth)` so `NodeKind.Source` renders the right-edge yellow `Спектр` dot and cyan `Уровень` dot.
  - Keep `NodeKind.Source` body visual distinct (no `ctrl` teal border/meter bar unless desired; keep clean source card + right-edge audio pins).
- **`NodeCanvasViewModel`:**
  - Update `CanStartControlCable`, `DragCable`, `CanControlConnect`, and `BuildEdges` to treat `NodeKind.Source` as a valid control-edge producer alongside `IsControlNode`.
  - Update `ResolveControlOutputKind(SceneNode fromNode, string portId)` to use `ControlNodeCatalog.TryGetOutputs`.

---

## Verification Strategy

- **Core & Control (`net10.0`):** unit tests in `tests/OpenVJ.Tests` covering:
  - `SceneGraph`: `NodeKind.Source` -> `ctrl.audio_react` (`spectrum`), `NodeKind.Source` -> effect param (`level`), rejection of `Source.spectrum` -> scalar param, rejection of control edge *into* `NodeKind.Source`.
  - `ControlGraphEvaluator`: `EvalSourceAudio` producing live `spectrum` + `level` driving `ctrl.audio_react` and downstream effect params.
- **UI ViewModels (`net10.0`):** unit tests in `tests/OpenVJ.Tests/Ui`:
  - `ShellViewModel`: `TogglePaletteCommand` / `IsPaletteCollapsed`.
  - `NodeCanvasViewModel`: creating control cables from `NodeKind.Source` pins, `IncomingControlCount`, fanned edge coordinates/labels, right-click edge disconnect for control edges.
  - `NodeParamsViewModel`: accordion collapse/expand defaults for 1 vs `>= 2` `IncomingRoutes`, `SelectRouteCommand` updating `IsSelected` and `ApplyBandEdge` target.
- **Build & Test Gate:** `dotnet build src/OpenVJ.Host.Win -c Debug --nologo`, `dotnet test tests/OpenVJ.Tests -c Debug --nologo`, and `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo` (plus Release pass on final step).
