using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Frame-path parameter packing (plan task 1 / spec §7.2): instances receive every declared parameter in
/// declaration order, clamped into the declared range, with auto-driven slots already filled from the frame
/// context. Packing lives here so the scheduler's frame path stays a straight loop with no boxing.
/// </summary>
public sealed class ParamLayoutTests
{
    [Fact]
    public void AutoDriven_TimeAndFrame_TakeContextValues()
    {
        ParamLayout layout = new(
        [
            new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
            new EffectParam("amount", ParamType.Float, "Amount", 0.5f),
            new EffectParam("uFrame", ParamType.Float, "Frame", 0f, 0f, 1_000_000f, 1f, AutoDriven: true),
        ]);
        ParamValue[] buffer = layout.CreateBuffer();

        layout.Resolve(null, new FrameContext(42, 1.25), buffer);

        Assert.Equal(3, layout.Count);
        Assert.Equal(1.25f, buffer[0].X);   // uTime keeps its index, only the value comes from the context
        Assert.Equal(0.5f, buffer[1].X);
        Assert.Equal(42f, buffer[2].X);
    }

    [Fact]
    public void Overrides_ArriveInDeclarationOrder_WithVec2Packed()
    {
        ParamLayout layout = new(
        [
            new EffectParam("amount", ParamType.Float, "Amount", 0.5f),
            new EffectParam("center", ParamType.Vec2, "Center", new float[] { 0.25f, 0.75f }),
            new EffectParam("mode", ParamType.Enum, "Mode", 1, 0f, 3f),
        ]);
        ParamValue[] buffer = layout.CreateBuffer();
        Dictionary<string, ParamValue> overrides = new(StringComparer.Ordinal)
        {
            ["amount"] = 0.9f,
            ["center"] = new ParamValue(0.1f, 0.2f),
        };

        layout.Resolve(overrides, new FrameContext(0, 0), buffer);

        Assert.Equal(0.9f, buffer[0].X);
        Assert.Equal(0f, buffer[0].Y);
        Assert.Equal(0.1f, buffer[1].X);
        Assert.Equal(0.2f, buffer[1].Y);
        Assert.Equal(0f, buffer[1].Z);
        Assert.Equal(1f, buffer[2].X);      // the declared default survives, the enum lives in X only
        Assert.Equal(0f, buffer[2].Y);
    }

    [Fact]
    public void OutOfRangeValues_AreClampedIntoTheDeclaredRange()
    {
        ParamLayout layout = new([new EffectParam("gain", ParamType.Float, "Gain", 5f, 0f, 2f)]);
        ParamValue[] buffer = layout.CreateBuffer();

        layout.Resolve(null, new FrameContext(0, 0), buffer);
        Assert.Equal(2f, buffer[0].X); // a declaration default beyond Max is clamped, not trusted

        layout.Resolve(new Dictionary<string, ParamValue> { ["gain"] = -1f }, new FrameContext(0, 0), buffer);
        Assert.Equal(0f, buffer[0].X);
    }

    [Fact]
    public void ColorDefaultFromArray_PacksFourSlots()
    {
        ParamLayout layout = new(
            [new EffectParam("tint", ParamType.Color, "Tint", new float[] { 1f, 0f, 0.5f, 1f })]);
        ParamValue[] buffer = layout.CreateBuffer();

        layout.Resolve(null, new FrameContext(0, 0), buffer);

        Assert.Equal(new ParamValue(1f, 0f, 0.5f, 1f), buffer[0]);
    }

    [Fact]
    public void TextureAndCurve_ResolveToNoUniformSlots()
    {
        ParamLayout layout = new(
        [
            new EffectParam("map", ParamType.Texture, "Map", 1f),
            new EffectParam("curve", ParamType.Curve, "Curve", 1f),
        ]);
        ParamValue[] buffer = layout.CreateBuffer();

        layout.Resolve(null, new FrameContext(0, 0), buffer);

        Assert.Equal(default(ParamValue), buffer[0]);
        Assert.Equal(default(ParamValue), buffer[1]);
    }
}
