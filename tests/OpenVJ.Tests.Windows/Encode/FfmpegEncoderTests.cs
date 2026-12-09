using System.Diagnostics;
using System.Reflection;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Platform.Win.Encode;
using OpenVJ.Plugin.Contract;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;
using ID3D12Device = Vortice.Direct3D12.ID3D12Device;
using ID3D12CommandQueue = Vortice.Direct3D12.ID3D12CommandQueue;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// ffmpeg record backend: command construction, real h264_nvenc/libx264 takes through the NV12 pool
/// (fake Skia backend draws nothing — frames are black, which is fine for plumbing proof), and
/// fake-process management. GPU tests skip cleanly when no NVIDIA adapter or ffmpeg is present.
/// </summary>
[Collection("HardwareGpu")]
public sealed class FfmpegEncoderTests
{
    private const int Width = 320;
    private const int Height = 180;
    private const int Fps = 30;
    private const int Frames = 60;

    [Fact]
    public void JobObjectLayout_HasExpectedX64Size()
    {
        if (IntPtr.Size == 8)
            Assert.Equal(144, FfmpegVideoEncoder.JobObjectExtendedLimitInformationSize);
    }

    [Fact]
    public void EstimateDeviceRateHz_ClampsAndGatesShortTakes()
    {
        // 62 ppm slow device over 120 s of arrivals: estimate tracks it.
        long elapsed120 = Stopwatch.Frequency * 120;
        Assert.Equal(47997, FfmpegVideoEncoder.EstimateDeviceRateHz((long)(47997f * 120), elapsed120, 48_000));

        // Under a minute of arrivals: no correction, whatever the skew.
        Assert.Equal(0, FfmpegVideoEncoder.EstimateDeviceRateHz(48_000 * 45, Stopwatch.Frequency * 45, 48_000));

        // Wildly off device (1000 ppm): correction clamps to the ±200 ppm bound.
        Assert.Equal(47990, FfmpegVideoEncoder.EstimateDeviceRateHz(47_952L * 120, elapsed120, 48_000));

        // Ragged synthetic arrivals (jitter + dropped chunks): the accumulated ratio stays honest.
        long samples = 0;
        long lastArrivalTick = 0;
        Random rng = new(42);
        for (int chunk = 0; chunk < 12_000; chunk++)
        {
            if (chunk % 97 == 0)
                continue; // dropped chunk: samples never arrive, wall time still passes
            samples += 480;
            lastArrivalTick = (long)(chunk * 0.01 * (1.0 + (rng.NextDouble() - 0.5) * 0.004) * Stopwatch.Frequency);
        }

        int estimated = FfmpegVideoEncoder.EstimateDeviceRateHz(samples, lastArrivalTick, 48_000);
        Assert.InRange(estimated, 47_990, 48_010);
    }

    [Fact]
    public void BuildVideoArgs_NvencCrfMapsQualityAndPreset()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc", Crf = 20, Preset = "p3", FrameTiming = "vfr" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.video.mkv");

        Assert.Contains("-use_wallclock_as_timestamps", args);
        Assert.Contains("-cq", args);
        Assert.Equal("20", args[Array.IndexOf(args, "-cq") + 1]);
        Assert.Equal("p3", args[Array.IndexOf(args, "-preset") + 1]);
        Assert.Equal("nv12", args[Array.IndexOf(args, "-pixel_format") + 1]);
        Assert.Equal("pipe:0", args[Array.IndexOf(args, "-i") + 1]);
        Assert.Equal("take.video.mkv", args[^1]);
    }

    [Fact]
    public void BuildVideoArgs_CfrUsesConstantRateInputAndSync()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc", FrameTiming = "cfr" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, 60, "take.video.mkv");

        Assert.DoesNotContain("-use_wallclock_as_timestamps", args);
        Assert.Equal("60", args[Array.IndexOf(args, "-framerate") + 1]);
        Assert.Equal("cfr", args[Array.IndexOf(args, "-vsync") + 1]);
        Assert.Equal("60", args[Array.IndexOf(args, "-r") + 1]);
    }

    [Fact]
    public void BuildVideoArgs_Libx264CbrAddsMaxrateAndBufsize()
    {
        FfmpegVideoOptions options = new()
        {
            FfmpegPath = "ffmpeg", VideoCodec = "libx264", QualityMode = "bitrate",
            BitrateKbps = 8000, RateControl = "cbr", Preset = "veryfast", ExtraArgs = "-tune zerolatency",
        };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.video.mkv");

        Assert.Equal("8000k", args[Array.IndexOf(args, "-b:v") + 1]);
        Assert.Equal("8000k", args[Array.IndexOf(args, "-maxrate") + 1]);
        Assert.Equal("16000k", args[Array.IndexOf(args, "-bufsize") + 1]);
        Assert.Contains("zerolatency", args);
        Assert.Equal("veryfast", args[Array.IndexOf(args, "-preset") + 1]);
    }

    [Fact]
    public void BuildMuxArgs_CopiesVideoAndTranscodesAudioWithFaststartForMp4()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", AudioCodec = "aac", AudioBitrateKbps = 160 };

        string[] withAudio = FfmpegCommandBuilder.BuildMuxArgs(options, "take.video.mkv", "take.audio.wav", "final.mp4");
        Assert.Contains("copy", withAudio);
        Assert.Equal("160k", withAudio[Array.IndexOf(withAudio, "-b:a") + 1]);
        Assert.Contains("+faststart", withAudio);
        Assert.Equal("final.mp4", withAudio[^1]);

        string[] noAudio = FfmpegCommandBuilder.BuildMuxArgs(options, "take.video.mkv", null, "final.mkv");
        Assert.DoesNotContain("-c:a", noAudio);
        Assert.DoesNotContain("+faststart", noAudio);
    }

    [Fact]
    public void Locator_BogusOverrideDoesNotShadowPathSearch()
    {
        string? resolved = FfmpegLocator.ResolvePath(Path.Combine(Path.GetTempPath(), "definitely-not-ffmpeg.exe"));
        // Either PATH/common install wins or nothing resolves; the bogus override itself never does.
        Assert.NotEqual(Path.Combine(Path.GetTempPath(), "definitely-not-ffmpeg.exe"), resolved);
    }

    [Theory]
    [InlineData("h264_nvenc")]
    [InlineData("libx264")]
    public async Task RealEncode_WritesPlayableMp4(string codec)
    {
        string? ffmpeg = FfmpegLocator.ResolvePath(null);
        if (ffmpeg is null)
            return;

        FfmpegProbeResult probe = await FfmpegLocator.ProbeAsync(ffmpeg);
        if (!probe.WorkingCodecs.Contains(codec))
            return;

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? adapter = null;
        for (uint i = 0; ; i++)
        {
            if (factory.EnumAdapters1(i, out IDXGIAdapter1 candidate).Failure)
                break;
            if (candidate.Description1.VendorId == 0x10DE)
            {
                adapter = candidate;
                break;
            }

            candidate.Dispose();
        }

        if (adapter is null)
            return;

        using IDXGIAdapter1 adapterHandle = adapter;
        using ID3D12Device device12 = Vortice.Direct3D12.D3D12.D3D12CreateDevice<ID3D12Device>(
            adapter, FeatureLevel.Level_11_0);
        using ID3D12CommandQueue queue = device12.CreateCommandQueue(
            new CommandQueueDescription(CommandListType.Direct));
        using D3D11On12Bridge bridge = new(adapter.NativePointer, device12.NativePointer, queue.NativePointer, Width, Height);

        IEngineRenderBackend backend = DispatchProxy.Create<IEngineRenderBackend, RecordingBackendProxy>();
        FfmpegVideoOptions options = new()
        {
            FfmpegPath = ffmpeg,
            Container = "mp4",
            VideoCodec = codec,
            QualityMode = "crf",
            Crf = 20,
            Preset = codec.Contains("nvenc") ? "p1" : "ultrafast",
            AudioCodec = "aac",
        };

        string path = Path.Combine(Path.GetTempPath(), $"openvj-ffmpeg-{codec}-{Guid.NewGuid():N}.mp4");
        FfmpegVideoEncoder encoder = new(bridge, backend, adapter.NativePointer, options);
        try
        {
            encoder.Start(path, Width, Height, Fps, AudioTrackOptions.Default);
            GpuTextureRef composite = new(4242, Width, Height, TexturePixelFormat.Rgba8);
            byte[] pcm = new byte[48_000 / 50 * 4];
            for (int frame = 0; frame < Frames; frame++)
            {
                long ts = frame * 333_333L;
                encoder.EncodeAudio(pcm, ts);
                encoder.Encode(composite, ts);
            }

            encoder.Stop();

            Assert.Null(encoder.FinalizeFailure);
            Assert.True(encoder.FramesWritten > 0, $"no frames reached ffmpeg: {encoder.FirstFailure}");
            Assert.True(new FileInfo(path).Length > 0, "empty mp4");
            double duration = ReadMp4DurationSeconds(path);
            Assert.InRange(duration, 1.0, 2.5); // 60 frames at 30 fps = 2 s of stamps, drops may shave it
        }
        finally
        {
            encoder.TakeRenderCleanup()?.Invoke();
            encoder.Dispose();
            if (File.Exists(path))
                File.Delete(path);
            string tempVideo = path + ".video.mkv";
            if (File.Exists(tempVideo))
                File.Delete(tempVideo);
            string tempAudio = path + ".audio.wav";
            if (File.Exists(tempAudio))
                File.Delete(tempAudio);
        }
    }

    [Fact]
    public void FakeFfmpeg_StartAndStopDoNotHang()
    {
        string moreCom = Path.Combine(Environment.SystemDirectory, "more.com");
        if (!OperatingSystem.IsWindows() || !File.Exists(moreCom))
            return;

        string fakeDir = Path.Combine(Path.GetTempPath(), $"openvj-fakeffmpeg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fakeDir);
        string fakePath = Path.Combine(fakeDir, "ffmpeg.exe");
        File.Copy(moreCom, fakePath);

        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            IDXGIAdapter1? adapter = null;
            for (uint i = 0; ; i++)
            {
                if (factory.EnumAdapters1(i, out IDXGIAdapter1 candidate).Failure)
                    break;
                if (candidate.Description1.VendorId == 0x10DE)
                {
                    adapter = candidate;
                    break;
                }

                candidate.Dispose();
            }

            if (adapter is null)
                return; // No NVIDIA adapter (e.g. GPU-less CI runner): the bridge cannot be built.
            using IDXGIAdapter1 adapterHandle = adapter;
            using ID3D12Device device12 = Vortice.Direct3D12.D3D12.D3D12CreateDevice<ID3D12Device>(
                adapter, FeatureLevel.Level_11_0);
            using ID3D12CommandQueue queue = device12.CreateCommandQueue(
                new CommandQueueDescription(CommandListType.Direct));
            using D3D11On12Bridge bridge = new(adapter.NativePointer, device12.NativePointer, queue.NativePointer, Width, Height);

            IEngineRenderBackend backend = DispatchProxy.Create<IEngineRenderBackend, RecordingBackendProxy>();
            FfmpegVideoEncoder encoder = new(bridge, backend, adapter.NativePointer,
                new FfmpegVideoOptions { FfmpegPath = fakePath, VideoCodec = "libx264" });
            try
            {
                string path = Path.Combine(fakeDir, "take.mp4");
                // more.com rejects the ffmpeg flags and exits at once: Start must surface that
                // immediately (the session falls back to Built-in) instead of hanging.
                InvalidOperationException failure = Assert.Throws<InvalidOperationException>(
                    () => encoder.Start(path, Width, Height, Fps, audio: null));
                Assert.Contains("ffmpeg завершился сразу", failure.Message, StringComparison.Ordinal);
            }
            finally
            {
                encoder.TakeRenderCleanup()?.Invoke();
                encoder.Dispose();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(fakeDir, recursive: true);
            }
            catch
            {
                // Temp cleanup is best-effort.
            }
        }
    }

    private static double ReadMp4DurationSeconds(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        for (int i = 0; i + 24 < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'m' && bytes[i + 1] == (byte)'v' && bytes[i + 2] == (byte)'h' && bytes[i + 3] == (byte)'d')
            {
                uint timescale = ReadBigEndianUInt32(bytes, i + 16);
                uint duration = ReadBigEndianUInt32(bytes, i + 20);
                return timescale == 0 ? 0 : duration / (double)timescale;
            }
        }

        return -1;
    }

    private static uint ReadBigEndianUInt32(byte[] bytes, int offset)
        => ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];

    /// <summary>Records backend calls without a GPU: Encode only needs CreateDrawableTarget/Blit/Submit.</summary>
    private class RecordingBackendProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                "CreateDrawableTarget" => new GpuTextureRef(777, 320, 180, TexturePixelFormat.Bgra8),
                "Blit" => null,
                "Submit" => null,
                "FlushSynchronous" => null,
                "ReleaseTexture" => null,
                _ => targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null,
            };
        }
    }
}
