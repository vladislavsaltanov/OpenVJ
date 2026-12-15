using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Glitch Invert Sort: timed glitch bursts (interval/gap/speed), full/partial inversion, brightness-ranged
/// step glitch, and directional pixel sort that shifts glitched bands along the selected direction.
/// </summary>
public sealed class GlitchInvertSortTests
{
    private const int Width = 64;
    private const int Height = 64;

    [Fact]
    public void FullMode_InvertsWholeFrame_AndGapPausesIt()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef src = harness.CreateSolidSlot(64, 100, 180, 255);

        byte[] paused = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 1f, sort: 0f, gap: 0.5f, interval: 1f);
        }, timeSeconds: 0.25);
        AssertRgbNear(paused, 0, 0, 64, 100, 180);

        byte[] active = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 1f, sort: 0f, gap: 0.5f, interval: 1f);
        }, timeSeconds: 0.75);
        AssertRgbNear(active, 0, 0, 191, 155, 75);
    }

    [Fact]
    public void PartialMode_GlitchesOnlyPartOfFrame_AndFrequencySpeedChangePattern()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef src = harness.CreateSolidSlot(60, 100, 180, 255);

        byte[] partial = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 0f, invert: 1f, sort: 0f, gap: 0.25f, interval: 1f,
                frequency: 8f, speed: 1f);
        }, timeSeconds: 0.5);
        int originalRows = 0;
        int invertedRows = 0;
        for (int y = 0; y < Height; y++)
        {
            int i = y * Width * 4;
            if (Near(partial[i], 60) && Near(partial[i + 1], 100) && Near(partial[i + 2], 180))
                originalRows++;
            else if (Near(partial[i], 195) && Near(partial[i + 1], 155) && Near(partial[i + 2], 75))
                invertedRows++;
            else
                Assert.Fail($"Unexpected partial-mode pixel at row {y}: ({partial[i]},{partial[i + 1]},{partial[i + 2]}).");
        }

        Assert.True(originalRows > 0 && invertedRows > 0,
            $"Expected both untouched and inverted bands; originalRows={originalRows}, invertedRows={invertedRows}.");

        byte[] differentFrequency = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 0f, invert: 1f, sort: 0f, gap: 0.25f, interval: 1f,
                frequency: 16f, speed: 1f);
        }, timeSeconds: 0.5);
        Assert.NotEqual(partial, differentFrequency);

        byte[] later = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 0f, invert: 1f, sort: 0f, gap: 0.25f, interval: 1f,
                frequency: 8f, speed: 1f);
        }, timeSeconds: 0.6);
        Assert.NotEqual(partial, later);
    }

    [Fact]
    public void StepMode_GlitchesOnlyPixelsWithinBrightnessRange()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] image = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            byte value = y < 21 ? (byte)30 : y < 43 ? (byte)100 : (byte)220;
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * 4;
                image[i] = value;
                image[i + 1] = value;
                image[i + 2] = value;
                image[i + 3] = 255;
            }
        }
        GpuTextureRef src = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(src, image, Width, Height);

        byte[] stepped = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 2f, invert: 1f, sort: 0f, gap: 0.25f, interval: 1f,
                stepMin: 0.25f, stepMax: 0.55f);
        }, timeSeconds: 0.5);

        AssertRgbNear(stepped, 32, 10, 30, 30, 30);
        AssertRgbNear(stepped, 32, 32, 155, 155, 155);
        AssertRgbNear(stepped, 32, 54, 220, 220, 220);
    }

    [Fact]
    public void PixelSort_ShiftsGlitchedContentAlongSelectedDirection()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] ramp = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                byte value = (byte)Math.Round(x * 255.0 / (Width - 1));
                int i = (y * Width + x) * 4;
                ramp[i] = ramp[i + 1] = ramp[i + 2] = value;
                ramp[i + 3] = 255;
            }
        }
        GpuTextureRef src = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.UploadRgba(src, ramp, Width, Height);

        byte[] right = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 0f, sort: 1f, gap: 0.25f, interval: 1f,
                speed: 0f, frequency: 1f, direction: 0f);
        }, timeSeconds: 0.5);
        byte[] left = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 0f, sort: 1f, gap: 0.25f, interval: 1f,
                speed: 0f, frequency: 1f, direction: 0.5f);
        }, timeSeconds: 0.5);
        byte[] none = Run(harness, src, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 0f, sort: 0f, gap: 0.25f, interval: 1f,
                speed: 0f, frequency: 1f, direction: 0f);
        }, timeSeconds: 0.5);

        Assert.Equal(ramp, none);
        double sourceMean = MeanCenterLuma(ramp);
        double rightMean = MeanCenterLuma(right);
        double leftMean = MeanCenterLuma(left);
        Assert.True(rightMean < sourceMean - 2.0,
            $"Direction 0 (right) must shift glitched content right (sample darker left content): source={sourceMean:F2}, right={rightMean:F2}.");
        Assert.True(leftMean > sourceMean + 2.0,
            $"Direction 0.5 (left) must shift glitched content left (sample brighter right content): source={sourceMean:F2}, left={leftMean:F2}.");
    }

    [Fact]
    public void PreservesAlphaAndPremul_TransparentStaysEmpty()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef transparent = harness.CreateSolidSlot(0, 0, 0, 0);
        byte[] empty = Run(harness, transparent, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 1f, sort: 1f, gap: 0.25f, interval: 1f);
        }, timeSeconds: 0.5);
        Assert.All(empty, b => Assert.Equal(0, b));

        GpuTextureRef semi = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        byte[] premul = new byte[Width * Height * 4];
        for (int i = 0; i < premul.Length; i += 4)
        {
            premul[i] = 128;
            premul[i + 1] = 64;
            premul[i + 2] = 32;
            premul[i + 3] = 128;
        }
        harness.UploadRgba(semi, premul, Width, Height);
        byte[] inverted = Run(harness, semi, (layout, values) =>
        {
            Configure(layout, values, mode: 1f, invert: 1f, sort: 0f, gap: 0.25f, interval: 1f);
        }, timeSeconds: 0.5);
        for (int i = 0; i < inverted.Length; i += 4)
        {
            Assert.InRange(inverted[i + 3], 127, 129);
            Assert.True(inverted[i] <= inverted[i + 3] && inverted[i + 1] <= inverted[i + 3] && inverted[i + 2] <= inverted[i + 3],
                $"Premultiplied invariant violated at pixel {i / 4}.");
        }
    }

    private static byte[] Run(EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src,
        Action<ParamLayout, ParamValue[]> configure, double timeSeconds)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.glitch_invert_sort");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new((int)Math.Round(timeSeconds * 60), timeSeconds);
        layout.Resolve(null, in ctx, values);
        configure(layout, values);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in ctx, harness, src, dst);
        return harness.ReadRgba(dst);
    }

    private static void Configure(ParamLayout layout, ParamValue[] values,
        float mode, float invert, float sort, float gap, float interval,
        float speed = 1f, float frequency = 8f, float stepMin = 0f, float stepMax = 0.5f, float direction = 0f)
    {
        values[layout.IndexOf("mode")] = ParamValue.Of(mode);
        values[layout.IndexOf("interval")] = ParamValue.Of(interval);
        values[layout.IndexOf("gap")] = ParamValue.Of(gap);
        values[layout.IndexOf("speed")] = ParamValue.Of(speed);
        values[layout.IndexOf("frequency")] = ParamValue.Of(frequency);
        values[layout.IndexOf("invert")] = ParamValue.Of(invert);
        values[layout.IndexOf("stepMin")] = ParamValue.Of(stepMin);
        values[layout.IndexOf("stepMax")] = ParamValue.Of(stepMax);
        values[layout.IndexOf("direction")] = ParamValue.Of(direction);
        values[layout.IndexOf("sort")] = ParamValue.Of(sort);
    }

    private static void AssertRgbNear(byte[] rgba, int x, int y, int r, int g, int b)
    {
        int i = (y * Width + x) * 4;
        Assert.True(Near(rgba[i], r) && Near(rgba[i + 1], g) && Near(rgba[i + 2], b),
            $"Pixel ({x},{y}) expected ({r},{g},{b}) got ({rgba[i]},{rgba[i + 1]},{rgba[i + 2]}).");
        Assert.InRange(rgba[i + 3], 254, 255);
    }

    private static bool Near(byte actual, int expected) => Math.Abs(actual - expected) <= 2;

    private static double MeanCenterLuma(byte[] rgba)
    {
        double sum = 0;
        int count = 0;
        for (int y = 16; y < Height - 16; y++)
        {
            for (int x = 16; x < Width - 16; x++)
            {
                int i = (y * Width + x) * 4;
                sum += 0.299 * rgba[i] + 0.587 * rgba[i + 1] + 0.114 * rgba[i + 2];
                count++;
            }
        }
        return sum / count;
    }
}
