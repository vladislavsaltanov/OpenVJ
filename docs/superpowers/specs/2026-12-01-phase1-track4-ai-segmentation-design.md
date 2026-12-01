# OpenVJ — Phase 1 Track 4 Design Spec: Real AI Person Segmentation (`fx.cutout` / `fx.bg_replace`)

**Date:** 2026-12-01  
**Target branch:** `feat/phase1-mvp`  
**Authoritative spec alignment:** [`docs/spec-v2.2.md`](../../spec-v2.2.md) (§2.3, §3.1–3.2, §4.1, §8)

---

## 1. Цель и выбор одной модели

Заменить заглушку `models/segmentation_standin.onnx` реальной нейросетевой сегментацией/маттингом человека для `fx.cutout` и `fx.bg_replace` с сохранением zero-copy основного видео-пути, неблокирующей маска-шины `IMaskSource`, детерминизма оффлайн-рендера и аллокационного бюджета render-потока (`AllocBytesPerFrame < 2048 B/frame`).

### Выбранная единственная модель: **RVM MobileNetV3 (`rvm_mobilenetv3_fp32.onnx`, v1.0.0)**

| Критерий | MediaPipe Selfie Segmentation | **RVM MobileNetV3 (`fp32`) — выбор Трека 4** | Вердикт |
|---|---|---|---|
| Качество краёв и альфа | Бинарная сегментация (ступеньки, артефакты на волосах/полупрозрачности) | Честный мягкий альфа-маттинг (`pha` `0..1`, sub-pixel волосы/контуры), `fx.cutout` с `model=1` уже ждёт мягкую альфу | **RVM** закрывает ключевой дефект качества live-VJ композитинга |
| Временна́я стабильность | Покадровая, заметный flicker границ на движении | Рекуррентная память `r1..r4` (ConvGRU) стабилизирует маску между кадрами | **RVM** |
| Разрешение и геометрия | Жёсткий вход `256x256` (или `144x256`) | На входе `256x256` с `downsample_ratio = 1.0` работает на 256p внутри (~`10–18 ms` CPU / `~8–15 ms` DirectML), укладывается в mask-rate `<= 30 Hz` вне frame-budget | Укладывается в бюджет при децимации `MaskSubmitInterval` и деградации `AutoDegradeController` |
| Лицензия (`GPL-3.0`) | Apache-2.0 | **GPL-3.0** (`PeterL1n/RobustVideoMatting`) | Решается архитектурной изоляцией весов (см. §5) |

**Почему не MediaPipe SS и не две модели сразу:**
- Поддержка двух принципиально разных семейств (stateless single-tensor SS + recurrent multi-state RVM) в одной поставке раздувает матрицу пре-/пост-процессинга, EP-бенчмарков и UI переключений.
- `RVM MobileNetV3` с `downsample_ratio = 1.0` на пред-масштабированном $256 \times 256$ кадре даёт и мягкий альфа-маттинг (`pha`), и темпоральную стабильность (`r1..r4`), сохраняя совместимость с 256px маска-шиной и не требуя high-res инференса.

---

## 2. Пре-/пост-процессинг, геометрия (16:9 и 9:16) и zero-alloc

### 2.1. Контракт входов и выходов `rvm_mobilenetv3_fp32.onnx`

| Тензор | Направление | Имя в ONNX | Форма | Тип | Значения |
|---|---|---|---|---|---|
| Входной кадр | Input | `src` | `[1, 3, 256, 256]` | `float32` | Planar RGB (`NCHW`: R, G, B), линейная нормализация `[0.0 .. 1.0]` (`byte * (1f / 255f)`, **без** mean/std) |
| Скрытые состояния | Input | `r1i`, `r2i`, `r3i`, `r4i` | Однократный warmup: `[1, 1, 1, 1]`; далее строго статические формы из warmup (при `S=256, ds=1.0`: `[1, 16, 128, 128]`, `[1, 20, 64, 64]`, `[1, 40, 32, 32]`, `[1, 64, 16, 16]`) | `float32` | Инициализируются `0.0f`; при `ResetState()` выполняется только `Array.Clear` полноразмерных буферов без возврата к `[1, 1, 1, 1]`; далее питаются выходами `r1o..r4o` предыдущего кадра |
| Внутренний масштаб | Input | `downsample_ratio` | `[1]` | `float32` | `1.0f` при `inputSize == 256` (чтобы backbone работал на полной `256px` сетке, а не сжимал её ещё в 4 раза) |
| Альфа-матт | Output | `pha` | `[1, 1, 256, 256]` | `float32` | Покрытие человека `[0.0 .. 1.0]`; `fgr` не читается (исходный RGB берётся из zero-copy GPU текстуры) |
| Обновлённые состояния | Output | `r1o`, `r2o`, `r3o`, `r4o` | `[1, 16, 128, 128]`, `[1, 20, 64, 64]`, `[1, 40, 32, 32]`, `[1, 64, 16, 16]` | `float32` | Передаются обратно как `r1i..r4i` на следующем шаге |

Для обратной совместимости со stand-in весами (`segmentation_standin.onnx`) `OrtMaskSource` распознаёт контракт по `session.InputMetadata`:
- RVM: наличие `src`, `r1i..r4i`, `downsample_ratio` (выбор выхода `pha`);
- Single-tensor (`standin`): один 4D вход → один 4D выход (`1x3xSxS -> 1x1xSxS`).

### 2.2. Pixel-exact геометрия (Letterbox → Инференс → Unletterbox)

**Текущий дефект:** `SkiaRenderBackend.CaptureRgb256` растягивает `16:9` (`1280x720`) и `9:16` (`720x1280`) в искажённый квадрат `256x256`, сжимая силуэт в `1.78x`. Кроме того, `CutoutSkSl` и `BgReplaceSkSl` жёстко умножают UV на константу `256.0`.

**Решение Трека 4:** фиксированная квадратная входная сетка модели `[1, 3, 256, 256]` (критично для `DirectML`, чтобы не перекомпилировать граф при смене ориентации/дек!) в паре с детерминированным `Letterbox` + обрезкой `ContentRect` на выходе:

1. **Чистая расчётная функция в `OpenVJ.Core.Inference.MaskLetterbox`:**
   ```text
   ComputeContentRect(srcWidth, srcHeight, boxSize = 256) -> (PadX, PadY, ContentWidth, ContentHeight)
   ```
   - `scale = min(boxSize / (float)srcWidth, boxSize / (float)srcHeight)`
   - `contentW = clamp(round(srcWidth * scale), 1, boxSize)`
   - `contentH = clamp(round(srcHeight * scale), 1, boxSize)`
   - `padX = (boxSize - contentW) / 2`, `padY = (boxSize - contentH) / 2`
   - Пример `16:9` (`1280x720`): `(0, 56, 256, 144)`.
   - Пример `9:16` (`720x1280`): `(56, 0, 144, 256)`.

2. **GPU Capture (`SkiaRenderBackend.CaptureRgb256`):**
   - Очищает `256x256` offscreen surface в чёрный непрозрачный цвет `(0, 0, 0, 255)`.
   - Вместо `DrawScaled` на весь `[0..256]` рисует источник **строго в `ContentRect`** `(padX, padY, contentW, contentH)` с билинейной фильтрацией в режиме `SKBlendMode.SrcOver` (поверх чёрного clear — чтобы полупрозрачные входы вроде `gen.image` не оставляли мусора при `ReadPixels(..., Unpremul)`).
   - Читает через `ReadPixels` в `SKColorType.Rgba8888, SKAlphaType.Unpremul` (гарантирует прямой порядок `R, G, B` даже если входная GPU-текстура была `Bgra8`) в пре-пиннованный буфер и отбрасывает `A` через `DropAlpha` (0 аллокаций).

3. **Worker Post-Process (`MaskTransforms.ExtractContentMask`):**
   - Из выхода `pha` `[256x256]` (либо full `[256x256]` для stand-in без поля) вырезает **только** активную прямоугольную область `[padY .. padY + contentH)` × `[padX .. padX + contentW)` без чёрных полос и квантует `[0..1] -> 0..255` с защитой от `NaN`:
     ```csharp
     float v = logits[srcIdx];
     v = v > 1f ? 1f : (v >= 0f ? v : 0f); // NaN maps cleanly to 0
     ```
   - Результат публикуется в `PersonMask(R8, ContentWidth, ContentHeight, frameIndex, timestamp)` размером `contentW * contentH`.

4. **GPU Upload и Sampling (`UploadMask` + `fx.cutout` / `fx.bg_replace`):**
   - `IEngineRenderBackend` расширяется перегрузкой `UploadMask(ReadOnlySpan<byte> r8, int width, int height)` (существующая `UploadMask(r8, size)` делегирует в `(r8, size, size)`).
   - `SkiaRenderBackend.UploadMask(r8, width, height)` пересоздаёт `_maskTexture` при изменении `(width, height)` (`EnsureMaskSlot(width, height)` — с обязательной очисткой/инвалидацией закэшированного `SKShader` старого слота перед освобождением), загружает ровно `contentW x contentH` с семплером `SKShaderTileMode.Clamp`. Поскольку padding-полос в `_maskTexture` нет, `Clamp` физически не может подтянуть чёрные края.
   - `ApplyMask` уже масштабируется по `(maskSlot.Width, maskSlot.Height)`.
   - `CutoutSkSl` и `BgReplaceSkSl` получают auto-driven `uniform float2 uMaskSize;` (заполняется в `SkSlEffect.Process` из `render.GetMaskTexture()` аналогично `uAssetSize` из Трека 3) и сэмплируют:
     ```glsl
     float2 mSize = max(uMaskSize, float2(1.0));
     float2 samplePos = clamp(p / max(uResolution, float2(1.0)) * mSize, float2(0.5), max(mSize - 0.5, float2(0.5)));
     float m = float(maskTex.eval(samplePos).a);
     ```
   - **Итог:** на `16:9` (`256x144`), `9:16` (`144x256`) и `1:1` (`256x256`) маска ложится пиксель-в-пиксель на исходник без растяжения и без краевого кровотечения полос.

### 2.3. Zero-Allocation Worker Loop

- **Однократный warmup при старте сессии:** `OrtMaskSource.StartAsync` запускает один warmup-прогон с нулевым `src` и фиктивными `r1i..r4i = [1, 1, 1, 1]`, чтобы считать точные выходные формы `r1o..r4o` (`pha` и скрытых состояний).
- **Постоянные `FixedBufferOnnxValue` буферы (один раз после warmup → `DisposeAsync`):**
  - Воркер один раз выделяет pinned/owned массивы и обёртки `FixedBufferOnnxValue`: `srcBuf` `[3 * 256 * 256]`, `dsBuf = [1.0f]`, `phaBuf` `[256 * 256]`, а также оба пинг-понг банка `rBankA[4]`, `rBankB[4]` строго с формами из warmup (`OrtMemoryInfo.DefaultInstance`).
  - Оба набора `FixedBufferOnnxValue[]` (для чётных `bankA -> bankB` и нечётных `bankB -> bankA` итераций) создаются один раз после warmup и освобождаются только в `OrtMaskSource.DisposeAsync()` — в рабочем цикле вызывается `InferenceSession.Run(inputNames, inputs, outputNames, outputs)` с **нулевыми** per-frame аллокациями `FixedBufferOnnxValue`, `DenseTensor` или `ToArray()`.
- **Render-поток:** переиспользуемые `_maskRgb` (`byte[256*256*3]`), `_capturePin` в `SkiaRenderBackend` и `Repack()` только при изменении `uMaskSize` -> **0 B/frame** на render-потоке.

---

## 3. Состояние `r1..r4`, паритет DirectML vs CPU, оффлайн-детерминизм и телеметрия

### 3.1. Правила сброса рекуррентных состояний `r1..r4`

В `IMaskSource` добавляется неблокирующий метод с default-реализацией (обратная совместимость для всех mock/test реализаций):
```csharp
bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds,
    int sourceWidth, int sourceHeight)
    => TrySubmit(rgb, size, frameIndex, timestampSeconds);

void ResetState() { }
```
`OrtMaskSource.ResetState()` ставит атомарный флаг `Interlocked.Exchange(ref _resetRequested, 1)`. В начале следующего `Infer(...)` на worker-потоке при поднятом `_resetRequested` **или** при изменении `(sourceWidth, sourceHeight)` относительно предыдущего кадра (`_lastContentRect != contentRect`) worker выполняет только `Array.Clear` обоих полноразмерных рекуррентных банков `rBankA`/`rBankB` (без возврата к `[1, 1, 1, 1]`, чтобы DirectML не перекомпилировал граф), не смешивая память старого ракурса с новым.

Точки обязательного вызова `ResetState()` в `RenderLoop`:
1. **Смена источника:** открытие/закрытие/подмена `_fileSource` в `ApplyPendingFileSource` и переключение активной сцены/источника (`_pendingScene` / `_pendingPreset`), если граф изменил входной источник.
2. **Изменение разрешения:** `RebuildTargets()` (resize окна или смена `OutputSettings`) и автоматическая проверка `contentRect` внутри `OrtMaskSource` (включая смену пропорций при движении A/B кроссфейдера).
3. **Старт оффлайн-прогона:** в `StepOffline` при `pass.FrameIndex == 0` до `AwaitMaskFrame(0)`, а также при выходе из оффлайн-режима.
4. **Повторное включение маски-шины:** переход `Enabled: false -> true` (т.к. во время паузы инференса сцена могла смениться).

### 3.2. Конфигурация DirectML и проверка численного паритета (`DirectML` vs `CPU`)

Для `DmlExecutionProvider` в ORT 1.24.4 при создании `InferenceSession`:
- Обязательны `options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;` и `options.EnableMemoryPattern = false;` (известное требование DirectML для моделей с рекуррентными `ConvGRU` и `Resize`-узлами — без него возможны повреждения памяти и тихие `NaN`).
- **Изоляция EP (под будущий CoreML FP16):** создание `SessionOptions` выносится в отдельный `MaskExecutionProviderFactory` в `OpenVJ.Inference` (`DirectML`, `CPU`, точка расширения для `CoreML` с флагом отключения FP16 на артефактах), не меняя код `OrtMaskSource`.

**Прямая проверка паритета в `EpBenchmark` + тест в `OpenVJ.Tests.Windows`:**
- В `EpBenchmark.Select(...)` перед принятием ускорителя (`DirectML`) прогоняем **мини-тест паритета на 3 последовательных синтетических кадрах** (движущийся контрастный силуэт `256x256`) на кандидате и на `CPU`:
  1. **Zero-NaN guard:** ни один элемент выхода `pha` (и `r1o..r4o`) не может быть `NaN` или `Infinity`.
  2. **Liveness guard:** при непустой CPU-маске (`maxCpu - minCpu > 0.1f`) кандидат не имеет права возвращать константу/нули (`maxCand - minCand > 0.05f`).
  3. **Numerical Parity:** среднее абсолютное расхождение (`MAE <= 0.015f`) и доля пикселей с расхождением `> 0.08f` (`<= 1.5%`) на 3-м кадре (после прогрева рекуррентного состояния `r1..r4`).
- Если ускоритель проваливает паритет/NaN-guard — `EpBenchmark` отвергает его с причиной в `MaskBackendInfo.Note` (например, `"DmlExecutionProvider rejected: parity MAE=..."`) и выбирает `CPUExecutionProvider` (инвариант 8: degrade, never fail).
- `MachineProfile` (`openvj.machine.json`) дополняется полем `modelId` (e.g. `"rvm_mobilenetv3_fp32"`): кэш старой stand-in модели автоматически инвалидируется при появлении реальных весов.

### 3.3. Оффлайн-детерминизм и HUD-телеметрия

- **Оффлайн `interval = 1`:** в `StepOffline` (и `PublishMaskFrame` с флагом `offline: true`) маски подаются строго на **каждом** кадре (`interval = 1`), чтобы рекуррентные состояния ConvGRU `r1..r4` обновлялись детерминированно 1:1 с видеопотоком, а `AwaitMaskFrame(frameNumber)` дожидается маски ровно этого `frameNumber` в пределах таймаута `MaskFrameWaitMs`. На кадре `0` `StepOffline` перед `AwaitMaskFrame(0)` и при выходе из оффлайн-режима вызывается `_mask?.ResetState()`.
- Контракт `IMaskSource` (`Backend`, `DroppedFrames`, `TrySubmit`, `TryAcquireLatestMask`) и HUD-поля из Трека 1 (`MaskHertz`, `MaskProvider`, `MaskAgeMs`, `MaskDroppedFrames`) полностью сохраняются без изменений.

---

## 4. Поставка весов, SHA-256 верификация и гигиена репозитория

1. **Не храним тяжёлые GPL-3.0 веса в git:**
   - В репозитории лежат только лёгкий `models/segmentation_standin.onnx` (pipeline smoke-standin) и декларативный манифест `models/models.manifest.json` (`id`, `file`, `contract`, `inputSize`, `downsampleRatio`, `license: "GPL-3.0"`, точный `byteSize = 14975696`, `sha256 = "88d4531297118f595bf2fd60f6f566aec2e559393802d1f436c380f0cbbd2828"`, `sourceUrl`).
   - `.gitignore` исключает `models/rvm_*.onnx` и пользовательские кэши, чтобы 15 МБ бинарники и сторонние GPL-3.0 веса не загрязняли git-историю.

2. **Резолв и проверка весов (`MaskModelLocator` в `OpenVJ.Inference`):**
   - Порядок поиска модели при запуске (`WindowsPlatformRig.CreateMaskSource()`):
     1) переменная `OPENVJ_MASK_MODEL` (если задана и файл существует — **разрешается** загрузка пользовательской модели вне манифеста с явным предупреждением `[mask] using custom OPENVJ_MASK_MODEL without manifest SHA-256 verification: ...` в лог);
     2) `<AppContext.BaseDirectory>/models/rvm_mobilenetv3_fp32.onnx`;
     3) `%LocalAppData%/OpenVJ/models/rvm_mobilenetv3_fp32.onnx`;
     4) фолбэк: `<AppContext.BaseDirectory>/models/segmentation_standin.onnx`.
   - При выборе `rvm_mobilenetv3_fp32.onnx` (пути 2 и 3) выполняется потоковая проверка **`SHA-256`** + размера файла против `models/models.manifest.json` **до** открытия `InferenceSession`. При написании `scripts/fetch-mask-model.ps1` `byteSize` и `sha256` сверяются против реально скачанного релиза `PeterL1n/RobustVideoMatting` v1.0.0 и фиксируются в манифесте как подтверждённые значения.
   - Если хеш не совпал или файл битый: лог `[mask] checksum mismatch ...`, отказ от повреждённого файла и мягкая деградация к stand-in (или отключению шины с сохранением рендера остального графа — инвариант 8).
   - Скрипт `scripts/fetch-mask-model.ps1` для разработчика/локальной установки: скачивает `rvm_mobilenetv3_fp32.onnx` в `%LocalAppData%/OpenVJ/models/` (или по флагу `-Destination`), валидирует `SHA-256` и выводит явное уведомление о лицензии **GPL-3.0** этих весов.
   - `SessionDiagnostics` (Settings) показывает реальную активную модель и режим: например `"RVM MobileNetV3 (DmlExecutionProvider · 62 Hz)"` или `"Stand-in (веса RVM не установлены)"`.

3. **Изоляция `OpenVJ.Tests` (`net10.0`):**
   - Юнит-тесты `OpenVJ.Tests` НЕ зависят от наличия `rvm_mobilenetv3_fp32.onnx`, интернета или DirectML: проверяют чистую логику (`MaskLetterbox`, `MaskTransforms.ToNchw` / `ExtractContentMask` с `16:9`/`9:16`/NaN, `MaskModelLocator` SHA-256 на временных файлах + пользовательский `OPENVJ_MASK_MODEL` + fallback, `MachineProfile` invalidation по `modelId`, state-reset логику).

---

## 5. План верификации и критерии готовности Трека 4

1. **Pure `net10.0` (`OpenVJ.Tests`):**
   - Юнит-тесты геометрии letterbox/unletterbox (`16:9`, `9:16`, `1:1`, clamp без bleed), NaN-safe пост-процессинга, SHA-256 верификации манифеста (`OPENVJ_MASK_MODEL` override + checksum mismatch fallback) и `ResetState` контрактов.
2. **Windows & ORT (`OpenVJ.Tests.Windows`):**
   - Контрактные тесты шейдеров (`fx.cutout`, `fx.bg_replace`) с `uMaskSize` на `16:9`, `9:16` и `1:1` (CPU Skia golden-frames без смещения и обрезки краёв).
   - **Паритет `DirectML` vs `CPU`** (на реальной модели `rvm_mobilenetv3_fp32.onnx` из кэша/manifest): проверка отсутствия `NaN`/`Inf`, `MAE <= 0.015f` и `< 1.5%` пикселей с diff `> 0.08f` на 3-м рекуррентном кадре; проверка статического `ResetState()` (`ResetState()` делает кадр N+1 идентичным первому кадру после warmup без изменения форм тензоров).
   - **Тест качества маски на детерминированной локальной фикстуре:** лёгкий локальный портрет (~20–30 КБ CC0/public-domain JPG/PNG в `tests/OpenVJ.Tests.Windows/Assets/`, изолирован от `OpenVJ.Tests`): foreground `mean(alpha) >= 0.80`, background `mean(alpha) <= 0.15`, наличие мягкой полупрозрачной зоны границ (`0 < alpha < 255`), точное выравнивание маски на `16:9` и `9:16`.
3. **Live Performance & Allocation Gate (`Release`):**
   - Финальный живой прогон `OpenVJ.Host.Win` с `OPENVJ_METRICS_STDOUT=1` и активным `fx.cutout` / `fx.bg_replace` на `rvm_mobilenetv3_fp32.onnx`: подтвердить реальный `maskProvider` (DirectML/CPU), `mask Hz`, `MaskAgeMs`, `MaskDroppedFrames`, и `AllocBytesPerFrame < 2048 B/frame`.
