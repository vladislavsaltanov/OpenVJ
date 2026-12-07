using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Track 4 node mini-previews: the seqlock store (publish/read/version gating, stale-id drop), the render-thread
/// pump (round-robin plus per-frame budget), and the canvas side that decides which cards may show a thumbnail.
/// The UI thread never sees a GPU texture — these tests move bytes only.
/// </summary>
public sealed class NodePreviewTests
{
    private static byte[] Frame(byte fill)
    {
        byte[] rgba = new byte[NodePreviewStore.ByteCount];
        Array.Fill(rgba, fill);
        return rgba;
    }

    [Fact]
    public void Publish_ThenRead_CopiesTheBytesAndBumpsTheVersion()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);

        Assert.Equal(1, store.SlotCount);
        Assert.True(store.Publish("n_fx", Frame(7)));

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.True(store.TryRead("n_fx", 0, destination, out long version));
        Assert.True(version > 0);
        Assert.All(destination, b => Assert.Equal(7, b));
    }

    [Fact]
    public void Read_WithTheKnownVersion_ReturnsFalseAndCopiesNothing()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);
        store.Publish("n_fx", Frame(7));

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.True(store.TryRead("n_fx", 0, destination, out long version));

        Array.Fill(destination, (byte)0);
        Assert.False(store.TryRead("n_fx", version, destination, out long same));
        Assert.Equal(version, same);
        Assert.All(destination, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Publish_ForAnIdThatIsNotRequested_IsRejected()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);

        Assert.False(store.Publish("n_other", Frame(9)));
        Assert.False(store.IsRequested("n_other"));
    }

    [Fact]
    public void Read_ForAnIdThatIsNotRequested_IsRejected()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.False(store.TryRead("n_gone", 0, destination, out long version));
        Assert.Equal(0, version);
    }

    [Fact]
    public void RequestSwap_DropsStaleIds_AndKeepsSlotsForSurvivors()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_a", "n_b"]);
        store.Publish("n_a", Frame(1));
        store.Publish("n_b", Frame(2));

        store.SetRequests(["n_b"]);
        Assert.Equal(1, store.SlotCount);
        Assert.False(store.IsRequested("n_a"));
        Assert.False(store.Publish("n_a", Frame(3)));

        // The surviving id moved to a fresh slot, so the card must wait for the next publish instead of
        // reading a thumbnail that belonged to the old layout.
        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.False(store.TryRead("n_b", 0, destination, out _));

        Assert.True(store.Publish("n_b", Frame(2)));
        Assert.True(store.TryRead("n_b", 0, destination, out _));
        Assert.All(destination, b => Assert.Equal(2, b));
    }

    [Fact]
    public void SetRequests_WithAnUnchangedSet_KeepsTheExistingSlots()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_a", "n_b"]);
        store.Publish("n_a", Frame(1));

        store.SetRequests(["n_a", "n_b"]);
        store.SetRequests(["n_a", "n_b"]);

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.True(store.TryRead("n_a", 0, destination, out _));
    }

    [Fact]
    public void Publish_WithATooSmallBuffer_IsRejected()
    {
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);

        Assert.False(store.Publish("n_fx", new byte[16]));
    }

    [Fact]
    public void Pump_WalksStepsRoundRobin_WithinThePerFrameBudget()
    {
        FakeBackend backend = new();
        using SceneRenderer scene = new(backend, new FakeEffectHost());
        scene.SetSource(SceneRenderer.CameraSourceId, backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8));

        NodePreviewStore store = new();
        NodePreviewPump pump = new(backend, store);

        FrameContext ctx = new(1, 0.5);
        IRenderContext render = backend.BeginFrame();
        GpuTextureRef target = backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8);
        scene.Render(in ctx, render, target);

        int steps = scene.NodeStepCount;
        Assert.True(steps > 0, "the default bank must have video steps");

        // Requests are published from what the frame actually produced, so the store only holds live ids.
        IReadOnlyList<string> ids = PreviewIds(scene);
        Assert.NotEmpty(ids);
        store.SetRequests(ids);

        int total = 0;
        int frames = 0;
        while (total < ids.Count && frames < steps * 4)
        {
            total += pump.Run(scene);
            frames++;
        }

        Assert.True(total >= ids.Count, "every requested node must be reached by the round-robin");
        Assert.True(pump.LastPublished <= NodePreviewPump.MaxCapturesPerFrame);
    }

    [Fact]
    public void Pump_WithoutRequests_PublishesNothing()
    {
        FakeBackend backend = new();
        using SceneRenderer scene = new(backend, new FakeEffectHost());
        scene.SetSource(SceneRenderer.CameraSourceId, backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8));

        NodePreviewStore store = new();
        NodePreviewPump pump = new(backend, store);

        FrameContext ctx = new(1, 0.5);
        IRenderContext render = backend.BeginFrame();
        GpuTextureRef target = backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8);
        scene.Render(in ctx, render, target);

        Assert.Equal(0, pump.Run(scene));
    }

    [Fact]
    public void BackendWithoutThumbnailSupport_LeavesTheFrameAlone()
    {
        // The default interface implementation returns false, so a backend that never heard of thumbnails
        // still renders and simply shows no preview.
        FakeBackend backend = new() { SupportsThumbnails = false };
        using SceneRenderer scene = new(backend, new FakeEffectHost());
        scene.SetSource(SceneRenderer.CameraSourceId, backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8));

        NodePreviewStore store = new();
        NodePreviewPump pump = new(backend, store);

        FrameContext ctx = new(1, 0.5);
        IRenderContext render = backend.BeginFrame();
        GpuTextureRef target = backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8);
        scene.Render(in ctx, render, target);

        store.SetRequests(PreviewIds(scene));

        Assert.Equal(0, pump.Run(scene));
    }

    [Fact]
    public void Canvas_RequestsOnlyVideoNodes()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.Load(SceneGraph.Create(
            [
                new SceneNode("n_cam", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                new SceneNode("n_fx", NodeKind.Effect, "fx.dither", true, SceneNode.EmptyParams),
                new SceneNode("n_merge", NodeKind.Merge, "core.merge", true, SceneNode.EmptyParams),
                new SceneNode("n_sine", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
                new SceneNode("n_rr", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_cam", "n_fx", 0), new SceneEdge("n_fx", "n_merge", 0), new SceneEdge("n_merge", "n_out", 0)]));

        Assert.Equal(["n_cam", "n_fx", "n_merge"], canvas.PreviewRequests);

        NodeViewModel source = canvas.Nodes.Single(node => node.InstanceId == "n_cam");
        NodeViewModel control = canvas.Nodes.Single(node => node.InstanceId == "n_sine");
        NodeViewModel output = canvas.Nodes.Single(node => node.InstanceId == "n_out");

        Assert.True(source.CanPreview);
        Assert.False(control.CanPreview);
        Assert.False(output.CanPreview);

        // The preview band makes a video card taller than a control card, and the layout row pitch follows it.
        Assert.True(source.Height > control.Height);
    }

    private static IReadOnlyList<string> PreviewIds(SceneRenderer scene)
    {
        List<string> ids = new();
        for (int step = 0; step < scene.NodeStepCount; step++)
        {
            if (scene.TryGetNodeOutput(step, out string instanceId, out _))
                ids.Add(instanceId);
        }

        return ids;
    }

    private sealed class FakeEffectHost : IEffectHost
    {
        public string ResolveAssetPath(string relativePath) => relativePath;

        public void Log(string message)
        {
        }

        public bool SupportsShaderLanguage(ShaderLanguage language) => true;

        public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
            => new FakeShader();

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => default;

        public void ReleaseTexture(GpuTextureRef texture)
        {
        }

        private sealed class FakeShader : ICompiledShader
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class FakeBackend : IEngineRenderBackend
    {
        private int _nextSlot = 1;

        public bool SupportsThumbnails { get; init; } = true;

        public GpuTextureRef MaskTexture => default;

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public void ReleaseTexture(GpuTextureRef texture)
        {
        }

        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout)
            => new FakeShader();

        public IRenderContext BeginFrame() => new FakeContext(this);

        public void EndFrame(IRenderContext context)
        {
        }

        public void Present(GpuTextureRef frame, OutputTargets targets)
        {
        }

        public GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public void Submit()
        {
        }

        public void FlushSynchronous()
        {
        }

        public void PurgeUnlockedResources()
        {
        }

        public void InvalidateBackBuffers()
        {
        }

        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format)
            => new(_nextSlot++, width, height, format);

        public void ReleaseExternalTexture(GpuTextureRef texture)
        {
        }

        public void SetCurrentInput(GpuTextureRef frame)
        {
        }

        public void CommitHistory(DeckSlot deck, GpuTextureRef frame)
        {
        }

        public GpuTextureRef HistoryFrame(DeckSlot deck, int framesAgo) => default;

        public void ResetHistory()
        {
        }

        public void ReleaseHistory(DeckSlot deck)
        {
        }

        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend)
        {
        }

        public void Clear(GpuTextureRef target)
        {
        }

        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
            bool swapInputs)
        {
        }

        public void UploadMask(ReadOnlySpan<byte> r8, int size)
        {
        }

        public void UploadMask(ReadOnlySpan<byte> r8, int width, int height)
        {
        }

        public void UploadRgba(GpuTextureRef target, ReadOnlySpan<byte> premulRgba, int width, int height)
        {
        }

        public void ApplyMask(GpuTextureRef destination, GpuTextureRef mask)
        {
        }

        public void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size)
        {
        }

        public bool TryCaptureRgba(GpuTextureRef source, Span<byte> rgba, int width, int height)
        {
            if (!SupportsThumbnails || rgba.Length < width * height * 4)
                return false;

            rgba[..(width * height * 4)].Fill(42);
            return true;
        }

        public void DebugCaptureRgba(GpuTextureRef source, Span<byte> rgba, int size)
        {
        }

        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
            ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
            GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
            ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void BlitExternal(GpuTextureRef source, GpuTextureRef destination)
        {
        }

        public void Dispose()
        {
        }

        private sealed class FakeShader : ICompiledShader
        {
            public void Dispose()
            {
            }
        }

        private sealed class FakeContext(FakeBackend owner) : IRenderContext
        {
            public GpuTextureRef GetHistoryFrame(int framesAgo) => default;

            public GpuTextureRef GetMaskTexture() => default;

            public GpuTextureRef RentTempTexture(int width, int height,
                TexturePixelFormat format = TexturePixelFormat.Rgba8)
                => owner.RentTempTexture(width, height, format);

            public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
            {
            }

            public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
                ReadOnlySpan<byte> uniformBlock)
            {
            }

            public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
                GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
            {
            }

            public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
                ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
            {
            }

            public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
            {
            }

            public void Clear(GpuTextureRef target)
            {
            }

            public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
                bool swapInputs)
            {
            }
        }
    }
}
