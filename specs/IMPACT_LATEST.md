## Target

P0-1 from `docs/effects-nodes-audit-2026-11-30.md`: make catalog and stress-pass shaders resolution-aware, using the existing auto-driven `uResolution` seam instead of hard-coded 1280×720/pixel constants.

## Dependents

- `src/OpenVJ.Effects/SkSlEffect.cs`: existing `uResolution` declaration/packing/Initialize path used by all `SkSlEffect` instances.
- `src/OpenVJ.Effects/Catalog/GlitchEffects.cs`: chroma bleed, block glitch, pixel sort and VHS use pixel-space constants.
- `src/OpenVJ.Effects/Catalog/StylizeEffects.cs`: ASCII cell size and Kuwahara radius/upscale use pixel-space constants.
- `src/OpenVJ.Effects/Catalog/GeneratorEffects.cs`: noise, gradient, image and video loop normalize against fixed dimensions.
- `src/OpenVJ.Effects/GenPlasmaEffect.cs`: already carries `iResolution`; aspect correction is missing.
- `src/OpenVJ.Effects/PassEffects.cs`: custom one-float pass layout has no resolution uniform; warp/glitch/vignette/ripple/edge use pixel-space constants.
- `src/OpenVJ.Desktop/Rendering/StressChain.cs`: must initialize each pass with the current frame size before processing.
- `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs`: consumes the uniform blocks; no API change expected.
- `tests/OpenVJ.Tests.Windows/Effects/*`: parameter-id, compile, layout and golden tests pin the current declarations/output.
- `tests/OpenVJ.Tests.Windows/Rendering/PassEffectsTests.cs`: pins the current one-uniform pass layout.
- `tests/OpenVJ.Tests.Windows/Effects/Baselines/*.png`: intentional output changes require reviewed regeneration.

## Affected Stories

- Phase 1 correctness: audit P0-1 and its resolution-matrix exit criterion.
- Phase 1 stress-chain DoD: `pass.*` must remain valid above 720p.

## Test Coverage

- Existing catalog tests compile every shader and verify declaration/layout equality.
- Existing reference goldens cover every catalog effect at 64×64.
- Existing pass tests compile all ten stress passes and validate child binding.
- Existing `SkSlEffectTests` and feedback tests verify engine-written resolution packing.
- Gap: no multi-resolution rendering comparison; no proof that normalized geometry stays stable.

## Risk: High

The change touches shared shader declarations, a custom pass uniform layout, the stress-chain caller and committed reference images; old presets remain compatible because auto-driven parameters are engine-owned overrides, but output intentionally changes.

## Recommended action

Add resolution-contract tests first, implement catalog normalization as one commit, then stress-pass normalization as a second commit. Regenerate only the affected reference baselines after reviewing the diffs.
