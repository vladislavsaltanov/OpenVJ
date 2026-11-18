using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Draws the scene cables: one thin line per edge plus a two-stroke arrow head at the consumer. The view models keep
/// plain numbers (<see cref="EdgeViewModel"/>), so the geometry maths lives in this control and nowhere else.
/// </summary>
public sealed class EdgeLayer : Avalonia.Controls.Control
{
    private static readonly IPen EdgePen = new Pen(new SolidColorBrush(Color.Parse("#5E5E5E")), 1.0);

    /// <summary>Arm length of the arrow head, in device-independent pixels.</summary>
    private const double ArrowArm = 4.0;

    public static readonly StyledProperty<IReadOnlyList<EdgeViewModel>?> EdgesProperty =
        AvaloniaProperty.Register<EdgeLayer, IReadOnlyList<EdgeViewModel>?>(nameof(Edges));

    static EdgeLayer() => AffectsRender<EdgeLayer>(EdgesProperty);

    public IReadOnlyList<EdgeViewModel>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        IReadOnlyList<EdgeViewModel>? edges = Edges;
        if (edges is null)
            return;

        for (int i = 0; i < edges.Count; i++)
        {
            EdgeViewModel edge = edges[i];
            Point tail = new(edge.X1, edge.Y1);
            Point head = new(edge.X2, edge.Y2);

            context.DrawLine(EdgePen, tail, head);
            context.DrawLine(EdgePen, new Point(head.X - ArrowArm, head.Y - ArrowArm), head);
            context.DrawLine(EdgePen, new Point(head.X + ArrowArm, head.Y - ArrowArm), head);
        }
    }
}
