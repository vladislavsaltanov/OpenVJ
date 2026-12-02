using OpenVJ.Audio;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

public sealed class AudioStreamSessionTests
{
    [Fact]
    public void AudioModulationInput_KeyedReads_AreStrictlyIsolatedFromGlobalFallback()
    {
        var global = new SpectrumAnalyzer();
        PushTone(global, 440f);
        var registry = new AudioStreamRegistry();
        SpectrumAnalyzer processAnalyzer = registry.GetOrAdd("os.process:vlc.exe", static () => new SpectrumAnalyzer());
        PushTone(processAnalyzer, 880f);

        IModulationInput input = new AudioModulationInput(registry, global);
        IModulationInput composite = new CompositeModulationInput(input, null);

        Assert.True(input.TryGetBands(out _));
        Assert.True(input.TryGetBands("os.process:vlc.exe", out ReadOnlySpan<float> vlcBands));
        Assert.True(vlcBands.Length > 0);
        Assert.True(composite.TryGetBands("os.process:vlc.exe", out _));

        // Keyed reads must never silently fall back to the legacy global loopback analyzer.
        Assert.False(input.TryGetBands("os.loopback:default", out _));
        Assert.False(input.TryGetBands("src.file:missing.mp4", out _));
        Assert.False(composite.TryGetBands("os.loopback:default", out _));
    }

    [Fact]
    public void AudioStreamSession_ReconcilesAwakeDecksAndSkipsSteadyStateWork()
    {
        var host = new FakeAudioStreamHost();
        var session = new AudioStreamSession(
            host,
            readFilePlayback: key => new AudioPlaybackState(1.5, IsPaused: false, HasVideo: true),
            readVideoLoopPlayback: key => new AudioPlaybackState(2.25, IsPaused: true, HasVideo: true, Speed: 1.5f));

        string clipPath = @"C:\media\clip.mp4";
        string loopPath = @"C:\media\loop.mp4";

        var deckA = SceneGraph.Create(
            [
                new SceneNode("n_file", NodeKind.Source, SceneRenderer.FileSourceId(clipPath), true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                new SceneNode("n_loop", NodeKind.Effect, AssetPathKey.VideoLoopEffectId, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AssetPathKey.PathParamId] = loopPath }),
                new SceneNode("c_ext_file", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams),
                new SceneNode("c_ext_loop", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams),
                new SceneNode("c_ext_unwired", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams),
                new SceneNode("c_in_proc", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                    new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["sourceMode"] = ParamValue.Of(1f) },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AudioStreamKey.TargetAssetKey] = "chrome.exe" }),
            ],
            [new SceneEdge("n_file", "n_out", 0)],
            [
                ControlEdge.ForPort("n_file", "spectrum", "c_ext_file", "spectrum"),
                ControlEdge.ForPort("n_loop", "spectrum", "c_ext_loop", "spectrum"),
            ]);

        session.Reconcile((deckA, null), SceneRenderer.FileSourceId(clipPath));
        Assert.Equal(1, host.SyncCount);
        Assert.Equal(3, host.LastRequests.Count);

        AudioStreamRequest fileReq = Assert.Single(host.LastRequests, r => r.StreamKey == AudioStreamKey.ForVideoFile(clipPath));
        Assert.Equal(AudioStreamKind.VideoFile, fileReq.Kind);
        Assert.NotNull(fileReq.ReadPlayback);
        Assert.Equal(1.5, fileReq.ReadPlayback!().PositionSeconds);

        AudioStreamRequest loopReq = Assert.Single(host.LastRequests, r => r.StreamKey == AudioStreamKey.ForVideoLoop("A", "n_loop", loopPath));
        Assert.Equal(AudioStreamKind.VideoFile, loopReq.Kind);
        Assert.Equal(2.25, loopReq.ReadPlayback!().PositionSeconds);
        Assert.True(loopReq.ReadPlayback!().IsPaused);

        AudioStreamRequest procReq = Assert.Single(host.LastRequests, r => r.Kind == AudioStreamKind.ProcessLoopback);
        Assert.Equal("chrome.exe", procReq.Target);

        // Steady-state calls with unchanged graph references and precomputed file ID must allocate 0 bytes.
        string activeFileId = SceneRenderer.FileSourceId(clipPath);
        session.Reconcile((deckA, null), activeFileId);
        Assert.Equal(1, host.SyncCount);

        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        session.Reconcile((deckA, null), activeFileId);
        long bytesAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, bytesAfter - bytesBefore);

        // Deck going to sleep clears its active streams.
        session.Reconcile((null, null), SceneRenderer.FileSourceId(clipPath));
        Assert.Equal(2, host.SyncCount);
        Assert.Empty(host.LastRequests);
    }

    [Fact]
    public void AudioStreamSession_DrivesOutputMixerForImplicitVideoChainAndCrossfaderMovesWithoutRebuildingCapture()
    {
        var host = new FakeAudioStreamHost();
        var mixer = new AudioOutputMixer();
        var session = new AudioStreamSession(
            host,
            readFilePlayback: _ => new AudioPlaybackState(1.0, IsPaused: false, HasVideo: true),
            readVideoLoopPlayback: _ => new AudioPlaybackState(0.5, IsPaused: false, HasVideo: true),
            outputMixer: mixer);

        string clipA = @"C:\media\deckA.mp4";
        string clipB = @"C:\media\deckB.mp4";
        var deckA = SceneGraph.Create(
            [
                new SceneNode("srcA", NodeKind.Source, SceneRenderer.FileSourceId(clipA), true, SceneNode.EmptyParams),
                new SceneNode("outA", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("srcA", "outA", 0)], []);
        var deckB = SceneGraph.Create(
            [
                new SceneNode("srcB", NodeKind.Source, SceneRenderer.FileSourceId(clipB), true, SceneNode.EmptyParams),
                new SceneNode("outB", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("srcB", "outB", 0)], []);

        string fileId = SceneRenderer.FileSourceId(clipA);
        session.Reconcile((deckA, deckB), fileId, crossfader: 0.3f);

        // Even with zero ctrl.audio_extract nodes, Output-routed video files start playback streams cleanly.
        Assert.Equal(1, host.SyncCount);
        Assert.Equal(2, host.LastRequests.Count);

        float[] tone = new float[480 * 2];
        Array.Fill(tone, 0.5f);
        mixer.PushPcm(AudioStreamKey.ForVideoFile(clipA), tone);
        float[] spk = new float[480 * 2];
        mixer.RenderMix(spk, 480);
        Assert.True(mixer.OutputPeakLinear > 0.25f);

        // Crossfader movement updates mixer slot weights without restarting host capture streams.
        session.Reconcile((deckA, deckB), fileId, crossfader: 0.9f);
        Assert.Equal(1, host.SyncCount);
    }

    [Fact]
    public void AudioStreamSession_PositionOrParamEdits_DoNotResyncHost_AndDirectAudioReactStartsProducer()
    {
        var host = new FakeAudioStreamHost();
        var mixer = new AudioOutputMixer();
        var session = new AudioStreamSession(
            host,
            readFilePlayback: _ => new AudioPlaybackState(1.0, IsPaused: false, HasVideo: true),
            readVideoLoopPlayback: _ => new AudioPlaybackState(0.5, IsPaused: false, HasVideo: true),
            outputMixer: mixer);

        string clipPath = @"C:\media\clip.mp4";
        string fileId = SceneRenderer.FileSourceId(clipPath);
        SceneNode src = new("n_file", NodeKind.Source, fileId, true, SceneNode.EmptyParams);
        SceneNode react = new("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, SceneNode.EmptyParams);
        SceneNode outMuted = new("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true,
            new Dictionary<string, ParamValue>(StringComparer.Ordinal) { [OutputNodeCatalog.AudioParamId] = ParamValue.Of(0f) });

        // Direct src.file -> ctrl.audio_react (with Output audio disabled & no ctrl.audio_extract) must start stream.
        var initial = SceneGraph.Create(
            [src, react, outMuted],
            [new SceneEdge("n_file", "n_out", 0)],
            [ControlEdge.ForPort("n_file", "spectrum", "c_react", "spectrum")]);

        session.Reconcile((initial, null), fileId);
        Assert.Equal(1, host.SyncCount);
        Assert.Single(host.LastRequests);
        Func<AudioPlaybackState>? firstDelegate = host.LastRequests[0].ReadPlayback;
        Assert.NotNull(firstDelegate);

        // Moving node positions or updating unrelated parameters produces a new SceneGraph ref, but must NOT call SyncStreams.
        var movedAndTweaked = SceneGraph.Create(
            [
                src with { Position = new CanvasPosition(200f, 120f) },
                react with { Params = new Dictionary<string, ParamValue> { ["threshold"] = ParamValue.Of(0.3f) } },
                outMuted,
            ],
            initial.Edges,
            initial.ControlEdges);

        session.Reconcile((movedAndTweaked, null), fileId);
        Assert.Equal(1, host.SyncCount);
        Assert.Same(firstDelegate, host.LastRequests[0].ReadPlayback);
    }

    private static void PushTone(SpectrumAnalyzer analyzer, float hz)
    {
        float[] samples = new float[4096];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = 0.5f * MathF.Sin(2f * MathF.PI * hz * i / analyzer.SampleRate);
        analyzer.Push(samples);
    }

    private sealed class FakeAudioStreamHost : IAudioStreamHost
    {
        public int SyncCount { get; private set; }
        public List<AudioStreamRequest> LastRequests { get; } = [];
        public IAudioCaptureCatalog Catalog => throw new NotSupportedException();

        public void SyncStreams(IReadOnlyCollection<AudioStreamRequest> requests)
        {
            SyncCount++;
            LastRequests.Clear();
            LastRequests.AddRange(requests);
        }

        public string DescribeStatus(string streamKey) => string.Empty;
        public void Dispose() { }
    }
}
