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
