# Platform Seams Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Remove Windows concrete types from the shared engine and desktop shell behind platform seams, so a macOS host can implement the same interfaces without copying `ViewportSession`/`RenderLoop`.

**Architecture:** A new `OpenVJ.Platform.Contract` (net10.0) defines the render-host, engine-backend, capture-rig, video-encoder, audio-capture, MIDI-adapter and platform-rig interfaces. The Windows implementations move into `OpenVJ.Platform.Win`; `OpenVJ.Desktop` becomes a net10.0 library that receives an `IPlatformRig`; a new `OpenVJ.Host.Win` executable owns the app manifest, `Program.Main` and the Win32 display-state hooks.

**Tech Stack:** .NET 10, Avalonia 12.0.5, SkiaSharp 4.157 + SkiaSharp.Direct3D.Vortice, Vortice 3.8.3, Media Foundation/WASAPI/WinMM via `OpenVJ.Platform.Win`.

**Spec:** `docs/project-audit-2026-11-29.md` §4.1–§4.5; `.pi/handoff-2026-11-29-audit-plan.md` item 2.

**Progress (2026-11-30):** all seven tasks are implemented, verified and committed — `b541472` (contract + render
seams), `788121a` (renderer → Platform.Win), `3ee33b5` (capture rig), `6eb67e3` (video encoder seam),
`6470ee7` (audio + MIDI seams), `dac4e15` (platform rig + host split), `98a3c4c` (test split + CI). Deviations
from the original text and the verification evidence are recorded per task and in the **Execution log** at the
end; trust this file plus `.pi/handoff-2026-11-29-audit-plan.md` over any older snapshot. Each finished task keeps
its text for the record.

## Global Constraints

- ABI quarantine (spec §5.3, invariant 1): `OpenVJ.Core`, `OpenVJ.Plugin.Contract`, `OpenVJ.Platform.Contract`, `OpenVJ.Effects`, `OpenVJ.Control`, `OpenVJ.Audio`, `OpenVJ.Inference` must not reference SkiaSharp or Avalonia. `Platform.Contract` additionally must not reference Vortice or Windows SDK packages.
- Zero-copy and single-GPU-owner invariants (spec §2.3.1, §5.2) must not change. Recording stays GPU-first with the CPU readback fallback intact.
- UI never touches frames (spec §2.3.5): the only cross-thread path remains commands in, metrics out.
- Degrade, never fail (spec §2.3.2): missing camera, mask, audio endpoint, MIDI device or hardware encoder must keep the app running.
- No behavior change in tasks 1–7 except the file moves; every task must leave `dotnet build OpenVJ.sln` and `dotnet test` green.
- Windows MVP stays `net10.0-windows`; the shared Desktop library becomes `net10.0`. macOS/Metal, Android, vcam and monitor/audio output are out of scope.
- Commits are incremental, one per task; push only on explicit user confirmation.

## Review Focus

- **Recording regression:** the hardware/CPU encoder split must keep 5 s → 5 s, all frames written, ~12 Mbps, `finalize=ok`. Pinned by the P1-04 live smoke and `HardwareEncodeIntegrationTests`.
- **Resize and occlusion:** after `RenderLoop` stops naming `D3D12Swapchain`, resize, minimized/locked/display-off suspension and occlusion probing still work. Pinned by `RenderSuspensionTests` and a live resize/close run.
- **File import and offline render:** after capture moves behind `ICaptureRig`, `OPENVJ_OPEN_FILE` and `OPENVJ_RENDER_FILE` still produce the same frame counts. Pinned by the existing harness and the file-source tests.
- **Degraded devices:** no camera, no MIDI controller, no audio endpoint must not throw during construction or teardown. Pinned by the no-device live smoke.
- **App packaging:** the `app.manifest` (requiredOS) moves to `OpenVJ.Host.Win`; without it the Avalonia Win32 window fails to start. Pinned by launching the host.
- **Test-split false confidence:** core tests must not silently reference `OpenVJ.Platform.Win`/`OpenVJ.Inference`; a core-test run on Linux/macOS is the check. Pinned by the architecture reference test and the CI core job.

---

### Task 1: Platform contract + render seams — DONE (`b541472`)

**Result:** `OpenVJ.Platform.Contract` (`net10.0`) with `IRenderHost`, `IEngineRenderBackend : IRenderBackend`
and `DeckSlot`, referenced by Desktop, Platform.Win and the test project; `D3D12Swapchain : IRenderHost`;
`SkiaRenderBackend : IEngineRenderBackend` with history methods taking `DeckSlot` (the backend maps to
`Deck`); `RenderLoop`, `SceneRenderer`, `StressChain` and `RenderFrameContext` name only the interfaces.
Gates: build 12 projects / 0 errors, 554/554 tests (552 + the two new guards), live smoke 144 fps / 6.9 ms /
576 B/frame. All steps below are complete; they stay verbatim as the record.

**Files:**
- Create: `src/OpenVJ.Platform.Contract/OpenVJ.Platform.Contract.csproj`
- Create: `src/OpenVJ.Platform.Contract/IRenderHost.cs`
- Create: `src/OpenVJ.Platform.Contract/IEngineRenderBackend.cs`
- Create: `src/OpenVJ.Platform.Contract/DeckSlot.cs`
- Modify: `src/OpenVJ.Desktop/Rendering/D3D12Swapchain.cs` (implement `IRenderHost`)
- Modify: `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs` (implement `IEngineRenderBackend`; map `Deck` → `DeckSlot`)
- Modify: `src/OpenVJ.Desktop/Rendering/RenderLoop.cs:46,128-137` (fields/constructor to `IRenderHost`, `IEngineRenderBackend`; `_swapchain` → `_host`)
- Modify: `src/OpenVJ.Desktop/Rendering/SceneRenderer.cs:52,61` and `StressChain.cs:19,27` (interface types)
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:70-71,128` (pass interfaces; keep concrete types for now)
- Modify: `OpenVJ.sln`, `tests/OpenVJ.Tests/ArchitectureTests.cs`, `tests/OpenVJ.Tests/OpenVJ.Tests.csproj` (direct `Platform.Contract` reference for `typeof(IRenderHost).Assembly`)

**Interfaces:**
- Consumes: `OpenVJ.Plugin.Contract` (`GpuTextureRef`, `TexturePixelFormat`, `BlendMode`, `ICompiledShader`, `IRenderBackend`, `IRenderContext`, `OutputTargets`).
- Produces:

```csharp
// IRenderHost.cs
public interface IRenderHost
{
    int Width { get; }
    int Height { get; }
    bool IsOccluded { get; }
    bool CheckOccluded();
    void Resize(int width, int height);
}

// DeckSlot.cs — platform-neutral history slot; SkiaRenderBackend maps it to Control.Banks.Deck.
public enum DeckSlot { A, B }

// IEngineRenderBackend.cs
public interface IEngineRenderBackend : IRenderBackend
{
    GpuTextureRef MaskTexture { get; }
    GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format);
    void Submit();
    void PurgeUnlockedResources();
    void InvalidateBackBuffers();
    GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format);
    GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format);
    void ReleaseExternalTexture(GpuTextureRef texture);
    void SetCurrentInput(GpuTextureRef frame);
    void CommitHistory(DeckSlot deck, GpuTextureRef frame);
    GpuTextureRef HistoryFrame(DeckSlot deck, int framesAgo);
    void ResetHistory();
    void ReleaseHistory(DeckSlot deck);
    void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock);
    void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend);
    void Clear(GpuTextureRef target);
    void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity, bool swapInputs);
    void UploadMask(ReadOnlySpan<byte> r8, int size);
    void ApplyMask(GpuTextureRef destination, GpuTextureRef mask);
    void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size);
    void DebugCaptureRgba(GpuTextureRef source, Span<byte> rgba, int size);
    void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);
    void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);
    void BlitExternal(GpuTextureRef source, GpuTextureRef destination);
}
```

- [ ] **Step 1: Create the contract project and reference it**

Add `src/OpenVJ.Platform.Contract/OpenVJ.Platform.Contract.csproj` (`net10.0`, nullable/implicit usings from `Directory.Build.props`), with project references to `OpenVJ.Plugin.Contract`, `OpenVJ.Core` (`IVideoSource`, `IMaskSource`) and `OpenVJ.Audio` (`SpectrumAnalyzer`), and add it to `OpenVJ.sln` (`dotnet sln OpenVJ.sln add`). Add the reference to `OpenVJ.Desktop.csproj` and `Platform.Win.csproj`, and to the test project.

- [ ] **Step 2: Add the three contract files**

Use the exact interfaces in the **Produces** block. No implementations in this project.

- [ ] **Step 3: Make `D3D12Swapchain` implement `IRenderHost`**

Add `: IRenderHost` and `using OpenVJ.Platform.Contract;`. All required members already exist.

- [ ] **Step 4: Make `SkiaRenderBackend` implement `IEngineRenderBackend`**

Add `: IEngineRenderBackend`. Change `CommitHistory(Deck deck, …)`, `HistoryFrame(Deck deck, …)`, `ReleaseHistory(Deck deck)` to take `DeckSlot`; map with `deck == DeckSlot.A ? Deck.A : Deck.B` at the history lookup. Make `PurgeUnlockedResources` and `InvalidateBackBuffers` public. Keep every other signature unchanged.

- [ ] **Step 5: Retype the engine consumers**

`RenderLoop`: change field/constructor to `IRenderHost _host` and `IEngineRenderBackend _backend`; replace `_swapchain.Width/Height/IsOccluded/CheckOccluded/Resize` with `_host.*`. `SceneRenderer` and `StressChain`: constructor parameters become `IEngineRenderBackend`. At every `CommitHistory`/`HistoryFrame`/`ReleaseHistory` call site map the control-layer `Deck` with `deck == Deck.A ? DeckSlot.A : DeckSlot.B`. `ViewportSession` keeps constructing `D3D12Swapchain`/`SkiaRenderBackend` and passes them (they satisfy the interfaces).

- [ ] **Step 6: Add the architecture guard**

In `ArchitectureTests.cs` add `PlatformContract_ReferencesNeitherSkiaSharpNorAvalonia` using `AssertQuarantined(typeof(IRenderHost).Assembly)`. Add `PlatformContract_ReferencesNoPlatformPackages` asserting no referenced assembly starts with `Vortice`, `Microsoft.Windows.CsWin32`, or `Windows.Win32`.

- [ ] **Step 7: Verify**

Run: `dotnet build OpenVJ.sln --nologo`
Expected: 0 errors.

Run: `dotnet test tests/OpenVJ.Tests --no-build --nologo`
Expected: all pass (currently 552).

Run: `OPENVJ_METRICS_STDOUT=1` app smoke for 10 s; expect the HUD/metrics line and no exception.

- [ ] **Step 8: Commit**

```bash
git add src/OpenVJ.Platform.Contract OpenVJ.sln src/OpenVJ.Desktop tests/OpenVJ.Tests/ArchitectureTests.cs
git commit -m "refactor(platform): add render host/backend seams"
```

---

### Task 2: Move the renderer into Platform.Win — DONE (`788121a`)

**Result, with deviations from the text below:**
- **Five files moved, not two.** `CompiledSkShader.cs`, `HistoryRing.cs` and `RenderFrameContext.cs` are
  constructed/owned by `SkiaRenderBackend` (`BeginFrame` creates the frame context; the shader/history helpers
  are its implementation), so Platform.Win cannot compile without them in-assembly. All five live in
  `src/OpenVJ.Platform.Win/Rendering/`, namespace `OpenVJ.Platform.Win.Rendering`; the two renderer classes are
  `public sealed`, the three helpers stay `internal` (tests see them through the existing InternalsVisibleTo).
- **Platform.Win gained an `OpenVJ.Control` reference.** `RenderFrameContext` implements `IDeckHistoryPort` and
  the backend maps `DeckSlot → Deck`; this is a normal platform → functional-core edge, no cycle.
- **Desktop is source-clean of Skia/Vortice:** packages removed, `ViewportSession` uses `out var` for the
  encoder target, `grep -rn "using Vortice" src/OpenVJ.Desktop` is empty.
- **The original guard is not achievable in this task.** The record path calls
  `H264HardwareEncoder.TryAcquireTarget(out …, out ID3D11Texture2D)`; the call-site MemberRef emits a
  `Vortice.Direct3D11` AssemblyRef even through `out var`. `Desktop_ReferencesNoRendererPackages` therefore
  forbids `SkiaSharp*` and every `Vortice*` **except** `Vortice.Direct3D11`, with the Task-4 exception documented
  in the test. Task 4 must tighten it to all Vortice after the record path moves.

Gates: build 0 errors, 555/555 tests, live smoke 144 fps / 6.9 ms / 576 B/frame, window resize
1166×758 → 766×558 keeps rendering (probe showed the new `out (WxH)`). All steps below are complete.

**Files:**
- Move: `src/OpenVJ.Desktop/Rendering/D3D12Swapchain.cs` → `src/OpenVJ.Platform.Win/Rendering/D3D12Swapchain.cs`
- Move: `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs` → `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs`
- Modify: `src/OpenVJ.Platform.Win/OpenVJ.Platform.Win.csproj` (add SkiaSharp 4.157.0, SkiaSharp.Direct3D.Vortice 4.157.0)
- Modify: `src/OpenVJ.Desktop/OpenVJ.Desktop.csproj` (remove SkiaSharp, SkiaSharp.Direct3D.Vortice, Vortice.Direct3D12)
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (`using OpenVJ.Platform.Win.Rendering;`)
- Modify: any `using OpenVJ.Desktop.Rendering` in tests for the moved types

**Interfaces:**
- Consumes: Task 1's `IRenderHost`/`IEngineRenderBackend`.
- Produces: public `OpenVJ.Platform.Win.Rendering.D3D12Swapchain`, `SkiaRenderBackend`; `OpenVJ.Desktop` no longer references Vortice or the Skia Direct3D package.

- [ ] **Step 1: Move the two files with `git mv`**

Change their namespace to `OpenVJ.Platform.Win.Rendering`; change `internal sealed class` to `public sealed class` on both (ViewportSession is in another assembly now).

- [ ] **Step 2: Move package references**

`Platform.Win.csproj` gets the two SkiaSharp packages; `Desktop.csproj` drops them and `Vortice.Direct3D12` (verify no other Desktop file uses Vortice: `grep -rn "using Vortice" src/OpenVJ.Desktop` must be empty).

- [ ] **Step 3: Fix call sites**

`ViewportSession` adds the new namespace; engine types already use the interfaces. `SkiaRenderBackend`'s `D3D12Swapchain.BufferCount`/`BackBufferFormat` remain in the same assembly. Add `[assembly: InternalsVisibleTo("OpenVJ.Tests")]` stays (Platform.Win already has it); the moved backend's internal members used by `PresentFitTests`/`MaskScaleTests` are now `internal` in Platform.Win, which is already visible to `OpenVJ.Tests`.

- [ ] **Step 4: Architecture guard for the shell**

Add `Desktop_ReferencesNeitherVorticeNorSkiaDirect3D` to `ArchitectureTests.cs`: load `OpenVJ.Desktop`, assert no referenced assembly name starts with `Vortice` or equals `SkiaSharp.Direct3D.Vortice`.

- [ ] **Step 5: Verify**

`dotnet build OpenVJ.sln`; `dotnet test tests/OpenVJ.Tests`; live metrics smoke. Then start the app and resize the window; the preview must keep rendering (no 1×1/stretch regression).

- [ ] **Step 6: Commit**

```bash
git add src/OpenVJ.Desktop src/OpenVJ.Platform.Win tests/OpenVJ.Tests/ArchitectureTests.cs
git commit -m "refactor(platform): move the D3D12/Skia renderer behind the Windows platform"
```

---

### Task 3: Capture rig seam — DONE (`3ee33b5`)

**Result, with deviations from the text below:**
- `WindowsCaptureRig` owns the default 11on12 bridge, the camera → synthetic live source and the per-geometry
  file bridges. It exposes `public D3D11On12Bridge Bridge` **temporarily**: the record path in `ViewportSession`
  still calls `CreateEncoderSurface` / `CopyEncoderSurfaceToShared` / `ReadbackEncoderSurface`. Task 4 deletes
  the property and the `ViewportSession._bridge` field.
- `CreateFileSource` returns `IVideoSource`; `ViewportSession` casts it to `MfVideoFileSource` for the existing
  pause/seek controls (`IsFilePaused`, `ToggleFilePause`, `SeekFile`, `RestartFile`). Task 6 decides their
  platform-neutral shape — do not leave the cast in the shared library.
- The headless test calls `WindowsCaptureRig.ProbeFileSize` (internal static), because constructing the rig
  needs a GPU; `TryProbeFileSize` delegates to it and the probe catches everything (a broken file is a boolean,
  not an import abort).
- Teardown: `rig.DisposeAsync()` disposes the source and bridges in one call before the Skia backend. Safe
  because the render loop already released every plane wrap; the old literal order (backend before bridges) no
  longer applies.

Gates: build 0 errors, 556/556 tests; live default 144 fps / 6.9 ms; import
`[file] testclip.mp4 seen=3 noTexture=3 copied=3 failure=none`; offline render A/B against the pre-change tree
identical: `frames=239 written=0 failed=0 sinks=240 error=none`. All steps below are complete.

**Files:**
- Create: `src/OpenVJ.Platform.Contract/ICaptureRig.cs`
- Create: `src/OpenVJ.Platform.Win/Capture/WindowsCaptureRig.cs`
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:34-36,52,70-77,522-660,736-763` (bridge/source/file-bridge ownership)
- Modify: `src/OpenVJ.Platform.Win/Capture/MfCameraSource.cs`, `SyntheticNv12Source.cs`, `Decode/MfVideoFileSource.cs` only if a constructor visibility changes.

**Interfaces:**
- Consumes: `IVideoSource`, `SourceSettings`, `VideoFrame`, `D3D11On12Bridge`, `MfCameraSource`, `SyntheticNv12Source`, `MfVideoFileSource`.
- Produces:

```csharp
public interface ICaptureRig : IAsyncDisposable
{
    IVideoSource Source { get; }
    nint VideoDevicePointer { get; }   // 11on12 device; used by the encoder until Task 4
    nint VideoContextPointer { get; }  // 11on12 immediate context
    IVideoSource CreateFileSource(string path, bool offline, bool startPaused);
    void ReleaseFileSource(IVideoSource source);
    bool TryProbeFileSize(string path, out int width, out int height);
}
```

- [ ] **Step 1: Define the interface and the Windows implementation**

`WindowsCaptureRig` owns the default `D3D11On12Bridge`, the live source (camera → synthetic degrade, with the same `RunDetached` MTA behavior), a `Dictionary<(int,int), D3D11On12Bridge>` for file sources, and `MfVideoFileSource` creation/decode-bridge selection. `CreateFileSource` picks the bridge by `TryProbeFileSize` (falling back to the default bridge size), exactly like `ViewportSession.EnsureFileBridge`.

- [ ] **Step 2: Retype `ViewportSession`**

Replace `_bridge`, `_source`, `_fileBridges`, `StartSource`, `EnsureFileBridge`, and the direct `MfVideoFileSource` construction with `ICaptureRig`. `OpenFile`/`CloseFile`/`RenderFileAsync` call the rig. The mask source stays in Desktop until Task 6.

- [ ] **Step 3: Add a headless test**

`tests/OpenVJ.Tests/Capture/CaptureRigProbeTests.cs`: `TryProbeFileSize("does-not-exist.mp4", out _, out _)` returns false without throwing. (Hardware-free; the full media path stays in the live harness.)

- [ ] **Step 4: Verify**

Build/test; then live smokes:
- default synthetic source: `OPENVJ_METRICS_STDOUT=1` for 10 s;
- file import: `OPENVJ_OPEN_FILE=<clip> OPENVJ_NO_MIDI=1`;
- offline render: `OPENVJ_RENDER_FILE=<clip>`; compare printed frame count/duration with the pre-refactor run.

- [ ] **Step 5: Commit**

```bash
git add src/OpenVJ.Platform.Contract src/OpenVJ.Platform.Win src/OpenVJ.Desktop tests/OpenVJ.Tests
git commit -m "refactor(platform): move capture sources behind a capture rig"
```

---

### Task 4: Video encoder seam — DONE (`6eb67e3`)

**Result, with deviations from the text below:**
- `IVideoEncoder` matches the plan's Produces block unchanged. `WindowsVideoEncoder` (Platform.Win/Encode) owns one
  take: the encoder surface, the hardware MFT with the shared-texture copy, the pinned-readback CPU fallback, and a
  counter snapshot taken across `Stop` so the summary stays readable afterwards.
- `ICaptureRig.CreateVideoEncoder(IEngineRenderBackend)` is added; the temporary `Bridge` property and the two
  pointer members (`VideoDevicePointer`, `VideoContextPointer`) are gone. The plan allowed dropping the pointers at
  Task 6; they were dropped here because the encoder seam ends their only use and Platform.Contract should not carry
  a dead Windows handoff into Task 6 (the rig keeps the bridge and adapter internally for this factory and the file
  bridges).
- `ViewportSession` keeps only the geometry/fps validation, the timestamp choice (wall clock live, frame index
  offline), the offline arm gate, `_sinkCalls`, `_recordGate` and the summary; `_encoder` is the only record field.
- `RenderFileAsync` reads the active encoder's counters for both paths, so a hardware take reports `written=N`
  instead of 0 (the known reporting gap named in the preconditions).
- `Encode` returns early when no take is open: a sink call already in flight when `Stop` releases the surface no
  longer blits into a released target. The gate already made that race small; this closes it.
- One review fix before the commit: `Stop` restores the pre-seam failure priority (`FinalizeFailure ?? FirstFailure`
  read after `hardware.Stop()`), so a take with both a frame failure and a finalize failure reports the finalize
  error in the status bar, as before the move.
- `Desktop_ReferencesNoRendererPackages` now forbids every `Vortice*` package; the `Vortice.Direct3D11` exception is
  gone. The tightened guard failed with `Collection: ["Vortice.Direct3D11"]` before the move (the RED step) and
  passes after.

Gates: build 12 projects / 0 errors; **556/556 tests**; `HardwareEncodeIntegrationTests` 1/1 with
`OPENVJ_HW_ENCODE_TEST=1`; live 5 s record `via hardware H.264 MFT #1`, pulled=419 written=418 failed=0
`finalize=ok`, MP4 5.004 s / 10.7 Mbps; offline render `.pi/media/testclip.mp4`
`frames=239 written=239 failed=0 sinks=240 error=none` (frame and sink counts identical to the pre-change baseline;
the old `written=0` was the fixed reporting bug); default smoke 144 fps / 6.93 ms / 576 B/frame.

Follow-up performance fix (`2ce6c54`, 2026-11-30): a user report that recording drops below 144 fps was confirmed
by profiling — the hardware MFT blocked ~5.6 ms per frame inside `ProcessOutput` on the render thread. `Submit` now
only releases the keyed mutex and enqueues the slot; an ordered MTA submit worker drives the video-processor blit,
`ProcessInput` and `DrainOutput`. Recording holds 144 fps / 6.9 ms, the offline render and the hardware integration
test are unchanged.

Note, not a seam change: the hardware offline path still drops coded frames under load — this run's MP4 holds 197
packets for 239 rendered frames, and the two pre-change runs tonight produced 210/211. That is the open P1-04
frame-budget follow-up, not behavior this task moved. All steps below are complete.

**Files:**
- Create: `src/OpenVJ.Platform.Contract/IVideoEncoder.cs`
- Create: `src/OpenVJ.Platform.Win/Encode/WindowsVideoEncoder.cs`
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:44-56,308-500` (remove writer/encoder fields and record internals)
- Modify: `src/OpenVJ.Desktop/Rendering/H264SequenceHeaderTests` only if visibility changes (none expected)

**Interfaces:**
- Consumes: `D3D11On12Bridge`, `IEngineRenderBackend`, `MfH264SinkWriter`, `H264HardwareEncoder`, `GpuTextureRef`.
- Produces:

```csharp
public interface IVideoEncoder : IDisposable
{
    bool IsRecording { get; }
    long FramesWritten { get; }
    long FramesDropped { get; }
    long WriteFailures { get; }
    string? FirstFailure { get; }
    string? FinalizeFailure { get; }
    string? EncoderName { get; }
    string? CodecConfiguration { get; }
    void Start(string path, int width, int height, int fps);
    void Encode(GpuTextureRef composite, long timestampHns);
    void Stop();
}

// ICaptureRig gains this member in Task 4 and loses it in Task 6:
// IVideoEncoder CreateVideoEncoder(IEngineRenderBackend backend);
```

**Preconditions and facts from Tasks 1–3 (read before starting):**
- `WindowsCaptureRig.Bridge` and `ViewportSession._bridge` exist only for this task: after it, delete both the
  property and the field. `WindowsVideoEncoder` lives in Platform.Win, so its constructor takes the concrete
  `D3D11On12Bridge` from the rig; `ICaptureRig.CreateVideoEncoder(IEngineRenderBackend)` supplies it.
- Tighten `Desktop_ReferencesNoRendererPackages` to forbid `SkiaSharp*` and **every** `Vortice*`; the
  `Vortice.Direct3D11` exception exists only because of the `TryAcquireTarget` call removed here.
- Known reporting gap to fix in this task: `RenderFileAsync` prints `written` from `_writer` only, so a hardware
  take reports `written=0` while `sinks` is correct. Read the active encoder through
  `IVideoEncoder.FramesWritten` / `WriteFailures` / `FinalizeFailure` for both paths.
- Offline baseline on `.pi/media/testclip.mp4` (pre-change tree): `frames=239, sinks=240, failed=0, error=none`.
  The extra sink call is the frame armed before the offline pass takes over; keep it or gate it deliberately.
- `ICaptureRig.VideoContextPointer` is currently unused; consume it here if the encoder needs the immediate
  context, otherwise drop it when the interface moves to `IPlatformRig` in Task 6.

- [ ] **Step 1: Move the record path into `WindowsVideoEncoder`**

Its constructor takes the concrete `D3D11On12Bridge` and `IEngineRenderBackend` plus the adapter pointer. `Start` creates the bridge encoder surface, the backend drawable target, then tries `H264HardwareEncoder.TryCreate` and falls back to `MfH264SinkWriter` + the pinned CPU buffer. `Encode` runs the second backend blit/submit, then the hardware shared-texture path or the readback+`WriteFrame` path. `Stop` finalizes and summarizes. Keep the `_recordGate` discipline at the caller.

- [ ] **Step 2: Retype `ViewportSession`**

Add `IVideoEncoder? _encoder` via `ICaptureRig.CreateVideoEncoder(IEngineRenderBackend backend)` (add that method to `ICaptureRig` in this task; Task 6 moves it to `IPlatformRig`). `StartRecording` keeps only path/geometry/validation and `_loop.StartRecording((frame, index) => { … timestamp …; _encoder.Encode(frame, timestamp); })`. `StopRecording` calls `_encoder.Stop()` and builds the summary. Remove `_writer`, `_hardwareEncoder`, `_encoderSurface`, `_encoderTexture`, `_cpuFrame*`, `_sinkCalls` if unused.

- [ ] **Step 3: Verify**

Build/test; then:
```powershell
$env:OPENVJ_HW_ENCODE_TEST = "1"
dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~HardwareEncodeIntegrationTests"
$env:OPENVJ_RECORD_SECONDS = "5"; $env:OPENVJ_NO_MIDI = "1"
dotnet run --project src/OpenVJ.Desktop
```
Expect `[record] started … via hardware H.264 MFT #N`, written ≈ pulled, `finalize=ok`, ~5 s MP4, ~11–13 Mbps. Then run an offline render (`OPENVJ_RENDER_FILE`) and confirm the same frame count as before.

- [ ] **Step 4: Commit**

```bash
git add src/OpenVJ.Platform.Contract src/OpenVJ.Platform.Win src/OpenVJ.Desktop tests/OpenVJ.Tests
git commit -m "refactor(platform): move the record path behind a video encoder seam"
```

---

### Task 5: Audio capture and MIDI adapter seams — DONE (`6470ee7`)

**Result, with deviations from the text below:**
- `IAudioCapture` / `IMidiAdapter` match the plan's Produces block. `WindowsAudioCapture` wraps one
  `WasapiLoopbackSource`; `WinMmMidiAdapter` wraps one `WinMmMidiSource`; both keep the pre-change degrade behavior
  (log once, leave `IsRunning` false, never throw out of the session).
- `ICaptureRig` gained `CreateAudioCapture(SpectrumAnalyzer)` / `CreateMidiAdapter()` (Task 6 moves them to
  `IPlatformRig`). `ViewportSession` still owns the `OPENVJ_NO_MIDI` switch and the `MidiModulationInput`, and now
  passes `_midi?.Input` to the loop.
- Diagnostics are truthful now: both status lines read the seam's `IsRunning` instead of "object is non-null". A
  machine with no render endpoint now shows "Недоступен (нет loopback)" and a machine with no controller shows
  "Не подключен"; previously both claimed to be active because the underlying sources degrade without throwing. The
  running-device text is unchanged: `WinMM открыт (N привязок)` / `WASAPI loopback активен`.
- Review pass (three lenses plus refuters): five findings, all refuted as parity-preserving; the only change it
  produced is the `IMidiAdapter.Input` doc wording (a silent input is kept on no device, matching the pre-change
  path) and `Describe()` now mirrors `IsRunning`.

Gates: build 0 errors; **556/556 tests**; default run (MIDI adapter created, `aud` band alive) and
`OPENVJ_NO_MIDI=1` run clean at 144 fps; 3 s record 264 pulled / 263 written / `finalize=ok`, MP4 3.014 s.

**Files:**
- Create: `src/OpenVJ.Platform.Contract/IAudioCapture.cs`
- Create: `src/OpenVJ.Platform.Contract/IMidiAdapter.cs`
- Create: `src/OpenVJ.Platform.Win/Audio/WindowsAudioCapture.cs`
- Create: `src/OpenVJ.Platform.Win/Midi/WinMmMidiAdapter.cs`
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs:45,93-126,288-299` (diagnostics)
- Modify: `src/OpenVJ.Desktop/Rendering/SessionDiagnostics` call site

**Interfaces:**
- Produces:

```csharp
public interface IAudioCapture : IDisposable
{
    bool IsRunning { get; }
    void Start();
}

public interface IMidiAdapter : IDisposable
{
    IMidiIn? Input { get; }
    bool IsRunning { get; }
    string Describe();
}

// ICaptureRig gains these members in Task 5 and loses them in Task 6:
// IAudioCapture CreateAudioCapture(SpectrumAnalyzer analyzer);
// IMidiAdapter CreateMidiAdapter();
```

- [ ] **Step 1: Wrap the Windows implementations**

`WindowsAudioCapture` owns a `WasapiLoopbackSource` over the `SpectrumAnalyzer` passed to its constructor; `Start` catches and traces, leaving `IsRunning` false. `WinMmMidiAdapter` creates/starts a `WinMmMidiSource`, catches no-device, and exposes it as `Input`; `Describe` returns the same Russian status text the diagnostics use today (or a stable English equivalent; keep the string test-free).

- [ ] **Step 2: Retype `ViewportSession`**

Replace `WasapiLoopbackSource`/`WinMmMidiSource` with `IAudioCapture`/`IMidiAdapter` created by `ICaptureRig` (add `CreateAudioCapture(SpectrumAnalyzer)` and `CreateMidiAdapter()` there in this task; Task 6 moves them to `IPlatformRig`). Modulation composition and diagnostics use `midi.Input`/`midi.Describe()`.

- [ ] **Step 3: Verify**

Build/test. Live: default run (MIDI/audio may be absent) and `OPENVJ_NO_MIDI=1`; no exception, diagnostics show the fallback text, recording still works.

- [ ] **Step 4: Commit**

```bash
git add src/OpenVJ.Platform.Contract src/OpenVJ.Platform.Win src/OpenVJ.Desktop tests/OpenVJ.Tests
git commit -m "refactor(platform): add audio capture and MIDI adapter seams"
```

---

### Task 6: Platform rig + host split — DONE (`dac4e15`)

**Result, with deviations from the text below:**
- `IPlatformRig`, `IPlatformRigFactory` and `IDisplayStateMonitor` match the plan's Produces blocks.
  `IMediaPlayback` is the neutral file-playback seam the Task 3 note asked for; it carries `IsPaused`,
  `PositionSeconds`, `DurationSeconds`, `SetPaused` and `SeekSeconds`, so both `ViewportSession`'s file controls and
  `RenderLoop`'s metrics/paused-resize path name no Media Foundation type.
- `WindowsPlatformRig` (Platform.Win) builds the swapchain, the Skia backend and the capture rig over one 11on12
  bridge; its factories construct the video encoder (through the rig's internal bridge factory), the WASAPI
  capture, the WinMM input and the ORT mask source (moved from `ViewportSession`, same degrade-to-null logic).
  Teardown is capture → backend → host. `WindowsPlatformRigFactory` is what the host hands the shell.
- `ViewportSession(IPlatformRig, Action<FrameMetrics>)` keeps only shell policy; `_host`/`_backend`/`_capture` are
  interface views and the rig is disposed last. `ICaptureRig` lost `CreateVideoEncoder`/`CreateAudioCapture`/
  `CreateMidiAdapter` (moved to `IPlatformRig` per the plan); `WindowsCaptureRig.CreateVideoEncoder` is internal.
- `OpenVJ.Desktop` is a `net10.0` library: no `OpenVJ.Platform.Win`, no `OpenVJ.Inference`, no Skia/Vortice, no
  app manifest, no model content; it references `OpenVJ.Audio` directly. `Program.cs` is `OpenVJDesktop.Run`; `App`
  installs the static factory; `MainWindow(IPlatformRigFactory)` and `AttachDisplayMonitor` combine the monitor with
  `WindowState.Minimized`. The session-construction failure path disposes the rig it created.
- `OpenVJ.Host.Win` (`net10.0-windows`, `WinExe`) owns `Program` (the `Win32PlatformOptions` block verbatim),
  `app.manifest` (requiredOS verbatim, assemblyIdentity renamed) and the model `Content`;
  `WindowsDisplayStateMonitor` owns the WTS/power hooks and raises one `Changed` event. The host is the only
  executable.
- New guard `Desktop_ReferencesNoPlatformWinOrInference`.

Gates: build 13 projects / 0 errors / 0 warnings; **557/557 tests**; live through the host: window opens at
144 fps, two `MoveWindow` resizes keep 144 fps, `CloseMainWindow` exits 0; 3 s record 225 pulled / 224 written /
`finalize=ok`; import `copied=3 failure=none`; offline render `frames=239 written=239 sinks=240 error=none`; every
harness closed with exit 0. The mask still resolves (`mask DmlExecutionProvider`), so the moved model content is
found next to the host exe.

Review pass (four lenses plus refuters): three findings, all refuted as pre-existing or unreachable; no code change.

**Files:**
- Create: `src/OpenVJ.Platform.Contract/IPlatformRig.cs`
- Create: `src/OpenVJ.Platform.Contract/IPlatformRigFactory.cs`
- Create: `src/OpenVJ.Platform.Contract/IDisplayStateMonitor.cs`
- Create: `src/OpenVJ.Platform.Win/WindowsPlatformRig.cs`
- Create: `src/OpenVJ.Host.Win/OpenVJ.Host.Win.csproj`
- Create: `src/OpenVJ.Host.Win/Program.cs`
- Create: `src/OpenVJ.Host.Win/WindowsDisplayStateMonitor.cs`
- Move: `src/OpenVJ.Desktop/app.manifest` → `src/OpenVJ.Host.Win/app.manifest`
- Modify: `src/OpenVJ.Desktop/OpenVJ.Desktop.csproj` (`OutputType=Library`, `TargetFramework=net10.0`, remove `ApplicationManifest`, remove `Platform.Win`/`Inference` references, add the direct `OpenVJ.Audio` reference, move the model `Content` item to Host.Win)
- Modify: `src/OpenVJ.Desktop/Program.cs` → `OpenVJDesktop.Run(string[] args, AppBuilder builder, IPlatformRigFactory factory, Action<MainWindow>? windowCreated)`
- Modify: `src/OpenVJ.Desktop/App.axaml.cs` (create `new MainWindow(App.PlatformFactory)` and invoke `WindowCreated`)
- Modify: `src/OpenVJ.Desktop/MainWindow.axaml.cs` (remove Win32 DllImports/hooks; constructor takes the factory; `AttachDisplayMonitor(IDisplayStateMonitor)`)
- Modify: `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (constructor takes `IPlatformRig`; mask source from the rig)
- Modify: `OpenVJ.sln`, `AGENTS.md` run command, `.github/workflows/ci.yml` if it names the Desktop project

**Interfaces:**
- Consumes: all earlier seams.
- Produces:

```csharp
public interface IPlatformRig : IDisposable
{
    IRenderHost Host { get; }
    IEngineRenderBackend Backend { get; }
    ICaptureRig Capture { get; }
    IVideoEncoder CreateVideoEncoder();
    IAudioCapture CreateAudioCapture(SpectrumAnalyzer analyzer);
    IMidiAdapter CreateMidiAdapter();
    IMaskSource? CreateMaskSource();
}

public interface IPlatformRigFactory
{
    IPlatformRig Create(nint childHandle, int width, int height);
}

public interface IDisplayStateMonitor : IDisposable
{
    bool IsSuspended { get; }
    event Action? Changed;
    void Attach(nint hwnd);
    void Detach();
}
```

- [ ] **Step 1: Implement `WindowsPlatformRig`**

It constructs the swapchain/backend/bridge, owns `WindowsCaptureRig`, and implements the factory methods by constructing `WindowsVideoEncoder`, `WindowsAudioCapture`, `WinMmMidiAdapter`, and `OrtMaskSource` (the mask model path stays `models/segmentation_standin.onnx`). `Dispose` tears down in reverse order (capture → backend → host).

- [ ] **Step 2: Retype `ViewportSession`**

Constructor: `ViewportSession(IPlatformRig rig, Action<FrameMetrics> onMetrics)`. It uses `rig.Host`, `rig.Backend`, `rig.Capture.Source`, `rig.CreateMaskSource()`, `rig.CreateAudioCapture(_analyzer)`, `rig.CreateMidiAdapter()`, `rig.CreateVideoEncoder()`. No `OpenVJ.Platform.Win`, Vortice, SkiaSharp, MF or Inference types remain.

**Note from Task 3:** `ViewportSession` still casts the file source to `MfVideoFileSource` for
`IsFilePaused`/`ToggleFilePause`/`SeekFile`/`RestartFile`. Give these a platform-neutral home here (an
`IMediaPlayback` seam, or members on `IPlatformRig`) or keep the file-playback controls in the Windows host;
do not leave the MF cast in the shared library.

- [ ] **Step 3: Make Desktop a net10.0 library and inject the rig**

`OpenVJ.Desktop` targets `net10.0`, drops `OpenVJ.Platform.Win`/`OpenVJ.Inference`, adds `OpenVJ.Audio`, and keeps Avalonia. `MainWindow(IPlatformRigFactory factory)`; `ViewportHost` creates the session with `factory.Create(childHwnd, width, height)` after the first layout (preserve the 1×1 fix: resize after session assignment). `MainWindow.AttachDisplayMonitor(IDisplayStateMonitor monitor)` subscribes to `Changed` and combines it with `WindowState.Minimized`; the Win32 `WTSRegisterSessionNotification`/`RegisterPowerSettingNotification`/`Win32Properties` code moves to `WindowsDisplayStateMonitor` in Host.Win. Move the `models/segmentation_standin.onnx` `Content` item from Desktop.csproj to Host.Win so the mask source still finds it next to the executable.

- [ ] **Step 4: Add the Windows host executable**

`OpenVJ.Host.Win` (`net10.0-windows`, `WinExe`, `ApplicationManifest=app.manifest`, references Desktop + Platform.Win + Avalonia.Desktop). Its `Program` owns the `AppBuilder` (the `Win32PlatformOptions` block from the old Desktop `Program.cs`) and calls:
```csharp
OpenVJDesktop.Run(args, BuildAvaloniaApp(), new WindowsPlatformRigFactory(),
    window => window.AttachDisplayMonitor(new WindowsDisplayStateMonitor(window)));
```
`OpenVJDesktop.Run` sets `App.PlatformFactory`/`App.WindowCreated`, then `builder.StartWithClassicDesktopLifetime(args)`. Keep the `requiredOS` manifest content verbatim.

- [ ] **Step 5: Architecture guards**

Add to `ArchitectureTests.cs`:
- `Desktop_ReferencesNoPlatformWinOrInference` (referenced assembly names must not start with `OpenVJ.Platform.Win`, `OpenVJ.Inference`, `Vortice`, `SkiaSharp`).
- `PlatformContract_ReferencesNoWindowsPackages` (already from Task 1; keep).
- `OpenVJ.Host.Win` is the only project with `OutputType=WinExe` (assert via the csproj text or skip if overkill).

- [ ] **Step 6: Verify**

`dotnet build OpenVJ.sln`; `dotnet test`; launch `dotnet run --project src/OpenVJ.Host.Win` and check:
- window opens and preview renders (no DumbWindow/manifest crash);
- resize keeps the preview correct;
- `OPENVJ_RECORD_SECONDS=5` still records;
- `OPENVJ_OPEN_FILE` + `OPENVJ_RENDER_FILE` still work;
- closing the main window exits with code 0, including with the inspector opened then hidden.

- [ ] **Step 7: Commit**

```bash
git add src/OpenVJ.Platform.Contract src/OpenVJ.Platform.Win src/OpenVJ.Desktop src/OpenVJ.Host.Win OpenVJ.sln AGENTS.md tests/OpenVJ.Tests/ArchitectureTests.cs
git commit -m "refactor(platform): inject the platform rig and split the Windows host"
```

---

### Task 7: Split the test projects and CI — DONE (`98a3c4c`)

**Result, with deviations from the text below:**
- `tests/OpenVJ.Tests` is `net10.0` and references Core/Plugin.Contract/Platform.Contract/Effects/Audio/Control/
  Desktop; the SkiaSharp package is gone because every direct SkiaSharp user moved. `tests/OpenVJ.Tests.Windows` is
  `net10.0-windows` and references Desktop/Platform.Win/Inference/VCam.Win with the shared test packages.
- Moved by `git mv` (the grep list plus the Task 2 note): `CaptureRigProbeTests`; `EffectGoldenTests`,
  `SkSlEffectTests` and the four catalog tests (`EffectCatalog`, `FeedbackCatalog`, `GeneratorMaskCatalog`,
  `GlitchStylizeCatalog` — they depend on the compile-host helper that lives with the SkSL tests and uses
  `CompiledSkShader`); the three `Encode` tests; `MachineProfileTests`, `MaskTransformsTests`; `GenPlasmaSkSLTests`,
  `HistoryRingTests`, `MaskScaleTests`, `PassEffectsTests`, `PresentFitTests`. No test was deleted: the suite is
  558 tests before and after.
- `ArchitectureTests` keeps the core guards and gains `CoreTests_DoNotReferenceWindowsPlatforms`; the
  `Inference_ReferencesNeitherSkiaSharpNorAvalonia` guard moved to `ArchitectureWindowsTests`. Platform.Win's
  `InternalsVisibleTo` gained `OpenVJ.Tests.Windows` (the moved shader/history/present/mask/rig tests use internals).
- CI gains a `core-tests` job on `ubuntu-latest` running
  `dotnet test tests/OpenVJ.Tests/OpenVJ.Tests.csproj -c Release`; the Windows job is unchanged. The Ubuntu job is
  unverified until the next PR run.

Gates: `dotnet build OpenVJ.sln -c Release` → 0 errors; `dotnet test -c Release --no-build` → 243 Windows + 315
core = 558/558; `dotnet test tests/OpenVJ.Tests/OpenVJ.Tests.csproj -c Release --no-build` → 315/315 on `net10.0`.
Review pass (three lenses): zero findings.

**Files:**
- Create: `tests/OpenVJ.Tests.Windows/OpenVJ.Tests.Windows.csproj`
- Move: Windows-bound tests (those referencing `OpenVJ.Platform.Win`, `OpenVJ.Inference`, `OpenVJ.VCam.Win` or `Windows.Win32`) into `tests/OpenVJ.Tests.Windows/`; keep core tests in `tests/OpenVJ.Tests/`
- Modify: `tests/OpenVJ.Tests/OpenVJ.Tests.csproj` (`net10.0`, keep Core/Contract/Effects/Audio/Control/Desktop; drop Inference/Platform.Win/VCam)
- Modify: `OpenVJ.sln`, `.github/workflows/ci.yml` (add an `ubuntu-latest` core-test job)
- Modify: `tests/OpenVJ.Tests/ArchitectureTests.cs` (core-test reference guard)

**Interfaces:**
- Consumes: the net10.0 Desktop library and Platform.Contract from Task 6.
- Produces: a core test assembly that restores/runs on Linux/macOS; a Windows test assembly for MF/Vortice/Avalonia-platform tests.

- [ ] **Step 1: List the Windows-bound tests**

`grep -rl "OpenVJ.Platform.Win\|OpenVJ.Inference\|OpenVJ.VCam.Win\|Windows.Win32\|Vortice" tests/OpenVJ.Tests --include="*.cs"`. Move each file with `git mv`; keep `H264SequenceHeaderTests` (Platform.Win type) and `HardwareEncodeIntegrationTests`/`SinkWriterTimestampsTests` in Windows. Move `MachineProfileTests`/`MaskTransformsTests` (Inference) and any `Ui` test that references Avalonia platform types. Move the `Inference_ReferencesNeitherSkiaSharpNorAvalonia` test from `ArchitectureTests.cs` into the Windows project, because the core project no longer references Inference.

**Note from Task 2:** `CompiledSkShader`, `HistoryRing` and `SkiaRenderBackend` now live in `OpenVJ.Platform.Win`, so
their tests are Windows-bound even when they only use CPU Skia: `EffectGoldenTests`, `SkSlEffectTests`,
`PassEffectsTests`, `GenPlasmaSkSLTests`, `HistoryRingTests`, `PresentFitTests`, `MaskScaleTests`, plus
`CaptureRigProbeTests` (Task 3). The grep catches them; do not leave them in the core project — Linux will not
compile `OpenVJ.Platform.Win`. Keeping golden-frame coverage cross-platform later (e.g. a cross-platform Skia
shader assembly) is a separate plan.

- [ ] **Step 2: Create the Windows test project**

`net10.0-windows`; references `OpenVJ.Tests`? No — copy only the shared test packages (xunit, test SDK, FakeTimeProvider, SkiaSharp) and reference Desktop/Platform.Win/Inference/VCam. Add it to the solution.

- [ ] **Step 3: Make the core test project cross-platform**

`net10.0`; references Core, Contract, Effects, Audio, Control, Desktop (net10.0). Remove Windows packages/projects. Verify `dotnet test tests/OpenVJ.Tests --nologo` on Windows (and in CI on Ubuntu).

- [ ] **Step 4: Update CI**

Add `core-tests` on `ubuntu-latest`: checkout, setup-dotnet 10, `dotnet test tests/OpenVJ.Tests/OpenVJ.Tests.csproj -c Release`. Keep the existing Windows job running the full solution.

- [ ] **Step 5: Add the core reference guard**

`CoreTests_DoNotReferenceWindowsPlatforms`: load the test assembly and assert no referenced assembly starts with `OpenVJ.Platform.Win`, `OpenVJ.Inference`, `OpenVJ.VCam.Win`, `Vortice`, or `Windows.Win32`.

- [ ] **Step 6: Verify**

`dotnet build OpenVJ.sln -c Release`; `dotnet test -c Release`; then `dotnet test tests/OpenVJ.Tests/OpenVJ.Tests.csproj -c Release` (core only). CI change is verified by the next PR run; note the Ubuntu job as unverified until it runs.

- [ ] **Step 7: Commit**

```bash
git add tests OpenVJ.sln .github/workflows/ci.yml
git commit -m "test(platform): split core and Windows test projects"
```

---

## Execution log (2026-11-29)

| Task | Commit | Gates | What actually happened |
|---|---|---|---|
| 1 | `b541472` | build 12 projects / 0 errors; 554/554; smoke 144 fps / 6.9 ms / 576 B/frame | Contract project + three seams; two architecture guards |
| 2 | `788121a` | build 0 errors; 555/555; smoke + resize | Five files moved (three helpers move with the backend); Platform.Win → Control; guard allows only `Vortice.Direct3D11` until Task 4 |
| 3 | `3ee33b5` | build 0 errors; 556/556; import `copied=3`; render A/B 239/240 | `ICaptureRig` + `WindowsCaptureRig`; temporary `Bridge` property until Task 4 |
| 4 | `6eb67e3` | build 0 errors; 556/556; HW test 1/1; record 419 pulled / 418 written / `finalize=ok`; offline 239/240; smoke 144 fps | `IVideoEncoder` + `WindowsVideoEncoder`; bridge/pointer handoff deleted; guard covers all Vortice; `Stop` failure priority kept |
| 5 | `6470ee7` | build 0 errors; 556/556; default + `OPENVJ_NO_MIDI` smokes 144 fps; 3 s record `finalize=ok` | `IAudioCapture`/`IMidiAdapter` + Windows wrappers; diagnostics read `IsRunning` |
| 6 | `dac4e15` | build 13 projects / 0 errors; 557/557; host launch/resize/clean-close; record/import/render harnesses | `IPlatformRig` + `WindowsPlatformRig`; Desktop → net10.0 library; `OpenVJ.Host.Win` executable; `IMediaPlayback` removed the MF type from the shell |
| 7 | `98a3c4c` | Release build 0 errors; 558/558 (243 Windows + 315 core); core-only 315/315 on net10.0 | core tests net10.0; Windows tests moved by grep + helper dependency; Ubuntu core-test job (unverified until CI) |
| 4b | `2ce6c54` | record 144 fps / 6.9 ms during a 5 s take (was 71–80 fps / 13 ms); offline 239/240 unchanged; HW test 1/1 | `ProcessOutput` blocks ~5.6 ms/frame; an ordered MTA submit worker owns the wait, the render thread only publishes the slot |

Live-smoke commands used on this machine (RTX 3060 Ti), current host (`2ce6c54`):

```powershell
$env:OPENVJ_METRICS_STDOUT = "1"; $env:OPENVJ_NO_MIDI = "1"
dotnet run --project src/OpenVJ.Host.Win            # default synthetic source, ~10 s

$env:OPENVJ_OPEN_FILE = ".pi\media\testclip.mp4"    # file import
$env:OPENVJ_RENDER_FILE = ".pi\media\testclip.mp4"  # offline render (hardware encoder, ~20 s)
```

---

## Deferred to separate plans (not in this one)

- **§4.3 split time model** (`TimeProvider` for the render/offline timeline, `RenderLoop`/`ViewportSession` `Stopwatch`/`Thread.Sleep`): behavior-sensitive, needs its own determinism tests.
- **§4.4 inference portability** (CoreML/CPU EP selection, conditional DirectML package, remove Windows apartment usage): needs a macOS runner and FP16 divergence tests.
- **macOS host** (`OpenVJ.Platform.Mac`, `OpenVJ.Host.Mac`), Android companion, `OpenVJ.VCam.Win` COM proxy.
- **Monitor output + audio recording** (output-settings plan part 2): product semantics and a detailed plan are still missing.

The Phase-1 remainder recorded on 2026-11-30 is in the section below. It starts with the lighter product
backlog (canvas, math nodes, monitor+audio — re-prioritized by the owner), then the Windows DoD proof/quality
gaps; §4.3/§4.4 and the macOS host stay separate plans.

## Self-review notes

- Spec coverage: §4.1 (Windows composition root) → Tasks 1–6; §4.2 (missing seams) → Tasks 1, 3, 4, 5, 6; §4.5 (tests) → Task 7. §4.3 and §4.4 are explicitly deferred.
- Every task leaves a buildable/testable tree; the live smokes are named where behavior can change.
- Naming is consistent: `IEngineRenderBackend`/`IRenderHost`/`ICaptureRig`/`IVideoEncoder`/`IAudioCapture`/`IMidiAdapter`/`IPlatformRig`; `DeckSlot` replaces `Deck` only in the contract.

---

## Phase 1 remainder (recorded 2026-11-30, re-prioritized 2026-11-30)

**Owner decisions:** (1) the lighter product backlog — canvas, math nodes, monitor+audio — is now the first
priority; (2) AI cutout / segmentation quality is parked — revisit later; (3) vcam, Android, MIDI Clock/UMP and
the plugin SDK stay post-Phase-1.

Source: a four-source sweep (spec, audit, code, docs) of `docs/spec-v2.2.md` §17's Phase 1 row against the final
tree, with adversarial verification of the gap claims. The Windows MVP feature set is present; what remains is
product polish, proof, two quality gates and one platform half. Work the groups in order.

**Progress 2026-11-30 (evening): group A is COMPLETE.** Items 1-3 are implemented, reviewed and committed;
`dotnet test` is 616/616 (358 core + 258 Windows). Item 3 closed as 3a monitor output (live popup at
1920x1080, 144 fps held) + 3c AAC record/offline track (live 18.6 ms A/V delta; offline 5.4 ms), with 3b
playback skipped by decision. The proof also fixed three pre-existing offline-render defects (decode bridge
geometry, hardware-MFT head loss, stray live frame). **Group B items 4 and 10 are also DONE** — 32
reference baselines with a tolerance diff and 7/7 merge coverage (`a78b42d`), plus the first-Build uniform
bug they exposed (`0d60581`), and the spec actualization (`a0b8714`); `dotnet test` is 652/652. Next:
item 8 (HUD DoD fields: mask age, dropped frames per source, event→pixel), then item 9 (TimeProvider split,
its own plan); items 5-7 need the minimum GPU / a MIDI controller; item 11 needs CI/push. See
[`2026-11-30-monitor-audio-output.md`](2026-11-30-monitor-audio-output.md) "Results".

### A. First priority: the lighter product backlog

1. **Canvas drop semantics — DONE 2026-11-30 (`08f5af1..8229fb9`).** A palette drop off a cable now appends
   a standalone node; only a drop on a video cable splices it; a drop over a card goes standalone; the drag
   preview highlights the cable the drop would splice via the existing hover state and clears on drop/leave.
   The palette click keeps insert-before-output. New API: `SceneEdit.AppendNode` + `AddEffectStandalone`, with
   the VM owning the drop/preview composition (`DropPaletteEffect`, `UpdatePaletteDrag`, `EndPaletteDrag`,
   one `PaletteSnapDistance`). Covered by VM and SceneEdit tests; the manual drag gesture itself is the only
   unverified surface.
2. **Math nodes — DONE 2026-11-30 (`dc2dbd4..8229fb9`).** Four additive `ctrl.math.add/.sub/.mul/.div` control
   processors (A/B scalar inputs, `constB` when B is unwired with defaults 0/0/1/1, division by zero and
   non-finite results yield 0, bypass passes A). They complement the unchanged multi-op `ctrl.math`; ids did
   not change, so no preset migration. The R6 titles group the four before `ctrl.math` in the catalog menu.
3. **Monitor output + audio track — DONE 2026-11-30.** 3a monitor output (`3136dbf..47e9675`) and 3c AAC
   record/offline (`51204cf..e943700`, plus the offline fixes `72a62f6`, `35e3edf`, `58588ca`) are
   implemented, reviewed and live-proven; 3b playback was skipped by decision. Details and proof numbers:
   [`2026-11-30-monitor-audio-output.md`](2026-11-30-monitor-audio-output.md).

### B. Close the Phase-1 DoD on Windows

4. **Golden reference-image tests — DONE 2026-11-30 (`a78b42d`, `0d60581`).** 32 committed 64x64 baselines
   (25 effects + 7 merge modes), a decoded-PNG comparison with `maxAbsDiff <= 4` / `meanAbsDiff <= 0.5`, and
   `core.merge` coverage at 7/7. The goldens exposed a real first-frame bug: `CompiledSkShader` never pushed
   zero-valued uniforms on the first Build, so shaders read uninitialized uniform memory; `0d60581` marks every
   field dirty initially, removes the test shim and adds a `CompiledSkShader` regression test. Focused suite
   green twice; full suite 652/652; the committed pixels did not change with the fix.
   Evidence: `tests/OpenVJ.Tests.Windows/Effects/EffectGoldenTests.cs`, `Effects/Baselines/*.png`,
   `tests/OpenVJ.Tests.Windows/Rendering/CompiledSkShaderTests.cs`.
5. **Target-hardware budget runs.** §3 budgets (M5 1080p60 ≈ 8–12 ms; UHD 620 720p30 ≈ 20–28 ms) and the stress
   chain are measured only on the RTX 3060 Ti dev box. Run `OPENVJ_STRESS=1` + `OPENVJ_METRICS_STDOUT` on the
   minimum Windows GPU and record the numbers here/audit. M5 waits for the macOS host (group C).
6. **1080p60 recording without preview drop.** Verified at 1166×758 / 144 fps here (after the `2ce6c54` worker
   fix); 1080p60 and the minimum GPU are unverified. Same run as item 5 plus `OPENVJ_RECORD_SECONDS`.
7. **MIDI event→pixel ≤ 33 ms.** No controller on the dev box, so the DoD is unmeasured. With a pad: fire a bank
   change, timestamp the MIDI event and the first frame with the new bank (the control path already applies
   commands at the frame boundary); log the delta (HUD or harness).
8. **HUD spec fields (§15.1; not a §17 phase gate, but a spec deviation).** The HUD shows fps/avg/p95/
   B-per-frame/mask Hz/aud; it lacks mask age (ms and frames), dropped frames per source, and event→pixel.
   `FrameMetrics` already carries most raw data; add the fields and the HUD columns.
9. **Split time model (§4.3).** The render/offline timeline still uses `Stopwatch`/`Thread.Sleep`
   (`RenderLoop`, `ViewportSession`); invariant 9 wants `TimeProvider` and deterministic offline tests.
   Behavior-sensitive: its own plan with determinism tests.
10. **Spec actualization — DONE 2026-11-30 (`a0b8714`).** `docs/spec-v2.2.md` now states `scene/3` (with
    `scene/2` migration), SkiaSharp 4.157 on D3D12 + 11on12, 25 effects + `core.merge`, the monitor output,
    the AAC record/offline track and the shipped HUD extras; the unimplemented HUD DoD fields stay as
    requirements (item 8). The header carries a 2.3 changelog line and `ScenePresetSerializer`'s comment says
    `scene/3`. Two known follow-ups are recorded: the §11.3 JSON example stays illustrative, and §5.2/§15.4
    keep D3D11-era wording (matches AGENTS.md invariant 3) to reconcile when the macOS/D3D12 wording is
    refreshed.
11. **CI hygiene.** The `ubuntu-latest` core-tests job has never run (added in `98a3c4c`); that run is the only
    proof the core suite is platform-neutral. Drop the ILCompiler/runtime-pack pin in
    `OpenVJ.VCam.Win.csproj` once the build machine runs SDK 10.0.403+.

### C. Before the macOS host (prerequisites)

12. **Inference EP portability (§4.4).** `OpenVJ.Inference` ships `Microsoft.ML.OnnxRuntime.DirectML` only; EP
    selection is DML vs CPU. CoreML/XNNPACK packages, the per-platform EP choice and the Windows apartment
    assumptions are still open, and the spec §4.1 FP16-divergence test on reference frames does not exist.
    Needed before `OpenVJ.Platform.Mac`.
13. **macOS host plan** (`OpenVJ.Platform.Mac`, `OpenVJ.Host.Mac`): Metal/Skia backend, AVFoundation capture,
    VideoToolbox encode, CoreMIDI, Core Audio taps, then the M5 budget and 1080p60 DoD runs. `IPlatformRigFactory`
    from this plan isolates the host; the rest is a separate plan.

### D. Parked by the owner (revisit later)

14. **AI cutout / segmentation quality.** Real MediaPipe Selfie Segmentation and RVM weights (spec §4.1/§8.2),
    mask-quality golden frames, and the XNNPACK-vs-DirectML first-run race. Today `models/` holds only the 74K
    untrained stand-in (`models/README.md`), `fx.cutout` is validated against a synthetic mask, and
    `EpBenchmark` never races XNNPACK (probed by name only). Note: desktop ORT may not ship an XNNPACK package —
    if confirmed, the spec's §17 phase-0 checklist needs a correction, not code.

### E. Post-Phase-1 (excluded from the priority)

15. **vcam / Android / MIDI Clock / UMP / plugin SDK** plus the remaining spec phases 2–3: `OpenVJ.VCam.Win`
    NativeAOT COM proxy (only a `.csproj` today), Android companion (`android/` absent), MIDI Clock
    slave/autopilot/LED feedback/UMP (WinMM is the shipped path), multiview/screen source, plugin loader +
    `abiVersion: 1` + out-of-process isolation.

### Already closed (for the next reader)

Windows MVP features: DAG + history ring, 26 effects, palette search/favorites, canvas, A/B decks, `scene/3`
presets + migration, zero-copy H.264 record (plus the `2ce6c54` worker fix), MIDI Learn/banks, auto-degradation,
TransportClock, audio modulation. Audit P0–P2 fixes are in the tree; this plan closed the platform seams (Tasks
1–7), the test split and the record performance fix; `dotnet test -c Release` is 558/558.
