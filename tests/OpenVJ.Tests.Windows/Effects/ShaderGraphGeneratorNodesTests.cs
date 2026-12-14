using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Unity Shader Graph parity (P2) for procedural/UV nodes: Blackbody temperature color,
/// Gradient Noise (Perlin) generator, and Flipbook atlas effect.
/// </summary>
public sealed class ShaderGraphGeneratorNodesTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Fact]
    public void Blackbody_MatchesUnityGeneratedFormulaAt6500K()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] rgba = Run(harness, "gen.blackbody", harness.SourceTexture,
            (_, _) => { });

        double t = 6500.0;
        double r = 56100000.0 * Math.Pow(t, -1.5) + 148.0;
        double g = 100.04 * Math.Log(t) - 623.6;
        double b = 194.18 * Math.Log(t) - 1448.6;
        byte[] expected =
        [
            (byte)Math.Round(Math.Clamp(r, 0, 255)),
            (byte)Math.Round(Math.Clamp(g, 0, 255)),
            (byte)Math.Round(Math.Clamp(b, 0, 255)),
        ];

        Assert.InRange(Math.Abs(rgba[0] - expected[0]), 0, 3);
        Assert.InRange(Math.Abs(rgba[1] - expected[1]), 0, 3);
        Assert.InRange(Math.Abs(rgba[2] - expected[2]), 0, 3);
        Assert.Equal(255, rgba[3]);
    }

    [Fact]
    public void Blackbody_TemperatureChangesColor()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] cold = Run(harness, "gen.blackbody", harness.SourceTexture,
            (layout, values) => values[layout.IndexOf("temperature")] = ParamValue.Of(2000f));
        byte[] hot = Run(harness, "gen.blackbody", harness.SourceTexture,
            (layout, values) => values[layout.IndexOf("temperature")] = ParamValue.Of(18000f));

        Assert.NotEqual(cold[0], hot[0]);
        Assert.True(cold[0] > cold[2], "2000K should be red-dominated");
    }

    [Fact]
    public void GradientNoise_IsDeterministicNonBlankAndResponsiveToScaleAndOffset()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] a = Run(harness, "gen.gradient_noise", harness.SourceTexture, (_, _) => { });
        byte[] b = Run(harness, "gen.gradient_noise", harness.SourceTexture, (_, _) => { });

        Assert.Equal(a, b);

        bool varies = false;
        for (int i = 4; i < a.Length; i += 4)
        {
            if (a[i] != a[0])
            {
                varies = true;
                break;
            }
        }
        Assert.True(varies, "gradient noise should vary across pixels");
        Assert.All(Enumerable.Range(0, Width * Height), p => Assert.Equal(255, a[p * 4 + 3]));

        byte[] scaled = Run(harness, "gen.gradient_noise", harness.SourceTexture,
            (layout, values) => values[layout.IndexOf("scale")] = ParamValue.Of(3f));
        byte[] offset = Run(harness, "gen.gradient_noise", harness.SourceTexture,
            (layout, values) => values[layout.IndexOf("offsetX")] = ParamValue.Of(0.37f));

        Assert.NotEqual(a, scaled);
        Assert.NotEqual(a, offset);
    }

    [Fact]
    public void Flipbook_SingleTileOneByOneIsIdentity()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef src = RenderSolid(harness, 0.3f, 0.6f, 0.9f, 1f);
        byte[] source = harness.ReadRgba(src);

        byte[] result = Run(harness, "fx.flipbook", src, (layout, values) =>
        {
            values[layout.IndexOf("width")] = ParamValue.Of(1f);
            values[layout.IndexOf("height")] = ParamValue.Of(1f);
            values[layout.IndexOf("tile")] = ParamValue.Of(0f);
        });

        AssertMaxDiff(source, result, 2);
    }

    [Fact]
    public void Flipbook_MapsTileIndexToAtlasCellAndHonorsInvertToggles()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef checker = RenderToSlot(harness, "gen.checker", harness.SourceTexture,
            (layout, values) =>
            {
                values[layout.IndexOf("cells")] = ParamValue.Of(2f);
                values[layout.IndexOf("colorA")] = new ParamValue(1f, 1f, 1f, 1f);
                values[layout.IndexOf("colorB")] = new ParamValue(0f, 0f, 0f, 1f);
                values[layout.IndexOf("speed")] = ParamValue.Of(0f);
            });
        byte[] atlas = harness.ReadRgba(checker);

        // Atlas center of each 2x2 cell: tile 0 top-left (16,16), tile 1 top-right (48,16),
        // invertY=false moves tile 0 to the bottom-left cell (16,48).
        byte tile0Top = SourcePixel(atlas, 16, 16, 0);
        byte tile1Top = SourcePixel(atlas, 48, 16, 0);
        byte tile0Bottom = SourcePixel(atlas, 16, 48, 0);
        Assert.NotEqual(tile0Top, tile1Top);

        byte[] t0 = Run(harness, "fx.flipbook", checker, (layout, values) =>
        {
            values[layout.IndexOf("width")] = ParamValue.Of(2f);
            values[layout.IndexOf("height")] = ParamValue.Of(2f);
            values[layout.IndexOf("tile")] = ParamValue.Of(0f);
        });
        byte[] t1 = Run(harness, "fx.flipbook", checker, (layout, values) =>
        {
            values[layout.IndexOf("width")] = ParamValue.Of(2f);
            values[layout.IndexOf("height")] = ParamValue.Of(2f);
            values[layout.IndexOf("tile")] = ParamValue.Of(1f);
        });
        byte[] t0NoInvertY = Run(harness, "fx.flipbook", checker, (layout, values) =>
        {
            values[layout.IndexOf("width")] = ParamValue.Of(2f);
            values[layout.IndexOf("height")] = ParamValue.Of(2f);
            values[layout.IndexOf("tile")] = ParamValue.Of(0f);
            values[layout.IndexOf("invertY")] = ParamValue.Of(0f);
        });

        int center = CenterIndex();
        AssertClose(tile0Top, t0[center], 4);
        AssertClose(tile1Top, t1[center], 4);
        AssertClose(tile0Bottom, t0NoInvertY[center], 4);
    }

    private static GpuTextureRef RenderSolid(EffectGoldenTests.CpuSkiaRenderHarness harness,
        float r, float g, float b, float a)
        => RenderToSlot(harness, "gen.solid", harness.SourceTexture, (layout, values) =>
            values[layout.IndexOf("color")] = new ParamValue(r, g, b, a));

    private static byte[] Run(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        GpuTextureRef src, Action<ParamLayout, ParamValue[]> configure)
    {
        GpuTextureRef dst = RenderToSlot(harness, effectId, src, configure);
        return harness.ReadRgba(dst);
    }

    private static GpuTextureRef RenderToSlot(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        GpuTextureRef src, Action<ParamLayout, ParamValue[]> configure)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == effectId);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in FixedContext, values);
        configure(layout, values);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in FixedContext, harness, src, dst);
        return dst;
    }

    private static int CenterIndex() => ((Height / 2) * Width + Width / 2) * 4;

    private static byte SourcePixel(byte[] rgba, int x, int y, int channel)
        => rgba[(y * Width + x) * 4 + channel];

    private static void AssertClose(byte expected, byte actual, int tolerance)
        => Assert.True(Math.Abs(expected - actual) <= tolerance,
            $"Expected {expected} ± {tolerance}, actual {actual}.");

    private static void AssertMaxDiff(byte[] expected, byte[] actual, int maxAbsDiff)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            int diff = Math.Abs(expected[i] - actual[i]);
            Assert.True(diff <= maxAbsDiff, $"Byte {i}: expected {expected[i]}, actual {actual[i]} (diff {diff}).");
        }
    }
}
