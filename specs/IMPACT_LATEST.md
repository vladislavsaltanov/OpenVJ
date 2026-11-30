## Target

P0-3 from `docs/effects-nodes-audit-2026-11-30.md`: replace `fx.frame_hold` periodic fading with a private GPU capture, rising-edge pulse-toggle and crossfade.

## Dependents

- `src/OpenVJ.Plugin.Contract/IEffectHost.cs`: adds persistent texture create/release services.
- `src/OpenVJ.Desktop/Rendering/EffectHost.cs`: forwards those services to `IRenderBackend`.
- `src/OpenVJ.Effects/Catalog/FrameHoldEffect.cs`: new custom stateful effect and capture owner.
- `src/OpenVJ.Effects/Catalog/FeedbackEffects.cs`: replaces the old `SkSlEffect` frame-hold declaration.
- `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs`: CPU host needs real texture lifecycle and history-call instrumentation.
- `tests/OpenVJ.Tests.Windows/Effects/SkSlEffectTests.cs`, `ControlRouterTests.cs`, `GraphSchedulerTests.cs`, `EffectBrowserViewModelTests.cs`: test `IEffectHost` implementations.
- `FeedbackCatalogTests` / `EffectCatalogTests`: frame-hold is no longer a ring-required `SkSlEffect`.
- `tests/OpenVJ.Tests.Windows/Effects/Baselines/fx.frame_hold.png`: verified unchanged because the canonical frame remains initial Live passthrough.

## Affected Stories

- Phase 1 correctness: audit P0-3 and feedback DoD.
- Effect host contract: persistent GPU resource ownership for stateful effects.

## Test Coverage

- Existing feedback tests pin ids, params, history depth and draw seams.
- Existing CPU-Skia goldens render every catalog effect.
- Existing backend tests cover persistent `CreateTexture`/`ReleaseTexture`.
- Gap: no stateful capture, rising-edge, crossfade, resize or dispose oracle.

## Risk: High

The change extends the public effect-host contract, introduces a custom `IEffectInstance`, and touches every in-repo host implementation plus feedback/catalog assumptions. Incorrect ownership can leak a full RGBA frame; incorrect state edges can recapture every frame.

## Recommended action

Proceed with the approved single-slice TDD plan: prove behavior with solid-color CPU-Skia tests first, then add host lifecycle, implement the state machine, adapt existing tests and refresh only the frame-hold baseline.
