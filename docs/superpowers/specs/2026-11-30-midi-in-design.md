# P0-6 — MIDI input control node design

## Intent

Make `ctrl.midi_in.softTakeover` actually control Continuous CC output, and align channel/controller ranges with what the evaluator can read.

## Chosen behavior

- Continuous CC output starts at the first received value, then with soft-takeover enabled holds that level until the controller crosses it; after pickup it follows every CC value directly.
- With soft-takeover disabled, output follows every CC value directly.
- The node has no mapped-target value, so it cannot prevent the initial jump to the first CC; `ControlRouter` remains the layer that protects a mapped parameter.
- Switching to any other mode clears takeover state; returning to Continuous re-anchors on the next CC.
- Channel range becomes 0..15 (0 = all); controller range becomes 0..127.

## Non-goals

- New MIDI transport or hardware tests.
- Changing Toggle/Trigger/Gate/NoteVelocity modes.

## Design

- Read `EvalParamBuffer[3]` as the soft-takeover toggle.
- Add one initialized flag and reuse two per-node state slots for last output/last raw CC.
- Clamp controller to 127; keep channel clamp 0..15 and update the catalog maximum to 15.
- Tests with a fake MIDI probe assert held values during soft takeover, direct tracking when disabled, and catalog ranges.
