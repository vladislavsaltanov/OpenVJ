using System;
using System.Collections.Generic;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Unity Shader Graph per-node math parity (P2): unary round/range/log nodes and wave nodes implemented as
/// separate <c>fx.math_*</c> nodes (not as modes of <c>fx.image_remap</c>).
/// </summary>
public sealed class ShaderGraphMathNodesTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext FixedContext = new(FrameIndex: 12, TimeSeconds: 0.25);

    private static byte Rgb(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId, float input,
        Action<ParamLayout, ParamValue[]>? configure = null)
    {
        GpuTextureRef src = RunToSlot(harness, "gen.solid", harness.SourceTexture, (layout, values) =>
            values[layout.IndexOf("color")] = new ParamValue(input, input, input, 1f));
        byte[] result = harness.ReadRgba(RunToSlot(harness, effectId, src, configure));
        return result[0];
    }

    [Theory]
    [InlineData("fx.math_floor", 0.25f, 0f)]
    [InlineData("fx.math_floor", 0.99f, 0f)]
    [InlineData("fx.math_floor", 1f, 1f)]
    [InlineData("fx.math_ceiling", 0.01f, 1f)]
    [InlineData("fx.math_ceiling", 0.75f, 1f)]
    [InlineData("fx.math_round", 0.25f, 0f)]
    [InlineData("fx.math_round", 0.6f, 1f)]
    [InlineData("fx.math_truncate", 0.25f, 0f)]
    [InlineData("fx.math_truncate", 0.99f, 0f)]
    [InlineData("fx.math_truncate", 1f, 1f)]
    public void RoundNodes_MatchUnityFloorCeilingRoundTruncate(string id, float input, float expected)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        byte actual = Rgb(harness, id, input);

        Assert.InRange(actual, (int)(expected * 255) - 3, (int)(expected * 255) + 3);
    }

    [Fact]
    public void Sign_ReturnsMinusOneZeroOrOne()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        Assert.InRange(Rgb(harness, "fx.math_sign", 0f), 0, 3);
        Assert.InRange(Rgb(harness, "fx.math_sign", 0.4f), 252, 255);
        Assert.InRange(Rgb(harness, "fx.math_sign", 1f), 252, 255);
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.25f, 0.5f)]
    [InlineData(0.75f, 0f)]
    public void SawtoothWave_MatchesUnityFormulaOnPositiveHalf(float input, float expected)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        byte actual = Rgb(harness, "fx.math_sawtooth_wave", input);

        Assert.InRange(actual, (int)(expected * 255) - 3, (int)(expected * 255) + 3);
    }

    [Theory]
    [InlineData(0.25f, 1f)]
    [InlineData(0.75f, 0f)]
    public void SquareWave_MatchesUnityFormula(float input, float expected)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        byte actual = Rgb(harness, "fx.math_square_wave", input);

        Assert.InRange(actual, (int)(expected * 255) - 3, (int)(expected * 255) + 3);
    }

    [Fact]
    public void TriangleWave_MatchesUnityFormulaPeaksAtHalfPeriod()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        Assert.InRange(Rgb(harness, "fx.math_triangle_wave", 0.5f), 252, 255);
        Assert.InRange(Rgb(harness, "fx.math_triangle_wave", 0.25f), 0, 3);
        Assert.InRange(Rgb(harness, "fx.math_triangle_wave", 0.75f), 0, 3);
    }

    [Fact]
    public void Log_BaseModes_AndBoundaryAtOne()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        foreach (int mode in new[] { 0, 1, 2 })
        {
            byte one = Rgb(harness, "fx.math_log", 1f,
                (layout, values) => values[layout.IndexOf("base")] = ParamValue.Of(mode));
            Assert.InRange(one, 0, 3); // log_b(1) = 0
        }

        byte half = Rgb(harness, "fx.math_log", 0.5f);
        Assert.InRange(half, 0, 3); // negative log clipped to 0 in the LDR pipeline
    }

    [Theory]
    [InlineData(0, 0f, 1f)]
    [InlineData(1, 0f, 1f)]
    public void Exponential_ReturnsOneAtZeroForBothBases(int mode, float input, float expected)
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        byte actual = Rgb(harness, "fx.math_exponential", input,
            (layout, values) => values[layout.IndexOf("base")] = ParamValue.Of(mode));

        Assert.InRange(actual, (int)(expected * 255) - 3, (int)(expected * 255) + 3);
    }

    [Fact]
    public void Reciprocal_IsOneAtOneAndSafeZeroAtZero()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);

        Assert.InRange(Rgb(harness, "fx.math_reciprocal", 1f), 252, 255);
        Assert.InRange(Rgb(harness, "fx.math_reciprocal", 0f), 0, 3);
    }

    [Fact]
    public void UnaryNodes_DeclareClampAndAlphaToggles()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IReadOnlyList<IEffect> catalog = EffectCatalog.CreateAll(harness);

        foreach (string id in new[]
                 {
                     "fx.math_floor", "fx.math_ceiling", "fx.math_round", "fx.math_truncate", "fx.math_sign",
                     "fx.math_log", "fx.math_exponential", "fx.math_reciprocal",
                     "fx.math_sawtooth_wave", "fx.math_square_wave", "fx.math_triangle_wave",
                 })
        {
            IEffect effect = catalog.Single(e => e.Id == id);
            Assert.Contains(effect.Params, p => p.Id == "clamp01");
            Assert.Contains(effect.Params, p => p.Id == "affectAlpha");
        }
    }

    private static GpuTextureRef RunToSlot(EffectGoldenTests.CpuSkiaRenderHarness harness, string effectId,
        GpuTextureRef src, Action<ParamLayout, ParamValue[]>? configure = null)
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
        return dst;
    }
}
