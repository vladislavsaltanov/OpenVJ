using Microsoft.Extensions.Time.Testing;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Inference;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Headless verification of Track 4 mask lifecycle inside <see cref="RenderLoop"/>: deterministic interval=1 offline
/// inference, source dimension forwarding, rectangular R8 mask uploads, and state resets across boundaries.
/// </summary>
public sealed class RenderLoopMaskTests
{
    [Fact]
    public async Task OfflinePass_ResetsMaskOnEntryAndExit_SubmitsEveryFrameWithSourceSize_AndUploadsRectangularMask()
    {
        FakeTimeProvider time = new(DateTimeOffset.UtcNow);
        FakeRenderHost host = new(1280, 720);
        FakeMaskBackend backend = new();
        FakeMaskSource mask = new(maskWidth: 256, maskHeight: 144);
        FakeOfflineVideoSource offlineSource = new(framesToProduce: 3);

        using RenderLoop loop = new(host, backend, _ => { }, source: null, mask: mask, timeProvider: time);
        loop.BeginOfflinePass(1000.0, offlineSource, "file-1");
        loop.Start();

        await WaitUntilAsync(() => loop.OfflineProgress.Done, time);

        Assert.Null(loop.OfflineProgress.Error);
        Assert.Equal(3L, loop.OfflineProgress.Frame);
        long[] offlineFrames = mask.SnapshotSubmittedFrames();

        loop.EndOfflinePass();
        await WaitUntilAsync(() => mask.ResetStateCount >= 2, time);
        Assert.True(loop.Stop());

        Assert.Equal([0L, 1L, 2L], offlineFrames);
        Assert.All(mask.SubmittedSourceSizes, size => Assert.Equal((1280, 720), size));
        Assert.Contains((256, 144), backend.UploadedMaskSizes);
        Assert.True(mask.ResetStateCount >= 2, $"Expected entry+exit ResetState, got {mask.ResetStateCount}.");
    }

    [Fact]
    public async Task LiveLoop_ResetsMaskState_OnFileSwapAndTargetRebuild()
    {
        FakeTimeProvider time = new(DateTimeOffset.UtcNow);
        FakeRenderHost host = new(1280, 720);
        FakeMaskBackend backend = new();
        FakeMaskSource mask = new(maskWidth: 256, maskHeight: 144);
        FakeLiveVideoSource camera = new();

        using RenderLoop loop = new(host, backend, _ => { }, source: camera, mask: mask, timeProvider: time);
        loop.Start();

        await WaitUntilAsync(() => mask.SubmittedFrames.Count >= 1, time);
        int resetsBefore = mask.ResetStateCount;

        loop.SetFileSource(new FakeLiveVideoSource(), "file-1");
        await WaitUntilAsync(() => mask.ResetStateCount > resetsBefore, time);
        int resetsAfterOpen = mask.ResetStateCount;

        loop.RequestResize(640, 360);
        await WaitUntilAsync(() => mask.ResetStateCount > resetsAfterOpen, time);
        int resetsAfterResize = mask.ResetStateCount;

        loop.CloseFile();
        await WaitUntilAsync(() => mask.ResetStateCount > resetsAfterResize, time);

        Assert.True(loop.Stop());
    }

    private static async Task WaitUntilAsync(Func<bool> condition, FakeTimeProvider time)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(5));
            await Task.Delay(10);
        }

        Assert.True(condition(), "Timed out waiting for RenderLoop mask condition.");
    }

    private sealed class FakeMaskSource(int maskWidth, int maskHeight) : IMaskSource
    {
        private readonly object _gate = new();
        private readonly byte[] _maskBytes = new byte[maskWidth * maskHeight];
        private PersonMask _latest;
        private bool _hasMask;

        public MaskBackendInfo Backend => new("FakeDirectML", 5.0, 30.0, string.Empty);
        public long DroppedFrames => 0;
        public bool Enabled { get; set; } = true;
        public int ResetStateCount { get; private set; }
        public List<long> SubmittedFrames { get; } = [];
        public List<(int Width, int Height)> SubmittedSourceSizes { get; } = [];

        public long[] SnapshotSubmittedFrames()
        {
            lock (_gate)
                return [.. SubmittedFrames];
        }

        public void ResetState()
        {
            lock (_gate)
                ResetStateCount++;
        }

        public bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds)
            => TrySubmit(rgb, size, frameIndex, timestampSeconds, size, size);

        public bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds,
            int sourceWidth, int sourceHeight)
        {
            lock (_gate)
            {
                SubmittedFrames.Add(frameIndex);
                SubmittedSourceSizes.Add((sourceWidth, sourceHeight));
                _maskBytes.AsSpan().Fill(200);
                _latest = new PersonMask(_maskBytes, maskWidth, maskHeight, frameIndex, timestampSeconds);
                _hasMask = true;
                return true;
            }
        }

        public bool TryAcquireLatestMask(out PersonMask mask)
        {
            lock (_gate)
            {
                mask = _latest;
                bool result = _hasMask;
                _hasMask = false;
                return result;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLiveVideoSource : IVideoSource
    {
        private long _frameIndex;
        private static readonly GpuTextureRef FrameTex = new(99, 1280, 720, TexturePixelFormat.Rgba8);

        public SourceInfo Info => new("CAM", 1280, 720, 60);
        public long DroppedFrames => 0;
        public bool OfflineCompleted => false;
        public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;

        public bool TryAcquireLatestFrame(out VideoFrame frame)
        {
            long index = ++_frameIndex;
            frame = new VideoFrame(FrameTex, new nint(100), index, index / 60.0, ColorMatrix.Bt709, ColorRange.Full, 1280, 720);
            return true;
        }

        public void ReleaseFrame(in VideoFrame frame) { }
        public string Describe() => "live";
        public void SetOffline(bool offline) { }
        public void NotifyFrameConsumed() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOfflineVideoSource(int framesToProduce) : IVideoSource
    {
        private int _emitted;
        private static readonly GpuTextureRef FrameTex = new(199, 1280, 720, TexturePixelFormat.Rgba8);

        public SourceInfo Info => new("FILE", 1280, 720, 30);
        public long DroppedFrames => 0;
        public bool OfflineCompleted => _emitted >= framesToProduce;
        public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;

        public bool TryAcquireLatestFrame(out VideoFrame frame)
        {
            if (_emitted >= framesToProduce)
            {
                frame = default;
                return false;
            }

            _emitted++;
            frame = new VideoFrame(FrameTex, new nint(200), _emitted, _emitted / 30.0, ColorMatrix.Bt709, ColorRange.Full, 1280, 720);
            return true;
        }

        public void ReleaseFrame(in VideoFrame frame) { }
        public string Describe() => "offline";
        public void SetOffline(bool offline) { }
        public void NotifyFrameConsumed() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeRenderHost(int width, int height) : IRenderHost
    {
        public int Width { get; private set; } = width;
        public int Height { get; private set; } = height;
        public bool IsOccluded => false;
        public bool CheckOccluded() => false;
        public void Resize(int width, int height) { Width = width; Height = height; }
    }

    private sealed class FakeMaskBackend : IEngineRenderBackend
    {
        private int _nextSlot = 1;
        public List<(int Width, int Height)> UploadedMaskSizes { get; } = [];
        public GpuTextureRef MaskTexture { get; private set; }
        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public void ReleaseTexture(GpuTextureRef texture) { }
        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout) => new FakeShader();
        public IRenderContext BeginFrame() => new FakeContext(MaskTexture);
        public void EndFrame(IRenderContext context) { }
        public void Present(GpuTextureRef frame, OutputTargets targets) => Thread.Sleep(2);
        public GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public void Submit() { }
        public void FlushSynchronous() { }
        public void PurgeUnlockedResources() { }
        public void InvalidateBackBuffers() { }
        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public void ReleaseExternalTexture(GpuTextureRef texture) { }
        public void SetCurrentInput(GpuTextureRef frame) { }
        public void CommitHistory(DeckSlot deck, GpuTextureRef frame, int requiredFrames) { }
        public GpuTextureRef HistoryFrame(DeckSlot deck, int framesAgo) => default;
        public void ResetHistory() { }
        public void ReleaseHistory(DeckSlot deck) { }
        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock) { }
        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend) { }
        public void Clear(GpuTextureRef target) { }
        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity, bool swapInputs) { }
        public void UploadMask(ReadOnlySpan<byte> r8, int size) => UploadMask(r8, size, size);

        public void UploadMask(ReadOnlySpan<byte> r8, int width, int height)
        {
            UploadedMaskSizes.Add((width, height));
            MaskTexture = new(_nextSlot++, width, height, TexturePixelFormat.R8);
        }

        public void UploadRgba(GpuTextureRef target, ReadOnlySpan<byte> premulRgba, int width, int height) { }
        public void ApplyMask(GpuTextureRef destination, GpuTextureRef mask) { }
        public void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size) { }
        public void DebugCaptureRgba(GpuTextureRef source, Span<byte> rgba, int size) { }
        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void BlitExternal(GpuTextureRef source, GpuTextureRef destination) { }
        public void Dispose() { }

        private sealed class FakeShader : ICompiledShader { public void Dispose() { } }
        private sealed class FakeContext(GpuTextureRef maskTexture) : IRenderContext
        {
            public GpuTextureRef GetHistoryFrame(int framesAgo) => default;
            public GpuTextureRef GetMaskTexture() => maskTexture;
            public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8) => default;
            public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock) { }
            public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal) { }
            public void Clear(GpuTextureRef target) { }
            public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
            public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
            public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
            public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity, bool swapInputs) { }
        }
    }
}
