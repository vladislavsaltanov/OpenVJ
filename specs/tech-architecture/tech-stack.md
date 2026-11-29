# Project Context

## Stack

- Runtime: .NET 10; pure core projects target `net10.0`, Windows hosts/tests target `net10.0-windows`.
- UI: Avalonia 12.0.5, XAML/MVVM; native child HWND hosts the video viewport.
- Render: SkiaSharp 4.157.0 over a D3D12 device/queue through `SkiaSharp.Direct3D.Vortice`.
- Capture/interop: Media Foundation and D3D11on12 through CsWin32/Vortice; fixed NV12/RGBA pools.
- Inference: ONNX Runtime DirectML 1.24.4; first-run CPU-vs-DML benchmark with a cached machine profile.
- Audio: WASAPI loopback plus a scalar radix-2 FFT and 12-band analyzer.
- Encoding: Media Foundation SinkWriter, H.264, RGB32 system-memory samples.
- Tests: xUnit; Debug and Release both pass 491 tests on Windows.

## Architecture

- `OpenVJ.Plugin.Contract` defines the plugin/rendering seam with opaque slot-based `GpuTextureRef` values.
- `OpenVJ.Core` owns validated scene/control DAGs, compilation, scheduling, presets and migration.
- `OpenVJ.Effects`, `OpenVJ.Audio`, `OpenVJ.Inference` and `OpenVJ.Control` are platform/UI-free modules.
- `OpenVJ.Desktop` is the imperative shell: Avalonia UI, D3D12 swapchain, Skia backend, render loop and session lifecycle.
- `OpenVJ.Platform.Win` owns Media Foundation capture/decode/encode, WASAPI and WinMM adapters.
- Frame flow: capture/file pull -> RGBA GPU texture -> scene DAG -> optional mask/stress -> preview; recording adds a second GPU pass and CPU readback.
- Control flow: UI commands use an SPSC ring; MIDI is drained and applied on the render thread at the frame boundary.
- The render loop runs on a dedicated MTA thread. UI receives metric snapshots only.

## Conventions (Observed)

- Nullable reference types and implicit usings are enabled globally.
- Core/contract/effects/control/audio/inference avoid Avalonia and SkiaSharp; architecture tests check direct assembly references.
- Scene and preset data are immutable records/collections built through `SceneGraph.Create`.
- Hot paths use spans, preallocated arrays, slot pools and cached shaders/uniform blobs.
- Shader passes use `SKBlendMode.Src`; slot writes invalidate cached image/shader wrappers through `MarkWritten`.
- Degrade-never-fail is implemented with synthetic capture, generator fallback, silent MIDI/audio and optional mask failure.
- Presets use hand-written deterministic JSON and atomic temp-file replacement.

## Signals / Active Considerations

- `DeckPair.StageEdit` and the no-output branch of `SceneEdit.InsertBeforeOutput` omit `ControlEdges`, silently deleting modular wiring on edits.
- The backend has one global history ring; A/B decks do not have independent feedback histories.
- Render-loop teardown waits at most two seconds, then disposes native state even if the render thread is still alive.
- Recording performs a full-frame GPU-to-CPU readback and per-frame MF buffer allocation; this is a documented device workaround but conflicts with the zero-copy invariant.
- Offline render submits mask inference asynchronously and immediately consumes the latest mask, so mask freshness is not deterministic.
- Viewport-session construction blocks the UI thread while camera/mask sources start.
- `GpuTextureRef.NativeHandle` is public in the plugin contract, weakening the intended opaque-handle boundary.
- Authoritative docs still describe a greenfield/`scene/2`/SkiaSharp 3.x state; code is a Windows `scene/3` MVP on SkiaSharp 4.157/D3D12.
- macOS, Android and the NativeAOT virtual-camera implementation are absent; `OpenVJ.VCam.Win` contains only its project file.
- Build emits a high-severity NU1903 advisory for `Microsoft.DotNet.ILCompiler` 10.0.11.

## Verification

- `dotnet build OpenVJ.sln --nologo`: succeeded, 0 errors, 10 warnings.
- `dotnet test OpenVJ.sln --no-build --nologo`: 491 passed, 0 failed, 0 skipped.
- `dotnet build OpenVJ.sln -c Release --nologo`: succeeded, 0 errors, 10 warnings.
- `dotnet test OpenVJ.sln -c Release --no-build --nologo`: 491 passed, 0 failed, 0 skipped.
