# Implementation Plan — из REPORT.md (Round 3)
Владелец: агент. Ветка feat/new-effects. Каждый slice: build+tests → коммит на ветку (push не делаю без подтверждения).

## S1. Auto-degrade бюджет от fps (REPORT §4, L13 P0)
- Controller.SetBudgetMs + BudgetMs query; RenderLoop.ApplyOutputSettings ставит 1000/fps (0→16.67).
- Verify: unit-тесты AutoDegrade (30fps не триггерит на 20мс; 144 триггерит), build+core tests.
- Отложено: ступенчатый DRS 0.85/0.75 (нужен resize таргета — спайк), GPU timestamp-сигнал (спайк).

## S2. Запись: hybrid MP4 live + level cap + пресеты (REPORT §6, L7/L8/L12)
- Live (не Offline) mp4/mov: -movflags frag_keyframe+empty_moov+hybrid_fragmented вместо +faststart (R2: вместе нельзя).
- H.264: -level:v по существующей таблице MfH264SinkWriter.RequiredH264Level (тот же проект), ≤5.2, иначе omit.
- Пресеты: Lossless-ish* → Near-lossless* (yuv420p вместо фейкового 444); добавить High 4K60 MP4/hvc1 вариант.
- Verify: unit-тесты билдера; локальный ffmpeg lavfi smoke hybrid; kill-тест (убить ffmpeg mid-encode → файл открывается).

## S3. Палитра: виртуализация — DEFERRED по данным
- Каталог ~58 строк (41 эффект + 17 контролов): виртуализация выигрыша не даст; смена ItemsControl→ListBox рискует drag/hover-превью без визуальной проверки. Пересмотреть при >200 строк или после профайла.

## Статус
- S1 done ef15293 · S2 done 8b63405 (kill-тест hybrid пройден локально)
- S4: замер дрейфа done (2026-12-17, живьём): **−76.3 ppm** регрессией по 6656 пакетам/66с (endpoint −82.9 — шум квантования пакетов 10 мс). −45.8 мс/10мин; ATSC −45мс ~10 мин тейка. SRC — QUEUED: запись идёт float-путём Output-bus (AudioOutputMixer/AudioStreamSession), не PcmTap; встройка = resampler на record tap у обоих врайтеров + fixture priming MF. Делать отдельным slice после дизайна, не вслепую в live-аудио.

## S4. Дрейф A/V (REPORT §6, L9) — сначала измерение
- Fixture: slope devicePosition vs QPC на loopback пакете; импульсный замер MF priming — проба/лог, без SRC до цифр.
- Полный SRC (Option B) — только после замеров, отдельным slice.

## S5. Документация изменений
- docs/settings-and-recording.md: hybrid, пресеты, уровень — правки по факту кода.

## Явно отложено (не делать сейчас)
GPU timestamp degrade-сигнал, DRS-ступени, spans/perform-mode, MF vcam, Spout, UMP, HDR-путь — требуют спайков/замеров Round 3 или продуктовых решений владельца.
