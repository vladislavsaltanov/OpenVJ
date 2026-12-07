using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One drawn cubic Bezier cable in canvas coordinates (either a vertical video stream cable or a horizontal
/// dashed control/signal cable) plus an optional port/parameter label.
/// </summary>
public sealed class EdgeViewModel
{
    private const double LabelPosition = 0.72;

    public EdgeViewModel(double x1, double y1, double x2, double y2, string? label = null,
        string fromId = "", string toId = "", int toPort = 0,
        bool isControl = false, string fromPortId = "", string toTargetId = "", int targetComponent = 0,
        PortKind signalKind = PortKind.Video, bool bypass = false,
        double labelT = LabelPosition, double labelOffsetY = 0d)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        Label = label ?? string.Empty;
        FromId = fromId;
        ToId = toId;
        ToPort = toPort;
        IsControl = isControl;
        FromPortId = fromPortId;
        ToTargetId = toTargetId;
        TargetComponent = targetComponent;
        SignalKind = signalKind;
        Bypass = bypass;
        Route = CableGeometry.BuildRoute(x1, y1, x2, y2, isControl);
        double effectiveLabelT = Route.IsTwoSegment ? 0.5 + (labelT - LabelPosition) * 0.35 : labelT;
        (double lx, double ly) = PointAt(effectiveLabelT);
        LabelX = lx + (isControl ? -10 : 4);
        LabelY = ly - (Route.IsTwoSegment ? 14 : 12) + labelOffsetY;
    }

    public double X1 { get; }

    public double Y1 { get; }

    public double X2 { get; }

    public double Y2 { get; }

    public CableRoute Route { get; }

    public string Label { get; }

    public bool HasLabel => Label.Length > 0;

    public double LabelX { get; }

    public double LabelY { get; }

    /// <summary>Producer instance id; empty only for a cable drawn mid-drag that is not wired yet.</summary>
    public string FromId { get; }

    public string ToId { get; }

    public int ToPort { get; }

    public bool IsControl { get; }

    public string FromPortId { get; }

    public string ToTargetId { get; }

    public int TargetComponent { get; }

    public PortKind SignalKind { get; }

    public bool Bypass { get; }

    /// <summary>[Query] Vertical adaptive Bezier tangent offset for video cables.</summary>
    public double ControlOffsetY => CableGeometry.ForwardTangent(Math.Max(0.0, Y2 - Y1), X2 - X1);

    /// <summary>[Query] Horizontal adaptive Bezier tangent offset for side-wired control cables.</summary>
    public double ControlOffsetX => CableGeometry.ForwardTangent(Math.Max(0.0, X2 - X1), Y2 - Y1);

    /// <summary>[Query] Evaluates a point along the cable route for <paramref name="t"/> in [0, 1].</summary>
    public (double X, double Y) PointAt(double t)
    {
        CablePoint pt = CableGeometry.PointAt(Route, t);
        return (pt.X, pt.Y);
    }

    /// <summary>[Query] Shortest distance from a point to this cable, for drop-on-cable, click-to-edit, or click-to-cut.</summary>
    public double DistanceTo(double x, double y) => CableGeometry.DistanceTo(Route, x, y);

    public bool SameConnection(EdgeViewModel? other)
    {
        if (other is null || IsControl != other.IsControl)
            return false;

        if (IsControl)
        {
            return TargetComponent == other.TargetComponent
                && string.Equals(FromId, other.FromId, StringComparison.Ordinal)
                && string.Equals(FromPortId, other.FromPortId, StringComparison.Ordinal)
                && string.Equals(ToId, other.ToId, StringComparison.Ordinal)
                && string.Equals(ToTargetId, other.ToTargetId, StringComparison.Ordinal);
        }

        return ToPort == other.ToPort
            && string.Equals(FromId, other.FromId, StringComparison.Ordinal)
            && string.Equals(ToId, other.ToId, StringComparison.Ordinal);
    }
}
