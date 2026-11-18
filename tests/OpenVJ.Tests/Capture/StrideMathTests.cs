using OpenVJ.Core.Capture;
using Xunit;

namespace OpenVJ.Tests.Capture;

/// <summary>
/// Plane geometry checks (step-3 §7): camera buffers pad rows (stride &gt; width), so the copy boxes must stop at
/// the tight plane and never carry padding into the sampled texture.
/// </summary>
public sealed class StrideMathTests
{
    [Fact]
    public void PlaneExtent_Nv12ChromaIsHalfRateOnBothAxes()
    {
        Assert.Equal((1920, 1080), StrideMath.PlaneExtent(1920, 1080, Nv12Plane.Luma));
        Assert.Equal((960, 540), StrideMath.PlaneExtent(1920, 1080, Nv12Plane.Chroma));
    }

    [Fact]
    public void PlaneExtent_NonPositiveFrame_IsEmpty()
        => Assert.Equal((0, 0), StrideMath.PlaneExtent(0, 720, Nv12Plane.Luma));

    [Fact]
    public void IntersectBox_PaddedSource_ClipsToTightTarget()
    {
        // 2048x1088 camera buffer for a 1920x1080 mode: only the overlapping plane pixels may be copied.
        PlaneBox box = StrideMath.IntersectBox(2048, 1088, 1920, 1080);

        Assert.Equal(new PlaneBox(0, 0, 1920, 1080), box);
        Assert.False(box.IsEmpty);
        Assert.Equal(1920, box.Width);
        Assert.Equal(1080, box.Height);
    }

    [Fact]
    public void IntersectBox_ChromaPlane_ClipsToQuarterOfTheFramePixels()
    {
        (int width, int height) = StrideMath.PlaneExtent(1920, 1080, Nv12Plane.Chroma);

        PlaneBox box = StrideMath.IntersectBox(960 + 64, 540 + 8, width, height);

        Assert.Equal(new PlaneBox(0, 0, 960, 540), box);
    }

    [Fact]
    public void IntersectBox_NoOverlap_IsEmpty()
    {
        Assert.True(StrideMath.IntersectBox(0, 0, 1920, 1080).IsEmpty);
        Assert.True(StrideMath.IntersectBox(-4, 100, 1920, 1080).IsEmpty);
    }

    [Fact]
    public void TightRowPitch_Plane0R8AndPlane1R8G8ShareTheLumaRowPitch()
    {
        Assert.Equal(1920, StrideMath.TightRowPitch(1920, 1)); // plane 0 -> R8
        Assert.Equal(1920, StrideMath.TightRowPitch(960, 2));  // plane 1 -> R8G8 at half width
        Assert.Equal(0, StrideMath.TightRowPitch(-8, 1));
    }

    [Fact]
    public void HasRowPadding_DetectsOnlyPaddedStrides()
    {
        Assert.True(StrideMath.HasRowPadding(1920, 1, 2048));
        Assert.False(StrideMath.HasRowPadding(1920, 1, 1920));
        Assert.False(StrideMath.HasRowPadding(0, 1, 0));
    }

    [Fact]
    public void Subresource_LumaIsZeroChromaIsOne()
    {
        Assert.Equal(0, StrideMath.Subresource(Nv12Plane.Luma));
        Assert.Equal(1, StrideMath.Subresource(Nv12Plane.Chroma));
        Assert.Equal(StrideMath.LumaSubresource, StrideMath.Subresource(Nv12Plane.Luma));
        Assert.Equal(StrideMath.ChromaSubresource, StrideMath.Subresource(Nv12Plane.Chroma));
    }
}
