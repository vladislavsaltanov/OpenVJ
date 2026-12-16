using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Effects.Catalog;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Catalog contract for the feedback pack (spec §7.4): every pass compiles headless, declares both the
/// <c>srcTex</c> and <c>histTex</c> children, the instance reports the ring depth the table asks for, and the
/// params match the spec ids. Feedback is a history-ring feature, so a missed <c>histTex</c> would draw a
/// plain copy of the frame instead of failing loudly.
/// </summary>
public sealed class FeedbackCatalogTests
{
    private static readonly IEffectHost StubHost = new CompilingEffectHost();
    private static readonly FrameInfo Frame720 = new(1280, 720, 60, ColorMatrix.Bt709, ColorRange.Full);
    private static readonly GpuTextureRef SourceTexture = new(2, 1280, 720, TexturePixelFormat.Rgba8);
    private static readonly GpuTextureRef DestinationTexture = new(3, 1280, 720, TexturePixelFormat.Rgba8);

    private static readonly string[] ExpectedIds =
    [
        "fx.trails", "fx.datamosh_lite", "fx.frame_hold", "fx.ghost", "fx.slit_scan", "fx.slit_glitch", "fx.slit_invert_warp",
    ];

    /// <summary>Spec §7.4 table ids, plus the engine-written <c>uTime</c>/<c>uResolution</c> slots.</summary>
    private static readonly Dictionary<string, string[]> ExpectedParams = new(StringComparer.Ordinal)
    {
        ["fx.trails"] = ["decay", "zoom", "rotate", "blend", "alphaCleanup", "alphaThreshold", "uResolution", "uDeltaTime"],
        ["fx.datamosh_lite"] = ["flow", "blockSize", "smear", "respawn", "uTime", "uResolution"],
        ["fx.frame_hold"] = ["holdSec", "release", "uTime", "uResolution"],
        ["fx.ghost"] = ["copies", "spread", "opacityCurve", "uResolution"],
        ["fx.slit_scan"] = ["timeWindow", "slices", "uTime", "uResolution"],
        ["fx.slit_glitch"] = ["timeWindow", "slices", "shear", "uTime", "uResolution"],
        ["fx.slit_invert_warp"] = ["timeWindow", "slices", "shear", "invert", "warp", "uTime", "uResolution"],
    };

    /// <summary>Ring depth per the table: frame-hold owns a private capture; the taps take eight.</summary>
    private static readonly Dictionary<string, int> ExpectedHistoryFrames = new(StringComparer.Ordinal)
    {
        ["fx.trails"] = 1,
        ["fx.datamosh_lite"] = 1,
        ["fx.frame_hold"] = 0,
        ["fx.ghost"] = 8,
        ["fx.slit_scan"] = 8,
        ["fx.slit_glitch"] = 1,
        ["fx.slit_invert_warp"] = 1,
    };

    public static TheoryData<string> EffectIds() => Data(ExpectedIds);

    [Theory]
    [MemberData(nameof(EffectIds))]
    public void EveryPass_CompilesAndDeclaresBothChildren(string id)
    {
        string[] passes = PassesOf(Effect(id));

        Assert.NotEmpty(passes);
        foreach (string pass in passes)
        {
            using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(pass, out string errors);

            Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
            IReadOnlyList<string> children = shader.Children ?? [];
            Assert.Contains("srcTex", children);
            Assert.Contains(SkSlEffect.HistoryChild, children);
        }
    }

    [Theory]
    [MemberData(nameof(EffectIds))]
    public void EveryEffect_ExposesExactlyItsDeclaredUniforms(string id)
    {
        IEffect body = Effect(id);
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(PassesOf(body)[0], out string errors);
        Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");

        UniformField[] layout = LayoutOf(body);
        IReadOnlyList<string> uniforms = shader.Uniforms ?? [];
        int expectedUniforms = body is FrameHoldEffect
            ? 3 // uLiveMix + engine-written uTime/uResolution; holdSec/release live in the C# state machine.
            : body.Params.Count(parameter => parameter.Type is not (ParamType.Texture or ParamType.Curve));
        Assert.Equal(expectedUniforms, layout.Length);

        // No undeclared uniform and no stripped declaration: the packed block is exactly the layout.
        Assert.Equal(
            layout.Select(field => field.Name).Order(StringComparer.Ordinal),
            uniforms.Order(StringComparer.Ordinal));

        foreach (UniformField field in layout)
            Assert.Equal(ParamValue.SlotCountOf(field.Type) * sizeof(float), field.ByteSize);

        int size = layout.Length == 0 ? 0 : layout.Max(field => field.ByteOffset + field.ByteSize);
        Assert.Equal(size, (int)shader.UniformSize);

        foreach (EffectParam parameter in body.Params)
        {
            float value = DefaultOf(parameter);
            Assert.True(parameter.Min <= value && value <= parameter.Max,
                $"{id}/{parameter.Id}: default {value} outside [{parameter.Min}, {parameter.Max}]");
        }
    }

    [Theory]
    [MemberData(nameof(EffectIds))]
    public void EveryEffect_DeclaresExpectedHistoryDepthAndNoPersonMask(string id)
    {
        Assert.Single(PassesOf(Effect(id)));

        using IEffectInstance instance = Effect(id).Create(new CompilingEffectHost());

        Assert.Equal(ExpectedHistoryFrames[id], instance.HistoryFramesRequired);
        Assert.False(instance.RequiresPersonMask);
    }

    [Theory]
    [MemberData(nameof(EffectIds))]
    public void Process_BindsExpectedHistorySeamAndRentsNoTemp(string id)
    {
        IEffect body = Effect(id);
        using IEffectInstance instance = body.Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        CatalogRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        CatalogDrawCall pass;
        if (id == "fx.frame_hold")
        {
            Assert.Empty(render.Passes);
            Assert.Empty(render.RequestedHistoryFrames);
            pass = Assert.Single(render.HistoryPasses);
            Assert.NotEqual(default, pass.History);
        }
        else
        {
            // One-frame feedback keeps DrawPass2; deeper feedback uses the multi-child history seam.
            pass = ExpectedHistoryFrames[id] == 1
                ? Assert.Single(render.Passes)
                : Assert.Single(render.HistoryPasses);
            if (ExpectedHistoryFrames[id] > 1)
                Assert.Empty(render.Passes);
            Assert.Equal(CatalogRenderContext.HistoryTexture, pass.History);
        }

        Assert.Equal(SourceTexture, pass.Source);
        Assert.Equal(DestinationTexture, pass.Destination);
        Assert.Equal(0, render.TempRentals);

        int size = LayoutOf(body).Max(field => field.ByteOffset + field.ByteSize);
        Assert.Equal(size, pass.Block.Length);
    }

    [Theory]
    [InlineData("fx.ghost")]
    [InlineData("fx.slit_scan")]
    public void MultiFrameEffects_DeclareAllEightHistoryChildren(string id)
    {
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(PassesOf(Effect(id))[0], out string errors);
        Assert.True(shader is not null && string.IsNullOrEmpty(errors), errors);

        string[] expected = ["srcTex", "histTex", "histTex2", "histTex3", "histTex4", "histTex5", "histTex6",
            "histTex7", "histTex8"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), (shader.Children ?? []).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Ghost_UsesDistinctHistoryFrames()
    {
        byte[] pixels = RenderSolidFeedback("fx.ghost", 64, 64, harness =>
        {
            harness.SetHistoryFrame(1, 255, 0, 0, 255);
            harness.SetHistoryFrame(2, 0, 255, 0, 255);
        }, ("copies", 3f), ("spread", 0f), ("opacityCurve", 0f));

        int center = (32 * 64 + 32) * 4;
        Assert.True(pixels[center] is >= 180 and <= 184
                    && pixels[center + 1] is >= 168 and <= 172
                    && pixels[center + 2] is >= 95 and <= 99
                    && pixels[center + 3] is >= 254 and <= 255,
            $"ghost center pixel was ({pixels[center]},{pixels[center + 1]},{pixels[center + 2]},{pixels[center + 3]}).");
    }

    [Fact]
    public void Ghost_NoHistory_RemainsLiveWhite()
    {
        byte[] pixels = RenderSolidFeedback("fx.ghost", 64, 64, harness => harness.ClearHistory(),
            ("copies", 8f), ("spread", 0f), ("opacityCurve", 0f));

        AssertPixel(pixels, 64, 32, 32, 255, 255, 255);
    }

    [Fact]
    public void Ghost_PartialHistory_UsesSourceForMissingFrames()
    {
        byte[] pixels = RenderSolidFeedback("fx.ghost", 64, 64,
            harness => harness.SetHistoryFrame(1, 255, 0, 0, 255),
            ("copies", 3f), ("spread", 0f), ("opacityCurve", 0f));

        AssertPixel(pixels, 64, 32, 32, 255, 170, 170);
    }

    [Fact]
    public void SlitScan_UsesDifferentMomentsPerBand()
    {
        byte[] pixels = RenderSolidFeedback("fx.slit_scan", 64, 64, harness =>
        {
            harness.SetHistoryFrame(1, 255, 0, 0, 255);
            harness.SetHistoryFrame(2, 0, 255, 0, 255);
            harness.SetHistoryFrame(3, 0, 0, 255, 255);
            harness.SetHistoryFrame(4, 255, 255, 0, 255);
            harness.SetHistoryFrame(5, 0, 255, 255, 255);
            harness.SetHistoryFrame(6, 255, 0, 255, 255);
            harness.SetHistoryFrame(7, 64, 64, 64, 255);
            harness.SetHistoryFrame(8, 32, 64, 128, 255);
        }, ("slices", 8f), ("timeWindow", 1f));

        AssertPixel(pixels, 64, 32, 4, 255, 0, 0);
        AssertPixel(pixels, 64, 32, 63, 32, 64, 128);
    }

    [Fact]
    public void SlitScan_TimeWindowZero_IsLiveBypass()
    {
        byte[] pixels = RenderSolidFeedback("fx.slit_scan", 64, 64,
            harness => harness.SetHistoryFrame(1, 255, 0, 0, 255),
            ("slices", 8f), ("timeWindow", 0f));

        AssertPixel(pixels, 64, 32, 4, 255, 255, 255);
        AssertPixel(pixels, 64, 32, 60, 255, 255, 255);
    }

    [Fact]
    public void SlitGlitch_TearsLowerBandsTowardPreviousOutput()
    {
        // Resonant node: band phase 0 keeps the live frame; the last band mixes 7/8 toward the previous output
        // (red here), so white live green/blue collapse toward 32 while red stays saturated.
        byte[] pixels = RenderSolidFeedback("fx.slit_glitch", 64, 64,
            harness => harness.SetHistoryFrame(1, 255, 0, 0, 255),
            ("slices", 8f), ("timeWindow", 1f), ("shear", 1f));

        AssertPixel(pixels, 64, 32, 4, 255, 255, 255);
        AssertPixel(pixels, 64, 32, 60, 255, 32, 32);
    }

    [Fact]
    public void SlitInvertWarp_FullyInvertsWhiteOutput_AndZeroInvertKeepsIt()
    {
        // White live and white previous output: only the invert stage can change the result.
        byte[] inverted = RenderSolidFeedback("fx.slit_invert_warp", 64, 64,
            harness => harness.SetHistoryFrame(1, 255, 255, 255, 255),
            ("invert", 1f), ("warp", 0f));
        AssertPixel(inverted, 64, 32, 32, 0, 0, 0);

        byte[] plain = RenderSolidFeedback("fx.slit_invert_warp", 64, 64,
            harness => harness.SetHistoryFrame(1, 255, 255, 255, 255),
            ("invert", 0f), ("warp", 0f));
        AssertPixel(plain, 64, 32, 32, 255, 255, 255);
    }

    [Fact]
    public void Trails_RotationAndZoomOut_DoNotSmearClampBorderAcrossOutOfBoundsPixels()
    {
        // Pure red previous frame with black live input at blend=1, rotate=0.25, zoom=0.5:
        // outer corners fall outside [0..1] history UV and must clear cleanly rather than repeating border red.
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(64, 64);
        harness.SetHistoryFrame(1, 255, 0, 0, 255);
        GpuTextureRef blackLive = harness.CreateSolidSlot(0, 0, 0, 255);
        GpuTextureRef dst = harness.CreateTexture(64, 64, TexturePixelFormat.Rgba8);
        using IEffectInstance instance = Effect("fx.trails").Create(harness);
        instance.Initialize(new FrameInfo(64, 64, 60, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(Effect("fx.trails").Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(0, 0);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("decay")] = ParamValue.Of(0.95f);
        values[layout.IndexOf("zoom")] = ParamValue.Of(0.5f);
        values[layout.IndexOf("rotate")] = ParamValue.Of(0.25f);
        values[layout.IndexOf("blend")] = ParamValue.Of(1f);

        instance.SetParams(values);
        instance.Process(in ctx, harness, blackLive, dst);
        byte[] pixels = harness.ReadRgba(dst);

        AssertPixel(pixels, 64, 2, 2, 0, 0, 0);
        Assert.True(pixels[(32 * 64 + 32) * 4] >= 230, "Center inside [0..1] history still carries the red trail.");
    }

    [Fact]
    public void Trails_HighDecay_ConvergesSmoothlyToLiveWithoutEightBitFreeze()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(32, 32);
        EffectRegistry registry = new();
        foreach (IEffect fx in FeedbackEffects.CreateAll(harness))
            registry.Register(fx);
        SceneCompiler compiler = new(registry, harness);
        using GraphScheduler scheduler = new(compiler);

        SceneNode trailsNode = new("tr", NodeKind.Effect, "fx.trails", true, new Dictionary<string, ParamValue>
        {
            ["decay"] = ParamValue.Of(0.99f),
            ["zoom"] = ParamValue.Of(1f),
            ["rotate"] = ParamValue.Of(0f),
            ["blend"] = ParamValue.Of(0f),
        });
        scheduler.Apply(SceneGraph.Create(
            [
                new SceneNode("s", NodeKind.Source, "src.cam", true, SceneNode.EmptyParams),
                trailsNode,
                new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("s", "tr", 0), new SceneEdge("tr", "out", 0)]));

        DictionarySourceProvider sources = new();
        // Frame 1: seed history ring with darker grey (240).
        sources.Texture = harness.CreateSolidSlot(240, 240, 240, 255);
        scheduler.Execute(new FrameContext(0, 0.0), harness, sources, 32, 32);

        // Frames 1..15: feed pure white; delta*0.01 = 0.15 < 0.5/255 deadzone must still advance cleanly toward 255.
        sources.Texture = harness.CreateSolidSlot(255, 255, 255, 255);
        GpuTextureRef output = default;
        for (int frame = 1; frame <= 15; frame++)
            output = scheduler.Execute(new FrameContext(frame, frame / 60.0), harness, sources, 32, 32);

        byte[] pixels = harness.ReadRgba(output);
        Assert.True(pixels[0] >= 248, $"Expected 8-bit trails at decay=0.99 to advance toward 255, got {pixels[0]}.");
    }

    [Fact]
    public void Trails_AlphaFeedbackRestoresFloatinessAndThresholdClearsOldResidue()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(32, 32);
        GpuTextureRef transparentLive = harness.CreateSolidSlot(0, 0, 0, 0);
        GpuTextureRef dst = harness.CreateTexture(32, 32, TexturePixelFormat.Rgba8);
        using IEffectInstance instance = Effect("fx.trails").Create(harness);
        instance.Initialize(new FrameInfo(32, 32, 60, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(Effect("fx.trails").Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(0, 0);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("decay")] = ParamValue.Of(0.9f);
        values[layout.IndexOf("zoom")] = ParamValue.Of(1f);
        values[layout.IndexOf("rotate")] = ParamValue.Of(0f);
        values[layout.IndexOf("blend")] = ParamValue.Of(0f);

        // Defaults (cleanup/threshold 0) keep alpha feedback: opaque red history survives transparent live.
        harness.SetHistoryFrame(1, 255, 0, 0, 255);
        instance.SetParams(values);
        harness.Clear(dst);
        instance.Process(in ctx, harness, transparentLive, dst);
        byte[] ghost = harness.ReadRgba(dst);
        Assert.True(ghost[3] >= 225, $"expected alpha trail near 230, got {ghost[3]}");
        Assert.True(ghost[0] >= 225, $"expected red trail near 230, got {ghost[0]}");

        // A high old-alpha threshold drops faint history instead of keeping low-alpha garbage.
        harness.SetHistoryFrame(1, 0, 0, 0, 64);
        values[layout.IndexOf("alphaThreshold")] = ParamValue.Of(0.5f);
        instance.SetParams(values);
        harness.Clear(dst);
        instance.Process(in ctx, harness, transparentLive, dst);
        byte[] below = harness.ReadRgba(dst);
        Assert.All(below, value => Assert.Equal(0, value));

        // Below threshold the same 64/255 history still trails when the threshold is off.
        values[layout.IndexOf("alphaThreshold")] = ParamValue.Of(0f);
        instance.SetParams(values);
        harness.Clear(dst);
        instance.Process(in ctx, harness, transparentLive, dst);
        byte[] kept = harness.ReadRgba(dst);
        Assert.InRange(kept[3], 50, 64);
    }

    [Fact]
    public void Trails_AlphaCleanupFadesOldAlphaOverTimeAndOneLsbResidueDecaysToZero()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(32, 32);
        EffectRegistry registry = new();
        foreach (IEffect fx in FeedbackEffects.CreateAll(harness))
            registry.Register(fx);
        SceneCompiler compiler = new(registry, harness);

        static SceneGraph TrailsGraph(float decay, float alphaCleanup = 0f, float alphaThreshold = 0f) => SceneGraph.Create(
            [
                new SceneNode("s", NodeKind.Source, "src.cam", true, SceneNode.EmptyParams),
                new SceneNode("tr", NodeKind.Effect, "fx.trails", true, new Dictionary<string, ParamValue>
                {
                    ["decay"] = ParamValue.Of(decay),
                    ["zoom"] = ParamValue.Of(1f),
                    ["rotate"] = ParamValue.Of(0f),
                    ["blend"] = ParamValue.Of(0f),
                    ["alphaCleanup"] = ParamValue.Of(alphaCleanup),
                    ["alphaThreshold"] = ParamValue.Of(alphaThreshold),
                }),
                new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("s", "tr", 0), new SceneEdge("tr", "out", 0)]);

        DictionarySourceProvider sources = new();
        byte[] RunTransparentTail(float alphaCleanup, float alphaThreshold)
        {
            using GraphScheduler scheduler = new(compiler);
            scheduler.Apply(TrailsGraph(0.99f, alphaCleanup, alphaThreshold));
            sources.Texture = harness.CreateSolidSlot(255, 0, 0, 255);
            scheduler.Execute(new FrameContext(0, 0.0), harness, sources, 32, 32);
            sources.Texture = harness.CreateSolidSlot(0, 0, 0, 0);
            GpuTextureRef output = default;
            for (int frame = 1; frame <= 10; frame++)
                output = scheduler.Execute(new FrameContext(frame, frame / 60.0), harness, sources, 32, 32);
            return harness.ReadRgba(output);
        }

        // Without cleanup, decay=0.99 keeps the alpha trail floaty for a long time.
        byte[] slow = RunTransparentTail(0f, 0f);
        Assert.True(slow[3] > 220, $"default alpha trail should persist, got {slow[3]}");

        // A short cleanup time fades the excess alpha much faster across real frame deltas.
        byte[] cleaned = RunTransparentTail(0.1f, 0f);
        Assert.True(cleaned[3] < 80, $"cleanup 0.1s should fade alpha, got {cleaned[3]}");

        // Threshold cleans the remaining weak tail to exact zero.
        byte[] snapped = RunTransparentTail(0.1f, 0.5f);
        Assert.Equal(0, snapped[3]);

        // 255 -> 0 at decay=0.8 must not freeze at the last 1/255 RGB residue.
        using (GraphScheduler scheduler = new(compiler))
        {
            scheduler.Apply(TrailsGraph(0.8f));
            sources.Texture = harness.CreateSolidSlot(255, 255, 255, 255);
            scheduler.Execute(new FrameContext(0, 0.0), harness, sources, 32, 32);
            sources.Texture = harness.CreateSolidSlot(0, 0, 0, 255);
            GpuTextureRef output = default;
            for (int frame = 1; frame <= 40; frame++)
                output = scheduler.Execute(new FrameContext(frame, frame / 60.0), harness, sources, 32, 32);
            byte[] pixels = harness.ReadRgba(output);
            Assert.Equal(0, pixels[0]);
            Assert.Equal(0, pixels[1]);
            Assert.Equal(0, pixels[2]);
            Assert.Equal(255, pixels[3]);
        }
    }

    [Fact]
    public void SlitScan_MultiFrameThroughGraphScheduler_TracksLiveInputWithoutFreezing()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(64, 64);
        EffectRegistry registry = new();
        foreach (IEffect fx in FeedbackEffects.CreateAll(harness))
            registry.Register(fx);
        SceneCompiler compiler = new(registry, harness);
        using GraphScheduler scheduler = new(compiler);

        SceneNode slitNode = new("ss", NodeKind.Effect, "fx.slit_scan", true, new Dictionary<string, ParamValue>
        {
            ["timeWindow"] = ParamValue.Of(1f),
            ["slices"] = ParamValue.Of(8f),
        });
        scheduler.Apply(SceneGraph.Create(
            [
                new SceneNode("s", NodeKind.Source, "src.cam", true, SceneNode.EmptyParams),
                slitNode,
                new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("s", "ss", 0), new SceneEdge("ss", "out", 0)]));

        DictionarySourceProvider sources = new();
        byte[]? frame9Pixels = null;
        byte[]? frame16Pixels = null;

        for (int f = 1; f <= 16; f++)
        {
            byte channel = (byte)(f * 15);
            sources.Texture = harness.CreateSolidSlot(channel, (byte)(255 - channel), 40, 255);
            GpuTextureRef output = scheduler.Execute(new FrameContext(f, 0.0), harness, sources, 64, 64);
            if (f == 9)
                frame9Pixels = harness.ReadRgba(output);
            else if (f == 16)
                frame16Pixels = harness.ReadRgba(output);
        }

        Assert.NotNull(frame9Pixels);
        Assert.NotNull(frame16Pixels);
        // After 8 frames, frame 16 band 0 (y=4 -> src from frame 15: R=225) must differ completely from frame 9 (R=120).
        int band0 = (4 * 64 + 32) * 4;
        Assert.True(frame16Pixels![band0] - frame9Pixels![band0] >= 90,
            $"Slit scan froze or stalled: frame9 R={frame9Pixels[band0]}, frame16 R={frame16Pixels[band0]}.");
    }

    private sealed class DictionarySourceProvider : ISourceFrameProvider
    {
        public GpuTextureRef Texture { get; set; }

        public bool TryGetSource(string sourceId, out GpuTextureRef texture)
        {
            texture = Texture;
            return texture.IsValid;
        }
    }

    [Fact]
    public void Catalog_ShipsSevenFeedbackEffects()
    {
        IReadOnlyList<IEffect> feedback = FeedbackEffects.CreateAll(StubHost);

        Assert.Equal(7, feedback.Count);
        Assert.All(feedback, effect => Assert.Equal(EffectCategory.Feedback, effect.Category));
        Assert.Equal(
            ExpectedIds.Order(StringComparer.Ordinal),
            feedback.Select(effect => effect.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Params_UseTheSpecIdsPerEffect()
    {
        foreach ((string id, string[] ids) in ExpectedParams)
            Assert.Equal(ids, Effect(id).Params.Select(parameter => parameter.Id));
    }

    [Fact]
    public void SpecPinnedRanges_MatchTheCatalogTable()
    {
        AssertRange("fx.trails", "decay", 0.80f, 0.99f);
        AssertRange("fx.trails", "alphaCleanup", 0f, 10f);
        AssertRange("fx.trails", "alphaThreshold", 0f, 1f);
        AssertRange("fx.ghost", "copies", 2f, 8f);
        AssertRange("fx.datamosh_lite", "blockSize", 4f, 64f);
        AssertRange("fx.slit_scan", "slices", 2f, 24f);
    }

    [Theory]
    [InlineData("fx.datamosh_lite")]
    [InlineData("fx.frame_hold")]
    [InlineData("fx.slit_scan")]
    [InlineData("fx.slit_glitch")]
    [InlineData("fx.slit_invert_warp")]
    public void AnimatedEffects_DeclareAutoDrivenTime(string id)
    {
        EffectParam time = Assert.Single(Effect(id).Params, parameter => parameter.Id == "uTime");

        Assert.True(time.AutoDriven);
        Assert.Equal(ParamType.Float, time.Type);
        Assert.Equal(0f, time.Min);
        Assert.Equal(3600f, time.Max);
        Assert.Equal(0f, (float)time.Default);
    }

    [Fact]
    public void ResolutionUniforms_AreAutoDrivenVec2Slots()
    {
        foreach (IEffect effect in FeedbackEffects.CreateAll(StubHost))
        {
            foreach (EffectParam parameter in effect.Params.Where(parameter => parameter.Id == "uResolution"))
            {
                Assert.Equal(ParamType.Vec2, parameter.Type);
                Assert.True(parameter.AutoDriven, $"{effect.Id}: uResolution must be engine-written.");
                Assert.Equal(1f, parameter.Min);
                Assert.Equal(16384f, parameter.Max);
            }
        }
    }

    [Fact]
    public void Initialize_WritesTheFrameSizeIntoTheResolutionUniform()
    {
        using IEffectInstance instance = Effect("fx.trails").Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        CatalogRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        byte[] block = Assert.Single(render.Passes).Block;
        int offset = LayoutOf(Effect("fx.trails"))
            .Single(field => field.Name == "uResolution").ByteOffset;
        Assert.Equal(1280f, BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(offset)));
        Assert.Equal(720f, BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(offset + sizeof(float))));
    }

    private static byte[] RenderSolidFeedback(string id, int width, int height,
        Action<EffectGoldenTests.CpuSkiaRenderHarness> configureHistory,
        params (string Id, float Value)[] overrides)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(width, height);
        configureHistory(harness);
        using IEffectInstance instance = Effect(id).Create(harness);
        instance.Initialize(new FrameInfo(width, height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(Effect(id).Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(FrameIndex: 0, TimeSeconds: 0);
        layout.Resolve(null, in ctx, values);
        foreach ((string paramId, float value) in overrides)
            values[layout.IndexOf(paramId)] = ParamValue.Of(value);

        GpuTextureRef source = harness.CreateSolidSlot(255, 255, 255, 255);
        GpuTextureRef destination = harness.CreateTexture(width, height, TexturePixelFormat.Rgba8);
        instance.SetParams(values);
        instance.Process(in ctx, harness, source, destination);
        return harness.ReadRgba(destination);
    }

    private static void AssertPixel(byte[] pixels, int width, int x, int y, byte r, byte g, byte b)
    {
        int index = (y * width + x) * 4;
        Assert.True(pixels[index] >= Math.Max(0, r - 2) && pixels[index] <= Math.Min(255, r + 2)
                    && pixels[index + 1] >= Math.Max(0, g - 2) && pixels[index + 1] <= Math.Min(255, g + 2)
                    && pixels[index + 2] >= Math.Max(0, b - 2) && pixels[index + 2] <= Math.Min(255, b + 2)
                    && pixels[index + 3] >= 254,
            $"pixel ({x},{y}) was ({pixels[index]},{pixels[index + 1]},{pixels[index + 2]},{pixels[index + 3]}), " +
            $"expected ({r},{g},{b},255).");
    }

    private static IReadOnlyList<IEffect> CreateCatalog() => FeedbackEffects.CreateAll(StubHost);

    private static IEffect Effect(string id) => CreateCatalog().Single(effect => effect.Id == id);

    private static string[] PassesOf(IEffect effect) => effect switch
    {
        SkSlEffect body => body.Passes.ToArray(),
        FrameHoldEffect => [FrameHoldEffect.SkSl],
        _ => throw new InvalidOperationException($"Unexpected feedback effect type: {effect.GetType().Name}."),
    };

    private static UniformField[] LayoutOf(IEffect effect) => effect switch
    {
        SkSlEffect body => body.Layout.ToArray(),
        FrameHoldEffect => FrameHoldEffect.Layout.ToArray(),
        _ => throw new InvalidOperationException($"Unexpected feedback effect type: {effect.GetType().Name}."),
    };

    private static void AssertRange(string id, string paramId, float min, float max)
    {
        EffectParam parameter = Assert.Single(Effect(id).Params, p => p.Id == paramId);

        Assert.Equal(min, parameter.Min);
        Assert.Equal(max, parameter.Max);
        Assert.InRange(DefaultOf(parameter), min, max);
    }

    private static TheoryData<string> Data(IEnumerable<string> ids)
    {
        TheoryData<string> data = new();
        foreach (string id in ids)
            data.Add(id);

        return data;
    }

    private static float DefaultOf(EffectParam parameter) => parameter.Default switch
    {
        float value => value,
        int value => value,
        double value => (float)value,
        bool value => value ? 1f : 0f,
        ParamValue value => value.X,
        _ => 0f,
    };
}
