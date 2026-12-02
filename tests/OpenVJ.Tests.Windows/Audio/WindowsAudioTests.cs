using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Audio;
using OpenVJ.Platform.Win.Decode;
using Xunit;

namespace OpenVJ.Tests.Audio;

public sealed class WindowsAudioTests
{
    private static string MediaPath(string filename)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, ".pi", "media", filename);
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Could not locate .pi/media/{filename} from {AppContext.BaseDirectory}.");
    }

    [Fact]
    public void Catalog_EnumerateEndpointsAndProcesses_DegradesCleanlyAndNormalizesExeNames()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var catalog = new WindowsAudioCaptureCatalog();

        IReadOnlyList<AudioEndpointInfo> renders = catalog.EnumerateEndpoints(capture: false);
        IReadOnlyList<AudioEndpointInfo> captures = catalog.EnumerateEndpoints(capture: true);
        IReadOnlyList<AudioProcessInfo> processes = catalog.EnumerateProcesses();

        Assert.NotNull(renders);
        Assert.NotNull(captures);
        Assert.NotEmpty(processes);
        Assert.All(processes, p =>
        {
            Assert.False(string.IsNullOrWhiteSpace(p.ProcessName));
            Assert.EndsWith(".exe", p.ProcessName, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(Environment.ProcessId, p.ProcessId);
        });
    }

    [Fact]
    public void LiveVideoAudioAnalyzer_AudioTestMp4_ExtractsSpectrumAndDecaysOnPause()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string clip = MediaPath("audio-test.mp4");
        var analyzer = new SpectrumAnalyzer();
        double position = 0;
        bool paused = false;

        using var source = new LiveVideoAudioAnalyzer(
            clip,
            analyzer,
            () => new AudioPlaybackState(position, paused, HasVideo: true));

        source.Start();

        bool becameReady = SpinWait.SpinUntil(() => source.HasAudioTrack, TimeSpan.FromSeconds(3));
        Assert.True(becameReady, $"Expected HasAudioTrack=true, got Status='{source.Status}'");

        // Advance simulated video playback across the clip's tone to populate FFT bands.
        for (int step = 0; step < 30; step++)
        {
            position += 0.033;
            Thread.Sleep(20);
            if (analyzer.Frames > 0 && MaxBand(analyzer.Bands) > 0.01f)
                break;
        }

        float peakWhilePlaying = MaxBand(analyzer.Bands);
        Assert.True(analyzer.Frames > 0, "Expected analyzer to emit spectral frames while playing.");
        Assert.True(peakWhilePlaying > 0.01f, $"Expected non-zero audio energy during playback, got {peakWhilePlaying}");

        // Pausing stops decoding; idle decay must release the envelope toward 0 instead of freezing.
        paused = true;
        bool decayed = SpinWait.SpinUntil(
            () => MaxBand(analyzer.Bands) < peakWhilePlaying * 0.5f,
            TimeSpan.FromSeconds(2));
        Assert.True(decayed, $"Expected paused spectrum to decay below {peakWhilePlaying * 0.5f:F3}, got {MaxBand(analyzer.Bands):F3}");
    }

    [Fact]
    public void LiveVideoAudioAnalyzer_VideoOnlyMp4_ReportsMissingAudioWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string clip = MediaPath("video-only-test.mp4");
        var analyzer = new SpectrumAnalyzer();

        using var source = new LiveVideoAudioAnalyzer(
            clip,
            analyzer,
            () => new AudioPlaybackState(0.5, IsPaused: false, HasVideo: true));

        source.Start();

        bool reported = SpinWait.SpinUntil(() => !string.IsNullOrEmpty(source.Status), TimeSpan.FromSeconds(3));
        Assert.True(reported);
        Assert.False(source.HasAudioTrack);
        Assert.Equal("Нет аудиодорожки", source.Status);
        Assert.Equal(0, analyzer.Frames);
    }

    [Fact]
    public void ProcessLoopback_NonExistentProcess_WaitsGracefullyWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var analyzer = new SpectrumAnalyzer();
        using var source = new WasapiProcessLoopbackSource(analyzer, "openvj-nonexistent-target-process-12345.exe");
        source.Start();

        bool waiting = SpinWait.SpinUntil(
            () => source.Status.Contains("Ожидание", StringComparison.OrdinalIgnoreCase)
                  || source.Status.Contains("Win 10", StringComparison.OrdinalIgnoreCase),
            TimeSpan.FromSeconds(2));
        Assert.True(waiting, $"Expected graceful waiting/version status, got '{source.Status}'");
        Assert.False(source.IsRunning);
    }

    [Fact]
    public void StreamHost_SyncStreams_ReconcilesLifecycleAndDisposesStaleStreams()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var registry = new AudioStreamRegistry();
        using var host = new WindowsAudioStreamHost(registry);
        string audioClip = MediaPath("audio-test.mp4");
        string silentClip = MediaPath("video-only-test.mp4");

        const string videoKey = "src.file:test";
        const string procKey = "os.process:openvj-missing-999.exe";

        host.SyncStreams(
        [
            new AudioStreamRequest(videoKey, AudioStreamKind.VideoFile, audioClip,
                () => new AudioPlaybackState(0.5, IsPaused: false, HasVideo: true)),
            new AudioStreamRequest(procKey, AudioStreamKind.ProcessLoopback, "openvj-missing-999.exe"),
        ]);

        Assert.True(registry.TryGet(videoKey, out SpectrumAnalyzer? initialAnalyzer));
        Assert.True(registry.TryGet(procKey, out _));

        // Repeated SyncStreams with fresh ReadPlayback delegate instances (as emitted on EndDrag/SetParam)
        // must preserve the running LiveVideoAudioAnalyzer & SpectrumAnalyzer instead of restarting it.
        bool producedFrames = SpinWait.SpinUntil(() => initialAnalyzer!.Frames > 0, TimeSpan.FromSeconds(3));
        Assert.True(producedFrames, $"Expected initial analyzer frames > 0, got status='{host.DescribeStatus(videoKey)}'");
        long framesBeforeResync = initialAnalyzer!.Frames;

        host.SyncStreams(
        [
            new AudioStreamRequest(videoKey, AudioStreamKind.VideoFile, audioClip,
                () => new AudioPlaybackState(0.55, IsPaused: false, HasVideo: true)),
            new AudioStreamRequest(procKey, AudioStreamKind.ProcessLoopback, "openvj-missing-999.exe"),
        ]);

        Assert.True(registry.TryGet(videoKey, out SpectrumAnalyzer? afterResync));
        Assert.Same(initialAnalyzer, afterResync);
        Assert.True(afterResync!.Frames >= framesBeforeResync);

        // Switch video key target and drop process key; stale stream must be removed & disposed.
        host.SyncStreams(
        [
            new AudioStreamRequest(videoKey, AudioStreamKind.VideoFile, silentClip,
                () => new AudioPlaybackState(0.1, IsPaused: false, HasVideo: true)),
        ]);

        Assert.True(registry.TryGet(videoKey, out SpectrumAnalyzer? replacedAnalyzer));
        Assert.NotSame(initialAnalyzer, replacedAnalyzer);
        Assert.False(registry.TryGet(procKey, out _));
        bool silentStatusReported = SpinWait.SpinUntil(
            () => host.DescribeStatus(videoKey) == "Нет аудиодорожки",
            TimeSpan.FromSeconds(3));
        Assert.True(silentStatusReported);

        // Clearing active requests tears down remaining streams and empties the registry.
        host.SyncStreams([]);
        Assert.False(registry.TryGet(videoKey, out _));
    }

    [Fact]
    public void WasapiAudioOutput_DrainsMixerQuietlyWhenMutedAndStopsPromptly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var mixer = new AudioOutputMixer();
        mixer.SyncRoutes([new AudioOutputSlotSpec("test_out", OutputGain: 1f, ViewportGain: 1f)]);
        mixer.SetHardwareMuted(true);

        float[] chunk = new float[2400 * 2];
        Array.Fill(chunk, 0.25f);
        mixer.PushPcm("test_out", chunk);

        using var output = new WasapiAudioOutput(mixer);
        output.Start();

        bool drained = SpinWait.SpinUntil(() => mixer.OutputMeterLevel > 0.3f, TimeSpan.FromSeconds(2));
        Assert.True(drained, "Expected WasapiAudioOutput (or fallback meter tick) to drain AudioOutputMixer cleanly.");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        output.Dispose();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Dispose took {sw.Elapsed}");
    }

    [Fact]
    public void LiveVideoAudioAnalyzer_Feeds48kStereoFloatIntoMixerAndClearsOnPause()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string clip = MediaPath("audio-test.mp4");
        var analyzer = new SpectrumAnalyzer();
        var mixer = new AudioOutputMixer();
        const string streamKey = "src.file:audio-test";
        mixer.SyncRoutes([new AudioOutputSlotSpec(streamKey, OutputGain: 1f, ViewportGain: 1f)]);
        mixer.SetMaster(1f, muted: false);

        double position = 0;
        bool paused = false;
        using var source = new LiveVideoAudioAnalyzer(
            clip,
            analyzer,
            () => new AudioPlaybackState(position, paused, HasVideo: true),
            outputMixer: mixer,
            streamKey: streamKey);

        source.Start();
        Assert.True(SpinWait.SpinUntil(() => source.HasAudioTrack, TimeSpan.FromSeconds(3)));

        float[] spk = new float[480 * 2];
        float maxOutputPeak = 0f;
        for (int step = 0; step < 30; step++)
        {
            position += 0.02;
            Thread.Sleep(15);
            mixer.RenderMix(spk, 480);
            maxOutputPeak = MathF.Max(maxOutputPeak, mixer.OutputPeakLinear);
            if (maxOutputPeak > 0.02f)
                break;
        }

        Assert.True(maxOutputPeak > 0.02f, $"Expected 48 kHz float PCM from LiveVideoAudioAnalyzer, got peak={maxOutputPeak}");

        // Pausing immediately flushes the mixer ring so stale audio stops cleanly.
        paused = true;
        Thread.Sleep(50);
        mixer.RenderMix(spk, 480);
        Assert.Equal(0f, mixer.OutputPeakLinear, 5);
    }

    private static float MaxBand(ReadOnlySpan<float> bands)
    {
        float max = 0f;
        for (int i = 0; i < bands.Length; i++)
        {
            if (bands[i] > max)
                max = bands[i];
        }
        return max;
    }
}
