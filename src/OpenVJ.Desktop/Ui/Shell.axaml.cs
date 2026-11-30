using System.ComponentModel;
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
    private GridLength _savedPaletteHeight = new(0.38, GridUnitType.Star);
    private ShellViewModel? _attachedShell;

    public Shell()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        Slider? slider = this.FindControl<Slider>("VideoTimelineSlider");
        if (slider is not null)
        {
            // Tunnel with handledEventsToo=true because Slider's internal Track/Thumb marks pointer events handled.
            slider.AddHandler(PointerPressedEvent, OnVideoSliderPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(PointerReleasedEvent, OnVideoSliderReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.PointerCaptureLost += OnVideoSliderCaptureLost;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_attachedShell is not null)
            _attachedShell.PropertyChanged -= OnShellPropertyChanged;

        _attachedShell = DataContext as ShellViewModel;
        if (_attachedShell is not null)
        {
            _attachedShell.PropertyChanged += OnShellPropertyChanged;
            ApplyPaletteCollapsed(_attachedShell.IsPaletteCollapsed);
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is ShellViewModel vm && string.Equals(e.PropertyName, nameof(ShellViewModel.IsPaletteCollapsed), StringComparison.Ordinal))
            ApplyPaletteCollapsed(vm.IsPaletteCollapsed);
    }

    // Collapses both the EffectBrowser row and its GridSplitter so NodeCanvas reclaims the full column height.
    private void ApplyPaletteCollapsed(bool collapsed)
    {
        Grid? rightGrid = this.FindControl<Grid>("RightColumnGrid");
        if (rightGrid is null || rightGrid.RowDefinitions.Count < 4)
            return;

        RowDefinition paletteRow = rightGrid.RowDefinitions[1];
        RowDefinition splitterRow = rightGrid.RowDefinitions[2];
        if (collapsed)
        {
            if (paletteRow.Height.IsStar && paletteRow.Height.Value > 0)
                _savedPaletteHeight = paletteRow.Height;
            paletteRow.MinHeight = 0;
            paletteRow.Height = new GridLength(0, GridUnitType.Pixel);
            splitterRow.Height = new GridLength(0, GridUnitType.Pixel);
        }
        else
        {
            paletteRow.MinHeight = 120;
            paletteRow.Height = _savedPaletteHeight;
            splitterRow.Height = new GridLength(4, GridUnitType.Pixel);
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
