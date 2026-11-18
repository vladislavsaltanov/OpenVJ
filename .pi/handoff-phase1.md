# Handoff — OpenVJ Phase 0 → Phase 1 (MVP)

Self-contained briefing for a fresh agent. Read the referenced files before
touching anything; this document carries the context that is NOT in the code.

## Task

Continue OpenVJ development: **Phase 1 (MVP)** per `docs/spec-v2.2.md` §17
(roadmap table, row "1. MVP"). Scope for this phase, in the spec's own words:
topological DAG scheduler + history ring, 25 effects + `core.merge`, the UI from
the concept mockup (browser with search/favourites, vertical node canvas with a
`⚙` popover, decks A/B), presets `scene/2`, H.264 recording, segmentation
SS+RVM (`fx.cutout`), auto-degradation, `TransportClock` core (Internal + Tap),
MIDI core (Note/CC/PC + MIDI Learn + banks + hotkey parity).

Start with the engine core (scheduler + history ring + `core.merge` + effects),
then the UI shell against the pinned reference image. Do not start with the UI.

## Context

Phase 0 (techspike, §17.1) is COMPLETE on the Windows half. Everything below is
verified by build/test gates plus live GPU runs, not by assumption.

Repo: `E:/OtherProjects/OpenVJ`, branch **`feat/phase0-steps-1-2`** (three
commits: `d2a88c9` scaffold, `72360a3` capture, `108773f` mask service).
`main` is protected by a hook — direct commits there are blocked; keep working
on the feature branch or branch off it.

Gates: `dotnet build OpenVJ.sln` = 0 errors, `dotnet test` = **49/49 passing**.

## Relevant files

- `docs/spec-v2.2.md` — the authoritative spec (18 sections, Russian). §17 is
  the roadmap; §17.1 is the phase-0 checklist that is now done.
- `AGENTS.md` — repo invariants and the directory map. Read before coding.
- `docs/reference/main-ui-concept.png` — the user's UI reference for phase 1:
  viewport left with `Настройки`/`Вид мультивхода`/`Пауза`/`Запись`/`Рендер`,
  effect browser right (search, `Все`/`Избранное`, star + add), compact vertical
  DAG below it (`Камера 1`/`Фон камера` → `Glitch`/`Cut out` → `Объединение` →
  `Smear` → `Выход 1`, with port numbers on merge inputs), status row
  `Несохранённый проект...`. This is the agreed picture — build to it.
- `src/OpenVJ.Plugin.Contract/` — the frozen-ish engine contracts (spec §7.2 +
  §14). `IRenderBackend`, `IRenderContext`, `IEffect`, `IEffectInstance`,
  `GpuTextureRef` (opaque, slot id + native handle). Phase-3 ABI freeze; additive
  changes are allowed now but must carry the `NOT ABI-final` comment line.
- `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs` — the GPU backend: O(1)
  slot table, temp-texture pool, cached paints, cached uniform blobs, external
  texture wraps, mask upload, `DrawPass` (child-shader pass), `ApplyMask`.
- `src/OpenVJ.Desktop/Rendering/CompiledSkShader.cs` — uniform-blob cache +
  cached children. The allocation trap lives here (see Constraints).
- `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` — the render thread: frame pass,
  mask submit/consume, stress harness, metrics ring.
- `src/OpenVJ.Platform.Win/Capture/D3D11On12Bridge.cs` — 11on12 bridge, NV12
  staging, VideoProcessorBlt conversion, pool + fences.
- `src/OpenVJ.Inference/` — ORT mask service: `OrtMaskSource`, `EpBenchmark`,
  `MachineProfile`, `MaskTransforms`.
- `.pi/active-task.md` — the live task tracker with measured numbers and open
  items. Read it first; keep it updated as you work.
- `.pi/specs/step2-render-backend.md`, `step3-capture-rig.md`,
  `step4-mask-service.md` — the three phase-0 design docs, each starting with a
  verified API-surface section. Those §0 blocks are empirically verified on this
  machine — trust them over your memory of the libraries.

## Current state

Works (verified):
- Avalonia 12 window with a native child-HWND flip-model swapchain; plasma
  renders at 144 fps vsync, 6.8–6.9 ms/frame, 128 B/frame.
- Zero-copy capture: NV12 → RGBA in the GPU video processor, staging via a plain
  D3D11 texture; synthetic 720p source proves the path end to end; the grep for
  CPU pixel copies in the pipeline returns nothing.
- Async mask service: DirectML selected automatically (1481 Hz benchmark
  capability, ~66 Hz live refresh), mask consumed by a DstIn cutout composite.
- Stress harness (10 SkSL passes + merge + cutout + mask): 0.10–0.12 ms, frame
  stays 130–132 fps. Arm it with `OPENVJ_STRESS=1`; metrics echo with
  `OPENVJ_METRICS_STDOUT=1`.

Not done / blocked:
- **macOS half of steps 2–3**: `net10.0-macos`, AVFoundation, MTKView, CoreML,
  and the mandatory CoreML FP16 divergence test (spec §4.1, §8.3). Needs a Mac.
- Real camera path is compile-correct and pool-correct but **never negotiated
  NV12 on this box** (MF enumerates a device, no NV12 mode) — the session
  degrades to synthetic. Verify again on hardware that exposes NV12.
- UHD-620 (minimum-class) frame budget is unmeasurable here; only the
  middle-class path was measured.
- The stress harness costs ~4.5 KB/frame of managed wrappers
  (`SKSurface.Snapshot` + `SKShader.CreateImage` per pass). Production path is
  290 B/frame. Known phase-1 fix: image-backed slots.

## What was tried

- **SkSL planar NV12→RGB** — abandoned: Skia-D3D12 cannot texture
  `R8G8_UNORM` at all (`SKImage.FromTexture` returns null for Rg88 in both planar
  sizes while the R8 wrap succeeds). Replaced by the hardware video processor;
  `TexturePixelFormat.Rg8` and the planar `VideoFrame` split were removed with it.
- **Committed `Texture2D` on an upload heap with `RowMajor` layout** — abandoned:
  `E_INVALIDARG` on every heap type and format combination. Staging became a
  plain D3D11 texture fed by `UpdateSubresource`.
- **Rendering into a wrapped texture from the video processor** — impossible:
  output views need `RenderTarget` bind, which an 11on12 wrap cannot carry.
  Blit goes to a plain D3D11 RT target, then a GPU copy into the wrapped plane.
- **`Microsoft.ML.OnnxRuntime` 1.32 + DirectML 1.24.4 side by side** — abandoned:
  DML silently stays unregistered. Use the DML package alone.
- **XNNPACK EP** — does not exist in desktop .NET ORT packages at all; spec §4.1
  assumed it. Benchmark is CPU vs DirectML.

## Decisions

- **One GPU universe.** 11on12 over the same D3D12 device so MF and Skia share
  memory; no KeyedMutex, fences via acquire/release + the 2 s bounded wait.
- **Contracts stay backend-agnostic.** No SkiaSharp/Avalonia type crosses
  `OpenVJ.Core` or `Plugin.Contract`; an architecture test enforces it for Core,
  Contract and Effects.
- **Degrade, never fail.** No camera → synthetic; no DML → CPU; no model → no
  mask, frame keeps rendering. Every one of these paths is exercised, not
  theoretical.
- **Measurement is code, not a screenshot.** `OPENVJ_METRICS_STDOUT` echoes the
  HUD line; `OPENVJ_STRESS` arms the DoD chain; pure math that a screenshot
  cannot verify (e.g. mask coverage) is pinned by a headless test.
- **Skia objects are cached, never per frame.** Paints, uniform blobs, children
  wrappers, back-buffer wraps. `ToData()`/`ToArray()` on the frame path are
  banned (trap mono/SkiaSharp#3859).

## Acceptance criteria

- [ ] DAG scheduler executes nodes in topological order; a 2-input merge node
      works; a cycle is rejected with a clear error.
- [ ] 25 MVP effects + `core.merge` per spec §7.4, each with declared
      `EffectParam`s and a golden-frame or headless compile test.
- [ ] History ring (16 textures) feeds feedback effects; frame budget unchanged.
- [ ] UI matches `docs/reference/main-ui-concept.png`: browser with search +
      favourites, vertical node canvas with `⚙` popover, decks A/B.
- [ ] Presets serialise to versioned JSON (`scene/2`) and round-trip.
- [ ] H.264 recording runs without dropping preview fps on this machine.
- [ ] `TransportClock` (Internal + Tap) drives LFO modulation deterministically
      under `FakeTimeProvider`.
- [ ] MIDI Note/CC/PC + MIDI Learn + bank switching land on the frame boundary,
      never through the UI thread.
- [ ] Gates stay green: `dotnet build` 0 errors, `dotnet test` all passing.
- [ ] `.pi/active-task.md` updated with measured numbers, not adjectives.

## Constraints

- **Never commit to `main`** — a hook blocks it; work on a branch.
- **Do not leak SkiaSharp or Avalonia into Core/Contract/Effects.** The
  architecture test fails the build; do not "fix" it by relaxing the test.
- **No CPU pixel copies on the frame path.** The inference readback (256×256
  downscale) and the synthetic writer's upload are the only sanctioned CPU
  touches, both upstream of the frame pipeline, both commented as such.
- **All timing through `System.TimeProvider`** so tests can use
  `FakeTimeProvider`.
- **English code and comments.** Signal-only comments (contract, invariant,
  non-obvious why) — never narration.
- **Verify APIs before using them.** Reflection-probe the installed package or
  read the §0 blocks in `.pi/specs/*`. Six separate invented signatures cost
  hours in phase 0; do not repeat it.
- **Respect the degrade contract.** A missing device, model or GPU feature is a
  fallback, never a crash.
