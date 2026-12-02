# Phase 1 — Track 1: Review Fixes, Recording/Import Stability & Windows DoD — Design Spec

**Date:** 2026-12-01  
**Branch:** `feat/phase1-mvp`  
**Status:** Design draft for user review (Track 1 of 4 in the Phase 1 completion roadmap)

---

## Goals

Close the remaining Windows Phase-1 Definition of Done (DoD) items, address all four findings from the PR review, and fix two user-reported stability regressions (recording stop `DXGI_ERROR_INVALID_CALL` and infinite hang when opening certain video files) under one invariant: **the render thread is the sole owner of `IEngineRenderBackend` / `GRContext` / GPU swapchain surfaces**.

### Out of Scope for Track 1

- **Track 2:** Priority-2 effects (`fx.noise_displace`, `fx.edge_detect`, `fx.invert_threshold`, `fx.chroma_key`, `fx.crt`) and generators (`gen.solid`, `gen.checker`, `gen.grid`).
- **Track 3:** Asset pipeline for `gen.image` and `gen.video_loop`.
- **Track 4:** Real AI segmentation weights (`fx.cutout` / RVM or MediaPipe).
- **Post-Phase-1 / Excluded:** macOS (`OpenVJ.Platform.Mac`), `OpenVJ.VCam.Win`, Android companion, MIDI Clock slave/UMP, plugin SDK, detachable canvas, offline `SpectrumAnalyzer` isolation.

---

## 1. Platform-Neutral Monitor Window & Render-Thread GPU Lifecycle

### 1a. `IMonitorWindow` Platform Seam (`OpenVJ.Platform.Contract` + `OpenVJ.Platform.Win`)

- **Problem:** `src/OpenVJ.Desktop/MonitorWindow.cs` calls `user32.dll` P/Invokes (`CreateWindowEx`, `ShowWindow`, `SetWindowPos`, `DestroyWindow`) and relies on `WS_EX_NOREDIRECTIONBITMAP` inside the platform-neutral `net10.0` `OpenVJ.Desktop` assembly.
- **Design:**
  - Add `IMonitorWindow : IDisposable` to `OpenVJ.Platform.Contract`:
    - `nint Handle { get; }`
    - `(int Width, int Height) Size { get; }`
  - Add `IMonitorWindow CreateMonitorWindow(int x, int y, int width, int height);` directly on `IPlatformRig` (alongside `CreateMonitorOutput`). `MainWindow` passes raw physical coordinates from Avalonia `Screen.Bounds` so `OpenVJ.Platform.Contract` remains Avalonia-free.
  - Move `MonitorWindow` from `src/OpenVJ.Desktop/MonitorWindow.cs` to `src/OpenVJ.Platform.Win/WindowsMonitorWindow.cs` implementing `IMonitorWindow`.
  - Update `MainWindow.axaml.cs` to hold `IMonitorWindow?` and create it through `_session`/`IPlatformRig` rather than `new MonitorWindow(target)`.
  - Remove `src/OpenVJ.Desktop/AnalyzerProbe.cs` (dead scratch class with zero callers).

### 1b. Render-Thread Command Serialization for Outputs (`RenderLoop` + `ViewportSession`)

- **Problem:** `WindowsMonitorOutput.Resize()` and `Dispose()` call `ReleaseSurfaces()` + `_backend.FlushSynchronous()` (`_gr.Flush` + `_gr.PurgeResources`) from the UI thread while the render thread is actively executing `BeginFrame`/`RenderScene`/`EndFrame` on the same `GRContext` (`_monitorGate` only guarded `PresentToMonitor`/`PresentToOutputWindow`).
- **Design (strict thread affinity):**
  - `CreateWindowEx` / `DestroyWindow` (`IMonitorWindow`) stay strictly on the **UI thread** (Win32 HWND affinity).
  - `IMonitorOutput` creation (`CreateSwapChainForHwnd` on `ID3D12CommandQueue`, which is not thread-safe in D3D12), `Present`, `Resize`, and `Dispose` (including `ReleaseSurfaces` and `_backend.FlushSynchronous()`) run strictly on the **render thread** at the frame boundary (outside any active `SKSurface`/`BeginFrame`).
  - **Attach (`AttachMonitorAsync` / `AttachOutputWindowAsync`):** UI thread creates `IMonitorWindow` (HWND) and posts an `AttachOutput` command (`hwnd`, `width`, `height`, plus `TaskCompletionSource<bool>` if UI awaits availability) to `RenderLoop`. The render thread calls `_rig.CreateMonitorOutput(hwnd, width, height)` (verifying `MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll)` / `DXGI_MWA_NO_WINDOW_CHANGES` on secondary swapchains as well so DXGI never hooks Alt+Enter or UI window state). If creation fails, the render thread logs and returns `false` (degrade, never fail) so the UI can dispose the `IMonitorWindow`.
  - **Resize (`ResizeOutputWindow`):** strictly non-blocking fire-and-forget on the UI thread. `RenderLoop` coalesces pending `(width, height)` for the output window (e.g., via `Interlocked.Exchange` on a packed `long` or lock-free pending slot) and applies only the latest size at the next frame boundary.
  - **Detach / Teardown (`DetachMonitorAsync` / `DetachOutputWindowAsync`):**
    1. UI thread enqueues a `DetachOutput` command carrying a `TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)` **while the `IMonitorWindow` HWND is still alive**.
    2. Render thread executes `output.Dispose()` (releasing Skia surfaces, calling `_backend.FlushSynchronous()`, and disposing the DXGI swapchain) at the frame boundary, then calls `tcs.TrySetResult()`.
    3. UI thread `await`s the `Task` **without blocking the Win32 message pump** (no `ManualResetEventSlim.Wait()` during live rendering).
    4. Only after the `Task` completes does the UI thread call `IMonitorWindow.Dispose()` (`DestroyWindow`).
  - **Application Shutdown & Deadlock Guard (`MainWindow.OnClosing` / `ViewportSession.Dispose`):**
    - Explicit shutdown order: first `RenderLoop.Stop()` (whose `finally` block drains any queued GPU commands, disposes active `IMonitorOutput`s and encoder GPU surfaces, and completes every pending `TaskCompletionSource`), and **only after** `RenderLoop.Stop()` finishes does the UI thread call `IMonitorWindow.Dispose()`.
    - If `RenderLoop` is not running (`!IsRunning`) when `Detach` is requested, `Detach` completes immediately or falls back to a bounded wait so window close never deadlocks.
  - Remove `_monitorGate` from `RenderLoop` once all output creation, resize, disposal, and `Present` run exclusively on the render thread.

---

## 2. `HistoryRing` Reserve-Before-Commit (`OpenVJ.Platform.Win`)

- **Problem:** `HistoryRing.Advance()` increments `_head` and `_count` before `SkiaRenderBackend.CommitHistory` checks `_slots.TryGetValue(target.SlotId, ...)` or executes `DrawScaled`. A skipped slot or transient draw exception leaves `_head` pointing at an uninitialized or stale texture, contradicting the contract comment.
- **Design:**
  - Replace `HistoryRing.Advance()` with two explicit methods:
    - `public int ReserveWriteSlot()` — `[Query]` returns the current `_head` slot index without mutating `_head` or `_count`.
    - `public void CommitWrite()` — `[Command]` advances `_head` modulo `_capacity` and increments `_count` up to `_capacity`.
  - In `SkiaRenderBackend.CommitHistory`:
    1. Call `EnsureHistoryTextures(history, frame.Width, frame.Height)`.
    2. Call `int index = history.Ring.ReserveWriteSlot();`.
    3. Look up `targetSlot`; if missing, return early without calling `CommitWrite()`.
    4. Execute `DrawScaled(...)` and `MarkWritten(targetSlot)`.
    5. Only after `DrawScaled` + `MarkWritten` succeed, call `history.Ring.CommitWrite()`.
  - **Tests:** Add unit tests in `tests/OpenVJ.Tests.Windows` verifying:
    - Normal ring wrap-around order with `ReserveWriteSlot` + `CommitWrite`.
    - Failed write (e.g., exception or skipped `CommitWrite` / missing slot) leaves `Count`, `Head`, and previously committed `TrySlotFor(1..N)` frames untouched.

---

## 3. Recording Stop Fix, Video Import Hang Fix & `TimeProvider` (§4.3)

### 3a. Recording Stop Lifecycle & `IDXGIKeyedMutex` Audit (`DXGI_ERROR_INVALID_CALL`)

- **Observed failure:** Stopping a live recording surfaced `Ошибка записи: SharpGenException: HRESULT: [0x887A0001], Module: [Vortice.DXGI], ApiCode: [DXGI_ERROR_INVALID_CALL/InvalidCall]` via `ViewportSession.StopRecording`.
- **Root causes identified in code:**
  1. `WindowsVideoEncoder.Stop()` runs on the **UI thread** and calls `_backend.ReleaseTexture(_target)` + `_surface.Dispose()` directly while the render thread owns `SkiaRenderBackend`/`GRContext` and may still have un-flushed D3D12 work referencing `_target` / `_surface.Resource12`.
  2. `H264HardwareEncoder.Submit` calls `_slots[slot].RenderMutex.ReleaseSync(1)` without checking whether `CopyEncoderSurfaceToShared` left the D3D11on12 context clean, and `FirstFailure` captures only `failure.GetType().Name: failure.Message` without the callsite/stack frame.
  3. If `AcquireSync` fails or is skipped, or if a slot mutex state becomes mismatched during rapid stop/teardown, `ReleaseSync` / `Dispose` can trigger `DXGI_ERROR_INVALID_CALL`.
- **Design:**
  - **Strict `Stop` sequence:**
    1. **Disarm render-thread submission:** `ViewportSession.StopRecording` / `StopRecordingAsync` asks `RenderLoop` to disarm the record sink and wait until no `Encode` pass is in flight on the render thread (`_recordGate` / frame-boundary disarm). `RenderLoop` submits zero further frames to the encoder.
    2. **Drain encoder worker & release encoder-side D3D11/MFT:** `encoder.Stop()` stops the `H264HardwareEncoder` submit worker (draining queued frames), sends EOS + `COMMAND_DRAIN` to the MFT, flushes pending audio, calls `_muxWriter.Finalize()`, and releases encoder-side D3D11/COM objects and encoder-side `SharedSlot` handles (`EncoderMutex`, `EncoderTexture`, `nv12Textures`, `outputViews`, `sharedViews`).
    3. **Render-thread GPU surface cleanup:** Render-side `SharedSlot` handles (D3D11on12 `RenderTexture` / `RenderMutex`), `_backend.ReleaseTexture(_target)`, and `_surface.Dispose()` are **not** executed on the UI/MTA stop thread. Instead, they are queued onto `RenderLoop`'s frame-boundary GPU cleanup queue so the render thread calls `_backend.FlushSynchronous()`, `_backend.ReleaseTexture(_target)`, `_surface.Dispose()`, and disposes render-side `SharedSlot` handles safely on the thread that owns `GRContext` and the 11on12 render device. `RenderLoop.Run()`'s `finally` block drains any pending encoder cleanup and completes its `TaskCompletionSource` on shutdown so `StopRecordingAsync` can never hang.
  - **`IDXGIKeyedMutex` safety & diagnostics:**
    - Track explicit ownership state per `SharedSlot` (`bool _renderOwned`, `bool _encoderOwned`) so `ReleaseSync(1)` / `ReleaseSync(0)` is **only** invoked when the matching `AcquireSync` succeeded on that slot (including in `AbortTarget` and `finally` blocks).
    - Enforce the exact copy ordering in `CopyEncoderSurfaceToShared`: `AcquireWrappedResources` -> `_context11.CopyResource` -> `ReleaseWrappedResources` (inside `try/finally`) -> `_context11.Flush()` -> `RenderMutex.ReleaseSync(1)`. Ensure `_backend.Submit()` completes queuing the Skia draw before `CopyEncoderSurfaceToShared` runs.
    - Include the failing method/stack site (first frame + `HRESULT`) in `FirstFailure` / `FinalizeFailure` so any hardware driver rejection is immediately actionable.

### 3b. Non-Blocking Video Import with Timeout, Generation Guard & Bridge Ownership

- **Observed failure:** Opening certain lightweight videos hangs indefinitely ("бесконечно грузит").
- **Root causes identified in code:**
  1. `MainWindow.OpenVideoFileAsync()` calls `_session.OpenFile(path)` synchronously on the UI thread, which calls `WindowsCaptureRig.CreateFileSource` -> `ProbeFileSize` + `RunDetached(() => source.StartAsync(...))` (`.GetAwaiter().GetResult()`, blocking UI with **no timeout**).
  2. Native Media Foundation COM calls (`MFCreateSourceReaderFromURL`, `SetCurrentMediaType` in `ApplyNv12`) cannot be interrupted by `CancellationToken`; a stalled codec/container hangs `DecodeLoop` and freezes the caller forever.
  3. `WindowsCaptureRig._fileBridges` caches one `D3D11On12Bridge` per `(width, height)`. Switching between two video files of the **same resolution** shares the same `D3D11On12Bridge` across both the disposing old `MfVideoFileSource` and the newly starting `MfVideoFileSource`, risking pool-entry / `EnableMultithreadProtection` interference during `DisposeDetached`.
- **Design:**
  - **Async file open (`OpenFileAsync`) with HW -> SW timeout fallback:**
    - Replace synchronous `CreateFileSource` with `Task<IVideoSource> CreateFileSourceAsync(string path, bool offline, bool startPaused, CancellationToken cancellationToken)` on `ICaptureRig` (the CLI/harness `OPENVJ_OPEN_FILE` path awaits or calls `.GetAwaiter().GetResult()` on `OpenFileAsync`, keeping one implementation path).
    - `MainWindow.OpenVideoFileAsync()` awaits `_session.OpenFileAsync(path, ct)` without blocking the UI thread (showing a loading hint in `Status.Hint` while keeping the UI responsive).
    - Split the open budget so a hung hardware MFT triggers software fallback rather than failing the whole import:
      1. Run the hardware-accelerated `MfVideoFileSource` open (`D3D_MANAGER` + `MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = 1`) with a **short timeout (3.5 s)**.
      2. On COM failure **or timeout**, immediately fall back to a software `IMFSourceReader` (without `D3D_MANAGER` / hardware transforms, fed through `MfSampleTransfer.TryPublishSystemMemory`) with a **bounded 4 s timeout** (total worst-case open bound ~7.5–8 s).
  - **Cancellation, generation guard & unobserved task cleanup:**
    - `ViewportSession` keeps an active `CancellationTokenSource? _activeFileOpenCts` (cancelled and replaced on every new `OpenFileAsync`, `CloseFile`, or `Dispose`) alongside a monotonic `long _fileOpenGeneration`.
    - Because `CancellationToken` cannot interrupt a wedged native MF COM call, every timed-out/superseded open task gets a safe cleanup continuation (`ContinueWith(..., TaskScheduler.Default)`): it observes `task.Exception` (preventing `UnobservedTaskException`), and if a late source actually resolves after timeout/cancellation, immediately calls `DisposeAsync()` on it without touching `_fileSource` or `_loop`.
  - **Decoder & `_fileBridges` isolation:**
    - Investigate & harden `MfVideoFileSource.OpenReader`: if `ApplyNv12` with hardware transforms (`MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = 1`) or explicit `MF_MT_FRAME_RATE` fails or stalls on certain containers, allow falling back to a software `IMFSourceReader` (without `D3D_MANAGER` / hardware transforms) where `MfSampleTransfer.TryPublishSystemMemory` already uploads frames safely.
    - Give each active `MfVideoFileSource` its own dedicated `D3D11On12Bridge` (or reference-counted / non-shared bridge disposed when the source disposes), eliminating cross-source pool contention when switching between two videos of identical dimensions.

### 3c. `TimeProvider` Timeline Migration (§4.3) with Jitter-Free Pacing

- **Problem:** `RenderLoop` and `ViewportSession` use `Stopwatch` (`GetTimestamp`, `StartNew`) and `Thread.Sleep` directly, making offline pass determinism and unit testing without wall-clock sleeps difficult (audit §4.3, invariant 9).
- **Design:**
  - Inject `TimeProvider` (defaulting to `TimeProvider.System`) into `RenderLoop` and `ViewportSession`.
  - Replace all `Stopwatch` / `Stopwatch.GetTimestamp()` / `DateTime.Now` usages in `RenderLoop` (`Run`, `Report`, `RecordFrame`, `PublishMaskFrame`, `AwaitMaskFrame`, `OfflinePass`) and `ViewportSession` (`StartRecording`, `DefaultRecordingPath`, `OpenFileAsync`) with `_time.GetTimestamp()`, `_time.GetElapsedTime(...)`, and `_time.GetLocalNow()`.
  - **Preserve exact frame pacing via `IFramePacer`:**
    - Do **not** replace wait loops with `Task.Delay(..., timeProvider)` (which suffers from ~15.6 ms Windows timer resolution jitter at 1080p60).
    - Introduce an internal `IFramePacer` seam with `bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds)` and `void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider time)`:
      - Production `SystemFramePacer` preserves the current exact wait/sleep/spin behavior (`stopSignal.Wait(ms)` and sub-ms pacing without 15.6 ms regression) and uses `time.TimestampFrequency` / `time.GetElapsedTime(...)` (never `Stopwatch.Frequency`).
      - Test `FakeFramePacer` advances a `FakeTimeProvider` deterministically without real sleeping.
  - **Tests:** Add headless tests in `tests/OpenVJ.Tests` using `FakeTimeProvider` + `FakeFramePacer` verifying deterministic reporting windows, `OutputFps` pacing cadence, and offline pass timestamps.

---

## 4. HUD Metrics (§15.1) & Windows DoD Verification

### 4a. Missing HUD Fields (`FrameMetrics` + `MainWindow.FormatHud`)

Extend `FrameMetrics` in `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` with the §15.1 fields:

1. **Mask age (`double? MaskAgeMs`, `long? MaskAgeFrames`):**
   - Computed from the last applied `PersonMask` (`FrameIndex`, `TimestampSeconds`) relative to the current rendered frame (`frameNumber - lastAppliedMaskFrame` and `(nowSeconds - lastAppliedMaskTimestamp) * 1000.0`), where **both** `PersonMask.TimestampSeconds` (passed in `PublishMaskFrame`) and `nowSeconds` come strictly from the same monotonic `TimeProvider` domain (never mixed with video file PTS).
   - Wired directly over the existing `IMaskSource` / `PersonMask` contract (`segmentation_standin.onnx`), so Track 4 does not need to alter telemetry structures.
   - Null when no mask has been applied yet or the mask bus is inactive.
2. **Dropped frames per source (`long CaptureDroppedFrames`, `long FileDroppedFrames`, `long MaskDroppedFrames`):**
   - Read from `_source?.DroppedFrames`, `_fileSource?.DroppedFrames`, and `_mask?.DroppedFrames` at the reporting boundary (`Report()`), displayed in the HUD when non-zero (e.g. `drop cap:N file:N mask:N`).
3. **Command `event -> pixel` latency (`double? EventToPixelMs`):**
   - Add an optional `long EnqueuedTimestamp = 0` field to `FrameCommand` (preserving existing 5-argument call sites and keeping `FrameCommand` a fixed-size blittable struct with zero allocations).
   - Inject `TimeProvider` (defaulting to `TimeProvider.System`) into `CommandQueue`; `CommandQueue.TryEnqueue` stamps `EnqueuedTimestamp` via `_time.GetTimestamp()` whenever the caller passes `0`, covering both UI and MIDI producers automatically.
   - At the frame boundary when `RenderLoop` drains commands from `CommandQueue`: if one or more commands were drained for this frame, capture the **earliest** `EnqueuedTimestamp` (worst-case latency for that frame).
   - After `RenderScene` + `Present` complete for that frame, compute `_time.GetElapsedTime(earliestTimestamp).TotalMilliseconds` and store it in `_lastEventToPixelMs`.
   - **Hold-last-value:** `_lastEventToPixelMs` retains the most recent measured command latency across subsequent idle frames (never resetting to `0` on the next frame), so the HUD and automated runs always show the last real `event -> pixel` measurement (`e2p X.X ms`).
   - **Tests:** Unit test in `tests/OpenVJ.Tests` verifying `CommandQueue` + worst-case earliest timestamp selection and hold-last-value semantics via `FakeTimeProvider`.

### 4b. Windows DoD Verification Runs

Once implementation is complete, verify and record measurements in `docs/project-audit-2026-11-29.md` (or a Track-1 verification addendum):
1. `dotnet build OpenVJ.sln -c Debug` and `-c Release` (0 errors, 0 `NU1903`).
2. `dotnet test tests/OpenVJ.Tests` and `dotnet test tests/OpenVJ.Tests.Windows` (Debug & Release, all green).
3. Live 1080p60 recording check (`OPENVJ_RECORD_SECONDS=5` + 1080p60 output preset) confirming zero preview drop, `finalize=ok`, valid MP4, and `StopRecording` clean with zero `DXGI_ERROR_INVALID_CALL`.
4. Live stress chain run (`OPENVJ_STRESS=1` + `OPENVJ_METRICS_STDOUT=1`) recording GPU timings and verifying the new HUD fields (`mask age`, `drop`, `e2p`).
5. Core-tests Linux compatibility verification (`ubuntu-latest` CI workflow check or local container/WSL check if available; report exact status).

---

## Verification & Risk Mitigations

- **ABI Quarantine:** Verify `ArchitectureTests` still pass (`OpenVJ.Core` and `OpenVJ.Plugin.Contract` never reference SkiaSharp, Avalonia, or platform packages; `OpenVJ.Desktop` references no `OpenVJ.Platform.Win` / Win32 P/Invokes — add an explicit `ArchitectureTests` check forbidding `[DllImport]` / `[LibraryImport]` attributes in `OpenVJ.Desktop`).
- **No-regression on 144 fps preview / zero-alloc:** Run `OPENVJ_METRICS_STDOUT=1` after changes to verify `AllocBytesPerFrame` stays well below the `< 2048 B/frame` DoD ceiling and `FrameCommand` additions introduce zero heap allocations.
- **Unverified hardware boundaries:** UHD 620 minimum-class GPU and physical MIDI controller pad latency remain hardware-dependent and will be flagged honestly if not present on the dev machine during verification.
