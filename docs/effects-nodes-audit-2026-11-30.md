# Аудит эффектов и вспомогательных нод — 2026-11-30

> **Reason for existence:** зафиксировать состояние 26 эффектов, 10 стресс-пассов и вспомогательных нод
> (control-граф, merge, output) одним документом с доказательствами, сценариями отказов и приоритетами.
> Документ отвечает на три вопроса: что добавить, что исправить, что улучшить. Он не заменяет
> [`spec-v2.2.md`](spec-v2.2.md) §7 и [`project-audit-2026-11-29.md`](project-audit-2026-11-29.md), а
> дополняет их по эффектам и нодам.

Снимок кода: ветка `feat/phase1-mvp`, HEAD `ac4738a`. Аудит статический: приложение, GPU и UI не
запускались. Номера строк соответствуют снимку; при расхождении ищите по приведённой цитате.

**Легенда достоверности:**

- **[К]** — подтверждено чтением кода в этом аудите.
- **[А]** — найдено агентским аудитом, построчно не перепроверялось.
- **[Р]** — вывод требует запуска/рендера на реальном кадре.
- **[О]** — проверено и опровергнуто (в дефекты не включать).

---

## 0. Резюме

**Состав каталога соответствует спеке, поведение — нет.**

- Все 25 эффектов §7.4 плюс `core.merge` объявлены; `EffectCatalog.CreateAll` содержит 26 записей
  (`src/OpenVJ.Effects/EffectCatalog.cs:17-33`). [К]
- Два генератора — честные заглушки: `gen.image` и `gen.video_loop` объявляют `path` (Texture), но не
  декодируют ассет (`src/OpenVJ.Effects/Catalog/GeneratorEffects.cs:36,161-219`). [К]
- Четыре feedback-эффекта — аппроксимации без настоящей истории: `SkSlEffect` всегда биндит
  `GetHistoryFrame(1)`, глубина `WithHistory(8)` игнорируется (`src/OpenVJ.Effects/SkSlEffect.cs:293-298`,
  `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs:54,61`). [К]
- `fx.frame_hold` не удерживает кадр: это периодический фейд с частотой `1/holdSec`
  (`FeedbackEffects.cs:150-169`). [К]
- В каталоге нет базовых VJ-операций: transform (перенос/масштаб/поворот), цветокоррекция, blur,
  video switch. Это не «ещё эффекты», а отсутствующие строительные блоки. [К]
- Единого resolution-контракта нет: часть эффектов resolution-aware (`uResolution`), часть считает в
  жёстких 1280×720, хотя Output поддерживает 720p–2160p
  (`src/OpenVJ.Core/Scene/OutputNodeCatalog.cs:18,84-91`). [К]
- Вспомогательные ноды: 7 control-нод, `core.merge`, `core.output`. `ctrl.midi_in.softTakeover`
  объявлен, но не читается; `ctrl.random` при подключённом clock игнорирует режим и частоту; дефолты
  `ControlEdge` противоречат документации. [К]

**Главный вывод.** Сначала исправлять корректность (resolution, история, семантика нод, дефолты
кабелей), затем добавлять фундамент (transform, color grade, blur, kaleidoscope, pixelate, mirror;
constant/beat/smooth/gate), затем — настоящие feedback-эффекты и ассет-пайплайн. Текст, LUT и bloom —
после появления ассет-пайплайна и третьего прохода.

---

## 1. Метод и границы

Проведены четыре независимых трека:

1. **Код эффектов.** Прочитаны `EffectCatalog`, `SkSlEffect`, `PassEffects`, `GenPlasmaEffect` и шесть
   каталожных файлов; контракт `OpenVJ.Plugin.Contract`; сверка со спекой §7.4.
2. **Вспомогательные ноды.** `ControlNodeCatalog`, `OutputNodeCatalog`, `NodeKind`, `ControlEdge`,
   `SceneGraph`, `SceneCompiler`, `GraphScheduler`, `ControlGraphEvaluator`, `ModulationMatrix`,
   `DeckPair`; UI-маппинг `NodeLabels`/`ParamFormat`.
3. **Тесты и интеграция.** `tests/OpenVJ.Tests*`, пресеты, MIDI-сериализация, golden-инфраструктура;
   сверка с уже известными дефектами `project-audit-2026-11-29.md`, чтобы не дублировать.
4. **Внешние каталоги.** Resolume, OBS shaderfilter, TouchDesigner CHOP, Hydra — как референс для
   добавлений.

Проверено вручную чтением кода: все ключевые P0-находки, таблицы параметров, истории, слияние,
control-эвалюатор. Не проверено запуском: реальный рендер на разных разрешениях, premultiplied-цепочки,
поведение кольца истории на первом кадре, маска-writer, производительность на минимальном GPU.

### 1.1. Проверено и опровергнуто

Две находки агентских отчётов при проверке кода не подтвердились — их **не** нужно «исправлять»:

- **[О] Кроссфейдер не гасит единственную живую деку.** `DeckPair` передаёт в `Merge` один валидный
  вход при `count == 1` (`src/OpenVJ.Control/Banks/DeckPair.cs:316-330`), а `Merge` применяет opacity
  только ко второму и последующим входам; первый валидный вход рисуется `Src` с белым цветом
  (`src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs:590-599`). Одна живая дека презентуется в
  полную силу — это корректная деградация. [К]
- **[О] Ошибка компиляции шейдера не роняет приложение.** `DeckPair.Load` и `DeckPair.Flush` ловят
  исключение и сохраняют предыдущий банк/сцену (`DeckPair.cs:71-80,413-427`). Проблема в
  гранулярности: отклоняется вся правка банка, а не одна нода; проактивной валидации каталога при
  старте нет. [К]

---

## 2. Как устроены эффекты и ноды (контекст для решений)

### 2.1. Эффекты

- `IEffect` — декларация: `Id`, `Title`, `Category`, `Params`, `Create(IEffectHost)`.
- `SkSlEffect` — универсальный эффект на 1–2 fullscreen-прохода. Униформенный блок собирается из
  объявленных параметров; упаковка **tight** (float4/float3 не выравниваются по std140); Texture/Curve
  не занимают слот (`src/OpenVJ.Effects/SkSlEffect.cs:163-189`). [К]
- Режим two-pass: промежуточная текстура через `RentTempTexture`, `tempDivisor` масштабирует её размер;
  второй проход читает её как `srcTex`. [К]
- История: `WithHistory(n)` требует child `histTex`; экземпляр вызывает `DrawPass2(..., GetHistoryFrame(1), ...)`
  — **всегда один кадр**, независимо от `n` (`SkSlEffect.cs:291-299`). [К]
- Auto-параметры `uTime`/`uResolution` объявляются как `EffectParam(..., AutoDriven: true)`, движок
  пишет их в `ParamLayout.Resolve`; UI их скрывает (`src/OpenVJ.Core/Scene/ParamLayout.cs:74-93`,
  `src/OpenVJ.Desktop/Ui/NodeParamsViewModel.cs:117`). [К]
- Маски: `fx.cutout`/`fx.bg_replace` читают child `maskTex`; `RequiresPersonMask` выводится из наличия
  строки `maskTex` в источнике (`SkSlEffect.cs:219-231`). [К]

### 2.2. Вспомогательные ноды

- `ControlNodeCatalog` — единственный источник описаний control-нод: порты, параметры, enum-подписи
  (`src/OpenVJ.Core/Scene/ControlNodeCatalog.cs:72-309`). [К]
- `ControlGraphEvaluator` — предкомпилированный план control-подграфа; вычисление на кадре без
  аллокаций. Порты: Scalar, Trigger, Spectrum; Video и Spectrum не смешиваются
  (`ControlNodeCatalog.cs:117-126`). [К]
- `ControlEdge` — кабель от выхода control-ноды к входу другой control-ноды или к параметру видео-ноды:
  `TargetComponent`, `Amount`, `Offset`, `RangeMin/Max`, `Curve`, `Bipolar`, `Bypass`
  (`src/OpenVJ.Core/Scene/ControlEdge.cs:14-26`). [К]
- `SceneCompiler` — Kahn с детерминированным порядком, переиспользование слотов по last-consumer,
  терминальный слот закреплён (`src/OpenVJ.Core/Scene/SceneCompiler.cs:130-219`). [К]
- `GraphScheduler` — исполняет видео-проход, control-шаги пропускает; параметры резолвятся через
  `ParamLayout`, затем модуляция, затем instance. [К]
- `core.merge` — не эффект: `Create` бросает `NotSupportedException`, слияние выполняет
  `IRenderContext.Merge`/backend (`src/OpenVJ.Effects/Catalog/CompositeEffects.cs:29-46`,
  `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs:572-614`). [К]

Понимание этих механизмов важно, потому что половина «дефектов» — это не ошибки математики, а
несоответствие контракта (resolution, история, дефолты, семантика портов).

---

## 3. Эффекты: подробный разбор

### 3.1. Сводная матрица

| id | Категория | Проходов | `uResolution` | История | Вердикт |
|---|---|---:|---|---:|---|
| `fx.rgb_shift` | Glitch | 1 | да | — | ✅ корректен |
| `fx.chroma_bleed` | Glitch | 2 | нет | — | ⚠️ пиксельные константы, странный `softness` |
| `fx.scanlines` | Glitch | 1 | да | — | ✅ корректен |
| `fx.block_glitch` | Glitch | 1 | нет | — | ⚠️ блоки в пикселях, seed только время |
| `fx.pixel_sort` | Glitch | 1 | нет | — | ⚠️ rank-аппроксимация, окно в пикселях |
| `fx.vhs` | Glitch | 1 | да | — | ⚠️ джиттер в пикселях, хэш на больших `uTime` |
| `fx.bad_tracking` | Glitch | 1 | да | — | ✅/⚠️ хэш на больших `uTime` |
| `fx.ascii` | Stylize | 1 | нет | — | ❌ точечная матрица, не ASCII |
| `fx.dither` | Stylize | 1 | нет | — | ⚠️ Bayer не нормирован |
| `fx.halftone` | Stylize | 1 | да | — | ✅ корректен |
| `fx.posterize` | Stylize | 1 | нет | — | ⚠️ premul-округление |
| `fx.kuwahara` | Stylize | 2 | нет | — | ⚠️ 8 тапов/сектор, нечётный край |
| `gen.plasma` | Generator | 1 | да | — | ❌ нет `scale`/`palette`, аспект |
| `gen.noise` | Generator | 1 | нет | — | ⚠️ база 720 px |
| `gen.gradient` | Generator | 1 | нет | — | ❌ жёстко 1280×720 |
| `gen.image` | Generator | 1 | нет | — | ❌ заглушка |
| `gen.video_loop` | Generator | 1 | нет | — | ❌ заглушка |
| `fx.trails` | Feedback | 1 | да | 1 | ✅ настоящий feedback |
| `fx.datamosh_lite` | Feedback | 1 | да | 1 | ❌ не block matching |
| `fx.frame_hold` | Feedback | 1 | нет | 1 | ❌ периодический фейд |
| `fx.ghost` | Feedback | 1 | да | 8 (исп. 1) | ⚠️ один кадр, угловые тапы |
| `fx.slit_scan` | Feedback | 1 | да | 8 (исп. 1) | ⚠️ один кадр, сдвиг |
| `fx.cutout` | MaskKey | 1 | да | — | ✅ при валидной маске |
| `fx.bg_replace` | MaskKey | 1 | да | — | ❌ alpha=1, `fit` мёртв |
| `fx.luma_key` | MaskKey | 1 | нет | — | ⚠️ `spill` — десатурация |
| `core.merge` | Composite | — | — | — | ⚠️ Normal==AlphaOver, opacity |

### 3.2. Glitch-пак

**`fx.rgb_shift`** — `amount=0.01 (0..0.05)`, `angle=0 (0..1)`, `splitMode=0 (enum)`, `uResolution`.
Сдвиг — доля ширины кадра, поэтому ведёт себя одинаково на 720p и 4K. Три сэмпла: `p`, `p±off`; режим
swaps R/B. **Вывод: эталон для остальных — resolution-aware, без замечаний.** [К]
`src/OpenVJ.Effects/Catalog/GlitchEffects.cs:74-94`.

**`fx.chroma_bleed`** — `amount=0.3`, `softness=0.5`; два прохода, `tempDivisor=1`.
Первый проход оценивает chroma как `length(rgb - luma)`, тянет соседние R/B в хрома-доминантные
области; второй — 5-tap blur. Проблемы:
- смещения фиксированные: `d = weight * 24.0` px и радиус `1..8` px — на 1080p/4K визуально мельче; [К]
- комментарий «softness наклоняет ось от горизонтали к диагонали» не соответствует формуле
  `float2(1, mix(1,-1,softness))`: при 0.5 ось горизонтальна, крайние значения — диагонали; [К]
- два полных прохода на полном разрешении, хотя первый можно считать в half-res.
`GlitchEffects.cs:97-136`.

**`fx.scanlines`** — `thickness=.35`, `frequency=.5`, `intensity=.5`, `roll=.3`, `uTime`, `uResolution`.
Число строк `mix(64,720,frequency)` абсолютное; фаза катится от `uTime`. Resolution-aware по Y.
**Вывод: корректен**; число строк можно трактовать как художественный выбор. [К] `:139-158`.

**`fx.block_glitch`** — `blockSize=16 (4..64)`, `probability=.35`, `shift=.25`, `rgbSplit=.2`, `uTime`.
Блок `floor(p/size)`, seed `floor(uTime*6)`, случайный сдвиг и RGB-сплит. Проблемы:
- нет `uResolution`, размер блока задан в выходных пикселях — на 4K блоки в 3 раза мельче; [К]
- нет seed-параметра: рисунок детерминирован только временем, повторяемость шоу ограничена; [К]
- `float2 jitter` даёт смещение до `size*2`, что на маленьких блоках выглядит как полный разрыв. [К]
`:161-187`.

**`fx.pixel_sort`** — `threshold=.5`, `direction=0`, `maxRun=24 (16..32)`.
Это не сортировка, а rank-displaced: 16 тапов вдоль направления, ранг целевой luma задаёт, откуда
взять замену; сортируются только пиксели выше порога. Комментарий честно это признаёт. Проблемы:
- визуально слабее классического pixel sort; [Р]
- окно `run` в пикселях, не масштабируется; [К]
- `direction` — доля оборота, не угол в градусах; UI-подпись не объясняет. [К]
`:193-221`.

**`fx.vhs`** — `jitter=.3`, `bleed=.3`, `noise=.25`, `vignette=.35`, `uTime`, `uResolution`.
Построчный джиттер, хрома-блид, зерно, виньетка; tick 24 Гц. Проблемы:
- амплитуда джиттера 12 px и bleed 8 px фиксированы; [К]
- `hash11(x) = fract(sin(x*78.233)*43758.5453)` при `x = line + tick*7.13`; через десятки минут
  аргумент уходит в 10^5–10^7, sin теряет точность — зерно/джиттер вырождаются. Это противоречит
  precision-safe хэшу, уже применённому в `gen.noise` (`GeneratorEffects.cs:63-68`); [К]
- `uResolution` используется только для виньетки. [К]
`:224-252`.

**`fx.bad_tracking`** — `tearSize=.35`, `freq=.5`, `noise=.3`, `uTime`, `uResolution`.
Полосы, случайный горизонтальный сдвиг 12 Гц, амплитуда — доля ширины. Хороший пример
resolution-aware подхода. Тот же риск хэша на больших `uTime`. [К] `:255-277`.

### 3.3. Stylize-пак

**`fx.ascii`** — `cell=8 (4..24)`, `charset=0 (0..1)`, `colorMode=0 (0..1)`.
Рисуется матрица 3×5 точек: `dotGrid = floor(fract(p/cell) * (3,5))`, яркость ячейки выбирает, сколько
точек зажечь. Это **не ASCII**: глифы не читаются, `charset` лишь сдвигает порог, атласа нет
(`StylizeEffects.cs:47-75`). Спека §7.4 требует атлас глифов и `uniform shader glyphAtlas`; текущий
pass-seam умеет биндить только `srcTex`, поэтому автор пошёл на процедурную замену. Следствия:
- визуально это dot-matrix, а не «ASCII-новости»; [Р]
- `cell` в пикселях, нет `uResolution`; [К]
- premultiplied-нарушение: `ink = 0.92` при alpha ячейки < 1 даёт RGB > alpha. [К]
`:51-76`.

**`fx.dither`** — `bayerLevel=4 (2..8)`, `paletteSize=.5`.
Bayer 2/4/8 и квантование каналов. Матрица строится рекурсивно, но значения лежат в `0..0.9375`, а не
`0..1` — порог систематически смещён, картинка чуть темнее ожидаемой. [К] `:79-109`.
Палитра — только равномерное квантование, не произвольная палитра из спеки. [К]

**`fx.halftone`** — `dotSize=.5`, `angle=0`, `frequency=.5`, `uResolution`.
Повёрнутая решётка, радиус точки от инверсной luma; `cells` и шаг привязаны к `uResolution.y`.
Единственный Stylize-эффект, полностью учитывающий разрешение. [К] `:113-137`.

**`fx.posterize`** — `levels=6 (2..16)`. `floor(c*steps+0.5)/steps`; при alpha < 1 округление вверх
может дать RGB > alpha — после `cutout` это светлый ореол при AlphaOver. [К] `:140-151`.

**`fx.kuwahara`** — `radius=2 (1..4)`, два прохода, `tempDivisor=2`.
Первый проход в half-res: 4 сектора, по 8 тапов на кольце радиуса `r`, выбирается минимальная
дисперсия; второй — 5-tap upscale. Проблемы:
- это не полноценное окно Кувахары, а разреженное кольцо — качество ниже классического, но бюджет
  iGPU соблюдён; [Р]
- `_width / _tempDivisor` целочисленно: при нечётном размере последний столбец/строка не сэмплируются
  (`SkSlEffect.cs:305-306`). [К]
`:157-208`.

### 3.4. Генераторы

**`gen.plasma`** — hand-written, `speed=1 (0..4)`, униформы `iTime`/`iResolution`, 3 синус-поля и
фиксированная косинусная палитра. Проблемы:
- нет `scale` и `palette` из спеки §7.4; [К]
- `uv = (p / iResolution) * 2 - 1` без поправки на аспект: на 16:9 круги становятся эллипсами; [К]
- `Create` игнорирует переданный `host` и использует delegate, захваченный при создании каталога:
  при смене backend/host (device lost) инстанс скомпилирует шейдер против старого host. [А]
`src/OpenVJ.Effects/GenPlasmaEffect.cs:10-45`.

**`gen.noise`** — `scale=8 (1..32)`, `speed=1 (0..4)`, `octaves=4 (1..6)`, `palette=.5`, `uTime`.
6-октавный value-noise FBM, precision-safe `hash21`, косинусная палитра. Проблемы:
- база координат `p / 720.0` — не resolution-aware: на 1080p паттерн другого масштаба, на 4K ещё
  мельче; [К]
- генератор обязан «дотронуться» до `srcTex`, иначе pass-seam теряет слот: используется
  `srcTick = 1 - max(0, -srcTex.eval(p).a)`; работает, но хрупко и завязано на unorm alpha. [К]
`:55-110`.

**`gen.gradient`** — `type=0 (0..2)`, `stops=3 (2..4)`, `animate=.5`, `uTime`.
Линейный/радиальный/конический градиент. Жёстко `uv = p / float2(1280,720)`: на 1080p `uv` выходит за
1, `clamp` обрезает рисунок; на 4K работает только левый верхний угол. [К] `:140`.
Это самый явный resolution-дефект каталога вместе с `gen.image`/`gen.video_loop`.

**`gen.image`** — `path` (Texture, не используется), `fit=0 (0..2)`, `parallax=.25`, `uTime`.
Рисует шахматную пластину с рамкой; `parallax` двигает её синусом времени. Проблемы:
- это заглушка, а не изображение; [К]
- `fit`: ветка cover даёт пластину 16:9 на 16:9-кадре, т.е. 56% ширины; `fit=2` неотличим от дефолта; [К]
- клетки шахматки не квадратные из-за деления только по X; [К]
`:161-194`.

**`gen.video_loop`** — `path` (Texture, не используется), `speed=1`, `seekLoop=true`, `uTime`.
Синтетический клип: полосы перфорации, рампа, playhead; `seekLoop` выбирает wrap/hold. Заглушка. [К]
`:196-221`.

### 3.5. Feedback-пак

Общая архитектурная проблема: `WithHistory(n)` обещает `n` кадров, но `SkSlEffect.Process` всегда
биндит `GetHistoryFrame(1)` (`SkSlEffect.cs:291-299`). Движок при этом держит кольцо глубины 8 для
`ghost`/`slit_scan` — 7 лишних полных RGBA-кадров (при 1080p ≈ 8 МБ каждый). Это одновременно
нарушение спеки §7.4 и лишняя память. [К]

**`fx.trails`** — `decay=.86 (.8..99)`, `zoom=1.01 (.9..1.1)`, `rotate=0 (-.25..25)`, `blend=.5`,
`uResolution`, history 1. Реальный feedback: `mix(src, hist после inverse zoom/rotate, decay)`.
Работает через `CommitHistory` после исполнения деки
(`src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs:449-485`). **Вывод: корректен.** [К]
`FeedbackEffects.cs:70-101`.

**`fx.datamosh_lite`** — `flow=.35`, `blockSize=16 (4..64)`, `smear=.5`, `respawn=.25`, `uTime`,
`uResolution`, history 1. Каждая ячейка берёт блок из предыдущего кадра по псевдослучайному вектору;
настоящего block matching нет. Дополнительно `dir = (cos(r1*2π), sin(r2*2π))` — не единичный вектор,
поэтому амплитуда `flow` гуляет по ячейкам в 0.7–1.4 раза. [К]
`:103-143`. Это осознанная аппроксимация (комментарий ссылается на phase-2 seam), но имя обманывает:
пользователь ждёт motion-vector датамош.

**`fx.frame_hold`** — `holdSec=.5 (.05..4)`, `release=false`, `uTime`, history 1.
`ramp = smoothstep(0, .25, fract(uTime / span))`; при `release=false` картинка каждые `holdSec`
прыгает в live и снова затухает к held. Это фликер `1/holdSec` Гц, а не «захват кадра и отпускание с
кроссфейдом» из спеки (`spec-v2.2.md:442`). `holdSec` управляет скоростью фейда, а не длительностью
удержания. [К] `FeedbackEffects.cs:150-169`.

**`fx.ghost`** — `copies=4 (2..8)`, `spread=.25`, `opacityCurve=.5`, `uResolution`, объявлено history 8.
Все копии — тапы одного кадра истории со сдвигом по углу; это не N кадров кольца. Визуально даёт
«расщепление», а не шлейф из прошлых кадров. [К] `:171-204`.

**`fx.slit_scan`** — `timeWindow=.5`, `slices=8 (2..24)`, `uTime`, `uResolution`, history 8.
Полоса выбирает `phase` от индекса полосы и `uTime`, сдвигает сэмпл внутри одного кадра истории.
Время полосы не соответствует её моменту; при `timeWindow=0` всё равно миксуется до 35% истории
(`clamp(phase * mix(0.35, 1.0, 0), ...)`), т.е. минимум параметра не выключает эффект. [К] `:206-234`.

### 3.6. Mask/Key-пак

**`fx.cutout`** — `model=0 (0..1)`, `refine=.5`, `feather=.3`, `uResolution`, `maskTex`.
Маска читается как `maskTex.eval(p/uResolution*256).a`; model переключает binary/soft, refine
сжимает/расширяет, feather сглаживает; выход premultiplied. При корректной записи маски в alpha
(R8→Alpha8) это правильно. [К] Ограничение: 256² захардкожено под inference-карту; смена размера
маски потребует константы из FrameInfo. `MaskKeyEffects.cs:46-70`.

**`fx.bg_replace`** — `bgSource=0 (0..2)`, `fit=0 (0..2)`, `parallax=.3`, `uResolution`, `maskTex`.
Три процедурных фона: studio sweep, neon grid, colour bars. Проблемы:
- выход принудительно `alpha=1`, поэтому цепочка `cutout → bg_replace` теряет alpha, а `bg_replace`
  нельзя использовать как слой над чем-то ещё; [К]
- `fit` участвует только в ветке neon grid (`bgSource==1`), для sweep и bars параметр мёртв; [К]
- `parallax` — статический сдвиг от UV, не от центроида маски и не анимирован; [К]
- при `bgSource` вне 0..2 (из пресета) ветка else рисует colour bars. [К]
`MaskKeyEffects.cs:77-107`.

**`fx.luma_key`** — `threshold=.5`, `softness=.2`, `invert=false`, `spill=.3`.
Ключ по luma с soft band, инверсия, premultiplied выход. `spill` тянет весь RGB к собственной luma
(`mix(rgb, gray, spill*0.5)`), т.е. это глобальная десатурация, а не подавление зелёного spill.
Имя вводит в заблуждение; luma BT.601 на sRGB, `FrameInfo.Matrix/Range` игнорируются. [К]
`:113-132`.

### 3.7. Composite

**`core.merge`** — `blendMode=0 (0..6)`, `opacity=1`, `swapInputs=false`. Метаданные; исполняется
backend-ом. Проблемы:
- `BlendMode.Normal` и `BlendMode.AlphaOver` оба маппятся в `SKBlendMode.SrcOver`
  (`SkiaRenderBackend.cs:1180-1187`) — семь enum-значений дают шесть поведений; [К]
- `opacity` применяется только ко второму и последующим валидным входам; для одного входа параметр
  ни на что не влияет (`:590-599`). Для кроссфейдера это удобно, для ноды `Объединение` — неочевидно; [К]
- тесты покрывают 4 режима из 7: Normal, Multiply, Screen, AlphaOver
  (`tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs:100-104`); [К]
- `SceneCompiler` не проверяет `EffectId` у Merge: любой id проходит компиляцию, layout берётся
  только если id найден в реестре (`SceneCompiler.cs:51-58`). [А]
- `ReadMergeBuffer` ищет `"blendMode"`/`"opacity"`/`"swapInputs"` строками каждый кадр на каждый Merge
  (`src/OpenVJ.Core/Scene/GraphScheduler.cs:271-280`). Не аллокация, но лишняя работа. [К]

### 3.8. Стресс-пассы (`pass.*`)

10 эффектов для DoD-цепочки, не входят в `EffectCatalog`; использует `StressChain`. Проблемы:

- `pass.vignette` жёстко 720p: `p * (1/1280, 1/720) - 1`; при 1080p правая треть и края чёрные
  (`src/OpenVJ.Effects/PassEffects.cs:190-192`). Если стресс-цепочка когда-либо рендерится выше 720p,
  это Critical; [К]
- `pass.edge` считает `self` по luma, а соседей — по красному каналу, затем сравнивает разные
  величины; комментарий «Red channel as a cheap luma proxy» не соответствует коду; [К]
- `PassEffect` компилирует шейдер в `Process` (`_shader ??= ...`, `PassEffects.cs:103`), нарушая
  контракт `IEffectHost` «compile at instance creation, never on the frame path»; [К]
- `PassEffect.Create` игнорирует `host` и использует delegate каталога; [К]
- все пассы имеют `Category = Stylize`, включая glitch/hue; [К]
- `pass.scanline` ≈ `fx.scanlines`, `pass.posterize`/`pass.quantize` ≈ `fx.posterize`,
  `pass.chroma` ≈ `fx.rgb_shift`; дубли вне стресс-цепочки — мёртвый код. [К]
- `pass.ripple` центрирован в (640,360), `pass.vignette` — в 720p; resolution-контракт отсутствует. [К]

---

## 4. Вспомогательные ноды: подробный разбор

### 4.1. Control-ноды

| id | Kind | Входы | Выходы | Параметры |
|---|---|---|---|---|
| `ctrl.audio_in` | ControlSource | — | spectrum, level | gain 0..4, smooth 0..0.95 |
| `ctrl.audio_react` | ControlProcessor | spectrum (опц.) | envelope, trigger | band enum, threshold, attack, release |
| `ctrl.sine` | ControlSource | rateMod, reset | value | shape, rateHz, tempoSynced, phase, bipolar |
| `ctrl.random` | ControlSource | clock | value | mode, rateHz, tempoSynced, seed |
| `ctrl.midi_in` | ControlSource | — | value, gate | channel, controller, mode, softTakeover |
| `ctrl.math` | ControlProcessor | a, b | out | op, inMin/inMax/outMin/outMax, constB |
| `ctrl.mix` | ControlProcessor | in0..in3 | out | mode, weight0..3 |

**`ctrl.audio_in`** — читает 12 полос из `IModulationInput`; `level` — сглаженное среднее с gain;
порт `spectrum` пишет **gain**, а не спектр (`ControlGraphEvaluator.cs:305`). Это осознанный хак:
`audio_react` при подключённом кабеле трактует вход как gain-множитель
(`:311-335`). Проблема не функциональная, а контрактная: порт называется Spectrum, телеметрия
показывает константу gain, а не живые полосы. [К] Сглаживание компенсирует dt; при отсутствии пробы
оба выхода invalid. [К]

**`ctrl.audio_react`** — без кабеля берёт общую шину; с кабелем — gain из слота. Группы полос жёстко
привязаны к 12 полосам (`:594-623`); при другом числе полос Sub/High тихо дают 0. Threshold, attack,
release, trigger по фронту. [К]

**`ctrl.sine`** — фаза в циклах: `ContinuousBeats * rateHz` при sync, иначе `TimeSeconds * rateHz`;
`rateMod` масштабирует частоту и накапливает фазу; reset по фронту; bipolar даёт -1..1. [К]
Замечание: при `tempoSynced=true` подпись `rateHz` не объясняет, что это «циклов на удар», а UI-превью
считает `time * bpm/60 * rateHz` и не учитывает rateMod/reset (`ModulationMath.cs:62-81`). [А]

**`ctrl.random`** — без clock: hash по индексу цикла, режимы Hold/Smooth/Trigger. С подключённым
clock: **только** Hold по фронту; `mode`, `rateHz`, `tempoSynced` игнорируются, хотя видны в
инспекторе (`ControlGraphEvaluator.cs:401-412`). [К] Это либо баг, либо недосказанное ограничение.

**`ctrl.midi_in`** — канал/контроллер/режим; 5 режимов (Continuous, NoteGate, NoteVelocity, Toggle,
Trigger). Проблемы:
- `softTakeover` объявлен (`ControlNodeCatalog.cs:247`), но `EvalMidiIn` читает только индексы 0..2
  (`ControlGraphEvaluator.cs:429-431`); soft-takeover реализован только в `ControlRouter` для MIDI-map,
  не для ноды; [К]
- диапазоны: каталог `channel 0..16`, `controller 0..127`; движок клампит `0..15` и `0..130`
  (`:429-430`). Канал 16 недостижим, CC 128–130 — мёртвая зона; канал 0 — wildcard, это реализовано в
  `MidiModulationInput.cs:95,123`; [К]
- `mode` 0..4 клампится корректно. [К]

**`ctrl.math`** — 8 операций: Multiply, Add, Subtract, Min, Max, Remap, Invert, Clamp; незадействованный
B заменяется на `constB`; Remap защищён от нулевого span; нефинит → 0. [К]
UX: in/out-диапазоны показываются для всех операций, хотя нужны только Remap; группа A уже планирует
четыре отдельные math-ноды. [К]

**`ctrl.mix`** — Sum, Average, Multiply, Select. Невалидные входы пропускаются; `Average` делит на
число валидных входов, поэтому отключение источника усиливает оставшиеся; `Multiply` начинает с 1, но
умножает уже взвешенные значения; `Select` возвращает взвешенное значение, а не чистый выбор
(`ControlGraphEvaluator.cs:520-550`). [К] Названия обещают больше, чем делают.

### 4.2. Merge, Output, источники

**`core.merge`** — см. §3.7. В планировщике входы 2..4; `swapInputs` меняет порядок; при отсутствии
валидных входов очищает слот. [К]

**`core.output`** — не исполняется; `OutputNodeCatalog.Read` берёт первую Output-ноду графа
(`OutputNodeCatalog.cs:42-58`), `ResolutionIndex` 0 = viewport, 1..4 = 720p..2160p, `FpsIndex` 0 =
display. Проблемы:
- `Enabled` Output-ноды ни на что не влияет: компилятор берёт первую ноду без проверки
  (`SceneCompiler.cs:36-40`); [А]
- несколько Output-нод допустимы, но презентуется первая; [К]
- нет выбора монитора, цветового диапазона/формата, аудиодорожки — monitor+audio уже в группе A. [К]

**Источники** — только камера и видеофайл (`src.` id задаёт shell). Тест-паттерна, solid-цвета или
checker-фона как Source нет; генераторы занимают нишу Effect-нод, но требуют входного слота и
drop-семантики канваса. [К]

### 4.3. Кабели, валидация, планировщик

- `ControlEdge` docs обещают для signal-портов unity pass-through `(Amount=1, Bipolar=false)`, но
  дефолты записи — `Amount=0.5`, `Bipolar=true` (`ControlEdge.cs:9-11,19-25`); десериализатор при
  отсутствии полей ставит те же 0.5/true (`src/OpenVJ.Core/Presets/ScenePresetSerializer.cs:417-419`),
  UI для портов — 1/false (`src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs:1160-1166`). Частично
  записанный пресет даёт gain 0.5 у спектра и инвертирует `rateMod`/`reset`. [К]
- `SceneGraph` валидирует только `TargetComponent 0..3`, но не существование параметра/порта и не
  число слотов (`src/OpenVJ.Core/Scene/SceneGraph.cs:167-190`); evaluator молча пропускает неизвестную
  цель (`ControlGraphEvaluator.cs:934-940`). UI рисует кабель, который никуда не идёт. [А]
- `TargetComponent` игнорируется при модуляции параметров control-нод: всегда компонент 0
  (`ControlGraphEvaluator.cs:240`). Сейчас все control-параметры скалярные, поэтому латентно. [А]
- `GraphScheduler.ApplyNodeEdits` сверяет число нод и `InstanceId/Kind/EffectId`, но не рёбра
  (`GraphScheduler.cs:81-96`). Сегодня `StageEdit` сохраняет топологию (`DeckPair.cs:394`), поэтому
  дефект латентный; контракт метода ложный. [К]
- `ModRoute` ищет цель только среди `IEffect` (`ModulationMatrix.cs:198-205`); параметры control-нод
  адресуются только через `ControlEdge`. Если UI/пресет пишет `ModRoute` на `ctrl_sine/rateHz`, он
  молча отбрасывается. [А]
- `ParamLayout.ClampFinite` превращает NaN в минимум диапазона (`ParamLayout.cs:177-178`): для
  threshold это максимальная чувствительность, для rateHz — минимальная частота. Безопаснее default
  или удержание последнего значения. [К]
- Метки: все Merge называются «Объединение», все Output — «Выход» (`src/OpenVJ.Desktop/Ui/NodeLabels.cs:46-52`);
  различать несколько нод нельзя. [А]

---

## 5. Системные дефекты (cross-cutting)

### 5.1. Resolution-контракт

**Доказательство.** Output поддерживает 720p/1080p/1440p/2160p (`OutputNodeCatalog.cs:18,84-91`).
Часть эффектов объявляет `uResolution` и нормируется на него (`fx.rgb_shift`, `fx.scanlines`,
`fx.vhs`, `fx.bad_tracking`, `fx.halftone`, feedback-пак, mask-пак). Другая часть считает в
1280×720 или в пикселях:
`GeneratorEffects.cs:89,140,174,209`; `StylizeEffects.cs:63-65`; `GlitchEffects.cs:110,180,240`;
`PassEffects.cs:190-192,218`.

**Сценарий отказа.** Пользователь ставит Output = 1080p и включает `gen.gradient` или
`gen.video_loop`: рисунок занимает левые 2/3 кадра, playhead не доходит до края, рамка `gen.image`
рисует тёмную полосу справа/снизу. На 4K `pass.vignette` в стресс-цепочке затемняет почти весь кадр.
[К/Р]

**Исправление.** Ввести обязательный auto-uniform `uResolution` для всех эффектов и правило: ни одна
пиксельная константа не живёт в шейдере без нормировки. Для UV использовать
`p / uResolution` с поправкой на аспект там, где важна форма (радиальные эффекты, шум, плазма,
шахматка). Добавить тест-матрицу: один и тот же эффект на 720p/1080p/2160p, сравнение
нормированных кадров/позиций признаков.

### 5.2. История кадров

**Доказательство.** `SkSlEffect.Process` всегда передаёт `GetHistoryFrame(1)` (`SkSlEffect.cs:297`).
`fx.ghost` и `fx.slit_scan` объявляют `WithHistory(8)` (`FeedbackEffects.cs:54,61`), `fx.trails`,
`fx.datamosh_lite`, `fx.frame_hold` — 1. Backend хранит кольцо 16 кадров
(`src/OpenVJ.Platform.Win/Rendering/HistoryRing.cs:13`), но API эффекта даёт только один.

**Последствие.** Спека §7.4 для ghost/slit_scan не выполняется; память тратится; `fx.frame_hold` не
может захватить кадр, потому что у него нет собственной capture-текстуры.

**Исправление.** Два варианта:
1. Расширить pass-seam: child-слоты `histTex1..histTexN` (или texture array) и `DrawPassN`; эффект
   сам выбирает кадры.
2. Оставить один кадр, но честно уменьшить `WithHistory` до 1 и переименовать эффекты в
   «Ghost (split)», «Slit (offset)», «Datamosh (smear)», пока нет мульти-истории.

Первый вариант — правильный, второй — дешёвый и честный. Промежуточный компромисс: добавить
`GetHistoryFrame(2)`/`(4)` как отдельные child-слоты только для ghost/slit_scan.

### 5.3. Premultiplied alpha и цвет

Поверхности — premultiplied (`SKAlphaType.Premul`), и `cutout`/`luma_key` корректно масштабируют RGB
на alpha. Но `fx.ascii`, `fx.posterize`, `pass.edge` добавляют/округляют RGB без учёта alpha. После
`cutout` цепочка `cutout → ascii → merge(AlphaOver)` даёт светлый ореол. [К/Р]
Все luma-формулы — BT.601 по sRGB-значениям; `FrameInfo.Matrix/Range` не использует ни один эффект.
Для захвата BT.709 limited-range это ошибка оттенков на насыщенных цветах. [К]
Исправление: общий SkSL-прелюд с `luma709`, `premul`/`unpremul`, `safeDiv`, precision-safe `hash21`;
передавать цветовую матрицу/диапазон в uniform, если эффект чувствителен к luma.

### 5.4. Валидация шейдеров и деградация

Компиляция ленивая: `SkSlEffect.Create` компилирует все проходы (`SkSlEffect.cs:150-161`), ошибка
бросает исключение; `DeckPair.Load/Flush` ловит его и сохраняет предыдущий банк/сцену
(`DeckPair.cs:71-80,413-427`). Приложение не падает, но:
- ошибка обнаруживается только при инстанцировании конкретной ноды;
- отклоняется вся правка банка, а не одна нода;
- нет prewarm/валидации каталога при старте.

Исправление: при инициализации сессии прогнать `Create` для всех зарегистрированных эффектов на
реальном host (или headless SkSL-компилятором) и логировать; при ошибке одной ноды подставлять
passthrough-инстанс, а не отвергать банк. CI-теория уже компилирует все проходы
(`tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs:79`), но это не защищает от расхождения
backend-а и runtime.

### 5.5. Пресеты и эволюция параметров

- `ReadParams` принимает произвольные ключи без сверки с декларацией
  (`src/OpenVJ.Core/Presets/ScenePresetSerializer.cs:280-330`); `ParamLayout.Resolve` подставляет
  default при отсутствии ключа. Добавление параметра безопасно, переименование — тихая потеря
  значения, удаление — мёртвый ключ в JSON. [А]
- Неизвестный `effectId` проходит десериализацию и падает только на компиляции
  (`SceneCompiler.cs:49-57`); неизвестный `NodeKind` отвергает весь пресет. [А]
- `ControlTargetKind` — 8 значений, но JSON-схема `OpenVJ.map/1` покрыта одним тестом; нет правила
  «новый kind = bump schema». [А]
- Для `ControlEdge` частичный JSON (без `amount`/`bipolar`) получает 0.5/true — см. §4.3. [К]

Исправление: версионировать не только документ, но и схему параметров; при загрузке сверять ключи с
декларацией и логировать переименованные/неизвестные; тест «старый JSON + новая нода/эффект».

### 5.6. Тесты

Сильные стороны: каждый эффект компилируется и инстанцируется на CPU-Skia; проверяются диапазоны
параметров, pass-count, auto-time, mask bus; scheduler/compiler/preset-тесты есть.

Пробелы:
- нет reference-golden: `EffectGoldenTests` проверяет детерминизм, непустой кадр и эвристики, но не
  сравнивает с эталонным PNG с допуском (спека §7.4 требует); [К]
- нет resolution-матрицы; [К]
- merge: 4 режима из 7, нет 3–4 портов end-to-end; [К]
- нет сценария premultiplied-цепочки cutout → stylize → merge; [К]
- нет теста «все эффекты инстанцируются на старте» с реальным host; [А]
- нет round-trip всех control-нод и `ControlEdge` после загрузки; [А]
- `PassEffects` — параллельная фабрика 10 эффектов, не входящая в каталог; тест проверяет только
  уникальность id, не дрейф с каталогом. [А]

---

## 6. Что исправить: приоритетный список

### P0 — видно пользователю или нарушает спеку

| # | Дефект | Доказательство | Исправление |
|---|---|---|---|
| P0-1 | Resolution-контракт | §5.1 | `uResolution` во всех эффектах + тест-матрица |
| P0-2 | Фиктивная история | `SkSlEffect.cs:297`, `FeedbackEffects.cs:54,61` | мульти-история или честная глубина 1 |
| P0-3 | `frame_hold` не удерживает | `FeedbackEffects.cs:162` | capture-текстура + crossfade, release = trigger |
| P0-4 | Генераторы-заглушки | `GeneratorEffects.cs:36,161-219` | декодер или убрать из палитры |
| P0-5 | Дефолты `ControlEdge` | `ControlEdge.cs:9-11,19-25`; serializer 417-419 | фабрики `ForPort`/`ForParam` |
| P0-6 | `midi_in` softTakeover/диапазоны | `ControlNodeCatalog.cs:244-247`; evaluator 429-431 | читать параметр, выровнять диапазоны |
| P0-7 | Нет startup-валидации | `DeckPair.cs:71-80` | prewarm каталога + per-node passthrough |

### P1 — качество и семантика

1. `fx.bg_replace`: сохранять alpha, `fit` для всех фонов, parallax от маски.
2. Premultiplied-дисциплина: `ascii`, `posterize`, `pass.edge`.
3. `fx.ascii`: настоящие глифы или переименование в Dot Matrix.
4. `datamosh`/`ghost`/`slit_scan`: честные имена/док или реализация после мульти-истории.
5. `core.merge`: развести Normal/AlphaOver, определить opacity, тесты 7 режимов и 3–4 портов.
6. Валидация control-кабелей в `SceneGraph` + подсветка.
7. Проверка рёбер в `ApplyNodeEdits` (или assert).
8. `uTime` wrap + precision-safe hash во всех эффектах.
9. NaN-параметр → default, не минимум.
10. Переименовать порт `audio_in.spectrum` → `gain` или сделать реальную шину полос.
11. `ctrl.random`: соблюдать mode/rate при clock или скрыть их.
12. Output.Enabled, уникальные имена Merge/Output.
13. Мелочи: `chroma_bleed.softness`, Bayer-нормировка, `slit_scan.timeWindow=0`, нечётный край
    Kuwahara, `luma_key.spill` → `desaturate`, `core.merge` Title.

### P2 — гигиена

- Кэшировать индексы merge-параметров в `NodeRuntime`;
- не строить строки телеметрии на каждый порт (`ControlGraphEvaluator.cs:194`);
- убрать/пометить мёртвые `pass.*`-дубликаты;
- выровнять XML-док `SkSlEffect` (std140 vs tight);
- локализация подписей.

---

## 7. Что добавить: эффекты

### 7.1. Критерий отбора

Эффект попадает в список, если:
1. закрывает отсутствующую **операцию**, а не ещё один «лук»;
2. реализуем одним-двумя SkSL-проходами в текущем `SkSlEffect`;
3. нужен в живом сете, а не только для демо;
4. не дублирует уже существующий id.

Внешний референс: Resolume (Color/Distort/Stylize/Blur/Transition/Feedback), OBS shaderfilter
(ascii, bloom, cartoon, chromatic-aberration, CRT/VHS, halftone, voronoi, swirl, twist, zoom-blur),
TouchDesigner CHOP (utility-ноды), Hydra (`kaleid`, `voronoi`, `src(o0)`).

### 7.2. Приоритет 1 — фундамент

| Эффект | Параметры (эскиз) | Реализация | Effort |
|---|---|---|---|
| **`fx.transform`** | translate x/y, scale, rotate, anchor, edge mode (clamp/mirror/transparent) | inverse-матрица в UV, сэмпл `srcTex`; аспект-коррекция | S/M |
| **`fx.color_grade`** | brightness, contrast, saturation, hue, temperature, gamma, lift/gain | RGB-матрица/HSV; luma BT.709 | S |
| **`fx.blur`** | radius (px или доля), taps, quality | 2 прохода separable 9+9, `tempDivisor` | M |
| **`fx.kaleidoscope`** | segments 2..12, rotation, center, mix | polar fold: `a = mod(a, 2π/n)`, `abs` | S |
| **`fx.pixelate`** | cell size, smooth | `floor(uv*size)/size`, границы smoothstep | S |
| **`fx.mirror_tile`** | mode (X/Y/both/tile), tiles | отражение UV по осям | S |
| **`fx.zoom_blur`** | strength, samples, center | 8 радиальных тапов | S/M |

**Почему именно они.** Без transform нельзя расположить слой в кадре; без color grade нельзя свести
камеры; blur — строительный блок для переходов, glow и soft-key; kaleidoscope/mirror — иконика VJ;
pixelate — базовый lo-fi лук, которого нет (`block_glitch` про сдвиги, не про пикселизацию).

### 7.3. Приоритет 2 — луки и утилиты

| Эффект | Зачем | Эскиз | Effort |
|---|---|---|---|
| `fx.noise_displace` | органика, аудио-реактивность | value-noise offset UV | M |
| `fx.edge_detect` | контуры, реактивность | Sobel 3×3 по luma | S |
| `fx.invert_threshold` | переходы, строб | инверсия + порог с softness | S |
| `fx.chroma_key` | дешёвый ключ без нейросети | HSV-ключ + spill kill | S/M |
| `fx.crt` | ретро-вид | barrel + scanlines + chroma + glow | S/M |
| `gen.solid` / `gen.checker` / `gen.grid` | простые фоны | процедурно, 1 проход | S |
| `gen.tunnel` | туннель/бесконечный зум | log-polar скролл | S/M |
| `fx.motion_blur` / `echo` | следы без полного feedback | 1–2 тапа истории | S (после истории) |
| Реальные `gen.image`/`gen.video_loop` | ассет-пайплайн | декодер → текстура | M/L |

### 7.4. Отложить

- **`fx.bloom`/`glow`** — нужен третий проход (downsample → blur → add) или композит через merge;
  текущий `SkSlEffect` ограничен двумя проходами. [К]
- **`fx.text`** — нужен атлас шрифта/ассет-пайплайн; не SkSL-only.
- **`fx.lut`** — нужен ассет LUT и 3D-текстура.
- **`fx.mandelbrot`** — риск бюджета iGPU на минимальном железе.

---

## 8. Что добавить: вспомогательные ноды

### 8.1. Приоритет 1

| Нода | Входы/выходы | Параметры | Зачем | Effort |
|---|---|---|---|---|
| **`ctrl.value`** | → Scalar | value | Константа/offset без хака `math.constB` | S |
| **`ctrl.beat`** | → beat trigger, beat phase, bar phase | divider, offset | Транспорт уже есть; музыкальные reset/переключения | S/M |
| **`ctrl.smooth`** | Scalar → Scalar | attack/release (one-pole) | Сглаживание любого сигнала, не только аудио | S |
| **`ctrl.gate`** | Scalar → Trigger | threshold, hysteresis | Компаратор с гистерезисом | S |
| **`ctrl.switch`** | A/B Scalar → Scalar | select trigger/scalar | Сигнальный роутер | S |
| **`ctrl.delay` / `ctrl.hold`** | Scalar → Scalar | frames=1 | S&H/задержка; ТЗ §3.1 допускает явный 1-frame feedback | S/M |

### 8.2. Приоритет 2

- **`ctrl.audio_split`** — Sub/Bass/Mid/High/All как отдельные выходы. Сейчас `audio_react` умеет
  только одну выбранную полосу; несколько реакций требуют нескольких нод с одной и той же шиной. [К]
- **`ctrl.envelope`** — envelope follower для произвольного Scalar-сигнала.
- **`ctrl.euclidean`** — ритмические паттерны от beat-клока.
- **`core.switch` (video router)** — 2–4 Video in, один out, активный вход выбирается сигналом/
  триггером. Настоящие A/B-каты без рендера обеих веток; `core.merge` смешивает, но не переключает.
  Effort M: нужен Merge-подобный шаг планировщика или новый `NodeKind`.
- **Расширение `core.merge`** — per-port opacity/blend вместо одного `opacity`; Effort M/L.

### 8.3. Связь с группой A

В плане Phase 1 remainder уже стоят:
1. canvas drop semantics (нужно, чтобы standalone-генераторы создавались корректно);
2. четыре math-ноды (`ctrl.math.add/.sub/.mul/.div`);
3. monitor output + audio track.

Этот документ не дублирует их. После появления четырёх math-нод `ctrl.math` логично оставить только
для Remap/Invert/Clamp с миграцией пресетов, а не удалять сразу (preset compatibility). [К]

---

## 9. Что улучшить: качество, перф, UX, документация

### 9.1. Код шейдеров

- Общий SkSL-прелюд: `hash21` (precision-safe), `luma709`, `premul`/`unpremul`, `safeDiv`.
  Сейчас `hash`/`luma` копипастятся в каждом файле, а реализация хэша разная (precision-safe только
  в `gen.noise`).
- Единый resolution-хелпер: `frameUv(p)`, `aspectCorrect(uv)`.
- Учитывать `FrameInfo.Matrix/Range` в luma-эффектах (luma_key, cutout, edge).
- Premultiplied-хелперы применять после каждой операции, меняющей RGB без alpha.

### 9.2. История и компиляция

- Мульти-история: `histTex1..N` как child-слоты; после этого ghost/slit_scan/datamosh/frame_hold
  можно реализовать по спеке, а `fx.motion_blur`/`echo` станут дешёвыми.
- Компилировать `PassEffect` в `Create`, а не в `Process` (`PassEffects.cs:103`).
- Передавать актуальный `host` в `GenPlasmaEffect`/`PassEffect`, не захватывать delegate каталога.
- Prewarm всех эффектов при старте; per-node passthrough при ошибке компиляции.

### 9.3. Производительность

- `chroma_bleed`: первый проход в half-res.
- `kuwahara`: проверить бюджет 33 тапов на UHD 620; при необходимости уменьшить секторы/тапы.
- `pixel_sort`: 17 тапов; проверить на 4K.
- Кэшировать merge-параметры по индексам в `NodeRuntime`.
- Не строить строки телеметрии на каждый порт; отдавать реальные значения или переименовать порт.
- Кольцо истории: не держать 8 кадров, если реально читается 1.

### 9.4. UX и нейминг

- Палитра: группы Sources / Effects / Signals; генераторы визуально отделить от фильтров.
- `fx.ascii` → Dot Matrix, пока нет атласа; `fx.luma_key.spill` → Desaturate;
  `ctrl.audio_in.spectrum` → Gain.
- `frame_hold.release` — momentary trigger, не Toggle.
- Скрыть `path` у генераторов-заглушек или показать «ассет не подключён».
- Уникальные имена Merge/Output; локализация подписей (сейчас смесь RU/EN).
- Показать в инспекторе, что `ctrl.random` при clock работает только в Hold.

### 9.5. Документация

- `docs/spec-v2.2.md` §7.2/§7.4 не описывает `AutoDriven`, `DrawPass2`, `Merge`, 10 `pass.*`,
  `scene/3`. Обновить или сослаться на этот документ.
- XML-док `SkSlEffect` говорит std140, код — tight packing; тест называется
  `Layout_AlignsVec3AndColorPerStd140`, хотя проверяет tight. Переименовать/исправить, чтобы никто
  не «починил» упаковку в баг.
- `EffectCatalog` claim «26 entries» согласован с тестами; спека говорит «25+merge» — это одно и то же,
  но формулировки стоит свести.

---

## 10. Тестовая стратегия

### 10.1. Уже есть

- Компиляция каждого прохода и инстанцирование на CPU-Skia (`EffectCatalogTests.cs:79,137`).
- Диапазоны/типы/auto-params по пакам; pass-count; mask bus.
- Детерминизм и непустой кадр для всех 26 (`EffectGoldenTests.cs:32,281`).
- Scheduler/compiler/preset/control-тесты; архитектурный карантин.

### 10.2. Добавить

1. **Reference-goldens.** PNG-эталон на каждый эффект (64×64 или 128×72), сравнение с допуском
   max-channel delta; маска on/off для cutout/bg_replace; артефакт diff в CI. Это требование §7.4.
2. **Resolution-матрица.** Каждый resolution-зависимый эффект на 720p/1080p/2160p: сравнение
   downscaled-кадров или позиций признаков; тест должен падать на текущих `gen.gradient`/`gen.image`/
   `gen.video_loop`/`pass.vignette`.
3. **Premultiplied-цепочка.** `cutout → ascii/posterize → merge(AlphaOver)`; проверять отсутствие
   RGB > alpha.
4. **Merge.** Все 7 режимов, 2/3/4 входа, opacity 0/0.5/1, swapInputs; зафиксировать семантику
   Normal vs AlphaOver.
5. **Startup.** Все эффекты инстанцируются на реальном host при инициализации; ошибка одной ноды не
   рушит банк.
6. **Presets.** Старый JSON без нового параметра → default; переименованный параметр → явное
   предупреждение; неизвестный effectId → внятная ошибка загрузки; `EveryNodeKind_RoundTrips`;
   все control-ноды + ControlEdge после Load.
7. **MIDI.** `[Theory]` по всем `ControlTargetKind` (serialize→deserialize), unknown kind rejected,
   правило bump схемы.
8. **Feedback.** После мульти-истории: ghost читает N разных кадров; slit_scan — свои моменты;
   frame_hold удерживает и кроссфейдит; history ring не растёт лишний раз.
9. **Стресс-цепочка.** Прогон на 1080p/2160p; `pass.vignette` не затемняет края.
10. **Бюджеты.** p95 на минимальном GPU для kuwahara/pixel_sort/chroma_bleed/blur; зафиксировать в
    документе.

---

## 11. Порядок работ

### Этап 1 — корректность (P0)

- Resolution-контракт (§5.1).
- История: мульти-история или честная глубина (§5.2).
- `frame_hold` (§3.5).
- Генераторы: декодер или скрытие (§3.4).
- `ControlEdge` defaults, `midi_in`, `ctrl.random` clock (§4).
- Startup-валидация (§5.4).
- Reference-goldens + resolution-матрица (§10).

**Критерий выхода:** нет известных resolution-дефектов; все 26 эффектов проходят goldens; старые
пресеты не меняют поведение; одна сломанная нода не отвергает банк.

### Этап 2 — фундамент VJ

- `fx.transform`, `fx.color_grade`, `fx.blur`, `fx.kaleidoscope`, `fx.pixelate`, `fx.mirror_tile`.
- `ctrl.value`, `ctrl.beat`, `ctrl.smooth`, `ctrl.gate`, `ctrl.switch`.
- `core.switch` (video router) или `merge` с режимом Switch.
- Пресет-демо: «камера → transform → color grade → kaleidoscope → merge → out».

**Критерий выхода:** можно собрать нормальный VJ-сет без хаков; пресеты показывают новые ноды.

### Этап 3 — настоящие feedback и ассеты

- Мульти-история → реальные ghost/slit_scan/datamosh/frame_hold.
- `fx.motion_blur`/`echo`.
- Декодер для `gen.image`/`gen.video_loop`.
- `ctrl.delay`, `ctrl.audio_split`, `ctrl.envelope`.

**Критерий выхода:** спека §7.4 по feedback выполняется; ассеты работают.

### Этап 4 — луки и тяжёлые ассеты

- ASCII-атлас, chroma key, CRT, edge detect.
- Text, LUT, bloom — после ассет-пайплайна/третьего прохода.

---

## 12. Открытые вопросы (проверить запуском)

1. Рендерится ли стресс-цепочка когда-либо выше 720p? Если да, `pass.vignette` — Critical; если нет,
   дефект латентный.
2. Что биндит backend как `histTex`, когда истории ещё нет? Комментарий утверждает, что source;
   проверить первый кадр `trails`/`ghost`.
3. Маска: писатель кладёт R8 в alpha? Подтверждено статически (`Alpha8`), но не исполнением; проверить
   на реальной маске.
4. `fx.frame_hold` задуман как freeze-on-toggle или как пульс? Спека говорит capture+crossfade;
   подтвердить у владельца.
5. `core.merge.opacity` — это громкость всего слияния или только верхних слоёв? Текущая семантика
   (первый вход игнорирует opacity) нужна кроссфейдеру; менять осторожно.
6. Сколько существующих пресетов имеют частичный `ControlEdge` без `amount`/`bipolar`? От этого
   зависит миграция дефолтов.
7. Время жизни `IEffectHost`/backend при device lost: может ли инстанс `GenPlasmaEffect`/`PassEffect`
   скомпилировать шейдер против мёртвого host?
8. Бюджет `fx.blur`/`kuwahara` на UHD 620: 2 прохода × 9 тапов могут не уложиться в 20–28 мс.
9. `Output.Enabled` — задумано ли отключение выхода? Если да, компилятор должен уважать флаг.
10. `ctrl.audio_in.spectrum` — это намеренный gain-канал (тогда переименовать) или незавершённая
    шина полос (тогда реализовать)?

---

## Приложение A. Индекс доказательств

| Тема | Файл:строки |
|---|---|
| Каталог 26 записей | `src/OpenVJ.Effects/EffectCatalog.cs:17-33` |
| Resolution Output | `src/OpenVJ.Core/Scene/OutputNodeCatalog.cs:18,84-91` |
| Tight uniform packing | `src/OpenVJ.Effects/SkSlEffect.cs:163-189` |
| История = 1 кадр | `src/OpenVJ.Effects/SkSlEffect.cs:291-299` |
| `frame_hold` фейд | `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs:150-169` |
| `datamosh` случайный сдвиг | `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs:103-143` |
| `ghost`/`slit_scan` history 8 | `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs:48-61` |
| `gen.image`/`video_loop` заглушки | `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs:36,161-219` |
| `gen.gradient` 720p | `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs:140` |
| `gen.plasma` параметры | `src/OpenVJ.Effects/GenPlasmaEffect.cs:13,33` |
| `ascii` точечная матрица | `src/OpenVJ.Effects/Catalog/StylizeEffects.cs:47-75` |
| `dither` матрица | `src/OpenVJ.Effects/Catalog/StylizeEffects.cs:84-107` |
| `bg_replace` alpha=1 | `src/OpenVJ.Effects/Catalog/MaskKeyEffects.cs:96,103-105` |
| `luma_key.spill` | `src/OpenVJ.Effects/Catalog/MaskKeyEffects.cs:128` |
| `pass.vignette` 720p | `src/OpenVJ.Effects/PassEffects.cs:190-192` |
| `PassEffect` compile в Process | `src/OpenVJ.Effects/PassEffects.cs:103` |
| Merge opacity/mapping | `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs:590-599,1180-1187` |
| ControlNodeCatalog | `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs:136-309` |
| `midi_in` параметры | `src/OpenVJ.Core/Scene/ControlNodeCatalog.cs:242-252` |
| `midi_in` evaluator | `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs:420-474` |
| `random` clock | `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs:401-412` |
| `audio_in` spectrum=gain | `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs:305` |
| `mix` семантика | `src/OpenVJ.Control/Modulation/ControlGraphEvaluator.cs:511-552` |
| ControlEdge docs/defaults | `src/OpenVJ.Core/Scene/ControlEdge.cs:9-11,19-25` |
| ControlEdge deserialize | `src/OpenVJ.Core/Presets/ScenePresetSerializer.cs:417-419` |
| ControlEdge UI | `src/OpenVJ.Desktop/Ui/NodeCanvasViewModel.cs:1160-1166` |
| ApplyNodeEdits без рёбер | `src/OpenVJ.Core/Scene/GraphScheduler.cs:81-96` |
| StageEdit сохраняет рёбра | `src/OpenVJ.Control/Banks/DeckPair.cs:391-399` |
| NaN→min | `src/OpenVJ.Core/Scene/ParamLayout.cs:177-178` |
| Дубли merge-названий | `src/OpenVJ.Desktop/Ui/NodeLabels.cs:46-52` |
| Golden без эталона | `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs:32,281` |
| Merge 4/7 режимов | `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs:100-104` |

## Приложение B. Внешние источники

- Resolume effects: https://resolume.com/support/en/effects
- Resolume Wire: https://resolume.com/support/en/wire
- OBS shaderfilter examples: https://github.com/exeldro/obs-shaderfilter
- TouchDesigner CHOP: https://docs.derivative.ca/CHOP ; Math CHOP:
  https://docs.derivative.ca/Math_CHOP ; Switch CHOP: https://docs.derivative.ca/Switch_CHOP ;
  Band EQ CHOP: https://docs.derivative.ca/Band_EQ_CHOP
- Hydra docs: https://hydra.ojack.xyz/docs/ ; https://github.com/hydra-synth/hydra
- SkiaSharp / SKRuntimeEffect: https://github.com/mono/SkiaSharp ; https://fiddle.skia.org

**Оговорка по источникам.** Список Resolume получен из официального индекса документации, а не с
отрендеренной страницы (страница эффектов не отдаёт перечень при fetch). Wire/Notch официально не
публикуют список узлов. Ссылки на OBS/Hydra/TouchDesigner — рабочие и использованы как референс
техник, а не как спецификация OpenVJ.

---

## Приложение C. Статус достоверности по разделам

| Раздел | Достоверность |
|---|---|
| §3 (эффекты, параметры, дефекты) | [К] для большинства; [Р] для визуального качества |
| §4 (ноды, семантика) | [К] для каталога/evaluator; [А] для UI-превью и ModRoute |
| §5.1 resolution | [К] |
| §5.2 history | [К] |
| §5.3 premul/цвет | [К] для кода; [Р] для ореола |
| §5.4 startup | [К] с поправкой: падения нет, есть отказ банка |
| §6–§8 (план) | Рекомендации; не проверены реализацией |
| Тесты | [К] по покрытию; [А] по отдельным номерам методов |
