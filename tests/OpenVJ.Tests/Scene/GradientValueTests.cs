using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

public sealed class GradientValueTests
{
    [Fact]
    public void Create_SortsClampsAndLimitsStopsToMaxEight()
    {
        GradientStop[] raw =
        [
            new(0.8f, 1.5f, -0.2f, 0.5f, 1.0f),
            new(-0.1f, 0.1f, 0.2f, 0.3f, 0.4f),
            new(0.3f, 0.2f, 0.3f, 0.4f),
            new(0.4f, 0.3f, 0.4f, 0.5f),
            new(0.5f, 0.4f, 0.5f, 0.6f),
            new(0.6f, 0.5f, 0.6f, 0.7f),
            new(0.7f, 0.6f, 0.7f, 0.8f),
            new(0.9f, 0.8f, 0.9f, 1.0f),
            new(1.0f, 1.0f, 1.0f, 1.0f),
        ];

        GradientValue grad = GradientValue.Create(raw, stepInterpolation: false);

        Assert.Equal(GradientValue.MaxStops, grad.Stops.Count);
        Assert.Equal(0f, grad.Stops[0].Position);
        Assert.Equal(0.8f, grad.Stops[6].Position, 3);
        Assert.Equal(1f, grad.Stops[6].R);
        Assert.Equal(0f, grad.Stops[6].G);
        Assert.Equal(0.9f, grad.Stops[^1].Position, 3);
    }

    [Fact]
    public void Evaluate_SmoothVsStepInterpolation_MatchesExpectedMidpoints()
    {
        GradientStop[] stops =
        [
            new(0f, 0f, 0f, 0f, 1f),
            new(1f, 1f, 0.5f, 0f, 1f),
        ];
        GradientValue smooth = GradientValue.Create(stops, stepInterpolation: false);
        GradientValue step = GradientValue.Create(stops, stepInterpolation: true);

        (float r, float g, float b, float a) = smooth.Evaluate(0.5f);
        Assert.Equal(0.5f, r, 3);
        Assert.Equal(0.25f, g, 3);
        Assert.Equal(0f, b, 3);
        Assert.Equal(1f, a, 3);

        (float sr, _, _, _) = step.Evaluate(0.5f);
        Assert.Equal(0f, sr, 3);
        (float srEnd, _, _, _) = step.Evaluate(1.0f);
        Assert.Equal(1f, srEnd, 3);
    }

    [Fact]
    public void WriteUniformData_PacksExactArraysAndEqualityIsValueBased()
    {
        GradientValue a = GradientPresets.CyberNeon;
        GradientValue b = GradientValue.Create(a.Stops, a.StepInterpolation);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(7, GradientPresets.All.Count);

        Span<float> colors = stackalloc float[GradientValue.MaxStops * 4];
        Span<float> pos = stackalloc float[GradientValue.MaxStops];
        a.WriteUniformData(colors, pos, out float count, out float stepFlag);

        Assert.Equal(a.Stops.Count, count);
        Assert.Equal(0f, stepFlag);
        Assert.Equal(a.Stops[1].R, colors[4]);
        Assert.Equal(a.Stops[1].Position, pos[1]);
    }
}
