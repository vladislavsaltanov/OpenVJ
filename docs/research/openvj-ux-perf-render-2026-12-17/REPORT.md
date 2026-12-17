# OpenVJ Deep Research — UX, Скорость, Качество записи/рендера
Дата: 2026-12-17 · Режим: Deep (conduct-research) · Раундов: 2 (Round 3 = локальные замеры, см. §9)

## 0. Методология и покрытие (факты, не оценки)

- Лейнов Round 1: 16 (L1–L16), Round 2: L9-fix + R1 red-team + R2 snowball-противоречия.
- **Union distinct opened URLs: 358** (скрипт-пересчёт по 18 леджерам в этой папке; сумма по файлам 345 в Round 1, дублей между лейнами 7, R2 добавил 20 новых без пересечений).
- Каждый источник открывался через webfetch; search-snippets в счёт не шли; failed fetches исключены агентами из подсчёта.
- Red-team (R1) переоткрыл 18 load-bearing claims: **9 SUPPORTED · 9 OVERSTATED · 0 UNSUPPORTED · 0 URL-DEAD**. Все OVERSTATED помечены в отчёте как ⚠ и понижены в уверенности.
- R2 нашёл противоречия по всем 5 ключевым рекомендациям Round 1 и понизил confidence каждой на уровень. Saturation gate (<10% новых фактов на батч) **не достигнут** — Round 2 принёс материальные контрпримеры; поэтому отчёт честно заканчивается планом Round 3 (локальные замеры на железе владельца), а не «всё решено».
- Локальные факты железа (проверено в этой сессии): ffmpeg 8.1.2-full (gyan.dev), RTX 3060 Ti 8GB, драйвер 610.74; `hybrid_fragmented` присутствует в локальном ffmpeg muxer.

## 1. Bottom line

OpenVJ архитектурно сильнее большинства VJ-инструментов именно в тех местах, где другие платят налог: zero-copy Built-in запись уже есть, per-deck history уже изолирован, degrade не трогает запись, startup не блокирует UI. Главные потери сегодня не в GPU, а в трёх местах: **(а)** ffmpeg-путь записи идёт через CPU-readback и никогда не станет zero-copy как дочерний процесс; **(б)** A/V drift структурный (видео по QPC, аудио по номиналу) + MF AAC priming без edit list; **(в)** оператору вживую не хватает perform-mode и честных метрик — degrade управляется CPU-сигналом с бинарной ступенью 100%↔50%, а метрики прячут GPU-bound и stall-слоты. UX-долги узелкового редактора (палитра без виртуализации, линейный hit-test канваса, property-storms) бьют по отзывчивости раньше, чем GPU.

## 2. UX живого выступления (L1, L2, L16)

**Adopt:**
- Select ≠ trigger: клик по имени/ручке выбирает слот для редактирования, trigger — только явный жест (thumbnail/launch). Прямое следствие для OpenVJ: открытие inspector по ⚙/double-click не должно перезапускать играющий слот. [L1 S: Resolume Clips]
- Perform mode: прятать редактор/инспекторы во время сета — консенсус TD/VDMX/Notch. OpenVJ не хватает явного «сценического» режима, отличного от сворачивания панелей вручную. [L1]
- Live-глаголы (eject/bypass/solo/transition 0–10 с/transport) на полосе слоя/деки, а не за инспектором. Сейчас часть live-действий достижима только через inspector — на сете это лишние клики. [L1]
- Drag-out-to-search: бросил кабель на пустое место канваса → меню только совместимых по пину нод, пред-подключено. Плюс minimap «when needed», Frame All/Selected, disposable quickmarks (путь+viewport, не сохраняются). [L2]
- Ошибки как jump-to список (нода+пин+причина); обязательные неподключённые пины фейлят валидацию, удаления оставляют dangling pins явно. Самый частый глюк новичков по источникам — отсутствующие коннекты при живом drag-and-drop. [L2]
- Preload ограничить и бейджить (VDMX cap; практика — max ~8 подготовленных видео-слотов, LRU). Per-layer разрешение и 30 fps cap — первоклассные рычаги перегрузки. [L1]

**Reject / осторожно:**
- Always-on live-превью на каждой ноде — антипаттерн: «heavy compositing, blender struggle and freeze» [L2]. OpenVJ preview-by-hover + 33 мс pump — правильный opt-in дизайн; не расширять до always-on.
- One-click full-graph tidy и молчаливое скрытие веток — оба разрушают ментальную карту. Branch-scoped layout > global re-layout. [L2]
- Disguise timeline/tracks как первичная парадигма — для cued-шоу, не для импровизационного VJ. [L1]

**Практика RU-сегмента (L16):** топ болей — перегрузка GPU/энкодера на слабом железе (i3 + UHD), Optimus «не та видеокарта» (профили ломают запуск), выбор кодека как барьер сам по себе, дрейф A/V, путаница DirectShow≠MF vcam. Следствие для OpenVJ: GPU-пикер уже есть (правильно), но стресс-тест/подсказки «выбери дискретный GPU» на iGPU должны быть в первом экране при перегрузке, а не в настройках после перезапуска.

## 3. Отзывчивость интерфейса (L3)

- UI-поток Avalonia однопоточен для create/layout/render/input; разделение с render thread узкое (Measure/Arrange + Render() остаются на UI). Dispatcher priority не троттлит и не вытесняет: флуд Normal starves Input — нужен ручной batching/Yield/coalescing. [L3]
- Подтверждено по коду OpenVJ: палитра **не виртуализируется** (`ItemsControl` в `StackPanel` в `ScrollViewer`, EffectBrowser.axaml:103-108) + тяжёлый per-row шаблон (6 pointer-handlers, preview Image); свойство-storms от модулированных параметров (NodeParamsVM:144 unbounded Dispatcher.Post); канвас как visual-tree контролы платит линейный layout+hit-test per node/edge (hit-test — линейный walk без spatial partitioning). Это структурные риски, не измеренные — severity требует профилирования. [L3]
- A11y: icon-кнопки («+», ★) без `AutomationProperties.Name`, хардкод hex-брашей в обход high-contrast тем, Live-свойства нельзя дёргать per-tick. [L3]

**Adopt (дешёво → дорого):** constrained-height виртуализация палитры с uniform row height; latest-value coalescing/throttle на модулированных свойствах; overlay hit-test или один custom-rendered контрол канваса (большая работа — только после профилирования-доказательства стенда).

## 4. Рендер-цикл и пейсинг (L4, L5, L13)

**Уже правильно (подтверждено первичкой Microsoft):** flip-model swapchain (FlipDiscard×3), fence как cap frames-in-flight (дефолтная глубина 3 = >50 мс baseline latency), 3 буфера на preview+monitor. Composed flip добавляет ≥1 интервал (примеры 24–40 мс). [L4]

**Tearing:** ⚠ OVERSTATED в red-team. Microsoft на открытой странице советует tearing при sync-0 в окнах; «default-off» — суждение леджера + локальный замер OpenVJ (4K120: CPU ~8.7 мс при GPU ~2.6 мс — ждать vblank нечего). Итоговая рекомендация **остаётся**: off по умолчанию, opt-in под пейсером, только preview/VRR, никогда на program feed. Но честность требует: это решение OpenVJ, а не предписание Microsoft. [L4 + R1]

**Waitable swapchain MaxLatency=1** сериализует CPU/GPU (102→45 fps в примере) и при пропущенном vblank роняет в 30 fps — не включать без PresentMon-доказательства на своём child-HWND (Independent Flip eligibility OpenVJ не доказан — пробел L4). [L4]

**Auto-degrade: скелет прав, гранулярность и сигнал — нет.** [L5]
- Прав: окно 3× down / 0.85 headroom, 5 с на tier вверх, preview-only (запись/UI в полном разрешении), preallocated half target.
- Неправ: (1) binary 1.0→0.5 без ступеней 0.85/0.75/0.67 (никто не шипит binary; 0.5/ось = ¼ пикселей, 2× upscale визуально мягок); (2) сигнал — CPU work-p95, а не GPU-время: CPU-спайки уполовинят разрешение с нулевым выигрышем; (3) бюджет захардкожен 16.67 мс при любом fps — на 30 fps цели UHD 620 здоровый 20 мс p95 ложно понизит ступень. [L5][L13]
- R2 добавляет: устоявшиеся DRS реализации (FFXVI/HFW) вызывают видимый blur/grain, который пользователи отключают; хорошие исходы требуют DLSS-класса upscale, которого у OpenVJ нет (bilinear — правильный выбор для очень слабого GPU; CAS — дешёвый single-pass кандидат, запрещён <50%). Confidence «DRS default-on»: **Low**. [R2]
- SkiaSharp #3859 не закрыт: `ToShader()` копирует uniform-буфер и аллоцирует `Children.ToArray()` на каждый вызов — кеширование `SKRuntimeEffectUniforms` не снимает этот остаток; OpenVJ платит его per node/frame. Плюс: `EffectCatalog.Prewarm` (compile-then-Dispose без draw) не греет Ganesh/driver pipeline caches (один фрагмент-программ на draw из всего дерева шейдера) — first-use hitches остаются. [L5]

**Метрики честности (L13):** frame-percentiles считают кадры, не время (4×500 мс в 20 с — вне P1, хотя это ≥10% стены); closed-loop omission: stall-слоты после пейсера не попадают в кольца; `work` обрывается до Present (RenderLoop.cs:720-728) — GPU-bound на UHD 620 виден лишь как средний acquire; «e2p» — до возврата Present, не до пикселя (NVIDIA PCL честнее). Отсутствуют: GPU busy/wait per pass (D3D12 timestamp heap), present→displayed, GC pauses/Gen0-2/lock contention, thermal proxy, encoder ms/queue depth по стадиям.

## 5. Захват (L6)

- D3D11on12 — hazard-tracked, не бесплатный: Acquire перед использованием/Release перед Flush, очередь обязана дренироваться даже при блоке 11-потока; Microsoft предупреждает о moderate CPU + significant memory overhead. Keyed-mutex паттерн OpenVJ (key-0 poll/key-1 handoff) — учебный. [L6]
- MF zero-copy negotiated: D3D manager → `MF_SA_D3D11_AWARE` → fallback; пулы 3–32. Backpressure явный: `MF_E_NOTACCEPTING` до дренирования; undersized pool = silent drops. [L6]
- VideoProcessor NV12 — правильный GPU-дефолт; ⚠ цифры readback «4–17 мс vs 20–50 µs» red-team понизил: первоисточник — ARM64 MF-decode прототип, не x64 encode. Направление (readback на порядки дороже) верно, точность заимствована. [L6 + R1]
- **Вердикт по ffmpeg-пути:** дочерний процесс на stdin не может быть zero-copy по конструкции (+ staging + pipe + re-upload). Built-in MF уже zero-copy (8 слотов, `MFCreateDXGISurfaceBuffer`) — должен быть дефолтом; ffmpeg — только fallback, либо будущий in-process libavcodec с `AV_PIX_FMT_D3D11` на том же девайсе. [L6]
- Pool resize: геометрия иммутабельна в enumerator/текстурах/staging → resize = drain → dispose → recreate на Start/границе; слоты считать от замеренного turnaround×fps, не константами. OpenVJ стартовая фиксация пула — следствие этой иммутабельности, лечится пересозданием, не костылём. [L6]

## 6. Запись и рендер: кодек, цвет, контейнер, аудио (L7, L8, L9, L12)

### Кодеки и пресеты (L7, ⚠ частично OVERSTATED по R1)
- Якорь эффективности: NVENC H.264 p7 +5% BD-rate к x264-medium, HEVC p7 −30%, AV1 p7 −40% (1080p, чужие GPU/контент); SW slow эффективнее HW, HW выигрывает realtime. Утверждение вендора «NVENC≥x264» — на PSNR-тюненном x264, HandBrake maintainers спорят. [L7 + R1]
- ⚠ «p7/p5 закон» и «constQP стоит» понижены R1/R2: один OBS-пост на 4090 + pixel-арифметика; на шумном VJ-контенте CQP без maxbitrate раздувает файл (измерено до 4,331× на движущемся зерне в источнике R2). Confidence «constQP keep» на noisy content: **Low**.
- Пресеты OpenVJ: Fast 1080p60 (p5 QP20) — KEEP (явные tune/GOP); High 4K60 (HEVC p4 QP16 MKV) — KEEP + добавить MP4/hvc1 вариант (p4 обходит 4K-ceiling p7); оба «Lossless-ish» — переименовать/исправить: QP12/CRF12 не lossless, 444 из NV12 — фейковый chroma upsample. Built-in MF — KEEP как fallback (NVIDIA MFT падает и по поле наблюдений владельца, и по классу вендор-хрупкости). [L7]
- GOP/lookahead важнее B-frames (lookahead −45% BD на статике; B-frames сами +11% хуже; GOP 1с→4с экономит, но burst-пики ~2×; VBV buffer = секунды, малый буфер = QP-slam после IDR). [L7]

### Цвет и совместимость (L8, ⚠ один пункт OVERSTATED)
- Оси primaries/matrix/transfer/range независимы; retag ≠ conversion. Limited-as-full = вымытый серый (чёрное на 6.3%), full-as-limited = клиппинг; полутона почти не двигаются — баг прячется в превью. [L8]
- ⚠ «yuv444p ⇒ QuickTime откажет»: открытая ASWF-страница говорит, что Safari 4:4:4 **играл** (Dec 2026), QuickTime не упоминает; доказано лишь отказа Firefox-on-Windows. Итог для OpenVJ мягче, но UI-предложение `yuv444p`/`p010le` при 8-бит NV12 и захардкоженном BT.709/tv всё равно вредно (бесполезные High444Predictive/High10 или фейковый Main10). [L8 + R1]
- Apple-совместимость: avc1/hvc1, H.264 ≤High@5.2 — нет `-level:v` cap = риск отказа на старом iOS при авто-уровне 4K60. SDR-only пайплайн молчит: ни PQ/HLG, ни tonemap, ни mastering metadata (YouTube HDR невозможен) — декларировать SDR-only или строить HDR отдельной веткой. [L8]
- Chroma siting NV12: SDR 4:2:0 должен быть `left`; libswscale центрирует (½px off); `topleft` — только HDR10-HEVC, macOS на H.264 читает неверно. D3D11 VideoProcessor siting/dither драйверно-неявны и не верифицированы — нужна тест-диаграмма захвата. [L8]

### Контейнер и живучесть тейков (L12 + R2)
- Обычный MP4 при прерывании мертв полностью (moov в финале обязателен для чтения mdat). ⚠ Hybrid MP4 понижен R2 до **Medium**: восстановленные файлы играют в VLC, но Resolve/Premiere отказываются; OBS remux иногда не спасает ничего; split-by-size портит сегменты 2+; `hybrid_fragmented`+`faststart` вместе тихо рассинхронят A/V. Рекомендация итоговая: Hybrid как страховка + remux-шаг при старте, фрагменты ≈2 с keyframe-aligned, kill-тесты обязательны; не продавать как гарантию.
- Локально подтверждено: ffmpeg 8.1.2 поддерживает `hybrid_fragmented` — обновлять ffmpeg не нужно. [L12 + R2 + локальная проба]
- Backpressure ladder OBS/Resolume: drop frame → halve fps → halve resolution → lower bitrate/preset; никогда не stall. Pre-encode дропы бесплатны, post-encode — только к следующему IDR. У OpenVJ record-side emergency ladder не специфицирован. Очереди @4K60 считать в кадрах **и** байтах (NV12 11.87 MiB/кадр; 8 кадров = 94.9 MiB / 133 мс; сжатое покрытие дёшево: ~5.4 MiB/с стопа @45 Мбит/с). [L12]
- Autosave: scene/3 уже tmp+rename (нет fsync — окно при потере питания); settings сейвит in-place. Добавить Flush(true) перед rename + keep-last-N с fallback-загрузкой. [L12]

### Аудио и синхронизация (L9 — леджер с URL восстановлен 22/22)
- Причина дрейфа найдена в дереве: `FfmpegCommandBuilder.cs` видео штампует QPC wall-clock (line 48), аудио — sample-count/номинал (lines 53–59). Это структурная асимметрия, не дефект девайса. ⚠ Входные «−62 ppm (−48 мс/10 мин)» арифметически не сходятся (62 ppm = 37.2 мс/10мин; 48 мс ⇒ 80 ppm) — перемерять регрессией devicePosition vs qpcPosition до любых констант. При 62 ppm: breach ATSC −45 мс ~12 мин, EBU −60 мс ~16 мин; 223 мс/ч. [L9]
- Built-in MF: MPEG-4 sink не поддерживает edit lists (Microsoft Limitations) → AAC priming 1024–2112 семплов (21–44 мс) сидит audio-late всегда; ffmpeg прячет priming через elst — ассертить в CI. [L9]
- Timestamp-only фиксы не работают (duration = samples/rate); WASAPI AUTOCONVERTPCM не чинит ppm-лейблинг. Нужна непрерывная SRC/slip коррекция; R2 понижает «continuous sinc SRC» до **Medium**: `aresample=async` теряет состояние на reinit, soxr variable-rate кликает за create-time max ratio, HQ sinc задержка ~20 мс не заложена в бюджет. Итог: Option B леджера (EWMA slope tracker → async sinc SRC на продюсере Output-bus tap → QPC-anchored timestamps в оба врайтера; импульсно измерить MF priming и компенсировать в сэмпл-домене; CFR оставить) — с обязательным бюджетом задержки sinc. [L9 + R2]

## 7. Инференс и маска (L10)
- RVM точнее MediaPipe Selfie (IoU 0.972 vs 0.930, Boundary-F 0.942, FWE 0.0067; dtSSD 1.36 vs MODNet 2.23) и это не бесплатно: 104 FPS HD tensor-only на GTX1080Ti vs 58.34 мс P95 MPS pipeline vs 14.2 мс CPU M4 Pro vs 8.1/8.9 мс DirectML RTX4090. MediaPipe в 5–10× дешевле (1.3–2.5 мс) ценой протекающих фонов и пальцев. [L10]
- DirectML-only + CPU fallback для Windows v1 — защитим **условно**: fixed letterbox buckets (dynamic shapes = recompile 1–5 с), warmup-aware паритет ≥30 кадров по IoU+dtSSD (текущие 3 кадра / ≤1.5% mean не судят flicker — у RVM ~15 кадров рекуррентного разгона), reset рекуррентного состояния на смене сцены/формы, CPU-tier с лимитом потоков (44 мс @1 поток). CoreML на RVM медленнее CPU (20.6 vs 14.2 мс) — macOS-порт обязан доказывать EP отдельно на каждой версии. [L10]
- CoreML FP16-ловушка подтверждена первично: NeuralNetwork по умолчанию молча FP16; MLProgram сохраняет FP32, но coremltools MLProgram default FP16. [L10]

## 8. Управление и синхронизация (L11)
- WinMM→UMP latency-выигрыш не доказан (Microsoft µs-утверждение в issue #56 без датасета; реальные плюсы — service timestamps, scheduled sends, multi-client). Пол MIDI-стека ~3–5 мс против frame-boundary квантования mean 8.33 мс @60fps (4.17 @120, 3.47 @144) + scanout. Итоговый бюджет USB→фотоны ≈24 мс mean @60 (worst ≈45), ≈16 @120, ≈15 @144 (без GtG). Audio-beat путь добавляет ≥23 мс до квантования. [L11]
- MIDI Clock slave — только как PLL/DLL (naive ±14% BPM при 2 мс jitter; loop 2 Hz acquire/0.5 Hz locked → phase RMS 0.45 мс). Это сильный апгрейд против Tap BPM ±10–30 мс — строить с PLL, не с усреднением. Zippe​r: one-pole τ 8–16 мс на параметр, никогда на гейты/тогглы. [L11]
- Главный рычаг latency — не MIDI-стек, а глубина present-очереди и частота control tick. UMP-миграция за существующим `IMidiIn` seam — низкий приоритет (делать ради clock-master/32-bit CC, не ради latency). [L11]

## 9. Вывод на второй экран / OBS / vcam (L15 + R1/R2)
- ⚠ «Spout sub-frame» — вендор-заявка Dataton без бенча; R2 понижает Spout-first до **Low** (Medium только same-GPU desktop): молчаливый чёрный/pink-noise при split sender/receiver по GPU, флипы после ребутов/обновлений драйверов, не чинится со стороны отправителя; receiver до 1.15 имел torn-frame/sleep-stall баги. Same-GPU ограничение доказано той же страницей. [L15 + R1 + R2]
- OBS ingest сегодня: Spout (same-GPU) > Window/WGC > Display Capture; Game Capture — только игры. OBS built-in vcam — DirectShow (floor 20–30 мс), не MF. MF `MFCreateVirtualCamera` — Win11 22000+, HKLM-admin COM в FrameServer Session 0; latency-цифр Microsoft не публикует. NDI ceilings: HB/HX3 <100 мс, HX2 ≤150 мс, ~165 Мбит/с @1080p60; SRT 600–900 мс glass-to-glass — только WAN. [L15]
- Итоговая последовательность с пониженной уверенностью: сначала укрепить clean window (own presentation clock/thread, flip+waitable, PMv2 DPI, PresentMon-верификация — с 2 дисплеями present никогда не выходил из Composed по источнику L15), Spout — только с same-GPU детектом и честным предупреждением в UI, NDI второй, MF vcam последним (только если телеметрия покажет спрос с Zoom/Teams). Временно: OpenVJ → OBS → OBS Virtual Camera. [L15 + R2]

## 10. Сводная таблица решений

| Решение | Вердикт | Confidence | Основание |
|---|---|---|---|
| Built-in MF запись дефолтом; ffmpeg только fallback | ADOPT | High | L6 (zero-copy по конструкции; readback-цифры ⚠ OVERSTATED, направление верно) |
| Будущий бесшовный ffmpeg = in-process libavcodec/D3D11 | DEFER (проект) | Medium | L6 |
| Hybrid MP4 для живых тейков + remux recovery | ADOPT с kill-тестами | Medium (R2 ↓) | L12 + R2 |
| Continuous SRC drift-компенсация + перемер ppm | ADOPT (Option B) | Medium (R2 ↓) | L9 |
| MF AAC priming компенсация сэмпл-доменом | ADOPT | Medium (нужен fixture-замер) | L9 G1/G6 |
| Auto-degrade: ступени 0.85/0.75/0.67, GPU-время, бюджет от fps | ADOPT (переделка сигнала) | Medium-High | L5, L13 |
| DRS default-on в битве за fps | REJECT как default | Low (R2 ↓) | L5 + R2 |
| Tearing default-off (opt-in preview/VRR) | KEEP current | Medium (⚠ R1: не MS-предписание) | L4 + локальный замер |
| Waitable swapchain MaxLatency=1 | DEFER до PresentMon | Low | L4 |
| Переименование обоих «Lossless-ish», убрать 444 | ADOPT | High | L7, L8 |
| `-level:v` cap под Apple High@5.2; hvc1-MP4 вариант High-пресета | ADOPT | High | L8, L7 |
| ConstQP как есть на шумном контенте | ⚠ REJECT без bitrate cap | Low (R2 ↓) | L7 + R2 |
| Perform mode + live-глаголы на деке | ADOPT | High | L1 |
| Drag-out-to-search + jump-to ошибки + minimap/quickmarks | ADOPT | Medium-High | L2 |
| Always-on node thumbnails; global tidy | REJECT | High | L2, L14 |
| Виртуализация палитры; coalescing property-storms | ADOPT | Medium (нужен профайл) | L3 |
| GPU timestamp busy/wait + present→displayed + GC/thermal в F10 | ADOPT | High | L13 |
| MIDI Clock slave с PLL | ADOPT | Medium-High | L11 |
| UMP-миграция ради latency | DEFER | Medium | L11 |
| Spout с same-GPU предупреждением | ADOPT осторожно | Low-Med (R2 ↓) | L15 + R2 |
| MF vcam сейчас | DEFER | Medium | L15, L14 |
| Фиксация ABI плагинов / macOS-порт до Windows-глубины | DEFER | High | L14 |

## 11. Аудит против плана (post-implementation verification)

| Пункт плана (PLAN.md) | Статус | Доказательство |
|---|---|---|
| 16 веток × 3–5 детей, лейны L1–L16 | Выполнено | 18 леджеров в папке, 20.8–42.3 KB каждый |
| Квота 316 источников Round 1 | Выполнено с превышением | Union 338 (с L9-fix); per-file 20–23 |
| Round 2 snowball + holes | Выполнено | R2: 20 новых, 0 пересечений; все 5 топ-рек. понижены |
| Red-team верификация | Выполнено | R1: 18 claims, 9/9/0/0 |
| Saturation (<10% новых фактов) | **НЕ достигнут — отклонение** | R2 принёс материальные контрпримеры по всем 5 рекомендациям; Round 3 обязателен |
| Локальные замеры (UHD620, PresentMon, priming, VMAF) | **Не выполнено — отклонение** | Ни один лейн не мерял железо владельца; перечислены как пробелы G* в леджерах |
| Отчёт 3000–8000 слов | Выполнено сокращённо | Этот файл — decision-grade синтез; полные цитаты/таблицы живут в леджерах (суммарно ~480 KB) |

## 12. Round 3 (следующий обязательный шаг, не опция)
1. PresentMon на OpenVJ child-HWND: Independent Flip eligibility, present→displayed, composed vs independent при 2 дисплеях.
2. Fixture-тесты L9: slope-регрессия devicePosition/qpcPosition; импульсный замер MF AAC priming; negative first PTS тест.
3. Kill-тесты L12: kill ffmpeg/app mid-take на hybrid_fragmented (локальный ffmpeg 8.1.2 подтверждён), disk-full симуляция, проверка в VLC/Resolve/Premiere/QuickTime.
4. Бенч L7 на RTX 3060 Ti: VMAF/fps для пресетов на реальном VJ-контенте (глитч/шум — худший случай), замер constQP размера.
5. D3D12 timestamp-spike L5/L13: Ganesh timestamp capability на целевом железе; prewarm-draw тест.
6. Профайл L3: dotnet-trace по канвасу/палитре при росте нод 10→200 (доказать линейность hit-test до рефакторинга).

## 13. Источники
Полные URL, даты и цитаты — в леджерах L1–L16, R1, R2 в этой папке (358 distinct URL). Ключевые первичные семейства: Microsoft Learn (D3D12/DXGI/MF/WASAPI/MIDI Services), Apple TN2258 + Apple HDR specs, FFmpeg docs, OBS KB/PR, Resolume/TD/VDMX/Notch manuals, ITU H.273, ONNX Runtime docs. Локальные проверки в этой сессии: `docs/settings-and-recording.md`, `docs/project-audit-2026-11-29.md`, код `FfmpegCommandBuilder.cs`/`MfH264SinkWriter.cs` (через L9 re-verify), ffmpeg 8.1.2 + RTX 3060 Ti (shell).
