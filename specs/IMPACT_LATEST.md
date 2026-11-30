## Target

P0-2 from `docs/effects-nodes-audit-2026-11-30.md`: expose committed history frames to SkSL and make `fx.ghost` / `fx.slit_scan` consume distinct real frames.

## Dependents

- `src/OpenVJ.Plugin.Contract/IRenderContext.cs`: public effect/render seam; adds `DrawPassHistory`.
- `src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs`: shell/backend seam; adds the matching multi-history draw.
- `src/OpenVJ.Platform.Win/Rendering/RenderFrameContext.cs`: forwards the new call to the active deck backend.
- `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs`: binds `histTex` .. `histTex16`, preserves invalid-history fallback and slot ownership.
- `src/OpenVJ.Effects/SkSlEffect.cs`: validates child declarations, requests frames 1..N, selects one- vs multi-history draw without allocations.
- `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs`: ghost/slit-scan shaders gain real multi-frame children and semantics.
- Six test `IRenderContext` implementations across `SkSlEffectTests`, `EffectCatalogTests`, `EffectGoldenTests`, `DeckPairTests` and `GraphSchedulerTests`.
- `tests/OpenVJ.Tests.Windows/Effects/Baselines/fx.ghost.png` and `fx.slit_scan.png`: intentional output changes.

## Affected Stories

- Phase 1 correctness: audit P0-2 and feedback reference-golden coverage.
- Phase 1 feedback architecture: creates the seam later needed by P0-3 `frame_hold`.

## Test Coverage

- `HistoryRingTests` already prove frame indexing, wrap-around and resize invalidation.
- Catalog tests prove one-frame history binding and declared depth.
- CPU-Skia golden tests render every effect, but only with one history texture.
- Gap: no multi-child binding test, no distinct-history render proof, no multi-history allocation assertion.

## Risk: High

The change extends two public interfaces and touches every in-repo render-context implementation plus native child binding. The GPU ring already exists, so video memory does not grow, but an ordering/name mismatch can silently bind the wrong frame.

## Recommended action

Proceed with the approved two-task TDD plan: land and verify the generic seam first, then change ghost/slit-scan and refresh only their two baselines.
