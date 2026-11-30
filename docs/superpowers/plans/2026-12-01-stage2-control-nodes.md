# Stage-2 Control Nodes Implementation Plan

**Goal:** implement `ctrl.value`, `ctrl.beat`, `ctrl.smooth`, `ctrl.gate`, and `ctrl.switch` in `OpenVJ.Core` + `OpenVJ.Control` and verify with unit, catalog, preset round-trip, and Debug/Release test suites.

**Spec:** `docs/superpowers/specs/2026-12-01-stage2-control-nodes-design.md`

## Atomic Steps

- [x] **Step 1: Register descriptors in `ControlNodeCatalog` and implement evaluation in `ControlGraphEvaluator`**
  - Files: `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs`, `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`.
  - Verify: `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ControlNodeCatalogTests" --nologo`.

- [x] **Step 2: Add unit tests and verify Debug + Release suites**
  - Files: `tests/OpenVJ.Tests/Scene/ControlNodeCatalogTests.cs`, `tests/OpenVJ.Tests/Control/ControlGraphEvaluatorTests.cs`.
  - Cover `ctrl.value` (constant + modulated value + bypass), `ctrl.beat` (divider periods, beat trigger pulse, beat/bar phase, offset), `ctrl.smooth` (first-sample snap, attack vs release time constants, bypass passthrough), `ctrl.gate` (threshold + hysteresis deadband, rising-edge trigger, invert), `ctrl.switch` (Gate/Toggle modes, unwired manual state, bypass passthrough).
  - Verify: `OpenVJ.Tests` and `OpenVJ.Tests.Windows` in Debug and Release, then commit cleanly.
