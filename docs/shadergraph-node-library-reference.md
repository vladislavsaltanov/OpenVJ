# Unity Shader Graph Node Library — ориентация для OpenVJ

**Reason for existence:** Unity Shader Graph (200+ нод, 8 категорий) — главный внешний
референс семантики шейдерных операций для OpenVJ. Этот документ фиксирует перевод
категорий Unity на наши эффекты, честные пробелы и принятые конвенции, чтобы новые
ноды не изобретались заново и не расходились с устоявшимися именами/семантикой.

Источники: [Node Library](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.4/manual/Node-Library.html) ·
[Artistic](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.7/manual/Artistic-Nodes.html) ·
[Math](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.7/manual/Math-Nodes.html) ·
[Procedural](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.4/manual/Procedural-Nodes.html) ·
[Input](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.4/manual/Input-Nodes.html) ·
[Channel](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.7/manual/Channel-Nodes.html) ·
[Custom Render Texture](https://docs.unity3d.com/Packages/com.unity.shadergraph@17.7/manual/Custom-Render-Texture.html)

Статусы: **есть** = нода OpenVJ с той же семантикой · **частично** = рядом, но семантика уже ·
**пробел** = нет, кандидат в бэклог · **N/A** = не применимо к 2D VJ-пайплайну (нет 3D-сцены/UI-шейдеров).

## 1. Artistic — коррекция, смешивание, маски

| Unity | OpenVJ | Статус |
|---|---|---|
| Contrast, Saturation, Hue, White Balance | `fx.color_grade` (brightness/contrast/saturation/hue/temperature/gamma/lift/gain) | есть |
| Invert Colors | `fx.invert` (`Invert Alpha` по умолчанию: прозрачный чёрный → белый), `fx.invert_threshold` | есть |
| Replace Color | `fx.replace_color` (range/fuzziness, `Preserve Luma` по умолчанию выкл) | есть |
| Channel Mixer (взвешенная 3×3 матрица) | `fx.channel_mixer` (9 весов −2..2, дефолт — тождество) | есть |
| Blend (Multiply/Screen/Overlay/…) | `core.merge` (режимы бленда + opacity), `fx.masked_blend` | есть |
| Dither | `fx.dither` (Bayer) | есть |
| Channel Mask | `fx.channel_extract` + `fx.channel_swizzle` (выход канала `0`) | частично |
| Color Mask | `fx.color_mask` | есть |
| Normal Blend / From Height / Strength / Unpack / Reconstruct Z | `fx.normal_from_height` (карта нормалей n·0.5+0.5 из luma кадра, Sobel, Strength) | частично (остальные Normal-ноды — N/A) |
| Colorspace Conversion (RGB↔Linear/HSV) | `fx.colorspace_conversion` (From/To: RGB, Linear, HSV по формулам Unity) | есть |

Never: не заводить вторую ноду коррекции там, где параметр уже живёт в `fx.color_grade`.

## 2. Channel — векторы и каналы

| Unity | OpenVJ | Статус |
|---|---|---|
| Split | `fx.channel_extract` | есть |
| Combine | `fx.channel_combine` | есть |
| Swizzle (RGBA→BGRA и т.п.) | `fx.channel_swizzle` (источники R/G/B/A/0/1 + invert по каналам) | есть |
| Flip (знак канала −x) | invert-тогглы swizzle делают `1−x`, не `−x` | частично (для сигнала −x есть `ctrl.math`) |
| Append | — (скалярный конкатенатор не нужен; векторы собираются параметрами) | N/A |

## 3. Input — константы, время, текстуры

| Unity | OpenVJ | Статус |
|---|---|---|
| Float/Int/Bool/Color/Vector константы | параметры эффектов + `ctrl.value` | есть |
| Time | `uTime` (auto), `uPhase` у генераторов, `ctrl.beat`/`ctrl.sine` в control-графе | есть |
| Gradient / Sample Gradient | `fx.gradient_map`, `gen.gradient` | есть |
| Blackbody (Кельвины → цвет) | `gen.blackbody` (формула Unity, 1000–40000 K) | есть |
| Texture 2D / Sample / LOD | `gen.image`, `gen.video_loop`, источники камеры/файла | есть |
| Texel Size | `1/uResolution` в шейдере | есть (неявно) |
| Geometry / Lighting / Scene / Camera / Object / Stereo | 3D-сцены нет | N/A |
| Scene Color / Scene Depth (рефракция фона за объектом) | `fx.hedron` делает это процедурно по своему полю | частично |

## 4. Math — операции (ядро для `fx.image_remap` и отдельных `fx.math_*` нод)

Семантика принята по Shader Graph: **A = значение канала картинки, B = `valueB`**;
`Step(edge=B, in=A)`, `Power(A, B)`, `Remap` клампит вход в диапазон, `Posterize` делит на `steps−1`.

| Unity | OpenVJ | Статус |
|---|---|---|
| Add / Subtract / Multiply / Divide / Power | `fx.image_remap` (B) + отдельные ноды `fx.math_add` / `fx.math_subtract` / `fx.math_multiply` / `fx.math_divide` / `fx.math_power` (две текстуры; неподключённый B — скалярный Float `valueB`, identity-дефолт ноды) | есть |
| Square Root | `Power` с B=0.5 | есть (неявно) |
| Absolute / Negate / One Minus | `Abs` / `Subtract` из нуля / `Invert` в remap | есть |
| Exponential / Log / Reciprocal | `fx.math_exponential` (Base E/2), `fx.math_log` (Base E/2/10), `fx.math_reciprocal` (0 при |x|<1e-6) | есть |
| Length / Normalize / Dot / Cross / Distance | `fx.vector_length`, `fx.vector_dot`, `fx.vector_cross` (RGB-вектор пикселя; B — вторая текстура или `valueB`-цвет; LDR клампит 0..1) | есть (Normalize/Distance нет) |
| Lerp / Inverse Lerp / Smoothstep | `fx.masked_blend`/`core.merge` opacity; `Remap` с out 0..1 = inverse+прямой lerp; `Smoothstep` в remap + `fx.math_smoothstep` (In + Edge1/Edge2 текстурами или скалярами, как в Unity) | частично |
| Clamp / Saturate / Fraction / Min / Max | remap клампит выход; `fx.math_min` / `fx.math_max` / `fx.math_absdiff` / `fx.math_modulo` | есть |
| Remap | `fx.image_remap` op Remap (edge0/edge1/outMin/outMax) | есть |
| Random Range | `ctrl.random` (control-домен) | есть |
| Ceiling / Floor / Round / Truncate / Sign | `fx.math_ceiling`, `fx.math_floor`, `fx.math_round`, `fx.math_truncate`, `fx.math_sign` | есть |
| Step | `fx.math_step` (порты In/Edge, как в Unity) + скалярный Step в `fx.image_remap` | есть |
| Sine / Cosine | remap Sine/Cosine (частота `steps`, фаза B) | есть |
| Tangent / ArcSin / ArcCos / ArcTan | — | пробел P3 |
| Sawtooth / Square / Triangle Wave | `fx.math_sawtooth_wave`, `fx.math_square_wave`, `fx.math_triangle_wave` (формулы Unity; в LDR отрицательная половина обрезается) | есть |
| Fresnel / Reflection / Refraction / Rotate About Axis / Sphere Mask / Projection | 3D нет; screen-space рефракция — `fx.hedron` | N/A / частично |
| DDX / DDY / DDXY | производные в SkSL не гарантированы (CPU/GPU) | N/A — считаем градиенты тепами (Sobel) |
| Matrix Construction/Determinant/Split/Transpose | — | N/A |

## 5. Procedural — шумы и фигуры без текстур

| Unity | OpenVJ | Статус |
|---|---|---|
| Gradient Noise (Perlin) | `gen.gradient_noise` — детерминированный хеш Unity 2021.2+; `gen.noise`/`gen.simple_noise` остаются value-noise | есть |
| Simple Noise | `gen.simple_noise`, `gen.fbm_noise` | есть |
| Voronoi | `gen.voronoi` | есть |
| Checkerboard | `gen.checker` | есть |
| Ellipse / Polygon / Rectangle / Rounded Polygon / Rounded Rectangle | `gen.sdf_shape` (Circle/Ring/Rounded Rect/Polygon/Star) | есть / частично |

## 6. UV — искажения координат

| Unity | OpenVJ | Статус |
|---|---|---|
| Tiling And Offset | `fx.tile_offset`, `fx.transform` | есть |
| Rotate | `fx.transform` (rotate вокруг якоря) | есть |
| Polar Coordinates | `fx.polar_coords` | есть |
| Radial Shear / Spherize / Twirl | `fx.radial_shear` / `fx.spherize` / `fx.twirl` | есть |
| Triplanar | — | N/A (3D) |
| Parallax / POM | `fx.parallax` — одношаговый fake-parallax из luma кадра (Strength/Direction/Edge Mode) | частично (без отдельной heightmap-текстуры и occlusion) |
| Flipbook (атлас кадров) | `fx.flipbook` (Width/Height/Tile + Invert X/Y, default Invert Y on) | есть |

## 7. UI-ноды (17.x) — Default Texture/SDF Text/Render Type/…

**N/A полностью.** Интерфейс OpenVJ — Avalonia, шейдерных UI-элементов нет.
Не тащить в бэклог.

## 8. Custom Render Texture и логика

| Unity | OpenVJ | Статус |
|---|---|---|
| CRT Self (предыдущий кадр симуляции) | history ring: `WithHistory` у feedback-эффектов (`fx.trails`, `fx.hiss_glitch`, `fx.contour_glitch`, `fx.slit_*`) | есть |
| CRT Size / Position | `uResolution`, `uPhase` | есть |
| Logic: And/Or/Not/Branch/Comparison/IsNaN… | `ctrl.and`, `ctrl.or`, `ctrl.not`, `ctrl.compare` (6 условий Unity), `ctrl.branch` (истина — любое ненулевое), `ctrl.is_nan`, `ctrl.is_infinite` | есть |
| Custom Function / Sub-graph / Keyword / Interpolator / Redirect | архитектура не та (ноды = эффекты каталога) | N/A |
| Preview | node mini-previews (Track 4) | есть (концептуально) |

## Принятые конвенции (решения этой ветки, не пересматривать без причины)

1. **Бинарные операции**: A — значение картинки, B — скалярный параметр `valueB` (broadcast по каналам) или вторая текстура. `Step` = `step(Edge, In)` с портами In/Edge, как в Unity.
   Дефолт Image Remap — `Multiply ×1` (честное тождество до движения слайдера).
2. **Дрожь ≠ строб.** Дрожание — гладкий value-noise по времени (органично, ~14–20 Гц,
   с пульсирующей огибающей); скачки/вспышки/разрывы — хэш от квантованного времени
   `floor(t·rate)` (sample-and-hold, без сглаживания).
3. **Время — в секундах** (`uTime`/`uPhase`), никогда не номер кадра: частота не зависит от Гц монитора.
4. **Контур и края** считаются честными тепами (Sobel 8 тепов), не производными (`fwidth` в SkSL не гарантирован).
5. **Premultiplied-дисциплина по умолчанию**; отступления от неё — только явные тогглы
   (`fx.invert Invert Alpha`, `fx.replace_color Preserve Luma`), с документированием цены в описании ноды.
6. **Анти-артефакт вместо красоты любой ценой**: пороги по локальному контрасту (sharpen),
   кламп овершута к локальным экстремумам, жёсткая бинаризация контуров — сознательно.

## Приоритетный бэклог (пробелы выше)

- **P1/P2 сделаны (2026-12-14)**: Channel Mixer, Colorspace Conversion, Blackbody, отдельные
  `fx.math_*` Floor/Ceiling/Round/Truncate/Sign/Log/Exponential/Reciprocal/Sawtooth/Square/Triangle,
  Gradient Noise (Perlin), Flipbook, `ctrl.compare`/`ctrl.and`/`ctrl.or`/`ctrl.not`.
  `fx.image_remap` больше не расширяем: новые операции — отдельные ноды как в Unity Shader Graph
  (remap остаётся для старых пресетов).
- **P3 сделаны (2026-12-15)**: `fx.vector_dot` / `fx.vector_cross` / `fx.vector_length`
  (RGB-вектор, вторая текстура или `valueB`-цвет; LDR клампит отрицательные/сверхдиапазонные
  компоненты), `fx.parallax` (одношаговый fake-parallax из luma кадра),
  `fx.normal_from_height` (Sobel-градиент luma → normal map `n·0.5+0.5`), `ctrl.branch`,
  `ctrl.is_nan`, `ctrl.is_infinite` (контрольные выходы конечны по политике движка; нечисловые
  константы из `ctrl.value` программа может проверить этими нодами).
  Остаточные пробелы: Normalize/Distance, Normal Blend/Strength/Unpack/Reconstruct Z,
  Parallax с отдельной heightmap-текстурой и occlusion.

## Verify

```powershell
# каждая нода из таблиц существует в каталоге и описана
Select-String -Path docs/shadergraph-node-library-reference.md -Pattern 'fx\.[a-z_]+' -AllMatches
dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectDescriptionTests"
```
