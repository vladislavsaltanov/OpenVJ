# OpenVJ v0.2 Track 1 — Canvas, Modulation UX, Reroute & Undo/Redo Plan

**Goal:** Deliver Roadmap v0.2 Track 1 on `feat/v02-canvas-mod`: adaptive Bezier & backward detour cable geometry, cable casing and `PortKind` visual hierarchy, universal `Reroute` nodes (video + control, compile-time collapsed), exposed parameter pins on `NodeCard`, `ControlEdge.Invert` + compact `Min/Max/Invert` UI, and per-deck `SceneHistory` Undo/Redo with gesture transactions.

**Spec:** `docs/superpowers/specs/2026-12-07-v02-track1-canvas-mod-design.md`

## Atomic Steps

- [ ] **Step 1: Core model extensions (`NodeKind.Reroute`, `ControlEdge.Invert`, `SceneNode.ExposedParams`, `SceneCompiler`, `scene/3`)**
  - Files: `src/OpenVJ.Core/Scene/NodeKind.cs`, `src/OpenVJ.Core/Scene/ControlEdge.cs`, `src/OpenVJ.Core/Scene/SceneNode.cs`, `src/OpenVJ.Core/Scene/SceneGraph.cs`, `src/OpenVJ.Core/Scene/SceneCompiler.cs`, `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs`, `tests/OpenVJ.Tests/Scene/SceneGraphTests.cs`, `tests/OpenVJ.Tests/Scene/SceneCompilerTests.cs`, `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~SceneGraph|FullyQualifiedName~SceneCompiler|FullyQualifiedName~ScenePreset" --nologo`.

- [ ] **Step 2: Pure `SceneHistory` snapshot stack (`OpenVJ.Core`)**
  - Files: `src/OpenVJ.Core/Scene/SceneHistory.cs`, `tests/OpenVJ.Tests/Scene/SceneHistoryTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~SceneHistory" --nologo`.

- [ ] **Step 3: Control evaluation (`Reroute` collapse & `Invert` baking)**
  - Files: `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`, `src/OpenVJ.Desktop/Ui/ModulationMath.cs`, `tests/OpenVJ.Tests/Control/ControlGraphEvaluatorTests.cs`, `tests/OpenVJ.Tests/Ui/ModulationMathTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlGraphEvaluator|FullyQualifiedName~ModulationMath" --nologo`.

- [ ] **Step 4: `CableGeometry` math, hit-testing & `EdgeLayer` casing/hierarchy**
  - Files: `src/OpenVJ.Desktop/Ui/CableGeometry.cs`, `src/OpenVJ.Desktop/Ui/EdgeViewModel.cs`, `src/OpenVJ.Desktop/Ui/EdgeLayer.cs`, `tests/OpenVJ.Tests/Ui/CableGeometryTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~CableGeometry" --nologo`.

- [ ] **Step 5: `Reroute` canvas UX, `SceneEdit` surgery & quick search**
  - Files: `src/OpenVJ.Desktop/Ui/SceneEdit.cs`, `src/OpenVJ.Desktop/Ui/NodeQuickSearchViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml.cs`, `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml.cs`, `tests/OpenVJ.Tests/Ui/SceneEditTests.cs`, `tests/OpenVJ.Tests/Ui/NodeQuickSearchViewModelTests.cs`, `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~SceneEdit|FullyQualifiedName~NodeQuickSearch|FullyQualifiedName~NodeCanvasViewModel" --nologo`.

- [ ] **Step 6: Exposed parameter pins on `NodeCard` & `Min / Max / Invert` controls in `NodeParamsPopup`**
  - Files: `src/OpenVJ.Desktop/Ui/SceneEdit.cs`, `src/OpenVJ.Desktop/Ui/NodeViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml`, `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml`, `tests/OpenVJ.Tests/Ui/NodeParamsViewModelTests.cs`, `tests/OpenVJ.Tests/Ui/ParamViewModelTests.cs`, `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~NodeParamsViewModel|FullyQualifiedName~ParamViewModel|FullyQualifiedName~NodeCanvasViewModel" --nologo`.

- [ ] **Step 7: Per-deck `Undo / Redo` wiring, gesture transactions, hotkeys & final Release gate**
  - Files: `src/OpenVJ.Desktop/Ui/ShellViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml.cs`, `src/OpenVJ.Desktop/Ui/ParamSlider.cs`, `src/OpenVJ.Desktop/Ui/ColorPickerControl.axaml.cs`, `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml`, `src/OpenVJ.Desktop/MainWindow.axaml.cs`, `tests/OpenVJ.Tests/Ui/ShellViewModelTests.cs`, `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --nologo` and `dotnet build OpenVJ.sln -c Release --nologo`.
