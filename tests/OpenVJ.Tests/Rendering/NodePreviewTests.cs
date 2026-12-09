using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Track 4 node mini-previews: the seqlock store (publish/read/version gating, stale-id drop), the render-thread
/// pump (mid-frame capture of the hovered node only), and the canvas side that decides which card may show a
/// thumbnail. The UI thread never sees a GPU texture — these tests move bytes only.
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
    public void Read_BeforeFirstPublish_ReturnsFalse_EvenWithStaleKnownVersion()
    {
        // Re-hover rebuilds the slot zeroed at version 0; a card holding an older knownVersion must not copy
        // that zero buffer (it flashed the thumbnail black until the next capture landed).
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Array.Fill(destination, (byte)9);
        Assert.False(store.TryRead("n_fx", 42, destination, out long version));
        Assert.Equal(42, version);
        Assert.All(destination, b => Assert.Equal(9, b));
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
    public void RequestedIds_ReflectsTheCurrentRequestSet()
    {
        NodePreviewStore store = new();
        Assert.Empty(store.RequestedIds);

        store.SetRequests(["n_a", "n_b"]);
        Assert.Equal(["n_a", "n_b"], store.RequestedIds);

        store.SetRequests(["n_b"]);
        Assert.Equal(["n_b"], store.RequestedIds);

        store.SetRequests([]);
        Assert.Empty(store.RequestedIds);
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
    public void CaptureStep_PublishesOnlyTheRequestedNode_ThrottledToAbout30Hz()
    {
        FakeBackend backend = new();
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);
        NodePreviewPump pump = new(backend, store);
        GpuTextureRef texture = backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8);

        Assert.False(pump.CaptureStep("n_other", texture)); // not hovered/requested: never captured
        Assert.True(pump.CaptureStep("n_fx", texture));
        Assert.Equal(1, pump.LastPublished);

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.True(store.TryRead("n_fx", 0, destination, out _));
        Assert.All(destination, b => Assert.Equal(42, b));

        // ~30 Hz throttle: the next four step hooks skip, the fifth captures again.
        Assert.False(pump.CaptureStep("n_fx", texture));
        Assert.False(pump.CaptureStep("n_fx", texture));
        Assert.False(pump.CaptureStep("n_fx", texture));
        Assert.False(pump.CaptureStep("n_fx", texture));
        Assert.True(pump.CaptureStep("n_fx", texture));
    }

    [Fact]
    public void SceneHook_CapturesTheHoveredNodeDuringTheFrame()
    {
        FakeBackend backend = new();
        using SceneRenderer scene = new(backend, new FakeEffectHost());
        scene.SetSource(SceneRenderer.CameraSourceId, backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8));

        string hoveredId = scene.Graph.Nodes
            .First(node => node.Kind is NodeKind.Source or NodeKind.Effect or NodeKind.Merge).InstanceId;

        NodePreviewStore store = new();
        store.SetRequests([hoveredId]);
        NodePreviewPump pump = new(backend, store);
        scene.SetPreviewHook((deck, instanceId, texture) =>
        {
            if (deck == scene.EditDeck)
                pump.CaptureStep(instanceId, texture);
        });

        FrameContext ctx = new(1, 0.5);
        IRenderContext render = backend.BeginFrame();
        GpuTextureRef target = backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8);
        scene.Render(in ctx, render, target);

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.True(store.TryRead(hoveredId, 0, destination, out _),
            "the mid-frame hook must publish the hovered node's thumbnail before its slot is reused");
    }

    [Fact]
    public void CaptureStep_WithoutRequests_PublishesNothing()
    {
        FakeBackend backend = new();
        NodePreviewStore store = new();
        NodePreviewPump pump = new(backend, store);

        Assert.False(pump.CaptureStep("n_fx", backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8)));
        Assert.Equal(0, pump.LastPublished);
    }

    [Fact]
    public void BackendWithoutThumbnailSupport_LeavesTheFrameAlone()
    {
        // The default interface implementation returns false, so a backend that never heard of thumbnails
        // still renders and simply shows no preview.
        FakeBackend backend = new() { SupportsThumbnails = false };
        NodePreviewStore store = new();
        store.SetRequests(["n_fx"]);
        NodePreviewPump pump = new(backend, store);

        Assert.False(pump.CaptureStep("n_fx", backend.CreateTexture(1280, 720, TexturePixelFormat.Rgba8)));

        byte[] destination = new byte[NodePreviewStore.ByteCount];
        Assert.False(store.TryRead("n_fx", 0, destination, out _));
    }

    [Fact]
    public void Canvas_RequestsOnlyHoveredVideoNode()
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

        NodeViewModel source = canvas.Nodes.Single(node => node.InstanceId == "n_cam");
        NodeViewModel control = canvas.Nodes.Single(node => node.InstanceId == "n_sine");
        NodeViewModel output = canvas.Nodes.Single(node => node.InstanceId == "n_out");

        Assert.True(source.CanPreview);
        Assert.False(control.CanPreview);
        Assert.False(output.CanPreview);

        // Hover-only: nothing is requested (or captured) until a previewable card is hovered.
        Assert.Empty(canvas.PreviewRequests);
        Assert.False(source.ShowPreview);

        canvas.SetHoveredNode(source);
        Assert.Equal(["n_cam"], canvas.PreviewRequests);
        Assert.True(source.IsHovered);
        Assert.False(source.ShowPreview); // no captured bitmap yet: the floating thumbnail stays hidden
        Assert.Equal(0, source.PreviewOpacity);
        Assert.Equal(100, source.PreviewZIndex); // lifted above sibling cards while hovered

        canvas.SetHoveredNode(control);
        Assert.Empty(canvas.PreviewRequests);
        Assert.False(source.IsHovered);
        Assert.Equal(0, source.PreviewZIndex);
        Assert.True(control.IsHovered);

        canvas.SetHoveredNode(null);
        Assert.Empty(canvas.PreviewRequests);

        // While the card is being dragged, hover-out events (pointer racing the captured card) must not
        // clear the hover: that flickered the thumbnail and rebuilt the store slot mid-drag.
        canvas.SetHoveredNode(source);
        canvas.BeginDrag(source, source.X, source.Y);
        canvas.SetHoveredNode(null);
        Assert.True(source.IsHovered);
        Assert.Equal(["n_cam"], canvas.PreviewRequests);

        // Cards are compact again: the thumbnail floats outside the card instead of inflating its height.
        Assert.Equal(control.Height, source.Height);
    }

    [Fact]
    public void Palette_RequestsOnlyTheHoveredEffect()
    {
        FakeBackend backend = new();
        using SceneRenderer scene = new(backend, new FakeEffectHost());
        EffectBrowserViewModel browser = new();
        browser.Load(scene.Catalog);

        EffectItemViewModel item = browser.All.Single(row => row.Id == "fx.dither");
        Assert.Empty(browser.PreviewRequests);
        Assert.False(item.ShowPreview);

        browser.SetHoveredItem(item);
        Assert.Equal(["fx.dither"], browser.PreviewRequests);
        Assert.True(item.IsHovered);
        Assert.Equal(100, item.PreviewZIndex);
        Assert.Equal(0, item.PreviewOpacity); // nothing captured yet

        browser.SetHoveredItem(null);
        Assert.Empty(browser.PreviewRequests);
        Assert.False(item.IsHovered);
        Assert.Equal(0, item.PreviewZIndex);
    }

    [Fact]
    public void PaletteScheduler_BuildsForAKnownEffect_AndRejectsAnUnknownOne()
    {
        FakeBackend backend = new();
        using SceneRenderer scene = new(backend, new FakeEffectHost());

        using GraphScheduler? scheduler = scene.TryCreateEffectPreviewScheduler("fx.dither");
        Assert.NotNull(scheduler);
        Assert.Null(scene.TryCreateEffectPreviewScheduler("fx.does_not_exist"));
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

        public void CommitHistory(DeckSlot deck, GpuTextureRef frame, int requiredFrames)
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
