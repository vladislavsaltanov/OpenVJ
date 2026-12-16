using OpenVJ.Core.Scene;
using OpenVJ.Platform.Win.Rendering;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Headless CPU-Skia golden-frame suite (spec §7.4, §17 Phase 1 DoD): executes every effect in
/// <see cref="EffectCatalog"/> plus <c>core.merge</c> into real 64x64 <see cref="SKSurface"/> targets and verifies
/// deterministic output, non-degenerate pixels, and parameter/mask responsiveness.
/// </summary>
public sealed class EffectGoldenTests
{
    private const int Width = 64;
    private const int Height = 64;

    public static IEnumerable<object[]> AllCatalogEffectIds()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        foreach (IEffect effect in EffectCatalog.CreateAll(harness))
        {
            if (!string.Equals(effect.Id, "core.merge", StringComparison.Ordinal))
                yield return [effect.Id];
        }
    }

    [Theory]
    [MemberData(nameof(AllCatalogEffectIds))]
    public void Effect_RendersDeterministicallyAndProducesNonBlankPixels(string effectId)
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness)
            .Single(e => string.Equals(e.Id, effectId, StringComparison.Ordinal));

        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] paramBuffer = layout.CreateBuffer();

        // Frame 1 at t=0.5s
        FrameContext ctx = new(FrameIndex: 30, TimeSeconds: 0.5);
        byte[] first = harness.Execute(instance, layout, paramBuffer, ctx);
        byte[] second = harness.Execute(instance, layout, paramBuffer, ctx);

        // 1. Determinism: same inputs and FrameContext produce bit-identical RGBA pixels.
        Assert.Equal(first, second);

        // 2. Non-degenerate output: at least some visible non-black pixels and alpha present.
        int nonZeroRgb = 0;
        int nonZeroAlpha = 0;
        for (int i = 0; i < first.Length; i += 4)
        {
            if (first[i] > 0 || first[i + 1] > 0 || first[i + 2] > 0)
                nonZeroRgb++;
            if (first[i + 3] > 0)
                nonZeroAlpha++;
        }

        Assert.True(nonZeroAlpha > 0, $"{effectId} produced completely transparent output");
        Assert.True(nonZeroRgb > 0 || effectId is "fx.cutout" or "gen.solid" or "fx.math_log", $"{effectId} produced all-black RGB");

        // 3. Cutout / mask key check: mask corner (0,0) must have lower alpha than center (32,32).
        if (effectId is "fx.cutout")
        {
            byte cornerAlpha = first[3];
            int centerIdx = (Height / 2 * Width + Width / 2) * 4;
            byte centerAlpha = first[centerIdx + 3];
            Assert.True(centerAlpha > cornerAlpha,
                $"fx.cutout did not apply the person mask: center alpha={centerAlpha}, corner alpha={cornerAlpha}");
        }

        // 4. Mask / key effects: bg_replace and luma_key must modify the raw input pixels.
        byte[] sourceBytes = harness.ReadSourceRgba();
        if (effectId is "fx.bg_replace" or "fx.luma_key" or "fx.black_as_alpha")
            Assert.NotEqual(sourceBytes, first);

        // 5. Time / parameter responsiveness for time-driven vs static generators.
        if (effectId is "gen.solid")
        {
            ParamValue[] mutated = (ParamValue[])paramBuffer.Clone();
            mutated[layout.IndexOf("color")] = new ParamValue(0.95f, 0.15f, 0.25f, 1f);
            byte[] modified = harness.Execute(instance, in ctx, mutated);
            Assert.NotEqual(first, modified);
        }
        else if (effectId is "gen.checker" or "gen.grid")
        {
            ParamValue[] mutated = (ParamValue[])paramBuffer.Clone();
            mutated[layout.IndexOf("cells")] = ParamValue.Of(20f);
            byte[] modified = harness.Execute(instance, in ctx, mutated);
            Assert.NotEqual(first, modified);
        }
        else if (effectId is "gen.image" or "gen.video_loop")
        {
            // Media generators sample bound input directly when active; test uTime placeholder animation cleanly
            // via layout.Resolve + SetParams with opposite-phase timestamps (sin(1.6) vs sin(4.8)).
            FrameContext t1 = new(FrameIndex: 120, TimeSeconds: 2.0);
            FrameContext t2 = new(FrameIndex: 300, TimeSeconds: 5.0);
            GpuTextureRef placeholderDst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);

            layout.Resolve(null, in t1, paramBuffer);
            instance.SetParams(paramBuffer);
            instance.Process(in t1, harness, default, placeholderDst);
            byte[] p1 = harness.ReadRgba(placeholderDst);

            layout.Resolve(null, in t2, paramBuffer);
            instance.SetParams(paramBuffer);
            instance.Process(in t2, harness, default, placeholderDst);
            byte[] p2 = harness.ReadRgba(placeholderDst);
            Assert.NotEqual(p1, p2);
        }
        else if (effectId == "gen.sdf_shape")
        {
            ParamValue[] starParams = (ParamValue[])paramBuffer.Clone();
            starParams[layout.IndexOf("shape")] = ParamValue.Of(4f); // Star rotates visibly around center
            byte[] starA = harness.Execute(instance, in ctx, starParams);
            byte[] starB = harness.Execute(instance, new FrameContext(FrameIndex: 90, TimeSeconds: 3.5), starParams);
            Assert.NotEqual(starA, starB);
        }
        else if (effectId == "gen.blackbody")
        {
            ParamValue[] colder = (ParamValue[])paramBuffer.Clone();
            colder[layout.IndexOf("temperature")] = ParamValue.Of(2500f);
            byte[] modified = harness.Execute(instance, in ctx, colder);
            Assert.NotEqual(first, modified);
        }
        else if (effectId.StartsWith("gen.", StringComparison.Ordinal))
        {
            byte[] later = harness.Execute(instance, layout, paramBuffer, new FrameContext(FrameIndex: 90, TimeSeconds: 3.5));
            Assert.NotEqual(first, later);
        }
    }

    [Fact]
    public void Catalog_HasAllExpectedEffectsPlusMerge()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IReadOnlyList<IEffect> all = EffectCatalog.CreateAll(harness);

        Assert.Equal(106, all.Count);
        Assert.Contains(all, e => e.Id == "core.merge");
        Assert.Contains(all, e => e.Id == "gen.plasma");
        Assert.Contains(all, e => e.Id == "fx.math_add");
        Assert.Contains(all, e => e.Id == "fx.math_smoothstep");
        Assert.DoesNotContain(all, e => e.Id == "fx.image_math");
        Assert.Contains(all, e => e.Id == "fx.masked_blend");
        Assert.Contains(all, e => e.Id == "fx.displace");
        Assert.Contains(all, e => e.Id == "fx.gradient_map");
        Assert.Contains(all, e => e.Id == "gen.voronoi");
        Assert.Contains(all, e => e.Id == "fx.twirl");
    }

    [Fact]
    public void GradientMap_RendersCustomStopsWrapAndStepInterpolation()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.gradient_map");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] vals = layout.CreateBuffer();
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, vals);
        GpuTextureRef midGray = harness.CreateSolidSlot(128, 128, 128, 255); // t ≈ 0.502

        GradientValue custom = GradientValue.Create([
            new(0.0f, 1f, 0f, 0f, 1f),
            new(1.0f, 0f, 0f, 1f, 1f),
        ], stepInterpolation: false);
        instance.SetGradients(new Dictionary<string, GradientValue> { ["gradient"] = custom });

        byte[] smoothPx = harness.ExecuteMulti(instance, in ctx, vals, midGray);
        Assert.InRange(smoothPx[0], 120, 136);
        Assert.InRange(smoothPx[2], 120, 136);

        GradientValue stepped = GradientValue.Create([
            new(0.0f, 1f, 0f, 0f, 1f),
            new(1.0f, 0f, 0f, 1f, 1f),
        ], stepInterpolation: true);
        instance.SetGradients(new Dictionary<string, GradientValue> { ["gradient"] = stepped });
        byte[] stepPx = harness.ExecuteMulti(instance, in ctx, vals, midGray);
        Assert.True(stepPx[0] > 245 && stepPx[2] == 0);
    }

    [Theory]
    [InlineData("fx.polar_coords")]
    [InlineData("fx.tile_offset")]
    [InlineData("fx.twirl")]
    [InlineData("fx.spherize")]
    [InlineData("fx.radial_shear")]
    public void UvDeformations_AlterPatternDeterministically(string effectId)
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == effectId);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] vals = layout.CreateBuffer();
        FrameContext ctx = new(1, 0d);

        byte[] rendered = harness.Execute(instance, layout, vals, ctx);
        Assert.NotEqual(harness.ReadSourceRgba(), rendered);
        Assert.Equal(rendered, harness.Execute(instance, layout, vals, ctx));
    }

    [Fact]
    public void MathAdd_AddsWithUnwiredValueB_AndMathMultiplyMultipliesWithSecondTexture()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IReadOnlyList<IEffect> catalog = EffectCatalog.CreateAll(harness);
        GpuTextureRef aTex = harness.CreateSolidSlot(51, 51, 51, 255); // ~0.2
        GpuTextureRef bTex = harness.CreateSolidSlot(255, 128, 0, 255); // (1.0, ~0.5, 0.0)
        FrameContext ctx = new(1, 0d);

        // Math Add with unwired B: scalar valueB broadcasts to all channels -> 0.2 + 0.5 = ~0.7
        IEffect add = catalog.Single(e => e.Id == "fx.math_add");
        using IEffectInstance addInstance = add.Create(harness);
        addInstance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout addLayout = new(add.Params);
        ParamValue[] addValues = addLayout.CreateBuffer();
        addLayout.Resolve(null, in ctx, addValues);
        addValues[addLayout.IndexOf("valueB")] = ParamValue.Of(0.5f);
        byte[] added = harness.ExecuteMulti(addInstance, in ctx, addValues, aTex);
        Assert.InRange(added[0], 170, 185);
        Assert.InRange(added[1], 170, 185);

        // Math Multiply with wired B: (0.2) * (1.0, 0.5, 0.0) -> (0.2, 0.1, 0.0)
        IEffect multiply = catalog.Single(e => e.Id == "fx.math_multiply");
        using IEffectInstance multiplyInstance = multiply.Create(harness);
        multiplyInstance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout multiplyLayout = new(multiply.Params);
        ParamValue[] multiplyValues = multiplyLayout.CreateBuffer();
        multiplyLayout.Resolve(null, in ctx, multiplyValues);
        byte[] multiplied = harness.ExecuteMulti(multiplyInstance, in ctx, multiplyValues, aTex, bTex);
        Assert.InRange(multiplied[0], 45, 56);
        Assert.InRange(multiplied[1], 20, 32);
        Assert.InRange(multiplied[2], 0, 5);
    }

    [Fact]
    public void MathSmoothStep_MapsInputBetweenDefaultEdges()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.math_smoothstep");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        GpuTextureRef aTex = harness.CreateSolidSlot(51, 51, 51, 255); // ~0.2
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, values);

        // Unity defaults Edge1=0, Edge2=1: smoothstep(0, 1, 0.2) = 0.104 -> ~27 per channel.
        byte[] mapped = harness.ExecuteMulti(instance, in ctx, values, aTex);
        Assert.InRange(mapped[0], 20, 35);
        Assert.InRange(mapped[1], 20, 35);
        Assert.InRange(mapped[2], 20, 35);
    }

    [Fact]
    public void MathSmoothStep_WiredEdgeTexturesOverrideScalarEdges()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.math_smoothstep");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        GpuTextureRef aTex = harness.CreateSolidSlot(51, 51, 51, 255); // In ~0.2
        GpuTextureRef edge1Tex = harness.CreateSolidSlot(0, 0, 0, 255); // Edge1 = 0
        GpuTextureRef edge2Tex = harness.CreateSolidSlot(128, 128, 128, 255); // Edge2 ~0.502
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, values);

        // smoothstep(0, 0.502, 0.2) = 0.352 -> ~90 per channel (scalar defaults would give ~27).
        byte[] mapped = harness.ExecuteMulti(instance, in ctx, values, aTex, edge1Tex, edge2Tex);
        Assert.InRange(mapped[0], 80, 100);
        Assert.InRange(mapped[1], 80, 100);
        Assert.InRange(mapped[2], 80, 100);
    }

    [Fact]
    public void ImageRemap_InvertModeInvertsSourceChannels()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.image_remap");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        GpuTextureRef src = harness.CreateSolidSlot(50, 200, 10, 255);
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("remapOp")] = ParamValue.Of(8f); // Invert (1 - x)
        values[layout.IndexOf("channel")] = ParamValue.Of(0f); // RGB

        byte[] outPx = harness.ExecuteMulti(instance, in ctx, values, src);
        Assert.InRange(outPx[0], 200, 210);
        Assert.InRange(outPx[1], 50, 60);
        Assert.InRange(outPx[2], 240, 250);
    }

    [Fact]
    public void ImageRemap_ShaderGraphMultiplyAndStepUseValueB()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.image_remap");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        GpuTextureRef src = harness.CreateSolidSlot(100, 200, 50, 255);
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("channel")] = ParamValue.Of(0f); // RGB

        values[layout.IndexOf("remapOp")] = ParamValue.Of(2f); // Multiply
        values[layout.IndexOf("valueB")] = ParamValue.Of(0.5f);
        byte[] multiplied = harness.ExecuteMulti(instance, in ctx, values, src);
        Assert.InRange(multiplied[0], 45, 55);
        Assert.InRange(multiplied[1], 95, 105);
        Assert.InRange(multiplied[2], 20, 30);

        values[layout.IndexOf("remapOp")] = ParamValue.Of(5f); // Step(edge=B, in=value)
        byte[] stepped = harness.ExecuteMulti(instance, in ctx, values, src);
        Assert.Equal((byte)0, stepped[0]); // 100/255 < 0.5
        Assert.Equal((byte)255, stepped[1]); // 200/255 >= 0.5
        Assert.Equal((byte)0, stepped[2]); // 50/255 < 0.5
    }

    [Fact]
    public void MaskedBlend_InterpolatesByMaskChannelAndSupportsInvertMask()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.masked_blend");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        GpuTextureRef red = harness.CreateSolidSlot(255, 0, 0, 255);
        GpuTextureRef blue = harness.CreateSolidSlot(0, 0, 255, 255);
        GpuTextureRef whiteMask = harness.CreateSolidSlot(255, 255, 255, 255);
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, values);

        byte[] bSelected = harness.ExecuteMulti(instance, in ctx, values, red, blue, whiteMask);
        Assert.Equal((0, 0, 255, 255), (bSelected[0], bSelected[1], bSelected[2], bSelected[3]));

        values[layout.IndexOf("invertMask")] = ParamValue.Of(1f);
        byte[] aSelected = harness.ExecuteMulti(instance, in ctx, values, red, blue, whiteMask);
        Assert.Equal((255, 0, 0, 255), (aSelected[0], aSelected[1], aSelected[2], aSelected[3]));
    }

    [Fact]
    public void Displace_UnwiredMapIsIdentityAndColoredMapShiftsSource()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.displace");
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0d);
        layout.Resolve(null, in ctx, values);

        byte[] sourceBytes = harness.ReadSourceRgba();
        byte[] identity = harness.ExecuteMulti(instance, in ctx, values, harness.SourceTexture);
        Assert.Equal(sourceBytes, identity);

        GpuTextureRef shiftMap = harness.CreateSolidSlot(255, 128, 0, 255);
        byte[] warped = harness.ExecuteMulti(instance, in ctx, values, harness.SourceTexture, shiftMap);
        Assert.NotEqual(sourceBytes, warped);
    }

    [Fact]
    public void ChannelExtractCombineAndSwizzle_TransformExpectedChannels()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        FrameContext ctx = new(1, 0d);
        GpuTextureRef src = harness.CreateSolidSlot(200, 60, 20, 255);

        IEffect extract = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.channel_extract");
        using IEffectInstance extractInst = extract.Create(harness);
        extractInst.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout extractLayout = new(extract.Params);
        ParamValue[] extractVals = extractLayout.CreateBuffer();
        extractLayout.Resolve(null, in ctx, extractVals);
        extractVals[extractLayout.IndexOf("channel")] = ParamValue.Of(0f); // R
        byte[] extracted = harness.ExecuteMulti(extractInst, in ctx, extractVals, src);
        Assert.InRange(extracted[0], 195, 205);
        Assert.Equal(extracted[0], extracted[1]);
        Assert.Equal(extracted[0], extracted[2]);

        IEffect swizzle = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.channel_swizzle");
        using IEffectInstance swizzleInst = swizzle.Create(harness);
        swizzleInst.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout swizzleLayout = new(swizzle.Params);
        ParamValue[] swizzleVals = swizzleLayout.CreateBuffer();
        swizzleLayout.Resolve(null, in ctx, swizzleVals);
        swizzleVals[swizzleLayout.IndexOf("outR")] = ParamValue.Of(2f); // B -> R
        swizzleVals[swizzleLayout.IndexOf("outB")] = ParamValue.Of(0f); // R -> B
        byte[] swizzled = harness.ExecuteMulti(swizzleInst, in ctx, swizzleVals, src);
        Assert.InRange(swizzled[0], 18, 22);
        Assert.InRange(swizzled[1], 58, 62);
        Assert.InRange(swizzled[2], 198, 202);

        // Channel Combine: 3 wired R/G/B inputs + fallback White A (= 255)
        IEffect combine = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.channel_combine");
        using IEffectInstance combineInst = combine.Create(harness);
        combineInst.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout combineLayout = new(combine.Params);
        ParamValue[] combineVals = combineLayout.CreateBuffer();
        combineLayout.Resolve(null, in ctx, combineVals);
        GpuTextureRef rTex = harness.CreateSolidSlot(220, 0, 0, 255);
        GpuTextureRef gTex = harness.CreateSolidSlot(0, 140, 0, 255);
        GpuTextureRef bTex = harness.CreateSolidSlot(0, 0, 80, 255);
        byte[] combined = harness.ExecuteMulti(combineInst, in ctx, combineVals, rTex, gTex, bTex);
        Assert.Equal((220, 140, 80, 255), (combined[0], combined[1], combined[2], combined[3]));
    }

    [Fact]
    public void ColorMaskAndReplaceColor_IsolateAndRecolorMatchingPixels()
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        FrameContext ctx = new(1, 0d);
        GpuTextureRef green = harness.CreateSolidSlot(0, 240, 0, 255);

        IEffect colorMask = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.color_mask");
        using IEffectInstance maskInst = colorMask.Create(harness);
        maskInst.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout maskLayout = new(colorMask.Params);
        ParamValue[] maskVals = maskLayout.CreateBuffer();
        maskLayout.Resolve(null, in ctx, maskVals);
        maskVals[maskLayout.IndexOf("keyColor")] = new ParamValue(0f, 1f, 0f, 1f);
        byte[] maskPx = harness.ExecuteMulti(maskInst, in ctx, maskVals, green);
        Assert.True(maskPx[0] > 230 && maskPx[1] == maskPx[0] && maskPx[3] == 255);

        IEffect replaceColor = EffectCatalog.CreateAll(harness).Single(e => e.Id == "fx.replace_color");
        using IEffectInstance replaceInst = replaceColor.Create(harness);
        replaceInst.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout replaceLayout = new(replaceColor.Params);
        ParamValue[] replaceVals = replaceLayout.CreateBuffer();
        replaceLayout.Resolve(null, in ctx, replaceVals);
        replaceVals[replaceLayout.IndexOf("preserveLuma")] = ParamValue.Of(0f);
        replaceVals[replaceLayout.IndexOf("toColor")] = new ParamValue(0f, 0f, 1f, 1f);
        byte[] replacedPx = harness.ExecuteMulti(replaceInst, in ctx, replaceVals, green);
        Assert.True(replacedPx[2] > 230 && replacedPx[1] < 25);
    }

    [Theory]
    [InlineData(BlendMode.Normal)]
    [InlineData(BlendMode.Add)]
    [InlineData(BlendMode.Screen)]
    [InlineData(BlendMode.Multiply)]
    [InlineData(BlendMode.Difference)]
    [InlineData(BlendMode.Overlay)]
    [InlineData(BlendMode.AlphaOver)]
    public void Merge_BlendsTwoDistinctInputsPerBlendMode(BlendMode mode)
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef a = harness.CreateSolidSlot(200, 40, 40, 255);
        GpuTextureRef b = harness.CreateSolidSlot(40, 120, 220, 180);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);

        harness.Merge(dst, [a, b], mode, opacity: 0.75f, swapInputs: false);
        byte[] pixels = harness.ReadRgba(dst);

        Assert.True(pixels[3] > 0);
        // Must differ from pure input A (200,40,40,255)
        Assert.True(pixels[0] != 200 || pixels[1] != 40 || pixels[2] != 40);

        harness.Merge(dst, [a, b], mode, opacity: 0.75f, swapInputs: true);
        byte[] swapped = harness.ReadRgba(dst);
        Assert.NotEqual(pixels, swapped);
    }

    [Theory]
    [MemberData(nameof(AllCatalogEffectIds))]
    public void Effect_MatchesCommittedReferenceFrame(string effectId)
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = EffectCatalog.CreateAll(harness)
            .Single(e => string.Equals(e.Id, effectId, StringComparison.Ordinal));

        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] paramBuffer = layout.CreateBuffer();

        byte[] rendered = harness.Execute(instance, layout, paramBuffer, new FrameContext(FrameIndex: 30, TimeSeconds: 0.5));
        AssertMatchesCommittedBaseline(effectId, rendered);
    }

    [Theory]
    [InlineData(BlendMode.Normal)]
    [InlineData(BlendMode.Add)]
    [InlineData(BlendMode.Screen)]
    [InlineData(BlendMode.Multiply)]
    [InlineData(BlendMode.Difference)]
    [InlineData(BlendMode.Overlay)]
    [InlineData(BlendMode.AlphaOver)]
    public void Merge_MatchesCommittedReferenceFrame(BlendMode mode)
    {
        using CpuSkiaRenderHarness harness = new(Width, Height);
        GpuTextureRef a = harness.CreateSolidSlot(200, 40, 40, 255);
        GpuTextureRef b = harness.CreateSolidSlot(40, 120, 220, 180);
        GpuTextureRef dst = harness.CreateTexture(Width, Height, TexturePixelFormat.Rgba8);

        harness.Merge(dst, [a, b], mode, opacity: 0.75f, swapInputs: false);
        AssertMatchesCommittedBaseline($"merge-{mode}", harness.ReadRgba(dst));
    }

    // Canonical-frame goldens: CPU raster output is deterministic per machine, so a committed PNG may be
    // compared with a small tolerance for the premultiplied-RGBA PNG round trip.
    private const int MaxAbsDiffTolerance = 4;
    private const double MeanAbsDiffTolerance = 0.5;
    private const string UpdateBaselinesVariable = "OPENVJ_UPDATE_BASELINES";

    private static void AssertMatchesCommittedBaseline(string name, byte[] rendered)
    {
        // Mirrors the determinism test's non-blank rule: fx.cutout and default black gen.solid emit black RGB.
        bool allowBlackRgb = name is "fx.cutout" or "gen.solid" or "fx.math_log";
        AssertNotBlank(rendered, $"rendered frame '{name}'", allowBlackRgb);

        string path = BaselinePath(name);
        if (Environment.GetEnvironmentVariable(UpdateBaselinesVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using SKBitmap bitmap = new(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            System.Runtime.InteropServices.Marshal.Copy(rendered, 0, bitmap.GetPixels(), rendered.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, png.ToArray());
            return;
        }

        Assert.True(File.Exists(path),
            $"Missing baseline '{path}'. Regenerate it with: {BaselineRegenerationCommand()}");

        SKImageInfo bounds = SKBitmap.DecodeBounds(path);
        Assert.True(bounds.Width == Width && bounds.Height == Height,
            $"Baseline '{path}' is {bounds.Width}x{bounds.Height}, expected {Width}x{Height} RGBA");
        using SKBitmap? decoded = SKBitmap.Decode(
            path, new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        Assert.True(decoded is not null, $"Baseline '{path}' could not be decoded as a {Width}x{Height} RGBA PNG");

        byte[] baseline = new byte[Width * Height * 4];
        System.Runtime.InteropServices.Marshal.Copy(decoded!.GetPixels(), baseline, 0, baseline.Length);
        AssertNotBlank(baseline, $"baseline '{path}'", allowBlackRgb);

        int maxAbsDiff = 0;
        int maxAbsDiffIndex = 0;
        long totalAbsDiff = 0;
        for (int i = 0; i < rendered.Length; i++)
        {
            int diff = Math.Abs(rendered[i] - baseline[i]);
            totalAbsDiff += diff;
            if (diff > maxAbsDiff)
            {
                maxAbsDiff = diff;
                maxAbsDiffIndex = i;
            }
        }

        double meanAbsDiff = (double)totalAbsDiff / rendered.Length;
        int worstPixel = maxAbsDiffIndex / 4;
        Assert.True(maxAbsDiff <= MaxAbsDiffTolerance && meanAbsDiff <= MeanAbsDiffTolerance,
            $"'{name}' drifted from '{path}': maxAbsDiff={maxAbsDiff} (limit {MaxAbsDiffTolerance}), " +
            $"meanAbsDiff={meanAbsDiff:F3} (limit {MeanAbsDiffTolerance}); worst pixel " +
            $"({worstPixel % Width},{worstPixel / Width}) channel {maxAbsDiffIndex % 4}: " +
            $"rendered {rendered[maxAbsDiffIndex]} vs baseline {baseline[maxAbsDiffIndex]}. " +
            $"Accept the change with: {BaselineRegenerationCommand()}");
    }

    private static void AssertNotBlank(byte[] rgba, string label, bool allowBlackRgb)
    {
        int nonZeroRgb = 0;
        int nonZeroAlpha = 0;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] > 0 || rgba[i + 1] > 0 || rgba[i + 2] > 0)
                nonZeroRgb++;
            if (rgba[i + 3] > 0)
                nonZeroAlpha++;
        }

        Assert.True(nonZeroAlpha > 0, $"{label} is completely transparent");
        Assert.True(nonZeroRgb > 0 || allowBlackRgb, $"{label} has no visible RGB pixels");
    }

    private static string BaselinePath(string name)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenVJ.sln")))
                return Path.Combine(dir.FullName, "tests", "OpenVJ.Tests.Windows", "Effects", "Baselines", name + ".png");
        }

        throw new InvalidOperationException($"Could not find OpenVJ.sln above '{AppContext.BaseDirectory}'");
    }

    private static string BaselineRegenerationCommand() =>
        $"OPENVJ_UPDATE_BASELINES=1 dotnet test tests/OpenVJ.Tests.Windows --filter \"FullyQualifiedName~EffectGolden\"";

    internal sealed class CpuSkiaRenderHarness : IEffectHost, IRenderContext, IDisposable
    {
        private readonly int _width;
        private readonly int _height;
        private readonly Dictionary<int, SKSurface> _surfaces = new();
        private readonly List<SKSurface> _temps = new();
        private readonly GpuTextureRef _source;
        private readonly GpuTextureRef _history;
        private readonly GpuTextureRef _mask;
        private readonly GpuTextureRef _dest;
        private readonly GpuTextureRef _fallbackBlack;
        private readonly GpuTextureRef _fallbackWhite;
        private readonly GpuTextureRef _fallbackGray05;
        private readonly GpuTextureRef _fallbackTransparent;
        private readonly Dictionary<int, GpuTextureRef> _historyOverrides = new();
        private readonly List<GpuTextureRef> _createdTextures = [];
        private readonly List<GpuTextureRef> _releasedTextures = [];
        private bool _useDefaultHistory = true;
        private int _nextSlot = 1;
        public int HistoryRequestCount { get; private set; }

        public CpuSkiaRenderHarness(int width, int height, bool normalizedSource = false)
        {
            _width = width;
            _height = height;
            _source = CreateTestPatternSlot(shift: 0, normalized: normalizedSource);
            _history = CreateTestPatternSlot(shift: 12, normalized: normalizedSource);
            _mask = CreateMaskSlot();
            _dest = CreateTexture(width, height, TexturePixelFormat.Rgba8);
            _fallbackBlack = CreateSolid1x1(SKColors.Black);
            _fallbackWhite = CreateSolid1x1(SKColors.White);
            _fallbackGray05 = CreateSolid1x1(new SKColor(128, 128, 128, 255));
            _fallbackTransparent = CreateSolid1x1(SKColors.Transparent);
        }

        public GpuTextureRef SourceTexture => _source;

        public IReadOnlyList<GpuTextureRef> CreatedTextures => _createdTextures;

        public IReadOnlyList<GpuTextureRef> ReleasedTextures => _releasedTextures;

        public void SetHistoryFrame(int framesAgo, byte r, byte g, byte b, byte a)
            => _historyOverrides[framesAgo] = CreateSolidSlot(r, g, b, a);

        public void ClearHistory()
        {
            _historyOverrides.Clear();
            _useDefaultHistory = false;
        }

        public byte[] ReadSourceRgba() => ReadRgba(_source);

        public byte[] Execute(IEffectInstance instance, ParamLayout layout, ParamValue[] paramBuffer, in FrameContext ctx)
        {
            layout.Resolve(null, in ctx, paramBuffer);
            return Execute(instance, in ctx, paramBuffer);
        }

        public byte[] Execute(IEffectInstance instance, in FrameContext ctx, ReadOnlySpan<ParamValue> values)
        {
            Clear(_dest);
            instance.SetParams(values);
            instance.Process(in ctx, this, _source, _dest);
            return ReadRgba(_dest);
        }

        public byte[] ExecuteMulti(IEffectInstance instance, in FrameContext ctx, ReadOnlySpan<ParamValue> values,
            params GpuTextureRef[] inputs)
        {
            Clear(_dest);
            instance.SetParams(values);
            instance.ProcessMulti(in ctx, this, inputs, _dest);
            return ReadRgba(_dest);
        }

        public string ResolveAssetPath(string relativePath) => relativePath;
        public void Log(string message) { }
        public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;

        public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
        {
            SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(source, out string errors);
            Assert.True(effect is not null && string.IsNullOrEmpty(errors), $"SkSL compile failed: {errors}");
            return new CompiledSkShader(effect!, layout.ToArray());
        }

        public GpuTextureRef GetHistoryFrame(int framesAgo)
        {
            HistoryRequestCount++;
            return _historyOverrides.TryGetValue(framesAgo, out GpuTextureRef frame)
                ? frame
                : _useDefaultHistory && framesAgo == 1 ? _history : default;
        }
        public GpuTextureRef GetMaskTexture() => _mask;

        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
        {
            GpuTextureRef tex = CreateTexture(width, height, format);
            _temps.Add(_surfaces[tex.SlotId]);
            return tex;
        }

        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
            => DrawPass(shader, _source, target, uniformBlock);

        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
            ReadOnlySpan<byte> uniformBlock)
            => DrawPass2(shader, source, _history, destination, uniformBlock);

        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
            GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
            Span<GpuTextureRef> frames = stackalloc GpuTextureRef[1];
            frames[0] = history;
            DrawPassHistory(shader, source, frames, destination, uniformBlock);
        }

        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
            ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
            CompiledSkShader compiled = (CompiledSkShader)shader;
            SKSurface srcSurface = _surfaces[source.IsValid ? source.SlotId : _source.SlotId];
            SKSurface maskSurface = _surfaces[_mask.SlotId];
            SKSurface dstSurface = _surfaces[destination.SlotId];
            SKImage[] historyImages = new SKImage[history.Length];
            SKShader[] historyShaders = new SKShader[history.Length];

            using SKImage srcImg = srcSurface.Snapshot();
            using SKImage maskImg = maskSurface.Snapshot();
            using SKShader srcShader = srcImg.ToShader();
            using SKShader maskShader = maskImg.ToShader();

            compiled.UnbindChildren();
            try
            {
                if (compiled.DeclaresChild("srcTex"))
                    compiled.BindChild("srcTex", srcShader);
                if (compiled.DeclaresChild("maskTex"))
                    compiled.BindChild("maskTex", maskShader);

                for (int i = 0; i < history.Length; i++)
                {
                    GpuTextureRef frame = history[i];
                    SKSurface historySurface = _surfaces[frame.IsValid ? frame.SlotId : source.SlotId];
                    historyImages[i] = historySurface.Snapshot();
                    historyShaders[i] = historyImages[i].ToShader();
                    string child = SkSlEffect.HistoryChildName(i + 1);
                    if (compiled.DeclaresChild(child))
                        compiled.BindChild(child, historyShaders[i]);
                }

                using SKShader? built = compiled.Build(uniformBlock);
                Assert.NotNull(built);
                using SKPaint paint = new() { Shader = built, IsAntialias = false };
                dstSurface.Canvas.DrawRect(SKRect.Create(destination.Width, destination.Height), paint);
                dstSurface.Canvas.Flush();
            }
            finally
            {
                for (int i = 0; i < historyShaders.Length; i++)
                    historyShaders[i]?.Dispose();
                for (int i = 0; i < historyImages.Length; i++)
                    historyImages[i]?.Dispose();
                compiled.UnbindChildren();
            }
        }

        public void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
            ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
            CompiledSkShader compiled = (CompiledSkShader)shader;
            SKSurface dstSurface = _surfaces[destination.SlotId];
            SKImage?[] imgs = new SKImage?[sources.Length];
            SKShader?[] childShaders = new SKShader?[sources.Length];

            compiled.UnbindChildren();
            try
            {
                for (int i = 0; i < sources.Length; i++)
                {
                    PortFallbackKind fallback = i < fallbacks.Length ? fallbacks[i] : PortFallbackKind.Transparent;
                    GpuTextureRef srcRef = sources[i].IsValid ? sources[i] : FallbackRef(fallback);
                    SKSurface srcSurface = _surfaces[srcRef.SlotId];
                    imgs[i] = srcSurface.Snapshot();
                    childShaders[i] = imgs[i]!.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                    string childName = SkSlEffect.MultiSourceChildName(i);
                    if (compiled.DeclaresChild(childName))
                        compiled.BindChild(childName, childShaders[i]!);
                }

                using SKShader? built = compiled.Build(uniformBlock);
                Assert.NotNull(built);
                using SKPaint paint = new() { Shader = built, BlendMode = SKBlendMode.Src, IsAntialias = false };
                dstSurface.Canvas.DrawRect(SKRect.Create(destination.Width, destination.Height), paint);
                dstSurface.Canvas.Flush();
            }
            finally
            {
                for (int i = 0; i < childShaders.Length; i++)
                    childShaders[i]?.Dispose();
                for (int i = 0; i < imgs.Length; i++)
                    imgs[i]?.Dispose();
                compiled.UnbindChildren();
            }
        }

        private GpuTextureRef FallbackRef(PortFallbackKind kind) => kind switch
        {
            PortFallbackKind.Black => _fallbackBlack,
            PortFallbackKind.White => _fallbackWhite,
            PortFallbackKind.Gray05 => _fallbackGray05,
            _ => _fallbackTransparent,
        };

        private GpuTextureRef CreateSolid1x1(SKColor color)
        {
            GpuTextureRef tex = CreateTexture(1, 1, TexturePixelFormat.Rgba8);
            _surfaces[tex.SlotId].Canvas.Clear(color);
            _surfaces[tex.SlotId].Canvas.Flush();
            return tex;
        }

        public void Clear(GpuTextureRef target)
        {
            SKSurface surface = _surfaces[target.SlotId];
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.Flush();
        }

        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
        {
            if (!_surfaces.TryGetValue(source.SlotId, out SKSurface? src))
                return;
            SKSurface dst = _surfaces[target.SlotId];
            using SKImage img = src.Snapshot();
            // Match SkiaRenderBackend.Blit: Normal is a replace copy (Src), not SrcOver; history ring records
            // rely on replacing stale target pixels including alpha.
            using SKPaint paint = new() { BlendMode = blend == BlendMode.Normal ? SKBlendMode.Src : ToSkBlend(blend) };
            dst.Canvas.DrawImage(img, SKRect.Create(target.Width, target.Height), SKSamplingOptions.Default, paint);
            dst.Canvas.Flush();
        }

        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
            bool swapInputs)
        {
            if (inputs.Length == 0)
                return;
            Clear(target);
            GpuTextureRef bottom = swapInputs && inputs.Length > 1 ? inputs[1] : inputs[0];
            GpuTextureRef top = swapInputs && inputs.Length > 1 ? inputs[0] : (inputs.Length > 1 ? inputs[1] : default);
            Blit(bottom, target, BlendMode.Normal);
            if (!top.IsValid)
                return;

            SKSurface dst = _surfaces[target.SlotId];
            SKSurface topSurface = _surfaces[top.SlotId];
            using SKImage img = topSurface.Snapshot();
            using SKPaint paint = new()
            {
                BlendMode = ToSkBlend(blend),
                Color = new SKColor(255, 255, 255, (byte)Math.Clamp(opacity * 255f, 0f, 255f)),
            };
            dst.Canvas.DrawImage(img, SKRect.Create(target.Width, target.Height), SKSamplingOptions.Default, paint);
            dst.Canvas.Flush();
        }

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
        {
            int slot = _nextSlot++;
            SKSurface surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            _surfaces.Add(slot, surface);
            GpuTextureRef texture = new(slot, width, height, format);
            _createdTextures.Add(texture);
            return texture;
        }

        public void ReleaseTexture(GpuTextureRef texture)
        {
            if (!texture.IsValid || !_surfaces.Remove(texture.SlotId, out SKSurface? surface))
                return;
            surface.Dispose();
            _releasedTextures.Add(texture);
        }

        public GpuTextureRef CreateSolidSlot(byte r, byte g, byte b, byte a)
        {
            GpuTextureRef tex = CreateTexture(_width, _height, TexturePixelFormat.Rgba8);
            _surfaces[tex.SlotId].Canvas.Clear(new SKColor(r, g, b, a));
            return tex;
        }

        public void UploadRgba(GpuTextureRef target, ReadOnlySpan<byte> premulRgba, int width, int height)
        {
            SKSurface surface = _surfaces[target.SlotId];
            SKImageInfo info = new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using SKImage image = SKImage.FromPixelCopy(info, premulRgba)
                ?? throw new InvalidOperationException("SKImage.FromPixelCopy refused RGBA upload.");
            using SKPaint paint = new() { BlendMode = SKBlendMode.Src };
            surface.Canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, paint);
            surface.Canvas.Flush();
            surface.Flush();
        }

        public byte[] ReadRgba(GpuTextureRef tex)
        {
            byte[] data = new byte[tex.Width * tex.Height * 4];
            using SKImage img = _surfaces[tex.SlotId].Snapshot();
            using SKPixmap pix = img.PeekPixels();
            System.Runtime.InteropServices.Marshal.Copy(pix.GetPixels(), data, 0, data.Length);
            return data;
        }

        private GpuTextureRef CreateTestPatternSlot(int shift, bool normalized = false)
        {
            GpuTextureRef tex = CreateTexture(_width, _height, TexturePixelFormat.Rgba8);
            SKCanvas canvas = _surfaces[tex.SlotId].Canvas;
            canvas.Clear(new SKColor(24, 36, 52, 255));
            using SKPaint grad = new()
            {
                Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(_width, _height),
                    [new SKColor(220, 60, 40, 255), new SKColor(40, 200, 140, 255), new SKColor(50, 90, 240, 255)],
                    SKShaderTileMode.Clamp),
            };
            float margin = normalized ? Math.Max(1f, _width / 16f) : 4f;
            canvas.DrawRect(SKRect.Create(margin, margin, _width - margin * 2, _height - margin * 2), grad);
            using SKPaint white = new() { Color = SKColors.White };
            float circleShift = normalized ? shift * _height / 720f : shift;
            float radius = normalized ? _height / 6f : 12f;
            canvas.DrawCircle(_width / 2f + circleShift, _height / 2f, radius, white);
            canvas.Flush();
            return tex;
        }

        private GpuTextureRef CreateMaskSlot()
        {
            GpuTextureRef tex = CreateTexture(256, 256, TexturePixelFormat.Rgba8);
            SKCanvas canvas = _surfaces[tex.SlotId].Canvas;
            canvas.Clear(SKColors.Transparent);
            using SKPaint center = new() { Color = SKColors.White };
            canvas.DrawCircle(128f, 128f, 64f, center);
            canvas.Flush();
            return tex;
        }

        private static SKBlendMode ToSkBlend(BlendMode mode) => mode switch
        {
            BlendMode.Add => SKBlendMode.Plus,
            BlendMode.Multiply => SKBlendMode.Multiply,
            BlendMode.Screen => SKBlendMode.Screen,
            BlendMode.Overlay => SKBlendMode.Overlay,
            BlendMode.Difference => SKBlendMode.Difference,
            _ => SKBlendMode.SrcOver,
        };

        public void Dispose()
        {
            foreach (SKSurface surface in _surfaces.Values)
                surface.Dispose();
            _surfaces.Clear();
        }
    }
}
