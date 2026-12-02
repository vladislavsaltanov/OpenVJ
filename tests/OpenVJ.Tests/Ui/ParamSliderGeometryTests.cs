using OpenVJ.Desktop.Ui;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// The custom slider's track maths: values map into the inset track, round-trip through the pointer
/// position, and clamp at both ends. Pinned headlessly so the band cannot drift off the thumb.
/// </summary>
public sealed class ParamSliderGeometryTests
{
    [Fact]
    public void ValueMapsIntoTheInsetTrack()
    {
        Assert.Equal(4.5, ParamSlider.ValueToX(0, 0, 1, 200), 5);
        Assert.Equal(195.5, ParamSlider.ValueToX(1, 0, 1, 200), 5);
        Assert.Equal(100, ParamSlider.ValueToX(0.5, 0, 1, 200), 5);
    }

    [Fact]
    public void BandEdgesAreHitOnlyNearTheTicks()
    {
        Assert.Equal(-1, ParamSlider.HitBandEdge(60, 60, 140, 6));
        Assert.Equal(1, ParamSlider.HitBandEdge(140, 60, 140, 6));
        Assert.Equal(0, ParamSlider.HitBandEdge(100, 60, 140, 6));
        Assert.Equal(0, ParamSlider.HitBandEdge(double.NaN, 60, 140, 6));
    }

    [Fact]
    public void ThumbWinsOverBandEdgeAtTheSamePixel()
    {
        Assert.True(ParamSlider.PrefersValue(100, 100, 6));
        Assert.True(ParamSlider.PrefersValue(105, 100, 6));
        Assert.False(ParamSlider.PrefersValue(60, 100, 6));
    }

    [Fact]
    public void ValueAndPositionRoundTrip()
    {
        foreach (double value in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
        {
            double x = ParamSlider.ValueToX(value, 0, 1, 320);
            Assert.Equal(value, ParamSlider.XToValue(x, 0, 1, 320), 9);
        }
    }

    [Fact]
    public void PointerOutsideTheTrackClampsToTheEnds()
    {
        Assert.Equal(0, ParamSlider.XToValue(-50, 0, 1, 200), 5);
        Assert.Equal(1, ParamSlider.XToValue(500, 0, 1, 200), 5);
    }

    [Fact]
    public void NaNHasNoPosition()
        => Assert.True(double.IsNaN(ParamSlider.ValueToX(double.NaN, 0, 1, 200)));

    [Fact]
    public void DegenerateRangeCollapsesToTheMinimum()
        => Assert.Equal(1, ParamSlider.XToValue(50, 1, 1, 200), 5);
}
