using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Unity Shader Graph node parity (P1): Channel Mixer weights and Colorspace Conversion
/// RGB/Linear/HSV formulas from Unity's generated node code.
/// </summary>
public sealed class ShaderGraphColorNodesTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Fact]
    public void ChannelMixer_DefaultIdentityMatchesInput()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef src = RenderSolid(harness, 0.8f, 0.4f, 0.2f, 1f);
        byte[] expected = harness.ReadRgba(src);

        byte[] actual = RunEffect(harness, "fx.channel_mixer", src, (_, _) => { });

        AssertMaxDiff(expected, actual, 2);
    }

    [Fact]
    public void ChannelMixer_AppliesUnityWeightMatrixOnStraightRgbAndKeepsAlpha()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef src = RenderSolid(harness, 0.8f, 0.4f, 0.2f, 0.5f);

        byte[] actual = RunEffect(harness, "fx.channel_mixer", src, (layout, values) =>
        {
            values[layout.IndexOf("redR")] = ParamValue.Of(0f);
            values[layout.IndexOf("redB")] = ParamValue.Of(1f);
            values[layout.IndexOf("blueR")] = ParamValue.Of(1f);
            values[layout.IndexOf("blueB")] = ParamValue.Of(0f);
        });

        // Swapped R/B, alpha 0.5 -> premultiplied (0.2, 0.4, 0.8) * 0.5
        AssertClose(26, actual[0], 3);
        AssertClose(51, actual[1], 3);
        AssertClose(102, actual[2], 3);
        AssertClose(128, actual[3], 2);
    }

    [Fact]
    public void ChannelMixer_WeightedSumMatchesUnityDotProduct()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef src = RenderSolid(harness, 10f / 255f, 50f / 255f, 200f / 255f, 1f);

        // OutRed = 0.5*R + 0.25*G + 0.25*B = 5/255 + 12.5/255 + 50/255 = 67.5/255
        byte[] actual = RunEffect(harness, "fx.channel_mixer", src, (layout, values) =>
        {
            values[layout.IndexOf("redR")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("redG")] = ParamValue.Of(0.25f);
            values[layout.IndexOf("redB")] = ParamValue.Of(0.25f);
        });

        AssertClose(68, actual[0], 3);
    }

    [Fact]
    public void ColorspaceConversion_RgbToHsv_MatchesUnityConstants()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef red = RenderSolid(harness, 1f, 0f, 0f, 1f);
        GpuTextureRef green = RenderSolid(harness, 0f, 1f, 0f, 1f);
        GpuTextureRef white = RenderSolid(harness, 1f, 1f, 1f, 1f);

        byte[] hsvRed = RunEffect(harness, "fx.colorspace_conversion", red, (layout, values) =>
        {
            values[layout.IndexOf("from")] = ParamValue.Of(0f);
            values[layout.IndexOf("to")] = ParamValue.Of(2f);
        });
        byte[] hsvGreen = RunEffect(harness, "fx.colorspace_conversion", green, (layout, values) =>
        {
            values[layout.IndexOf("from")] = ParamValue.Of(0f);
            values[layout.IndexOf("to")] = ParamValue.Of(2f);
        });
        byte[] hsvWhite = RunEffect(harness, "fx.colorspace_conversion", white, (layout, values) =>
        {
            values[layout.IndexOf("from")] = ParamValue.Of(0f);
            values[layout.IndexOf("to")] = ParamValue.Of(2f);
        });

        AssertClose(0, hsvRed[0], 2);
        AssertClose(255, hsvRed[1], 2);
        AssertClose(255, hsvRed[2], 2);
        AssertClose(85, hsvGreen[0], 3); // 1/3
        AssertClose(0, hsvWhite[1], 2);
        AssertClose(255, hsvWhite[2], 2);
    }

    [Fact]
    public void ColorspaceConversion_HsvToRgb_MatchesUnityConstants()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef hsvGreen = RenderSolid(harness, 1f / 3f, 1f, 1f, 1f);

        byte[] rgb = RunEffect(harness, "fx.colorspace_conversion", hsvGreen, (layout, values) =>
        {
            values[layout.IndexOf("from")] = ParamValue.Of(2f);
            values[layout.IndexOf("to")] = ParamValue.Of(0f);
        });

        AssertClose(0, rgb[0], 3);
        AssertClose(255, rgb[1], 3);
        AssertClose(0, rgb[2], 3);
    }

    [Fact]
    public void ColorspaceConversion_RgbLinear_RoundTripsMidGray()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef midGray = RenderSolid(harness, 0.5f, 0.5f, 0.5f, 1f);

        byte[] linear = RunEffect(harness, "fx.colorspace_conversion", midGray, (layout, values) =>
        {
            values[layout.IndexOf("from")] = ParamValue.Of(0f);
            values[layout.IndexOf("to")] = ParamValue.Of(1f);
        });
        // ((0.5 + 0.055) / 1.055)^2.4 = 0.214041
        AssertClose(55, linear[0], 3);

        GpuTextureRef linearSlot = harness.CreateSolidSlot(linear[0], linear[0], linear[0], 255);
        byte[] back = RunEffect(harness, "fx.colorspace_conversion", linearSlot, (layout, values) =>
        {
            values[layout.IndexOf("from")] = ParamValue.Of(1f);
            values[layout.IndexOf("to")] = ParamValue.Of(0f);
        });
        AssertClose(128, back[0], 3);
    }

    private static GpuTextureRef RenderSolid(EffectGoldenTests.CpuSkiaRenderHarness harness,
        float r, float g, float b, float a)
        => RunToSlot(harness, "gen.solid", harness.SourceTexture, Width, Height, (layout, values) =>
            values[layout.IndexOf("color")] = new ParamValue(r, g, b, a));

    private static byte[] RunEffect(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        GpuTextureRef src, Action<ParamLayout, ParamValue[]> configure)
    {
        GpuTextureRef dst = RunToSlot(harness, effectId, src, Width, Height, configure);
        return harness.ReadRgba(dst);
    }

    private static GpuTextureRef RunToSlot(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        GpuTextureRef src, int width, int height, Action<ParamLayout, ParamValue[]> configure)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == effectId);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(width, height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in FixedContext, values);
        configure(layout, values);
        GpuTextureRef dst = harness.CreateTexture(width, height, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in FixedContext, harness, src, dst);
        return dst;
    }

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
