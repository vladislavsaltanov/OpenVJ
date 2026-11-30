using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenVJ.Desktop.Ui;

/// <summary>Parameter popover view: declared param rows plus the dynamic step-stack picker for <c>ctrl.combine</c>.</summary>
public sealed partial class NodeParamsPopup : UserControl
{
    public NodeParamsPopup() => InitializeComponent();

    private void OnAddCombineStepClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor || DataContext is not NodeParamsViewModel { CombineRack: { } rack })
            return;

        MenuFlyout flyout = new();
        for (int i = 0; i < rack.StepOptions.Count; i++)
        {
            CombineStepOption option = rack.StepOptions[i];
            MenuItem item = new() { Header = option.Title };
            item.Click += (_, _) => rack.AddStep(option.Op);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(anchor, showAtPointer: false);
    }
}
