using System;
using System.Collections.Generic;
using System.Linq;
using OpenVJ.Effects;
using OpenVJ.Effects.Catalog;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Catalog contract for the glitch + stylize packs (spec §7.4): every pass source compiles headless, declares
/// the srcTex child, and exposes exactly the declared params as uniforms whose byte size matches the layout.
/// </summary>
public sealed class GlitchStylizeCatalogTests
{
    private static readonly IEffectHost StubHost = new CompilingEffectHost();
    private static readonly FrameInfo Frame720 = new(1280, 720, 60, ColorMatrix.Bt709, ColorRange.Full);
    private static readonly GpuTextureRef SourceTexture = new(2, 1280, 720, TexturePixelFormat.Rgba8);
    private static readonly GpuTextureRef DestinationTexture = new(3, 1280, 720, TexturePixelFormat.Rgba8);

    private static readonly string[] ExpectedIds =
    [
        "fx.rgb_shift", "fx.chroma_bleed", "fx.scanlines", "fx.block_glitch", "fx.pixel_sort", "fx.vhs",
        "fx.bad_tracking", "fx.crt", "fx.hiss_glitch", "fx.tremble_glitch", "fx.hedron", "fx.contour_glitch", "fx.ascii", "fx.dither", "fx.halftone", "fx.posterize", "fx.kuwahara",
        "fx.edge_detect", "fx.invert_threshold", "fx.invert", "fx.grain", "fx.glitch_invert_sort",
    ];

    /// <summary>Every catalog id as theory data, so a broken shader names its effect instead of a line number.</summary>
    public static TheoryData<string> EffectIds()
    {
        TheoryData<string> data = new();
        foreach (IEffect effect in CreateCatalog())
            data.Add(effect.Id);

        return data;
    }

    /// <summary>
    /// A two-pass effect ships both stages: pass 0 alone compiling proves nothing about the soften/upscale
    /// stage that actually lands on screen.
    /// </summary>
    [Theory]
    [MemberData(nameof(EffectIds))]
    public void EveryPass_CompilesAndDeclaresItsSourceChild(string id)
    {
        SkSlEffect body = Effect(id);
        Assert.NotEmpty(body.Passes);

        foreach (string pass in body.Passes)
        {
            using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(pass, out string errors);
            Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
            Assert.Contains("srcTex", shader.Children ?? []);
        }
    }

    [Theory]
    [MemberData(nameof(EffectIds))]
    public void EveryEffect_CompilesAndDeclaresItsParams(string id)
    {
        SkSlEffect body = Effect(id);
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(body.SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
        IReadOnlyList<string> children = shader.Children ?? [];
        Assert.Contains("srcTex", children);

        IReadOnlyList<string> uniforms = shader.Uniforms ?? [];
        UniformField[] layout = body.Layout.ToArray();
        Assert.Equal(body.Params.Count(p => p.Type is not (ParamType.Texture or ParamType.Curve)), layout.Length);

        foreach (UniformField field in layout)
        {
            Assert.Contains(field.Name, uniforms);
            Assert.Equal(ParamValue.SlotCountOf(field.Type) * sizeof(float), field.ByteSize);
        }

        // No undeclared uniform either: the packed block is exactly the declared layout.
        Assert.Equal(
            layout.Select(field => field.Name).Order(StringComparer.Ordinal),
            uniforms.Order(StringComparer.Ordinal));

        int size = layout.Length == 0 ? 0 : layout.Max(field => field.ByteOffset + field.ByteSize);
        Assert.Equal(size, (int)shader.UniformSize);

        foreach (EffectParam parameter in body.Params)
        {
            float value = DefaultOf(parameter);
            Assert.True(parameter.Min <= value && value <= parameter.Max,
                $"{id}/{parameter.Id}: default {value} outside [{parameter.Min}, {parameter.Max}]");
        }
    }

    [Fact]
    public void Catalog_ShipsTheTwelveExpectedEffectsInTwoPacks()
    {
        IReadOnlyList<IEffect> glitch = GlitchEffects.CreateAll(StubHost);
        IReadOnlyList<IEffect> stylize = StylizeEffects.CreateAll(StubHost);

        Assert.Equal(13, glitch.Count);
        Assert.Equal(9, stylize.Count);
        Assert.All(glitch, effect => Assert.Equal(EffectCategory.Glitch, effect.Category));
        Assert.All(stylize, effect => Assert.Equal(EffectCategory.Stylize, effect.Category));

        string[] actual = [.. CreateCatalog().Select(effect => effect.Id)];
        Assert.Equal(22, actual.Length);
        Assert.Equal(actual.Distinct(StringComparer.Ordinal).Count(), actual.Length);
        Assert.Equal(ExpectedIds.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Params_UseTheSpecIdsPerEffect()
    {
        Dictionary<string, string[]> expected = new(StringComparer.Ordinal)
        {
            ["fx.rgb_shift"] = ["amount", "angle", "splitMode", "uResolution"],
            ["fx.chroma_bleed"] = ["amount", "softness", "uResolution"],
            ["fx.scanlines"] = ["thickness", "frequency", "intensity", "roll", "uTime", "uResolution"],
            ["fx.block_glitch"] = ["blockSize", "probability", "shift", "rgbSplit", "uTime", "uResolution"],
            ["fx.pixel_sort"] = ["threshold", "direction", "maxRun", "uResolution"],
            ["fx.vhs"] = ["jitter", "bleed", "noise", "vignette", "uTime", "uResolution"],
            ["fx.bad_tracking"] = ["tearSize", "freq", "noise", "uTime", "uResolution"],
            ["fx.crt"] = ["curvature", "scanlines", "chroma", "glow", "vignette", "uTime", "uResolution"],
            ["fx.hiss_glitch"] = ["amount", "columns", "tear", "feedback", "uTime", "uResolution"],
            ["fx.tremble_glitch"] = ["amount", "rate", "tear", "feedback", "uTime", "uResolution"],
            ["fx.hedron"] = ["size", "segments", "rings", "rate", "jitter", "chroma", "uTime", "uResolution"],
            ["fx.contour_glitch"] = ["grid", "rate", "tear", "feedback", "threshold", "color", "uTime", "uResolution"],
            ["fx.ascii"] = ["cell", "charset", "colorMode", "uResolution"],
            ["fx.dither"] = ["bayerLevel", "paletteSize", "uResolution"],
            ["fx.halftone"] = ["dotSize", "angle", "frequency", "uResolution"],
            ["fx.posterize"] = ["levels", "uResolution"],
            ["fx.kuwahara"] = ["radius", "uResolution"],
            ["fx.edge_detect"] = ["strength", "threshold", "edgeColor", "overlay", "uResolution"],
            ["fx.invert_threshold"] = ["invert", "threshold", "softness", "thresholdMix", "uResolution"],
            ["fx.invert"] = ["invert", "invertAlpha", "uResolution"],
            ["fx.grain"] = ["mode", "amount", "uTime", "uResolution"],
            ["fx.glitch_invert_sort"] = ["mode", "interval", "gap", "speed", "frequency", "invert", "stepMin", "stepMax",
                "direction", "sort", "uTime", "uResolution"],
        };

        foreach ((string id, string[] ids) in expected)
            Assert.Equal(ids, Effect(id).Params.Select(parameter => parameter.Id));
    }

    [Fact]
    public void SpecPinnedRanges_MatchTheCatalogTable()
    {
        AssertRange("fx.rgb_shift", "amount", 0f, 0.05f);
        AssertRange("fx.block_glitch", "blockSize", 4f, 64f);
        AssertRange("fx.pixel_sort", "maxRun", 16f, 32f);
        AssertRange("fx.ascii", "cell", 4f, 24f);
        AssertRange("fx.dither", "bayerLevel", 0f, 2f);
        Assert.Equal(ParamType.Enum, Effect("fx.dither").Params.Single(p => p.Id == "bayerLevel").Type);
        AssertRange("fx.posterize", "levels", 2f, 16f);
        AssertRange("fx.kuwahara", "radius", 1f, 4f);
        AssertRange("fx.glitch_invert_sort", "interval", 0.1f, 10f);
        AssertRange("fx.glitch_invert_sort", "frequency", 1f, 64f);
    }

    [Theory]
    [InlineData("fx.block_glitch")]
    [InlineData("fx.vhs")]
    [InlineData("fx.bad_tracking")]
    [InlineData("fx.crt")]
    [InlineData("fx.hiss_glitch")]
    [InlineData("fx.tremble_glitch")]
    [InlineData("fx.hedron")]
    [InlineData("fx.contour_glitch")]
    [InlineData("fx.grain")]
    [InlineData("fx.glitch_invert_sort")]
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
    public void StaticEffects_DeclareNoTimeUniform()
    {
        string[] animatedIds = ["fx.block_glitch", "fx.vhs", "fx.bad_tracking", "fx.scanlines", "fx.crt", "fx.hiss_glitch", "fx.tremble_glitch", "fx.hedron", "fx.contour_glitch", "fx.grain", "fx.glitch_invert_sort"];

        foreach (IEffect effect in CreateCatalog().Where(effect => !animatedIds.Contains(effect.Id)))
            Assert.DoesNotContain(effect.Params, parameter => parameter.Id == "uTime");
    }

    [Theory]
    [InlineData("fx.chroma_bleed", 2, 1)]
    [InlineData("fx.kuwahara", 2, 2)]
    [InlineData("fx.posterize", 1, 1)]
    public void Process_RunsTheDeclaredPassCountThroughDrawPass(string id, int passCount, int tempDivisor)
    {
        CompilingEffectHost host = new();
        SkSlEffect effect = Effect(id);
        using IEffectInstance instance = effect.Create(host);
        instance.Initialize(Frame720);
        RecordingRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        Assert.Equal(passCount, render.Passes.Count);
        Assert.Equal(passCount, host.CompiledSources.Count);
        Assert.Equal(passCount - 1, render.TempRentals);

        int size = effect.Layout.ToArray().Max(field => field.ByteOffset + field.ByteSize);
        Assert.All(render.Passes, call => Assert.Equal(size, call.Block.Length));

        if (passCount == 1)
        {
            Assert.Equal(SourceTexture, render.Passes[0].Source);
            Assert.Equal(DestinationTexture, render.Passes[0].Destination);
            return;
        }

        Assert.Equal((1280 / tempDivisor, 720 / tempDivisor), render.LastTempSize);
        Assert.Equal(render.LastTemp, render.Passes[0].Destination);
        Assert.Equal(render.LastTemp, render.Passes[1].Source);
        Assert.Equal(DestinationTexture, render.Passes[1].Destination);
    }

    [Fact]
    public void TwoPassEffect_WithoutAPooledTemp_DegradesToPassthroughForScaledPasses()
    {
        using IEffectInstance instance = Effect("fx.kuwahara").Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        RecordingRenderContext render = new() { RentValidTemps = false };

        instance.Process(default, render, SourceTexture, DestinationTexture);

        Assert.Empty(render.Passes);
        Assert.Equal(1, render.BlitCount);
    }

    [Fact]
    public void Catalog_EveryEffectCreatesAnInstanceAndDrawsOneFrame()
    {
        foreach (IEffect effect in CreateCatalog())
        {
            CompilingEffectHost host = new();
            using IEffectInstance instance = effect.Create(host);
            instance.Initialize(Frame720);
            RecordingRenderContext render = new();

            instance.Process(default, render, SourceTexture, DestinationTexture);

            Assert.NotEmpty(render.Passes);
            // fx.hiss_glitch, fx.tremble_glitch and fx.contour_glitch are the pack's feedback effects:
            // their rings record their own output for advection/smear/echo.
            Assert.Equal(effect.Id is "fx.hiss_glitch" or "fx.tremble_glitch" or "fx.contour_glitch" ? 1 : 0, instance.HistoryFramesRequired);
            Assert.False(instance.RequiresPersonMask);
        }
    }

    private static IReadOnlyList<IEffect> CreateCatalog()
        => [.. GlitchEffects.CreateAll(StubHost), .. StylizeEffects.CreateAll(StubHost)];

    private static SkSlEffect Effect(string id) => Assert.IsType<SkSlEffect>(CreateCatalog().Single(e => e.Id == id));

    private static void AssertRange(string id, string paramId, float min, float max)
    {
        EffectParam parameter = Assert.Single(Effect(id).Params, p => p.Id == paramId);

        Assert.Equal(min, parameter.Min);
        Assert.Equal(max, parameter.Max);
        Assert.InRange(DefaultOf(parameter), min, max);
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
