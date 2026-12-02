# `ctrl.combine` & Canvas Node Menu UX Design

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`

## 1. Goal

1. Add a universal 4-input signal combiner & conditioner node (`ctrl.combine`, «Комбайн сигналов») so VJs can combine, scale, bias, smooth, invert, clamp, and gate up to four control signals in a single node.
2. Clean up the canvas right-click / `+ Узел` menu ([NodeCanvas.axaml.cs](file:///e:/OtherProjects/OpenVJ/src/OpenVJ.Desktop/Ui/NodeCanvas.axaml.cs)) from a flat 21+ item dump into organized submenus plus an inline `Tab` Quick-Search node picker positioned at the cursor.

## 2. `ctrl.combine` Specification (`OpenVJ.Core` + `OpenVJ.Control`)

- **Kind:** `NodeKind.ControlProcessor`
- **Inputs (4):** `in0` (`Вход 1`), `in1` (`Вход 2`), `in2` (`Вход 3`), `in3` (`Вход 4`) — all `PortKind.Scalar` (accepts Scalar & Trigger).
- **Outputs (2):** `out` (`Выход`, `PortKind.Scalar`), `gate` (`Gate`, `PortKind.Trigger`).
- **Params:**
  - `op` (`Enum`, `"Операция"`, default `0`): `Sum`, `Average`, `Multiply`, `Min`, `Max`, `Subtract (1-2)`
  - `gain0..gain3` (`Float`, `"Множ. 1..4"`, default `1`, `-2..2`, step `0.05`)
  - `bias` (`Float`, `"Сдвиг"`, default `0`, `-2..2`, step `0.01`)
  - `smoothMs` (`Float`, `"Сглаживание (мс)"`, default `0`, `0..1000`, step `5`)
  - `clamp` (`Toggle`, `"Ограничить"`, default `false`)
  - `outMin` (`Float`, `"Мин"`, default `0`, `-4..4`, step `0.05`)
  - `outMax` (`Float`, `"Макс"`, default `1`, `-4..4`, step `0.05`)
  - `invert` (`Toggle`, `"Инверсия"`, default `false`)
  - `gateThreshold` (`Float`, `"Порог Gate"`, default `0.5`, `0..1`, step `0.01`)
- **Evaluation:** Collects wired inputs scaled by `gain0..3` (if 0 inputs wired -> `out = (0, false)`, `gate = (0, false)`), combines per `op`, adds `bias`, applies optional exponential smoothing (`smoothMs > 0.5`), optional `invert` (`1 - x`), optional `clamp`, emits `out` and `gate` (`x >= gateThreshold ? 1 : 0`). Bypass passes `in0` through to `out` and clears `gate`.

## 3. Canvas Context Menu & Quick-Search UX (`OpenVJ.Desktop`)

- **Hierarchical `MenuFlyout`:**
  - Top item: `Быстрый поиск... (Tab)` (opens inline search overlay at cursor/anchor)
  - `Медиа ▸`: Камера 1, Камера 2 (фон), Видеофайл...
  - `Эффекты ▸`: submenus per `EffectCategory` (Генераторы, Глитч, Feedback, Стилизация, Маска) populated from `NodeCanvasViewModel.Catalog` (`IsVisible` only, excluding `core.merge`)
  - `Композитинг и выход ▸`: Объединение (Merge), Выход (Output)
  - `Сигналы ▸`:
    - `Комбайн сигналов` (top featured universal node)
    - `Источники ▸` (`ctrl.value`, `ctrl.beat`, `ctrl.sine`, `ctrl.random`, `ctrl.audio_in`, `ctrl.midi_in`)
    - `Обработка ▸` (`ctrl.smooth`, `ctrl.gate`, `ctrl.switch`, `ctrl.audio_react`, `ctrl.mix`)
    - `Математика ▸` (`ctrl.math` first, separator, then `ctrl.math.add/sub/mul/div`)
- **Inline Quick-Search Overlay (`NodeQuickSearchViewModel` + `NodeCanvas.axaml`):**
  - Triggered via `Tab` key on canvas (at last pointer position or viewport center) or from the context menu.
  - Pure `NodeQuickSearchViewModel` in `OpenVJ.Desktop/Ui/` (unit-testable in `OpenVJ.Tests`): filters entries across title, `id`, and group tag; prioritizes prefix matches over substring matches; tracks `SelectedIndex` (`MoveSelection`, `MoveUp`/`MoveDown`).
  - While the quick-search box is open, canvas shortcuts (`H`, `Delete`) do not hijack text input; `Enter` adds the selected node at the target scene position, `Esc` or clicking the backdrop closes it.
