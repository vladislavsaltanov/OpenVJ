# OpenVJ — Agent Instructions

Real-time VJ engine: GPU frame pipeline for live video effects, hardware encode,
virtual-camera output, MIDI control. **Authoritative design doc:
[`docs/spec-v2.2.md`](docs/spec-v2.2.md)** (OpenVJ v2.2 technical spec, 18
sections). If this file and the spec conflict, the spec wins — fix this file.

Repo state: **Windows MVP on `feat/phase1-mvp`** — scene DAG engine with the
modular control graph, 26-effect catalog, canvas, A/B decks with crossfader,
MIDI/audio modulation, `scene/3` presets, H.264 record with an AAC audio track,
offline render and a second monitor output.
macOS, Android and the vcam COM proxy are not implemented. The current gap list
and verified defects live in [`docs/project-audit-2026-11-29.md`](docs/project-audit-2026-11-29.md);
the spec does not yet describe the modular control graph or the Windows D3D12
render stack below.

## Stack

- Runtime: .NET 10 (LTS). Domain modules target pure `net10.0`; desktop hosts
  `net10.0-macos` / `net10.0-windows`; VCam COM proxy is NativeAOT.
- UI: Avalonia 12 (XAML + MVVM, Skia composition over Metal/D3D11).
- GPU render (Windows, implemented): SkiaSharp 4.157 + SkSL (`SKRuntimeEffect`)
  behind the `IRenderBackend` facade; `GRContext` runs on the swapchain's D3D12
  device, capture/encode reach it through a D3D11on12 bridge. macOS Metal
  backend is not implemented.
- Inference: ONNX Runtime 1.24.x, currently `Microsoft.ML.OnnxRuntime.DirectML`
  on Windows (CPU EP fallback); EP chosen by first-run runtime benchmark
  (spec §8.3), never hardcoded. CoreML/XNNPACK packages are platform-specific
  and not wired yet (audit §4.4).
- Capture/encode/audio: OS APIs only — AVFoundation, Media Foundation via
  CsWin32, VideoToolbox, Core Audio Process Taps, WASAPI. SIMD FFT via
  `System.Numerics.Tensors`.
- MIDI: CoreMIDI (mac) / Windows MIDI Services (MIDI 2.0 UMP) + WinMM fallback,
  unified behind `IMidiAdapter` (spec §12.5). Only WinMM is implemented.
- LAN: binary WebSocket frames with `drop-to-next-IDR` policy, SPAKE2/PIN
  pairing. Android companion: Kotlin + CameraX + MediaCodec, minSdk 28.

## Directory Map (Core vs Shell)

- **Functional core** (`net10.0`, no UI/Skia/platform deps, headless-testable):
  - `src/OpenVJ.Core/` — scene and control-node DAGs, nodes, parameters,
    topological scheduler, presets.
  - `src/OpenVJ.Plugin.Contract/` — public plugin SDK (ABI quarantine, invariant 1).
  - `src/OpenVJ.Effects/` — MVP effect catalog (SkSL strings + IEffect wrappers).
  - `src/OpenVJ.Inference/` — ONNX wrapper, pre/post-processing, EP benchmark.
  - `src/OpenVJ.Audio/` — SIMD FFT, bands, envelopes, beat detection.
  - `src/OpenVJ.Control/` — command router, scene banks, zero-alloc control
    graph evaluator, modulation, TransportClock, controller profiles.
- **Imperative shell**:
  - `src/OpenVJ.Platform.Contract/` — platform seam interfaces (render host/backend,
    capture rig, encoder, audio, MIDI, rig, display state).
  - `src/OpenVJ.Desktop/` — Avalonia UI shell (`net10.0` library, no platform
    packages); receives an `IPlatformRigFactory`.
  - `src/OpenVJ.Host.Win/` — the Windows executable (Program, app manifest, Win32
    display-state hooks).
  - `src/OpenVJ.Platform.Mac/`, `src/OpenVJ.Platform.Win/` — OS adapters
    (renderer, capture, encode, MIDI, vcam plumbing).
  - `src/OpenVJ.VCam.Win/` — NativeAOT COM proxy for Frame Server (no CLR in
    svchost; HKLM registration + ACL `RX` for ALL APPLICATION PACKAGES).
  - `android/OpenVJSource/` — Kotlin companion APK.
- `tests/` — `OpenVJ.Tests` (`net10.0` core: architectural, unit with FakeTimeProvider)
  and `OpenVJ.Tests.Windows` (Media Foundation, Vortice, golden-frame tests).

## Verification Commands (file/project-scoped only)

Active once `OpenVJ.sln` exists (Phase 0 scaffolding):

- Build one project: `dotnet build src/OpenVJ.Core`
- Build solution: `dotnet build OpenVJ.sln`
- All tests: `dotnet test`
- Single test: `dotnet test tests/<TestProject> --filter "FullyQualifiedName~<Name>"`
- Run app: `dotnet run --project src/OpenVJ.Host.Win`
- NativeAOT vcam: `dotnet publish src/OpenVJ.VCam.Win -c Release`

## Invariants (spec-backed, non-negotiable)

1. **ABI quarantine.** `OpenVJ.Core` and `OpenVJ.Plugin.Contract` never
   reference Avalonia, SkiaSharp, or platform packages — enforced by the
   automatic architectural test in CI. Plugin-facing contracts expose no
   SkiaSharp types: opaque `GpuTextureRef` + `SlotId` only.
2. **Zero-copy.** Frames live on GPU from capture to sink; any CPU pixel copy
   of a frame is an architecture bug (spec §2.3.1).
3. **Single GPU owner.** `GraphPipeline` owns the GPU device; explicit
   inter-context sync: mac `MTLSharedEvent` + texture ring; win
   `ID3D10Multithread.SetMultithreaded(true)`, shared textures with
   `IDXGIKeyedMutex` (spec §5.2).
4. **UI never touches frames.** UI reads metrics, sends commands. Control path:
   MIDI callback → lock-free queue → applied at frame boundary, never through
   the UI thread (spec §2.3.5).
5. **SkiaSharp alloc trap** (mono/SkiaSharp#3859): `SKRuntimeEffectUniforms.ToData()`
   / `Children.ToArray()` allocate per `ToShader()` call. Cache compiled effects
   and uniform blobs; update only changed fields (spec §15.3).
6. **CoreML FP16.** CoreML EP silently converts models to FP16 — mask-quality
   validation on reference frames is a mandatory integration step; disable FP16
   via EP option on artifacts (spec §4.1).
7. **Frame budgets are Phase-0 DoD** (spec §3.2): M5 1080p60 ≈ 8–12 ms/frame;
   UHD 620 720p30 ≈ 20–28 ms. On minimum hardware the graph renders at half
   res or auto-degradation triggers (spec §15.2). Crossfader at extreme →
   inactive deck `Sleep`, no render cost.
8. **Degrade, never fail.** Weak GPU → lower graph resolution/inference rate;
   no GPU inference → CPU/XNNPACK; no vcam → record + preview still work
   (spec §2.3.2).
9. **Everything versioned.** Presets/scenes are JSON with schema + version;
   plugin ABI versioned; models declarative (spec §2.3.4). All timing goes
   through `System.TimeProvider` so tests use FakeTimeProvider.
10. **Win11-only vcam** (`MFCreateVirtualCamera`); Win10 = capture/effects/
    record only, vcam fallback is Phase 3 (spec §3.1).

## State & Delegation

- Task tracker: `.pi/active-task.md` (git-excluded, this repo). `TASK_STATE.md`
  is local-only and ignored by git.
- Incremental commits: commit each verified step or logical slice cleanly onto
  the current branch (`git push` only on explicit user confirmation).
- Subagent profiles (global, `~/.pi/agent/agents/`): `coder`
  (deepseek-v4.1-flash), `architect` (muse-spark-1.3-contributor, spec
  writer), `reviewer` (muse-spark-1.3-contributor, read-only), `scout`
  (glm-5.3, read-only recon).
