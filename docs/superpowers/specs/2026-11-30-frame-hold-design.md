# P0-3 — Frame Hold design

## Intent

Replace the periodic fade in `fx.frame_hold` with a real private GPU capture and a deterministic pulse-toggle state machine. A rising edge on `release` switches Hold ↔ Live; entering Hold captures the current input, entering Live crossfades back over `holdSec`.

## Behavior

- Initial state is Live.
- Rising edge while Live: clear and copy `srcTex` into a persistent capture texture, enter Held, output the captured frame.
- Rising edge while Held: start a crossfade from the captured frame to live; after `holdSec`, remain Live.
- No rising edge: keep the current state; falling edges and a held-high `release` do not retrigger.
- Resize releases the old capture, allocates the new size and returns to Live rather than showing an uninitialized capture. `Dispose` releases the capture.

## Goals

- True per-node capture, independent of the deck history ring and downstream effects.
- Premultiplied-correct GPU-only capture and crossfade.
- No per-frame allocation after first initialization/resize.
- Old presets keep the same parameter ids/ranges.

## Non-goals

- Global `F` show-freeze behavior.
- Dedicated trigger-button widget/command kind: `release` remains a 0/1 `Toggle` transport, but the effect consumes only rising edges. A momentary UI button can be added separately without changing the effect contract.
- Asset decoding, dynamic history capacity or datamosh block matching.

## Constraints

- `OpenVJ.Plugin.Contract` remains platform/Skia-free.
- Capture lives on GPU and is released exactly once.
- First frame and missing capture degrade to live passthrough.

## Approaches considered

1. **Host-owned persistent texture + custom state machine (chosen).** `IEffectHost` gains `CreateTexture`/`ReleaseTexture`, forwarding the existing `IRenderBackend` methods. `FrameHoldEffect` owns one RGBA slot and a small C# state machine; a two-child shader mixes capture/live.
2. **Deck history ring as capture.** Rejected: history is the finished deck output, advances every frame and cannot pin an arbitrary node-local frame.
3. **Per-frame temp texture.** Rejected: pooled temps are reclaimed at `EndFrame` and may be overwritten before the next held frame.

## Design

- Add `CreateTexture` and `ReleaseTexture` to `IEffectHost`; update the desktop host and all test hosts.
- Add `FrameHoldEffect` with public `SkSl`/`Layout` for headless tests. It declares `srcTex`, private `histTex` (the capture slot) and `uLiveMix`; `HistoryFramesRequired` is 0.
- Reuse `DrawPassHistory` with a one-frame span to bind the private capture, avoiding another render-context API.
- Capture uses `Clear(capture)` + `Blit(src, capture)` so alpha is replaced correctly rather than accumulated.
- Unit tests use solid colors to prove capture, held-high suppression, pulse-toggle release, crossfade midpoint/completion, resize and dispose lifecycle.
- Refresh only the `fx.frame_hold` reference baseline.
