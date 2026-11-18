# STEP 2 — GPU viewport without capture (Windows): implementation spec

Target: Avalonia 12 window + child-HWND DXGI flip-model swapchain + `SkiaRenderBackend : IRenderBackend` over D3D12 + `gen.plasma`. No capture, no vcam, no record.

## 0. Verified API surface (Main, reflection probe on installed packages, 2026-11-18 — pre-step COMPLETE)
All signatures below are EXACT, from SkiaSharp 4.157.0 + SkiaSharp.Direct3D.Vortice 4.157.0 (net10.0). Copy this block as the header comment of `D3D12Swapchain.cs`. Contract types in `OpenVJ.Plugin.Contract` MUST NOT change; adapt private call-sites only.
- `static SKRuntimeEffect SKRuntimeEffect.CreateShader(string sksl, out string errors)` (NOT `Create`; on compile SUCCESS the out `errors` is NULL — treat null-or-empty as clean; also `CreateColorFilter`/`CreateBlender`; `BuildShader(sksl)` returns `SKRuntimeShaderBuilder`).
- `SKShader SKRuntimeEffect.ToShader(SKRuntimeEffectUniforms uniforms)` (+ overloads adding `SKRuntimeEffectChildren children`, `SKMatrix localMatrix`).
- `SKRuntimeEffectUniforms`: `ctor(SKRuntimeEffect effect)`; `int Size`; `void Reset()`; `bool Contains(string)`; indexer `this[string name] = SKRuntimeEffectUniform` (`set_Item`/`Add`); `SKData ToData()` — BANNED per frame (trap mono/SkiaSharp#3859); `Dispose()`.
- `SKRuntimeEffectUniform` (struct): implicit conversions from `float`, `ReadOnlySpan<float>`, `SKPoint`, `int`, `SKColor`, `SKMatrix`, ...; `void WriteTo(Span<byte> data)`; `int Size`. => Cache ONE `SKRuntimeEffectUniforms` per shader; write fields via indexer with struct values (blob-backed spans, zero byte[] alloc); ONE `ToShader(uniforms)` per frame.
- `GRD3DBackendContext`: parameterless ctor; `IntPtr Adapter`, `IntPtr Device`, `IntPtr Queue` settable props (feed Vortice COM object pointers).
- `static GRContext GRContext.CreateDirect3D(GRD3DBackendContext backendContext)` (+ overload with `GRContextOptions`).
- `GRBackendRenderTarget ctor(int width, int height, GRD3DTextureResourceInfo d3dTextureInfo)`; `GRD3DTextureResourceInfo`: parameterless ctor; `IntPtr Resource` (ID3D12Resource*), `uint ResourceState/Format/SampleCount/LevelCount/SampleQualityPattern` — wrap the swapchain backbuffer (Format=Rgba8Unorm).
- `static SKSurface SKSurface.Create(GRContext, GRBackendRenderTarget, GRSurfaceOrigin origin, SKColorType colorType)`.

## 1. Project wiring
- `src/OpenVJ.Desktop/OpenVJ.Desktop.csproj`: `TargetFramework net10.0-windows`, `OutputType WinExe`. Add ONLY:
  ```xml
  <PackageReference Include="Avalonia" Version="12.0.5" />
  <PackageReference Include="Avalonia.Desktop" Version="12.0.5" />
  <PackageReference Include="SkiaSharp" Version="4.157.0" />
  <PackageReference Include="SkiaSharp.Direct3D.Vortice" Version="4.157.0" />
  <PackageReference Include="Vortice.Direct3D12" Version="3.8.3" />
  ```
  (`Vortice.DXGI` arrives transitively via Direct3D12 — no direct line; `Avalonia.Themes.Fluent` 12.0.5 was added by Main during the build gate — App.axaml's FluentTheme requires it.) Project refs: `OpenVJ.Plugin.Contract`, `OpenVJ.Effects`.
- `src/OpenVJ.Effects/OpenVJ.Effects.csproj`: `net10.0`, refs `OpenVJ.Plugin.Contract` ONLY. No SkiaSharp/Avalonia here or in Core/Contract (arch test).
- Deviation note (accepted): spec §18 says SkiaSharp 3.x; real line is 4.157.x — take 4.157.x.

## 2. Window hosting
- `src/OpenVJ.Desktop/App.axaml(.cs)`: `class App : Application`; `OnFrameworkInitializationCompleted` opens `MainWindow`.
- `src/OpenVJ.Desktop/MainWindow.axaml(.cs)`: vertical `StackPanel`: `<local:ViewportHost x:Name="Viewport" MinWidth="960" MinHeight="540"/>` + `<TextBlock x:Name="HudLabel"/>` (fps + ms + alloc/frame, 2 Hz update via `Dispatcher.UIThread.Post` from metrics snapshot — UI reads metrics only, never frames).
- `src/OpenVJ.Desktop/ViewportHost.cs`: `sealed class ViewportHost : NativeControlHost`; expose `nint ChildHwnd { get; private set; }`, event `Action<nint,int,int>? Ready`.
  - `protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)`: `CreateWindowEx(WS_EX_NOREDIRECTIONBITMAP, "STATIC", "", WS_CHILD|WS_VISIBLE, 0,0,w,h, parent.Handle, ...)` via CsWin32/PInvoke; return `new PlatformHandle(hwnd,"HWND")`; raise `Ready`. Size = current `Bounds`.
  - `protected override void DestroyNativeControlCore(IPlatformHandle control)`: `DestroyWindow`; `ChildHwnd = 0`.
  - `OnSizeChanged` → `MoveWindow(ChildHwnd, ...)` + `Swapchain.Resize(w,h)`.
- ACCEPT: window shows, child HWND visible inside layout, resize repositions without crash.

## 3. GPU bootstrap — `src/OpenVJ.Desktop/Rendering/D3D12Swapchain.cs`
- `sealed class D3D12Swapchain : IDisposable`: ctor `(nint hwnd, int w, int h)`.
  - `D3D12CreateDevice(null, FeatureLevel.Level_11_0)` (Vortice); one direct `ID3D12CommandQueue`; `CreateDXGIFactory2(0)`; `factory.CreateSwapChainForHwnd(queue, hwnd, swapDesc, null, out swapchain)` with `BufferCount=3`, `Format=Rgba8Unorm`, `SwapEffect=FlipDiscard`, `SampleDesc=(1,0)`, `AlphaMode=Unspecified`.
  - Tearing (`AllowTearing`) optional: query `factory5.CheckFeatureSupport(AllowTearing)`; if absent, present with sync-interval 1. Present path MUST work without tearing (Win10 compat).
  - Per-frame fence: `ID3D12Fence`, `fenceValue` monotonic; `Signal` on queue after present-commands, `WaitForFenceValue(n-2)` before reusing buffer (never read in-flight buffer). `GetCurrentBackBuffer() -> ID3D12Resource`; `Resize(w,h)` → wait-idle + `swapchain.ResizeBuffers`.
- ACCEPT: 3-buffer flip swapchain presents, no `InvalidArg` on Win10 path (tearing off), resize green.

## 4. Backend — `src/OpenVJ.Desktop/Rendering/SkiaRenderBackend.cs : IRenderBackend`
- Exact contract signatures (implement as-is): `CreateTexture(int,int,TexturePixelFormat)`, `ReleaseTexture(GpuTextureRef)`, `CompileShader(string,ShaderLanguage,ReadOnlySpan<UniformField>)`, `BeginFrame()`, `EndFrame(IRenderContext)`, `Present(GpuTextureRef,OutputTargets)`, `Dispose()`.
- `GRContext` over D3D12: build `GRD3DBackendContext` from swapchain device/queue (fields per §0 finding); `GRContext.CreateDirect3D(backendCtx)`. Wrap current backbuffer each frame: `GRBackendRenderTarget(w,h,sampleCount:0,stencilBits:8, backendTexInfo)` → `SKSurface.Create(grCtx, backendRT, GRSurfaceOrigin.BottomLeft, SKColorType.Bgra8888)`. Only `Preview` target honored in STEP 2 (`Record`/`Vcam` ignored).
- O(1) slot table: `Dictionary<int,Entry> _slots + Stack<int> _free; int _next = 1;` `Entry { SKSurface? Surface; SKImage? Image; int W,H; TexturePixelFormat Fmt; bool IsTemp, IsBackbuffer; }` Slot 0 reserved-invalid. `CreateTexture` → persistent `SKSurface.Create(grCtx, new SKImageInfo(w,h))`; `ReleaseTexture` → dispose + push SlotId to `_free`. `GpuTextureRef(SlotId, (nint)slotId, w,h,fmt)` — NativeHandle carries SlotId echo only (no Skia types cross the contract).
- `CompileShader`: `key = StableHash(shaderSource) ^ Hash(layout)`; `Dictionary<long, CompiledSkShader>`; compile once via `SKRuntimeEffect.Create`; store source-hash + `UniformField[]` copy.
- `BeginFrame() -> IRenderContext` returns `RenderFrameContext`; `EndFrame(ctx)` releases all frame-rented temps (see §5), flushes `grCtx`, submits D3D12 queue; `Present(frame, targets)` presents swapchain when `targets & Preview != 0`.
- ACCEPT: dictionary lookup per DrawShader O(1); no Skia types in public signatures; double-`ReleaseTexture` is no-op, never throws.

## 5. Frame context — `src/OpenVJ.Desktop/Rendering/RenderFrameContext.cs : IRenderContext`
- Exact signatures: `GetHistoryFrame(int)`, `GetMaskTexture()`, `RentTempTexture(int,int,TexturePixelFormat=Rgba8)`, `DrawShader(ICompiledShader,GpuTextureRef,ReadOnlySpan<byte>)`, `Blit(GpuTextureRef,GpuTextureRef,BlendMode=Normal)`.
- STEP 2 stubs: `GetHistoryFrame` → invalid ref (no history ring until Phase 1); `GetMaskTexture` → shared white 1×1 `GpuTextureRef` created once in backend ctor. `RentTempTexture` → backend pool keyed `(w,h,fmt)`: `List<GpuTextureRef>` free-list per key + `List<GpuTextureRef>` frame-rented; `EndFrame` returns rented to free-lists (no dispose). Size mismatch never reuses.
- `DrawShader`: cast `ICompiledShader→CompiledSkShader`; `SKPaint { Shader = compiled.Build(uniformBlock), IsAntialias=false }`; `surface.Canvas.DrawRect(0,0,w,h,paint)`; paint disposed per call via `using` (paint is stack-cheap, shader cached). `Blit`: `DrawImage(srcImage, dstRect, paintWithBlend)`; `BlendMode` map: Normal→SrcOver, Add→Plus, Screen→Screen, Multiply→Multiply, Difference→Difference, Overlay→Overlay, AlphaOver→SrcOver.
- ACCEPT: pool hit steady-state (no surface alloc after warmup); unknown `SlotId` → `ArgumentException`, never AV.

## 6. Uniform-blob cache — `src/OpenVJ.Desktop/Rendering/CompiledSkShader.cs : ICompiledShader`
- `sealed class CompiledSkShader : ICompiledShader { SKRuntimeEffect Effect; UniformField[] Layout; byte[] Blob; bool[] Dirty; }`
- Instance method `void WriteField(string name, ReadOnlySpan<byte> value)`: memcmp first, `Buffer.BlockCopy` only on difference; tracks per-field dirty flags.
- `SKShader Build()`: per frame exactly ONE `Effect.ToShader(uniforms)` where `uniforms` is the CACHED per-shader `SKRuntimeEffectUniforms` instance (created once). Fields push via `uniforms[name] = SKRuntimeEffectUniform` implicit-conversion structs over blob-backed spans. `ToData()` and `Children.ToArray()` are NEVER called per frame (trap mono/SkiaSharp#3859; both allocate).
- `gen.plasma` layout (12 B used, 16 B blob): `iTime Float @0/4`, `iResolution Vec2 @4/8`. Per frame only `iTime` bytes rewrite (4 B memcmp+copy).
- ACCEPT: steady-state alloc §9 probe `< 2 KB/frame`; param change every frame still green.

## 7. Effect — `src/OpenVJ.Effects/GenPlasmaEffect.cs`
- `const string SkSl = @"uniform float iTime; uniform float2 iResolution; half4 main(float2 p){ float2 uv=(p/iResolution)*2.-1.; float v=sin(uv.x*4.+iTime)+sin(uv.y*3.-iTime*1.3)+sin((uv.x+uv.y)*2.+iTime*.7); v/=3.; half3 c=half3(sin(v*3.14),sin(v*3.14+2.1),sin(v*3.14+4.2))*.5+.5; return half4(c,1.); }";`
- `sealed class GenPlasmaEffect : IEffect { Id="gen.plasma"; Title="Plasma"; Category=Generator; Params=[EffectParam("speed",Float,"Speed",1f,0,4)] }` + `Create(host) → new Instance(this)`.
- `sealed class Instance : IEffectInstance`: `HistoryFramesRequired=0`, `RequiresPersonMask=false`; `Initialize(in FrameInfo)` stores size; `Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)`: packs `iTime=(float)ctx.TimeSeconds*speed + iResolution=(w,h)` via `WriteField` equivalent (span writes into caller-owned 16 B stack buffer → `DrawShader(shader, dst, blob)`); lazily compiles shader once via a `Func<string,ShaderLanguage,UniformField[],ICompiledShader>` passed in ctor (keeps Skia out of Effects).
- ACCEPT: `IEffectHost.SupportsShaderLanguage(SkSl)` checked in `Create`; animated gradient renders full-viewport.

## 8. Frame loop + threading — `src/OpenVJ.Desktop/Rendering/RenderLoop.cs`
- `sealed class RenderLoop : IDisposable`: ctor `(D3D12Swapchain, SkiaRenderBackend, GenPlasmaEffect.Instance, Action<FrameMetrics> onMetrics)`; `Start()/Stop()`; own `Thread(IsBackground, SingleThreadedApartment? no — MTA)` running: `BeginFrame → instance.Process → Present(Preview) → EndFrame`; pacing = blocking `swapchain.Present(1,0)` vsync (60 fps); `Stop()` signals `ManualResetEvent`, `Join(2000)`, then disposes backend→GRContext→swapchain on window `Closing` (order: stop thread, dispose loop, destroy HWND).
- `readonly record struct FrameMetrics(double Fps, double MsAvg, double MsP95, long AllocBytesPerFrame)`; ring of last 120 frame times (`Stopwatch`); `onMetrics` invoked ≤2 Hz; UI label update only.
- ACCEPT: UI thread never calls backend/context methods (grep `SkiaRenderBackend|IRenderContext` in `*.axaml.cs` returns nothing); close → clean exit, no device-removed crash.

## 9. Verification (runnable on RTX 3060 Ti machine)
- `dotnet build OpenVJ.sln` 0 errors; `dotnet test` green. New tests go into the EXISTING `tests/OpenVJ.Tests` project (already net10.0-windows, already references Desktop + Effects — do NOT create a new test project, do NOT touch the sln):
  - `tests/OpenVJ.Tests/Rendering/GenPlasmaSkSLTests.cs` (headless, CI-safe): `SKRuntimeEffect.CreateShader(GenPlasmaEffect.SkSl, out var err)` compiles with empty errors (validates SkSL without a GPU); blob-cache WriteField semantics (identical bytes => no copy/no dirty flag; changed bytes => blob updated).
  - Live-GPU allocation assert (warm 120 frames, measure 600, avg < 2048 B/frame) lives ONLY in `AllocationProbe.cs` + the HUD readout (manual dev-machine run) — NOT in xunit: CI runners have no reliable D3D12. Record the measured number in `.pi/active-task.md` when STEP 2 closes.
- `src/OpenVJ.Desktop/Rendering/AllocationProbe.cs`: `static long MeasureAvg(Action frame, int warmup=120, int n=600)` using `GC.Collect(); GC.WaitForPendingFinalizers();` then `long b0=GC.GetAllocatedBytesForCurrentThread(); loop n; return (GC.GetAllocatedBytesForCurrentThread()-b0)/n;` HUD shows same number live.
- Manual: `dotnet run --project src/OpenVJ.Desktop` → animated plasma + HUD `60 fps ~x.x ms ~y B/f`; `grep -rn "ReadPixels\|Marshal.Copy\|GetPixels" src/OpenVJ.Desktop src/OpenVJ.Effects` → 0 hits (DoD-1 partial: no CPU copies on this path; full PIX/Instruments proof deferred to STEP 3 capture rig).
- Honest scope: middle-class path only. UHD-620 budget (≤28 ms) NOT measurable here — report fps/ms, do not claim DoD-2. F9 HUD deferred to Phase 1 (label suffices in STEP 2).

## 10. Risks / open questions
- `GRD3DBackendContext` exact fields (device vs queue vs factory ownership) — confirm locally (§0); wrong wrap = black screen, not crash: fallback check is non-null `SKSurface` after first wrap, log + exit code 42.
- Swapchain `AlphaMode`/`ColorSpace`: start `Unspecified`/sRGB; HDR off. DPI: child HWND uses physical px from `VisualRoot.RenderScaling`; mismatch = stretched image only.
- SkiaSharp 4.157 vs spec "3.x" — accepted deviation (§1). `AllowTearing` absent → vsync present (fine). Multi-GPU (RTX + Radeon iGPU): `D3D12CreateDevice(null)` picks default adapter; wrong-GPU shows but runs — adapter logging required, selection UI deferred.
