namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One drawn cubic Bezier cable in canvas coordinates plus the optional port label: the graph speaks ports 0..3,
/// the merge contract speaks inputs 1..4, and the mockup prints the contract number next to the head.
/// </summary>
public sealed class EdgeViewModel
{
    private const double LabelPosition = 0.78;
    private const int HitSampleSteps = 16;

    public EdgeViewModel(double x1, double y1, double x2, double y2, string? label = null,
        string fromId = "", string toId = "", int toPort = 0)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        Label = label ?? string.Empty;
        FromId = fromId;
        ToId = toId;
        ToPort = toPort;
        (double lx, double ly) = PointAt(LabelPosition);
        LabelX = lx + 4;
        LabelY = ly - 12;
    }

    public double X1 { get; }

    public double Y1 { get; }

    public double X2 { get; }

    public double Y2 { get; }

    public string Label { get; }

    public bool HasLabel => Label.Length > 0;

    public double LabelX { get; }

    public double LabelY { get; }

    /// <summary>Producer instance id; empty only for a cable drawn mid-drag that is not wired yet.</summary>
    public string FromId { get; }

    public string ToId { get; }

    public int ToPort { get; }

    /// <summary>[Query] Vertical cubic Bezier control-point offset for smooth S-curve cables.</summary>
    public double ControlOffsetY => Math.Max(24.0, Math.Abs(Y2 - Y1) * 0.45);

    /// <summary>[Query] Evaluates a point along the cubic Bezier cable for <paramref name="t"/> in [0, 1].</summary>
    public (double X, double Y) PointAt(double t)
    {
        double u = 1.0 - t;
        double cy1 = Y1 + ControlOffsetY;
        double cy2 = Y2 - ControlOffsetY;
        double u2 = u * u;
        double t2 = t * t;
        double x = (u2 * u * X1) + (3.0 * u2 * t * X1) + (3.0 * u * t2 * X2) + (t2 * t * X2);
        double y = (u2 * u * Y1) + (3.0 * u2 * t * cy1) + (3.0 * u * t2 * cy2) + (t2 * t * Y2);
        return (x, y);
    }

    /// <summary>[Query] Shortest distance from a point to this Bezier cable, for drop-on-cable or click-to-cut.</summary>
    public double DistanceTo(double x, double y)
    {
        double bestSq = double.PositiveInfinity;
        (double prevX, double prevY) = (X1, Y1);
        for (int s = 1; s <= HitSampleSteps; s++)
        {
            double t = (double)s / HitSampleSteps;
            (double currX, double currY) = PointAt(t);
            double dSq = DistanceToSegmentSquared(x, y, prevX, prevY, currX, currY);
            if (dSq < bestSq)
                bestSq = dSq;
            prevX = currX;
            prevY = currY;
        }

        return Math.Sqrt(bestSq);
    }

    public bool SameConnection(EdgeViewModel? other)
        => other is not null
            && ToPort == other.ToPort
            && string.Equals(FromId, other.FromId, StringComparison.Ordinal)
            && string.Equals(ToId, other.ToId, StringComparison.Ordinal);

    private static double DistanceToSegmentSquared(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double lenSq = (dx * dx) + (dy * dy);
        if (lenSq <= double.Epsilon)
            return ((px - x1) * (px - x1)) + ((py - y1) * (py - y1));

        double t = Math.Clamp((((px - x1) * dx) + ((py - y1) * dy)) / lenSq, 0d, 1d);
        double qx = x1 + (t * dx);
        double qy = y1 + (t * dy);
        return ((px - qx) * (px - qx)) + ((py - qy) * (py - qy));
    }
}
