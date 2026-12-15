using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Black As Alpha: common Rec.601 luma below the threshold turns a pixel transparent; bright pixels keep
/// their colour and source alpha, with an optional soft band above the threshold.
/// </summary>
public sealed class BlackAsAlphaTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Fact]
    public void DarkBelowThresholdBecomesTransparent_BrightKeepsColour()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef dark = harness.CreateSolidSlot(20, 20, 20, 255); // luma ~0.08
        GpuTextureRef bright = harness.CreateSolidSlot(200, 100, 50, 255); // luma ~0.49

        byte[] darkOut = Run(harness, dark, null);
        Assert.InRange(darkOut[CenterIndex() + 3], 0, 2);
        Assert.InRange(darkOut[CenterIndex()], 0, 2);

        byte[] brightOut = Run(harness, bright, null);
        Assert.InRange(brightOut[CenterIndex()], 198, 202);
        Assert.InRange(brightOut[CenterIndex() + 1], 98, 102);
        Assert.InRange(brightOut[CenterIndex() + 2], 48, 52);
        Assert.InRange(brightOut[CenterIndex() + 3], 253, 255);
    }

    [Fact]
    public void UsesCommonLuma_NotPerChannelBrightness()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef red = harness.CreateSolidSlot(255, 0, 0, 255);   // luma 0.299
        GpuTextureRef green = harness.CreateSolidSlot(0, 255, 0, 255); // luma 0.587
        GpuTextureRef blue = harness.CreateSolidSlot(0, 0, 255, 255);  // luma 0.114

        byte[] redOut = Run(harness, red, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.4f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0.02f);
        });
        byte[] greenOut = Run(harness, green, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.4f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0.02f);
        });
        byte[] blueOut = Run(harness, blue, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.4f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0.02f);
        });

        Assert.InRange(redOut[CenterIndex() + 3], 0, 2);
        Assert.InRange(blueOut[CenterIndex() + 3], 0, 2);
        Assert.InRange(greenOut[CenterIndex() + 3], 253, 255);
    }

    [Fact]
    public void SoftnessRampsAboveThreshold_ZeroIsHardCutoff()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef midGray = harness.CreateSolidSlot(128, 128, 128, 255); // luma ~0.502

        byte[] ramped = Run(harness, midGray, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.45f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0.2f);
        });
        byte alpha = ramped[CenterIndex() + 3];
        Assert.InRange(alpha, 20, 70); // smoothstep((0.502 - 0.45) / 0.2) ~= 0.26 * 255 ~= 40
        byte red = ramped[CenterIndex()];
        Assert.True(red <= alpha, $"Premultiplied invariant violated: rgb={red} > alpha={alpha}.");

        byte[] hard = Run(harness, midGray, (layout, values) =>
        {
            values[layout.IndexOf("threshold")] = ParamValue.Of(0.6f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0f);
        });
        Assert.InRange(hard[CenterIndex() + 3], 0, 2);
    }

    [Fact]
    public void PreservesSourceAlphaAndPremultipliedColour()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef semiBright = harness.CreateSolidSlot(204, 102, 0, 128); // straight (0.8, 0.4, 0), luma 0.47
        byte[] kept = Run(harness, semiBright, null);
        Assert.InRange(kept[CenterIndex()], 100, 104);
        Assert.InRange(kept[CenterIndex() + 1], 49, 53);
        Assert.InRange(kept[CenterIndex() + 2], 0, 2);
        Assert.InRange(kept[CenterIndex() + 3], 126, 130);

        GpuTextureRef semiDark = harness.CreateSolidSlot(0, 0, 0, 128);
        byte[] dropped = Run(harness, semiDark, null);
        Assert.InRange(dropped[CenterIndex() + 3], 0, 2);
    }

    private static byte[] Run(EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src,
        Action<ParamLayout, ParamValue[]>? configure)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.black_as_alpha");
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

    private static int CenterIndex() => ((Height / 2) * Width + Width / 2) * 4;
}
