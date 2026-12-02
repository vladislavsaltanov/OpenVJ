# P0-2 — Multi-frame history design

## Intent

Make `fx.ghost` and `fx.slit_scan` read real frames from the existing deck history ring instead of faking multiplicity inside one frame. This closes the P0-2 spec gap without adding GPU textures or changing presets.

## Goals

- Expose history frames 1..16 to SkSL through child slots `histTex`, `histTex2` .. `histTex16`; ghost/slit-scan use frames 1..8.
- Keep one-frame feedback (`trails`, `datamosh_lite`, `frame_hold`) on the existing `DrawPass2` path.
- Preserve zero-copy, allocation-free frame processing and first-frame degrade-to-source behavior.
- Add contract and real CPU-Skia tests proving distinct history frames are bound and consumed.

## Non-goals

- `frame_hold` capture/crossfade remains P0-3.
- Real datamosh block matching, dynamic ring capacity and asset decoding remain separate audit items.
- No preset schema or visible parameter changes.

## Constraints

- `OpenVJ.Plugin.Contract` stays free of Skia/platform types.
- The backend already owns 16 RGBA history slots per deck; this change only exposes existing slots.
- Missing history refs must bind the source, never throw or sample released slots.
- Hot paths must not allocate: history refs are stack-filled and child names are static.

## Approaches considered

1. **Expose multiple child slots (chosen).** Add `DrawPassHistory(source, ReadOnlySpan<GpuTextureRef> history, ...)`; bind `histTex`, `histTex2` .. `histTex16`. Real ghost/slit behavior, no extra video memory, moderate interface/test fan-out.
2. **Honest depth 1.** Reduce `WithHistory(8)` to 1 and rename/document approximations. Smallest diff, but leaves the spec behavior and P0-3 architecture unresolved.
3. **Texture array.** One array child for all frames. Smaller shader interface, but the current SkiaSharp child-binding seam does not expose a portable texture-array path.

## Design

- `IRenderContext` and `IEngineRenderBackend` gain `DrawPassHistory`; `RenderFrameContext` forwards it.
- `HistoryShaderChildren` in `OpenVJ.Plugin.Contract` owns the stable `histTex` .. `histTex16` names so effects and platform backends share one mapping without a layer dependency.
- `SkSlEffect.WithHistory(n)` validates every required child name. `Process` stack-allocates up to 16 `GpuTextureRef`s, calls `GetHistoryFrame(1..n)`, and uses `DrawPassHistory` only when `n > 1`.
- `SkiaRenderBackend.DrawPassHistory` shares the existing two-child draw core, binds static `histTex` .. `histTex16` names in order, and substitutes the source for invalid refs.
- `fx.ghost` samples copies from distinct committed frames. `fx.slit_scan` maps bands across the available moments; `timeWindow=0` becomes a true bypass.
- Existing `histTex` remains frame 1 for compatibility with one-frame effects.

## Builder decisions

- Keep the existing `DrawPass2` method for one-frame feedback to avoid unnecessary churn.
- Use eight explicit SkSL branches for slit-scan frame selection; SkSL child uniforms cannot be indexed dynamically.
- Leave the 16-slot ring capacity unchanged in this slice.
