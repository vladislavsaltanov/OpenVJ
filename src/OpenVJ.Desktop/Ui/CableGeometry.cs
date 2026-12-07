namespace OpenVJ.Desktop.Ui;

/// <summary>2D point in canvas scene coordinates.</summary>
public readonly record struct CablePoint(double X, double Y);

/// <summary>One cubic Bezier segment from <see cref="P0"/> to <see cref="P3"/>.</summary>
public readonly record struct CubicSegment(CablePoint P0, CablePoint C1, CablePoint C2, CablePoint P3);

/// <summary>One- or two-segment cubic Bezier cable geometry with continuous tangents at the midpoint.</summary>
public readonly record struct CableRoute(bool IsTwoSegment, CubicSegment First, CubicSegment Second);

/// <summary>
/// Pure cable curve geometry and hit-testing: adaptive forward tangents, smooth 2-segment detours for
/// backward connections (<c>dx &lt; 0</c> on control cables, <c>dy &lt; 0</c> on video cables), and polyline distance.
/// </summary>
public static class CableGeometry
{
    public const double MinForwardTangent = 28.0;
    public const double MaxForwardTangent = 180.0;
    private const int HitSamplesPerSegment = 16;

    /// <summary>[Query] Adaptive forward tangent length clamped to [28, 180] px.</summary>
    public static double ForwardTangent(double mainDelta, double crossDelta)
        => Math.Clamp((mainDelta * 0.5) + (Math.Abs(crossDelta) * 0.12), MinForwardTangent, MaxForwardTangent);

    /// <summary>[Query] Builds a 1-segment forward curve or 2-segment backward detour for a cable.</summary>
    public static CableRoute BuildRoute(double x1, double y1, double x2, double y2, bool isControl)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        CablePoint start = new(x1, y1);
        CablePoint end = new(x2, y2);

        if (isControl)
        {
            if (dx >= 0.0)
            {
                double t = ForwardTangent(dx, dy);
                CubicSegment seg = new(start, new CablePoint(x1 + t, y1), new CablePoint(x2 - t, y2), end);
                return new CableRoute(false, seg, default);
            }

            double midX = (x1 + x2) * 0.5;
            double midY = Math.Abs(dy) >= 84.0
                ? (y1 + y2) * 0.5
                : (y1 <= y2 ? Math.Max(y1, y2) + 42.0 : Math.Min(y1, y2) - 42.0);
            double verticalSpan = Math.Max(Math.Abs(midY - y1), Math.Abs(y2 - midY));
            double bulge = Math.Clamp(verticalSpan * 0.42, 22.0, 40.0);
            // Compensate for the negative dx pull toward midX so both U-turns form smooth rounded elbows without fishhooks.
            double r = Math.Clamp((bulge / 0.75) + (Math.Abs(dx) / 12.0), 32.0, 120.0);
            CablePoint mid = new(midX, midY);

            CubicSegment first = new(start, new CablePoint(x1 + r, y1), new CablePoint(x1 + r, midY), mid);
            CubicSegment second = new(mid, new CablePoint(x2 - r, midY), new CablePoint(x2 - r, y2), end);
            return new CableRoute(true, first, second);
        }

        if (dy >= 0.0)
        {
            double t = ForwardTangent(dy, dx);
            CubicSegment seg = new(start, new CablePoint(x1, y1 + t), new CablePoint(x2, y2 - t), end);
            return new CableRoute(false, seg, default);
        }

        double vMidY = (y1 + y2) * 0.5;
        double vMidX = Math.Abs(dx) >= 120.0
            ? (x1 + x2) * 0.5
            : (x1 <= x2 ? Math.Max(x1, x2) + 92.0 : Math.Min(x1, x2) - 92.0);
        double hSpan = Math.Max(Math.Abs(vMidX - x1), Math.Abs(x2 - vMidX));
        double vBulge = Math.Clamp(hSpan * 0.42, 24.0, 48.0);
        double vr = Math.Clamp((vBulge / 0.75) + (Math.Abs(dy) / 12.0), 34.0, 120.0);
        CablePoint vMid = new(vMidX, vMidY);

        CubicSegment vFirst = new(start, new CablePoint(x1, y1 + vr), new CablePoint(vMidX, y1 + vr), vMid);
        CubicSegment vSecond = new(vMid, new CablePoint(vMidX, y2 - vr), new CablePoint(x2, y2 - vr), end);
        return new CableRoute(true, vFirst, vSecond);
    }

    /// <summary>[Query] Evaluates a point along <paramref name="route"/> for <paramref name="t"/> in [0, 1].</summary>
    public static CablePoint PointAt(in CableRoute route, double t)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        if (!route.IsTwoSegment)
            return EvalCubic(route.First, clamped);

        if (clamped < 0.5)
            return EvalCubic(route.First, clamped * 2.0);

        return EvalCubic(route.Second, (clamped - 0.5) * 2.0);
    }

    /// <summary>[Query] Minimum Euclidean distance from (<paramref name="px"/>, <paramref name="py"/>) to <paramref name="route"/>.</summary>
    public static double DistanceTo(in CableRoute route, double px, double py, int samplesPerSegment = HitSamplesPerSegment)
    {
        double bestSq = DistanceToSegmentRangeSquared(route.First, px, py, samplesPerSegment);
        if (route.IsTwoSegment)
        {
            double secondSq = DistanceToSegmentRangeSquared(route.Second, px, py, samplesPerSegment);
            if (secondSq < bestSq)
                bestSq = secondSq;
        }

        return Math.Sqrt(bestSq);
    }

    private static CablePoint EvalCubic(in CubicSegment seg, double t)
    {
        double u = 1.0 - t;
        double u2 = u * u;
        double t2 = t * t;
        double b0 = u2 * u;
        double b1 = 3.0 * u2 * t;
        double b2 = 3.0 * u * t2;
        double b3 = t2 * t;

        return new CablePoint(
            (b0 * seg.P0.X) + (b1 * seg.C1.X) + (b2 * seg.C2.X) + (b3 * seg.P3.X),
            (b0 * seg.P0.Y) + (b1 * seg.C1.Y) + (b2 * seg.C2.Y) + (b3 * seg.P3.Y));
    }

    private static double DistanceToSegmentRangeSquared(in CubicSegment seg, double px, double py, int steps)
    {
        double bestSq = double.PositiveInfinity;
        CablePoint prev = seg.P0;
        for (int s = 1; s <= steps; s++)
        {
            CablePoint curr = EvalCubic(in seg, (double)s / steps);
            double dSq = DistanceToLineSegmentSquared(px, py, prev.X, prev.Y, curr.X, curr.Y);
            if (dSq < bestSq)
                bestSq = dSq;
            prev = curr;
        }

        return bestSq;
    }

    private static double DistanceToLineSegmentSquared(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double lenSq = (dx * dx) + (dy * dy);
        if (lenSq <= double.Epsilon)
            return ((px - x1) * (px - x1)) + ((py - y1) * (py - y1));

        double t = Math.Clamp((((px - x1) * dx) + ((py - y1) * dy)) / lenSq, 0.0, 1.0);
        double qx = x1 + (t * dx);
        double qy = y1 + (t * dy);
        return ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
    }
}
