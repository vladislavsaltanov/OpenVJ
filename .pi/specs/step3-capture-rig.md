# STEP 3 — Zero-copy capture, Windows path (NV12 -> RGB)

Target: camera frames enter the STEP 2 slot universe with no CPU pixel copies.
MF camera path compiles and is pool-correct; it live-verifies only when hardware
exists (no camera on this machine). Daily driver is a synthetic NV12 source on
the IDENTICAL D3D11 pool path. No UI changes except HUD source label.

## 0. Verified pre-steps (Main, reflection probes + CsWin32 build probe, 2026-11-18 — COMPLETE)

- P0 (wiring, CORRECTED by Main audit): `src/OpenVJ.Core` does NOT yet reference
  Contract — ADD ProjectReference `OpenVJ.Core -> OpenVJ.Plugin.Contract` (VideoFrame
  carries GpuTextureRef + contract color enums; quarantine restricts
  SkiaSharp/Avalonia refs only, project refs are fine). ADD ProjectReference
  `OpenVJ.Desktop -> OpenVJ.Core` (RenderLoop consumes IVideoSource).
  `src/OpenVJ.Platform.Win` ALREADY EXISTS (csproj-only, already in sln — no sln
  change): add packages + ProjectReferences to Core + Contract there.
- P1 VERIFIED — the 11On12 bridge is PURE Vortice (no CsWin32 for it); package
  Vortice.Direct3D11 3.8.3 ships namespace `Vortice.Direct3D11on12`:
  - `Apis.D3D11On12CreateDevice(IUnknown existingD3D12Device, DeviceCreationFlags,
    FeatureLevel[], IUnknown[] commandQueues, uint nodeMask, out ID3D11Device,
    out ID3D11DeviceContext, out FeatureLevel)`.
  - `ID3D11On12Device`: `CreateWrappedResource(IUnknown d3d12Resource, ResourceFlags,
    ResourceStates inState, ResourceStates outState)` + generic `CreateWrappedResource<T>(
    ..., out T resource11)`; `AcquireWrappedResources(ID3D11Resource[])`;
    `ReleaseWrappedResources(ID3D11Resource[])`.
  - `ID3D11On12Device2` (QI from the device): `UnwrapUnderlyingResource(
    ID3D11Resource resource11, ComObject commandQueue)` + generic `out T resource12`.
  - `ID3D11On12Device1`: `GetD3D12Device()`.
- P2 VERIFIED — Skia planar wrap surface (SkiaSharp 4.157.0):
  - `GRBackendTexture ctor(int width, int height, GRD3DTextureResourceInfo info)`.
  - `SKImage.FromTexture(GRContext, GRBackendTexture, GRSurfaceOrigin, SKColorType,
    SKAlphaType)` — use this overload; do NOT pass a releaseProc (the pool owns
    the textures, Skia must not release them).
  - Y plane color type: `SKColorType.R8Unorm` (Gray8 exists too; R8Unorm is the modern
    fit); UV plane: `SKColorType.Rg88`. DXGI: R8_UNORM=61, R8G8_UNORM=63, NV12=45.
  - Children: `SKRuntimeEffectChildren` indexer `set_Item(string, SKShader)` — cache
    ONE children instance per CompiledSkShader (uniforms pattern), NEVER `ToArray()`.
  - `GRD3DTextureResourceInfo.ResourceState` for sampled planes: start with the state
    the 12-side hands back (PIXEL_SHADER_RESOURCE = 0x80); black-texture symptom ->
    adjust live (documented risk §8).
- P3 VERIFIED with ONE EMPIRICAL CORRECTION — the documented `MFEnumDeviceSources` order
  (attrs, count, array) is wrong on this MF build: it returns S_OK with a heap pointer landing in
  the count slot. The native order is **(attrs, array, count)** — cross-checked by calling both
  orders and reading the raw values (swapped run: count=1, array=valid heap pointer; as-documented
  run: count=0xB375E6B0 = pointer bits). The hand-declared import in MfCameraSource uses the
  corrected order and says so in a comment. Everything else generated cleanly over ALL §6
  NativeMethods.txt
  entries (`Windows.Win32.PInvoke` resolves; build 0 errors; generation is in-memory,
  no obj files). MF camera surface is the ONLY CsWin32 consumer.

## 1. Topology decision (settles §5.2 wording)

Single-device universe via D3D11On12 bridge over the STEP 2 D3D12 device.
MF gets an `ID3D11Device` (`D3D11On12CreateDevice` over our adapter, device,
queue) + `MFStartup` + `IMFDXGIDeviceManager.ResetDevice(d3d11Device)` +
`ID3D10Multithread.SetMultithreadProtected(true)`; Skia keeps consuming
`ID3D12Resource*` on the same memory. No KeyedMutex on this path (fences via
Acquire/ReleaseWrappedResources alternation, §4). Rationale: STEP 2 proved
Ganesh-on-D3D12; a second D3D11 device + NT handles would fork the memory
universe and force planar copies. Fallback F1 (§5) only if P1/P2 fail locally.

## 2. Source abstraction (lives in Core; contracts frozen)

- `src/OpenVJ.Core/Capture/IVideoSource.cs`: `SourceInfo Info { get; }`,
  `Task StartAsync(SourceSettings settings, CancellationToken ct)`,
  `bool TryAcquireLatestFrame(out VideoFrame frame)`,
  `void ReleaseFrame(in VideoFrame frame)` (non-blocking pull, §6.1).
- `src/OpenVJ.Core/Capture/VideoFrame.cs`: `readonly record struct VideoFrame(
  GpuTextureRef Texture, long FrameIndex, double TimestampSeconds,
  ColorMatrix Matrix, ColorRange Range, int PixelWidth, int PixelHeight)`.
  Reuses contract `ColorMatrix/ColorRange`; `Texture` is converted Rgba8.
- Deviation APPROVED by Main 2026-11-18: add `Rg8` to contract
  `TexturePixelFormat` for the UV plane slot (enum is NOT ABI-final until
  Phase 3, §14). Fallback stays valid if P2 rejects planar wrap: keep plane
  wraps backend-private, no enum change.
- Invariants: every acquired frame is released exactly once; pool depth 3-4
  absorbs camera/render FPS mismatch; unknown `SlotId` release is a no-op.

## 3. Bridge + pool (`src/OpenVJ.Platform.Win/Capture/`)

- `D3D11On12Bridge.cs`: `sealed class D3D11On12Bridge : IDisposable`.
  Ctor takes `D3D12Swapchain`-compatible `(nint adapter, device, queue)`.
  Owns: wrapped NV12 pool (`ID3D11Texture2D`, tight `width x height`, N=4),
  paired tight Y (`R8`) + UV (`R8G8`, deviation §2) wrapped textures per entry,
  `ID3D11DeviceContext`, fence handshake. Methods:
  `int PublishEntry()`, `void CopyPlanesGpu(int entry)` (box-limited
  `CopySubresourceRegion` plane0->Y, plane1->UV, absorbs `stride != width`),
  `nint YResource(int entry)`, `nint UvResource(int entry)`,
  `void BeginD3D11(int entry)` (=AcquireWrappedResources),
  `void EndD3D11(int entry)` (=ReleaseWrappedResources), teardown
  `UnwrapUnderlyingResource` per wrapped resource before device dispose.
- Entry states `Free -> Writing -> Ready -> Reading -> Free`; render side only
  ever sees `Ready`; capture overwrite of `Ready` counts a drop, never leaks.
- Comment style: English, signal-only (`// signal: ...` explains why).

## 4. Sources

- `MfCameraSource.cs : IVideoSource`: `MFEnumDeviceSources` (video-capture),
  first device -> `MFCreateSourceReaderFromMediaSource`, `SetCurrentMediaType`
  NV12 (`MFVideoFormat_NV12`, negotiated size/fps), `SetCurrentMediaType`
  + `IMFDXGIDeviceManager` so samples arrive as D3D11 textures. Capture loop
  on its own MTA thread: blocking `ReadSample` -> `BeginD3D11` ->
  `CopyPlanesGpu` -> `EndD3D11` -> publish newest (overwrite = drop counted).
  No device found -> throw `NoCameraException`; caller degrades to synthetic.
- `SyntheticNv12Source.cs : IVideoSource`: same pool, same `CopyPlanesGpu`
  path; pattern written via `Map/Unmap` (`D3D11_MAP_WRITE_DISCARD`) on the
  NV12 texture: sliding luma ramp + 4 corner markers (white TL, black BR,
  mid-gray others) + 1px frame-counter bar. 1280x720 default, driven by
  `TimeProvider` (FakeTimeProvider in tests).
- Zero-copy note (DoD honesty): `Map/Unmap` in the SYNTHETIC writer is data
  prep upstream of the GPU path, not a frame-pipeline CPU copy; it is the one
  documented `grep` exception (§7).

## 5. NV12 -> RGB conversion — F1 PROMOTED TO PRIMARY (empirical, 2026-11-18)

The SkSL path was implemented first and is now REMOVED: verification on this machine proved
Skia-D3D12 (Ganesh) cannot texture `DXGI_FORMAT_R8G8_UNORM`. `SKImage.FromTexture` returns null for
every Rg88 wrap (tested 640x360 and 1280x720; the R8 luma wrap works, so the limit is the two-channel
format, not the wrap plumbing). No chroma plane => no planar SkSL CONV on this stack.

**Primary now = F1: hardware `ID3D11VideoProcessor` (VideoProcessorBlt), NV12 -> R8G8B8A8.**
- Owned by `D3D11On12Bridge` (Platform.Win): one `ID3D11VideoDevice` + `ID3D11VideoContext` QI'd from
  the 11on12 device; one enumerator/processor created for the fixed pool geometry (720p, BT.601,
  limited->full RGB via `VideoProcessorSetStreamColorSpace` / `SetOutputColorSpace`).
- The processor CANNOT render into an 11on12-wrapped resource: output views require
  `BindFlags.RenderTarget` and wrapped resources cannot carry it (`CreateVideoProcessorOutputView`
  returns E_INVALIDARG — verified for wrapped RGBA and for bind-less pure D3D11 RGBA; a
  RenderTarget-bound pure D3D11 texture is accepted). So each entry blits into a shared plain
  D3D11 RT target, then a same-queue `CopySubresourceRegion` copies it into the wrapped RGBA plane
  Skia samples. Both stay on the GPU.
- Removed with the SkSL path: `OpenVJ.Effects/Nv12ToRgbEffect.cs`, the `CompiledSkShader` children
  API (`BindChild`/`UnbindChildren`), `SkiaRenderBackend.ConvertNv12`, `TexturePixelFormat.Rg8` (the
  approved enum addition was revoked once the planar path died), and the three tests that pinned
  them (`Nv12ToRgbSkSLTests`, `CompiledSkShaderChildrenTests`, `ColorMatrixReferenceTests`).
- Frame contract simplified back to ONE texture: `VideoFrame(Texture, FrameIndex, TimestampSeconds,
  Matrix, Range, PixelWidth, PixelHeight)` — the planar `Luma`/`Chroma` split is gone.
- Desktop seam: `SkiaRenderBackend.CreateExternalTexture` accepts Rgba8 only;
  `BlitExternal(source, destination)` draws a cached external wrap into a slot (a plain `Blit` cannot
  resolve external slots).
- `RenderLoop` frame pass = `BlitExternal(WrapPlane(frame.Texture), _frameTexture)`.

Measured with this path (RTX 3060 Ti, synthetic 720p source): 144 fps vsync, 6.79-6.94 ms,
**128 B/frame** (budget 2048).

## 6. Packages + NativeMethods

- `OpenVJ.Platform.Win.csproj`: `Microsoft.Windows.CsWin32` 0.3.333
  (`PrivateAssets=all`), `Vortice.Direct3D11` 3.8.3 (+D3D12 transitively).
- `NativeMethods.txt` (P3 verifies): `D3D11On12CreateDevice`,
  `MFCreateDXGIDeviceManager`, `MFStartup`, `MFShutdown`,
  `MFCreateAttributes`, `MFCreateSourceReaderFromMediaSource`,
  `MFEnumDeviceSources`, plus the §0 interface/GUID set.

## 7. Verification (this machine: RTX 3060 Ti, no camera)

- `dotnet build OpenVJ.sln` 0 errors; `dotnet test` green (all new tests in
  existing `tests/OpenVJ.Tests`, no new test project, no sln churn).
- Headless: pool state-machine tests (double-release no-op, overwrite-drop
  without leak, stride-box math); `Nv12ToRgb` SkSL compiles (`CreateShader`
  errors empty); CPU reference of §5 constants: limited-601 `(16,128,128)->0`,
  `(235,128,128)->1`, full-range `(0,128,128)->0`; 709 one spot value.
- Live (synthetic 720p): full-viewport pattern, corner markers correct,
  motion visible; 144 fps / ~6.9 ms preserved; HUD `+ SYN 720p dN`;
  alloc probe still `< 2 KB/frame`; `grep -rn ReadPixels|Marshal.Copy|
  GetPixels src/OpenVJ.Desktop src/OpenVJ.Platform.Win` hits ONLY the
  synthetic `Map/Unmap` writer.
- MF camera path: compiles, pool-correct, `NoCameraException` -> synthetic;
  live verification DEFERRED until hardware exists (state in report).
- Per-section ACCEPT lines above are the coder's checklist; any deviation is
  a flagged report item, not a silent substitution.

## 8. Risks

MTA/MF apartment (all MF calls on the capture thread; `MFStartup/
MFShutdown` paired with bridge lifetime); 11On12 lifetime (strict
Acquire/Release alternation, `UnwrapUnderlyingResource` before device
dispose, 2 s bounded fence waits per STEP 2); stride (`stride != width`
absorbed by box copies + tight Y/UV); camera absence (synthetic is the
graded path); `Rg8` deviation pending Main approval (fallback keeps planes
backend-private).
