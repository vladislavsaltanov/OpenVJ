# P0-1 — Effects resolution contract

Spec: `docs/effects-nodes-audit-2026-11-30.md` §5.1, §10.2 and §11. The audit is the binding requirement; this plan splits its first exit criterion into two commits.

## Global constraints

- Keep the existing 720p reference scale for pixel-sized controls: `uResolution.y / 720`.
- Use `p / uResolution` for frame UVs and aspect-correct radial geometry where shape matters.
- Do not change preset schema or expose auto-driven resolution in the editor.
- No new dependency. Reuse `SkSlEffect.Initialize`, `ParamLayout` and the CPU-Skia test harness.
- Regenerate reference PNGs only after the resolution tests pass and the changed effects are named.

## Task 1: Catalog resolution contract

### Steps

1. RED: add contract tests proving every `SkSlEffect` declares an engine-written Vec2 `uResolution`, every pass declares it, and the instance packs the current frame size.
2. RED: add real CPU-Skia comparisons at 320×180 and 640×360 for the four `gen.*` SkSL generators and the pixel-scaled glitch/stylize effects. Disable VHS grain in its fixture so the comparison measures geometry, not per-pixel noise.
3. Run `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~ResolutionContract"`. Expected: failures name missing `uResolution` and non-invariant generator/pixel geometry.
4. GREEN: add the auto-driven declaration to missing catalog effects and normalize fixed dimensions/pixel constants. Keep `gen.plasma` on its existing `iResolution` layout and aspect-correct it.
5. Update the parameter-id expectations, run the resolution tests, then regenerate only affected reference baselines with `OPENVJ_UPDATE_BASELINES=1`.
6. Run the complete Windows test project. Expected: all tests pass, including committed reference frames.
7. Commit the catalog slice.

## Task 2: Stress-pass resolution contract

### Steps

1. RED: update pass tests to require `uPhase` plus engine-written Vec2 `uResolution`; add a real uniform-block assertion after `Initialize(1920×1080)`.
2. RED: add CPU-Skia comparisons proving `pass.vignette` and `pass.ripple` keep the same normalized geometry at two resolutions.
3. Run `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~PassEffectsTests|FullyQualifiedName~ResolutionContract"`. Expected: pass layout and rendering failures.
4. GREEN: extend `PassEffect`'s cached layout/block, write resolution in `Initialize`, compile through the existing host seam, normalize pass pixel constants, and initialize passes from `StressChain.Run`.
5. Run the complete Windows test project. Expected: all tests pass.
6. Commit the stress-pass slice.
