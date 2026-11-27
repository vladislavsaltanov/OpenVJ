using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Window layout view: the left viewport area with its mockup chrome and the 330 px right column. Everything it
/// shows comes from <see cref="ShellViewModel"/>; the only thing it hands out is the native viewport slot.
/// </summary>
public sealed partial class Shell : UserControl
{
    public Shell()
    {
        InitializeComponent();

        Slider? slider = this.FindControl<Slider>("VideoTimelineSlider");
        if (slider is not null)
        {
            // Tunnel with handledEventsToo=true because Slider's internal Track/Thumb marks pointer events handled.
            slider.AddHandler(PointerPressedEvent, OnVideoSliderPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(PointerReleasedEvent, OnVideoSliderReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.PointerCaptureLost += OnVideoSliderCaptureLost;
        }
    }

    /// <summary>
    /// The GPU viewport host inside this layout. The window owns the session and wires it to this control, so the
    /// shell XAML never names a backend type.
    /// </summary>
    public ViewportHost? ViewportHost => this.FindControl<ViewportHost>("Viewport");

    private void OnVideoSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is ShellViewModel vm)
            vm.BeginVideoScrub();
    }

    private void OnVideoSliderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is ShellViewModel vm)
            vm.EndVideoScrub();
    }

    private void OnVideoSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (DataContext is ShellViewModel vm)
            vm.EndVideoScrub();
    }
}
