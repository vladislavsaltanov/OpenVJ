## Target

Add macOS parity for the OpenVJ desktop application: `net10.0-macos` host, Metal/Skia render backend, AVFoundation capture, Core Audio/CoreMIDI adapters, CoreML inference, VideoToolbox encoding, and later CMIO virtual camera.

## Dependents (23+ Windows-coupled source files)

- `src/OpenVJ.Desktop/OpenVJ.Desktop.csproj`: currently `net10.0-windows`; references `OpenVJ.Platform.Win`, Vortice and SkiaSharp.Direct3D.Vortice.
- `src/OpenVJ.Desktop/Program.cs`: Win32 rendering/composition options.
- `src/OpenVJ.Desktop/ViewportHost.cs`: Win32 child HWND and user32 interop.
- `src/OpenVJ.Desktop/MainWindow.axaml.cs`: Win32 power/session hooks and concrete `ViewportSession`.
- `src/OpenVJ.Desktop/Rendering/D3D12Swapchain.cs`: DXGI/D3D12 device, queue, fence and swapchain.
- `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs`: D3D12-specific `GRContext`, render targets and external texture wraps.
- `src/OpenVJ.Desktop/Rendering/ViewportSession.cs`: constructs Windows GPU/capture/encode objects directly.
- `src/OpenVJ.Desktop/Rendering/RenderLoop.cs`: depends on concrete `D3D12Swapchain` and `SkiaRenderBackend`.
- `src/OpenVJ.Desktop/Rendering/RenderFrameContext.cs`, `StressChain.cs`, `SceneRenderer.cs`: concrete backend types reduce portability.
- `src/OpenVJ.Platform.Win/**`: Media Foundation, D3D11on12, WASAPI and WinMM adapters require macOS counterparts.
- `src/OpenVJ.Inference/OpenVJ.Inference.csproj`: DirectML-only ORT package and Windows apartment-state usage.
- `tests/OpenVJ.Tests/OpenVJ.Tests.csproj`: `net10.0-windows` and references Windows desktop/platform projects.
- `.github/workflows/ci.yml`: Windows-only runner.

Reusable without platform rewrite: `OpenVJ.Core`, `OpenVJ.Plugin.Contract`, `OpenVJ.Effects`, `OpenVJ.Audio`, `OpenVJ.Control`, most Avalonia XAML/MVVM, presets, scene/control graph and SkSL catalog.

## Affected Stories

- Phase 0 cross-platform GPU/capture spike.
- Phase 1 macOS MVP parity.
- Phase 2 recording, audio, MIDI Clock and virtual-camera outputs.
- CI/test matrix and release packaging.

No `specs/release-plan.yaml` or epic capsules exist in this repository.

## Test Coverage

- Existing architecture tests protect core ABI quarantine.
- Existing unit/golden tests cover graph, control, presets, effects and pure audio.
- Gap: no macOS runner or macOS platform tests.
- Gap: no Metal/Skia interop tests, AVFoundation capture tests, Core Audio Process Tap tests, CoreMIDI tests or CoreML FP16 divergence tests.
- Gap: current test project cannot run cross-platform because it references Windows hosts.

## Risk: High

The change touches shared rendering/session APIs and more than ten Windows-coupled files; the core is portable, but the imperative shell and platform layer need substantial new implementations.

## Recommended action

Discuss design and add portability seams/tests first. Split shared desktop/session logic from Windows and macOS hosts, introduce platform-neutral swapchain/backend/capture/encode interfaces, then implement macOS behind those seams. Do not start by duplicating `ViewportSession` or `RenderLoop` wholesale.
