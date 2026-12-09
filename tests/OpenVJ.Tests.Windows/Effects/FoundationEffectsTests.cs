using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Behavioral tests for Stage-2 foundational effects (<c>fx.transform</c>, <c>fx.color_grade</c>,
/// <c>fx.blur</c>): identity defaults, parameter math, edge modes, aspect-preserving rotation,
/// premultiplied-alpha safety (<c>RGB <= A</c>), half-res temp rental, and fallback degradation.
/// </summary>
public sealed class FoundationEffectsTests
{
    private const int Width = 64;
    private const int Height = 64;

    [Fact]
    public void Transform_DefaultsAreIdentity()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = Create("fx.transform", harness, Width, Height);
        using (instance)
        {
            byte[] source = harness.ReadSourceRgba();
            byte[] actual = harness.Execute(instance, layout, values, new FrameContext(1, 0.1));

            AssertMaxDiff(source, actual, maxAbsDiff: 1);
        }
    }

    [Fact]
    public void Transform_TranslateScaleRotateAndEdgeModesBehaveAsSpecified()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = Create("fx.transform", harness, Width, Height);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            layout.Resolve(null, in ctx, values);

            // Shift right by half frame: left side becomes transparent in edgeMode=0 (Transparent).
            values[layout.IndexOf("translateX")] = ParamValue.Of(0.5f);
            values[layout.IndexOf("edgeMode")] = ParamValue.Of(0f);
            byte[] transparent = harness.Execute(instance, in ctx, values);
            Assert.Equal(0, Pixel(transparent, 4, Height / 2, 3)); // alpha=0 outside
            Assert.True(Pixel(transparent, Width * 3 / 4, Height / 2, 3) > 200); // center circle moved right

            // Clamp mode (edgeMode=1) repeats border color with full alpha on the left edge.
            values[layout.IndexOf("edgeMode")] = ParamValue.Of(1f);
            byte[] clamped = harness.Execute(instance, in ctx, values);
            Assert.Equal(255, Pixel(clamped, 4, Height / 2, 3));
            Assert.Equal(Pixel(clamped, 0, Height / 2, 0), Pixel(clamped, 8, Height / 2, 0));

            // Mirror mode (edgeMode=2) reflects horizontally across x=0: pixel at x=4 mirrors x=28 in source.
            values[layout.IndexOf("edgeMode")] = ParamValue.Of(2f);
            byte[] mirrored = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(clamped, mirrored);
            AssertPremulInvariant(mirrored);

            // Scale down + rotate 90° on 16:9 keeps center white circle symmetric vertically & horizontally.
            using EffectGoldenTests.CpuSkiaRenderHarness wide = new(128, 72, normalizedSource: true);
            (IEffectInstance wideInst, ParamLayout wideLayout, ParamValue[] wideVals) =
                Create("fx.transform", wide, 128, 72);
            using (wideInst)
            {
                wideLayout.Resolve(null, in ctx, wideVals);
                wideVals[wideLayout.IndexOf("scale")] = ParamValue.Of(0.5f);
                wideVals[wideLayout.IndexOf("rotate")] = ParamValue.Of(0.25f);
                wideVals[wideLayout.IndexOf("edgeMode")] = ParamValue.Of(0f);
                byte[] wideOut = wide.Execute(wideInst, in ctx, wideVals);
                Assert.Equal(0, Pixel(wideOut, 2, 2, 3, width: 128));
                Assert.Equal(255, Pixel(wideOut, 64, 36, 0, width: 128));
                AssertPremulInvariant(wideOut);
            }
        }
    }

    [Fact]
    public void ColorGrade_DefaultsAreIdentityAndControlsStayPremulSafe()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = Create("fx.color_grade", harness, Width, Height);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            byte[] source = harness.ReadSourceRgba();
            byte[] identity = harness.Execute(instance, layout, values, in ctx);
            AssertMaxDiff(source, identity, maxAbsDiff: 2);

            // Semi-transparent slot (alpha=128) tests unpremul -> grade -> repremul invariant (RGB <= A).
            GpuTextureRef semiSrc = harness.CreateSolidSlot(200, 100, 50, 128);
            GpuTextureRef semiDst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);

            string[] controls = ["brightness", "contrast", "saturation", "hue", "temperature", "gamma", "lift", "gain"];
            float[] probes = [0.25f, 1.5f, 0.0f, 0.35f, 0.8f, 1.8f, 0.2f, 1.5f];
            byte[] baseline = RunOn(instance, layout, harness, semiSrc, semiDst, in ctx, null, 0f);

            for (int i = 0; i < controls.Length; i++)
            {
                byte[] graded = RunOn(instance, layout, harness, semiSrc, semiDst, in ctx, controls[i], probes[i]);
                Assert.NotEqual(baseline, graded);
                AssertPremulInvariant(graded);
                // Alpha channel must stay untouched by color grading.
                Assert.Equal(baseline[3], graded[3]);
            }
        }
    }

    [Fact]
    public void Blur_SmoothsSharpEdgesRespectsAnisotropyQualityAndPremul()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = Create("fx.blur", harness, Width, Height);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            byte[] source = harness.ReadSourceRgba();
            byte[] blurred = harness.Execute(instance, layout, values, in ctx);
            Assert.NotEqual(source, blurred);
            AssertPremulInvariant(blurred);

            // Circle edge gradient should soften across neighboring pixels when blurred.
            layout.Resolve(null, in ctx, values);
            values[layout.IndexOf("radius")] = ParamValue.Of(16f);
            values[layout.IndexOf("quality")] = ParamValue.Of(0f); // Fast 5-tap
            byte[] fast = harness.Execute(instance, in ctx, values);

            values[layout.IndexOf("quality")] = ParamValue.Of(1f); // Smooth 9-tap
            byte[] smooth = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(fast, smooth);
            AssertPremulInvariant(fast);
            AssertPremulInvariant(smooth);

            // Anisotropy: horizontal-only blur differs from vertical-only blur on asymmetric pattern.
            values[layout.IndexOf("horizontal")] = ParamValue.Of(2f);
            values[layout.IndexOf("vertical")] = ParamValue.Of(0f);
            byte[] horizOnly = harness.Execute(instance, in ctx, values);

            values[layout.IndexOf("horizontal")] = ParamValue.Of(0f);
            values[layout.IndexOf("vertical")] = ParamValue.Of(2f);
            byte[] vertOnly = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(horizOnly, vertOnly);

            // Semi-transparent input preserves premultiplied RGB <= A.
            GpuTextureRef semiSrc = harness.CreateSolidSlot(180, 120, 60, 128);
            GpuTextureRef semiDst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
            harness.Clear(semiDst);
            instance.SetParams(values);
            instance.Process(in ctx, harness, semiSrc, semiDst);
            AssertPremulInvariant(harness.ReadRgba(semiDst));
        }
    }

    [Fact]
    public void Blur_DegradesToBlitWhenTempTextureUnavailable()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect blur = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.blur");
        using IEffectInstance instance = blur.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60, ColorMatrix.Bt709, ColorRange.Full));

        CatalogRenderContext render = new();
        instance.Process(default, render, new GpuTextureRef(2, Width, Height, TexturePixelFormat.Rgba8),
            new GpuTextureRef(3, Width, Height, TexturePixelFormat.Rgba8));

        Assert.Equal(1, render.TempRentals);
        Assert.Equal(1, render.Blits);
        Assert.Empty(render.Passes);
    }

    [Fact]
    public void Sharpen_LeavesFlatFieldAlone_AndEnhancesGradientDetail()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        FrameContext ctx = new(1, 0.1);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);

        (IEffectInstance instance, ParamLayout layout, _) = Create("fx.sharpen", harness, Width, Height);
        using (instance)
        {
            // Flat field: detail is zero everywhere, so even amount=3 must be identity (no noise pumping).
            GpuTextureRef flat = harness.CreateSolidSlot(128, 128, 128, 255);
            byte[] flatOut = RunOn(instance, layout, harness, flat, dst, in ctx, "amount", 3f);
            Assert.Equal(128, Pixel(flatOut, Width / 2, Height / 2, 0));
            Assert.Equal(128, Pixel(flatOut, Width / 2, Height / 2, 1));
            Assert.Equal(128, Pixel(flatOut, Width / 2, Height / 2, 2));

            // Checker detail: sharpening must deepen dark cells (detail enhancement) without
            // overshooting past the bounded anti-halo range (here: not below the mid-gray floor).
            GpuTextureRef checker = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
            byte[] checkerBytes = new byte[Width * Height * 4];
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    byte v = ((x / 2 + y / 2) % 2 == 0) ? (byte)100 : (byte)200;
                    int i = (y * Width + x) * 4;
                    checkerBytes[i] = v;
                    checkerBytes[i + 1] = v;
                    checkerBytes[i + 2] = v;
                    checkerBytes[i + 3] = 255;
                }
            }

            harness.UploadRgba(checker, checkerBytes, Width, Height);
            ParamValue[] values = layout.CreateBuffer();
            layout.Resolve(null, in ctx, values);
            values[layout.IndexOf("amount")] = ParamValue.Of(2f);
            values[layout.IndexOf("radius")] = ParamValue.Of(24f);
            values[layout.IndexOf("threshold")] = ParamValue.Of(0f);
            harness.Clear(dst);
            instance.SetParams(values);
            instance.Process(in ctx, harness, checker, dst);
            byte[] sharpened = harness.ReadRgba(dst);

            byte darkCell = Pixel(sharpened, 32, 32, 0); // (32/2 + 32/2) even -> 100 cell
            Assert.True(darkCell < 100, $"Expected dark cell deepened below 100, got {darkCell}.");
            Assert.True(darkCell >= 50, $"Expected anti-halo bound at 50, got {darkCell}.");
        }
    }

    [Fact]
    public void Metaballs_ZeroAmountIsIdentity_DefaultsMergeGradientIntoBlobs()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        FrameContext ctx = new(1, 0.1);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
        byte[] source = harness.ReadRgba(harness.SourceTexture);

        (IEffectInstance instance, ParamLayout layout, _) = Create("fx.metaballs", harness, Width, Height);
        using (instance)
        {
            byte[] identity = RunOn(instance, layout, harness, harness.SourceTexture, dst, in ctx, "amount", 0f);
            Assert.Equal(Pixel(source, 32, 32, 0), Pixel(identity, 32, 32, 0));
            Assert.Equal(Pixel(source, 32, 32, 1), Pixel(identity, 32, 32, 1));
            Assert.Equal(Pixel(source, 32, 32, 2), Pixel(identity, 32, 32, 2));

            byte[] goo = RunOn(instance, layout, harness, harness.SourceTexture, dst, in ctx, "amount", 1f);
            Assert.NotEqual(source, goo);
        }
    }

    private static (IEffectInstance Instance, ParamLayout Layout, ParamValue[] Values) Create(
        string id, EffectGoldenTests.CpuSkiaRenderHarness harness, int width, int height)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == id);
        IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(width, height, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        return (instance, layout, layout.CreateBuffer());
    }

    private static byte[] RunOn(IEffectInstance instance, ParamLayout layout,
        EffectGoldenTests.CpuSkiaRenderHarness harness, GpuTextureRef src, GpuTextureRef dst,
        in FrameContext ctx, string? paramId, float value)
    {
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in ctx, values);
        if (paramId is not null)
            values[layout.IndexOf(paramId)] = ParamValue.Of(value);

        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in ctx, harness, src, dst);
        return harness.ReadRgba(dst);
    }

    private static byte Pixel(byte[] rgba, int x, int y, int channel, int width = Width)
        => rgba[(y * width + x) * 4 + channel];

    private static void AssertMaxDiff(byte[] expected, byte[] actual, int maxAbsDiff)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            int diff = Math.Abs(expected[i] - actual[i]);
            Assert.True(diff <= maxAbsDiff, $"Byte {i}: expected {expected[i]}, actual {actual[i]} (diff {diff} > {maxAbsDiff}).");
        }
    }

    private static void AssertPremulInvariant(byte[] rgba)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            byte a = rgba[i + 3];
            Assert.True(rgba[i] <= a && rgba[i + 1] <= a && rgba[i + 2] <= a,
                $"Premultiplied invariant violated at pixel {i / 4}: ({rgba[i]}, {rgba[i + 1]}, {rgba[i + 2]}, {a}).");
        }
    }
}
