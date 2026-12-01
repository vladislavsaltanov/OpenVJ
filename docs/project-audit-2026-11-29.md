# Аудит OpenVJ — 2026-11-29

> **Reason for existence:** зафиксировать подтверждённые дефекты, расхождения со спецификацией и архитектурный техдолг одним документом, чтобы исправления и macOS-порт начинались с известных проблем, а не с повторного аудита.

## 1. Резюме

- Ветка: `feat/phase1-mvp`.
- HEAD на момент аудита: `11a3e47`.
- Проект уже не greenfield: реализован Windows MVP с DAG, эффектами, Canvas, A/B-деками, MIDI/аудио-модуляцией, пресетами, импортом, записью и оффлайн-рендером.
- Debug и Release сборки проходят: 0 ошибок, 10 предупреждений.
- Тесты Debug и Release: 491 passed, 0 failed, 0 skipped.
- Главный вывод: ядро модульное, но desktop composition root и платформенный слой сильно связаны с Windows. Полный Phase 1 DoD и cross-platform parity ещё не закрыты.
- Аудит верифицирован независимыми read-only агентами и повторным прогоном сборки 2026-11-29: все дефекты реальны; последствия P0-01 и P2-07 уточнены (частично подтверждены), P2-05 недооценён; §4–§6 подтверждены. Цифры build/test воспроизведены.

Связанные документы:

- `specs/tech-architecture/tech-stack.md` — карта текущего стека и архитектуры.
- `specs/IMPACT_LATEST.md` — blast radius macOS-адаптации.

## 2. Границы проверки

Проверено:

- solution/project dependencies;
- scene/control graph, scheduler, presets и migration;
- render loop, Skia backend, D3D11on12 bridge и capture;
- recording/offline render;
- UI composition root;
- CI, architecture tests и build/test результаты;
- расхождения между кодом, `docs/spec-v2.2.md`, `AGENTS.md` и `.pi` handoff.

Не проверено:

- живой запуск UI и GPU;
- реальная камера, MIDI-контроллер и Media Foundation encoder;
- macOS/Metal, Android и virtual camera;
- производительность на M5 и UHD 620;
- качество реальных segmentation weights.

## 3. Подтверждённые дефекты

### P0-01 — SetParam/SetBypass удаляют ControlEdges

**Доказательство:**

- `src/OpenVJ.Control/Banks/DeckPair.cs:362-366` вызывает `SceneGraph.Create(copy, graph.Edges)` без `graph.ControlEdges`.
- `src/OpenVJ.Desktop/Ui/SceneEdit.cs:23-26` делает то же самое при вставке ноды в граф без output.

**Сценарий отказа (уточнён верификацией):**

1. Пользователь создаёт modular control cable.
2. Меняет параметр или байпас видео-ноды через UI/MIDI; `StageEdit` клонирует граф без `ControlEdges`.
3. Live-модуляция при этом **не исчезает сразу**: скомпилированный control-план живёт в `ModulationMatrix`/`ControlGraphEvaluator` до следующего полного `Load`.
4. Реальный вред: `ControlEdgesEqual` становится false, и следующий жест на канвасе уходит в `TryUpdateControlEdges`, который применяет канвас целиком. Параметры/bypass на канвасе устарели (`SceneEdit` не имеет param-пути), поэтому следующая param-правка через `ApplyNodeEdits` пишет stale-значения — правки тихо откатываются, а `SetRoutes` сбрасывает фазы LFO/envelope.
5. Отдельно в `SceneEdit`: после удаления единственного output (это разрешено) `AddEffect` идёт в no-output ветку и теряет все control edges; `SceneChanged` → полный `Load` — модуляция теряется по-настоящему, включая сохраняемый пресет.

**Исправление:** передавать `graph.ControlEdges` во всех двухаргументных вызовах `SceneGraph.Create` и добавить regression-тесты для `SetParam`, `SetBypass` и `InsertBeforeOutput` без output.

**Покрытие:** `DeckPairTests` не содержат сценариев с `ControlEdges`; `SceneEditTests` вообще не тестирует `InsertBeforeOutput`.

### P1-02 — У A/B-дек общее feedback-кольцо

**Доказательство:**

- `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs:41-44` хранит один `HistoryRing`.
- `src/OpenVJ.Control/Banks/DeckPair.cs:274-313` рендерит обе деки через один `IRenderContext`.
- `src/OpenVJ.Desktop/Rendering/RenderLoop.cs:398-401` коммитит в ring финальную композицию, а не результат конкретной деки.

**Последствие:** при активном кроссфейдере feedback-эффекты A и B читают предыдущий смешанный кадр (затрагивает только `framesAgo >= 1`). При переключении на спящую деку возможен хвост картинки другой деки; ring нигде не сбрасывается при sleep. Это прямое нарушение спеки: §6.2.4 (`spec-v2.2.md:283`) требует «кольцо истории текущей деки», §12.3 (`:111`, `:780`) — чтобы спящая дека освобождала своё кольцо. Тот же общий ring используется и в offline-пути (`RenderLoop.cs:1064`).

**Исправление:** сделать history deck-scoped либо явно изменить семантику в спецификации и зафиксировать её тестами (сейчас нет ни одного теста на изоляцию history между деками и на освобождение ring при sleep).

### P1-03 — Teardown может освободить GPU под живым render thread

**Доказательство:**

- `src/OpenVJ.Desktop/Rendering/RenderLoop.cs:301-318` ждёт render thread максимум 2 секунды и затем продолжает disposal.
- `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:637-659` после `RenderLoop.Dispose` освобождает backend, bridges и swapchain.

**Сценарий отказа:** render thread завис в GPU/кодеке дольше двух секунд; UI продолжает teardown; native объекты уничтожаются пока поток ещё может к ним обращаться.

**Последствие:** native crash, use-after-dispose, повреждение GPU state. Дополнительно: результат `Join(2000)` игнорируется, затем `Dispose()` уничтожает `_stopSignal`; переживший поток упадёт на `while (!_stopSignal.IsSet)` с `ObjectDisposedException` вне try/catch — падение процесса возможно даже без native UAF. Guard'ов нет: `_disposed` не проверяется внутри `Run()`.

**Исправление:** не продолжать destruction без подтверждённого завершения render thread. Нужен fail-safe с bounded wait, проверкой результата join, диагностикой и безопасным отказом от дальнейшего teardown либо гарантированным механизмом остановки.

### P1-04 — Запись нарушает zero-copy и allocate/copy каждый кадр

**Доказательство:**

- `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:346-350` выделяет pinned CPU frame buffer.
- `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:374-385` выполняет второй GPU pass, readback и CPU encode.
- `src/OpenVJ.Platform.Win/Capture/D3D11On12Bridge.cs:366-419` копирует GPU texture в staging и row-by-row в CPU.
- `src/OpenVJ.Platform.Win/Encode/MfH264SinkWriter.cs:162-173,326-364` выделяет новый MF buffer и копирует кадр в него.

**Статус:** это документированный обход конкретного устройства, а не случайная ошибка. Уточнение верификации: pinned-буфер выделяется один раз на запись, а не на кадр; MF-буфер — да, на кадр. Preview не затронут — readback только на record path. Тем не менее это противоречит invariant 2 (спека, стр. 77: «Каждая CPU-копия кадра — баг архитектуры») и аппаратному encoding (§3.2: 1.5–2.5 мс). Стоимость readback на кадр не измерена.

**Риск:** на 1080p60 полнокадровый readback, CPU copy и software encode могут съесть frame budget и повысить memory churn.

**Исправление:** отдельный zero-copy hardware encode path через D3D12 video encode/NVENC либо shared D3D11 texture с `IDXGIKeyedMutex`; текущий CPU path оставить как явный fallback.

**Статус:** исправлено в `90cdb06` (см. §12): аппаратный H.264 MFT + shared-текстуры с keyed mutex, CPU-readback остался fallback'ом.

### P2-05 — Offline mask не синхронна

**Доказательство:**

- `src/OpenVJ.Desktop/Rendering/RenderLoop.cs:1059-1061` отправляет mask frame в async inference и сразу вызывает `ApplyLatestMask`.
- `src/OpenVJ.Inference/OrtMaskSource.cs:156-186` реализует newest-wins async bus без ожидания результата.

**Последствие (верификация: недооценено):** `RenderSceneOrPlasma` выполняется до `PublishMaskFrame`/`ApplyLatestMask`, поэтому маска структурно отстаёт минимум на кадр даже при синхронном inference. `ApplyLatestMask` никогда не сверяет `FrameIndex` маски с текущим кадром. Offline-рендер теряет детерминизм (зависит от тайминга MTA-воркера), а комментарий «inference is synchronous» ложен. Тестов на `PublishMaskFrame`/`ApplyLatestMask`/`TryAcquireLatestMask` нет.

**Исправление:** ждать mask с тем же `frameIndex` либо явно зафиксировать другую детерминированную семантику и покрыть её тестом.

### P2-06 — UI блокируется при старте источников

**Доказательство:**

- `src/OpenVJ.Desktop/MainWindow.axaml.cs:85-89` создаёт `ViewportSession` в UI-обработчике.
- `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:685-687` использует `Task.Run(...).GetAwaiter().GetResult()` для camera/mask startup.

**Последствие:** UI замирает на время инициализации камеры, ORT (первый запуск включает runtime EP benchmark без таймаута), device manager, а также синхронных `WinMmMidiSource.Start()`/`WasapiLoopbackSource.Start()`. Это одноразовый, но многсекундный фриз; failure-пути деградируют, но фриз остаётся. Спека §11.5 (`spec-v2.2.md:749`): «UI-поток Avalonia никогда не ждёт GPU… Фриз UI — баг».

**Исправление:** асинхронная инициализация session с UI states `initializing/ready/failed`; render thread стартует только после готовности platform rig.

### P2-07 — `GpuTextureRef` не полностью opaque

**Доказательство:** `src/OpenVJ.Plugin.Contract/GpuTextureRef.cs:4-11` публично exposes `NativeHandle`.

**Последствие (верификация: частично):** эффекты получают backend-обёртки, где `NativeHandle` — это slot id (`SkiaRenderBackend.cs:885`); реальный `ID3D12Resource*` кладёт только платформенный бридж (`D3D11On12Bridge.cs:589`) и читает только движок. Plugin loader отсутствует, сторонних потребителей нет, arch-тест проверяет лишь ссылки на SkiaSharp/Avalonia и это поле пропускает. Это гигиена контракта до появления plugin loader, а не активная утечка указателя.

**Исправление:** оставить native handle только во внутреннем engine representation; plugin-facing contract должен expose slot id и metadata. Учесть, что `IsValid` сейчас завязан на `NativeHandle`.

### P2-08 — Высокоприоритетная dependency уязвимость

Build выдаёт `NU1903` для `Microsoft.DotNet.ILCompiler 10.0.11`: GHSA-p3jp-9v83-76w9. Подтверждено локально в `src/OpenVJ.VCam.Win/obj/project.assets.json`.

Прямого `PackageReference` нет — пакет приходит из SDK через `PublishAot=true`, поэтому фикс = обновление .NET 10 SDK/runtime pack (или явный pin patched-версии). Сейчас `OpenVJ.VCam.Win` пуст, поэтому exposure ограничен. Наличие patched 10.0.x офлайн не проверено. Перед NativeAOT-публикацией обновить обязательно.

## 4. Архитектурные расхождения

### 4.1 Windows-specific composition root

Платформенные типы находятся в shared `OpenVJ.Desktop`, а не только в `OpenVJ.Platform.Win`:

- `ViewportSession` создаёт `D3D12Swapchain`, `SkiaRenderBackend`, `D3D11On12Bridge`, MF sources и `MfH264SinkWriter`.
- `RenderLoop` принимает конкретные `D3D12Swapchain` и `SkiaRenderBackend`.
- `MainWindow` содержит Win32 power/session hooks.
- Desktop csproj ссылается на `OpenVJ.Platform.Win`, Vortice и `SkiaSharp.Direct3D.Vortice`.

`IRenderBackend` отделяет эффекты от Skia, но не отделяет общий engine от Windows.

### 4.2 Недостающие platform seams

Для macOS нужны интерфейсы уровня:

- `IRenderHost` / `IPlatformSwapchain`;
- `ICaptureRig` / platform frame pool;
- `IVideoEncoder`;
- `IAudioCapture`;
- `IMidiAdapter` с macOS реализацией.

Уточнение: базовые абстракции уже есть — `IVideoSource` (`Core/Capture`), `IMidiIn` (`Core/Midi`), `IRenderBackend`/`IRenderContext` (`Plugin.Contract`); отсутствуют именно перечисленные seams. Без них macOS-порт будет копировать `ViewportSession` и `RenderLoop`.

### 4.3 Split time model

Транспорт и degradation используют `TimeProvider`, но render/offline timeline использует `Stopwatch`, `Thread.Sleep` и wall clock:

- `src/OpenVJ.Desktop/Rendering/RenderLoop.cs:322,991-1076`;
- `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:358-383`.

Это усложняет детерминированные offline-тесты и противоречит буквальному invariant 9.

### 4.4 Inference не переносима как есть

`OpenVJ.Inference` targets `net10.0`, но ссылается только на `Microsoft.ML.OnnxRuntime.DirectML` и вызывает Windows-only `Thread.SetApartmentState`.

Для macOS нужен CoreML EP, platform-specific package selection и FP16 divergence tests.

### 4.5 Tests привязаны к Windows

`tests/OpenVJ.Tests` targets `net10.0-windows` и ссылается на Desktop/Platform.Win/VCam.Win. Поэтому чистые core-тесты нельзя запускать на macOS без разделения test projects.

## 5. Расхождения со спецификацией и документацией

| Источник | Заявлено | Фактически |
|---|---|---|
| `AGENTS.md` | greenfield, no code yet | реализован Windows MVP |
| `docs/spec-v2.2.md` §11.3 | `scene/2` | код пишет/читает `scene/3`, есть migration v2→v3 |
| `docs/spec-v2.2.md` §4/§18 | SkiaSharp 3.x, GRContext Metal/D3D11 | SkiaSharp 4.157, Windows D3D12 + D3D11on12 |
| `.pi/active-task.md` | Phase 1 complete | functional scope широк, но DoD не полностью закрыт |
| `.pi/handoff-phase1-slice3.md` | HEAD `bc1a91d`, 409 тестов | HEAD `11a3e47`, 491 тест |
| `MfH264SinkWriter.cs:8-14` | GPU encode, no CPU pixels | RGB32 system-memory encode |
| `SkiaRenderBackend.cs:662-665` | ONLY readback — mask | recording тоже делает full-frame readback |
| `SpectrumAnalyzer.cs:5-7` | per-band sliding peak | код использует один общий spectrum peak |

Верификация подтвердила все строки таблицы. Уточнения: в спеке литерал `OpenVJ.scene/2` (не просто `scene/2`); устаревание `.pi`-handoff — обычный snapshot decay; расхождение `SpectrumAnalyzer` — косметика (код уже документирует смену поведения); «DoD не полностью закрыт» — суждение, а не проверенный факт (нужен чек-лист владельца). Авторитетная спека не отражает modular control graph и текущий Windows render stack. Это создаёт риск неверных архитектурных решений агентами и разработчиками.

## 6. Не завершённые функции и платформы

- `OpenVJ.Platform.Mac` отсутствует.
- `android/OpenVJSource` отсутствует.
- `OpenVJ.VCam.Win` содержит только `.csproj`; COM proxy не реализован.
- Нет hardware H.264/HEVC encode path.
- Нет audio mux в записи/offline render.
- Нет реального AVFoundation/Core Audio/CoreMIDI/CoreML пути.
- Нет проверки реальной NV12-камеры и реальных segmentation weights.
- Нет benchmark на M5 и UHD 620.
- Нет MIDI Clock slave, autopilot, LED feedback, multiview PGM/PST.
- Нет plugin loader, `abiVersion: 1` freeze и out-of-process isolation.
- CI только `windows-latest`.

## 7. Оценка macOS-адаптации

### Reusable без переписывания

- `OpenVJ.Core`;
- `OpenVJ.Plugin.Contract` после сокрытия `NativeHandle`;
- `OpenVJ.Effects` и SkSL catalog;
- `OpenVJ.Audio` analysis;
- `OpenVJ.Control`;
- пресеты и migration;
- большая часть Avalonia XAML/MVVM.

### Требует новой реализации

- Metal/Skia render backend;
- `MTKView` native viewport;
- AVFoundation capture и file decode;
- IOSurface/CVPixelBuffer/Metal interop;
- VideoToolbox/AVAssetWriter encode;
- Core Audio Process Taps;
- CoreMIDI;
- CoreML EP и FP16 validation;
- CMIO Camera Extension;
- macOS signing/notarization/installer.

### Требует рефакторинга

- `ViewportSession`;
- `RenderLoop`;
- `SceneRenderer`/`StressChain` concrete backend dependencies;
- `MainWindow` platform hooks;
- Desktop csproj и test project;
- CI matrix.

### Ориентировочные сроки

- Mac preview MVP: 4–8 недель.
- Functional parity с Windows MVP: 2–4 месяца.
- CMIO/signing/release: ещё 3–6 недель.

Сроки растут, если разработчик одновременно осваивает Metal и AVFoundation.

## 8. Результаты проверок

```text
dotnet build OpenVJ.sln --nologo --no-incremental
Build succeeded. 0 Error(s), 10 Warning(s).

dotnet test OpenVJ.sln --no-build --nologo
Passed: 491, Failed: 0, Skipped: 0. (537 ms)

dotnet build OpenVJ.sln -c Release --nologo
Build succeeded. 0 Error(s), 5 Warning(s) (incremental; только пересобранные проекты).

dotnet test OpenVJ.sln -c Release --no-build --nologo
Passed: 491, Failed: 0, Skipped: 0. (447 ms)
```

Верификационный прогон 2026-11-29 на HEAD `11a3e47` воспроизвёл цифры аудита: полная пересборка даёт те же 10 предупреждений. Строки вывода: NU1903 ILCompiler (×4: restore + build), CA1416 platform annotations (×10), obsolete Skia `DrawImage` (×2), obsolete Avalonia `Watermark` (×2). Предупреждение xUnit analyzer в этом прогоне не наблюдалось — строка аудита устарела.

## 9. Приоритет исправлений (обновлён после верификации 2026-11-29)

1. **P0:** передавать `graph.ControlEdges` в `DeckPair.StageEdit` и `SceneEdit` (no-output ветка). Regression-тесты: `SetParam`, `SetBypass` (ControlEdges сохраняются), `InsertBeforeOutput` без output (тестов сейчас нет вообще). Реальный вред — тихий откат param/bypass и потеря рёбер в no-output сцене, а не мгновенное исчезновение модуляции.
2. **P1:** deck-scoped `HistoryRing` (A/B + offline) либо правка спеки + тесты изоляции и освобождения при sleep. Спека прямо требует per-deck ring (§6.2.4, §12.3) — менять скорее код, чем спеку.
3. **P1:** безопасный teardown: проверять результат `Join`, не диспозить `_stopSignal` под живым потоком, fail-safe при зависшем render thread.
4. **P1 перед macOS:** platform seams (`IRenderHost`, `ICaptureRig`, `IVideoEncoder`, `IAudioCapture`, `IMidiAdapter`); базовые `IVideoSource`/`IMidiIn`/`IRenderBackend` уже есть.
5. **P2:** offline mask: сверять `FrameIndex` или детерминированно ждать; тест на детерминизм offline-рендера.
6. **P2:** убрать блокирующий startup UI (async init или создание сессии вне `Ready`-колбэка).
7. **P2:** скрыть `NativeHandle` из plugin-facing API до появления plugin loader; поправить `IsValid`.
8. **P2:** актуализировать `AGENTS.md` (`OpenVJ.scene/3`, Windows D3D12/D3D11on12 stack, control graph), `.pi` handoff и `docs/spec-v2.2.md` (§11.3 `scene/2`, §4/§18 SkiaSharp 3.x/GRContext).
9. **P2:** обновить .NET 10 SDK/runtime pack (ILCompiler 10.0.11, GHSA-p3jp-9v83-76w9) перед NativeAOT-публикацией.
10. **P1-04 (сделано, `90cdb06`):** zero-copy hardware encode через аппаратный H.264 MFT и shared-текстуры с keyed mutex; CPU-путь остался fallback'ом. Readback-стоимость больше не входит в record path по умолчанию; на целевом железе замерять остаточную стоимость аппаратного энкода.
11. **Далее:** macOS, Android, VCam.

## 10. Verification

```powershell
git status --short
dotnet build OpenVJ.sln --nologo
dotnet test OpenVJ.sln --no-build --nologo
dotnet build OpenVJ.sln -c Release --nologo
dotnet test OpenVJ.sln -c Release --no-build --nologo
```

Проверка исправления P0-01 должна включать тест: граф с `ControlEdges` → `SetParam`/`SetBypass` → `ControlEdges` сохраняются без изменений.

## 11. Остаточный риск

Аудит статический. Live GPU paths, реальные устройства и macOS не запускались. Поэтому performance, hardware compatibility и CMIO/VideoToolbox поведение остаются неподтверждёнными до отдельных integration runs. Верификация 2026-11-29 добавила только полную пересборку и повторный прогон тестов (491/491). Исправление P1-04 (`90cdb06`) убирает readback из record path по умолчанию и проверено live; стоимость аппаратного энкода и frame budget записи на целевом железе ещё подлежат отдельному замеру.

## 12. Статус исправлений (2026-11-29, ветка `feat/phase1-mvp`)

Исправлено и покрыто тестами; сборка и тесты зелёные после каждого среза:

| Пункт | Коммит | Что сделано |
|---|---|---|
| P0-01 | `84684ef` | `ControlEdges` сохраняются в `DeckPair.StageEdit` и в no-output ветке `SceneEdit.InsertBeforeOutput`; regression-тесты на `SetParam`/`SetBypass` и insert без output. |
| P1-02 | `eea7c2e` | Кольцо истории стало deck-scoped (порт `IDeckHistoryPort`), каждая дека коммитит собственный output, спящая дека освобождает кольцо; live и offline пути используют одно поведение. |
| P1-03 | `9be4eab` | `Stop()` возвращает результат join; `Dispose` не освобождает stop signal под живым потоком; `ViewportSession` не освобождает GPU-объекты, пока render thread жив. |
| P2-05 | `48b1bdf` | Offline-рендер ждёт маску с `FrameIndex` текущего кадра (bounded 2 s) и применяет её до сцены — результат не зависит от тайминга воркера. |
| P2-06 | `133e122` | `ViewportSession` строится вне UI-потока; статус `initializing/ready/failed`; render thread стартует после готовности platform rig. |
| P2-07 | `0d7a9d7` | `GpuTextureRef` больше не содержит `NativeHandle`; указатель живёт в engine-side `VideoFrame`; arch-тест запрещает `IntPtr`/`UIntPtr` в публичном контракте. |
| P2-08 | `4748258` | Known-pack override: ILCompiler и NativeAOT runtime pack 10.0.14 (GHSA-p3jp-9v83-76w9), `NU1903` исчез; убрать после перехода на SDK 10.0.403+. |
| P1-04 | `90cdb06` | Zero-copy hardware H.264: `H264HardwareEncoder` создаёт нативный D3D11-девайс на адаптере рендера, кольцо из 8 keyed-mutex BGRA-текстур, конвертирует их в NV12 аппаратным VideoProcessor и кормит аппаратный H.264 MFT через `IMFDXGIBuffer`; Annex B муксится SinkWriter'ом поверх `MFCreateMPEG4MediaSink`. `ICodecAPI` задаёт VBR на запрошенный битрейт (CBR давал 38 Mbps при типе 12 Mbps; VBR — 11.4–13.5 Mbps). CPU-readback `MfH264SinkWriter` остался явным fallback'ом. Live: 1166x758, 536/536 кадров, 5.02 s MP4, 0 ошибок, `finalize=ok`; integration test `OPENVJ_HW_ENCODE_TEST=1` — 120/120 кадров; Debug и Release 552/552. |
| §5 docs | — | `AGENTS.md` приведён к фактическому состоянию (Windows MVP, SkiaSharp 4.157/D3D12, scene/3, control graph). |

Остаются открытыми: §4.1–§4.5 (platform seams и macOS-порт), актуализация
`docs/spec-v2.2.md` (scene/3 и modular control graph требуют отдельного решения
о том, как описывать engine-раздел).

Проверка после исправлений: `dotnet build OpenVJ.sln` — 0 ошибок, 0 `NU1903`;
`dotnet test OpenVJ.sln` — 496 passed, 0 failed. Живой smoke-запуск (20 s,
`OPENVJ_METRICS_STDOUT=1`, без камеры): асинхронная инициализация доходит до
рендера, 144,0 fps, DirectML-маска 1481 Hz, SYN 720p fallback.

## 13. Трек 1 Фазы 1 (2026-12-01, ветка `feat/phase1-mvp`)

Исправлены замечания ревью, баги остановки записи и зависающего импорта видео, а также выполнена миграция на `TimeProvider` (§4.3) и телеметрию HUD (§15.1):

- **Изоляция платформенного shell (`fb10dc5`, `c03d158`):** удалены `AnalyzerProbe.cs` и Win32 `MonitorWindow.cs` из `OpenVJ.Desktop`, введён seam `IMonitorWindow` / `IViewportSurface`; в `ArchitectureTests` добавлен `Desktop_HasNoNativePInvokes` (`MethodAttributes.PinvokeImpl` + `DllImport`/`LibraryImport`). Создание/resize/detach/dispose `IMonitorOutput` и `DXGI_MWA_NO_WINDOW_CHANGES` перенесены на render thread без блокировки UI message pump (`await DetachMonitorAsync` перед `IMonitorWindow.Dispose()`).
- **Изоляция `HistoryRing` (`016f722`):** `Advance()` разделён на `ReserveWriteSlot()` + `CommitWrite()`, регрессионный тест гарантирует сохранность `_head`/`_count` при сбое копирования.
- **Запись H.264 и `IDXGIKeyedMutex` (`3d4bc37` + правка interleaving/drain):** 3-шаговая неблокирующая остановка записи (`DisarmRecordingAsync` -> `encoder.Stop()` на MTA -> `RunGpuCleanupAsync` с `FlushSynchronous()` на render thread); строгий com-вызов `AcquireSync` (`hr == 0`) с трекингом владения слотом; добавлены interleaving аудио по timestamp в `SubmitLoop` (предотвращает голодание AAC за 144 fps видео и остановку `MPEG4MediaSink`) и retry `ProcessInputWithDrain` для `MF_E_NOTACCEPTING` (`0xC00D36B5`), плюс сохранение `WriteFailures` в `WindowsVideoEncoder` после `Stop()`.
- **Импорт видео без зависаний (`0043689`):** `CreateFileSourceAsync` (2 s size probe, 3.5 s HW decode с автоматическим SW fallback на `IMFSourceReader` при отказе или таймауте; выделенный `D3D11On12Bridge` освобождается строго в continuation после завершения HW-таска), `OpenFileAsync` с generation-guard и `CancellationTokenSource`, снят жёсткий `MF_MT_FRAME_RATE` в `ApplyNv12`. SW fallback продолжает использовать собственный `D3D11On12Bridge` для GPU-выгрузки через `MfSampleTransfer.TryPublishSystemMemory` (инвариант 2).
- **`TimeProvider` и HUD (§4.3, §15.1, `010a61c`):** `IFramePacer` (`SystemFramePacer`) отвязан от `Task.Delay(..., TimeProvider)` чтобы не ловить 15.6 ms джиттер; `CommandQueue.TryEnqueue` маркирует `EnqueuedTimestamp` через `TimeProvider`; `FrameMetrics` и HUD дополнены `MaskAgeMs`/`MaskAgeFrames`, `CaptureDroppedFrames`/`FileDroppedFrames`/`MaskDroppedFrames` и hold-last-value `EventToPixelMs`.

### Верификация Трека 1 (после финальных правок)

- **Тесты (`OPENVJ_HW_ENCODE_TEST=1`):**
  - Release: `OpenVJ.Tests` — `423 passed, 0 failed, 0 skipped`; `OpenVJ.Tests.Windows` — `414 passed, 0 failed, 0 skipped` (итого `837/837`).
  - Debug: `OpenVJ.Tests` — `423 passed, 0 failed, 0 skipped`; `OpenVJ.Tests.Windows` — `414 passed, 0 failed, 0 skipped` (итого `837/837`).
  - Сборка: `dotnet build OpenVJ.sln -c Release` — `0 Error(s)`. (`OpenVJ.Host.Win` в Debug заблокирован активным процессом `PID 31608` при копировании exe).
- **Live-прогоны Release (`OpenVJ.Host.Win.exe`, `exitCode=0` при закрытии главного окна):**
  - Default capture + record (4 s, `1166x758`, hardware H.264 MFT #1): `144.0 fps`, `6.9 ms avg / 7.2 ms p95`, `1899–1978 B/frame` (`< 2048 B/frame`), `mask DmlExecutionProvider 1883 Hz`, `568` видеокадров и `381` AAC-чанков записано, `failed=0`, `finalize=ok`, MP4 `9,023,507 B`.
  - Stress capture + record (`OPENVJ_STRESS=1` + `OPENVJ_RECORD_SECONDS=4`, `1166x758`, активный `ShouldSuspendFrame` override через запись): `141.8–145.3 fps`, `6.91–6.99 ms avg / 12.31–13.84 ms p95`, `stress 0.17–0.33 ms`, `mask DmlExecutionProvider 1883 Hz (4.6–18.6 ms/1–2f)`, `6576–8404 B/frame` (стресс-цепь из 10 проходов даёт ~4.6 KB/frame сверх базовых `1899–1978 B/frame`), `558` видео / `347` AAC, `failed=0`, `finalize=ok`, `exitCode=0`.
  - Preset `1080p60` (`1920x1080` @ 60 fps, `core.output` `resolution=2, fps=2`) + record (4 s): `59.9–60.6 fps`, `4.16–4.27 ms avg / 6.98–7.10 ms p95`, `mask 1883 Hz (13 ms/1f)`, `227/227` видеокадров и `225` AAC-чанков записано, `failed=0`, `finalize=ok`, MP4 `11,261,236 B`.
  - Импорт файла (`OPENVJ_OPEN_FILE=.pi\media\testclip.mp4`): `[file] testclip.mp4 seen=1 noTexture=1 copied=1 failure=none`, `exitCode=0`.
  - HUD-поля `e2p` / `drop`: в автопрогонах без `FrameCommand` и при 0 дропах условно скрыты `FormatMetrics`; расчёт, фильтрация и hold-last-value проверены в `RenderLoopMetricsTests` (`OpenVJ.Tests`).
- **Остаточные пробелы вне текущего стенда:** не проверялись реальное железо Intel UHD 620 (720p30 target), физический USB MIDI-контроллер и GitHub Actions `ubuntu-latest` (`core-tests` триггерится только на `main`).

## 14. Трек 4 Фазы 1: AI-сегментация RVM MobileNetV3 (2026-12-01, ветка `feat/phase1-mvp`)

Выполнен переход со стенд-ин заглушки `segmentation_standin.onnx` на реальную видеосегментацию **RVM MobileNetV3** (`rvm_mobilenetv3_fp32.onnx`, v1.0.0) с сохранением zero-alloc hot path, асинхронной шины `IMaskSource`, детерминированного offline-режима и изоляции GPL-3.0 весов:

- **Дистрибуция весов без GPL-3.0 в репозитории (`3ee5008`):** `models/models.manifest.json` (`byteSize: 14975696`, verified SHA-256 `88d4531297118f595bf2fd60f6f566aec2e559393802d1f436c380f0cbbd2828`), `scripts/fetch-mask-model.ps1`, `MaskModelLocator` (`OPENVJ_MASK_MODEL` override -> AppData `%LocalAppData%\OpenVJ\models` -> stand-in fallback) и `MachineProfile.ModelId` (миграция при смене модели).
- **Геометрия letterbox/crop и zero-alloc RVM-раннер (`b1e07d6`, `bca1bad`):** `MaskLetterbox.ComputeContentRect` и `MaskTransforms.ExtractContentMask` (удаление чёрных полос без аллокаций с NaN->0); `MaskExecutionProviderFactory` (`ORT_SEQUENTIAL`, `EnableMemoryPattern = false` для DirectML), `MaskSessionRunner` с однократным `[1,1,1,1]` warmup, статическими ping-pong банками `FixedBufferOnnxValue[]` (`Array.Clear` в `ResetState()` без рекомпиляции DirectML-графа), `EpBenchmark` с 3-кадровым тестом паритета DirectML vs CPU (`max diff <= 1.5%`, без NaN и с проверкой дисперсии).
- **GPU-пайплайн и шейдеры (`b8d2fff`):** letterbox `CaptureRgb256`, прямоугольный zero-alloc `UploadMask(r8, width, height)` (фиксация и синхронный flush внутри `fixed` без промежуточного `SKPixmap`), auto-driven uniform `uMaskSize` в `SkSlEffect`, `fx.cutout` и `fx.bg_replace`, `MaskModelLocator.Resolve` в `WindowsPlatformRig`, `ResetState()` на смене файла / rebuild / входе и выходе из offline (`interval = 1`) в `RenderLoop`.

### Верификация Трека 4 (после финальных правок)

- **Сборка и юнит/интеграционные сьюты:**
  - `dotnet build OpenVJ.sln -c Release` — `0 Warning(s), 0 Error(s)`.
  - Release: `OpenVJ.Tests` — `441 passed, 0 failed, 0 skipped`; `OpenVJ.Tests.Windows` — `500 passed, 0 failed, 0 skipped` (итого `941/941`).
  - Debug: `OpenVJ.Tests` — `441 passed, 0 failed, 0 skipped`; `OpenVJ.Tests.Windows` — `500 passed, 0 failed, 0 skipped` (итого `941/941`).
  - `Track4MaskQualityTests`: реальный RVM по фикстуру `Assets/portrait_test.jpg` (17 195 B) подтвердил `center alpha >= 0.80`, углы фона `<= 0.15`, наличие мягкой полупрозрачной кромки (`softPixels > 20`) и 1:1 выравнивание `fx.cutout` / `fx.bg_replace` на холстах `320x180` (16:9) и `180x320` (9:16).
- **Live-прогоны Release (`OpenVJ.Host.Win.exe`, `OPENVJ_METRICS_STDOUT=1` + `OPENVJ_RECORD_SECONDS=4` для обхода окклюзии в unattended-сессии, `SYN 720p`, `1166x758` + H.264 MFT/AAC запись):**
  - `fx.cutout` (`model=1`, RVM): `143.0–146.4 fps`, `6.92–6.95 ms avg / 11.11–11.49 ms p95`, `mask DmlExecutionProvider 129 Hz (14.9–22.5 ms/2–3f)`, `drop mask:2–4`, `2145–2220 B/frame` (`~200 B/frame` от 72 Hz `UploadMask`/`SlotShader` поверх базовых `1899–1978 B/frame` при одновременной H.264 MFT + AAC записи).
  - `fx.bg_replace` (`bgSource=1`, RVM): `143.0–145.1 fps`, `6.93–6.94 ms avg / 11.01–11.26 ms p95`, `mask DmlExecutionProvider 129 Hz (13.6–19.3 ms/2–3f)`, `drop mask:3`, `2169–2203 B/frame`.
  - `fx.cutout` (`core.output` `1080p60` пресет): `59.9–60.3 fps`, `3.16–3.39 ms avg / 4.44–4.99 ms p95`, `mask DmlExecutionProvider 129 Hz (18.1–49.5 ms/1–3f)`, `3992–4096 B/frame` (повышенная цифра per-frame при 60 fps из-за фиксированного per-second оверхеда записи и 30 Hz `MaskSubmitInterval = 2`).
- **Примечание по замерам:** unattended-сессия без живого окна с фокусом держит swapchain в `DXGI_STATUS_OCCLUDED`, поэтому live-метрики сняты с активной H.264 MFT/AAC записью; замер чистого playback без записи на разблокированном рабочем столе оставлен вне стенда.
