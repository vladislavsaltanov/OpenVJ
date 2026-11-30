# Final UI/UX Polish & Source Node Audio Output — Implementation Plan

**Goal:** Improve multi-modulator usability (canvas + inspector accordion), add right-click cable deletion, add palette collapse above `NodeCanvas`, and expose `spectrum`/`level` audio control outputs on `NodeKind.Source` nodes.

**Spec:** `docs/superpowers/specs/2026-12-01-final-ui-ux-and-source-audio-design.md`

## Atomic Steps

- [ ] **Step 1: Add `Source` audio ports & evaluation in `OpenVJ.Core` and `OpenVJ.Control`**
  - Files:
    - `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs` (`SourceAudioOutputs`, `TryGetOutputs`)
    - `src/OpenVJ.Core/Scene/SceneGraph.cs` (allow `NodeKind.Source` as `ControlEdge` producer in `ValidateControlEdges`)
    - `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs` (`ControlNodeOp.SourceAudio`, `CompiledControlPlan.Build`, `EvalSourceAudio`)
    - `tests/OpenVJ.Tests/Control/ControlGraphEvaluatorTests.cs`, `tests/OpenVJ.Tests/Scene/SceneGraphTests.cs` (verify exact test file names first)
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~SceneGraph|FullyQualifiedName~ControlGraphEvaluator" -c Debug --nologo`

- [ ] **Step 2: Wire `Source` audio pins and per-source/session audio feed in `OpenVJ.Desktop`**
  - Files:
    - `src/OpenVJ.Desktop/Ui/NodeViewModel.cs` (`BuildControlPins` for `NodeKind.Source`, `ResolveControlOutputKind`)
    - `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (allow `NodeKind.Source` as control producer in `CanStartControlCable`, `DragCable`, `CanControlConnect`, `BuildEdges`)
    - `src/OpenVJ.Desktop/Rendering/ViewportSession.cs`, `src/OpenVJ.Desktop/Rendering/AudioModulationInput.cs` (wire optional file-audio spectrum feed alongside WASAPI `SpectrumAnalyzer` fallback)
    - `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~NodeCanvasViewModel" -c Debug --nologo`

- [ ] **Step 3: Palette collapse toggle + instant right-click cable disconnect**
  - Files:
    - `src/OpenVJ.Desktop/Ui/ShellViewModel.cs` (`IsPaletteCollapsed`, `TogglePaletteCommand`, `PaletteToggleLabel`)
    - `src/OpenVJ.Desktop/Ui/Shell.axaml`, `src/OpenVJ.Desktop/Ui/Shell.axaml.cs` (collapse header bar, row height toggle preserving prior ratio)
    - `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml.cs` (right-click immediately calls `model.DisconnectEdge(edge)` for all cables; remove `OpenControlEdgeContextMenu`)
    - `tests/OpenVJ.Tests/Ui/ShellViewModelTests.cs` (or `NodeCanvasViewModelTests.cs`)
  - Verify: `dotnet build src/OpenVJ.Host.Win -c Debug --nologo` and `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ShellViewModel|FullyQualifiedName~NodeCanvasViewModel" -c Debug --nologo`

- [ ] **Step 4: Multi-modulator canvas clarity (badge, fanned labels, focus highlight, picker hints)**
  - Files:
    - `src/OpenVJ.Desktop/Ui/NodeViewModel.cs` (`IncomingControlCount`, `HasMultiControlBadge`, `MultiControlBadgeText`)
    - `src/OpenVJ.Desktop/Ui/NodeCard.axaml` (compact badge near `__param__` when `>= 2` incoming control cables)
    - `src/OpenVJ.Desktop/Ui/EdgeViewModel.cs`, `src/OpenVJ.Desktop/Ui/EdgeLayer.cs` (`ActiveNodeId` focus highlighting/dimming)
    - `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (fanning `Y2` & vertical label stagger in `BuildEdges`, modulated parameter indicator in `BuildControlTargetCandidates`)
    - `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml` (bind `ActiveNodeId` on `EdgeLayer`)
    - `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~NodeCanvasViewModel" -c Debug --nologo`

- [ ] **Step 5: Multi-modulator inspector accordion & visible route selection (`NodeParamsPopup`)**
  - Files:
    - `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs` (`IsExpanded`, `SelectRouteCommand`, accordion auto-collapse for `>= 2` routes, `IsSelected` sync with `_selectedRoute`, multi-route `ReachText` count/clip hint)
    - `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml`, `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml.cs` (clickable compact route header with `Mute` / `✕` / chevron, `IsSelected` highlight styling, collapsible detail panel)
    - `tests/OpenVJ.Tests/Ui/NodeParamsViewModelTests.cs`
  - Verify: `dotnet test tests/OpenVJ.Tests -c Debug --nologo`, `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo`, and Release verification + `dotnet build src/OpenVJ.Host.Win -c Debug --nologo`, then commit cleanly.
