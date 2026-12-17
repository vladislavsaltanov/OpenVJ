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
    public void BuildVideoArgs_NvencCrfMapsQualityAndPreset()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc", Crf = 20, Preset = "p3", FrameTiming = "vfr" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.mp4");

        Assert.Contains("-use_wallclock_as_timestamps", args);
        Assert.DoesNotContain("-cq", args);
        Assert.Equal("constqp", args[Array.IndexOf(args, "-rc") + 1]);
        Assert.Equal("20", args[Array.IndexOf(args, "-qp") + 1]);
        Assert.Equal("p3", args[Array.IndexOf(args, "-preset") + 1]);
        Assert.Equal("nv12", args[Array.IndexOf(args, "-pixel_format") + 1]);
        Assert.Equal("pipe:0", args[Array.IndexOf(args, "-i") + 1]);
        // Live MP4: fragmented hybrid (crash-bounded), never +faststart (muxer desync when combined).
        string movflags = args[Array.IndexOf(args, "-movflags") + 1];
        Assert.Contains("hybrid_fragmented", movflags);
        Assert.Contains("frag_keyframe", movflags);
        Assert.DoesNotContain("faststart", movflags);
        Assert.Equal((Fps * 2).ToString(), args[Array.IndexOf(args, "-g") + 1]);
        Assert.Equal("4.0", args[Array.IndexOf(args, "-level:v") + 1]);
        Assert.Equal("take.mp4", args[^1]);
        Assert.DoesNotContain("matroska", args);
        Assert.Contains("-an", args);
    }

    [Fact]
    public void BuildVideoArgs_OfflineMp4KeepsFaststartAndNoHybridGop()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc", Offline = true, FrameTiming = "cfr" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.mp4");

        Assert.Equal("+faststart", args[Array.IndexOf(args, "-movflags") + 1]);
        Assert.DoesNotContain("-g", args);
        Assert.DoesNotContain("-frag_duration", args);
    }

    [Fact]
    public void BuildVideoArgs_NvencConstQpClampsToCodecRange()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "hevc_nvenc", Crf = 63, FrameTiming = "vfr" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.mkv");

        Assert.Equal("constqp", args[Array.IndexOf(args, "-rc") + 1]);
        Assert.Equal("51", args[Array.IndexOf(args, "-qp") + 1]);
    }

    [Fact]
    public void BuildVideoArgs_HevcInMp4GetsAppleHvc1Tag_ButMkvAndH264DoNot()
    {
        FfmpegVideoOptions hevcNvenc = new() { FfmpegPath = "ffmpeg", VideoCodec = "hevc_nvenc" };
        string[] mp4 = FfmpegCommandBuilder.BuildVideoArgs(hevcNvenc, Width, Height, Fps, "take.mp4");
        Assert.Equal("hvc1", mp4[Array.IndexOf(mp4, "-tag:v") + 1]);

        FfmpegVideoOptions libx265 = new() { FfmpegPath = "ffmpeg", VideoCodec = "libx265" };
        string[] mov = FfmpegCommandBuilder.BuildVideoArgs(libx265, Width, Height, Fps, "take.mov");
        Assert.Equal("hvc1", mov[Array.IndexOf(mov, "-tag:v") + 1]);

        string[] mkv = FfmpegCommandBuilder.BuildVideoArgs(hevcNvenc, Width, Height, Fps, "take.mkv");
        Assert.DoesNotContain("-tag:v", mkv);

        FfmpegVideoOptions h264 = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc" };
        string[] h264Mp4 = FfmpegCommandBuilder.BuildVideoArgs(h264, Width, Height, Fps, "take.mp4");
        Assert.DoesNotContain("-tag:v", h264Mp4);

        string[] mux = FfmpegCommandBuilder.BuildMuxArgs(hevcNvenc, "take.video.mkv", null, "final.mp4");
        Assert.Equal("hvc1", mux[Array.IndexOf(mux, "-tag:v") + 1]);
    }

    [Fact]
    public void BuildVideoArgs_AmfAndQsvClampQualityToCodecRange()
    {
        FfmpegVideoOptions amf = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_amf", Crf = 63, FrameTiming = "vfr" };
        string[] amfArgs = FfmpegCommandBuilder.BuildVideoArgs(amf, Width, Height, Fps, "take.mp4");
        Assert.Equal("51", amfArgs[Array.IndexOf(amfArgs, "-qp_i") + 1]);
        Assert.Equal("51", amfArgs[Array.IndexOf(amfArgs, "-qp_p") + 1]);

        FfmpegVideoOptions qsv = new() { FfmpegPath = "ffmpeg", VideoCodec = "hevc_qsv", Crf = 0, FrameTiming = "vfr" };
        string[] qsvArgs = FfmpegCommandBuilder.BuildVideoArgs(qsv, Width, Height, Fps, "take.mp4");
        Assert.Equal("1", qsvArgs[Array.IndexOf(qsvArgs, "-global_quality") + 1]);
    }

    [Fact]
    public void BuildVideoArgs_WithAudioAddsLivePcmPipeInputAndDirectMp4Mux()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc", Crf = 20 };
        const string pipePath = @"\\.\pipe\OpenVJ-audio-test";

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(
            options, Width, Height, Fps, "take.mp4", AudioTrackOptions.Default, pipePath);

        int pipeInput = Array.FindIndex(args, arg => arg == pipePath);
        Assert.True(pipeInput > 0);
        Assert.Equal("-i", args[pipeInput - 1]);
        Assert.Equal("48000", args[Array.IndexOf(args, "-ar") + 1]);
        Assert.Equal("aac", args[Array.IndexOf(args, "-c:a") + 1]);
        Assert.Equal("192k", args[Array.IndexOf(args, "-b:a") + 1]);
        Assert.Contains("frag_keyframe+empty_moov+hybrid_fragmented", args);
        Assert.Equal("take.mp4", args[^1]);
        Assert.DoesNotContain("matroska", args);
        Assert.DoesNotContain("-an", args);
    }

    [Fact]
    public void BuildVideoArgs_CfrUsesWallclockInputAndConstantRateSync()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc", FrameTiming = "cfr" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, 60, "take.mp4");

        // Wall-clock stamps keep real duration when frames are missed; cfr fills gaps by duplicating.
        Assert.Contains("-use_wallclock_as_timestamps", args);
        Assert.Equal("60", args[Array.IndexOf(args, "-framerate") + 1]);
        Assert.Equal("cfr", args[Array.IndexOf(args, "-vsync") + 1]);
        Assert.Equal("60", args[Array.IndexOf(args, "-r") + 1]);
    }

    [Fact]
    public void FeedGate_AlternatingVsyncJitter_KeepsSixtyFps()
    {
        // 144 Hz vsync quantises a 60 fps cadence into alternating 14/21 ms stretches; the old exact
        // grid check dropped every other frame on a +1.5/-2 ms jitter pattern.
        long intervalHns = 10_000_000L / 60;
        long nextDueHns = 0;
        int accepted = 0;
        for (int frame = 0; frame < 600; frame++)
        {
            long jitterHns = frame % 2 == 0 ? 15_000 : -20_000;
            long timestampHns = 500_000 + (long)(frame * 10_000_000.0 / 60.0) + jitterHns;
            if (FfmpegVideoEncoder.ShouldFeedFrame(ref nextDueHns, timestampHns, intervalHns))
                accepted++;
        }

        Assert.Equal(600, accepted);
    }

    [Fact]
    public void FeedGate_FastRenderCadence_CapsNearTargetRate()
    {
        long intervalHns = 10_000_000L / 60;
        long nextDueHns = 0;
        int accepted = 0;
        long durationHns = 10_000_000L * 10;
        for (long timestampHns = 0; timestampHns < durationHns; timestampHns += 10_000_000L / 144)
        {
            if (FfmpegVideoEncoder.ShouldFeedFrame(ref nextDueHns, timestampHns, intervalHns))
                accepted++;
        }

        // A 144 Hz render loop feeds the 60 fps encoder at ~60 frames/s, never at the full 144.
        Assert.InRange(accepted, 592, 608);
    }

    [Fact]
    public void BuildVideoArgs_OfflineUsesFrameIndexInputAndBoundedQueues()
    {
        FfmpegVideoOptions options = new()
        {
            FfmpegPath = "ffmpeg", VideoCodec = "libx264", FrameTiming = "cfr", Offline = true,
        };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(
            options, Width, Height, Fps, "render.mp4", AudioTrackOptions.Default, @"\\.\pipe\OpenVJ-audio-test");

        // Offline frames arrive faster than real time: frame-index stamps keep the file exact duration.
        Assert.DoesNotContain("-use_wallclock_as_timestamps", args);
        Assert.Equal("30", args[Array.IndexOf(args, "-framerate") + 1]);
        Assert.Equal("cfr", args[Array.IndexOf(args, "-vsync") + 1]);
        Assert.Equal("30", args[Array.IndexOf(args, "-r") + 1]);
        Assert.Equal(2, args.Count(arg => arg == "16"));
        Assert.DoesNotContain("512", args);
    }

    [Fact]
    public void BuildVideoArgs_DefaultsH264ToHighProfileAndTagsBt709()
    {
        FfmpegVideoOptions options = new() { FfmpegPath = "ffmpeg", VideoCodec = "h264_nvenc" };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.mp4");

        Assert.Equal("high", args[Array.IndexOf(args, "-profile:v") + 1]);
        Assert.Equal("bt709", args[Array.IndexOf(args, "-colorspace") + 1]);
        Assert.Equal("bt709", args[Array.IndexOf(args, "-color_primaries") + 1]);
        Assert.Equal("tv", args[Array.IndexOf(args, "-color_range") + 1]);
    }

    [Fact]
    public void BuildVideoArgs_Libx264CbrAddsMaxrateAndBufsize()
    {
        FfmpegVideoOptions options = new()
        {
            FfmpegPath = "ffmpeg", VideoCodec = "libx264", QualityMode = "bitrate",
            BitrateKbps = 8000, RateControl = "cbr", Preset = "veryfast", ExtraArgs = "-tune zerolatency",
        };

        string[] args = FfmpegCommandBuilder.BuildVideoArgs(options, Width, Height, Fps, "take.mp4");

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
            FrameTiming = "cfr",
        };

        string path = Path.Combine(Path.GetTempPath(), $"openvj-ffmpeg-{codec}-{Guid.NewGuid():N}.mp4");
        FfmpegVideoEncoder encoder = new(bridge, backend, adapter.NativePointer, options);
        try
        {
            encoder.Start(path, Width, Height, Fps, AudioTrackOptions.Default);
            Assert.False(File.Exists(path + ".video.mkv"));
            Assert.False(File.Exists(path + ".audio.wav"));
            GpuTextureRef composite = new(4242, Width, Height, TexturePixelFormat.Rgba8);
            // Same wall-clock span as one 30 fps video frame, like the live Output tap provides.
            byte[] pcm = new byte[(48_000 / Fps) * AudioTrackOptions.Default.BlockAlign];
            Stopwatch clock = Stopwatch.StartNew();
            for (int frame = 0; frame < Frames; frame++)
            {
                // Live capture is real-time paced; wall-clock stamps on a burst of frames would collapse
                // the whole take into a few milliseconds.
                long dueTicks = (long)(frame * (double)Stopwatch.Frequency / Fps);
                while (clock.ElapsedTicks < dueTicks)
                    Thread.Sleep(1);
                long ts = (long)(clock.Elapsed.TotalSeconds * 10_000_000.0);
                encoder.EncodeAudio(pcm, ts);
                // Drop one frame in ten like a missed render slot: wall-clock CFR must duplicate it
                // instead of shortening the video timeline relative to the 2 s audio track.
                if (frame % 10 != 9)
                    encoder.Encode(composite, ts);
            }

            encoder.Stop();

            Assert.Null(encoder.FinalizeFailure);
            Assert.True(encoder.FramesWritten > 0, $"no frames reached ffmpeg: {encoder.FirstFailure}");
            Assert.True(encoder.AudioSamplesWritten > 0, "no audio chunks reached ffmpeg");
            Assert.True(new FileInfo(path).Length > 0, "empty mp4");
            double duration = ReadMp4DurationSeconds(path);
            Assert.InRange(duration, 1.9, 2.2); // both streams cover ~2 s of real time despite missed frames
            Assert.Contains("soun", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path)));
            Assert.False(File.Exists(path + ".video.mkv"));
            Assert.False(File.Exists(path + ".audio.wav"));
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
    public async Task RealEncode_OfflineFrameIndexFeed_KeepsEveryFrameAndDuration()
    {
        string? ffmpeg = FfmpegLocator.ResolvePath(null);
        if (ffmpeg is null)
            return;

        FfmpegProbeResult probe = await FfmpegLocator.ProbeAsync(ffmpeg);
        if (!probe.WorkingCodecs.Contains("libx264"))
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
            VideoCodec = "libx264",
            QualityMode = "crf",
            Crf = 20,
            Preset = "ultrafast",
            AudioCodec = "aac",
            FrameTiming = "cfr",
            Offline = true,
        };

        string path = Path.Combine(Path.GetTempPath(), $"openvj-ffmpeg-offline-{Guid.NewGuid():N}.mp4");
        FfmpegVideoEncoder encoder = new(bridge, backend, adapter.NativePointer, options);
        try
        {
            encoder.Start(path, Width, Height, Fps, AudioTrackOptions.Default);
            GpuTextureRef composite = new(4242, Width, Height, TexturePixelFormat.Rgba8);
            byte[] pcm = new byte[(48_000 / Fps) * AudioTrackOptions.Default.BlockAlign];
            // Headless offline pass feeds all frames as fast as the encoder back-pressure accepts them.
            for (int frame = 0; frame < Frames; frame++)
            {
                long ts = frame * 10_000_000L / Fps;
                encoder.EncodeAudio(pcm, ts);
                encoder.Encode(composite, ts);
            }

            encoder.Stop();

            Assert.Null(encoder.FinalizeFailure);
            Assert.Equal(Frames, encoder.FramesWritten);
            Assert.Equal(0, encoder.FramesDropped);
            Assert.True(new FileInfo(path).Length > 0, "empty mp4");
            Assert.InRange(ReadMp4DurationSeconds(path), 1.9, 2.1);
        }
        finally
        {
            encoder.TakeRenderCleanup()?.Invoke();
            encoder.Dispose();
            if (File.Exists(path))
                File.Delete(path);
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
        // Hybrid-fragmented takes keep an empty-moov stub (duration 0) up front and the real moov at the
        // end, so the LAST mvhd is the finished header; a plain MP4 has exactly one.
        byte[] bytes = File.ReadAllBytes(path);
        double found = -1;
        for (int i = 0; i + 24 < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'m' && bytes[i + 1] == (byte)'v' && bytes[i + 2] == (byte)'h' && bytes[i + 3] == (byte)'d')
            {
                uint timescale = ReadBigEndianUInt32(bytes, i + 16);
                uint duration = ReadBigEndianUInt32(bytes, i + 20);
                if (timescale != 0)
                    found = duration / (double)timescale;
            }
        }

        return found;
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
