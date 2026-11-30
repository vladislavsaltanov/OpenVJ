# Control & Video Pin Layout and Hit-Target UX Plan

**Goal:** fix control pin positioning at `(0,0)`, scale multi-port card height cleanly, enlarge pin grab/drop hit radius to `22×22 px`, and add magnetic pin snapping on cable drag/drop.

**Spec:** `docs/superpowers/specs/2026-12-01-control-pins-ux-design.md`

## Atomic Steps

- [x] **Step 1: Fix pin geometry, dynamic height, and `22×22` sockets in `NodeViewModel` & `NodeCard`**
  - Files: `src/OpenVJ.Desktop/Ui/NodeViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml`, `src/OpenVJ.Desktop/Ui/NodeCard.axaml.cs`.
  - Verify: `dotnet build src/OpenVJ.Host.Win -c Debug --nologo`.

- [x] **Step 2: Add magnetic pin snapping (`NodeCanvasViewModel` + `NodeCanvas`) & tests**
  - Files: `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs`, `src/OpenVJ.Desktop/Ui/NodeCanvas.axaml.cs`, `tests/OpenVJ.Tests/Ui/NodeCanvasViewModelTests.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests -c Debug --nologo`, `tests/OpenVJ.Tests.Windows -c Debug`, and Release runs, then commit cleanly.
