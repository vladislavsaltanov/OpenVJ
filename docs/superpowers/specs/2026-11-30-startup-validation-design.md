# P0-7 — startup catalog validation and per-node fallback

## Intent

Shader compilation is lazy: a broken effect is discovered only when that node is instantiated, and
`DeckPair.Load/Flush` then rejects the whole bank (`DeckPair.cs:71-80`, `413-427`). Audit §5.4 asks for
startup validation and a per-node fallback.

## Chosen behavior

- At session startup, after the registry is built, instantiate and dispose every registered effect through
  the real host; log each id that fails. A broken catalog entry is known before any scene is loaded.
- In `GraphScheduler.BuildRuntimes`, catch `IEffect.Create` failure for one node and use a passthrough
  instance (`render.Blit(src, dst)`) for that node; log the id. The rest of the scene keeps rendering.
- Legacy additive modulation, presets and `ControlEdge` are untouched.

## Non-goals

- Rewriting the scene graph or auto-repairing presets.
- HUD badge for degraded nodes (log is the signal for now).
- Headless SkSL validation on CI (already covered by `EffectCatalogTests`).

## Constraints

- `OpenVJ.Core` may use only plugin-contract types (`IRenderContext.Blit` exists there; no SkiaSharp).
- The frame path stays allocation-free; fallback only runs at compile time.
- `IEffectInstance.Dispose` must release whatever `Create` allocated.

## Decisions

- Passthrough lives as a private instance class in `GraphScheduler` — no new public type or package.
- Prewarm lives in `OpenVJ.Effects.EffectCatalog.Prewarm` (pure, headless-testable) and is called once
  from `ViewportSession` after registry registration; failures are logged, never thrown.
- Multiple routes/ports on one node: passthrough copies the primary input slot, same as a bypassed effect.
