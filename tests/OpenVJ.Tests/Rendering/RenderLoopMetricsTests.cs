using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Inference;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Effects;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Deterministic <see cref="FakeTimeProvider"/> + <see cref="IFramePacer"/> tests for §15.1 HUD metrics:
/// <c>MaskAgeMs</c>, <c>MaskAgeFrames</c>, per-source <c>DroppedFrames</c>, and worst-case hold-last-value
/// <c>EventToPixelMs</c>.
/// </summary>
public sealed class RenderLoopMetricsTests
{
    [Fact]
    public async Task Report_EmitsMaskAge_DroppedFrames_AndHoldsWorstCaseEventToPixelMs()
    {
        FakeTimeProvider time = new();
        FakeFramePacer pacer = new(time);
        FakeRenderHost host = new(1280, 720);
        FakeBackend backend = new(time);
        FakeVideoSource source = new(droppedFrames: 3);
        FakeMaskSource mask = new(droppedFrames: 5);
        EffectHost effectHost = new(backend);
        EffectRegistry registry = new();
        foreach (IEffect effect in EffectCatalog.CreateAll(effectHost))
            registry.Register(effect);
        SceneRenderer scene = new(backend, effectHost, registry);
        scene.SetScene(SceneRenderer.DefaultScene);

        CommandQueue queue = new(time);
        List<FrameMetrics> reports = [];
        object reportGate = new();

        using RenderLoop loop = new(
            host, backend,
            metrics =>
            {
                lock (reportGate)
                    reports.Add(metrics);
            },
            source: source,
            mask: mask,
            scene: scene,
            commands: queue,
            timeProvider: time,
            framePacer: pacer);

        loop.Start();

        // Wait for at least one frame to run so _hasInput becomes true and frame timestamps advance cleanly.
        await WaitUntilAsync(() => backend.Presents >= 2);

        // Enqueue two commands separated by 12 ms before the next frame advances time through Present.
        Assert.True(queue.TryEnqueue(new FrameCommand(CommandKind.SetCrossfader, 0, 0, 0.5f, float.NaN)));
        time.Advance(TimeSpan.FromMilliseconds(12));
        Assert.True(queue.TryEnqueue(new FrameCommand(CommandKind.SetCrossfader, 0, 0, 0.6f, float.NaN)));

        // Advance past the 0.5 s report window while frames present (each fake Present advances FakeTimeProvider by 10 ms).
        int baselineReports;
        lock (reportGate)
            baselineReports = reports.Count;
        await WaitUntilAsync(() =>
        {
            lock (reportGate)
                return reports.Count > baselineReports && reports[^1].EventToPixelMs is not null;
        });

        FrameMetrics firstWithCommand;
        lock (reportGate)
            firstWithCommand = reports[^1];

        Assert.NotNull(firstWithCommand.EventToPixelMs);
        // Earliest command was 12 ms older than the second, plus Present time (>= 10 ms), so worst-case >= 22 ms.
        Assert.True(firstWithCommand.EventToPixelMs >= 22.0,
            $"Expected worst-case EventToPixelMs >= 22 ms, got {firstWithCommand.EventToPixelMs}");
        Assert.Equal(3, firstWithCommand.CaptureDroppedFrames);
        Assert.Equal(0, firstWithCommand.FileDroppedFrames);
        Assert.Equal(5, firstWithCommand.MaskDroppedFrames);

        // Publish a mask stamped at an earlier frame from the same FakeTimeProvider domain and wait for the next report.
        double maskTimestamp = Math.Max(0, backend.LastPresentElapsedSeconds - 0.04);
        mask.EnqueueMask(new PersonMask(new byte[256 * 256], 256, 256, FrameIndex: 1, TimestampSeconds: maskTimestamp));

        int countBeforeNext;
        lock (reportGate)
            countBeforeNext = reports.Count;
        await WaitUntilAsync(() =>
        {
            lock (reportGate)
                return reports.Count > countBeforeNext && reports[^1].MaskAgeMs is not null;
        });

        FrameMetrics heldReport;
        lock (reportGate)
            heldReport = reports[^1];

        // Even with zero commands in this subsequent window, EventToPixelMs holds the last measured latency.
        Assert.Equal(firstWithCommand.EventToPixelMs, heldReport.EventToPixelMs);
        Assert.NotNull(heldReport.MaskAgeMs);
        Assert.True(heldReport.MaskAgeMs >= 40.0);
        Assert.NotNull(heldReport.MaskAgeFrames);
        Assert.True(heldReport.MaskAgeFrames >= 1);

        Assert.True(loop.Stop());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for RenderLoop metrics.");
            await Task.Delay(5);
        }
    }

    private sealed class FakeFramePacer(FakeTimeProvider time) : IFramePacer
    {
        public bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds) => stopSignal.Wait(1);

        public void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider clock)
        {
            if (clock.GetTimestamp() < targetTimestamp)
                time.Advance(clock.GetElapsedTime(clock.GetTimestamp(), targetTimestamp));
        }

        public void SleepMilliseconds(int milliseconds)
        {
            if (milliseconds > 0)
                time.Advance(TimeSpan.FromMilliseconds(milliseconds));
        }
    }

    private sealed class FakeVideoSource(long droppedFrames) : IVideoSource
    {
        public SourceInfo Info => new("FAKE", 1280, 720, 60);
        public long DroppedFrames => droppedFrames;
        public bool OfflineCompleted => false;
        public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool TryAcquireLatestFrame(out VideoFrame frame) { frame = default; return false; }
        public void ReleaseFrame(in VideoFrame frame) { }
        public string Describe() => "fake";
        public void SetOffline(bool offline) { }
        public void NotifyFrameConsumed() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeMaskSource(long droppedFrames) : IMaskSource
    {
        private PersonMask? _pending;
        public MaskBackendInfo Backend => new("FakeEP", 0.5, 2000, "test");
        public bool Enabled { get; set; } = true;
        public long DroppedFrames => droppedFrames;

        public void EnqueueMask(PersonMask mask) => _pending = mask;
        public bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds) => true;

        public bool TryAcquireLatestMask(out PersonMask mask)
        {
            if (_pending is { } ready)
            {
                _pending = null;
                mask = ready;
                return true;
            }
            mask = default;
            return false;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeRenderHost(int width, int height) : IRenderHost
    {
        public int Width => width;
        public int Height => height;
        public bool IsOccluded => false;
        public bool CheckOccluded() => false;
        public void Resize(int width1, int height1) { }
    }

    private sealed class FakeBackend(FakeTimeProvider time) : IEngineRenderBackend
    {
        private readonly long _start = time.GetTimestamp();
        private int _nextSlot = 1;
        private int _presents;

        public int Presents => Volatile.Read(ref _presents);
        public double LastPresentElapsedSeconds => time.GetElapsedTime(_start).TotalSeconds;
        public GpuTextureRef MaskTexture => default;
        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public void ReleaseTexture(GpuTextureRef texture) { }
        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout) => new FakeShader();
        public IRenderContext BeginFrame() => new FakeContext();
        public void EndFrame(IRenderContext context) { }

        public void Present(GpuTextureRef frame, OutputTargets targets)
        {
            time.Advance(TimeSpan.FromMilliseconds(10));
            Interlocked.Increment(ref _presents);
            Thread.Sleep(1);
        }

        public GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public void Submit() { }
        public void FlushSynchronous() { }
        public void PurgeUnlockedResources() { }
        public void InvalidateBackBuffers() { }
        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
        public GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format) => new(_nextSlot++, width, height, format);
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
