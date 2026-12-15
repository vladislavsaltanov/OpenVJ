using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Grain effect: Cinematic (soft two-scale monochrome film grain at 24 fps, midtone weighted) and Regular
/// (crisp per-pixel uniform white grain). Premultiplied alpha discipline and transparent-input black stay intact.
/// </summary>
public sealed class GrainTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void Grain_ZeroAmountIsIdentity(float mode)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] source = harness.ReadSourceRgba();
        byte[] output = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("mode")] = ParamValue.Of(mode);
            values[layout.IndexOf("amount")] = ParamValue.Of(0f);
        }, FixedContext);

        AssertMaxDiff(source, output, 2);
    }

    [Fact]
    public void Grain_IsDeterministicAtSameTime_AndAnimatedAcrossTicks()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        foreach (float mode in new[] { 0f, 1f })
        {
            Action<ParamLayout, ParamValue[]> configure = (layout, values) =>
            {
                values[layout.IndexOf("mode")] = ParamValue.Of(mode);
                values[layout.IndexOf("amount")] = ParamValue.Of(0.5f);
            };
            byte[] first = Run(harness, harness.SourceTexture, configure, FixedContext);
            byte[] again = Run(harness, harness.SourceTexture, configure, FixedContext);
            Assert.Equal(first, again);

            byte[] later = Run(harness, harness.SourceTexture, configure,
                new FrameContext(72, 0.6));
            Assert.NotEqual(first, later);
            Assert.NotEqual(harness.ReadSourceRgba(), first);
        }
    }

    [Fact]
    public void Grain_CinematicAndRegularProduceDifferentPatterns()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] cinematic = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("mode")] = ParamValue.Of(0f);
            values[layout.IndexOf("amount")] = ParamValue.Of(0.5f);
        }, FixedContext);
        byte[] regular = Run(harness, harness.SourceTexture, (layout, values) =>
        {
            values[layout.IndexOf("mode")] = ParamValue.Of(1f);
            values[layout.IndexOf("amount")] = ParamValue.Of(0.5f);
        }, FixedContext);

        Assert.NotEqual(cinematic, regular);
    }

    [Fact]
    public void Grain_CinematicIsMidtoneWeighted_RegularIsUniform()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef dark = harness.CreateSolidSlot(38, 38, 38, 255);   // luma ~0.15
        GpuTextureRef mid = harness.CreateSolidSlot(128, 128, 128, 255); // luma ~0.5

        double cinematicDark = MeanAbsDiff(RunSolid(harness, dark, mode: 0f, amount: 0.5f), 38);
        double cinematicMid = MeanAbsDiff(RunSolid(harness, mid, mode: 0f, amount: 0.5f), 128);
        Assert.True(cinematicMid > cinematicDark * 1.4,
            $"Cinematic grain should be stronger in midtones: mid={cinematicMid:F2}, dark={cinematicDark:F2}.");

        double regularDark = MeanAbsDiff(RunSolid(harness, dark, mode: 1f, amount: 0.5f), 38);
        double regularMid = MeanAbsDiff(RunSolid(harness, mid, mode: 1f, amount: 0.5f), 128);
        double ratio = regularMid / Math.Max(regularDark, 1e-6);
        Assert.InRange(ratio, 0.75, 1.33);
    }

    [Fact]
    public void Grain_PreservesSourceAlphaAndPremul_TransparentStaysBlack()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef transparent = harness.CreateSolidSlot(0, 0, 0, 0);
        byte[] empty = Run(harness, transparent, (layout, values) =>
        {
            values[layout.IndexOf("mode")] = ParamValue.Of(1f);
            values[layout.IndexOf("amount")] = ParamValue.Of(1f);
        }, FixedContext);
        Assert.All(empty, b => Assert.Equal(0, b));

        GpuTextureRef semi = harness.CreateSolidSlot(204, 102, 0, 128);
        foreach (float mode in new[] { 0f, 1f })
        {
            byte[] output = Run(harness, semi, (layout, values) =>
            {
                values[layout.IndexOf("mode")] = ParamValue.Of(mode);
                values[layout.IndexOf("amount")] = ParamValue.Of(1f);
            }, FixedContext);
            for (int i = 0; i < output.Length; i += 4)
            {
                Assert.InRange(output[i + 3], 127, 129);
                Assert.True(output[i] <= output[i + 3] && output[i + 1] <= output[i + 3] && output[i + 2] <= output[i + 3],
                    $"Premultiplied invariant violated at pixel {i / 4}.");
            }
        }
    }

    private static byte[] RunSolid(EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src,
        float mode, float amount)
        => Run(harness, src, (layout, values) =>
        {
            values[layout.IndexOf("mode")] = ParamValue.Of(mode);
            values[layout.IndexOf("amount")] = ParamValue.Of(amount);
        }, FixedContext);

    private static double MeanAbsDiff(byte[] rgba, byte baseline)
    {
        long total = 0;
        int count = 0;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            total += Math.Abs(rgba[i] - baseline) + Math.Abs(rgba[i + 1] - baseline) + Math.Abs(rgba[i + 2] - baseline);
            count += 3;
        }
        return (double)total / count;
    }

    private static byte[] Run(EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src,
        Action<ParamLayout, ParamValue[]> configure, in FrameContext ctx)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.grain");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in ctx, values);
        configure(layout, values);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in ctx, harness, src, dst);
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
