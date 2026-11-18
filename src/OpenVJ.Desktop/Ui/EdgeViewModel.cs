namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One drawn cable in canvas coordinates plus the optional port label: the graph speaks ports 0..3, the merge
/// contract speaks inputs 1..4, and the mockup prints the contract number next to the head.
/// <para>
/// The endpoints are carried as ids, not only as geometry, because the canvas hit-tests a cable to insert an effect
/// into it and to draw the cable being dragged — both need to name the edge, not guess from coordinates.
/// </para>
/// </summary>
public sealed class EdgeViewModel
{
    /// <summary>Where along the cable the port label sits, as a fraction from the tail.</summary>
    private const double LabelPosition = 0.72;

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
        LabelX = x1 + (x2 - x1) * LabelPosition + 3;
        LabelY = y1 + (y2 - y1) * LabelPosition - 13;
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

    /// <summary>[Query] Shortest distance from a point to this cable, for a drop or a click near it.</summary>
    public double DistanceTo(double x, double y)
    {
        double dx = X2 - X1;
        double dy = Y2 - Y1;
        double lengthSquared = (dx * dx) + (dy * dy);
        if (lengthSquared <= double.Epsilon)
            return Math.Sqrt(((x - X1) * (x - X1)) + ((y - Y1) * (y - Y1)));

        // Clamped projection: the nearest point may be an endpoint, and a click past the head is still "this cable".
        double t = Math.Clamp((((x - X1) * dx) + ((y - Y1) * dy)) / lengthSquared, 0d, 1d);
        double px = X1 + (t * dx);
        double py = Y1 + (t * dy);
        return Math.Sqrt(((x - px) * (x - px)) + ((y - py) * (y - py)));
    }
}
