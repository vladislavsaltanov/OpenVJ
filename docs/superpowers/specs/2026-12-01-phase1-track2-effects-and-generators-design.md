# OpenVJ Phase 1 Track 2 Design Spec: Priority-2 Effects & Procedural Generators

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`
**Status:** Proposed for approval

## 1. Goal & Scope

Deliver the 8 remaining Phase-1 Priority-2 catalog entries from [`docs/effects-nodes-audit-2026-11-30.md`](../../effects-nodes-audit-2026-11-30.md#L632-L645):

- **Generators (3):** `gen.solid`, `gen.checker`, `gen.grid`
- **Effects (5):** `fx.noise_displace`, `fx.edge_detect`, `fx.invert_threshold`, `fx.chroma_key`, `fx.crt`

All 8 entries use the single-pass `SkSlEffect` pipeline in `OpenVJ.Effects` (functional core, `net10.0`, referencing only `OpenVJ.Plugin.Contract`), register into `OpenVJ.Core.Scene.EffectRegistry`, evaluate parameters zero-alloc per frame via `OpenVJ.Core.Scene.ParamLayout` + `SkSlEffect.Instance`, serialize via `ScenePresetSerializer` (`scene/3`), and appear automatically in the Desktop UI palette (`EffectBrowserViewModel`, `NodeQuickSearchViewModel`, `NodeCanvas`).

## 2. Hard Constraints & Invariants

1. **ABI Quarantine & Zero-Alloc:**
   - Declarations, defaults, min/max/step metadata, and SkSL sources live strictly in quarantined `net10.0` functional-core assemblies (`OpenVJ.Effects` + `OpenVJ.Core` + `OpenVJ.Plugin.Contract`) with zero `SkiaSharp` or `Avalonia` references (`ArchitectureTests`).
   - Every `SkSlEffect.Instance` allocates its `ParamValue[]` and packed `byte[] _block` once on `Create` and repacks only on parameter or frame-resolution change.
2. **Premultiplied Alpha Discipline (`SKAlphaType.Premul`):**
   - Pass surfaces in `SkiaRenderBackend` and `CpuSkiaRenderHarness` are premultiplied RGBA (`RGB <= A`).
   - `fx.chroma_key` and `fx.invert_threshold` unpremultiply (`rgb = clamp(c.rgb / a, 0.0, 1.0)` when `a > 0.0001`), run key/despill/invert/threshold in straight RGB, and premultiply cleanly on output (`outRgb * outA`) so semi-transparent edges and upstream mask cutouts stay halo-free.
   - `fx.edge_detect` computes straight-RGB BT.709 luminance weighted by source alpha (`dot(rgb, luma)`) and emits premultiplied color (`RGB <= A`).
   - `gen.solid`, `gen.checker`, `gen.grid` multiply color channels by color alpha (`color.rgb * color.a`) so user-chosen alpha < 1 stays premultiplied-valid.
3. **Resolution Independence & Safe Sampling Bounds (`uResolution`):**
   - Every shader declares `uniform float2 uResolution;` paired with `new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)`.
   - Multi-tap and displaced reads (`fx.edge_detect`, `fx.noise_displace`, `fx.crt` chroma taps) clamp sample coordinates to `[float2(0.5), max(res - 0.5, float2(0.5))]` (`res = max(uResolution, float2(1.0))`).
   - Spatial patterns (`gen.checker`, `gen.grid`, `fx.noise_displace`) scale normalized UVs by `float2(res.x / res.y, 1.0)` or divide centered coordinates by `res.y` so geometry stays square across 16:9, 1:1, and 9:16 targets.
   - `fx.crt` returns opaque black `half4(0.0, 0.0, 0.0, 1.0)` whenever barrel-warped UVs fall outside `[0.0, 1.0]`.
4. **Live-Modulation Ergonomics:**
   - All scalar controls (`Float`, `Enum`, `Toggle`) stay MIDI-learnable and `ControlGraph`-modulatable in `NodeParamsViewModel`.
   - Solid/tint color swatches use `ParamType.Color` (`R, G, B, A` inspector vector editor and `scene/3` 4-float array serialization).

## 3. Catalog Specifications

### 3.1 Generators (`src/OpenVJ.Effects/Catalog/GeneratorEffects.cs`, `EffectCategory.Generator`)

Every `SkSlEffect` generator keeps `srcTex` referenced without visual dependence (`float srcTick = 1.0 - max(0.0, -float(srcTex.eval(p).a));`, returning color multiplied by `srcTick`) per `SkSlEffect` / `EffectCatalogTests` contract.

| ID | Title | Parameters (`Id`, `Type`, `Default`, `Range/Step`) | Behavior |
|---|---|---|---|
| `gen.solid` | `Solid` | `color` (`Color`, `(0.18, 0.42, 0.85, 1.0)`, `0..1`), `uResolution` (`Vec2`, `AutoDriven`) | Constant premultiplied fill (`color.rgb * color.a, color.a`). Static deterministic generator. |
| `gen.checker` | `Checker` | `cells` (`Float`, `8`, `2..64`, step `1`), `colorA` (`Color`, `(0.92, 0.92, 0.94, 1.0)`), `colorB` (`Color`, `(0.12, 0.14, 0.18, 1.0)`), `speed` (`Float`, `0`, `0..4`), `angle` (`Float`, `0`, `-0.5..0.5`, step `0.005`), `uTime` (`Float`, `AutoDriven`), `uResolution` (`Vec2`, `AutoDriven`) | Aspect-correct rotated checkerboard (`cells` vertically), static by default (`speed = 0`) for clean golden baselines, scrolls linearly when `speed > 0`. |
| `gen.grid` | `Grid` | `cells` (`Float`, `12`, `2..64`, step `1`), `thickness` (`Float`, `0.08`, `0.01..0.5`, step `0.01`), `lineColor` (`Color`, `(0.20, 0.90, 0.95, 1.0)`), `bgColor` (`Color`, `(0.04, 0.05, 0.08, 1.0)`), `softness` (`Float`, `0.02`, `0..0.25`), `speed` (`Float`, `0`, `0..4`), `uTime` (`Float`, `AutoDriven`), `uResolution` (`Vec2`, `AutoDriven`) | Aspect-correct crisp procedural line grid over background color; `thickness` is normalized per cell period so line weight scales identically across resolutions; `softness` is clamped via `max(softness, 0.001)` to avoid `smoothstep` UB at 0. |

### 3.2 Priority-2 Effects

| ID | Title | Pack & Category | Parameters | Shader Algorithm & Edge Rules |
|---|---|---|---|---|
| `fx.noise_displace` | `Noise Displace` | `SpatialEffects.cs` (`EffectCategory.Stylize`) | `amount` (`Float`, `0.04`, `0..0.25`, step `0.005`), `scale` (`Float`, `6`, `1..32`, step `0.5`), `speed` (`Float`, `1`, `0..4`), `octaves` (`Float`, `3`, `1..5`, step `1`), `uTime` (`Float`, `AutoDriven`), `uResolution` (`Vec2`, `AutoDriven`) | Early passthrough when `amount <= 0.00001`. Precision-safe `hash21` value-noise FBM uses a constant-bound `for (int i = 0; i < 5; i++)` octave loop gated by `step(float(i) + 0.5, clamp(octaves, 1.0, 5.0))` in aspect-corrected space, shifting `p` by `(nx, ny) * (amount * res.y)`. Fetches `srcTex` with `clamp(samplePos, 0.5, max(res - 0.5, 0.5))`. |
| `fx.edge_detect` | `Edge Detect` | `StylizeEffects.cs` (`EffectCategory.Stylize`) | `strength` (`Float`, `1.5`, `0..5`, step `0.05`), `threshold` (`Float`, `0.08`, `0..0.8`, step `0.01`), `edgeColor` (`Color`, `(1, 1, 1, 1)`), `overlay` (`Float`, `0`, `0..1`, step `0.01`), `uResolution` (`Vec2`, `AutoDriven`) | 3x3 Sobel gradient over BT.709 luminance (`dot(rgb, luma)` where `rgb = clamp(c.rgb / a, 0, 1) * a` so transparent regions contribute 0 luma). Texel step scales as `max(res.y / 720.0, 1.0)` and all 8 neighbor coordinates clamp to `[0.5, res - 0.5]`. Composites `edgePremul = edgeColor.rgb * edgeAlpha` over `bg = c * overlay` using premultiplied Porter-Duff `over` (`outRgb = edgePremul + bg.rgb * (1.0 - edgeAlpha)`, `outA = edgeAlpha + bg.a * (1.0 - edgeAlpha)`), strictly maintaining `RGB <= A`. |
| `fx.invert_threshold` | `Invert & Threshold` | `StylizeEffects.cs` (`EffectCategory.Stylize`) | `invert` (`Float`, `1`, `0..1`, step `0.01`), `threshold` (`Float`, `0.5`, `0..1`, step `0.01`), `softness` (`Float`, `0.1`, `0..1`, step `0.01`), `thresholdMix` (`Float`, `0`, `0..1`, step `0.01`), `uResolution` (`Vec2`, `AutoDriven`) | Guard `a <= 0.0001 => return half4(0.0);`. Unpremultiply `straight = clamp(c.rgb / a, 0.0, 1.0)`. Compute `tMask = smoothstep(threshold - s, threshold + s, luma)` (`s = max(softness, 0.001) * 0.5`), mix `straight` -> `float3(tMask)` via `thresholdMix`, then mix toward `1.0 - rgb` via `invert`. Returns `half4(half3(outRgb * a), c.a)` (`invert=0, thresholdMix=0` is identity). |
| `fx.chroma_key` | `Chroma Key` | `MaskKeyEffects.cs` (`EffectCategory.MaskKey`, `RequiresPersonMask = false`) | `keyHue` (`Float`, `0.333`, `0..1`, step `0.005`), `tolerance` (`Float`, `0.10`, `0..0.5`, step `0.005`), `softness` (`Float`, `0.08`, `0..0.5`, step `0.005`), `satMin` (`Float`, `0.20`, `0..1`, step `0.01`), `valMin` (`Float`, `0.15`, `0..1`, step `0.01`), `spill` (`Float`, `0.50`, `0..1`, step `0.01`), `invert` (`Toggle`, `false`, `0..1`, step `1`), `uResolution` (`Vec2`, `AutoDriven`) | Early guard `if (srcA <= 0.0001) return half4(0.0);`. Unpremultiply `rgb = clamp(c.rgb / srcA, 0.0, 1.0)`. Convert to HSV `(h, s, v)`; circular hue distance `dh = min(abs(h - fract(keyHue)), 1.0 - abs(h - fract(keyHue)))`. Key match gated by `smoothstep` on `satMin` & `valMin`; `key` inverted when `invert >= 0.5`. **Spill suppression:** disabled when `invert >= 0.5` (`activeSpill = spill * (1.0 - step(0.5, invert))`) so kept inverted pixels retain their hue; otherwise pulls hue-aligned chroma within `(tolerance + 0.22)` toward straight BT.709 luma without shifting neutral grays. Output premultiplied `half4(half3(despilled * outA), half(outA))` with `outA = clamp(srcA * key, 0.0, 1.0)`. |
| `fx.crt` | `CRT` | `GlitchEffects.cs` (`EffectCategory.Glitch`) | `curvature` (`Float`, `0.25`, `0..1`, step `0.01`), `scanlines` (`Float`, `0.45`, `0..1`, step `0.01`), `chroma` (`Float`, `0.35`, `0..1`, step `0.01`), `glow` (`Float`, `0.30`, `0..1`, step `0.01`), `vignette` (`Float`, `0.35`, `0..1`, step `0.01`), `uTime` (`Float`, `AutoDriven`), `uResolution` (`Vec2`, `AutoDriven`) | Radial barrel distortion around `(0.5, 0.5)`; out-of-range `warpedUv` outside `[0, 1]` returns opaque black `half4(0.0, 0.0, 0.0, 1.0)`. Clamped chroma split along X (`chroma * 0.006 * res.x`) and 4-tap phosphor bloom (`glow`) combine sample alphas into `outA` and clamp `outRgb = clamp(outRgb, 0.0, outA)` (`RGB <= A` preserved on `alpha = 128` inputs). Scanlines bind to a virtual CRT line count over `warpedUv.y` (`240.0` cycles, resolution-independent across `64x64`..`1080p`), plus radial `vignette`. When all 5 sliders equal `0`, output equals exact source passthrough. |

## 4. UI Palette, Core Catalog & Preset Compatibility

- **Catalog totals (`EffectCatalog.CreateAll`):** `33 -> 41` entries (`Glitch: 8`, `Stylize: 15`, `Generator: 8`, `Feedback: 5`, `MaskKey: 4`, `Composite: 1`).
- **`EffectCatalogTests` updates:**
  - Update expected count `33 -> 41` and `ExpectedIds` / pack counts.
  - Keep `OnlyTheTwoMaskComposites_RequireThePersonMask` verifying only `fx.cutout` and `fx.bg_replace` require `maskTex` (`fx.chroma_key` does NOT run ONNX inference).
- **UI Palette (`OpenVJ.Desktop`):** `EffectBrowserViewModelTests`, `NodeQuickSearchViewModelTests`, and `NodeCanvasViewModelTests` consume `EffectCatalog.CreateAll` directly; all 8 nodes become immediately searchable and insertable by category.
- **Presets (`ScenePresetSerializer`):** Add round-trip coverage in `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs` for all 8 new effect IDs including `Color`, `Float`, `Toggle`, and default omission rules in `scene/3`.

## 5. Golden & Behavioral Verification Plan

1. **Deterministic & Baseline Goldens (`EffectGoldenTests.cs`):**
   - Adjust `EffectGoldenTests` line 81 time-variation check so static generators (`gen.solid`, `gen.checker`, `gen.grid` when `speed = 0`) assert determinism + parameter variation instead of expecting frame drift over `uTime`.
   - Generate and commit the 8 new `64x64` PNG baselines under `tests/OpenVJ.Tests.Windows/Effects/Baselines/` via `OPENVJ_UPDATE_BASELINES=1`.
2. **Resolution Contract (`ResolutionContractTests.cs`):**
   - Add `gen.solid`, `gen.checker`, `gen.grid` to `GeneratorIds()` and `fx.noise_displace`, `fx.edge_detect`, `fx.crt` to `PixelScaledIds()`.
3. **Behavioral & Boundary Golden Suite (`Track2EffectsTests.cs`):**
   - Use `gen.solid`, `gen.checker`, and `gen.grid` rendered through `CpuSkiaRenderHarness` as deterministic inputs alongside fixed `FrameContext` (`TimeSeconds`, `FrameIndex`) and `maxAbsDiff <= 2` GPU rounding tolerance:
     - **Premul invariant (`R, G, B <= A`)** across all 8 nodes, including semi-transparent alpha (`128`).
     - **`fx.noise_displace`:** `amount = 0` equals source (`maxAbsDiff <= 1`); `amount > 0` displaces checkerboard edges smoothly and clamps edge pixels cleanly.
     - **`fx.edge_detect`:** uniform `gen.solid` yields black edges when `overlay = 0`; `gen.checker` lights edges along square borders and stays dark inside uniform cell interiors.
     - **`fx.invert_threshold`:** `invert = 0, thresholdMix = 0` matches source (`maxAbsDiff <= 1`); transparent border pixels remain `(0,0,0,0)` (no premul corruption); high/low luma threshold splits light vs dark checkerboard cells cleanly.
     - **`fx.chroma_key`:** green `gen.solid(0, 1, 0, 1)` keys to `alpha == 0`; neutral white/gray/red survives (`alpha == 255`); semi-transparent cyan-green edge with `spill = 1` reduces green excess while preserving red/blue/luma and `RGB <= outA`.
     - **`fx.crt`:** all-zero params match source (`maxAbsDiff <= 1`); `curvature = 1` renders opaque black `(0,0,0,255)` at frame corner `(0,0)`; `scanlines = 1` modulates row brightness across `gen.solid`.
     - **Static generators (`gen.solid`, `gen.checker`, `gen.grid`):** validate uniform fill, square aspect geometry (`64x32` or `320x180` non-square aspect keeps square cells), and grid line-vs-background pixel classification.
4. **Full Automated Verification:**
   - `dotnet test tests/OpenVJ.Tests -c Release` (CI Linux-compatible core suite)
   - `dotnet test tests/OpenVJ.Tests.Windows -c Release` (Skia / SkSL / Golden / Resolution contract suite)
