# Foundational VJ Effects Design (`fx.transform`, `fx.color_grade`, `fx.blur`)

**Date:** 2026-12-01
**Branch:** `feat/phase1-mvp`
**Audit ref:** `docs/effects-nodes-audit-2026-11-30.md` §7.2 (Stage 2, Priority 1)

## 1. Goal

Add the first three missing foundational VJ operations from Stage 2 of the effects audit:
1. `fx.transform` — 2D affine transform (translate, scale, rotate around anchor, aspect-corrected, Transparent/Clamp/Mirror edge modes).
2. `fx.color_grade` — primary color grading (brightness, contrast, saturation, hue rotation, temperature, gamma, lift, gain; premultiplied-alpha safe).
3. `fx.blur` — 2-pass separable Gaussian blur at half-res intermediate (`tempDivisor = 2`) with independent horizontal/vertical scale and Fast/Smooth tap quality.

## 2. Placement & Contract Decisions

- **Category:** All three declarations use `EffectCategory.Stylize` so `OpenVJ.Plugin.Contract` (`EffectCategory` enum) and `EffectBrowserViewModel` category chips stay untouched.
- **Parameter types:** All user-facing controls use `ParamType.Float` or `ParamType.Enum` (no `Vec2` user controls) because `NodeParamsViewModel` only renders sliders, modulation bands, and MIDI Learn targets for scalar parameters.
- **Resolution contract:** Every shader declares `uResolution` (`ParamType.Vec2`, `AutoDriven: true`) and scales all pixel-space or aspect-sensitive geometry by `uResolution`.
- **Premultiplied alpha invariant:** Pass surfaces use `AlphaType.Premul`. Every shader preserves `R, G, B <= A`:
  - `fx.transform` returns `half4(0.0)` outside `[0, 1]` in Transparent mode and preserves `srcTex` premultiplied samples inside.
  - `fx.color_grade` unpremultiplies by `max(a, 1e-4)` before grading, clamps RGB to `[0, 1]`, and re-premultiplies by `c.a`.
  - `fx.blur` averages premultiplied `half4` taps directly with normalized weights (`sum == 1.0`).

## 3. Effect Specifications

### 3.1 `fx.transform` ("Transform", 1 pass)

| Param | Type | Default | Range | Step | Meaning |
|---|---|---|---|---|---|
| `translateX` | Float | `0` | `-1..1` | `0.01` | Horizontal shift in frame width fraction (+right) |
| `translateY` | Float | `0` | `-1..1` | `0.01` | Vertical shift in frame height fraction (+down) |
| `scale` | Float | `1` | `0.1..4` | `0.01` | Uniform scale around anchor |
| `rotate` | Float | `0` | `-0.5..0.5` | `0.005` | Rotation in turns (`±180°`, clockwise positive) |
| `anchorX` | Float | `0.5` | `0..1` | `0.01` | Pivot X in normalized UV |
| `anchorY` | Float | `0.5` | `0..1` | `0.01` | Pivot Y in normalized UV |
| `edgeMode` | Enum | `0` | `0..2` | `1` | `0` = Transparent, `1` = Clamp, `2` = Mirror |
| `uResolution` | Vec2 | `(1,1)` | `1..16384` | `1` | Auto-driven frame size |

Inverse UV mapping from destination pixel `p`:
- `uv = p / uResolution`, `anc = float2(anchorX, anchorY)`, `aspect = float2(uResolution.x / uResolution.y, 1.0)`
- `q = (uv - float2(translateX, translateY) - anc) * aspect`
- Rotate `q` by `-rotate * 2π`
- `srcUv = (q / aspect) / max(scale, 0.001) + anc`

### 3.2 `fx.color_grade` ("Color Grade", 1 pass)

| Param | Type | Default | Range | Step | Meaning |
|---|---|---|---|---|---|
| `brightness` | Float | `0` | `-0.5..0.5` | `0.01` | Additive offset |
| `contrast` | Float | `1` | `0..2` | `0.01` | Pivot 0.5 contrast multiplier |
| `saturation` | Float | `1` | `0..2` | `0.01` | Chroma scale relative to BT.709 luma |
| `hue` | Float | `0` | `-0.5..0.5` | `0.01` | Hue shift in turns (`±180°`) via Rodrigues rotation |
| `temperature` | Float | `0` | `-1..1` | `0.01` | Cool (`-1`) to warm (`+1`) R/B balance |
| `gamma` | Float | `1` | `0.2..3` | `0.01` | Power curve `pow(rgb, 1/gamma)` |
| `lift` | Float | `0` | `-0.5..0.5` | `0.01` | Shadow lift `rgb + lift * (1 - rgb)` |
| `gain` | Float | `1` | `0..2` | `0.01` | Highlight multiplier |
| `uResolution` | Vec2 | `(1,1)` | `1..16384` | `1` | Auto-driven frame size |

Defaults form an exact mathematical identity.

### 3.3 `fx.blur` ("Blur", 2 passes, `tempDivisor = 2`)

| Param | Type | Default | Range | Step | Meaning |
|---|---|---|---|---|---|
| `radius` | Float | `8` | `0..48` | `0.5` | Blur radius in 720p-normalized pixels |
| `horizontal` | Float | `1` | `0..2` | `0.01` | Horizontal radius multiplier |
| `vertical` | Float | `1` | `0..2` | `0.01` | Vertical radius multiplier |
| `quality` | Enum | `1` | `0..1` | `1` | `0` = Fast (5-tap), `1` = Smooth (9-tap) |
| `uResolution` | Vec2 | `(1,1)` | `1..16384` | `1` | Auto-driven frame size |

- **Pass 1 (Horizontal -> half-res temp):** `centre = p * 2.0`, `r = clamp(radius, 0, 48) * clamp(horizontal, 0, 2) * (uResolution.y / 720.0)`. Samples clamped to `[0.5, uResolution - 0.5]`.
- **Pass 2 (Vertical -> full-res dst):** `centre = p * 0.5`, `r = clamp(radius, 0, 48) * clamp(vertical, 0, 2) * (uResolution.y / 720.0) * 0.5`. Samples clamped to `[0.5, uResolution * 0.5 - 0.5]`.
- **Tap kernel:** 9-tap separable Gaussian (`i = -4..4`), with taps `|i| > 2` gated by `step(0.5, quality)` and normalized by accumulated weight sum so Fast (5-tap) and Smooth (9-tap) both preserve DC energy.
