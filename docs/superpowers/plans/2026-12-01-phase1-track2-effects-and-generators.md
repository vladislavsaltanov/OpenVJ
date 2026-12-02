# OpenVJ Phase 1 Track 2 Implementation Plan

**Spec:** [`docs/superpowers/specs/2026-12-01-phase1-track2-effects-and-generators-design.md`](../specs/2026-12-01-phase1-track2-effects-and-generators-design.md)
**Branch:** `feat/phase1-mvp`

## Steps

### Step 1: Add Procedural Generators (`gen.solid`, `gen.checker`, `gen.grid`)
- **Files:**
  - `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs`
  - `tests/OpenVJ.Tests.Windows/Effects/ResolutionContractTests.cs`
  - `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs`
- **Changes:**
  - Add `gen.solid`, `gen.checker`, `gen.grid` declarations (`EffectCategory.Generator`, `srcTex` + `uResolution`, `speed = 0` default for static golden determinism, `ParamType.Color` swatches premultiplied in SkSL, aspect-correct centered UVs, `max(softness, 0.001)` clamp in `gen.grid`).
  - Update `ResolutionContractTests.GeneratorIds()` (`gen.solid`, `gen.checker`, `gen.grid`) and extend `EffectCatalogTests` expected IDs & counts cleanly after Steps 1–3.
- **Verify:** `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectCatalog|FullyQualifiedName~ResolutionContract"` (once catalog counts match all added entries, or scoped after Step 3).

### Step 2: Add `fx.noise_displace`, `fx.edge_detect`, and `fx.invert_threshold`
- **Files:**
  - `src/OpenVJ.Effects/Catalog/SpatialEffects.cs` (`fx.noise_displace`)
  - `src/OpenVJ.Effects/Catalog/StylizeEffects.cs` (`fx.edge_detect`, `fx.invert_threshold`)
- **Changes:**
  - `fx.noise_displace`: early passthrough for `amount <= 0.00001`, precision-safe `hash21` value-noise FBM with constant-bound `for (int i = 0; i < 5; i++)` gated by `octaves`, aspect-correct scale, clamped `srcTex.eval` to `[0.5, max(res - 0.5, 0.5)]`.
  - `fx.edge_detect`: 3x3 Sobel over BT.709 straight-RGB luminance * alpha, resolution-scaled step `max(res.y / 720.0, 1.0)` with clamped neighbor reads, premultiplied Porter-Duff `over` composition (`edgePremul + bg * (1.0 - edgeAlpha)`).
  - `fx.invert_threshold`: early `a <= 0.0001 => half4(0.0)`, `unpremultiply -> soft threshold / invert -> premultiply`, bit-exact identity at `invert = 0, thresholdMix = 0`.
- **Verify:** `dotnet build src/OpenVJ.Effects -c Release --nologo`.

### Step 3: Add `fx.chroma_key` and `fx.crt` & Finalize Catalog Counts
- **Files:**
  - `src/OpenVJ.Effects/Catalog/MaskKeyEffects.cs` (`fx.chroma_key`)
  - `src/OpenVJ.Effects/Catalog/GlitchEffects.cs` (`fx.crt`)
  - `tests/OpenVJ.Tests.Windows/Effects/EffectCatalogTests.cs` (`33 -> 41`, category counts)
  - `tests/OpenVJ.Tests.Windows/Effects/ResolutionContractTests.cs` (add `fx.noise_displace`, `fx.edge_detect`, `fx.crt` to `PixelScaledIds`)
- **Changes:**
  - `fx.chroma_key`: `RequiresPersonMask = false`; early `srcA <= 0.0001 => half4(0.0)`; unpremultiply -> HSV circular hue key gated by `satMin`/`valMin` -> spill suppression (automatically disabled when `invert >= 0.5`) -> premultiply with `outA`.
  - `fx.crt`: radial barrel distortion with opaque black `(0, 0, 0, 1)` outside `[0, 1]`, virtual `uv.y` scanlines (`240.0` cycles), clamped chroma shift and 4-tap phosphor glow merging sample alphas into `outA` and clamping `outRgb <= outA`, passthrough at all-zero params.
- **Verify:** `dotnet test tests/OpenVJ.Tests.Windows -c Release --filter "FullyQualifiedName~EffectCatalog|FullyQualifiedName~ResolutionContract" --nologo`.

### Step 4: Core Preset Round-Trip, Zero-Alloc & UI Palette Verification
- **Files:**
  - `tests/OpenVJ.Tests/Presets/ScenePresetTests.cs`
  - `tests/OpenVJ.Tests/Ui/EffectBrowserViewModelTests.cs` (verify count/visibility if pinned, or add explicit assertions for all 8 IDs)
- **Changes:**
  - Add `scene/3` round-trip serialization/deserialization test covering all 8 new nodes (`ParamType.Color`, `Float`, `Toggle`, non-default and omitted defaults) plus ABI quarantine check.
  - Ensure all 8 visible nodes appear in UI palette viewmodels (`EffectBrowserViewModel` / `NodeQuickSearchViewModel`).
- **Verify:** `dotnet test tests/OpenVJ.Tests -c Release --nologo`.

### Step 5: Behavioral Goldens (`Track2EffectsTests`), PNG Baselines & Full Verification
- **Files:**
  - `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs`
  - `tests/OpenVJ.Tests.Windows/Effects/Baselines/*.png` (8 new reference baselines)
  - `tests/OpenVJ.Tests.Windows/Effects/Track2EffectsTests.cs`
- **Changes:**
  - Update `EffectGoldenTests` line 81 so static generators (`gen.solid`, `gen.checker`, `gen.grid` at `speed = 0`) test determinism & param change instead of time drift.
  - Generate the 8 new `64x64` PNG baselines via `OPENVJ_UPDATE_BASELINES=1`.
  - Add `Track2EffectsTests.cs` using deterministic `gen.solid` / `gen.checker` / `gen.grid` inputs + fixed `FrameContext` + `alpha = 128` premul tests, verifying boundary identity (`maxAbsDiff <= 2`), `RGB <= A` invariant, CRT black barrel corners, `fx.edge_detect` Porter-Duff overlay & square edge contrast, `fx.chroma_key` key/invert/despill, and `gen.grid`/`gen.checker` aspect ratio correctness.
- **Verify:** `dotnet test tests/OpenVJ.Tests -c Release --nologo` and `dotnet test tests/OpenVJ.Tests.Windows -c Release --nologo`.
