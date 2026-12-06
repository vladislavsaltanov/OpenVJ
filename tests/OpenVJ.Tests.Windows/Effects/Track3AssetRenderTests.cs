using OpenVJ.Core.Capture;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Platform.Win.Decode;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Effects;
using OpenVJ.Tests.Encode;
using SkiaSharp;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;

namespace OpenVJ.Tests.Windows.Effects;

[Collection("HardwareGpu")]
public sealed class Track3AssetRenderTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"openvj_track3_render_{Guid.NewGuid():N}");

    public Track3AssetRenderTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task GenImage_RendersDecodedPngAcrossCoverContainStretch_WithPremultipliedAlpha()
    {
        // Wide 160x40 image (left half bright green, right half translucent magenta alpha=128) on 64x64 square output.
        string path = Path.Combine(_tempDir, "wide_split.png");
        using (SKBitmap outBmp = new(new SKImageInfo(160, 40, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            using (SKCanvas c = new(outBmp))
            {
                c.Clear(new SKColor(0, 220, 40, 255));
                using SKPaint right = new() { Color = new SKColor(220, 40, 200, 128), BlendMode = SKBlendMode.Src };
                c.DrawRect(80, 0, 80, 40, right);
            }
            using SKData encoded = SKImage.FromBitmap(outBmp).Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, encoded.ToArray());
        }

        WindowsAssetDecoder decoder = new();
        DecodedImage decoded = await decoder.DecodeImageAsync(path, 4096, CancellationToken.None);
        Assert.Equal(160, decoded.Width);
        Assert.Equal(40, decoded.Height);

        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(64, 64);
        GpuTextureRef assetTex = harness.CreateTexture(decoded.Width, decoded.Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(assetTex, decoded.PremulRgba, decoded.Width, decoded.Height);
        GpuTextureRef dst = harness.CreateTexture(64, 64, TexturePixelFormat.Rgba8);

        IEffect genImage = EffectCatalog.CreateAll(harness).Single(e => e.Id == AssetPathKey.ImageEffectId);
        using IEffectInstance instance = genImage.Create(harness);
        instance.Initialize(new FrameInfo(64, 64, 60, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(genImage.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(FrameIndex: 0, TimeSeconds: 0.0);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("parallax")] = ParamValue.Of(0f);

        // 1. Cover (fit = 0): fills frame (corners solid/translucent color, zero transparent bars).
        values[layout.IndexOf("fit")] = ParamValue.Of(0f);
        instance.SetParams(values);
        instance.Process(in ctx, harness, assetTex, dst);
        byte[] cover = harness.ReadRgba(dst);
        AssertPremul(cover);
        Assert.True(PixelAt(cover, 64, 8, 4).A > 200, "Cover should fill top bar pixels.");
        Assert.True(PixelAt(cover, 64, 16, 32).G > 180, "Cover left side should sample green center.");

        // 2. Contain (fit = 1): wide 4:1 asset inside 1:1 canvas -> top & bottom bars transparent (A == 0), middle row opaque left & alpha~128 right.
        values[layout.IndexOf("fit")] = ParamValue.Of(1f);
        instance.SetParams(values);
        harness.Clear(dst);
        instance.Process(in ctx, harness, assetTex, dst);
        byte[] contain = harness.ReadRgba(dst);
        AssertPremul(contain);
        Assert.Equal(0, PixelAt(contain, 64, 32, 4).A);
        Assert.Equal(0, PixelAt(contain, 64, 32, 60).A);
        var midLeft = PixelAt(contain, 64, 12, 32);
        var midRight = PixelAt(contain, 64, 52, 32);
        Assert.True(midLeft.G > 180 && midLeft.A == 255);
        Assert.InRange(midRight.A, 118, 138);

        // 3. Stretch (fit = 2): maps full 160x40 across whole 64x64 -> top-left green, top-right translucent magenta.
        values[layout.IndexOf("fit")] = ParamValue.Of(2f);
        instance.SetParams(values);
        harness.Clear(dst);
        instance.Process(in ctx, harness, assetTex, dst);
        byte[] stretch = harness.ReadRgba(dst);
        AssertPremul(stretch);
        Assert.True(PixelAt(stretch, 64, 8, 4).G > 180 && PixelAt(stretch, 64, 8, 4).A == 255);
        Assert.InRange(PixelAt(stretch, 64, 56, 4).A, 118, 138);

        // 4. Unbound default texture -> falls back cleanly to procedural placeholder (opaque plate).
        harness.Clear(dst);
        instance.Process(in ctx, harness, default, dst);
        byte[] placeholder = harness.ReadRgba(dst);
        Assert.Equal(255, PixelAt(placeholder, 64, 32, 32).A);
        Assert.NotEqual(stretch, placeholder);
    }

    [Fact]
    public async Task GenVideoLoop_D3D12MediaFoundation_DecodesOfflineAndLiveFramesWithLoopControl()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // 16:9 dimensions divisible by 16 for software H.264 encode/decode compatibility on CI runners.
        string clipPath = Path.Combine(_tempDir, "testclip.mp4");
        SyntheticMp4Writer.CreateMp4(clipPath, width: 256, height: 144, fps: 30, frameCount: 30);
        Assert.True(MfVideoFileSource.TryProbeFrameSize(clipPath, out int probedWidth, out int probedHeight));
        Assert.Equal((256, 144), (probedWidth, probedHeight));

        bool requireHardwareGpu = Environment.GetEnvironmentVariable("OPENVJ_REQUIRE_HW_GPU") == "1"
            || Environment.GetEnvironmentVariable("OPENVJ_HW_ENCODE_TEST") == "1";

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        using IDXGIAdapter1? adapter = FindHardwareAdapter(factory);
        if (adapter is null)
        {
            if (requireHardwareGpu)
                Assert.Fail("No hardware DXGI adapter found while OPENVJ_REQUIRE_HW_GPU/OPENVJ_HW_ENCODE_TEST is enabled.");

            _output.WriteLine("[track3] skipped D3D12/11on12 GPU decode: no hardware DXGI adapter present (CI/headless WARP).");
            return;
        }

        using ID3D12Device device12 = D3D12.D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0);
        using ID3D12CommandQueue queue = device12.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        if (!SupportsD3D11VideoDevice(device12, queue))
        {
            if (requireHardwareGpu)
                Assert.Fail($"Adapter '{adapter.Description1.Description}' lacks ID3D11VideoDevice required by the hardware integration pipeline.");

            _output.WriteLine($"[track3] skipped D3D12/11on12 GPU decode: '{adapter.Description1.Description}' lacks ID3D11VideoDevice.");
            return;
        }

        _output.WriteLine($"[track3] running D3D12/11on12 GPU decode on '{adapter.Description1.Description}'.");
        await using WindowsCaptureRig rig = new(adapter.NativePointer, device12.NativePointer, queue.NativePointer);

        // 1. Offline deterministic pull (offline: true) delivers valid GPU texture frames without touching CPU pixels.
        IVideoSource offlineSource = await rig.CreateFileSourceAsync(
            clipPath, offline: true, startPaused: false, CancellationToken.None);
        try
        {
            Assert.True(offlineSource.Info.Width >= 16 && offlineSource.Info.Height >= 16);
            VideoFrame pulled = default;
            bool gotFrame = false;
            for (int spin = 0; spin < 2000 && !gotFrame; spin++)
            {
                if (offlineSource.TryAcquireLatestFrame(out pulled) && pulled.IsValid)
                    gotFrame = true;
                else
                    await Task.Delay(2);
            }

            Assert.True(gotFrame, $"Offline decoder returned no frame: {offlineSource.Describe()}");
            Assert.NotEqual(nint.Zero, pulled.NativeHandle);
            offlineSource.ReleaseFrame(pulled);
            offlineSource.NotifyFrameConsumed();
        }
        finally
        {
            rig.ReleaseFileSource(offlineSource);
        }

        // 2. Live loop control (IVideoLoopControl) toggles loop & speed without throwing or deadlocking.
        IVideoSource liveSource = await rig.CreateFileSourceAsync(
            clipPath, offline: false, startPaused: false, CancellationToken.None);
        try
        {
            IVideoLoopControl control = Assert.IsAssignableFrom<IVideoLoopControl>(liveSource);
            control.SetPlaybackSpeed(2.0f);
            control.SetLoop(false);
            control.SetLoop(true);
            control.SetPlaybackSpeed(0f);
            control.SetPlaybackSpeed(1f);

            bool liveGotFrame = false;
            for (int spin = 0; spin < 1000 && !liveGotFrame; spin++)
            {
                if (liveSource.TryAcquireLatestFrame(out VideoFrame liveFrame) && liveFrame.IsValid)
                {
                    liveSource.ReleaseFrame(liveFrame);
                    liveGotFrame = true;
                }
                else
                {
                    await Task.Delay(5);
                }
            }

            Assert.True(liveGotFrame, $"Live decoder returned no frame: {liveSource.Describe()}");
        }
        finally
        {
            rig.ReleaseFileSource(liveSource);
        }
    }

    private static (byte R, byte G, byte B, byte A) PixelAt(byte[] rgba, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
    }

    private static void AssertPremul(byte[] rgba)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            byte a = rgba[i + 3];
            Assert.True(rgba[i] <= a && rgba[i + 1] <= a && rgba[i + 2] <= a,
                $"Premul invariant violated at px {i / 4}: ({rgba[i]}, {rgba[i + 1]}, {rgba[i + 2]}, {a})");
        }
    }

    // [Query] Returns the first non-software/non-WARP DXGI adapter; disposes every skipped candidate.
    private static IDXGIAdapter1? FindHardwareAdapter(IDXGIFactory1 factory)
    {
        for (uint i = 0; ; i++)
        {
            if (factory.EnumAdapters1(i, out IDXGIAdapter1? candidate).Failure || candidate is null)
                return null;

            AdapterDescription1 desc = candidate.Description1;
            // Headless Windows VMs expose Microsoft Basic Render Driver as the primary adapter without AdapterFlags.Software.
            bool isSoftwareOrWarp = (desc.Flags & AdapterFlags.Software) != 0
                || (desc.VendorId == 0x1414 && desc.DeviceId == 0x8c)
                || desc.Description.Contains("Microsoft Basic Render Driver", StringComparison.OrdinalIgnoreCase);
            if (isSoftwareOrWarp)
            {
                candidate.Dispose();
                continue;
            }

            return candidate;
        }
    }

    // [Query] Probes D3D11On12 + ID3D11VideoDevice support before constructing WindowsCaptureRig / D3D11On12Bridge.
    private static bool SupportsD3D11VideoDevice(ID3D12Device device12, ID3D12CommandQueue queue)
    {
        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_0];
        IUnknown[] commandQueues = [queue];
        Result created = Vortice.Direct3D11on12.Apis.D3D11On12CreateDevice(
            device12,
            DeviceCreationFlags.None,
            featureLevels,
            commandQueues,
            0u,
            out ID3D11Device? device11,
            out ID3D11DeviceContext? context11,
            out _);
        using ID3D11Device? device11Guard = device11;
        using ID3D11DeviceContext? context11Guard = context11;
        if (created.Failure || device11 is null)
            return false;

        using ID3D11VideoDevice? videoDevice = device11.QueryInterfaceOrNull<ID3D11VideoDevice>();
        return videoDevice is not null;
    }
}
