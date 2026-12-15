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
/// Aggregate catalog contract (spec §7.4): <see cref="EffectCatalog"/> ships the complete MVP set — 25 effects
/// across six packs plus the metadata-only <c>core.merge</c> — with unique ids, compiling passes, per-effect
/// history/mask flags, and one merge that refuses to become a pass.
/// </summary>
public sealed class EffectCatalogTests
{
    private static readonly IEffectHost StubHost = new CompilingEffectHost();
    private static readonly FrameInfo Frame720 = new(1280, 720, 60, ColorMatrix.Bt709, ColorRange.Full);
    private static readonly GpuTextureRef SourceTexture = new(2, 1280, 720, TexturePixelFormat.Rgba8);
    private static readonly GpuTextureRef DestinationTexture = new(3, 1280, 720, TexturePixelFormat.Rgba8);

    /// <summary>The shipped catalog, spelled out: a silent drop or rename must fail here, not in a preset.</summary>
    private static readonly string[] ExpectedIds =
    [
        "fx.rgb_shift", "fx.chroma_bleed", "fx.scanlines", "fx.block_glitch", "fx.pixel_sort", "fx.vhs",
        "fx.bad_tracking", "fx.crt", "fx.hiss_glitch", "fx.tremble_glitch", "fx.hedron", "fx.contour_glitch",
        "fx.ascii", "fx.dither", "fx.halftone", "fx.posterize", "fx.kuwahara", "fx.edge_detect", "fx.invert_threshold", "fx.invert",
        "fx.transform", "fx.color_grade", "fx.blur", "fx.sharpen", "fx.bloom", "fx.metaballs",
        "fx.kaleidoscope", "fx.pixelate", "fx.mirror_tile", "fx.zoom_blur", "fx.noise_displace", "fx.displace",
        "fx.polar_coords", "fx.tile_offset", "fx.twirl", "fx.spherize", "fx.radial_shear",
        "fx.gradient_map",
        "gen.plasma", "gen.noise", "gen.gradient", "gen.solid", "gen.checker", "gen.grid", "gen.image", "gen.video_loop",
        "gen.fbm_noise", "gen.simple_noise", "gen.voronoi", "gen.sdf_shape", "gen.hedron",
        "fx.trails", "fx.datamosh_lite", "fx.frame_hold", "fx.ghost", "fx.slit_scan", "fx.slit_glitch", "fx.slit_invert_warp",
        "fx.cutout", "fx.bg_replace", "fx.luma_key", "fx.black_as_alpha", "fx.chroma_key", "fx.color_mask", "fx.replace_color",
        "fx.math_add", "fx.math_subtract", "fx.math_multiply", "fx.math_divide", "fx.math_min", "fx.math_max",
        "fx.math_absdiff", "fx.math_power", "fx.math_step", "fx.math_modulo", "fx.math_smoothstep",
        "fx.image_remap", "fx.channel_extract", "fx.channel_combine", "fx.channel_swizzle", "fx.custom",
        "fx.channel_mixer", "fx.colorspace_conversion",
        "fx.math_floor", "fx.math_ceiling", "fx.math_round", "fx.math_truncate", "fx.math_sign",
        "fx.math_log", "fx.math_exponential", "fx.math_reciprocal",
        "fx.math_sawtooth_wave", "fx.math_square_wave", "fx.math_triangle_wave",
        "gen.blackbody", "gen.gradient_noise", "fx.flipbook",
        "fx.vector_dot", "fx.vector_cross", "fx.vector_length",
        "fx.parallax", "fx.normal_from_height", "fx.grain", "fx.glitch_invert_sort",
        "core.merge", "fx.masked_blend",
    ];

    private static readonly string[] FeedbackIds =
    [
        "fx.trails", "fx.datamosh_lite", "fx.frame_hold", "fx.ghost", "fx.slit_scan", "fx.slit_glitch", "fx.slit_invert_warp",
    ];

    private static readonly string[] MaskCompositeIds = ["fx.cutout", "fx.bg_replace"];

    /// <summary>SkSL-backed declarations; <c>gen.plasma</c> and <c>core.merge</c> are not <see cref="SkSlEffect"/>.</summary>
    public static TheoryData<string> ShaderIds()
        => Data(CreateCatalog().Where(effect => effect is SkSlEffect).Select(effect => effect.Id));

    public static TheoryData<string> FeedbackIdsData() => Data(FeedbackIds);

    public static TheoryData<string> MaskIdsData() => Data(MaskCompositeIds);

    [Fact]
    public void Catalog_ShipsTheExpectedEntries()
    {
        IReadOnlyList<IEffect> catalog = CreateCatalog();
        string[] actual = [.. catalog.Select(effect => effect.Id)];

        Assert.Equal(106, actual.Length);
        Assert.Equal(106, actual.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ExpectedIds.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        Assert.All(catalog, effect => Assert.False(string.IsNullOrWhiteSpace(effect.Title), effect.Id));
    }

    [Fact]
    public void Catalog_ShipsAllEffectsVisibleInPalette()
    {
        IReadOnlyList<IEffect> catalog = CreateCatalog();

        Assert.Equal(106, catalog.Count);
        Assert.All(catalog, effect => Assert.True(effect.IsVisible, $"{effect.Id} should be visible in Track 3."));
    }

    [Fact]
    public void Catalog_PackSizesMatchTheSpec()
    {
        IReadOnlyList<IEffect> catalog = CreateCatalog();

        Assert.Equal(13, catalog.Count(effect => effect.Category == EffectCategory.Glitch));
        Assert.Equal(30, catalog.Count(effect => effect.Category == EffectCategory.Stylize));
        Assert.Equal(15, catalog.Count(effect => effect.Category == EffectCategory.Generator));
        Assert.Equal(7, catalog.Count(effect => effect.Category == EffectCategory.Feedback));
        Assert.Equal(7, catalog.Count(effect => effect.Category == EffectCategory.MaskKey));
        Assert.Equal(32, catalog.Count(effect => effect.Category == EffectCategory.Math));
        Assert.Equal(2, catalog.Count(effect => effect.Category == EffectCategory.Composite));
    }

    [Theory]
    [MemberData(nameof(ShaderIds))]
    public void EveryShaderEffect_CompilesEveryPassAndDeclaresItsSourceChild(string id)
    {
        SkSlEffect body = Assert.IsType<SkSlEffect>(CreateCatalog().Single(effect => effect.Id == id));

        Assert.NotEmpty(body.Passes);
        foreach (string pass in body.Passes)
        {
            using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(pass, out string errors);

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
        }
    }

    [Theory]
    [MemberData(nameof(FeedbackIdsData))]
    public void FeedbackEffects_DeclareHistoryAndRequestTheRing(string id)
    {
        IEffect effect = CreateCatalog().Single(candidate => candidate.Id == id);
        if (id == "fx.frame_hold")
        {
            Assert.IsType<FrameHoldEffect>(effect);
            using IEffectInstance captureInstance = effect.Create(new CompilingEffectHost());
            Assert.Equal(0, captureInstance.HistoryFramesRequired);
            Assert.False(captureInstance.RequiresPersonMask);
            return;
        }

        SkSlEffect body = Assert.IsType<SkSlEffect>(effect);

        foreach (string pass in body.Passes)
        {
            using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(pass, out string errors);

            Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
            Assert.Contains(SkSlEffect.HistoryChild, shader.Children ?? []);
        }

        using IEffectInstance instance = body.Create(new CompilingEffectHost());
        Assert.True(instance.HistoryFramesRequired >= 1, $"{id} must keep at least one history frame.");
    }

    [Fact]
    public void OnlyTheTwoMaskComposites_RequireThePersonMask()
    {
        foreach (IEffect effect in CreateCatalog().Where(effect => effect is SkSlEffect))
        {
            using IEffectInstance instance = effect.Create(new CompilingEffectHost());
            bool expected = MaskCompositeIds.Contains(effect.Id);

            Assert.True(expected == instance.RequiresPersonMask,
                $"{effect.Id}: RequiresPersonMask was {instance.RequiresPersonMask}, expected {expected}.");
        }
    }

    [Theory]
    [MemberData(nameof(MaskIdsData))]
    public void MaskComposites_ReadTheMaskBusChild(string id)
    {
        SkSlEffect body = Assert.IsType<SkSlEffect>(CreateCatalog().Single(effect => effect.Id == id));
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(body.SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
        Assert.Contains(SkSlEffect.MaskChild, shader.Children ?? []);
    }

    [Theory]
    [MemberData(nameof(ShaderIds))]
    public void EveryShaderEffect_CreatesAnInstanceAndDrawsOneFrame(string id)
    {
        IEffect effect = CreateCatalog().Single(candidate => candidate.Id == id);
        using IEffectInstance instance = effect.Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        CatalogRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        Assert.True(render.DrawCalls > 0, $"{id} drew nothing.");
    }

    [Fact]
    public void GenPlasma_IsTheLegacyGeneratorAndKeepsItsOwnLayout()
    {
        IEffect effect = Assert.Single(CreateCatalog(), candidate => candidate.Id == "gen.plasma");

        Assert.IsType<GenPlasmaEffect>(effect);
        Assert.Equal(EffectCategory.Generator, effect.Category);
        using IEffectInstance instance = effect.Create(StubHost);
        Assert.Equal(0, instance.HistoryFramesRequired);
        Assert.False(instance.RequiresPersonMask);

        // gen.plasma predates the srcTex pass seam: it draws through DrawShader, so it has no source child.
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(GenPlasmaEffect.SkSl, out string errors);
        Assert.True(shader is not null && string.IsNullOrEmpty(errors), errors);
        Assert.Equal(
            GenPlasmaEffect.Layout.ToArray().Select(field => field.Name).Order(StringComparer.Ordinal),
            (shader.Uniforms ?? []).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("srcTex", shader.Children ?? []);
    }

    [Fact]
    public void Merge_IsMetadataOnlyAndNeverProducesAPass()
    {
        IEffect merge = Assert.Single(CreateCatalog(), effect => effect.Id == "core.merge");

        Assert.Equal(EffectCategory.Composite, merge.Category);
        Assert.Equal(
            ["blendMode", "opacity", "swapInputs"],
            merge.Params.Select(parameter => parameter.Id));
        Assert.Throws<NotSupportedException>(() => merge.Create(StubHost));
    }

    private static IReadOnlyList<IEffect> CreateCatalog() => EffectCatalog.CreateAll(StubHost);

    private static TheoryData<string> Data(IEnumerable<string> ids)
    {
        TheoryData<string> data = new();
        foreach (string id in ids)
            data.Add(id);

        return data;
    }
}

/// <summary>One recorded draw: pass sources plus the history ref <c>DrawPass2</c> bound to <c>histTex</c>.</summary>
internal readonly record struct CatalogDrawCall(
    ICompiledShader Shader, GpuTextureRef Source, GpuTextureRef History, GpuTextureRef Destination, byte[] Block);

/// <summary>
/// Render context stub for the catalog: identifies the history frame, counts every draw (pass or shader) and
/// every temp rental, so a feedback effect's binding and a generator's <c>DrawShader</c> are both observable.
/// </summary>
internal sealed class CatalogRenderContext : IRenderContext
{
    public static readonly GpuTextureRef HistoryTexture = new(7, 1280, 720, TexturePixelFormat.Rgba8);

    public List<CatalogDrawCall> Passes { get; } = [];

    public List<CatalogDrawCall> HistoryPasses { get; } = [];

    public List<int> RequestedHistoryFrames { get; } = [];

    public int ShaderDraws { get; private set; }

    public int Blits { get; private set; }

    public int TempRentals { get; private set; }

    public int DrawCalls => Passes.Count + HistoryPasses.Count + ShaderDraws + Blits;

    public GpuTextureRef GetHistoryFrame(int framesAgo)
    {
        RequestedHistoryFrames.Add(framesAgo);
        return framesAgo == 1 ? HistoryTexture : default;
    }

    public GpuTextureRef GetMaskTexture() => default;

    public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
    {
        TempRentals++;
        return default;
    }

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
        => ShaderDraws++;

    public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock)
        => Passes.Add(new CatalogDrawCall(shader, source, default, destination, uniformBlock.ToArray()));

    public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => Passes.Add(new CatalogDrawCall(shader, source, history, destination, uniformBlock.ToArray()));

    public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
        ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => HistoryPasses.Add(new CatalogDrawCall(shader, source, history[0], destination, uniformBlock.ToArray()));

    public void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
        ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => Passes.Add(new CatalogDrawCall(shader, sources.Length > 0 ? sources[0] : default, default, destination, uniformBlock.ToArray()));

    public void Clear(GpuTextureRef target)
    {
    }

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
        => Blits++;

    public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs)
    {
    }
}
