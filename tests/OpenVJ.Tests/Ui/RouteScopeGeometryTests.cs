using Avalonia;
using OpenVJ.Desktop.Ui;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Scope geometry: samples spread across the padded width, 0 sits on the baseline and 1 on the top,
/// and a missing value never produces a NaN point (one bad sample must not blank the whole trace).
/// </summary>
public sealed class RouteScopeGeometryTests
{
    [Fact]
    public void SamplesSpreadAcrossThePaddedWidth()
    {
        Assert.Equal(new Point(5, 20), RouteScope.SamplePoint(0, 5, 0.5, 100, 40, 5));
        Assert.Equal(new Point(95, 20), RouteScope.SamplePoint(4, 5, 0.5, 100, 40, 5));
    }

    [Fact]
    public void ZeroSitsOnTheBaselineAndOneAtTheTop()
    {
        Assert.Equal(35, RouteScope.SamplePoint(0, 2, 0, 100, 40, 5).Y);
        Assert.Equal(5, RouteScope.SamplePoint(0, 2, 1, 100, 40, 5).Y);
    }

    [Fact]
    public void SingleSampleStartsAtTheLeftEdge()
        => Assert.Equal(5, RouteScope.SamplePoint(0, 1, 0.5, 100, 40, 5).X);

    [Fact]
    public void NaNValueFallsBackToTheBaseline()
        => Assert.Equal(35, RouteScope.SamplePoint(3, 5, double.NaN, 100, 40, 5).Y);

    [Fact]
    public void EmptyListHasNoPoints()
        => Assert.Empty(RouteScope.BuildPoints([], 100, 40, 5));
}
