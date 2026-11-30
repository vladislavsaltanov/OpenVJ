## Target

P0-6 from `docs/effects-nodes-audit-2026-11-30.md`: honor `ctrl.midi_in.softTakeover` and align channel/controller ranges.

## Dependents

- `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs`: Continuous CC state machine.
- `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs`: published ranges.
- `tests/OpenVJ.Tests/Control/ControlGraphEvaluatorTests.cs` and `SceneGraphTests.cs`: behavior/range coverage.

## Affected Stories

- Phase 1 correctness: audit P0-6.
- MIDI control UX: after the first CC sample, a knob away from the held value does not jump the output until it crosses it.

## Test Coverage

- Existing MIDI tests cover Continuous, Gate and Trigger modes without soft takeover.
- Gap: no takeover transition test and no descriptor-range assertion.

## Risk: Medium

The change affects per-node state and parameter interpretation; Toggle/Trigger modes must keep their existing state usage. Full preset compatibility is unchanged.

## Recommended action

Proceed with targeted tests first, then full verification.
