# `ctrl.combine` Dynamic Operation Stack & Live Signal Readout Design

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`

## 1. Goal

Replace the static 12-slider wall on `ctrl.combine` («Комбайн сигналов») with a clean modular operation stack:
1. Starts clean with zero clutter (`0` steps by default).
2. Clicking **`+ Операция`** adds ordered signal operations (`Умножить`, `Сложить`, `Вычесть`, `Делить`, `Сглаживание`, `Ограничить`, `Инверсия`, `Порог Gate`) — including chaining multiple operations in sequence.
3. Live numeric readouts show the real-time **input value(s) -> value after each step -> final output value** inside the inspector popup, plus a live numeric readout on control node cards on the canvas.

## 2. Core & Control Model (`ControlNodeCatalog` + `ControlGraphEvaluator`)

- `ctrl.combine` parameters:
  - `op` (`Enum`, `"Режим входов"`, default `0`: `Sum`, `Average`, `Multiply`, `Min`, `Max`, `Subtract`)
  - `stepCount` (`Float`, `"Шаги"`, `0..6`, default `0`, step `1`)
  - `step0..step5` (`Color`, `"Шаг 1..6"`, default `(0, 1, 1, 1)`, min `-10`, max `2000`, step `0.01`):
    - `X` = `CombineStepOp` (`0=Multiply`, `1=Add`, `2=Subtract`, `3=Divide`, `4=Smooth`, `5=Clamp`, `6=Invert`, `7=Gate`)
    - `Y` = `Arg1` (multiplier / operand / smoothMs / min / gateThreshold)
    - `Z` = `Arg2` (max for Clamp)
    - `W` = `Enabled` (`>= 0.5` active, `< 0.5` bypassed)
- `StepState` holds a fixed inline 6-float smooth buffer (`[InlineArray(6)]`) + 6-bit initialized mask so Smooth steps stay 100% zero-allocation on the render thread.
- Outputs stay `out` (`Scalar`) and `gate` (`Trigger`: last Gate step output, or `result >= 0.5f`). Bypassing the node passes `in0` through to `out` and clears `gate`.

## 3. UI (`NodeParamsViewModel`, `NodeParamsPopup`, `NodeViewModel`, `NodeCard`)

- **Dedicated `CombineRackViewModel` inside `NodeParamsViewModel`** when `node.EffectId == ControlNodeCatalog.CombineId` (hides the generic parameter list):
  - **Live Telemetry Header:** shows incoming signal value(s) (`Вход: 0.48` or `In 1: 0.48 · In 2: 0.25`) and actual live engine output (`Выход: 0.96  ·  Gate: 1`) updated every inspector tick from `ControlPortLevels`.
  - **Input Combine Mode** (`Sum / Average / Multiply / Min / Max / Subtract`) — compact selector at top.
  - **Operation Stack (`ObservableCollection<CombineStepViewModel>`):**
    - Each row shows `#`, operation title, only the parameter control(s) that op needs (slider + numeric readout for `× / + / − / ÷ / Smooth / Gate`; `Min` & `Max` for `Clamp`; none for `Invert`), **live post-step preview value (`→ 0.96`)**, enable toggle, move up/down (`↑`/`↓`), and remove (`✕`).
    - **`+ Операция`** button opens a clean flyout/menu of the 8 operations (disabled once 6 steps are added).
  - Edits sync to both `node.Params` (`onParamChanged` for presets) and engine `SetParam` commands (`FrameCommand` pairs for `(X, Y)` and `(Z, W)`).
- **Canvas Card Readout (`NodeViewModel` + `NodeCard.axaml`):**
  - Display a compact monospace `LiveSignalText` (e.g. `0.84`) beside the control meter bar on control nodes so output values are visible directly on the canvas too.
