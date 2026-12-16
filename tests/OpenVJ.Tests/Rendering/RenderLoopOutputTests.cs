using System.Diagnostics;
using OpenVJ.Core.Capture;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Headless tests for Step 3 output lifecycle: monitor/output-window creation, coalesced resize and disposal
/// execute strictly on the render thread, while <see cref="RenderLoop.Stop"/> drains all pending completion tasks.
/// </summary>
public sealed class RenderLoopOutputTests
{
    [Fact]
    public async Task OutputWindow_AttachResizeDetach_ExecuteOnRenderThread_AndCoalesceResize()
    {
        int callerThread = Environment.CurrentManagedThreadId;
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new();
        List<FakeMonitorOutput> created = [];
        object gate = new();

        using RenderLoop loop = new(host, backend, _ => { },
            createMonitorOutput: (_, _, _) =>
            {
                FakeMonitorOutput output = new(Environment.CurrentManagedThreadId);
                lock (gate)
                    created.Add(output);
                return output;
            });
        loop.Start();

        bool attached = await loop.AttachOutputWindowAsync(new nint(42), 800, 600);
        Assert.True(attached);
        FakeMonitorOutput active = Assert.Single(created);
        Assert.NotEqual(callerThread, active.CreatedThreadId);

        // Enqueue back-to-back resizes before waiting for a frame; at minimum the final size must apply on render thread.
        loop.ResizeOutputWindow(900, 500);
        loop.ResizeOutputWindow(1024, 576);
        await WaitUntilAsync(() => active.LastResizedSize == (1024, 576));
        Assert.NotEqual(callerThread, active.LastResizeThreadId);

        await loop.DetachOutputWindowAsync();
        Assert.True(active.Disposed);
        Assert.NotEqual(callerThread, active.DisposedThreadId);

        Assert.True(loop.Stop());
    }

    [Fact]
    public async Task DetachMonitorAsync_CompletesWhilePaused()
    {
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new();
        FakeMonitorOutput? monitor = null;

        using RenderLoop loop = new(host, backend, _ => { },
            createMonitorOutput: (_, _, _) => monitor = new FakeMonitorOutput(Environment.CurrentManagedThreadId));
        loop.Start();

        Assert.True(await loop.AttachMonitorAsync(new nint(7), 1920, 1080));
        Assert.NotNull(monitor);

        loop.Paused = true;
        await Task.Delay(25);

        await loop.DetachMonitorAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(monitor!.Disposed);
        Assert.True(loop.Stop());
    }

    [Fact]
    public async Task Stop_DrainsActiveOutputs_AndCompletesAfterStopCalls()
    {
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new();
        FakeMonitorOutput? monitor = null;

        using RenderLoop loop = new(host, backend, _ => { },
            createMonitorOutput: (_, _, _) => monitor = new FakeMonitorOutput(Environment.CurrentManagedThreadId));
        loop.Start();

        Assert.True(await loop.AttachMonitorAsync(new nint(9), 1920, 1080));
        Assert.True(loop.Stop());
        Assert.True(monitor!.Disposed);

        // Enqueueing after loop stop must never hang.
        Assert.False(await loop.AttachMonitorAsync(new nint(10), 1920, 1080).WaitAsync(TimeSpan.FromSeconds(1)));
        await loop.DetachMonitorAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task StartRecording_CaptureSize_RendersAtTakeResolutionAndRestoresAfterDisarm()
    {
        FakeRenderHost host = new(1166, 684);
        FakeBackend backend = new();
        int[] sinkSize = new int[2];

        using RenderLoop loop = new(host, backend, _ => { });
        loop.Start();
        await WaitUntilAsync(() => loop.OutputSize == (1166, 684));

        loop.StartRecording((frame, _) =>
        {
            Volatile.Write(ref sinkSize[0], frame.Width);
            Volatile.Write(ref sinkSize[1], frame.Height);
        }, 1920, 1080);

        await WaitUntilAsync(() => Volatile.Read(ref sinkSize[0]) == 1920 && Volatile.Read(ref sinkSize[1]) == 1080);
        Assert.Equal((1920, 1080), loop.OutputSize);

        await loop.DisarmRecordingAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => loop.OutputSize == (1166, 684));
        Assert.True(loop.Stop());
    }

    [Fact]
    public void Recording_DisablesAutoDegradeFrameSkipAndHalfResTarget()
    {
        Assert.False(RenderLoop.ShouldSkipDegradedFrame(recording: true, frameDivisor: 2, frameNumber: 1, hasInput: true));
        Assert.False(RenderLoop.UseHalfResTarget(forceFullRes: false, recording: true, resolutionScale: 0.5f, halfFrameValid: true));

        Assert.True(RenderLoop.ShouldSkipDegradedFrame(recording: false, frameDivisor: 2, frameNumber: 1, hasInput: true));
        Assert.False(RenderLoop.ShouldSkipDegradedFrame(recording: false, frameDivisor: 2, frameNumber: 2, hasInput: true));
        Assert.True(RenderLoop.UseHalfResTarget(forceFullRes: false, recording: false, resolutionScale: 0.5f, halfFrameValid: true));
    }

    [Fact]
    public void PreviewThrottle_OnlySkipsNonFourthFramesWhileRecording()
    {
        Assert.True(RenderLoop.ShouldPresentFrame(recording: false, throttlePreview: true, frameNumber: 1));
        Assert.True(RenderLoop.ShouldPresentFrame(recording: true, throttlePreview: false, frameNumber: 1));
        Assert.False(RenderLoop.ShouldPresentFrame(recording: true, throttlePreview: true, frameNumber: 1));
        Assert.False(RenderLoop.ShouldPresentFrame(recording: true, throttlePreview: true, frameNumber: 2));
        Assert.False(RenderLoop.ShouldPresentFrame(recording: true, throttlePreview: true, frameNumber: 3));
        Assert.True(RenderLoop.ShouldPresentFrame(recording: true, throttlePreview: true, frameNumber: 4));
        Assert.True(RenderLoop.ShouldPresentFrame(recording: true, throttlePreview: true, frameNumber: 0));
    }

    [Fact]
    public void EffectivePacingFps_ThrottledAutoFpsFallsBackTo60()
    {
        Assert.Equal(60, RenderLoop.EffectivePacingFps(60, recording: true, throttlePreview: true));
        Assert.Equal(30, RenderLoop.EffectivePacingFps(30, recording: true, throttlePreview: true));
        Assert.Equal(60, RenderLoop.EffectivePacingFps(0, recording: true, throttlePreview: true));
        Assert.Equal(0, RenderLoop.EffectivePacingFps(0, recording: true, throttlePreview: false));
        Assert.Equal(0, RenderLoop.EffectivePacingFps(0, recording: false, throttlePreview: true));
    }

    [Fact]
    public async Task RecordingPreviewThrottle_AutoFpsPacesSinkFrames()
    {
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new();
        List<long> ticks = [];
        using RenderLoop loop = new(host, backend, _ => { });
        loop.ThrottlePreviewOnRecord = true;
        loop.Start();
        loop.StartRecording((_, _) =>
        {
            lock (ticks)
                ticks.Add(Stopwatch.GetTimestamp());
        });

        await WaitUntilAsync(() =>
        {
            lock (ticks)
                return ticks.Count >= 6;
        });
        long[] captured;
        lock (ticks)
            captured = [.. ticks];
        await loop.DisarmRecordingAsync().WaitAsync(TimeSpan.FromSeconds(2));

        double spanMs = (captured[^1] - captured[0]) * 1000.0 / Stopwatch.Frequency;
        // With Output fps=Auto and Present throttled, an unpaced loop would burst 6+ frames in a few ms;
        // the 60 Hz fallback keeps roughly 16.7 ms between frames.
        Assert.True(spanMs >= (captured.Length - 1) * 10.0, $"sink frames bursted in {spanMs:0.0} ms");
        Assert.True(loop.Stop());
    }

    [Fact]
    public async Task DisarmRecordingAsync_And_RunGpuCleanupAsync_ExecuteOnRenderThreadAndDrainWhilePaused()
    {
        int callerThread = Environment.CurrentManagedThreadId;
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new();
        int sinkCalls = 0;

        using RenderLoop loop = new(host, backend, _ => { });
        loop.Start();

        loop.StartRecording((_, _) => Interlocked.Increment(ref sinkCalls));
        await WaitUntilAsync(() => Volatile.Read(ref sinkCalls) >= 2);

        await loop.DisarmRecordingAsync().WaitAsync(TimeSpan.FromSeconds(2));
        int countAfterDisarm = Volatile.Read(ref sinkCalls);
        await Task.Delay(25);
        Assert.Equal(countAfterDisarm, Volatile.Read(ref sinkCalls));

        int cleanupThread = 0;
        await loop.RunGpuCleanupAsync(() => cleanupThread = Environment.CurrentManagedThreadId)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotEqual(0, cleanupThread);
        Assert.NotEqual(callerThread, cleanupThread);

        // Even while paused, GPU cleanup must run on the render thread and never hang.
        loop.Paused = true;
        await Task.Delay(20);
        bool pausedRan = false;
        await loop.RunGpuCleanupAsync(() => pausedRan = true).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(pausedRan);

        Assert.True(loop.Stop());

        // Cleanup submitted after stop runs inline and completes immediately.
        bool afterStopRan = false;
        await loop.RunGpuCleanupAsync(() => afterStopRan = true).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(afterStopRan);
    }

    [Fact]
    public async Task StartupCreateFrameTargetFailure_ReleasesPartialTextures_DisposesSources_AndMarksLoopExited()
    {
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new() { FailCreateTextureOnCall = 3 };
        FakeVideoSource pendingFile = new();

        using RenderLoop loop = new(host, backend, _ => { }, createMonitorOutput: (_, _, _) => new FakeMonitorOutput(0));
        loop.SetFileSource(pendingFile, "src.file:broken.mp4");
        loop.Start();

        await WaitUntilAsync(() => !loop.IsRunning);
        Assert.Equal(2, backend.ReleasedTextures.Count);
        Assert.True(pendingFile.Disposed);

        // Post-failure shutdown drain must complete immediately rather than hanging callers.
        Assert.False(await loop.AttachMonitorAsync(new nint(1), 640, 480).WaitAsync(TimeSpan.FromSeconds(1)));
        bool cleanupRan = false;
        await loop.RunGpuCleanupAsync(() => cleanupRan = true).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(cleanupRan);
    }

    [Fact]
    public async Task LiveEndFrameFailure_StillReleasesAcquiredSourceFrame()
    {
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new() { ThrowOnEndFrame = true };
        FakeVideoSource camera = new();

        using RenderLoop loop = new(host, backend, _ => { }, source: camera);
        loop.Start();

        await WaitUntilAsync(() => Volatile.Read(ref camera.ReleaseCount) >= 2);
        Assert.True(loop.Stop());
        Assert.Equal(Volatile.Read(ref camera.AcquireCount), Volatile.Read(ref camera.ReleaseCount));
    }

    [Fact]
    public async Task OfflineBeginFrameFailure_StillReleasesAndNotifiesFrameConsumed()
    {
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new() { ThrowOnBeginFrame = true };
        FakeVideoSource file = new();

        using RenderLoop loop = new(host, backend, _ => { });
        loop.Start();
        loop.BeginOfflinePass(30, file, "src.file:offline.mp4");

        await WaitUntilAsync(() => Volatile.Read(ref file.NotifyConsumedCount) >= 2);
        loop.EndOfflinePass();
        Assert.True(loop.Stop());
        Assert.Equal(Volatile.Read(ref file.AcquireCount), Volatile.Read(ref file.ReleaseCount));
        Assert.Equal(Volatile.Read(ref file.AcquireCount), Volatile.Read(ref file.NotifyConsumedCount));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for render loop condition.");
            await Task.Delay(5);
        }
    }

    private sealed class FakeMonitorOutput(int createdThreadId) : IMonitorOutput
    {
        public int CreatedThreadId { get; } = createdThreadId;
        public int LastResizeThreadId { get; private set; }
        public int DisposedThreadId { get; private set; }
        public (int Width, int Height) LastResizedSize { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsAvailable => !Disposed;

        public bool Present(GpuTextureRef frame) => !Disposed;

        public void Resize(int width, int height)
        {
            LastResizeThreadId = Environment.CurrentManagedThreadId;
            LastResizedSize = (width, height);
        }

        public void Dispose()
        {
            DisposedThreadId = Environment.CurrentManagedThreadId;
            Disposed = true;
        }
    }

    private sealed class FakeRenderHost(int width, int height) : IRenderHost
    {
        public int Width { get; private set; } = width;
        public int Height { get; private set; } = height;
        public bool IsOccluded => false;
        public bool CheckOccluded() => false;
        public void Resize(int width, int height) { Width = width; Height = height; }
    }

    private sealed class FakeVideoSource : IVideoSource
    {
        public int AcquireCount;
        public int ReleaseCount;
        public int NotifyConsumedCount;
        public bool Disposed { get; private set; }
        public SourceInfo Info { get; } = new("TestCam", 64, 64, 30);
        public bool OfflineCompleted => false;
        public long DroppedFrames => 0;
        public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool TryAcquireLatestFrame(out VideoFrame frame)
        {
            Interlocked.Increment(ref AcquireCount);
            frame = new VideoFrame(
                new GpuTextureRef(99, 64, 64, TexturePixelFormat.Rgba8),
                new nint(99),
                1,
                0.0,
                ColorMatrix.Bt709,
                ColorRange.Full,
                64,
                64);
            return true;
        }
        public void ReleaseFrame(in VideoFrame frame) => Interlocked.Increment(ref ReleaseCount);
        public void NotifyFrameConsumed() => Interlocked.Increment(ref NotifyConsumedCount);
        public void SetOffline(bool offline) { }
        public string Describe() => "FakeVideoSource";
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeBackend : IEngineRenderBackend
    {
        private int _nextSlot = 1;
        private int _createCount;
        public int FailCreateTextureOnCall { get; init; }
        public bool ThrowOnBeginFrame { get; init; }
        public bool ThrowOnEndFrame { get; init; }
        public List<GpuTextureRef> ReleasedTextures { get; } = [];
        public GpuTextureRef MaskTexture => default;
        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
        {
            if (FailCreateTextureOnCall > 0 && Interlocked.Increment(ref _createCount) == FailCreateTextureOnCall)
                throw new InvalidOperationException("Simulated CreateTexture failure");
            return new(_nextSlot++, width, height, format);
        }
        public void ReleaseTexture(GpuTextureRef texture)
        {
            if (texture.IsValid)
                ReleasedTextures.Add(texture);
        }
        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout)
            => new FakeShader();
        public IRenderContext BeginFrame() => ThrowOnBeginFrame
            ? throw new InvalidOperationException("Simulated BeginFrame failure")
            : new FakeContext();
        public void EndFrame(IRenderContext context)
        {
            if (ThrowOnEndFrame)
                throw new InvalidOperationException("Simulated EndFrame failure");
        }
        public void Present(GpuTextureRef frame, OutputTargets targets) => Thread.Sleep(2);
        public GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);
        public void Submit() { }
        public void FlushSynchronous() { }
        public void PurgeUnlockedResources() { }
        public void InvalidateBackBuffers() { }
        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);
        public GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);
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
        public void UploadMask(ReadOnlySpan<byte> r8, int size) { }
        public void UploadMask(ReadOnlySpan<byte> r8, int width, int height) { }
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
        private sealed class FakeContext : IRenderContext
        {
            public GpuTextureRef GetHistoryFrame(int framesAgo) => default;
            public GpuTextureRef GetMaskTexture() => default;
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
