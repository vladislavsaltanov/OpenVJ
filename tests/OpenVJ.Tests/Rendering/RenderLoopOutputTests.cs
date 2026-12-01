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

    private sealed class FakeBackend : IEngineRenderBackend
    {
        private int _nextSlot = 1;
        public GpuTextureRef MaskTexture => default;
        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);
        public void ReleaseTexture(GpuTextureRef texture) { }
        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout)
            => new FakeShader();
        public IRenderContext BeginFrame() => new FakeContext();
        public void EndFrame(IRenderContext context) { }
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
        public void CommitHistory(DeckSlot deck, GpuTextureRef frame) { }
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
