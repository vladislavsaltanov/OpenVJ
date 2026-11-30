# Stage-2 Control Nodes Design (`ctrl.value`, `ctrl.beat`, `ctrl.smooth`, `ctrl.gate`, `ctrl.switch`)

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`
**Audit ref:** `docs/effects-nodes-audit-2026-11-30.md` §8.1

## 1. Goal

Add the five Priority-1 Stage-2 control-graph nodes:
1. `ctrl.value` (`NodeKind.ControlSource`) — constant/slider scalar source (`value` `-4..4`, default `0.5`).
2. `ctrl.beat` (`NodeKind.ControlSource`) — transport beat-clock generator (`divider`: `1/4..16`, `offset`: `-1..1`) emitting `beat` (`Trigger`), `beatPhase` (`Scalar` 0..1), and `barPhase` (`Scalar` 0..1).
3. `ctrl.smooth` (`NodeKind.ControlProcessor`) — asymmetric one-pole attack/release smoother (`attackMs`, `releaseMs` 0..2000 ms) with first-sample initialization.
4. `ctrl.gate` (`NodeKind.ControlProcessor`) — Schmitt-trigger comparator (`threshold`, `hysteresis`, `invert`) emitting `gate` (`Trigger`) and rising-edge `trigger` (`Trigger`).
5. `ctrl.switch` (`NodeKind.ControlProcessor`) — 2-input scalar router (`a`, `b`, `select`) supporting Gate (`select >= 0.5 -> B`) and Toggle (rising-edge flip) modes plus manual `state` fallback when `select` is unwired.

## 2. Evaluation & Bypass Rules

- All state stays preallocated in `StepState` (`StateA`, `StateB`, `HasAccumulator`, `CycleCounter`) for zero frame-path allocations.
- Bypassing `ctrl.smooth`, `ctrl.gate`, or `ctrl.switch` passes input 0 through (like `ctrl.math`/`ctrl.mix`); bypassing `ctrl.value` or `ctrl.beat` outputs `0f, valid: false`.
- `ctrl.math` and `ctrl.math.*` remain untouched for preset compatibility; `MathAdd..MathDiv` stay immediately before `MathId` per `ControlNodeCatalogTests`.
