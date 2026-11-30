# `ctrl.combine` & Canvas Menu UX Implementation Plan

**Goal:** implement `ctrl.combine` in Core/Control and upgrade the canvas node creation UX with categorized submenus and a `Tab` quick-search overlay.

**Spec:** `docs/superpowers/specs/2026-12-01-ctrl-combine-and-menu-ux-design.md`

## Atomic Steps

- [x] **Step 1: Add `ctrl.combine` to `ControlNodeCatalog` & `ControlGraphEvaluator` + unit tests**
  - Files: `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs`, `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`, `tests/OpenVJ.Tests/Scene/ControlNodeCatalogTests.cs`, `tests/OpenVJ.Tests/Control/ControlGraphEvaluatorTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlNodeCatalogTests|FullyQualifiedName~ControlGraphEvaluatorTests" --nologo`.

- [x] **Step 2: Add `NodeQuickSearchViewModel` + unit tests**
  - Files: `src/OpenVJ.Desktop/Ui/NodeQuickSearchViewModel.cs` (new), `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs` (`Catalog` getter), `tests/OpenVJ.Tests/Ui/NodeQuickSearchViewModelTests.cs` (new).
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~NodeQuickSearchViewModelTests" --nologo`.

- [x] **Step 3: Wire categorized context submenus & inline Quick-Search overlay in `NodeCanvas`**
  - Files: `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml`, `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml.cs`.
  - Verify: `OpenVJ.Tests` and `OpenVJ.Tests.Windows` in Debug and Release, then commit cleanly.
