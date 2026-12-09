using OpenVJ.Desktop.Ui;
using Xunit;

namespace OpenVJ.Tests.Ui;

public sealed class CableGeometryTests
{
    [Fact]
    public void ForwardTangent_ClampsBetween28And180()
    {
        Assert.Equal(28.0, CableGeometry.ForwardTangent(4.0, 0.0), 4);
        Assert.Equal(180.0, CableGeometry.ForwardTangent(600.0, 200.0), 4);
        Assert.Equal(112.0, CableGeometry.ForwardTangent(200.0, 100.0), 4);
    }

    [Fact]
    public void ForwardControlCable_BuildsSingleSegmentWithAdaptiveTangents()
    {
        CableRoute route = CableGeometry.BuildRoute(100, 50, 220, 150, isControl: true);

        Assert.False(route.IsTwoSegment);
        double expectedT = CableGeometry.ForwardTangent(120, 100);
        Assert.Equal(100 + expectedT, route.First.C1.X, 4);
        Assert.Equal(50, route.First.C1.Y, 4);
        Assert.Equal(220 - expectedT, route.First.C2.X, 4);
        Assert.Equal(150, route.First.C2.Y, 4);

        CablePoint mid = CableGeometry.PointAt(route, 0.5);
        Assert.InRange(mid.X, 100, 220);
        Assert.InRange(mid.Y, 50, 150);
    }

    [Fact]
    public void BackwardControlCable_BuildsContinuousTwoSegmentDetourAroundCards()
    {
        CableRoute route = CableGeometry.BuildRoute(300, 100, 100, 110, isControl: true);

        Assert.True(route.IsTwoSegment);
        Assert.Equal(route.First.P3, route.Second.P0);
        // Small vertical delta pushes midpoint Y cleanly below the cards.
        Assert.True(Math.Abs(route.First.P3.Y - 105.0) >= 40.0);
        // Smooth U-turn elbows: C1 and C2 share the same rounded X overhang per end, and flat-horizontal through midpoint.
        Assert.Equal(route.First.C1.X, route.First.C2.X, 4);
        Assert.Equal(route.Second.C1.X, route.Second.C2.X, 4);
        Assert.True(route.First.C1.X > route.First.P0.X);
        Assert.True(route.Second.C2.X < route.Second.P3.X);
        Assert.Equal(route.First.P3.Y, route.First.C2.Y, 4);
        Assert.Equal(route.Second.P0.Y, route.Second.C1.Y, 4);

        CablePoint mid = CableGeometry.PointAt(route, 0.5);
        Assert.Equal(route.First.P3.X, mid.X, 4);
        Assert.Equal(route.First.P3.Y, mid.Y, 4);
        Assert.True(CableGeometry.DistanceTo(route, mid.X, mid.Y) < 1e-3);
    }

    [Fact]
    public void BackwardVideoCable_BuildsTwoSegmentDetourAroundCards()
    {
        CableRoute route = CableGeometry.BuildRoute(150, 240, 160, 80, isControl: false);

        Assert.True(route.IsTwoSegment);
        Assert.Equal(route.First.P3, route.Second.P0);
        // Small horizontal delta pushes midpoint X outside the card width.
        Assert.True(Math.Abs(route.First.P3.X - 155.0) >= 80.0);
        Assert.Equal(route.First.C1.Y, route.First.C2.Y, 4);
        Assert.Equal(route.Second.C1.Y, route.Second.C2.Y, 4);
        Assert.True(route.First.C1.Y > route.First.P0.Y);
        Assert.True(route.Second.C2.Y < route.Second.P3.Y);

        CablePoint mid = CableGeometry.PointAt(route, 0.5);
        Assert.True(CableGeometry.DistanceTo(route, mid.X, mid.Y) < 1e-3);
    }
}
