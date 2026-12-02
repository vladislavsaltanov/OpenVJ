# Phase 1 — Track 1: Review Fixes, Recording/Import Stability & Windows DoD — Implementation Plan

**Goal:** Close the remaining Windows Phase-1 DoD requirements (HUD metrics, `TimeProvider` determinism, verification runs), resolve all four PR review findings (`IMonitorWindow` seam, render-thread output lifecycle, `HistoryRing` reserve/commit, dead `AnalyzerProbe` removal), and fix recording-stop `DXGI_ERROR_INVALID_CALL` and infinite video-import hangs.

**Spec:** `docs/superpowers/specs/2026-12-01-phase1-track1-dod-and-fixes-design.md`

---

## Atomic Steps

- [ ] **Step 1: Remove `AnalyzerProbe.cs`, extract `IMonitorWindow` seam, add DXGI association & P/Invoke arch guard**
  - Files:
    - Delete `src/OpenVJ.Desktop/AnalyzerProbe.cs`
    - `src/OpenVJ.Platform.Contract/IMonitorWindow.cs` (`Handle`, `Size`, `IDisposable`)
    - `src/OpenVJ.Platform.Contract/IPlatformRig.cs` (`CreateMonitorWindow(int x, int y, int width, int height)`)
    - Move `src/OpenVJ.Desktop/MonitorWindow.cs` -> `src/OpenVJ.Platform.Win/WindowsMonitorWindow.cs` (implement `IMonitorWindow`)
    - `src/OpenVJ.Platform.Win/WindowsPlatformRig.cs` (`CreateMonitorWindow`)
    - `src/OpenVJ.Platform.Win/Rendering/D3D12Swapchain.cs` (`factory.MakeWindowAssociation(hwnd, ...)` with `DXGI_MWA_NO_WINDOW_CHANGES` / `IgnoreAll` in `Initialize`)
    - `src/OpenVJ.Desktop/MainWindow.axaml.cs` (switch `_monitorWindow` field/creation to `IMonitorWindow` via `_session` / `IPlatformRig` — keep `CreateWindow` / `Dispose` on UI thread)
    - `tests/OpenVJ.Tests/ArchitectureTests.cs` (add test forbidding `[DllImport]` / `[LibraryImport]` methods in `OpenVJ.Desktop`)
    - Update any test doubles implementing `IPlatformRig` in `tests/`
  - Verify: `dotnet build OpenVJ.sln -c Debug --nologo` and `dotnet test tests/OpenVJ.Tests --filter "FullyQualifiedName~ArchitectureTests" -c Debug --nologo`

- [ ] **Step 2: `HistoryRing` reserve-before-commit (`ReserveWriteSlot` / `CommitWrite`) & failure regression test**
  - Files:
    - `src/OpenVJ.Platform.Win/Rendering/HistoryRing.cs` (replace `Advance()` with `[Query] ReserveWriteSlot()` and `[Command] CommitWrite()`; update XML doc comments)
    - `src/OpenVJ.Platform.Win/Rendering/SkiaRenderBackend.cs` (`CommitHistory` calls `ReserveWriteSlot()`, verifies target slot, executes `DrawScaled` + `MarkWritten`, and calls `CommitWrite()` only after success)
    - `tests/OpenVJ.Tests.Windows/Rendering/HistoryRingTests.cs` (test normal wrap-around and verify that a failed/aborted copy leaves `_head`, `_count`, and `TrySlotFor(1..N)` unchanged)
  - Verify: `dotnet test tests/OpenVJ.Tests.Windows --filter "FullyQualifiedName~HistoryRing" -c Debug --nologo`

- [ ] **Step 3: Move `IMonitorOutput` creation, coalesced resize & `await Detach` onto `RenderLoop`**
  - Files:
    - `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` (add frame-boundary output command queue for `Attach`/`Detach`, packed `Interlocked.Exchange` coalescing `ResizeOutputWindow`, render-thread `CreateMonitorOutput` + `output.Dispose()`, `finally` drain completing every pending `TaskCompletionSource`, and remove `_monitorGate`)
    - `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (`AttachMonitorAsync`/`DetachMonitorAsync`, `AttachOutputWindowAsync`/`DetachOutputWindowAsync`, non-blocking `ResizeOutputWindow`, `CreateMonitorWindow` passthrough, and shutdown sequence ensuring `RenderLoop.Stop()` completes before `IMonitorWindow.Dispose()`)
    - `src/OpenVJ.Desktop/MainWindow.axaml.cs` (non-blocking `await Detach*Async` before `IMonitorWindow.Dispose()`; explicit `OnClosing` order: stop/dispose session first so `RenderLoop.Stop()` drains outputs, then dispose `_monitorWindow` / `_outputWindow`)
    - `tests/OpenVJ.Tests.Windows/` (tests for coalesced resize and `RenderLoop.Stop()` draining queued output `TaskCompletionSource`s without deadlock)
  - Verify: `dotnet build src/OpenVJ.Host.Win -c Debug --nologo` and `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo`

- [ ] **Step 4: Fix recording stop cleanup (`DXGI_ERROR_INVALID_CALL`) & `IDXGIKeyedMutex` ownership audit**
  - Files:
    - `src/OpenVJ.Platform.Contract/IVideoEncoder.cs` (add optional render-thread GPU cleanup hook / `Action? TakeRenderCleanup()` or `StopAndTakeCleanup()` so `Stop()` never touches `IEngineRenderBackend` off the render thread)
    - `src/OpenVJ.Platform.Win/Encode/H264HardwareEncoder.cs` (explicit `_renderOwned` / `_encoderOwned` flags per `SharedSlot` so `ReleaseSync` never runs without a matching `AcquireSync`; split encoder-side D3D11/MFT release from render-side `RenderTexture`/`RenderMutex` release; capture method/stack site + HRESULT in `FirstFailure`/`FinalizeFailure`)
    - `src/OpenVJ.Platform.Win/Capture/D3D11On12Bridge.cs` (`CopyEncoderSurfaceToShared` exact sequence: `AcquireWrappedResources` -> `CopyResource` -> `ReleaseWrappedResources` in `finally` -> `_context11.Flush()`)
    - `src/OpenVJ.Platform.Win/Encode/WindowsVideoEncoder.cs` (step 2 drains worker/MFT/muxer; step 3 queues `_backend.FlushSynchronous()`, `_backend.ReleaseTexture(_target)`, `_surface.Dispose()`, and render-side `SharedSlot` disposal onto `RenderLoop`)
    - `src/OpenVJ.Desktop/Rendering/RenderLoop.cs`, `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (strict 3-step `StopRecording`/`StopRecordingAsync` + `finally` drain in `RenderLoop.Run()`)
    - `tests/OpenVJ.Tests.Windows/` (regression tests for `SharedSlot` mutex state / unacquired release safety and `RenderLoop` encoder cleanup drain)
  - Verify: `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo` and live `OPENVJ_RECORD_SECONDS=5` + `OPENVJ_HW_ENCODE_TEST=1`

- [ ] **Step 5: Async non-blocking video import (`OpenFileAsync`), HW -> SW timeout fallback & dedicated bridge ownership**
  - Files:
    - `src/OpenVJ.Platform.Contract/ICaptureRig.cs` (replace `CreateFileSource` with `CreateFileSourceAsync(string path, bool offline, bool startPaused, CancellationToken cancellationToken)`)
    - `src/OpenVJ.Platform.Win/Decode/MfVideoFileSource.cs` (add software reader fallback mode without `D3D_MANAGER` / hardware transforms; ensure `StartAsync`/`DecodeLoop` fails cleanly instead of stalling indefinitely)
    - `src/OpenVJ.Platform.Win/Capture/WindowsCaptureRig.cs` (dedicated per-source `D3D11On12Bridge` disposed with the source instead of shared `_fileBridges` across switches; 3.5 s HW open timeout -> automatic 4 s SW fallback; safe continuation cleanup on late/cancelled tasks)
    - `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (`OpenFileAsync`, `_activeFileOpenCts`, `_fileOpenGeneration`, continuation disposing stale sources & observing exceptions; `RenderFileAsync` and `OPENVJ_OPEN_FILE` updated to single async path)
    - `src/OpenVJ.Desktop/MainWindow.axaml.cs` (non-blocking `await OpenVideoFileAsync`, loading/failure hint)
    - `tests/OpenVJ.Tests/` + `tests/OpenVJ.Tests.Windows/` (tests for cancellation/supersede generation guard, HW timeout -> SW fallback, and no shared-bridge interference)
  - Verify: `dotnet test tests/OpenVJ.Tests -c Debug --nologo` and `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo`

- [ ] **Step 6: `TimeProvider` migration + `IFramePacer` (§4.3) and §15.1 HUD metrics (`MaskAge`, `DroppedFrames`, `EventToPixel`)**
  - Files:
    - `src/OpenVJ.Control/Commands/FrameCommand.cs`, `src/OpenVJ.Control/Commands/CommandQueue.cs` (optional `long EnqueuedTimestamp = 0`, `CommandQueue(TimeProvider? timeProvider = null)` stamping `EnqueuedTimestamp` via `_time.GetTimestamp()`)
    - `src/OpenVJ.Desktop/Rendering/IFramePacer.cs` (`SystemFramePacer` preserving exact sub-ms pacing via `time.TimestampFrequency` / `time.GetElapsedTime(...)`)
    - `src/OpenVJ.Desktop/Rendering/RenderLoop.cs` (replace `Stopwatch` / `Thread.Sleep` with `TimeProvider` + `IFramePacer`; unify `PublishMaskFrame` and `MaskAgeMs`/`MaskAgeFrames` on the same monotonic `TimeProvider` domain; expose `CaptureDroppedFrames`, `FileDroppedFrames`, `MaskDroppedFrames`; track worst-case earliest `EnqueuedTimestamp` per frame and hold last `EventToPixelMs` across idle frames)
    - `src/OpenVJ.Desktop/Rendering/ViewportSession.cs` (inject `TimeProvider` into `CommandQueue` and `RenderLoop`; replace `Stopwatch` and `DateTime.Now` in `StartRecording` / `DefaultRecordingPath`)
    - `src/OpenVJ.Desktop/MainWindow.axaml.cs` (render `mask age`, `drop`, `e2p` in `FormatHud`)
    - `tests/OpenVJ.Tests/Control/CommandQueueTests.cs` and `tests/OpenVJ.Tests/Rendering/` (`FakeTimeProvider` + `FakeFramePacer` determinism, `MaskAge`, and `EventToPixelMs` hold-last-value tests)
  - Verify: `dotnet test tests/OpenVJ.Tests -c Debug --nologo` and `dotnet test tests/OpenVJ.Tests.Windows -c Debug --nologo`

- [ ] **Step 7: Full Windows DoD verification runs, CI core-tests check & audit update**
  - Files:
    - `docs/project-audit-2026-11-29.md` (append Track-1 verification results & measured 1080p60/stress/HUD outputs)
    - `TASK_STATE.md` / `.pi/active-task.md` (updated status)
  - Verify:
    - `dotnet build OpenVJ.sln -c Debug --nologo` and `dotnet build OpenVJ.sln -c Release --nologo`
    - `dotnet test tests/OpenVJ.Tests -c Release --no-build --nologo` and `dotnet test tests/OpenVJ.Tests.Windows -c Release --no-build --nologo`
    - Live runs: `OPENVJ_STRESS=1` + `OPENVJ_METRICS_STDOUT=1`, `OPENVJ_RECORD_SECONDS=5` (at 1080p60), `OPENVJ_HW_ENCODE_TEST=1`
    - Commit updated audit/state cleanly onto `feat/phase1-mvp` (push only on explicit user confirmation).
