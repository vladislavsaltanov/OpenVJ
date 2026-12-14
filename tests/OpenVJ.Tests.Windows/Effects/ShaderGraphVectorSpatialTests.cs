using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Unity Shader Graph parity (P3) for vector math over RGB (Dot / Cross / Length) and the fake-relief
/// spatial nodes (Parallax Mapping from luma, Normal From Height as an encoded normal map).
/// </summary>
public sealed class ShaderGraphVectorSpatialTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Fact]
    public void VectorDot_ComputesDotRgb_AndUnwiredBUsesValueB()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef gray = harness.CreateSolidSlot(128, 128, 128, 255); // ~0.502 per channel
        GpuTextureRef red = harness.CreateSolidSlot(255, 0, 0, 255);

        // Unwired B: valueB (0.5, 0.5, 0.5) dot (0.502, 0.502, 0.502) = 0.753 -> ~192.
        byte[] withFallback = Run(harness, "fx.vector_dot", gray, (layout, values) =>
            values[layout.IndexOf("valueB")] = new ParamValue(0.5f, 0.5f, 0.5f, 1f));
        Assert.InRange(withFallback[CenterIndex()], 188, 196);
        Assert.InRange(withFallback[CenterIndex() + 3], 250, 255);

        // (0.502, 0.502, 0.502) dot (1, 0, 0) = 0.502 -> ~128, B texture overrides the valueB fallback.
        byte[] withTex = RunMulti(harness, "fx.vector_dot", (layout, values) =>
            values[layout.IndexOf("valueB")] = new ParamValue(0f, 0f, 1f, 1f), gray, red);
        Assert.InRange(withTex[CenterIndex()], 124, 132);
        Assert.InRange(withTex[CenterIndex() + 1], 124, 132);
        Assert.InRange(withTex[CenterIndex() + 2], 124, 132);
        Assert.InRange(withTex[CenterIndex() + 3], 250, 255);

        // Perpendicular vectors: dot(red, green) = 0.
        byte[] perpendicular = Run(harness, "fx.vector_dot", red, (layout, values) =>
            values[layout.IndexOf("valueB")] = new ParamValue(0f, 1f, 0f, 1f));
        Assert.InRange(perpendicular[CenterIndex()], 0, 3);
    }

    [Fact]
    public void VectorCross_ComputesCrossRgb_AndClipsNegativeLdrComponents()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef red = harness.CreateSolidSlot(255, 0, 0, 255);
        GpuTextureRef green = harness.CreateSolidSlot(0, 255, 0, 255);

        // cross(red, green) = (0, 0, 1) -> blue.
        byte[] blue = Run(harness, "fx.vector_cross", red, (layout, values) =>
            values[layout.IndexOf("valueB")] = new ParamValue(0f, 1f, 0f, 1f));
        Assert.InRange(blue[CenterIndex()], 0, 3);
        Assert.InRange(blue[CenterIndex() + 1], 0, 3);
        Assert.InRange(blue[CenterIndex() + 2], 250, 255);
        Assert.InRange(blue[CenterIndex() + 3], 250, 255);

        // Wired B wins over valueB: cross(red, green) still blue even when valueB points elsewhere.
        byte[] wired = RunMulti(harness, "fx.vector_cross", (layout, values) =>
            values[layout.IndexOf("valueB")] = new ParamValue(1f, 0f, 0f, 1f), red, green);
        Assert.InRange(wired[CenterIndex() + 2], 250, 255);

        // cross(green, red) = (0, 0, -1): LDR clips the negative component to black.
        byte[] clipped = Run(harness, "fx.vector_cross", green, (layout, values) =>
            values[layout.IndexOf("valueB")] = new ParamValue(1f, 0f, 0f, 1f));
        Assert.InRange(clipped[CenterIndex()], 0, 3);
        Assert.InRange(clipped[CenterIndex() + 1], 0, 3);
        Assert.InRange(clipped[CenterIndex() + 2], 0, 3);
    }

    [Fact]
    public void VectorLength_IsRgbMagnitude_ClampsLdr_AndPreservesPremulAlpha()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef threeFour = harness.CreateSolidSlot(77, 102, 0, 255); // straight ~ (0.3, 0.4, 0) -> length 0.5
        byte[] half = Run(harness, "fx.vector_length", threeFour, null);
        Assert.InRange(half[CenterIndex()], 124, 132);
        Assert.InRange(half[CenterIndex() + 1], 124, 132);
        Assert.InRange(half[CenterIndex() + 2], 124, 132);
        Assert.InRange(half[CenterIndex() + 3], 250, 255);

        GpuTextureRef white = harness.CreateSolidSlot(255, 255, 255, 255); // length sqrt(3) clips to 1
        byte[] clipped = Run(harness, "fx.vector_length", white, null);
        Assert.InRange(clipped[CenterIndex()], 250, 255);

        GpuTextureRef semi = harness.CreateSolidSlot(204, 102, 0, 128); // unpremul (0.8, 0.4, 0), alpha 0.5
        byte[] premul = Run(harness, "fx.vector_length", semi, null);
        int idx = CenterIndex();
        Assert.InRange(premul[idx + 3], 124, 132);
        Assert.True(premul[idx] <= premul[idx + 3] && premul[idx + 2] <= premul[idx + 3]);
        double expected = Math.Clamp(Math.Sqrt(0.8 * 0.8 + 0.4 * 0.4), 0, 1) * (128.0 / 255.0) * 255.0;
        Assert.InRange(premul[idx], (int)expected - 6, (int)expected + 6);
    }

    [Fact]
    public void Parallax_ZeroStrengthIsIdentity_AndBrightAreasShiftAlongDirection()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] source = harness.ReadSourceRgba();
        byte[] zero = Run(harness, "fx.parallax", harness.SourceTexture, (layout, values) =>
            values[layout.IndexOf("strength")] = ParamValue.Of(0f));
        AssertMaxDiff(source, zero, 2);

        byte[] shifted = Run(harness, "fx.parallax", harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("strength")] = ParamValue.Of(0.2f);
            values[layout.IndexOf("angle")] = ParamValue.Of(0.25f);
        });
        Assert.NotEqual(source, shifted);

        // 8px white block on black: bright pixels shift by 0.25 * frameHeight = 16px into the black half.
        byte[] block = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                byte v = (byte)(x < 8 ? 255 : 0);
                block[i] = v;
                block[i + 1] = v;
                block[i + 2] = v;
                block[i + 3] = 255;
            }
        }

        GpuTextureRef blockTex = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(blockTex, block, Width, Height);
        byte[] parallax = Run(harness, "fx.parallax", blockTex, (layout, values) =>
        {
            values[layout.IndexOf("strength")] = ParamValue.Of(0.25f);
            values[layout.IndexOf("angle")] = ParamValue.Of(0f);
        });

        int brightIdx = (32 * Width + 2) * 4;
        Assert.Equal(255, block[brightIdx]);
        Assert.InRange(parallax[brightIdx], 0, 3);
        Assert.InRange(parallax[brightIdx + 3], 250, 255);
    }

    [Fact]
    public void NormalFromHeight_FlatFrameEncodesUpNormal_AndEdgesTilt()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef flatMid = harness.CreateSolidSlot(128, 128, 128, 255);
        byte[] flat = Run(harness, "fx.normal_from_height", flatMid, null);
        int idx = CenterIndex();
        AssertClose(128, flat[idx], 3);    // n.x = 0 -> 0.5
        AssertClose(128, flat[idx + 1], 3); // n.y = 0 -> 0.5
        AssertClose(255, flat[idx + 2], 3); // n.z = 1 -> 1.0
        Assert.InRange(flat[idx + 3], 250, 255);

        // Strength 0 flattens any image to the up normal.
        byte[] source = harness.ReadSourceRgba();
        byte[] strengthZero = Run(harness, "fx.normal_from_height", harness.SourceTexture, (layout, values) =>
            values[layout.IndexOf("strength")] = ParamValue.Of(0f));
        AssertClose(128, strengthZero[idx], 3);
        AssertClose(128, strengthZero[idx + 1], 3);
        AssertClose(255, strengthZero[idx + 2], 3);

        // Black | white vertical step: the boundary tilts the normal in -X, so encoded R drops below 0.5.
        byte[] step = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                byte v = (byte)(x < Width / 2 ? 0 : 255);
                step[i] = v;
                step[i + 1] = v;
                step[i + 2] = v;
                step[i + 3] = 255;
            }
        }

        GpuTextureRef stepTex = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(stepTex, step, Width, Height);
        byte[] normal = Run(harness, "fx.normal_from_height", stepTex, null);

        byte minEdgeRed = 255;
        for (int x = Width / 2 - 4; x <= Width / 2 + 4; x++)
            minEdgeRed = Math.Min(minEdgeRed, normal[(32 * Width + x) * 4]);
        Assert.True(minEdgeRed < 80, $"Expected a left-tilted normal at the step edge, min encoded R was {minEdgeRed}.");

        int farLeft = (32 * Width + 2) * 4;
        AssertClose(128, normal[farLeft], 4);
        AssertClose(128, normal[farLeft + 1], 4);
        AssertClose(255, normal[farLeft + 2], 4);
    }

    [Fact]
    public void NormalFromHeight_SemiTransparentInput_KeepsPremulInvariant()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef semi = harness.CreateSolidSlot(102, 51, 0, 128);
        byte[] output = Run(harness, "fx.normal_from_height", semi, null);
        for (int i = 0; i < output.Length; i += 4)
        {
            byte a = output[i + 3];
            Assert.True(output[i] <= a && output[i + 1] <= a && output[i + 2] <= a,
                $"Premultiplied invariant violated at pixel {i / 4}.");
        }
    }

    private static byte[] Run(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        GpuTextureRef src, Action<ParamLayout, ParamValue[]>? configure)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == effectId);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in FixedContext, values);
        configure?.Invoke(layout, values);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in FixedContext, harness, src, dst);
        return harness.ReadRgba(dst);
    }

    private static byte[] RunMulti(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        Action<ParamLayout, ParamValue[]>? configure, params GpuTextureRef[] inputs)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == effectId);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in FixedContext, values);
        configure?.Invoke(layout, values);
        return harness.ExecuteMulti(instance, in FixedContext, values, inputs);
    }

    private static int CenterIndex() => ((Height / 2) * Width + Width / 2) * 4;

    private static void AssertClose(byte expected, byte actual, int tolerance)
        => Assert.True(Math.Abs(expected - actual) <= tolerance,
            $"Expected {expected} ± {tolerance}, actual {actual}.");

    private static void AssertMaxDiff(byte[] expected, byte[] actual, int maxAbsDiff)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            int diff = Math.Abs(expected[i] - actual[i]);
            Assert.True(diff <= maxAbsDiff, $"Byte {i}: expected {expected[i]}, actual {actual[i]} (diff {diff} > {maxAbsDiff}).");
        }
    }
}
