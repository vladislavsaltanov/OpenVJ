using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Behavioral tests for Stage-2 spatial effects (<c>fx.kaleidoscope</c>, <c>fx.pixelate</c>,
/// <c>fx.mirror_tile</c>, <c>fx.zoom_blur</c>): wedge symmetry, dry/wet mix, mosaic quantization and smooth
/// blending, all four mirror/tile symmetries, radial zoom blur, and premultiplied-alpha safety (<c>RGB <= A</c>).
/// </summary>
public sealed class SpatialEffectsTests
{
    private const int Width = 64;
    private const int Height = 64;

    [Fact]
    public void Kaleidoscope_MixZeroIsIdentityAndFullMixCreatesFourWaySymmetry()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.kaleidoscope", harness, Width, Height);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            layout.Resolve(null, in ctx, values);
            byte[] source = harness.ReadSourceRgba();

            values[layout.IndexOf("amount")] = ParamValue.Of(0f);
            byte[] dry = harness.Execute(instance, in ctx, values);
            AssertMaxDiff(source, dry, maxAbsDiff: 1);

            // 4 segments around center produces mirror symmetry across x <-> Width-x and y <-> Height-y.
            values[layout.IndexOf("segments")] = ParamValue.Of(4f);
            values[layout.IndexOf("rotation")] = ParamValue.Of(0f);
            values[layout.IndexOf("amount")] = ParamValue.Of(1f);
            byte[] wet = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(source, wet);
            AssertPremulInvariant(wet);

            // Compare symmetric interior points around center (32.0, 32.0): pixel centers (16.5, 20.5) & (47.5, 20.5).
            for (int c = 0; c < 4; c++)
            {
                int diffX = Math.Abs(Pixel(wet, 16, 20, c) - Pixel(wet, 47, 20, c));
                int diffY = Math.Abs(Pixel(wet, 16, 20, c) - Pixel(wet, 16, 43, c));
                Assert.True(diffX <= 4, $"Kaleidoscope X-symmetry failed on channel {c}: diff={diffX}");
                Assert.True(diffY <= 4, $"Kaleidoscope Y-symmetry failed on channel {c}: diff={diffY}");
            }

            // Changing rotation changes the folded pattern.
            values[layout.IndexOf("rotation")] = ParamValue.Of(0.15f);
            byte[] rotated = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(wet, rotated);
        }
    }

    [Fact]
    public void Pixelate_QuantizesCellsAndSmoothBlendsCellBoundaries()
    {
        // Use 720p-scaled cell size on a 128x72 frame: cellSize=64 -> 6.4 px cells; or 720p -> 16 px cells.
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(320, 180, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.pixelate", harness, 320, 180);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            layout.Resolve(null, in ctx, values);

            values[layout.IndexOf("cellSize")] = ParamValue.Of(64f); // 64 * (180/720) = 16 px cells
            values[layout.IndexOf("smooth")] = ParamValue.Of(0f);
            byte[] crisp = harness.Execute(instance, in ctx, values);
            AssertPremulInvariant(crisp);

            // Pixels inside the same 16x16 cell [32..47] x [32..47] must be identical.
            for (int c = 0; c < 4; c++)
                Assert.Equal(Pixel(crisp, 34, 34, c, 320), Pixel(crisp, 44, 44, c, 320));

            // Smooth mode softens transitions between adjacent cells.
            values[layout.IndexOf("smooth")] = ParamValue.Of(1f);
            byte[] smoothed = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(crisp, smoothed);
            AssertPremulInvariant(smoothed);
        }
    }

    [Fact]
    public void MirrorTile_AllFourModesProduceExpectedSymmetryAndPremulSafety()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.mirror_tile", harness, Width, Height);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            layout.Resolve(null, in ctx, values);
            values[layout.IndexOf("tiles")] = ParamValue.Of(2f);

            // Mode 0: Mirror X -> symmetric across horizontal midpoint.
            values[layout.IndexOf("mode")] = ParamValue.Of(0f);
            byte[] mirrorX = harness.Execute(instance, in ctx, values);
            AssertPremulInvariant(mirrorX);
            for (int c = 0; c < 4; c++)
                Assert.True(Math.Abs(Pixel(mirrorX, 10, 20, c) - Pixel(mirrorX, 53, 20, c)) <= 3);

            // Mode 1: Mirror Y -> symmetric across vertical midpoint.
            values[layout.IndexOf("mode")] = ParamValue.Of(1f);
            byte[] mirrorY = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(mirrorX, mirrorY);
            for (int c = 0; c < 4; c++)
                Assert.True(Math.Abs(Pixel(mirrorY, 20, 10, c) - Pixel(mirrorY, 20, 53, c)) <= 3);

            // Mode 2: Mirror Both -> symmetric across both axes.
            values[layout.IndexOf("mode")] = ParamValue.Of(2f);
            byte[] mirrorBoth = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(mirrorX, mirrorBoth);
            for (int c = 0; c < 4; c++)
            {
                Assert.True(Math.Abs(Pixel(mirrorBoth, 10, 10, c) - Pixel(mirrorBoth, 53, 10, c)) <= 3);
                Assert.True(Math.Abs(Pixel(mirrorBoth, 10, 10, c) - Pixel(mirrorBoth, 10, 53, c)) <= 3);
            }

            // Mode 3: Tile -> 2x2 repeats quadrant (x,y) identically at (x+32, y+32).
            values[layout.IndexOf("mode")] = ParamValue.Of(3f);
            byte[] tiled = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(mirrorBoth, tiled);
            for (int c = 0; c < 4; c++)
                Assert.True(Math.Abs(Pixel(tiled, 10, 10, c) - Pixel(tiled, 42, 42, c)) <= 3);
        }
    }

    [Fact]
    public void ZoomBlur_StrengthZeroIsIdentityAndPreservesPremulOnSemiTransparentInput()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height, normalizedSource: true);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.zoom_blur", harness, Width, Height);
        using (instance)
        {
            FrameContext ctx = new(1, 0.1);
            layout.Resolve(null, in ctx, values);
            byte[] source = harness.ReadSourceRgba();

            values[layout.IndexOf("strength")] = ParamValue.Of(0f);
            byte[] dry = harness.Execute(instance, in ctx, values);
            AssertMaxDiff(source, dry, maxAbsDiff: 1);

            values[layout.IndexOf("strength")] = ParamValue.Of(0.8f);
            values[layout.IndexOf("samples")] = ParamValue.Of(12f);
            byte[] blurred = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(source, blurred);
            AssertPremulInvariant(blurred);

            // Moving focal center shifts the radial smear.
            values[layout.IndexOf("centerX")] = ParamValue.Of(0.15f);
            byte[] offCenter = harness.Execute(instance, in ctx, values);
            Assert.NotEqual(blurred, offCenter);

            // Semi-transparent slot preserves premultiplied RGB <= A.
            GpuTextureRef semiSrc = harness.CreateSolidSlot(200, 100, 60, 128);
            GpuTextureRef semiDst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
            harness.Clear(semiDst);
            instance.SetParams(values);
            instance.Process(in ctx, harness, semiSrc, semiDst);
            AssertPremulInvariant(harness.ReadRgba(semiDst));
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
