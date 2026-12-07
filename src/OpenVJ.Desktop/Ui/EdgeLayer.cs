using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Draws cubic Bezier scene cables: solid monochrome vertical video cables and dashed cyan/amber horizontal
/// control cables, with hover, selection, and live drag-wiring highlights.
/// </summary>
public sealed class EdgeLayer : Avalonia.Controls.Control
{
    private static readonly IBrush CasingBrush = new SolidColorBrush(Color.Parse("#C8080808"));
    private static readonly IBrush DimmedCasingBrush = new SolidColorBrush(Color.Parse("#78080808"));
    private static readonly IPen VideoCasingPen = new Pen(CasingBrush, 4.4, lineCap: PenLineCap.Round);
    private static readonly IPen VideoActiveCasingPen = new Pen(CasingBrush, 5.2, lineCap: PenLineCap.Round);
    private static readonly IPen VideoDimmedCasingPen = new Pen(DimmedCasingBrush, 3.6, lineCap: PenLineCap.Round);
    private static readonly IPen SpectrumCasingPen = new Pen(CasingBrush, 4.0, lineCap: PenLineCap.Round);
    private static readonly IPen ScalarCasingPen = new Pen(CasingBrush, 3.6, lineCap: PenLineCap.Round);
    private static readonly IPen ControlDimmedCasingPen = new Pen(DimmedCasingBrush, 3.0, lineCap: PenLineCap.Round);

    private static readonly IPen EdgePen = new Pen(new SolidColorBrush(Color.Parse("#868686")), 2.2, lineCap: PenLineCap.Round);
    private static readonly IPen EdgeDimmedPen = new Pen(new SolidColorBrush(Color.Parse("#44868686")), 1.6, lineCap: PenLineCap.Round);
    private static readonly IPen HoveredPen = new Pen(new SolidColorBrush(Color.Parse("#B8C8D8")), 2.7, lineCap: PenLineCap.Round);
    private static readonly IPen SelectedPen = new Pen(new SolidColorBrush(Color.Parse("#EFEFEF")), 3.0, lineCap: PenLineCap.Round);
    private static readonly IPen PendingPen = new Pen(new SolidColorBrush(Color.Parse("#E8E8E8")), 2.2, lineCap: PenLineCap.Round);
    private static readonly IPen PendingInvalidPen = new Pen(new SolidColorBrush(Color.Parse("#D05A5A")), 2.4, lineCap: PenLineCap.Round);

    private static readonly DashStyle ControlDash = new([5.0, 4.5], 0.0);
    private static readonly IPen ControlScalarPen = new Pen(new SolidColorBrush(Color.Parse("#4FD1C5")), 1.6, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlSpectrumPen = new Pen(new SolidColorBrush(Color.Parse("#E2B74F")), 2.0, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlDimmedPen = new Pen(new SolidColorBrush(Color.Parse("#4D4FD1C5")), 1.2, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlSpectrumDimmedPen = new Pen(new SolidColorBrush(Color.Parse("#4DE2B74F")), 1.4, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlBypassedPen = new Pen(new SolidColorBrush(Color.Parse("#4A5656")), 1.2, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlHoveredPen = new Pen(new SolidColorBrush(Color.Parse("#8EF2E8")), 2.1, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlSpectrumHoveredPen = new Pen(new SolidColorBrush(Color.Parse("#F6D46B")), 2.5, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlSelectedPen = new Pen(new SolidColorBrush(Color.Parse("#F5E88E")), 2.5, ControlDash, PenLineCap.Round);
    private static readonly IPen ControlPendingPen = new Pen(new SolidColorBrush(Color.Parse("#7DE8DC")), 1.8, ControlDash, PenLineCap.Round);

    private static readonly IPen ArrowVideoPen = new Pen(new SolidColorBrush(Color.Parse("#9A9A9A")), 1.6, lineCap: PenLineCap.Round);
    private static readonly IPen ArrowVideoActivePen = new Pen(new SolidColorBrush(Color.Parse("#EFEFEF")), 1.8, lineCap: PenLineCap.Round);
    private static readonly IPen ArrowScalarPen = new Pen(new SolidColorBrush(Color.Parse("#4FD1C5")), 1.6, lineCap: PenLineCap.Round);
    private static readonly IPen ArrowSpectrumPen = new Pen(new SolidColorBrush(Color.Parse("#E2B74F")), 1.7, lineCap: PenLineCap.Round);
    private static readonly IPen ArrowSelectedPen = new Pen(new SolidColorBrush(Color.Parse("#F5E88E")), 1.8, lineCap: PenLineCap.Round);
    private static readonly IPen ArrowDimmedPen = new Pen(new SolidColorBrush(Color.Parse("#50868686")), 1.3, lineCap: PenLineCap.Round);

    private const double ArrowArm = 4.0;

    public static readonly StyledProperty<IReadOnlyList<EdgeViewModel>?> EdgesProperty =
        AvaloniaProperty.Register<EdgeLayer, IReadOnlyList<EdgeViewModel>?>(nameof(Edges));

    public static readonly StyledProperty<EdgeViewModel?> SelectedEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(SelectedEdge));

    public static readonly StyledProperty<EdgeViewModel?> HoveredEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(HoveredEdge));

    public static readonly StyledProperty<EdgeViewModel?> PendingEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(PendingEdge));

    public static readonly StyledProperty<bool> PendingInvalidProperty =
        AvaloniaProperty.Register<EdgeLayer, bool>(nameof(PendingInvalid));

    public static readonly StyledProperty<string?> ActiveNodeIdProperty =
        AvaloniaProperty.Register<EdgeLayer, string?>(nameof(ActiveNodeId));

    static EdgeLayer() => AffectsRender<EdgeLayer>(
        EdgesProperty, SelectedEdgeProperty, HoveredEdgeProperty, PendingEdgeProperty, PendingInvalidProperty, ActiveNodeIdProperty);

    public IReadOnlyList<EdgeViewModel>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    public EdgeViewModel? SelectedEdge
    {
        get => GetValue(SelectedEdgeProperty);
        set => SetValue(SelectedEdgeProperty, value);
    }

    public EdgeViewModel? HoveredEdge
    {
        get => GetValue(HoveredEdgeProperty);
        set => SetValue(HoveredEdgeProperty, value);
    }

    public EdgeViewModel? PendingEdge
    {
        get => GetValue(PendingEdgeProperty);
        set => SetValue(PendingEdgeProperty, value);
    }

    public bool PendingInvalid
    {
        get => GetValue(PendingInvalidProperty);
        set => SetValue(PendingInvalidProperty, value);
    }

    public string? ActiveNodeId
    {
        get => GetValue(ActiveNodeIdProperty);
        set => SetValue(ActiveNodeIdProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        IReadOnlyList<EdgeViewModel>? edges = Edges;
        EdgeViewModel? selected = SelectedEdge;
        EdgeViewModel? hovered = HoveredEdge;
        string? activeNodeId = ActiveNodeId;

        if (edges is not null)
        {
            // Draw dimmed/background cables first, then highlighted/selected/hovered cables on top so crossings stay legible.
            for (int i = 0; i < edges.Count; i++)
            {
                EdgeViewModel edge = edges[i];
                if (IsEmphasized(edge, selected, hovered, activeNodeId))
                    continue;
                (IPen casing, IPen stroke) = SelectPens(edge, selected, hovered, activeNodeId);
                DrawCable(context, edge, casing, stroke, arrow: true);
            }

            for (int i = 0; i < edges.Count; i++)
            {
                EdgeViewModel edge = edges[i];
                if (!IsEmphasized(edge, selected, hovered, activeNodeId))
                    continue;
                (IPen casing, IPen stroke) = SelectPens(edge, selected, hovered, activeNodeId);
                DrawCable(context, edge, casing, stroke, arrow: true);
            }
        }

        if (PendingEdge is { } pending)
        {
            IPen pendingPen = PendingInvalid
                ? PendingInvalidPen
                : (pending.IsControl ? ControlPendingPen : PendingPen);
            IPen pendingCasing = pending.IsControl ? ScalarCasingPen : VideoCasingPen;
            DrawCable(context, pending, pendingCasing, pendingPen, arrow: false);
        }
    }

    private static bool IsEmphasized(EdgeViewModel edge, EdgeViewModel? selected, EdgeViewModel? hovered, string? activeNodeId)
    {
        if (edge.SameConnection(selected) || edge.SameConnection(hovered))
            return true;
        if (string.IsNullOrEmpty(activeNodeId))
            return false;

        return string.Equals(edge.FromId, activeNodeId, StringComparison.Ordinal)
            || string.Equals(edge.ToId, activeNodeId, StringComparison.Ordinal);
    }

    private static (IPen Casing, IPen Stroke) SelectPens(
        EdgeViewModel edge, EdgeViewModel? selected, EdgeViewModel? hovered, string? activeNodeId)
    {
        bool hasActiveNode = !string.IsNullOrEmpty(activeNodeId);
        bool touchesActive = hasActiveNode
            && (string.Equals(edge.FromId, activeNodeId, StringComparison.Ordinal)
                || string.Equals(edge.ToId, activeNodeId, StringComparison.Ordinal));

        if (!edge.IsControl)
        {
            if (edge.SameConnection(selected))
                return (VideoActiveCasingPen, SelectedPen);
            if (edge.SameConnection(hovered) || touchesActive)
                return (VideoActiveCasingPen, HoveredPen);
            if (hasActiveNode)
                return (VideoDimmedCasingPen, EdgeDimmedPen);

            return (VideoCasingPen, EdgePen);
        }

        if (edge.SameConnection(selected))
            return (edge.SignalKind == PortKind.Spectrum ? SpectrumCasingPen : ScalarCasingPen, ControlSelectedPen);
        if (edge.SameConnection(hovered) || (touchesActive && !edge.Bypass))
        {
            return edge.SignalKind == PortKind.Spectrum
                ? (SpectrumCasingPen, ControlSpectrumHoveredPen)
                : (ScalarCasingPen, ControlHoveredPen);
        }
        if (edge.Bypass)
            return (ControlDimmedCasingPen, ControlBypassedPen);
        if (hasActiveNode && !touchesActive)
        {
            return edge.SignalKind == PortKind.Spectrum
                ? (ControlDimmedCasingPen, ControlSpectrumDimmedPen)
                : (ControlDimmedCasingPen, ControlDimmedPen);
        }

        return edge.SignalKind == PortKind.Spectrum
            ? (SpectrumCasingPen, ControlSpectrumPen)
            : (ScalarCasingPen, ControlScalarPen);
    }

    private static void DrawCable(DrawingContext context, EdgeViewModel edge, IPen casing, IPen pen, bool arrow)
    {
        CableRoute route = edge.Route;
        Point head = new(edge.X2, edge.Y2);

        StreamGeometry geometry = new();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(new Point(route.First.P0.X, route.First.P0.Y), isFilled: false);
            g.CubicBezierTo(
                new Point(route.First.C1.X, route.First.C1.Y),
                new Point(route.First.C2.X, route.First.C2.Y),
                new Point(route.First.P3.X, route.First.P3.Y));
            if (route.IsTwoSegment)
            {
                g.CubicBezierTo(
                    new Point(route.Second.C1.X, route.Second.C1.Y),
                    new Point(route.Second.C2.X, route.Second.C2.Y),
                    new Point(route.Second.P3.X, route.Second.P3.Y));
            }
            g.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, casing, geometry);
        context.DrawGeometry(null, pen, geometry);
        if (!arrow)
            return;

        IPen arrowPen = SelectArrowPen(edge, pen);
        if (edge.IsControl)
        {
            Point tip = new(head.X - 4.0, head.Y);
            context.DrawLine(arrowPen, new Point(tip.X - ArrowArm, tip.Y - ArrowArm), tip);
            context.DrawLine(arrowPen, new Point(tip.X - ArrowArm, tip.Y + ArrowArm), tip);
            return;
        }

        Point vTip = new(head.X, head.Y - 4.0);
        context.DrawLine(arrowPen, new Point(vTip.X - ArrowArm, vTip.Y - ArrowArm), vTip);
        context.DrawLine(arrowPen, new Point(vTip.X + ArrowArm, vTip.Y - ArrowArm), vTip);
    }

    private static IPen SelectArrowPen(EdgeViewModel edge, IPen strokePen)
    {
        if (ReferenceEquals(strokePen, ControlSelectedPen))
            return ArrowSelectedPen;
        if (ReferenceEquals(strokePen, SelectedPen) || ReferenceEquals(strokePen, HoveredPen))
            return ArrowVideoActivePen;
        if (ReferenceEquals(strokePen, EdgeDimmedPen)
            || ReferenceEquals(strokePen, ControlDimmedPen)
            || ReferenceEquals(strokePen, ControlSpectrumDimmedPen)
            || ReferenceEquals(strokePen, ControlBypassedPen))
        {
            return ArrowDimmedPen;
        }

        return edge.IsControl
            ? (edge.SignalKind == PortKind.Spectrum ? ArrowSpectrumPen : ArrowScalarPen)
            : ArrowVideoPen;
    }
}
