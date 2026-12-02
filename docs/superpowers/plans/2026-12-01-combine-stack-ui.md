# `ctrl.combine` Operation Stack UI Implementation Plan

**Goal:** convert `ctrl.combine` into a dynamic `+ Операция` pipeline rack with live per-step and output numeric readouts in the inspector and on canvas cards.

**Spec:** `docs/superpowers/specs/2026-12-01-combine-stack-ui-design.md`

## Atomic Steps

- [x] **Step 1: Update `ctrl.combine` schema & `EvalCombine` in Core/Control + tests**
  - Files: `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs`, `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`, `tests/OpenVJ.Tests/Scene/ControlNodeCatalogTests.cs`, `tests/OpenVJ.Tests/Control/ControlGraphEvaluatorTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlNodeCatalogTests|FullyQualifiedName~ControlGraphEvaluatorTests" --nologo`.

- [x] **Step 2: Build `CombineRackViewModel` & `NodeViewModel.LiveSignalText` + unit tests**
  - Files: `src/OpenVJ.Desktop/Ui/CombineRackViewModel.cs` (new), `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeViewModel.cs`, `tests/OpenVJ.Tests/Ui/CombineRackViewModelTests.cs` (new).
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~CombineRackViewModelTests" --nologo`.

- [x] **Step 3: Wire XAML stack UI in `NodeParamsPopup.axaml` & live readout in `NodeCard.axaml` + full verification**
  - Files: `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml`, `src/OpenVJ.Desktop/Ui/NodeParamsPopup.axaml.cs`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml`.
  - Verify: `dotnet build src/OpenVJ.Host.Win -c Debug --nologo`, Debug & Release `OpenVJ.Tests` and `OpenVJ.Tests.Windows`, then commit cleanly.
