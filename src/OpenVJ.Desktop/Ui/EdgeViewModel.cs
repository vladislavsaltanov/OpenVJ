namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One drawn cable in canvas coordinates plus the optional port label: the graph speaks ports 0..3, the merge
/// contract speaks inputs 1..4, and the mockup prints the contract number next to the head.
/// </summary>
public sealed class EdgeViewModel
{
    /// <summary>Where along the cable the port label sits, as a fraction from the tail.</summary>
    private const double LabelPosition = 0.72;

    public EdgeViewModel(double x1, double y1, double x2, double y2, string? label = null)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        Label = label ?? string.Empty;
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
}
