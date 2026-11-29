using OpenVJ.Control.Modulation;
using OpenVJ.Core.Modulation;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// The random generator must be a pure function of (cycle, seed): the evaluator renders it on the frame
/// path and the inspector previews the same shape in the UI, so both must agree bit-for-bit.
/// </summary>
public sealed class RandomShapeTests
{
    [Fact]
    public void Value01_IsDeterministicAndStaysBelowOne()
    {
        float value = RandomShape.Value01(7, 3);

        Assert.Equal(value, RandomShape.Value01(7, 3));
        Assert.InRange(value, 0f, 0.9999999f);
        Assert.NotEqual(value, RandomShape.Value01(8, 3));
    }

    [Fact]
    public void Evaluate_HoldReturnsTheCycleValueForTheWholeCycle()
        => Assert.Equal((double)RandomShape.Value01(7, 3), RandomShape.Evaluate(RandomMode.Hold, 0.75, 7, 3), 9);

    [Fact]
    public void Evaluate_TriggerDecaysFromTheCycleValue()
        => Assert.Equal(RandomShape.Value01(7, 3) * 0.75, RandomShape.Evaluate(RandomMode.Trigger, 0.25, 7, 3), 5);

    [Fact]
    public void Evaluate_SmoothInterpolatesBetweenNeighbouringCycles()
    {
        Assert.Equal((double)RandomShape.Value01(7, 3), RandomShape.Evaluate(RandomMode.Smooth, 0, 7, 3), 9);
        Assert.Equal((double)RandomShape.Value01(8, 3), RandomShape.Evaluate(RandomMode.Smooth, 0.999999, 7, 3), 3);
    }
}
