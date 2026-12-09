using System.Collections.Concurrent;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

public sealed class AssetSessionTests
{
    [Fact]
    public async Task Reconcile_ImageLoadRunsAsync_UploadsOnRenderThread_AndDeduplicatesAcrossDecks()
    {
        FakeAssetBackend backend = new();
        FakeAssetDecoder decoder = new();
        AssetSession session = new(backend, decoder, capture: null);
        Dictionary<string, GpuTextureRef> bindings = new(StringComparer.Ordinal);
        List<(string Key, AssetLoadState State)> events = [];
        session.StatusChanged += (key, status) => events.Add((key, status.State));

        string imgPath = Path.Combine(Path.GetTempPath(), "openvj_shared_asset.png");
        SceneGraph deckA = ImageGraph("n_img_a", imgPath);
        SceneGraph deckB = ImageGraph("n_img_b", imgPath);

        session.Reconcile((deckA, deckB), (k, t) => bindings[k] = t);

        Assert.Equal(1, decoder.DecodeCalls);
        string key = AssetPathKey.ImageSourceKey(AssetPathKey.Canonicalize(imgPath));
        Assert.True(session.TryGetStatus(key, out AssetStatus loading));
        Assert.Equal(AssetLoadState.Loading, loading.State);

        decoder.CompleteNext(new DecodedImage(64, 32, new byte[64 * 32 * 4]));
        await decoder.LastTask!;

        // GPU CreateTexture + UploadRgba execute only when Reconcile runs on the render thread.
        Assert.Empty(backend.UploadedTextures);
        session.Reconcile((deckA, deckB), (k, t) => bindings[k] = t);

        Assert.Single(backend.UploadedTextures);
        Assert.True(bindings[key].IsValid);
        Assert.True(session.TryGetStatus(key, out AssetStatus ready));
        Assert.Equal(AssetLoadState.Ready, ready.State);
        Assert.Equal("64x32", ready.Message);

        // When Deck B goes to sleep while Deck A still holds the image, texture stays resident.
        session.Reconcile((deckA, null), (k, t) => bindings[k] = t);
        Assert.Empty(backend.ReleasedTextures);
        Assert.True(bindings[key].IsValid);

        // When Deck A removes the node, GPU texture releases cleanly.
        session.Reconcile((EmptyGraph(), null), (k, t) => bindings[k] = t);
        Assert.Single(backend.ReleasedTextures);
        Assert.False(bindings[key].IsValid);
        Assert.Contains((key, AssetLoadState.Loading), events);
        Assert.Contains((key, AssetLoadState.Ready), events);
    }

    [Fact]
    public async Task Reconcile_VideoLoopOnSleepingDeck_FlushesSynchronousBeforeReleaseFileSource()
    {
        FakeAssetBackend backend = new();
        FakeCaptureRig capture = new();
        AssetSession session = new(backend, decoder: null, capture);
        Dictionary<string, GpuTextureRef> bindings = new(StringComparer.Ordinal);

        string vidPath = Path.Combine(Path.GetTempPath(), "openvj_loop_b.mp4");
        SceneGraph deckA = EmptyGraph();
        SceneGraph deckB = VideoGraph("n_vid", vidPath, speed: 1.5f, seekLoop: false);
        string key = AssetPathKey.VideoLoopSourceKey("B", "n_vid", AssetPathKey.Canonicalize(vidPath));

        session.Reconcile((deckA, deckB), (k, t) => bindings[k] = t);
        FakeLoopVideoSource vid = capture.CompleteNext(128, 72, 30);
        await capture.LastOpenTask!;

        session.Reconcile((deckA, deckB), (k, t) => bindings[k] = t);
        Assert.Equal([false], vid.LoopHistory);
        Assert.Equal([1.5f], vid.SpeedHistory);

        vid.EnqueueFrame(new VideoFrame(
            new GpuTextureRef(100, 128, 72, TexturePixelFormat.Rgba8),
            new nint(1234), 0, 0, ColorMatrix.Bt709, ColorRange.Limited, 128, 72));
        session.PullVideoFrames((k, t) => bindings[k] = t);
        session.ReleasePulledVideoFrames(notifyConsumed: false);
        Assert.True(bindings[key].IsValid);

        // Put Deck B to sleep -> ReleaseExternalTexture -> FlushSynchronous -> ReleaseTexture -> ReleaseFileSource.
        backend.Events.Clear();
        capture.Events.Clear();
        session.Reconcile((deckA, null), (k, t) => bindings[k] = t);

        Assert.False(bindings[key].IsValid);
        int externalIdx = backend.Events.IndexOf("ReleaseExternalTexture");
        int flushIdx = backend.Events.IndexOf("FlushSynchronous");
        int texIdx = backend.Events.IndexOf("ReleaseTexture");
        Assert.True(externalIdx >= 0 && flushIdx > externalIdx && texIdx > flushIdx,
            $"Expected ReleaseExternalTexture < FlushSynchronous < ReleaseTexture, got [{string.Join(", ", backend.Events)}]");

        await WaitUntilAsync(() => capture.ReleasedSources.Contains(vid));
        Assert.Contains("FlushSynchronous", backend.Events);
    }

    [Fact]
    public async Task Reconcile_VideoPathChangeOnSameNode_ReopensAndDisposesOldSource()
    {
        FakeAssetBackend backend = new();
        FakeCaptureRig capture = new();
        AssetSession session = new(backend, decoder: null, capture);
        Dictionary<string, GpuTextureRef> bindings = new(StringComparer.Ordinal);

        string path1 = Path.Combine(Path.GetTempPath(), "clip1.mp4");
        string path2 = Path.Combine(Path.GetTempPath(), "clip2.mp4");
        SceneGraph first = VideoGraph("n_vid", path1, speed: 1f, seekLoop: true);
        SceneGraph second = VideoGraph("n_vid", path2, speed: 2f, seekLoop: false);

        session.Reconcile((first, null), (k, t) => bindings[k] = t);
        FakeLoopVideoSource src1 = capture.CompleteNext(64, 64, 30);
        await capture.LastOpenTask!;
        session.Reconcile((first, null), (k, t) => bindings[k] = t);

        // Live control update on same path does not reopen.
        SceneGraph tuned = VideoGraph("n_vid", path1, speed: 2f, seekLoop: false);
        session.Reconcile((tuned, null), (k, t) => bindings[k] = t);
        Assert.Equal(1, capture.OpenCalls);
        Assert.Equal(2f, src1.SpeedHistory[^1]);
        Assert.False(src1.LoopHistory[^1]);

        // Changing path on same node tears down old source with FlushSynchronous and opens path2.
        session.Reconcile((second, null), (k, t) => bindings[k] = t);
        await WaitUntilAsync(() => capture.ReleasedSources.Contains(src1));
        Assert.Contains("FlushSynchronous", backend.Events);
        Assert.Equal(2, capture.OpenCalls);
    }

    [Fact]
    public async Task Reconcile_DecodeError_PublishesErrorStatusAndUnbindsTexture()
    {
        FakeAssetBackend backend = new();
        FakeAssetDecoder decoder = new();
        AssetSession session = new(backend, decoder, capture: null);
        Dictionary<string, GpuTextureRef> bindings = new(StringComparer.Ordinal);

        string badPath = Path.Combine(Path.GetTempPath(), "broken.png");
        SceneGraph deckA = ImageGraph("n_img", badPath);
        string key = AssetPathKey.ImageSourceKey(AssetPathKey.Canonicalize(badPath));

        session.Reconcile((deckA, null), (k, t) => bindings[k] = t);
        decoder.FailNext(new InvalidDataException("corrupt header"));
        try { await decoder.LastTask!; } catch { }

        session.Reconcile((deckA, null), (k, t) => bindings[k] = t);

        Assert.True(session.TryGetStatus(key, out AssetStatus status));
        Assert.Equal(AssetLoadState.Error, status.State);
        Assert.Contains("corrupt header", status.Message);
        Assert.False(bindings[key].IsValid);
    }

    [Fact]
    public void OfflineMode_PreparesImageAndVideoWithOfflineFlag_AndPullsDeterministically()
    {
        FakeAssetBackend backend = new();
        FakeAssetDecoder decoder = new();
        FakeCaptureRig capture = new();
        AssetSession session = new(backend, decoder, capture, offlineWaitTimeoutMs: 2000);
        Dictionary<string, GpuTextureRef> bindings = new(StringComparer.Ordinal);

        string imgPath = Path.Combine(Path.GetTempPath(), "offline_plate.png");
        string vidPath = Path.Combine(Path.GetTempPath(), "offline_clip.mp4");
        SceneGraph graph = SceneGraph.Create(
        [
            new SceneNode("n_img", NodeKind.Effect, "gen.image", true, SceneNode.EmptyParams,
                Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = imgPath }),
            new SceneNode("n_vid", NodeKind.Effect, "gen.video_loop", true, SceneNode.EmptyParams,
                Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = vidPath }),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        []);

        // Auto-complete off-thread before PrepareOfflineOnRenderThread finishes waiting.
        decoder.AutoComplete = new DecodedImage(48, 24, new byte[48 * 24 * 4]);
        capture.AutoCompleteSize = (96, 54, 24);

        session.PrepareOfflineOnRenderThread((graph, null), (k, t) => bindings[k] = t);

        Assert.True(session.IsOfflineActive);
        Assert.True(capture.LastOfflineFlag);
        string imgKey = AssetPathKey.ImageSourceKey(AssetPathKey.Canonicalize(imgPath));
        string vidKey = AssetPathKey.VideoLoopSourceKey("A", "n_vid", AssetPathKey.Canonicalize(vidPath));
        Assert.True(bindings[imgKey].IsValid);

        capture.LastCreatedSource!.EnqueueFrame(new VideoFrame(
            new GpuTextureRef(101, 96, 54, TexturePixelFormat.Rgba8),
            new nint(777), 0, 0, ColorMatrix.Bt709, ColorRange.Limited, 96, 54));
        session.PullOfflineVideoFrames((k, t) => bindings[k] = t);
        session.ReleasePulledVideoFrames(notifyConsumed: true);

        Assert.True(bindings[vidKey].IsValid);
        Assert.Equal(1, capture.LastCreatedSource.NotifiedConsumedCount);

        session.ExitOfflineMode((k, t) => bindings[k] = t);
        Assert.False(session.IsOfflineActive);
    }

    private static SceneGraph EmptyGraph() => SceneGraph.Create(
        [new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams)], []);

    private static SceneGraph ImageGraph(string nodeId, string path) => SceneGraph.Create(
        [
            new SceneNode(nodeId, NodeKind.Effect, "gen.image", true, SceneNode.EmptyParams,
                Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path }),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [new SceneEdge(nodeId, "n_out", 0)]);

    private static SceneGraph VideoGraph(string nodeId, string path, float speed, bool seekLoop) => SceneGraph.Create(
        [
            new SceneNode(nodeId, NodeKind.Effect, "gen.video_loop", true,
                new Dictionary<string, ParamValue>(StringComparer.Ordinal)
                {
                    ["speed"] = speed,
                    ["seekLoop"] = seekLoop ? 1f : 0f,
                },
                Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path }),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [new SceneEdge(nodeId, "n_out", 0)]);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeAssetDecoder : IAssetDecoder
    {
        private TaskCompletionSource<DecodedImage>? _tcs;
        public int DecodeCalls { get; private set; }
        public Task<DecodedImage>? LastTask { get; private set; }
        public DecodedImage? AutoComplete { get; set; }

        public Task<DecodedImage> DecodeImageAsync(string path, int maxSide, CancellationToken cancellation)
        {
            DecodeCalls++;
            if (AutoComplete is { } ready)
            {
                LastTask = Task.FromResult(ready);
                return LastTask;
            }

            _tcs = new TaskCompletionSource<DecodedImage>(TaskCreationOptions.RunContinuationsAsynchronously);
            LastTask = _tcs.Task;
            return LastTask;
        }

        public void CompleteNext(DecodedImage image) => _tcs!.TrySetResult(image);
        public void FailNext(Exception error) => _tcs!.TrySetException(error);
    }

    private sealed class FakeCaptureRig : ICaptureRig
    {
        private TaskCompletionSource<IVideoSource>? _tcs;
        public int OpenCalls { get; private set; }
        public bool LastOfflineFlag { get; private set; }
        public Task<IVideoSource>? LastOpenTask { get; private set; }
        public (int W, int H, double Fps)? AutoCompleteSize { get; set; }
        public FakeLoopVideoSource? LastCreatedSource { get; private set; }
        public ConcurrentBag<IVideoSource> ReleasedSources { get; } = [];
        public List<string> Events { get; } = [];
        public IVideoSource Source => throw new NotImplementedException();

        public Task<IVideoSource> CreateFileSourceAsync(string path, bool offline, bool startPaused, CancellationToken cancellationToken)
        {
            OpenCalls++;
            LastOfflineFlag = offline;
            if (AutoCompleteSize is { } s)
            {
                FakeLoopVideoSource ready = new(s.W, s.H, s.Fps);
                LastCreatedSource = ready;
                LastOpenTask = Task.FromResult<IVideoSource>(ready);
                return LastOpenTask;
            }

            _tcs = new TaskCompletionSource<IVideoSource>(TaskCreationOptions.RunContinuationsAsynchronously);
            LastOpenTask = _tcs.Task;
            return LastOpenTask;
        }

        public FakeLoopVideoSource CompleteNext(int width, int height, double fps)
        {
            FakeLoopVideoSource src = new(width, height, fps);
            LastCreatedSource = src;
            _tcs!.TrySetResult(src);
            return src;
        }

        public void ReleaseFileSource(IVideoSource source)
        {
            Events.Add("ReleaseFileSource");
            ReleasedSources.Add(source);
        }

        public bool TryProbeFileSize(string path, out int width, out int height) { width = 0; height = 0; return false; }
        public IAudioFileSource? CreateFileAudioSource(string path) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLoopVideoSource(int width, int height, double fps) : IVideoSource, IVideoLoopControl
    {
        private readonly Queue<VideoFrame> _frames = new();
        public SourceInfo Info { get; } = new("FILE", width, height, fps);
        public long DroppedFrames => 0;
        public bool OfflineCompleted => false;
        public List<bool> LoopHistory { get; } = [];
        public List<float> SpeedHistory { get; } = [];
        public int NotifiedConsumedCount { get; private set; }

        public void EnqueueFrame(in VideoFrame frame) => _frames.Enqueue(frame);
        public void SetLoop(bool loop) => LoopHistory.Add(loop);
        public void SetPlaybackSpeed(float speed) => SpeedHistory.Add(speed);
        public void SetOffline(bool offline) { }
        public string Describe() => "fake";
        public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool TryAcquireLatestFrame(out VideoFrame frame)
        {
            if (_frames.Count > 0)
            {
                frame = _frames.Dequeue();
                return true;
            }

            frame = default;
            return false;
        }
        public void ReleaseFrame(in VideoFrame frame) { }
        public void NotifyFrameConsumed() => NotifiedConsumedCount++;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeAssetBackend : IEngineRenderBackend
    {
        private int _nextSlot = 1;
        public List<string> Events { get; } = [];
        public List<GpuTextureRef> UploadedTextures { get; } = [];
        public List<GpuTextureRef> ReleasedTextures { get; } = [];
        public int FlushCount { get; private set; }

        public GpuTextureRef MaskTexture => default;

        public GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public void Submit() { }

        public void PurgeUnlockedResources() { }

        public void InvalidateBackBuffers() { }

        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public void UploadRgba(GpuTextureRef target, ReadOnlySpan<byte> premulRgba, int width, int height)
            => UploadedTextures.Add(target);

        public void ReleaseTexture(GpuTextureRef texture)
        {
            Events.Add("ReleaseTexture");
            ReleasedTextures.Add(texture);
        }

        public GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public void ReleaseExternalTexture(GpuTextureRef texture) => Events.Add("ReleaseExternalTexture");

        public void FlushSynchronous()
        {
            FlushCount++;
            Events.Add("FlushSynchronous");
        }

        public void BlitExternal(GpuTextureRef source, GpuTextureRef destination) { }
        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout) => throw new NotImplementedException();
        public IRenderContext BeginFrame() => throw new NotImplementedException();
        public void EndFrame(IRenderContext context) { }
        public void Present(GpuTextureRef frame, OutputTargets targets) { }
        public void ClearCurrentInput() { }
        public void SetCurrentInput(GpuTextureRef source) { }
        public void CommitHistory(DeckSlot deck, GpuTextureRef frame, int requiredFrames) { }
        public GpuTextureRef HistoryFrame(DeckSlot deck, int framesAgo) => default;
        public void ResetHistory() { }
        public void ReleaseHistory(DeckSlot deck) { }
        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock) { }
        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend) { }
        public void Clear(GpuTextureRef target) { }
        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity, bool swapInputs) { }
        public void UploadMask(ReadOnlySpan<byte> r8, int size) { }
        public void UploadMask(ReadOnlySpan<byte> r8, int width, int height) { }
        public void ApplyMask(GpuTextureRef destination, GpuTextureRef mask) { }
        public void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size) { }
        public void DebugCaptureRgba(GpuTextureRef source, Span<byte> rgba, int size) { }
        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void Dispose() { }
    }
}
