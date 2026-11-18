using Avalonia.Controls;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Window layout view: the left viewport area with its mockup chrome and the 330 px right column. Everything it
/// shows comes from <see cref="ShellViewModel"/>; the only thing it hands out is the native viewport slot.
/// </summary>
public sealed partial class Shell : UserControl
{
    public Shell() => InitializeComponent();

    /// <summary>
    /// The GPU viewport host inside this layout. The window owns the session and wires it to this control, so the
    /// shell XAML never names a backend type.
    /// </summary>
    public ViewportHost? ViewportHost => this.FindControl<ViewportHost>("Viewport");
}
