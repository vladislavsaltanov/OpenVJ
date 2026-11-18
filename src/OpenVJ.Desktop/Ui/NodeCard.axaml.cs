using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One DAG card. The gear binds a command; the bypass square is a hand-drawn Border (the themed
/// ToggleButton/CheckBox paints the accent colour in :checked, which is not in the monochrome mockup), so its
/// click lands here and flips the view-model's single <see cref="NodeViewModel.Enabled"/> property.
/// </summary>
public sealed partial class NodeCard : UserControl
{
    public NodeCard() => InitializeComponent();

    private void OnBypassPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is NodeViewModel node)
            node.Enabled = !node.Enabled;

        e.Handled = true;
    }
}
