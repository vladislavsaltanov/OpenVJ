# Group B item 4 — tolerance-based reference-image tests

**Status:** DONE 2026-11-30 (`a78b42d` goldens, `0d60581` first-Build uniform fix; 652 tests). 32 baselines,
7/7 merge coverage, zero pixel drift; the suite exposed and fixed a real first-frame uniform bug.

**Source:** [`2026-11-29-platform-seams.md`](2026-11-29-platform-seams.md) → "Phase 1 remainder", group B
item 4. Spec §7.4/§17: the Phase-1 gate is a tolerance-based reference comparison, not just determinism.
Today `EffectGoldenTests` checks determinism, non-blank output and a synthetic-mask heuristic; no baseline
PNGs exist and `core.merge` blend coverage is 4 of 7 modes.

## Constraints

- CPU Skia only (the existing `CpuSkiaRenderHarness`); no GPU, no new package.
- Baselines are committed binary PNGs under `tests/OpenVJ.Tests.Windows/Effects/Baselines/`.
- Deterministic render inputs: 64x64, `FrameContext(30, 0.5s)`, catalog default params, the existing
  synthetic source/history/mask slots.
- The tolerance must catch real pixel regressions and tolerate renderer-version noise. Rule: every channel
  difference is at most 4 (0..255) **and** the mean absolute channel difference is at most 0.5; a
  missing baseline fails with the regeneration command.
- Ponytail: reuse the existing harness and test file; no image-comparison framework, no per-effect code.

## Task 1 — Reference baselines, tolerance diff, 7/7 merge coverage

**Files:** `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs` (extend), new
`tests/OpenVJ.Tests.Windows/Effects/Baselines/*.png` (generated), and
`tests/OpenVJ.Tests.Windows/OpenVJ.Tests.Windows.csproj` only if the PNGs need to be copied/embedded.

- Add `[Theory] Effect_MatchesCommittedReferenceFrame(effectId)` over every `EffectCatalog.CreateAll`
  effect except `core.merge` (25 ids). Render the canonical frame and compare to
  `Effects/Baselines/<effectId>.png`.
- Add `[Theory] Merge_MatchesCommittedReferenceFrame(mode)` over all 7 `BlendMode` values with the existing
  solid inputs (A 200,40,40,255; B 40,120,220,180; opacity 0.75; swap false), comparing to
  `Baselines/merge-<mode>.png`. Extend `Merge_BlendsTwoDistinctInputsPerBlendMode` with the three missing
  modes (`Add`, `Difference`, `Overlay`) so coverage is 7/7.
- Baseline location: walk up from `AppContext.BaseDirectory` until a directory containing `OpenVJ.sln` is
  found, then `tests/OpenVJ.Tests.Windows/Effects/Baselines`.
  - `OPENVJ_UPDATE_BASELINES=1` writes/overwrites the PNG for the rendered frame and returns (no compare).
  - Otherwise a missing baseline fails with the exact env-var regeneration instruction.
- Comparison: decode the PNG with SkiaSharp, require 64x64 `Rgba8888`, compare RGBA bytes to the rendered
  frame: `maxAbsDiff <= 4` and `meanAbsDiff <= 0.5`. Report the max/mean and the worst pixel in the failure
  message. Also assert the rendered frame and the baseline are not fully transparent/black (a corrupt
  baseline must not pass silently).
- Generate the baselines by running the test once with `OPENVJ_UPDATE_BASELINES=1`, verify each PNG is
  non-blank and 64x64, then run the test suite twice without the env var and require both runs green.
- Keep the existing determinism/non-blank/mask/time tests unchanged.

**Tests/gates:**
1. `dotnet build OpenVJ.sln` — 0 errors.
2. `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~EffectGolden"` — green; run twice.
3. `dotnet test OpenVJ.sln` once — all green (baseline 616; the new theories add cases).
Commit the code and the baseline PNGs together; no push.

## Out of scope

GPU readback goldens, cross-machine baselines, perceptual/SSIM metrics, updating baselines automatically in
CI, spec edits (item 10 is separate).
