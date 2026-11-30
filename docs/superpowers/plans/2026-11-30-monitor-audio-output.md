# Monitor Output + Audio Track — Phase 1 remainder, group A item 3

**Status:** item 3 DONE 2026-11-30. 3a (monitor output) and 3c (AAC record/offline track) are implemented,
reviewed, live-proven and committed; 3b (playback/monitor audio) was skipped by decision. `dotnet test` is
616/616. The proof numbers and the three extra offline-render defects fixed en route are in
[`2026-11-30-monitor-3a.md`](2026-11-30-monitor-3a.md) and
[`2026-11-30-audio-track-3c.md`](2026-11-30-audio-track-3c.md). Written 2026-11-30 after group A items 1-2
closed (`08f5af1..8229fb9`, 592/592 tests).
**Source:** `docs/superpowers/plans/2026-11-29-platform-seams.md` → "Phase 1 remainder", group A item 3;
spec §10.2 (record) and §10.3 (offline render); approved output-settings part 1
(`C:\Users\vlads\.claude\plans\robust-seeking-glacier.md`), where monitor and audio are explicit later phases.

**Why this is a plan, not a task:** the item bundles a platform-plumbing slice (a second output window)
with an audio subsystem, and the audio product semantics are still open. Coding before those decisions
risks rework, so the next session starts here.

## Current state (grounded)

- **Output node settings already exist per bank.** `src/OpenVJ.Core/Scene/OutputNodeCatalog.cs` declares
  `resolution` and `fps`, read from the graph's Output node; part 1 is implemented and tested. Monitor
  and audio were left out of that plan (§5 there).
- **Preview present.** `RenderLoop` renders the final texture and presents it through
  `IEngineRenderBackend.Present(..., OutputTargets.Preview)`; `D3D12Swapchain` and `SkiaRenderBackend`
  live in `src/OpenVJ.Platform.Win/Rendering/`. The preview swapchain creates its own D3D12
  factory/device/queue today; a monitor swapchain must share them (single-GPU-owner invariant).
- **Platform seams are in place.** `IPlatformRig` builds host/backend/capture and the encoder/audio/MIDI
  factories; `IPlatformRigFactory.Create(childHandle, width, height)` is the existing pattern for handing
  an HWND to the platform layer; `IDisplayStateMonitor` reports session lock/display-off.
- **Display enumeration** is available to the shell through Avalonia `Screens.All` (`Bounds`, `IsPrimary`,
  `DisplayName`); it must not leak into `Platform.Contract`.
- **Audio is capture-only.** `IAudioCapture` wraps `WasapiLoopbackSource`, which feeds `SpectrumAnalyzer`;
  there is no WASAPI render client, no audio decode in `MfVideoFileSource`, and no audio stream in
  `MfH264SinkWriter`/`WindowsVideoEncoder` (one video stream).
- **File playback** (`IMediaPlayback`) exposes pause/seek/position/duration but no audio.
- **Output settings currently follow the edit deck** (handoff caveat: during a crossfade the edited bank's
  settings apply). Monitor output probably needs the program/on-air bank instead — product decision below.

## Product decisions to resolve first

Record the answers in this file before writing a slice plan.

### Decisions taken 2026-11-30 (owner approved the plan and delegated the rulings)

**Monitor**

1. **Bank semantics: edit deck, same Output node as resolution/FPS.** The monitor presents exactly the
   frame the graph produces, and that frame's size is already resolved from the edited bank. A program-bank
   rule would need a second settings source and could resize the graph mid-crossfade (a re-render storm).
   *Cost if wrong:* during a crossfade the monitor follows the bank being edited, not the one dominating the
   program; the rule is documented here and in the plan.
2. **Display identity: 1-based index into `Screens.All` order (`monitor` param 1..8, 0 = off).** No stable
   display id (Avalonia exposes none). A removed/invalid display disables the monitor; no primary fallback
   (covering the UI display unexpectedly is worse). The setting stays in the bank so a returning display can
   be re-selected.
3. **Window mode: borderless topmost non-activating popup covering the chosen screen.** No focus stealing
   (`WS_EX_NOACTIVATE`), no cursor hiding, no exclusive fullscreen.
4. **Monitor resolution: letterbox the program frame to the display, never switch display modes.**
5. **Present policy: preview vsync paces the loop; monitor presents with DXGI sync interval 0.** A second
   `Present(1)` would add a vblank wait per frame (~7 ms at 144 Hz). A monitor slower than the render rate
   backpressures the shared flip queue — accepted for the MVP and recorded as a risk.
6. **Suspension: the existing loop park covers lock/display-off/minimize; the monitor holds its last frame.**
   Monitor-window occlusion does not park the loop.
7. **Recording/offline: the monitor keeps presenting the live program during a take; offline render is
   headless and presents nothing.**
8. **Device loss: the output disables itself, the loop stops calling it, preview/record continue.** The
   window may hold a frozen frame until the setting is toggled; it is not auto-destroyed.

**Audio**

1. **Shape: record/offline AAC track first (3c); no playback/monitor audio in Phase 1 (3b skipped).**
2. Live source: the same WASAPI loopback the analyzer hears, tapped once and shared.
3. Offline source: the source file's audio track; no audio stream when the file has none.
4. Feedback: no monitor playback, so no loopback feedback path in Phase 1.
5. Codec: AAC-LC, 48 kHz, stereo, ~192 kbps.
6. A/V sync: live wall clock, offline frame timestamps; drift budget one video frame per take.

### Monitor

1. **Bank semantics.** Should the monitor follow the program/on-air bank rather than the edit deck?
   Today's `OutputSettings` follow the edit deck; changing that for monitor only needs a deliberate rule.
2. **Display identity and fallback.** Index-based (`Screens.All` order) vs stable display id; what happens
   when the chosen display is removed (disable monitor, fall back to primary, keep the last geometry).
3. **Window mode.** Borderless fullscreen on the chosen display, exclusive fullscreen, or a normal window;
   cursor visibility, always-on-top, focus stealing.
4. **Monitor resolution.** Output resolution letterboxed/scaled to the display, or switch the display mode.
5. **Present policy.** Present every rendered frame; which vsync drives pacing; mixed preview/monitor
   refresh; tear vs stutter.
6. **Suspension.** Monitor window occluded/minimized, session locked, display off: stop presenting and
   resume without a device-lost.
7. **Recording/offline.** Monitor keeps showing the live program during a take; offline render is headless
   and presents nothing.
8. **Device loss.** A failed monitor swapchain must degrade (disable monitor, log once) without stopping
   preview or recording.

### Audio

1. **Product shape.** Playback/monitor only, a record/offline AAC track only, or both. Recommended default:
   the record/offline track first; monitor playback optional.
2. **Live track source.** The same WASAPI loopback the analyzer hears (system mix) vs a dedicated input;
   what is recorded when loopback is silent or unavailable.
3. **Offline track source.** The source file's audio track; when it has none — no audio stream or silence?
4. **Monitor playback source.** Decoded file audio (needs a decode path) or live loopback passthrough.
   Feedback risk: if the app plays audio that loopback then captures, the recorded/monitored mix can feed
   back.
5. **Codec/format.** AAC-LC, 48 kHz, stereo, ~192 kbps; confirm the MF AAC encoder on the target Windows.
6. **A/V sync.** Live wall clock vs frame timestamps; offline frame index; sample padding/drop and the
   acceptable drift budget.
7. **Settings.** Global vs per-bank; volume/mute; does monitor audio follow bank switches/crossfader.

## Proposed slices

Each slice gets its own detailed implementation plan (files, tests, live commands) before coding; this
document is the product/architecture frame.

### 3a — Monitor output (do first, independent of audio)

- **Contract.** Add `IMonitorOutput : IDisposable` to `OpenVJ.Platform.Contract`:
  `bool IsAvailable { get; }`, `void Resize(int width, int height)`,
  `bool Present(GpuTextureRef frame)` (false = unavailable/device lost, caller degrades). No Skia/Vortice
  types; `GpuTextureRef` comes from `Plugin.Contract`.
- **Rig.** `IPlatformRig.CreateMonitorOutput(nint hwnd, int width, int height)`; `WindowsPlatformRig`
  builds a second swapchain on the **same** D3D12 device/queue/factory as the preview host. Refactor
  `D3D12Swapchain` to accept the shared device/queue (or expose them from the preview host) — this is the
  single-GPU-owner change.
- **Present path.** The final `GpuTextureRef` must reach the monitor backbuffer. Preferred: reuse the
  existing `SkiaRenderBackend` context — `CreateDrawableTarget` on the monitor backbuffer, then the same
  scaled blit used by preview. Alternative: a D3D12 copy. Decide after a spike; this is the main unknown.
- **Shell.** `MainWindow`/`ViewportHost` enumerates `Screens.All`, creates a borderless Avalonia window on
  the chosen screen, passes its HWND to `CreateMonitorOutput`, shows it, and disposes both on close/change.
  The shell owns window lifetime; the rig owns the swapchain.
- **Settings.** Add a `monitor` param to `OutputNodeCatalog` (0 = off, 1..N = display index; static labels
  cannot carry display names, so the UI can render `Дисплей N` or the shell can map names). Persist per
  bank like resolution/fps. `OutputSettings` gains `MonitorIndex`; decide program vs edit bank (above).
- **RenderLoop.** After the preview present, present to the monitor if active and not suspended. Catch
  failure, disable the monitor, keep preview/record running. Do not add a second render pass: the same
  final texture is presented twice.
- **Tests.** `OutputNodeCatalogTests`: monitor default/clamp/round-trip; bank switch picks the right index;
  `TryGet`/settings parsing. No GPU unit test; live: second window on the chosen display, unplug/fallback,
  lock/display-off pause/resume, app close leaves no orphan window.
- **Risks.** Second swapchain on the same device/queue may hit D3D12/DWM constraints; mixed refresh and
  exclusive fullscreen can stutter; monitor window focus/alt-tab.

### 3b — Audio playback / monitor

- **Contract.** `IAudioPlayback : IDisposable` (`bool IsRunning`, `Start()`, `Stop()`, `Volume`, maybe
  `Describe()`); `IPlatformRig.CreateAudioPlayback()`.
- **Windows.** WASAPI render client in shared mode (CsWin32 `IAudioClient`/`IAudioRenderClient`), 48 kHz
  stereo float; event-driven or a small pull loop. The source is either a decoded file audio queue or a
  live loopback tee.
- **File decode.** Extend `MfVideoFileSource` or add an audio-specific source (MF SourceReader audio
  stream → PCM). `IMediaPlayback` starts/stops audio with the file.
- **Feedback risk.** Loopback capture plus monitor playback can feed back; default to muted monitor audio
  or a separate endpoint, and document it.
- **Tests.** No hardware unit test; live with a file; measure drift and pause/seek parity.
- **Open questions.** Which source; does playback follow pause/seek; acceptable latency; per-bank or global.

### 3c — AAC track in record / offline render

- **Encoder.** Extend `IVideoEncoder`/`WindowsVideoEncoder` with an audio track:
  `Start(..., AudioOptions?)`, `EncodeAudio(ReadOnlySpan<byte> pcm, long timestampHns)`, or a muxer that
  owns both streams. The SinkWriter adds an AAC stream; the hardware H.264 path uses the same MPEG-4 sink;
  PCM samples are fed with timestamps.
- **Live source.** Tap PCM from `WasapiLoopbackSource` (currently only feeds the FFT). The analyzer and
  the encoder should consume the same buffer, not open a second capture.
- **Offline source.** Decode the source file's audio (same path as 3b), feed with frame timestamps; if no
  audio track, either no stream or silence (decision above).
- **A/V sync.** Same timeline as video; live wall clock, offline frame index; pad/drop samples to keep the
  track aligned; define the drift budget.
- **Tests.** SinkWriter audio-stream integration; MP4 has an audio track with the expected duration;
  offline render on a clip with audio; fallback when the AAC encoder is missing.
- **Risks.** AAC MFT availability/encoder selection; hardware path audio mux; sample-rate conversion;
  loopback feedback.

## Order and next-session checklist

1. Read this file, spec §10.2/§10.3, and the approved output-settings plan.
2. Answer the **Product decisions** above and record the answers here.
3. Write the detailed 3a (monitor) implementation plan; implement, test, live-verify.
4. Then choose 3c (record/offline AAC) or 3b (playback) based on the product decision; recommended order:
   **3a → 3c → 3b**, because a recorded audio track is the user-facing deliverable and playback is optional.
5. Each slice: incremental commits, `dotnet test` green, live smoke, no push without owner confirmation.

## Acceptance for item 3

- **Monitor:** a second borderless output on the chosen display, per-bank, surviving lock/display-off and
  monitor device loss without stopping preview/record.
- **Audio:** a record/offline MP4 contains an AAC track synchronized with video (duration within one frame);
  if playback is chosen, monitor audio works; missing devices degrade silently (spec §2.3.2).

## Results (2026-11-30)

**3a monitor output — DONE.** Commits `3136dbf` (Output-node `monitor` setting), `fbcc9f9` (`IMonitorOutput`
+ shared-device swapchain), `4bce7a3` + `6970159` (render-loop/session present, guarded teardown),
`47e9675` (Win32 monitor popup + shell reconciliation). Live: a 1920x1080 borderless topmost popup appears
on display 1, `MonitorActive` stays true at 144 fps / 6.93 ms, a 3 s hardware take writes 426/427 frames
with `finalize=ok`, and closing the app destroys the popup and exits. Device loss disables the output only;
the window keeps its last frame until the setting changes (documented).

**3c AAC track — DONE.** Commits `51204cf` (seams + WASAPI PCM tap), `fc7ff9b` + `9e79478` (CPU SinkWriter
AAC + deterministic video-only degrade), `d78fcaf` (hardware MPEG-4 muxer AAC), `06d12f0` + `d40d799`
(file audio decoder), `e943700` (session live/offline feeding). Live: 5 s take -> H.264 5.0374 s + AAC
5.0560 s (18.6 ms apart), 477 audio chunks, tone at mean -27.0 dB, `finalize=ok`. Offline: 6 s clip ->
video 6.0000 s + AAC 5.9946 s (5.4 ms apart, inside one 33.3 ms frame), non-silent; a video-only clip
renders 3.0000 s with no audio stream. 3b (playback) was not implemented, so there is no monitor audio and
no loopback feedback path.

**Pre-existing offline-render defects found and fixed by the proof:** `72a62f6` offline passes decode on a
bridge matching the file's native geometry (640x360 files failed with `MF_E_INVALIDMEDIATYPE`); `35e3edf`
offline passes use the frame-exact CPU writer because the async hardware MFT lost the head of a paced pass;
`58588ca` the record sink accepts only sequential offline frame indices so a live frame can no longer slip
into a take and make the muxer drop frames around its timestamp.

**Tests:** 616/616 (358 core + 258 Windows). The monitor slice added 9 headless tests (setting + index map);
the audio slice added 7 (tap, AAC integration, file decode; the hardware proof is env-gated).

## Out of scope

macOS monitor/audio (`OpenVJ.Platform.Mac`), virtual camera, LAN audio, audio DSP/effects, DAW features,
multi-monitor walls, HDR.

## Risks / open questions

- The second swapchain present path is the main technical unknown; spike it before the full slice.
- Per-bank vs program-bank settings semantics; output settings currently follow the edit deck.
- AAC encoder availability and hardware-encode audio mux.
- Feedback loop between monitor playback and loopback capture.
