using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Bloom effect: bright pixels above threshold bleed via an additive Gaussian glow, with intensity/radius
/// controls. Works in premultiplied space: opaque pixels keep alpha, transparent input stays empty, and glow
/// emitted from bright areas around a transparent background is visible (Black As Alpha chains).
/// </summary>
public sealed class BloomTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Fact]
    public void Bloom_ZeroIntensityIsIdentity()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] source = harness.ReadSourceRgba();
        byte[] output = Run(harness, harness.SourceTexture, (layout, values) =>
            values[layout.IndexOf("intensity")] = ParamValue.Of(0f));

        AssertMaxDiff(source, output, 2);
    }

    [Fact]
    public void Bloom_DarkInputBelowThresholdIsIdentity()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef dark = harness.CreateSolidSlot(80, 80, 80, 255); // ~0.31 peak
        byte[] output = Run(harness, dark, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.6f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(1f);
            values[layout.IndexOf("radius")] = ParamValue.Of(16f);
        });

        for (int i = 0; i < output.Length; i += 4)
        {
            Assert.InRange(output[i], 78, 82);
            Assert.InRange(output[i + 1], 78, 82);
            Assert.InRange(output[i + 2], 78, 82);
        }
    }

    [Fact]
    public void Bloom_BrightBlockSpillsGlowOntoOpaqueNeighbour_AndFarPixelStaysBlack()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] block = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                bool bright = x is >= 30 and <= 33 && y is >= 30 and <= 33;
                block[i] = bright ? (byte)255 : (byte)0;
                block[i + 1] = bright ? (byte)255 : (byte)0;
                block[i + 2] = bright ? (byte)255 : (byte)0;
                block[i + 3] = 255;
            }
        }

        GpuTextureRef src = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(src, block, Width, Height);
        byte[] output = Run(harness, src, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(1f);
            values[layout.IndexOf("radius")] = ParamValue.Of(48f);
        });

        int center = (31 * Width + 31) * 4;
        Assert.InRange(output[center], 250, 255);

        int neighbour = (31 * Width + 27) * 4; // 2-3 px left of the bright block
        Assert.True(output[neighbour] > 3,
            $"Expected bloom glow next to the bright block, got {output[neighbour]}.");
        Assert.Equal(255, output[neighbour + 3]);

        int far = (5 * Width + 5) * 4;
        Assert.InRange(output[far], 0, 3);
        Assert.InRange(output[far + 3], 253, 255);
    }

    [Fact]
    public void Bloom_ThinBrightLineGlowsAtLargeRadius()
    {
        // Regression: a sparse 5x5 kernel at radius 33 (~14 px tap spacing) missed a 1px bright line completely.
        const int size = 512;
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(size, size);
        byte[] image = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int i = (y * size + x) * 4;
                byte v = (byte)(x == 256 ? 255 : 0);
                image[i] = v;
                image[i + 1] = v;
                image[i + 2] = v;
                image[i + 3] = 255;
            }
        }

        GpuTextureRef src = harness.CreateTexture(size, size, TexturePixelFormat.Rgba8);
        harness.UploadRgba(src, image, size, size);
        byte[] output = RunAt(harness, src, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(1.5f);
            values[layout.IndexOf("radius")] = ParamValue.Of(33f);
        }, size);

        int linePixel = (256 * size + 256) * 4;
        Assert.InRange(output[linePixel], 180, 255); // bright line itself stays bright
        int near = (256 * size + 250) * 4; // 6 px away, between old sparse taps
        Assert.True(output[near] > 2, $"Expected halo next to a thin bright line, got {output[near]}.");
        int far = (256 * size + 150) * 4;
        Assert.InRange(output[far], 0, 1);
    }

    [Fact]
    public void Bloom_ThresholdIntensityAndRadiusChangeTheResult()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] baseOutput = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(0.8f);
            values[layout.IndexOf("radius")] = ParamValue.Of(24f);
        });
        byte[] lowThreshold = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.1f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(0.8f);
            values[layout.IndexOf("radius")] = ParamValue.Of(24f);
        });
        byte[] strong = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(1.8f);
            values[layout.IndexOf("radius")] = ParamValue.Of(24f);
        });
        byte[] wide = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(0.8f);
            values[layout.IndexOf("radius")] = ParamValue.Of(48f);
        });

        Assert.NotEqual(baseOutput, lowThreshold);
        Assert.NotEqual(baseOutput, strong);
        Assert.NotEqual(baseOutput, wide);
    }

    [Fact]
    public void Bloom_PreservesPremul_TransparentStaysBlack_AndGlowReachesTransparentBackground()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef transparent = harness.CreateSolidSlot(0, 0, 0, 0);
        byte[] empty = Run(harness, transparent, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(2f);
        });
        Assert.All(empty, b => Assert.Equal(0, b));

        GpuTextureRef semi = harness.CreateSolidSlot(204, 102, 0, 128);
        byte[] output = Run(harness, semi, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.2f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(1.5f);
            values[layout.IndexOf("radius")] = ParamValue.Of(16f);
        });
        for (int i = 0; i < output.Length; i += 4)
        {
            Assert.True(output[i] <= output[i + 3] && output[i + 1] <= output[i + 3] && output[i + 2] <= output[i + 3],
                $"Premultiplied invariant violated at pixel {i / 4}: ({output[i]},{output[i + 1]},{output[i + 2]},{output[i + 3]}).");
        }

        // Black As Alpha output: transparent black background with an opaque bright block. Bloom must emit its
        // glow onto the transparent neighbours (nonzero RGB and alpha) instead of early-returning alpha 0.
        byte[] masked = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                bool bright = x is >= 30 and <= 33 && y is >= 30 and <= 33;
                masked[i] = bright ? (byte)255 : (byte)0;
                masked[i + 1] = bright ? (byte)255 : (byte)0;
                masked[i + 2] = bright ? (byte)255 : (byte)0;
                masked[i + 3] = bright ? (byte)255 : (byte)0;
            }
        }

        GpuTextureRef transparentBg = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(transparentBg, masked, Width, Height);
        byte[] composed = Run(harness, transparentBg, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("intensity")] = ParamValue.Of(1.5f);
            values[layout.IndexOf("radius")] = ParamValue.Of(48f);
        });

        int near = (31 * Width + 27) * 4;
        Assert.True(composed[near] > 3, $"Expected glow on transparent neighbour, got RGB {composed[near]}.");
        Assert.True(composed[near + 3] > 3, $"Expected glow alpha on transparent neighbour, got {composed[near + 3]}.");
        Assert.True(composed[near] <= composed[near + 3]);

        int far = (5 * Width + 5) * 4;
        Assert.InRange(composed[far], 0, 1);
        Assert.InRange(composed[far + 3], 0, 1);
    }

    private static byte[] Run(EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src,
        Action<ParamLayout, ParamValue[]> configure)
        => RunAt(harness, src, configure, Width);

    private static byte[] RunAt(EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src,
        Action<ParamLayout, ParamValue[]> configure, int size)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.bloom");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(size, size, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in FixedContext, values);
        configure(layout, values);
        GpuTextureRef dst = harness.CreateTexture(size, size, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in FixedContext, harness, src, dst);
        return harness.ReadRgba(dst);
    }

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
