using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Audio;
using OpenVJ.Platform.Win.Decode;
using OpenVJ.Tests.Encode;
using Xunit;

namespace OpenVJ.Tests.Audio;

public sealed class WindowsAudioTests : IClassFixture<WindowsAudioTests.SyntheticAudioMediaFixture>
{
    private readonly SyntheticAudioMediaFixture _media;

    public WindowsAudioTests(SyntheticAudioMediaFixture media) => _media = media;

    public sealed class SyntheticAudioMediaFixture : IDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"openvj_win_audio_{Guid.NewGuid():N}");

        public string AudioClipPath { get; }
        public string VideoOnlyClipPath { get; }

        public SyntheticAudioMediaFixture()
        {
            AudioClipPath = Path.Combine(_tempDir, "audio-test.mp4");
            VideoOnlyClipPath = Path.Combine(_tempDir, "video-only-test.mp4");
            if (!OperatingSystem.IsWindows())
                return;

            Directory.CreateDirectory(_tempDir);
            // 2 s video + 440 Hz AAC at 0.5 amplitude ensures playback steps never hit premature EOS.
            SyntheticMp4Writer.CreateMp4(AudioClipPath, width: 64, height: 64, fps: 30, frameCount: 60, audioSeconds: 2, audioAmplitude: 0.5f);
            SyntheticMp4Writer.CreateMp4(VideoOnlyClipPath, width: 64, height: 64, fps: 30, frameCount: 30);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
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

        string clip = _media.AudioClipPath;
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

        string clip = _media.VideoOnlyClipPath;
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
        string audioClip = _media.AudioClipPath;
        string silentClip = _media.VideoOnlyClipPath;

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

        string clip = _media.AudioClipPath;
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

    [Fact]
    public void LiveAudioFileAnalyzer_PlaysClipSupportsVolumePauseLoopAndStartOffset()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string clip = _media.AudioClipPath;
        var analyzer = new SpectrumAnalyzer();
        var mixer = new AudioOutputMixer();
        const string streamKey = "audio.file:A:c_file:test";
        mixer.SyncRoutes([new AudioOutputSlotSpec(streamKey, OutputGain: 1f, ViewportGain: 1f)]);
        mixer.SetMaster(1f, muted: false);

        AudioFileOptions options = new(Play: true, Loop: true, Volume: 1f, StartSeconds: 0f);
        using var source = new LiveAudioFileAnalyzer(
            clip, analyzer, () => options, outputMixer: mixer, streamKey: streamKey);
        source.Start();
        Assert.True(SpinWait.SpinUntil(() => source.HasAudioTrack, TimeSpan.FromSeconds(3)),
            $"Expected audio track to open, status='{source.Status}'");

        float[] spk = new float[480 * 2];
        float maxOutputPeak = 0f;
        bool producedAudio = SpinWait.SpinUntil(() =>
        {
            mixer.RenderMix(spk, 480);
            maxOutputPeak = MathF.Max(maxOutputPeak, mixer.OutputPeakLinear);
            return analyzer.Frames > 0 && MaxBand(analyzer.Bands) > 0.01f && maxOutputPeak > 0.02f;
        }, TimeSpan.FromSeconds(4));
        Assert.True(producedAudio, $"Expected audio output and spectrum; frames={analyzer.Frames}, peak={maxOutputPeak}, status='{source.Status}'");

        // Volume 0 silences output and analysis while decoding keeps advancing.
        options = options with { Volume = 0f };
        long framesAtMute = analyzer.Frames;
        Thread.Sleep(120);
        bool mutedDecay = SpinWait.SpinUntil(() =>
        {
            mixer.RenderMix(spk, 480);
            return MaxBand(analyzer.Bands) < 0.05f;
        }, TimeSpan.FromSeconds(2));
        Assert.True(mutedDecay, $"Expected spectrum decay at volume 0, got {MaxBand(analyzer.Bands):F3}");
        Assert.True(analyzer.Frames > framesAtMute, "Expected decoding to continue while volume is 0.");

        // Restore volume, then jump near the end with loop enabled: playback must wrap and keep producing frames.
        options = options with { Volume = 1f, StartSeconds = 1.8f };
        Thread.Sleep(50);
        long framesAtWrapStart = analyzer.Frames;
        bool wrapped = SpinWait.SpinUntil(() => analyzer.Frames > framesAtWrapStart + 80, TimeSpan.FromSeconds(3));
        Assert.True(wrapped, $"Expected looped playback to continue after end; frames {framesAtWrapStart} -> {analyzer.Frames}");
        bool audibleAfterLoop = SpinWait.SpinUntil(() => MaxBand(analyzer.Bands) > 0.01f, TimeSpan.FromSeconds(2));
        Assert.True(audibleAfterLoop, "Expected audible spectrum after looping back to the start offset.");

        // Pause flushes the mixer ring and lets the analyzer decay to silence.
        options = options with { Play = false };
        Thread.Sleep(80);
        for (int i = 0; i < 20; i++)
            mixer.RenderMix(spk, 480);
        Assert.Equal(0f, mixer.OutputPeakLinear, 5);
        bool decayed = SpinWait.SpinUntil(() =>
        {
            mixer.RenderMix(spk, 480);
            return MaxBand(analyzer.Bands) < 0.05f;
        }, TimeSpan.FromSeconds(2));
        Assert.True(decayed, $"Expected paused spectrum to decay, got {MaxBand(analyzer.Bands):F3}");
    }

    [Fact]
    public void LiveAudioFileAnalyzer_ReportsTransportAndResumesFromPause()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string clip = _media.AudioClipPath;
        var analyzer = new SpectrumAnalyzer();
        AudioFileOptions options = new(Play: true, Loop: true, Volume: 1f, StartSeconds: 0f);
        using var source = new LiveAudioFileAnalyzer(clip, analyzer, () => options);
        source.Start();

        Assert.True(
            SpinWait.SpinUntil(
                () => source.HasAudioTrack && source.TryGetState(out AudioFileState s)
                    && s.IsPlaying && s.PositionSeconds > 0.15d,
                TimeSpan.FromSeconds(3)),
            "Expected playback to start and advance.");
        Assert.True(source.TryGetState(out AudioFileState playing));
        Assert.InRange(playing.DurationSeconds, 1.5d, 3.0d);

        options = options with { Play = false };
        Assert.True(
            SpinWait.SpinUntil(() => source.TryGetState(out AudioFileState s) && !s.IsPlaying, TimeSpan.FromSeconds(2)),
            "Expected transport to report paused.");
        Assert.True(source.TryGetState(out AudioFileState paused));
        Thread.Sleep(180);
        Assert.True(source.TryGetState(out AudioFileState stillPaused));
        Assert.InRange(stillPaused.PositionSeconds, paused.PositionSeconds - 0.05d, paused.PositionSeconds + 0.05d);

        options = options with { Play = true };
        Assert.True(
            SpinWait.SpinUntil(
                () => source.TryGetState(out AudioFileState s) && s.IsPlaying && s.PositionSeconds > paused.PositionSeconds + 0.1d,
                TimeSpan.FromSeconds(2)),
            "Expected playback to resume from the paused position.");

        options = options with { StartSeconds = 1.2f };
        Assert.True(
            SpinWait.SpinUntil(
                () => source.TryGetState(out AudioFileState s) && s.PositionSeconds > 1.15d,
                TimeSpan.FromSeconds(2)),
            "Expected seek via StartSeconds to move the transport position.");
    }

    [Fact]
    public void LiveAudioFileAnalyzer_VideoOnlyClip_ReportsMissingAudioTrack()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var analyzer = new SpectrumAnalyzer();
        using var source = new LiveAudioFileAnalyzer(
            _media.VideoOnlyClipPath, analyzer, () => AudioFileOptions.Default);
        source.Start();

        bool reported = SpinWait.SpinUntil(() => !string.IsNullOrEmpty(source.Status), TimeSpan.FromSeconds(3));
        Assert.True(reported);
        Assert.False(source.HasAudioTrack);
        Assert.Equal("Нет аудиодорожки", source.Status);
        Assert.Equal(0, analyzer.Frames);
    }

    [Fact]
    public void StreamHost_AudioFile_SyncStreamsKeepsRunningAnalyzerAndRemovesOnClear()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var registry = new AudioStreamRegistry();
        using var host = new WindowsAudioStreamHost(registry);
        string clip = _media.AudioClipPath;
        const string key = "audio.file:A:c_file:test";
        AudioFileOptions options = AudioFileOptions.Default;

        host.SyncStreams(
        [
            new AudioStreamRequest(key, AudioStreamKind.AudioFile, clip,
                ReadAudioFileOptions: () => options),
        ]);

        Assert.True(registry.TryGet(key, out SpectrumAnalyzer? initialAnalyzer));
        Assert.True(SpinWait.SpinUntil(() => initialAnalyzer!.Frames > 0, TimeSpan.FromSeconds(3)));
        Assert.True(
            SpinWait.SpinUntil(
                () => host.TryGetAudioFileState(key, out AudioFileState state)
                    && state.IsPlaying && state.DurationSeconds > 1.5d,
                TimeSpan.FromSeconds(2)),
            "Expected the host to expose the audio-file transport snapshot.");

        // Fresh delegate instances with the same target must keep the running player/analyzer.
        host.SyncStreams(
        [
            new AudioStreamRequest(key, AudioStreamKind.AudioFile, clip,
                ReadAudioFileOptions: () => options),
        ]);
        Assert.True(registry.TryGet(key, out SpectrumAnalyzer? afterResync));
        Assert.Same(initialAnalyzer, afterResync);

        host.SyncStreams([]);
        Assert.False(registry.TryGet(key, out _));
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
