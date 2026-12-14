using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// <c>fx.custom</c>: generated SkSL wrapper compiles, user body sees input/arg/out/uResolution/uTime,
/// empty bodies and compile failures pass the input through unchanged.
/// </summary>
public sealed class CustomEffectTests
{
    private const int Width = 64;
    private const int Height = 64;
    private static readonly FrameContext Ctx = new(FrameIndex: 30, TimeSeconds: 0.5);

    private static IEffect FindEffect(EffectGoldenTests.CpuSkiaRenderHarness harness)
        => EffectCatalog.CreateAll(harness).Single(effect => effect.Id == CustomEffect.EffectId);

    [Fact]
    public void SampleBody_ScalesRgbByArgument()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = FindEffect(harness);
        using IEffectInstance instance = effect.Create(harness);
        CustomEffect.Instance custom = Assert.IsType<CustomEffect.Instance>(instance);
        custom.SetCustom("Out.rgb *= 1.0 + amount;", "In", ["amount"]);
        custom.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        ParamValue[] buffer = layout.CreateBuffer();
        buffer[layout.IndexOf("arg0")] = ParamValue.Of(1f); // doubles RGB

        byte[] result = harness.Execute(custom, in Ctx, buffer);
        byte[] source = harness.ReadSourceRgba();

        Assert.Null(custom.Error);
        Assert.NotEqual(source, result);
        long sourceSum = 0;
        long resultSum = 0;
        for (int i = 0; i < source.Length; i += 4)
        {
            sourceSum += source[i] + source[i + 1] + source[i + 2];
            resultSum += result[i] + result[i + 1] + result[i + 2];
        }

        Assert.True(resultSum > sourceSum, $"expected brighter output, source={sourceSum} result={resultSum}");
        Assert.Null(custom.Error);
    }

    [Fact]
    public void Body_SeesDeclaredInputNameAndArgNames()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = FindEffect(harness);
        using IEffectInstance instance = effect.Create(harness);
        CustomEffect.Instance custom = Assert.IsType<CustomEffect.Instance>(instance);
        custom.SetCustom("Out.rgb = src.rgb * gain;", "src", ["gain"]);
        custom.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        ParamValue[] buffer = layout.CreateBuffer();
        buffer[layout.IndexOf("arg0")] = ParamValue.Of(0.5f);

        byte[] result = harness.Execute(custom, in Ctx, buffer);
        byte[] source = harness.ReadSourceRgba();

        Assert.Null(custom.Error);
        Assert.NotEqual(source, result);
        Assert.Null(custom.Error);
    }

    [Fact]
    public void Body_SeesResolutionAndTimeUniforms()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = FindEffect(harness);
        using IEffectInstance instance = effect.Create(harness);
        CustomEffect.Instance custom = Assert.IsType<CustomEffect.Instance>(instance);
        custom.SetCustom("Out = half4(fract(p.x / uResolution.x), uTime, 0.0, 1.0);", "In", []);
        custom.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        byte[] result = harness.Execute(custom, layout, layout.CreateBuffer(), Ctx);

        int mid = (Height / 2 * Width + Width / 2) * 4;
        float green = result[mid + 1] / 255f;
        Assert.InRange(green, 0.45f, 0.55f); // uTime = 0.5
        Assert.Null(custom.Error);
    }

    [Fact]
    public void EmptyBody_IsIdentityPassthrough()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = FindEffect(harness);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        byte[] result = harness.Execute(instance, layout, layout.CreateBuffer(), Ctx);

        Assert.Equal(harness.ReadSourceRgba(), result);
    }

    [Fact]
    public void BrokenBody_PassesInputThroughAndKeepsError()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        IEffect effect = FindEffect(harness);
        using IEffectInstance instance = effect.Create(harness);
        CustomEffect.Instance custom = Assert.IsType<CustomEffect.Instance>(instance);
        custom.SetCustom("Out.rgb *= ;", "In", []);
        custom.Initialize(new FrameInfo(Width, Height, 60.0, ColorMatrix.Bt709, ColorRange.Full));

        ParamLayout layout = new(effect.Params);
        byte[] result = harness.Execute(custom, layout, layout.CreateBuffer(), Ctx);

        Assert.Equal(harness.ReadSourceRgba(), result);
        Assert.False(string.IsNullOrWhiteSpace(custom.Error));
    }

    [Fact]
    public void GeneratedWrapper_DeclaresOnlyExpectedUniforms()
    {
        string source = CustomEffect.BuildSource("Out.rgb *= 1.0 + amount;", "In", ["amount"]);

        Assert.Contains("uniform shader srcTex;", source, StringComparison.Ordinal);
        Assert.Contains("half4 In = srcTex.eval(p);", source, StringComparison.Ordinal);
        Assert.Contains("float amount = arg0;", source, StringComparison.Ordinal);
        Assert.Contains("half4 Out = In;", source, StringComparison.Ordinal);
        Assert.Contains("return Out;", source, StringComparison.Ordinal);
    }
}
