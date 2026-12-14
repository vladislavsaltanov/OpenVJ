using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Effects.Catalog;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Behavioral and boundary tests for Phase 1 Track 2 effects and procedural generators:
/// uses <c>gen.solid</c>, <c>gen.checker</c>, and <c>gen.grid</c> as deterministic inputs under fixed
/// <see cref="FrameContext"/>, verifying identity boundaries, premultiplied alpha (<c>R,G,B <= A</c>),
/// Porter-Duff edges, chroma spill suppression, and CRT barrel boundaries.
/// </summary>
public sealed class Track2EffectsTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    [Fact]
    public void GenSolid_ProducesConstantPremultipliedFill()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("gen.solid", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("color")] = new ParamValue(0.4f, 0.8f, 0.2f, 0.5f);
            byte[] rgba = harness.Execute(instance, in FixedContext, values);

            AssertPremulInvariant(rgba);
            // Expected premul RGBA: round(0.4*0.5*255)=51, round(0.8*0.5*255)=102, round(0.2*0.5*255)=26, round(0.5*255)=128
            for (int i = 0; i < rgba.Length; i += 4)
            {
                AssertClose(51, rgba[i], 2);
                AssertClose(102, rgba[i + 1], 2);
                AssertClose(26, rgba[i + 2], 2);
                AssertClose(128, rgba[i + 3], 2);
            }
        }
    }

    [Fact]
    public void GenChecker_PreservesSquareAspectAndPremulOnPartialAlpha()
    {
        const int wideW = 128;
        const int wideH = 64;
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(wideW, wideH);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("gen.checker", harness, wideW, wideH);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("cells")] = ParamValue.Of(4f);
            values[layout.IndexOf("colorA")] = new ParamValue(1f, 0.8f, 0.4f, 0.5f);
            values[layout.IndexOf("colorB")] = new ParamValue(0.1f, 0.2f, 0.3f, 0.5f);
            byte[] rgba = harness.Execute(instance, in FixedContext, values);

            AssertPremulInvariant(rgba);
            // With 4 cells vertically across 64px, each square is 16x16px around center (64, 32).
            byte cell00 = Pixel(rgba, 72, 24, 0, wideW);
            byte cell10 = Pixel(rgba, 88, 24, 0, wideW);
            byte cell01 = Pixel(rgba, 72, 40, 0, wideW);
            Assert.NotEqual(cell00, cell10);
            Assert.Equal(cell10, cell01);
        }
    }

    [Fact]
    public void GenGrid_ZeroSoftnessHandlesSmoothstepSafelyAndKeepsPremul()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("gen.grid", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("cells")] = ParamValue.Of(4f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0f);
            values[layout.IndexOf("lineColor")] = new ParamValue(0.9f, 0.9f, 0.2f, 0.5f);
            values[layout.IndexOf("bgColor")] = new ParamValue(0.1f, 0.1f, 0.2f, 0.5f);
            byte[] rgba = harness.Execute(instance, in FixedContext, values);

            AssertPremulInvariant(rgba);
            // Grid line passes through center (32, 32), while cell interior sits around (40, 40).
            byte onLine = Pixel(rgba, 32, 32, 0);
            byte inCell = Pixel(rgba, 40, 40, 0);
            Assert.True(onLine > inCell, $"Expected bright grid line at (32,32) ({onLine}) > cell ({inCell}).");
        }
    }

    [Fact]
    public void NoiseDisplace_ZeroAmountIsIdentityAndDisplacesCheckerSafely()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef checker = RenderToSlot(harness, "gen.checker", Width, Height, (l, v) =>
        {
            v[l.IndexOf("cells")] = ParamValue.Of(6f);
            v[l.IndexOf("colorA")] = new ParamValue(0.9f, 0.9f, 0.9f, 0.5f);
            v[l.IndexOf("colorB")] = new ParamValue(0.1f, 0.2f, 0.3f, 0.5f);
        });

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.noise_displace", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] expected = harness.ReadRgba(checker);

            values[layout.IndexOf("amount")] = ParamValue.Of(0f);
            byte[] dry = ExecuteOnSlot(harness, instance, checker, values);
            AssertMaxDiff(expected, dry, 2);

            values[layout.IndexOf("amount")] = ParamValue.Of(0.15f);
            byte[] wet = ExecuteOnSlot(harness, instance, checker, values);
            Assert.NotEqual(expected, wet);
            AssertPremulInvariant(wet);
        }
    }

    [Fact]
    public void EdgeDetect_FindsCheckerEdgesAndKeepsPorterDuffPremulInvariant()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef solid = RenderSolidColor(harness, 0.3f, 0.6f, 0.8f, 0.5f);
        GpuTextureRef checker = RenderToSlot(harness, "gen.checker", Width, Height, (l, v) =>
        {
            v[l.IndexOf("cells")] = ParamValue.Of(4f);
            v[l.IndexOf("colorA")] = new ParamValue(1f, 1f, 1f, 1f);
            v[l.IndexOf("colorB")] = new ParamValue(0f, 0f, 0f, 1f);
        });

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.edge_detect", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("overlay")] = ParamValue.Of(0f);
            byte[] solidEdges = ExecuteOnSlot(harness, instance, solid, values);
            Assert.All(solidEdges, b => Assert.True(b <= 1));

            byte[] checkerEdges = ExecuteOnSlot(harness, instance, checker, values);
            AssertPremulInvariant(checkerEdges);
            // Edge passes through (32, 24); cell center (40, 24) has zero gradient.
            Assert.True(Pixel(checkerEdges, 32, 24, 3) > 100);
            Assert.True(Pixel(checkerEdges, 40, 24, 3) <= 2);

            values[layout.IndexOf("overlay")] = ParamValue.Of(1f);
            values[layout.IndexOf("edgeColor")] = new ParamValue(1f, 0.4f, 0.2f, 0.5f);
            byte[] semiComposite = ExecuteOnSlot(harness, instance, solid, values);
            AssertPremulInvariant(semiComposite);
            Assert.True(Pixel(semiComposite, 16, 16, 3) > 0);
        }
    }

    [Fact]
    public void InvertThreshold_UnpremultipliesCleanlyAndPreservesTransparentPixels()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef solidSemi = RenderSolidColor(harness, 0.2f, 0.8f, 0.4f, 0.5f);
        GpuTextureRef clearSlot = harness.CreateSolidSlot(0, 0, 0, 0);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.invert_threshold", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] input = harness.ReadRgba(solidSemi);

            values[layout.IndexOf("invert")] = ParamValue.Of(0f);
            values[layout.IndexOf("thresholdMix")] = ParamValue.Of(0f);
            byte[] dry = ExecuteOnSlot(harness, instance, solidSemi, values);
            AssertMaxDiff(input, dry, 2);

            values[layout.IndexOf("invert")] = ParamValue.Of(1f);
            byte[] inverted = ExecuteOnSlot(harness, instance, solidSemi, values);
            AssertPremulInvariant(inverted);
            // Straight (0.2, 0.8, 0.4) inverted -> (0.8, 0.2, 0.6) premultiplied by 0.5 => (102, 26, 77, 128).
            AssertClose(102, Pixel(inverted, 16, 16, 0), 3);
            AssertClose(26, Pixel(inverted, 16, 16, 1), 3);
            AssertClose(77, Pixel(inverted, 16, 16, 2), 3);
            AssertClose(128, Pixel(inverted, 16, 16, 3), 2);

            byte[] clearOut = ExecuteOnSlot(harness, instance, clearSlot, values);
            Assert.All(clearOut, b => Assert.Equal(0, b));
        }
    }

    [Fact]
    public void InvertThreshold_CatalogDefaults_InvertSolidRed()
    {
        // Regression: a palette-dropped node carries no overrides, so declared defaults must invert on their own.
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef red = harness.CreateSolidSlot(255, 0, 0, 255);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.invert_threshold", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] inverted = ExecuteOnSlot(harness, instance, red, values);

            AssertClose(0, Pixel(inverted, 32, 32, 0), 3);
            AssertClose(255, Pixel(inverted, 32, 32, 1), 3);
            AssertClose(255, Pixel(inverted, 32, 32, 2), 3);
            AssertClose(255, Pixel(inverted, 32, 32, 3), 3);
        }
    }

    [Fact]
    public void InvertThreshold_ThroughSchedulerWithEmptyNodeParams_InvertsSolidRed()
    {
        // Regression: palette drop leaves EmptyParams; the scheduler must still apply declared defaults.
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        EffectRegistry registry = new();
        foreach (IEffect fx in StylizeEffects.CreateAll(harness))
            registry.Register(fx);
        SceneCompiler compiler = new(registry, harness);
        using GraphScheduler scheduler = new(compiler);

        scheduler.Apply(SceneGraph.Create(
            [
                new SceneNode("s", NodeKind.Source, "src.cam", true, SceneNode.EmptyParams),
                new SceneNode("inv", NodeKind.Effect, "fx.invert_threshold", true, SceneNode.EmptyParams),
                new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("s", "inv", 0), new SceneEdge("inv", "out", 0)]));

        SolidSourceProvider sources = new() { Texture = harness.CreateSolidSlot(255, 0, 0, 255) };
        GpuTextureRef output = scheduler.Execute(new FrameContext(0, 0.0), harness, sources, Width, Height);
        byte[] pixels = harness.ReadRgba(output);

        AssertClose(0, Pixel(pixels, 32, 32, 0), 3);
        AssertClose(255, Pixel(pixels, 32, 32, 1), 3);
        AssertClose(255, Pixel(pixels, 32, 32, 2), 3);
        AssertClose(255, Pixel(pixels, 32, 32, 3), 3);
    }

    [Fact]
    public void Invert_FlipsEveryChannelAtDefaults_AndIsIdentityAtZero()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef red = harness.CreateSolidSlot(255, 0, 0, 255);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.invert", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] flipped = ExecuteOnSlot(harness, instance, red, values);
            AssertClose(0, Pixel(flipped, 32, 32, 0), 3);
            AssertClose(255, Pixel(flipped, 32, 32, 1), 3);
            AssertClose(255, Pixel(flipped, 32, 32, 2), 3);
            AssertClose(255, Pixel(flipped, 32, 32, 3), 3);

            values[layout.IndexOf("invert")] = ParamValue.Of(0f);
            byte[] plain = ExecuteOnSlot(harness, instance, red, values);
            AssertClose(255, Pixel(plain, 32, 32, 0), 3);
            AssertClose(0, Pixel(plain, 32, 32, 1), 3);
            AssertClose(0, Pixel(plain, 32, 32, 2), 3);

            // Semi-transparent straight-stored source (what a merge-opacity upstream hands over live).
            // invertAlpha off: flipped color is re-premultiplied by the same alpha (strict premul,
            // no bright edge outline when composited over black).
            values[layout.IndexOf("invert")] = ParamValue.Of(1f);
            values[layout.IndexOf("invertAlpha")] = ParamValue.Of(0f);
            GpuTextureRef semiRed = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
            byte[] semiBytes = new byte[Width * Height * 4];
            for (int i = 0; i < semiBytes.Length; i += 4)
            {
                semiBytes[i] = 255;
                semiBytes[i + 3] = 128;
            }

            harness.UploadRgba(semiRed, semiBytes, Width, Height);
            byte[] semiPremul = ExecuteOnSlot(harness, instance, semiRed, values);
            AssertClose(0, Pixel(semiPremul, 32, 32, 0), 3);
            AssertClose(128, Pixel(semiPremul, 32, 32, 1), 3);
            AssertClose(128, Pixel(semiPremul, 32, 32, 2), 3);
            AssertClose(128, Pixel(semiPremul, 32, 32, 3), 3);

            // invertAlpha on: flipped straight color written unmultiplied and result made opaque
            // (full range on semi-transparent pixels, no premul edge outline).
            values[layout.IndexOf("invertAlpha")] = ParamValue.Of(1f);
            byte[] semiFlipped = ExecuteOnSlot(harness, instance, semiRed, values);
            AssertClose(0, Pixel(semiFlipped, 32, 32, 0), 3);
            AssertClose(255, Pixel(semiFlipped, 32, 32, 1), 3);
            AssertClose(255, Pixel(semiFlipped, 32, 32, 2), 3);
            AssertClose(255, Pixel(semiFlipped, 32, 32, 3), 3);

            // Transparent black (a=0) is the usual generator background: invertAlpha makes it opaque white.
            GpuTextureRef clearBlack = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);
            harness.Clear(clearBlack);
            byte[] clearFlipped = ExecuteOnSlot(harness, instance, clearBlack, values);
            AssertClose(255, Pixel(clearFlipped, 32, 32, 0), 3);
            AssertClose(255, Pixel(clearFlipped, 32, 32, 1), 3);
            AssertClose(255, Pixel(clearFlipped, 32, 32, 2), 3);
            AssertClose(255, Pixel(clearFlipped, 32, 32, 3), 3);
        }
    }

    [Fact]
    public void HissGlitch_ZeroAmountIsIdentity_MaxAmountDistortsGradient()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] source = harness.ReadRgba(harness.SourceTexture);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.hiss_glitch", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("amount")] = ParamValue.Of(0f);
            values[layout.IndexOf("tear")] = ParamValue.Of(0f);
            values[layout.IndexOf("feedback")] = ParamValue.Of(0f);
            byte[] identity = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            AssertMaxDiff(source, identity, 2);

            values[layout.IndexOf("amount")] = ParamValue.Of(1f);
            values[layout.IndexOf("tear")] = ParamValue.Of(1f);
            byte[] distorted = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            Assert.NotEqual(source, distorted);
        }
    }

    [Fact]
    public void TrembleGlitch_ZeroAmountIsIdentity_MaxAmountTremblesGradient()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] source = harness.ReadRgba(harness.SourceTexture);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.tremble_glitch", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("amount")] = ParamValue.Of(0f);
            values[layout.IndexOf("tear")] = ParamValue.Of(0f);
            values[layout.IndexOf("feedback")] = ParamValue.Of(0f);
            byte[] identity = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            AssertMaxDiff(source, identity, 2);

            values[layout.IndexOf("amount")] = ParamValue.Of(1f);
            values[layout.IndexOf("tear")] = ParamValue.Of(1f);
            byte[] trembled = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            Assert.NotEqual(source, trembled);
        }
    }

    [Fact]
    public void HedronEffect_RefractsCenter_PassesCornersThrough()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        byte[] source = harness.ReadRgba(harness.SourceTexture);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.hedron", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] output = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);

            Assert.NotEqual(
                [Pixel(source, 32, 32, 0), Pixel(source, 32, 32, 1), Pixel(source, 32, 32, 2)],
                [Pixel(output, 32, 32, 0), Pixel(output, 32, 32, 1), Pixel(output, 32, 32, 2)]);
            AssertClose(Pixel(source, 2, 2, 0), Pixel(output, 2, 2, 0), 2);
            AssertClose(Pixel(source, 2, 2, 1), Pixel(output, 2, 2, 1), 2);
            AssertClose(Pixel(source, 2, 2, 2), Pixel(output, 2, 2, 2), 2);
        }
    }

    [Fact]
    public void HedronGenerator_WithoutInput_CenterOpaque_CornerTransparent()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef transparent = harness.CreateSolidSlot(0, 0, 0, 0);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("gen.hedron", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] output = ExecuteOnSlot(harness, instance, transparent, values);

            AssertClose(255, Pixel(output, 32, 32, 3), 3);
            AssertClose(0, Pixel(output, 2, 2, 3), 3);
        }
    }

    [Fact]
    public void HedronGenerator_WithConnectedInput_ShowsInputBehindObject()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef background = harness.CreateSolidSlot(20, 40, 80, 255);
        byte[] backgroundPixels = harness.ReadRgba(background);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("gen.hedron", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] output = ExecuteOnSlot(harness, instance, background, values);

            AssertPremulInvariant(output);
            // Outside the object disc the wired background stays untouched; the disc stays the opaque object.
            AssertClose(20, Pixel(output, 2, 2, 0), 2);
            AssertClose(40, Pixel(output, 2, 2, 1), 2);
            AssertClose(80, Pixel(output, 2, 2, 2), 2);
            AssertClose(255, Pixel(output, 2, 2, 3), 2);
            AssertClose(255, Pixel(output, 32, 32, 3), 3);
            Assert.NotEqual(
                [Pixel(backgroundPixels, 32, 32, 0), Pixel(backgroundPixels, 32, 32, 1), Pixel(backgroundPixels, 32, 32, 2)],
                [Pixel(output, 32, 32, 0), Pixel(output, 32, 32, 1), Pixel(output, 32, 32, 2)]);
        }
    }

    [Fact]
    public void ContourGlitch_BinarizesGradientIntoBlackAndWhite()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.contour_glitch", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] output = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);

            byte min = 255;
            byte max = 0;
            for (int i = 0; i < output.Length; i += 4)
            {
                min = Math.Min(min, output[i]);
                max = Math.Max(max, output[i]);
            }

            Assert.True(min < 40, $"Expected near-black contour gaps, min byte was {min}.");
            Assert.True(max > 200, $"Expected bright contour lines, max byte was {max}.");
        }
    }

    [Fact]
    public void ReplaceColor_BlackToWhiteWorksAtDefaults_PreserveLumaKeepsBlackBlack()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef black = harness.CreateSolidSlot(0, 0, 0, 255);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.replace_color", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("fromColor")] = new ParamValue(0f, 0f, 0f, 1f);
            values[layout.IndexOf("toColor")] = new ParamValue(1f, 1f, 1f, 1f);

            byte[] replaced = ExecuteOnSlot(harness, instance, black, values);
            AssertClose(255, Pixel(replaced, 32, 32, 0), 3);
            AssertClose(255, Pixel(replaced, 32, 32, 1), 3);
            AssertClose(255, Pixel(replaced, 32, 32, 2), 3);

            values[layout.IndexOf("preserveLuma")] = ParamValue.Of(1f);
            byte[] lumaKept = ExecuteOnSlot(harness, instance, black, values);
            AssertClose(0, Pixel(lumaKept, 32, 32, 0), 3);
            AssertClose(0, Pixel(lumaKept, 32, 32, 1), 3);
            AssertClose(0, Pixel(lumaKept, 32, 32, 2), 3);
        }
    }

    [Fact]
    public void ChromaKey_KeysTargetDespillsFringeAndDisablesSpillWhenInverted()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef green = RenderSolidColor(harness, 0f, 1f, 0f, 1f);
        GpuTextureRef blueSemi = RenderSolidColor(harness, 0.1f, 0.2f, 0.9f, 0.5f);
        // Yellow-green (~0.20 hue): outside tight key tolerance (0.02+0.01) so alpha stays 255, inside spill band.
        GpuTextureRef fringe = RenderSolidColor(harness, 0.75f, 0.85f, 0.35f, 1f);
        GpuTextureRef clearSlot = harness.CreateSolidSlot(0, 0, 0, 0);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.chroma_key", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("keyHue")] = ParamValue.Of(0.333f);
            values[layout.IndexOf("spill")] = ParamValue.Of(0f);

            byte[] keyedGreen = ExecuteOnSlot(harness, instance, green, values);
            Assert.True(Pixel(keyedGreen, 16, 16, 3) <= 2);

            byte[] keptBlue = ExecuteOnSlot(harness, instance, blueSemi, values);
            AssertPremulInvariant(keptBlue);
            AssertClose(128, Pixel(keptBlue, 16, 16, 3), 2);

            byte[] clearOut = ExecuteOnSlot(harness, instance, clearSlot, values);
            Assert.All(clearOut, b => Assert.Equal(0, b));

            // Spill suppression lowers green excess on greenish fringe pixels.
            values[layout.IndexOf("tolerance")] = ParamValue.Of(0.02f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0.01f);
            values[layout.IndexOf("spill")] = ParamValue.Of(0f);
            byte[] noSpill = ExecuteOnSlot(harness, instance, fringe, values);
            values[layout.IndexOf("spill")] = ParamValue.Of(1f);
            byte[] withSpill = ExecuteOnSlot(harness, instance, fringe, values);
            Assert.True(Pixel(withSpill, 16, 16, 1) < Pixel(noSpill, 16, 16, 1),
                $"Expected spill suppression to lower G channel ({Pixel(withSpill, 16, 16, 1)} < {Pixel(noSpill, 16, 16, 1)}).");

            // When invert is enabled, spill suppression must stay off so kept green remains intact.
            values[layout.IndexOf("tolerance")] = ParamValue.Of(0.10f);
            values[layout.IndexOf("softness")] = ParamValue.Of(0.08f);
            values[layout.IndexOf("invert")] = ParamValue.Of(1f);
            values[layout.IndexOf("spill")] = ParamValue.Of(1f);
            byte[] inverted = ExecuteOnSlot(harness, instance, green, values);
            AssertPremulInvariant(inverted);
            AssertClose(255, Pixel(inverted, 16, 16, 1), 2);
            AssertClose(255, Pixel(inverted, 16, 16, 3), 2);
        }
    }

    [Fact]
    public void Crt_ZeroIsIdentityHighCurvatureBlacksCornersAndSemiAlphaStaysPremul()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef checkerSemi = RenderToSlot(harness, "gen.checker", Width, Height, (l, v) =>
        {
            v[l.IndexOf("cells")] = ParamValue.Of(4f);
            v[l.IndexOf("colorA")] = new ParamValue(1f, 0.6f, 0.2f, 0.5f);
            v[l.IndexOf("colorB")] = new ParamValue(0.2f, 0.4f, 0.9f, 0.5f);
        });
        GpuTextureRef whiteSolid = RenderSolidColor(harness, 1f, 1f, 1f, 1f);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.crt", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            byte[] expected = harness.ReadRgba(checkerSemi);

            values[layout.IndexOf("curvature")] = ParamValue.Of(0f);
            values[layout.IndexOf("scanlines")] = ParamValue.Of(0f);
            values[layout.IndexOf("chroma")] = ParamValue.Of(0f);
            values[layout.IndexOf("glow")] = ParamValue.Of(0f);
            values[layout.IndexOf("vignette")] = ParamValue.Of(0f);
            byte[] dry = ExecuteOnSlot(harness, instance, checkerSemi, values);
            AssertMaxDiff(expected, dry, 2);

            // Extreme chroma + glow on alpha=128 checker must never violate RGB <= A.
            values[layout.IndexOf("chroma")] = ParamValue.Of(1f);
            values[layout.IndexOf("glow")] = ParamValue.Of(1f);
            values[layout.IndexOf("scanlines")] = ParamValue.Of(0.8f);
            byte[] wetSemi = ExecuteOnSlot(harness, instance, checkerSemi, values);
            AssertPremulInvariant(wetSemi);

            // High curvature forces out-of-tube corners to opaque black (0, 0, 0, 255).
            values[layout.IndexOf("curvature")] = ParamValue.Of(1f);
            byte[] curved = ExecuteOnSlot(harness, instance, whiteSolid, values);
            Assert.Equal(0, Pixel(curved, 0, 0, 0));
            Assert.Equal(0, Pixel(curved, 0, 0, 1));
            Assert.Equal(0, Pixel(curved, 0, 0, 2));
            Assert.Equal(255, Pixel(curved, 0, 0, 3));
        }
    }

    [Fact]
    public void Dither_BayerEnumAndPaletteQuantizationRespondWithoutDeadZones()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.dither", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("paletteSize")] = ParamValue.Of(0.2f);

            values[layout.IndexOf("bayerLevel")] = ParamValue.Of(0f);
            byte[] bayer2 = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            values[layout.IndexOf("bayerLevel")] = ParamValue.Of(1f);
            byte[] bayer4 = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            values[layout.IndexOf("bayerLevel")] = ParamValue.Of(2f);
            byte[] bayer8 = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);

            Assert.NotEqual(bayer2, bayer4);
            Assert.NotEqual(bayer4, bayer8);
            Assert.NotEqual(bayer2, bayer8);

            values[layout.IndexOf("paletteSize")] = ParamValue.Of(0.95f);
            byte[] highPalette = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            Assert.NotEqual(bayer8, highPalette);
        }
    }

    [Fact]
    public void Cutout_ModelZeroRespondsToRefineAndFeather()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        // Upload a 256x256 smooth horizontal alpha ramp onto the mask texture so mid-tone refine & feather exercise.
        GpuTextureRef maskTex = harness.GetMaskTexture();
        byte[] rampRgba = new byte[maskTex.Width * maskTex.Height * 4];
        for (int y = 0; y < maskTex.Height; y++)
        {
            for (int x = 0; x < maskTex.Width; x++)
            {
                byte a = (byte)Math.Clamp((int)MathF.Round(x / (float)(maskTex.Width - 1) * 255f), 0, 255);
                int idx = (y * maskTex.Width + x) * 4;
                rampRgba[idx] = a;
                rampRgba[idx + 1] = a;
                rampRgba[idx + 2] = a;
                rampRgba[idx + 3] = a;
            }
        }
        harness.UploadRgba(maskTex, rampRgba, maskTex.Width, maskTex.Height);

        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) =
            Create("fx.cutout", harness, Width, Height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            values[layout.IndexOf("model")] = ParamValue.Of(0f);
            values[layout.IndexOf("refine")] = ParamValue.Of(0.2f);
            values[layout.IndexOf("feather")] = ParamValue.Of(0.1f);
            byte[] baseOut = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);

            values[layout.IndexOf("refine")] = ParamValue.Of(0.85f);
            byte[] refined = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            Assert.NotEqual(baseOut, refined);

            values[layout.IndexOf("feather")] = ParamValue.Of(0.8f);
            byte[] feathered = ExecuteOnSlot(harness, instance, harness.SourceTexture, values);
            Assert.NotEqual(refined, feathered);
        }
    }

    private static GpuTextureRef RenderSolidColor(EffectGoldenTests.CpuSkiaRenderHarness harness,
        float r, float g, float b, float a)
        => RenderToSlot(harness, "gen.solid", Width, Height,
            (layout, values) => values[layout.IndexOf("color")] = new ParamValue(r, g, b, a));

    private static GpuTextureRef RenderToSlot(EffectGoldenTests.CpuSkiaRenderHarness harness,
        string generatorId, int width, int height, Action<ParamLayout, ParamValue[]> configure)
    {
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = Create(generatorId, harness, width, height);
        using (instance)
        {
            layout.Resolve(null, in FixedContext, values);
            configure(layout, values);
            GpuTextureRef dst = harness.CreateTexture(width, height, TexturePixelFormat.Rgba8);
            harness.Clear(dst);
            instance.SetParams(values);
            instance.Process(in FixedContext, harness, harness.SourceTexture, dst);
            return dst;
        }
    }

    private static byte[] ExecuteOnSlot(EffectGoldenTests.CpuSkiaRenderHarness harness,
        IEffectInstance instance, GpuTextureRef src, ReadOnlySpan<ParamValue> values)
    {
        GpuTextureRef dst = harness.CreateTexture(src.Width, src.Height, TexturePixelFormat.Rgba8);
        harness.Clear(dst);
        instance.SetParams(values);
        instance.Process(in FixedContext, harness, src, dst);
        return harness.ReadRgba(dst);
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

    private static void AssertPremulInvariant(byte[] rgba)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            byte a = rgba[i + 3];
            Assert.True(rgba[i] <= a && rgba[i + 1] <= a && rgba[i + 2] <= a,
                $"Premultiplied invariant violated at pixel {i / 4}: ({rgba[i]}, {rgba[i + 1]}, {rgba[i + 2]}, {a}).");
        }
    }

    private sealed class SolidSourceProvider : ISourceFrameProvider
    {
        public GpuTextureRef Texture { get; init; }

        public bool TryGetSource(string sourceId, out GpuTextureRef texture)
        {
            texture = Texture;
            return texture.IsValid;
        }
    }
}
