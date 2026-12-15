using System;
using System.Buffers.Binary;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// P0-1 regression matrix: shader declarations carry the real frame size, and resolution-scaled geometry
/// survives a 2× render-size change after the larger frame is reduced to the smaller frame's grid.
/// </summary>
public sealed class ResolutionContractTests
{
    private const int LowWidth = 640;
    private const int LowHeight = 360;
    private const int HighWidth = 1280;
    private const int HighHeight = 720;

    public static TheoryData<string> ShaderIds() => EffectCatalogTests.ShaderIds();

    public static TheoryData<string> GeneratorIds()
    {
        TheoryData<string> data = new();
        foreach (string id in new[]
                 {
                     "gen.plasma", "gen.noise", "gen.gradient", "gen.solid", "gen.checker", "gen.grid",
                     "gen.image", "gen.video_loop",
                     "gen.fbm_noise", "gen.simple_noise", "gen.voronoi", "gen.sdf_shape",
                 })
            data.Add(id);
        return data;
    }

    public static TheoryData<string> PixelScaledIds()
    {
        TheoryData<string> data = new();
        foreach (string id in new[]
                 {
                     "fx.chroma_bleed", "fx.block_glitch", "fx.pixel_sort", "fx.datamosh_lite", "fx.kuwahara", "fx.vhs",
                     "fx.crt", "fx.blur", "fx.kaleidoscope", "fx.pixelate", "fx.mirror_tile", "fx.zoom_blur",
                     "fx.noise_displace", "fx.edge_detect",
                     "fx.polar_coords", "fx.tile_offset", "fx.twirl", "fx.spherize", "fx.radial_shear",
                     "fx.parallax", "fx.normal_from_height", "fx.bloom", "fx.glitch_invert_sort",
                 })
            data.Add(id);
        return data;
    }

    [Fact]
    public void Transform_KeepsSameNormalizedGeometryAtTwoResolutions()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness low = new(LowWidth, LowHeight, normalizedSource: true);
        using EffectGoldenTests.CpuSkiaRenderHarness high = new(HighWidth, HighHeight, normalizedSource: true);
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

        byte[] lowPixels = RenderTransform(low, in ctx);
        byte[] highPixels = RenderTransform(high, in ctx);

        AssertNormalizedClose("fx.transform", lowPixels, Downsample2x(highPixels), maxMeanDiff: 4, maxDiff: 40, border: 8);
    }

    [Theory]
    [MemberData(nameof(ShaderIds))]
    public void EveryShaderEffect_DeclaresAndPacksTheCurrentFrameSize(string id)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(64, 64);
        SkSlEffect effect = Assert.IsType<SkSlEffect>(EffectCatalog.CreateAll(harness)
            .Single(candidate => candidate.Id == id));

        EffectParam resolution = Assert.Single(effect.Params, parameter => parameter.Id == SkSlEffect.ResolutionId);
        Assert.Equal(ParamType.Vec2, resolution.Type);
        Assert.True(resolution.AutoDriven, $"{id}: uResolution must be engine-written.");

        foreach (string pass in effect.Passes)
        {
            using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(pass, out string errors);
            Assert.True(shader is not null && string.IsNullOrEmpty(errors), $"{id}: {errors}");
            Assert.Contains(SkSlEffect.ResolutionId, shader.Uniforms ?? []);
        }

        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(1920, 1080, 60, ColorMatrix.Bt709, ColorRange.Full));
        RecordingRenderContext render = new();
        instance.Process(default, render, harness.SourceTexture,
            new GpuTextureRef(99, 1920, 1080, TexturePixelFormat.Rgba8));

        UniformField field = effect.Layout.ToArray().Single(candidate => candidate.Name == SkSlEffect.ResolutionId);
        byte[] block = render.Passes.Count > 0
            ? render.Passes[0].Block
            : render.MultiPasses.Count > 0
                ? render.MultiPasses[0].Block
                : render.HistoryPasses[0].Block;
        Assert.Equal(1920f, BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(field.ByteOffset)));
        Assert.Equal(1080f, BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(field.ByteOffset + sizeof(float))));
    }

    [Theory]
    [MemberData(nameof(GeneratorIds))]
    public void Generators_KeepTheSameNormalizedGeometryAtTwoResolutions(string id)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness low = new(LowWidth, LowHeight, normalizedSource: true);
        using EffectGoldenTests.CpuSkiaRenderHarness high = new(HighWidth, HighHeight, normalizedSource: true);
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

        byte[] lowPixels = Render(id, low, in ctx);
        byte[] highPixels = Render(id, high, in ctx);

        AssertNormalizedClose(id, lowPixels, Downsample2x(highPixels), maxMeanDiff: 8, maxDiff: 48);
    }

    [Theory]
    [InlineData("gen.noise", 0)]
    [InlineData("gen.plasma", 160)]
    public void HeightReferencedGenerators_MatchAtTheSamePixelsAcrossAspectRatios(string id, int centerOffset)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness wide = new(1280, 720, normalizedSource: true);
        using EffectGoldenTests.CpuSkiaRenderHarness narrow = new(960, 720, normalizedSource: true);
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

        byte[] widePixels = Render(id, wide, in ctx);
        byte[] narrowPixels = Render(id, narrow, in ctx);

        int worst = 0;
        for (int y = 0; y < 720; y++)
        {
            for (int x = centerOffset; x < centerOffset + 960; x++)
            {
                int index = (y * 1280 + x) * 4;
                int narrowIndex = (y * 960 + x - centerOffset) * 4;
                for (int channel = 0; channel < 4; channel++)
                    worst = Math.Max(worst, Math.Abs(widePixels[index + channel] - narrowPixels[narrowIndex + channel]));
            }
        }

        Assert.True(worst <= 2, $"{id} changes at identical pixels when only the aspect ratio changes: maxAbsDiff={worst}.");
    }

    [Theory]
    [MemberData(nameof(PixelScaledIds))]
    public void PixelScaledEffects_KeepTheSameNormalizedGeometryAtTwoResolutions(string id)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness low = new(LowWidth, LowHeight, normalizedSource: true);
        using EffectGoldenTests.CpuSkiaRenderHarness high = new(HighWidth, HighHeight, normalizedSource: true);
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

        byte[] lowPixels = Render(id, low, in ctx, stabilizeFixture: true);
        byte[] highPixels = Render(id, high, in ctx, stabilizeFixture: true);

        AssertNormalizedClose(id, lowPixels, Downsample2x(highPixels), maxMeanDiff: 12, maxDiff: 80, border: 8);
    }

    [Fact]
    public void Ascii_CellGeometryScalesWithFrameHeight()
    {
        const int width = 1280;
        const int height = 720;
        using EffectGoldenTests.CpuSkiaRenderHarness low = new(width, height, normalizedSource: true);
        using EffectGoldenTests.CpuSkiaRenderHarness high = new(width * 2, height * 2, normalizedSource: true);
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

        byte[] lowPixels = Render("fx.ascii", low, in ctx, stabilizeFixture: true);
        byte[] highPixels = Render("fx.ascii", high, in ctx, stabilizeFixture: true);

        AssertNormalizedClose("fx.ascii", lowPixels, Downsample2x(highPixels, width, height),
            maxMeanDiff: 12, maxDiff: 80, border: 32, width: width, height: height, maxLargeFraction: 0.03);
    }

    [Theory]
    [InlineData("pass.vignette")]
    [InlineData("pass.ripple")]
    public void StressPasses_KeepTheSameNormalizedGeometryAtTwoResolutions(string id)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness low = new(LowWidth, LowHeight, normalizedSource: true);
        using EffectGoldenTests.CpuSkiaRenderHarness high = new(HighWidth, HighHeight, normalizedSource: true);
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

        byte[] lowPixels = RenderPass(id, low, in ctx);
        byte[] highPixels = RenderPass(id, high, in ctx);

        AssertNormalizedClose(id, lowPixels, Downsample2x(highPixels), maxMeanDiff: 8, maxDiff: 64, border: 16);
    }

    private static byte[] RenderPass(string id, EffectGoldenTests.CpuSkiaRenderHarness harness, in FrameContext ctx)
    {
        PassEffect pass = PassEffects.CreatePasses(
            (source, language, layout) => harness.CompileShader(source, language, layout),
            (shader, source, destination, block, _) => harness.DrawPass(shader, source, destination, block))
            .Single(candidate => candidate.Id == id);
        using PassEffect.Instance instance = (PassEffect.Instance)pass.Create(harness);
        instance.Initialize(new FrameInfo(harness.SourceTexture.Width, harness.SourceTexture.Height, 60,
            ColorMatrix.Bt709, ColorRange.Full));
        instance.Phase = 0.5f;
        GpuTextureRef destination = harness.CreateTexture(harness.SourceTexture.Width, harness.SourceTexture.Height,
            TexturePixelFormat.Rgba8);
        instance.Process(in ctx, harness, harness.SourceTexture, destination);
        return harness.ReadRgba(destination);
    }

    private static byte[] Render(string id, EffectGoldenTests.CpuSkiaRenderHarness harness, in FrameContext ctx,
        bool stabilizeFixture = false)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(candidate => candidate.Id == id);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(harness.SourceTexture.Width, harness.SourceTexture.Height, 60,
            ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in ctx, values);
        if (stabilizeFixture && id == "fx.vhs")
            values[layout.IndexOf("noise")] = ParamValue.Of(0f);
        if (stabilizeFixture && id == "fx.ascii")
            values[layout.IndexOf("cell")] = ParamValue.Of(24f);

        return harness.Execute(instance, in ctx, values);
    }

    private static byte[] RenderTransform(EffectGoldenTests.CpuSkiaRenderHarness harness, in FrameContext ctx)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(candidate => candidate.Id == "fx.transform");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(harness.SourceTexture.Width, harness.SourceTexture.Height, 60,
            ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("translateX")] = ParamValue.Of(0.15f);
        values[layout.IndexOf("scale")] = ParamValue.Of(0.7f);
        values[layout.IndexOf("rotate")] = ParamValue.Of(0.125f);
        values[layout.IndexOf("edgeMode")] = ParamValue.Of(2f);
        return harness.Execute(instance, in ctx, values);
    }

    private static byte[] Downsample2x(byte[] source, int width = LowWidth, int height = LowHeight)
    {
        byte[] result = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int destination = (y * width + x) * 4;
                int topLeft = ((y * 2) * width * 2 + x * 2) * 4;
                int topRight = topLeft + 4;
                int bottomLeft = topLeft + width * 2 * 4;
                int bottomRight = bottomLeft + 4;
                for (int channel = 0; channel < 4; channel++)
                {
                    int sum = source[topLeft + channel] + source[topRight + channel]
                        + source[bottomLeft + channel] + source[bottomRight + channel];
                    result[destination + channel] = (byte)((sum + 2) / 4);
                }
            }
        }

        return result;
    }

    private static void AssertNormalizedClose(string id, byte[] expected, byte[] actual, int maxMeanDiff,
        int maxDiff, int border = 0, int width = LowWidth, int height = LowHeight,
        double maxLargeFraction = 0.005)
    {
        Assert.Equal(expected.Length, actual.Length);
        long total = 0;
        int count = 0;
        int largeDiffs = 0;
        int worst = 0;
        for (int y = border; y < height - border; y++)
        {
            for (int x = border; x < width - border; x++)
            {
                for (int channel = 0; channel < 4; channel++)
                {
                    int index = (y * width + x) * 4 + channel;
                    int diff = Math.Abs(expected[index] - actual[index]);
                    total += diff;
                    count++;
                    if (diff > maxDiff)
                        largeDiffs++;
                    worst = Math.Max(worst, diff);
                }
            }
        }

        double mean = (double)total / count;
        double largeFraction = (double)largeDiffs / count;
        Assert.True(mean <= maxMeanDiff && largeFraction <= maxLargeFraction,
            $"{id} changes with resolution: meanAbsDiff={mean:F3} (limit {maxMeanDiff}), " +
            $"maxAbsDiff={worst}, channels over {maxDiff}={largeFraction:P2} (limit {maxLargeFraction:P2}).");
    }
}
