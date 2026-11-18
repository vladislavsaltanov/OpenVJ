# STEP 4 — ORT person-mask service + budget stress (Windows)

Target: async segmentation publishes an R8 mask on the mask bus; the engine
consumes it (cutout composite); a stress chain of 10 SkSL passes + merge +
cutout proves the frame budget in the HUD.

## 0. Verified facts (Main probes, 2026-11-18 — do not re-derive)

- ORT package: **Microsoft.ML.OnnxRuntime.DirectML 1.24.4** (single package; brings
  the runtime + DML EP + default CPU EP). The plain `Microsoft.ML.OnnxRuntime`
  1.32.0 package has ONLY Azure + CPU EP, and mixing it with the 1.24.4 DML
  package leaves DML unregistered — so the project must reference the DML
  package ALONE.
- Provider names on this stack: `DmlExecutionProvider`, `CPUExecutionProvider`.
  `OrtEnv.Instance().GetAvailableProviders()` lists both. Appending
  "CPUExecutionProvider" by name FAILS on the DML build ("Unknown provider name")
  — CPU is selected by NOT appending any provider.
- **XNNPACK EP does not exist in desktop .NET ORT packages** (spec §4.1 assumes
  it). The benchmark must probe it, record it as unavailable, and compare
  CPU vs DML only.
- Measured on this machine with the stand-in model: default-CPU 9.65 ms/frame
  (104 Hz), DirectML 0.57 ms/frame (1741 Hz). DoD is >= 30 Hz.
- Model: `models/segmentation_standin.onnx` (74K params, I/O
  1x3x256x256 float -> 1x1x256x256 float sigmoid). MediaPipe SS weights are a
  declarative resource per spec §8.2 and drop in without code changes.
- Skia CAN texture R8 (verified in step 3: R8 wrap works, R8G8 does not), so the
  mask bus stays a single-channel texture.

## 1. Core — mask bus contract (`net10.0`, no ORT types)

`src/OpenVJ.Core/Inference/IMaskSource.cs`:

```csharp
public readonly record struct PersonMask(byte[] R8, int Width, int Height, long FrameIndex, double TimestampSeconds);

public readonly record struct MaskBackendInfo(string Provider, double MillisecondsPerFrame, double Hertz, string Note);

public interface IMaskSource : IAsyncDisposable
{
    MaskBackendInfo Backend { get; }
    bool Enabled { get; set; }   // false => no submit, no inference (spec §6.2: no consumers, no cost)
    bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds);
    bool TryAcquireLatestMask(out PersonMask mask);
    long DroppedFrames { get; }
}
```

`src/OpenVJ.Core/Inference/SingleSlotChannel.cs` — a PURE depth-1 mailbox (no
threads, no timers): `bool TryPublish(T item)` (newest wins, counts a drop when
the previous item was never taken), `bool TryTake(out T item)`, `long Dropped`.
Struct-generic, allocation-free in steady state. Unit-testable headlessly.

## 2. Inference — `src/OpenVJ.Inference` (net10.0)

csproj: `Microsoft.ML.OnnxRuntime.DirectML` 1.24.4; ProjectReference
`OpenVJ.Plugin.Contract` + `OpenVJ.Core`.

- `MaskTransforms.cs` (pure, no ORT): `static float[] ToNchw(ReadOnlySpan<byte> rgb, int size)`
  (planar NCHW, /255, RGB order) and `static void ToMaskBytes(ReadOnlySpan<float> logits, Span<byte> r8)`
  (clamp 0..1, scale 255, round). Both hand-checkable.
- `EpBenchmark.cs`: `static Task<MaskBackendInfo> SelectAsync(string modelPath, int size, TimeProvider time, CancellationToken ct)`
  — builds a session per candidate provider (`DmlExecutionProvider`, then CPU
  (no append)), warms 5 frames, measures 20, returns the fastest with a Note
  naming the rejected candidates and "XNNPACK unavailable on desktop ORT".
  A provider that throws is recorded as unavailable, never fatal (degrade-never-fail).
- `MachineProfile.cs`: reads/writes `openvj.machine.json` next to the executable:
  `{ "maskProvider": "...", "measuredMs": 0.0 }`; an explicit provider wins over
  the benchmark, and a corrupt/missing file falls back to benchmarking.
- `OrtMaskSource.cs : IMaskSource`: ctor `(string modelPath, int inputSize = 256, string? forcedProvider = null, TimeProvider? time = null)`.
  `StartAsync()` (called by the desktop session) => profile/benchmark => session
  => worker thread (MTA, `IsBackground`). Worker loop: wait on a `SemaphoreSlim`
  for a submitted frame (depth 1 — the mailbox already collapsed drops), run
  `session.Run` with a reused `D3D12`-agnostic `DenseTensor<float>` from pooled
  arrays, publish `PersonMask` through `SingleSlotChannel`. `Enabled=false` makes
  `TrySubmit` return false immediately. `DisposeAsync` cancels + joins (2 s bound)
  and disposes session/env.

## 3. Desktop seam — `src/OpenVJ.Desktop`

- `CompiledSkShader`: re-add the cached children path (ONE `SKRuntimeEffectChildren`
  per shader, `BindChild(string, SKShader)`, `UnbindChildren()`, `Build` uses the
  children overload iff something is bound). Same trap discipline: no
  `ToArray()`/`ToData()` per frame. Needed because a *pass* shader samples its
  source texture. Keep the existing uniform-blob path untouched.
- `SkiaRenderBackend`:
  - `GpuTextureRef MaskTexture { get; }` — R8 slot used by the mask bus; white
    1x1 until the first upload (existing behaviour kept).
  - `void UploadMask(ReadOnlySpan<byte> r8, int size)` — writes the CPU mask into
    the R8 slot through an `SKImage.FromPixelCopy` upload + scale draw
    (masks arrive at <= 8 Hz; this is the sanctioned upload, not a frame copy).
  - `void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size)` —
    draws the frame into an offscreen `size x size` surface and reads that small
    surface back. This is the spec §6.1 `Downscale 256x256` stage feeding
    inference; comment it as such and note that the *frame* path still never
    copies pixels.
  - `void ApplyMask(GpuTextureRef destination, GpuTextureRef mask)` — composite
    with `SKBlendMode.DstIn` sampling the mask with a local matrix scaled
    destination->mask (bilinear, clamp): the cutout composite.
  - `void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> block)`
    — binds `source` as the `srcTex` child, draws the pass into destination.
- `Rendering/StressChain.cs`: builds the DoD stress graph over one frame texture:
  10 SkSL passes (each `uniform shader srcTex; uniform float uPhase;` sampling
  source with a distinct cheap transform: hue rotate, warp, offset-glitch,
  scanline, posterize, vignette, chroma shift, quantize, ripple, edge glow),
  one merge (two temporaries composited with `Blit`), then `ApplyMask`. Measures
  its own ms/frame ring and exposes `bool Enabled` (F9 toggle).
- `RenderLoop`: holds `IMaskSource?`; when enabled, every N frames (mask rate
  <= render rate) `CaptureRgb256` -> `TrySubmit`; per frame `TryAcquireLatestMask`
  -> `UploadMask`. Reuse one byte[256*256] buffer. No allocation in steady state.
- `MainWindow`/`ViewportSession`: F9 toggles the stress chain; HUD appends
  ` | stress N.NN ms` and ` | mask <provider> NNN Hz` from metrics snapshots.
- Effects: `src/OpenVJ.Effects/PassEffects.cs` — the 10 SkSL sources + a factory
  producing `IEffect`/`IEffectInstance` wrappers that call an injected
  `DrawPassDelegate(shader, src, dst, block, phase)` (same injection pattern as
  `GenPlasmaEffect`, so Skia stays out of Effects). Each pass declares one
  `EffectParam` (`phase` Float 0..1).

## 4. Tests (existing `tests/OpenVJ.Tests`, headless, no GPU)

- `MaskTransformsTests`: NCHW layout for a known 2x2 RGB patch; /255 scaling;
  mask byte conversion clamps (negative -> 0, >1 -> 255, 0.5 -> 128).
- `SingleSlotChannelTests`: publish/take round-trip; second publish without take
  counts exactly one drop and keeps the newest; take on empty returns false.
- `MachineProfileTests`: round-trip write/read; unknown provider in the file
  falls back to "benchmark me"; corrupt JSON is not fatal.
- `PassEffectsTests`: every pass SkSL compiles (`SKRuntimeEffect.CreateShader`,
  errors `IsNullOrEmpty` — success yields NULL) and declares the `srcTex` child.

## 5. Verification (this machine)

- `dotnet build OpenVJ.sln` 0 errors; `dotnet test` green.
- Live run: HUD shows `mask <provider> <Hz>` (DirectML expected) and, after F9,
  `stress <ms>`; frame rate stays at vsync with the chain on; no allocation
  growth across 30 s.
- DoD-2 honesty: the spec's M5/UHD-620 numbers are not measurable here; report
  the middle-class numbers and say so.
- DoD-4 (mask >= 30 Hz) is measurable: read `MaskBackendInfo.Hertz`.
