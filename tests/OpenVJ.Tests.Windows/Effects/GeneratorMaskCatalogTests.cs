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
/// Catalog contract for the generator + mask/key packs and the metadata-only merge (spec §7.4): every shader
/// compiles headless, keeps the srcTex child the pass seam binds, exposes exactly its declared params as
/// uniforms, and only the two mask composites require the person-mask bus.
/// </summary>
public sealed class GeneratorMaskCatalogTests
{
    private static readonly IEffectHost StubHost = new CompilingEffectHost();
    private static readonly FrameInfo Frame720 = new(1280, 720, 60, ColorMatrix.Bt709, ColorRange.Full);
    private static readonly GpuTextureRef SourceTexture = new(2, 1280, 720, TexturePixelFormat.Rgba8);
    private static readonly GpuTextureRef DestinationTexture = new(3, 1280, 720, TexturePixelFormat.Rgba8);

    private static readonly string[] ExpectedIds =
    [
        "gen.noise", "gen.gradient", "gen.solid", "gen.checker", "gen.grid", "gen.image", "gen.video_loop",
        "gen.fbm_noise", "gen.simple_noise", "gen.voronoi", "gen.sdf_shape", "gen.hedron",
        "gen.blackbody", "gen.gradient_noise",
        "fx.cutout", "fx.bg_replace", "fx.luma_key", "fx.black_as_alpha", "fx.chroma_key", "fx.color_mask", "fx.replace_color",
        "core.merge", "fx.masked_blend",
    ];

    private static readonly string[] GeneratorIds =
        ["gen.noise", "gen.gradient", "gen.solid", "gen.checker", "gen.grid", "gen.image", "gen.video_loop",
         "gen.fbm_noise", "gen.simple_noise", "gen.voronoi", "gen.sdf_shape", "gen.hedron",
         "gen.blackbody", "gen.gradient_noise"];

    private static readonly string[] TimeDrivenGeneratorIds =
        ["gen.noise", "gen.gradient", "gen.checker", "gen.grid", "gen.image", "gen.video_loop"];

    private static readonly string[] ProceduralPhaseGeneratorIds =
        ["gen.fbm_noise", "gen.simple_noise", "gen.voronoi", "gen.sdf_shape", "gen.hedron", "gen.gradient_noise"];

    public static TheoryData<string> ProceduralGenerators() => Data(ProceduralPhaseGeneratorIds.Select(Effect));

    private static readonly string[] MaskCompositeIds = ["fx.cutout", "fx.bg_replace"];

    /// <summary>Every shader-backed id as theory data, so a broken source names its effect, not a line number.</summary>
    public static TheoryData<string> ShaderIds() => Data(CreateCatalog().Where(effect => effect is SkSlEffect));

    public static TheoryData<string> Generators() => Data(GeneratorIds.Select(Effect));

    public static TheoryData<string> MaskComposites() => Data(MaskCompositeIds.Select(Effect));

    public static TheoryData<string> AnimatedGenerators() => Data(TimeDrivenGeneratorIds.Select(Effect));

    [Theory]
    [MemberData(nameof(ShaderIds))]
    public void EveryShaderEffect_CompilesAndDeclaresItsParams(string id)
    {
        SkSlEffect body = ShaderEffect(id);
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(body.SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
        IReadOnlyList<string> children = shader.Children ?? [];
        if (body.InputPorts.Count >= 2)
        {
            for (int p = 0; p < body.InputPorts.Count; p++)
                Assert.Contains(SkSlEffect.MultiSourceChildName(p), children);
        }
        else
        {
            Assert.Contains("srcTex", children);
        }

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

    [Theory]
    [MemberData(nameof(Generators))]
    public void Generators_DeclareNothingButTheSourceChild(string id)
    {
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(ShaderEffect(id).SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
        string child = Assert.Single(shader.Children ?? []);

        Assert.Equal("srcTex", child);
    }

    [Theory]
    [MemberData(nameof(MaskComposites))]
    public void MaskComposites_DeclareTheMaskChildAndRequireTheMaskBus(string id)
    {
        SkSlEffect body = ShaderEffect(id);
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(body.SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
        Assert.Contains("maskTex", shader.Children ?? []);
        Assert.Contains(SkSlEffect.MaskChild, body.SkSl);

        using IEffectInstance instance = body.Create(StubHost);
        Assert.True(instance.RequiresPersonMask);
    }

    [Fact]
    public void LumaKey_IsAPurePassThatDoesNotTouchTheMaskBus()
    {
        SkSlEffect body = ShaderEffect("fx.luma_key");
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(body.SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), errors);
        Assert.DoesNotContain("maskTex", shader.Children ?? []);

        using IEffectInstance instance = body.Create(StubHost);
        Assert.False(instance.RequiresPersonMask);
    }

    [Fact]
    public void RequiresPersonMask_IsTrueExactlyForTheTwoMaskComposites()
    {
        foreach (IEffect effect in CreateCatalog().Where(effect => effect is SkSlEffect))
        {
            using IEffectInstance instance = effect.Create(StubHost);

            Assert.Equal(MaskCompositeIds.Contains(effect.Id), instance.RequiresPersonMask);
        }
    }

    [Theory]
    [InlineData("gen.image")]
    [InlineData("gen.video_loop")]
    public void MediaGenerators_PackAssetSizeFromBoundTextureOrZeroWhenUnbound(string id)
    {
        CompilingEffectHost host = new();
        SkSlEffect effect = ShaderEffect(id);
        using IEffectInstance instance = effect.Create(host);
        instance.Initialize(Frame720);
        RecordingRenderContext render = new();

        instance.Process(default, render, default, DestinationTexture);
        instance.Process(default, render, new GpuTextureRef(9, 320, 180, TexturePixelFormat.Rgba8), DestinationTexture);

        UniformField field = effect.Layout.ToArray().Single(candidate => candidate.Name == SkSlEffect.AssetSizeId);
        byte[] unboundBlock = render.Passes[0].Block;
        byte[] boundBlock = render.Passes[1].Block;
        Assert.Equal(0f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(unboundBlock.AsSpan(field.ByteOffset)));
        Assert.Equal(0f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(unboundBlock.AsSpan(field.ByteOffset + 4)));
        Assert.Equal(320f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(boundBlock.AsSpan(field.ByteOffset)));
        Assert.Equal(180f, System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(boundBlock.AsSpan(field.ByteOffset + 4)));
    }

    [Fact]
    public void MediaGenerators_DeclareTheAssetAsATextureWithNoUniform()
    {
        foreach (string id in new[] { "gen.image", "gen.video_loop" })
        {
            SkSlEffect body = ShaderEffect(id);
            EffectParam path = Assert.Single(body.Params, parameter => parameter.Id == "path");

            Assert.Equal(ParamType.Texture, path.Type);
            Assert.DoesNotContain(body.Layout.ToArray(), field => field.Name == "path");
        }
    }

    [Fact]
    public void Catalog_ShipsTheEightExpectedEffectsWithUniqueIds()
    {
        IReadOnlyList<IEffect> generators = GeneratorEffects.CreateAll(StubHost);
        IReadOnlyList<IEffect> maskKey = MaskKeyEffects.CreateAll(StubHost);
        IReadOnlyList<IEffect> composite = CompositeEffects.CreateAll(StubHost);

        Assert.Equal(14, generators.Count);
        Assert.Equal(7, maskKey.Count);
        Assert.Equal(2, composite.Count);
        Assert.All(generators, effect => Assert.Equal(EffectCategory.Generator, effect.Category));
        Assert.All(maskKey, effect => Assert.Equal(EffectCategory.MaskKey, effect.Category));
        Assert.All(composite, effect => Assert.Equal(EffectCategory.Composite, effect.Category));

        string[] actual = [.. CreateCatalog().Select(effect => effect.Id)];
        Assert.Equal(23, actual.Length);
        Assert.Equal(actual.Distinct(StringComparer.Ordinal).Count(), actual.Length);
        Assert.Equal(ExpectedIds.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        Assert.Equal(22, CreateCatalog().Count(effect => effect is SkSlEffect));
    }

    [Fact]
    public void Params_UseTheSpecIdsPerEffect()
    {
        Dictionary<string, string[]> expected = new(StringComparer.Ordinal)
        {
            ["gen.noise"] = ["scale", "speed", "octaves", "palette", "uTime", "uResolution"],
            ["gen.gradient"] = ["type", "stops", "animate", "uTime", "uResolution"],
            ["gen.solid"] = ["color", "uResolution"],
            ["gen.checker"] = ["cells", "colorA", "colorB", "speed", "angle", "uTime", "uResolution"],
            ["gen.grid"] = ["cells", "thickness", "lineColor", "bgColor", "softness", "speed", "uTime", "uResolution"],
            ["gen.image"] = ["path", "fit", "parallax", "uTime", "uResolution", "uAssetSize"],
            ["gen.video_loop"] = ["path", "fit", "speed", "seekLoop", "uTime", "uResolution", "uAssetSize"],
            ["gen.fbm_noise"] = ["scale", "offsetX", "offsetY", "seed", "speed", "octaves", "lacunarity", "gain", "contrast", "uPhase", "uResolution"],
            ["gen.simple_noise"] = ["scale", "offsetX", "offsetY", "seed", "speed", "contrast", "uPhase", "uResolution"],
            ["gen.voronoi"] = ["scale", "offsetX", "offsetY", "seed", "speed", "mode", "angleOffset", "edgeWidth", "uPhase", "uResolution"],
            ["gen.sdf_shape"] = ["shape", "radius", "thickness", "sides", "softness", "rotation", "tile", "scale", "offsetX", "offsetY", "seed", "speed", "uPhase", "uResolution"],
            ["gen.hedron"] = ["size", "segments", "rings", "rate", "jitter", "chroma", "scale", "offsetX", "offsetY", "seed", "speed", "uPhase", "uResolution"],
            ["gen.blackbody"] = ["temperature", "uResolution"],
            ["gen.gradient_noise"] = ["scale", "offsetX", "offsetY", "seed", "speed", "uPhase", "uResolution"],
            ["fx.cutout"] = ["model", "refine", "feather", "uResolution", "uMaskSize"],
            ["fx.bg_replace"] = ["bgSource", "fit", "parallax", "uResolution", "uMaskSize"],
            ["fx.luma_key"] = ["threshold", "softness", "invert", "spill", "uResolution"],
            ["fx.black_as_alpha"] = ["threshold", "softness", "uResolution"],
            ["fx.chroma_key"] = ["keyHue", "tolerance", "softness", "satMin", "valMin", "spill", "invert", "uResolution"],
            ["fx.color_mask"] = ["keyColor", "range", "fuzziness", "invert", "uResolution"],
            ["fx.replace_color"] = ["fromColor", "toColor", "range", "fuzziness", "preserveLuma", "uResolution"],
            ["core.merge"] = ["blendMode", "opacity", "swapInputs"],
            ["fx.masked_blend"] = ["maskChannel", "invertMask", "opacity", "uResolution"],
        };

        foreach ((string id, string[] ids) in expected)
            Assert.Equal(ids, Effect(id).Params.Select(parameter => parameter.Id));
    }

    [Theory]
    [MemberData(nameof(AnimatedGenerators))]
    public void AnimatedGenerators_DeclareAutoDrivenTime(string id)
    {
        EffectParam time = Assert.Single(ShaderEffect(id).Params, parameter => parameter.Id == "uTime");

        Assert.True(time.AutoDriven);
        Assert.Equal(ParamType.Float, time.Type);
        Assert.Equal(0f, time.Min);
        Assert.Equal(3600f, time.Max);
        Assert.Equal(0f, (float)time.Default);

        // Declared means used: a generator whose SkSL ignores uTime would be pinned to a still frame.
        Assert.Contains("uTime", ShaderEffect(id).SkSl);
    }

    [Theory]
    [MemberData(nameof(ProceduralGenerators))]
    public void ProceduralGenerators_DeclareSharedUxAndAutoDrivenPhase(string id)
    {
        EffectParam phase = Assert.Single(ShaderEffect(id).Params, p => p.Id == SkSlEffect.PhaseId);
        Assert.True(phase.AutoDriven);
        Assert.Contains(SkSlEffect.PhaseId, ShaderEffect(id).SkSl);
        foreach (string sharedParam in new[] { "scale", "offsetX", "offsetY", "seed", "speed" })
            Assert.Contains(ShaderEffect(id).Params, p => p.Id == sharedParam);
    }

    [Fact]
    public void SpecPinnedEnumsAndRanges_MatchTheCatalogTable()
    {
        AssertRange("core.merge", "opacity", 0f, 1f);
        AssertEnum("core.merge", "blendMode", 6);   // BlendMode: normal .. alpha-over
        AssertEnum("fx.cutout", "model", 1);        // ss | rvm
        AssertEnum("fx.bg_replace", "bgSource", 2); // three procedural backgrounds
        AssertEnum("fx.bg_replace", "fit", 2);
        AssertEnum("gen.gradient", "type", 2);      // linear | radial | conic

        EffectParam invert = Assert.Single(Effect("fx.luma_key").Params, parameter => parameter.Id == "invert");
        Assert.Equal(ParamType.Toggle, invert.Type);
        Assert.Equal(0f, invert.Min);
        Assert.Equal(1f, invert.Max);
    }

    [Fact]
    public void Merge_IsAMetadataOnlyCompositeTheSchedulerExecutes()
    {
        IEffect merge = Effect("core.merge");

        Assert.IsNotType<SkSlEffect>(merge);
        Assert.Equal("Объединение", merge.Title);
        Assert.Equal(EffectCategory.Composite, merge.Category);

        NotSupportedException error = Assert.Throws<NotSupportedException>(() => merge.Create(StubHost));
        Assert.Contains("scheduler", error.Message);
    }

    [Fact]
    public void Catalog_EveryShaderEffectCreatesAnInstanceAndDrawsOneFrame()
    {
        foreach (IEffect effect in CreateCatalog().Where(effect => effect is SkSlEffect))
        {
            CompilingEffectHost host = new();
            using IEffectInstance instance = effect.Create(host);
            instance.Initialize(Frame720);
            RecordingRenderContext render = new();

            instance.Process(default, render, SourceTexture, DestinationTexture);

            if (effect.InputPorts.Count >= 2)
            {
                MultiDrawCall multi = Assert.Single(render.MultiPasses);
                Assert.Equal(0, instance.HistoryFramesRequired);
                Assert.Equal(SourceTexture, multi.Sources[0]);
                Assert.Equal(DestinationTexture, multi.Destination);
                Assert.NotEmpty(multi.Block);
            }
            else
            {
                DrawPassCall pass = Assert.Single(render.Passes);
                Assert.Equal(0, instance.HistoryFramesRequired);
                Assert.Equal(SourceTexture, pass.Source);
                Assert.Equal(DestinationTexture, pass.Destination);
                Assert.NotEmpty(pass.Block);
            }
        }
    }

    /// <summary>Catalog under test: the three declaration packs of this wave, in declaration order.</summary>
    private static IReadOnlyList<IEffect> CreateCatalog()
        => [.. GeneratorEffects.CreateAll(StubHost),
            .. MaskKeyEffects.CreateAll(StubHost),
            .. CompositeEffects.CreateAll(StubHost)];

    private static IEffect Effect(string id) => CreateCatalog().Single(effect => effect.Id == id);

    private static SkSlEffect ShaderEffect(string id) => Assert.IsType<SkSlEffect>(Effect(id));

    private static TheoryData<string> Data(IEnumerable<IEffect> effects)
    {
        TheoryData<string> data = new();
        foreach (IEffect effect in effects)
            data.Add(effect.Id);

        return data;
    }

    private static void AssertEnum(string id, string paramId, float max)
    {
        EffectParam parameter = Assert.Single(Effect(id).Params, p => p.Id == paramId);

        Assert.Equal(ParamType.Enum, parameter.Type);
        Assert.Equal(0f, parameter.Min);
        Assert.Equal(max, parameter.Max);
        Assert.Equal(1f, parameter.Step);
        Assert.InRange(DefaultOf(parameter), 0f, max);
    }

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
