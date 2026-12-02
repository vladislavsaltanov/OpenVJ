# Contributing to OpenVJ

Thank you for your interest in **OpenVJ**! Contributions of all kinds are welcome — bug reports, feature ideas, SkSL shaders, performance improvements, documentation, and pull requests.

## Ways to Contribute

- **Report bugs:** Open an issue with clear reproduction steps, your OS/GPU details, and logs or screenshots if applicable.
- **Suggest ideas:** Open a feature request describing the live-performance use case you are trying to solve.
- **Submit Pull Requests:** Fix bugs, add new SkSL effects/generators, improve UI/UX, or help expand platform support.

> **Before starting a large change**, please open an issue first to discuss the design and make sure it fits the architecture.

## Development Setup

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- **Windows 10/11 (x64)** for the full D3D12 / Media Foundation / WASAPI / DirectML stack (core libraries and headless tests are cross-platform `net10.0`).
- *(Optional)* AI person-matting weights (`rvm_mobilenetv3_fp32.onnx`) are not stored in Git. Run `scripts/fetch-mask-model.ps1` to download and verify them locally, or develop with the built-in stand-in model.

### Build & Test
```bash
# Build the full solution in Release mode
dotnet build OpenVJ.sln -c Release

# Run cross-platform core, audio, control, and headless UI tests
dotnet test tests/OpenVJ.Tests -c Release

# Run Windows GPU, Media Foundation, DirectML, and WASAPI integration tests
dotnet test tests/OpenVJ.Tests.Windows -c Release
```

## Architecture & Code Guidelines

To keep OpenVJ fast and maintainable for live shows, please follow these core rules:

1. **Keep the core pure:** `OpenVJ.Core`, `OpenVJ.Control`, `OpenVJ.Effects`, `OpenVJ.Audio`, and `OpenVJ.Inference` must stay free of UI (`Avalonia`) and OS-specific (`Win32`/`DirectX`) dependencies.
2. **Respect the real-time hot path:** Avoid per-frame heap allocations, blocking locks, or synchronous I/O inside `RenderLoop`, `AudioOutputMixer`, `ControlGraphEvaluator`, and shader evaluation paths.
3. **Quarantine platform ABI:** OS-specific APIs belong strictly in `OpenVJ.Platform.*` behind clean interfaces in `OpenVJ.Platform.Contract`.
4. **Write tests:** Add unit or regression tests for new features and bug fixes. Keep `dotnet build OpenVJ.sln -c Release` free of new warnings.
5. **UI consistency:** Use monochrome vector `PathIcon` geometry rather than system emoji glyphs in Avalonia views.

## Pull Request Workflow

1. Fork the repository and create a feature branch from `main` (e.g., `feat/my-shader` or `fix/audio-sync`).
2. Keep commits focused and descriptive.
3. Verify that all relevant tests pass (`OpenVJ.Tests` and, on Windows, `OpenVJ.Tests.Windows`).
4. Open a Pull Request against `main` with a clear summary of what changed and how it was tested.

## Licensing & Attribution

By submitting a contribution (pull request, patch, or code snippet) to OpenVJ, you agree that your contribution will be licensed under the **GNU General Public License v3.0 (`GPL-3.0-only`)**, matching the repository's [`LICENSE`](LICENSE).

All copies and derivative works must preserve original copyright notices and the [`NOTICE`](NOTICE) file.