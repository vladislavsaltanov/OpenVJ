using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Palette view: the controls only carry bindings, every decision lives in <see cref="EffectBrowserViewModel"/>.
/// <para>
/// The one gesture implemented here is the drag: a press arms it, and a move past a small threshold starts a
/// <see cref="DataTransfer"/> carrying the effect id as text, which the canvas reads on drop. Text keeps the payload
/// type-free across the two controls.
/// </para>
/// </summary>
public sealed partial class EffectBrowser : UserControl
{
    /// <summary>Pixels the pointer must travel before a press becomes a drag, so a plain click still just selects.</summary>
    private const double DragThreshold = 4d;

    private PointerPressedEventArgs? _press;
    private Point _pressedAt;

    public EffectBrowser() => InitializeComponent();

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _press = e;
        _pressedAt = e.GetPosition(this);
    }

    private async void OnRowMoved(object? sender, PointerEventArgs e)
    {
        PointerPressedEventArgs? press = _press;
        if (press is null)
            return;

        Point current = e.GetPosition(this);
        if (Math.Abs(current.X - _pressedAt.X) < DragThreshold && Math.Abs(current.Y - _pressedAt.Y) < DragThreshold)
            return;

        // The drag API needs the press that started the gesture, so the armed press is consumed exactly once.
        _press = null;
        if (sender is not Avalonia.Controls.Control row || row.DataContext is not EffectItemViewModel item)
            return;

        DataTransfer transfer = new();
        transfer.Add(DataTransferItem.CreateText(item.Id));
        await DragDrop.DoDragDropAsync(press, transfer, DragDropEffects.Copy);
    }

    private void OnRowReleased(object? sender, PointerReleasedEventArgs e) => _press = null;

    // Repaint the row thumbnail on every bitmap copy (same-instance mutations do not invalidate the Image).
    private void OnRowLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control row
            && row.DataContext is EffectItemViewModel item
            && row.FindDescendantOfType<Image>() is { } image)
        {
            image.Tag = PreviewBitmap.AttachInvalidation(image, item, nameof(EffectItemViewModel.Preview));
        }
    }

    private void OnRowUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Control row
            && row.DataContext is EffectItemViewModel item
            && row.FindDescendantOfType<Image>() is { } image
            && image.Tag is PropertyChangedEventHandler handler)
        {
            item.PropertyChanged -= handler;
            image.Tag = null;
        }
    }

    private void OnRowEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is EffectBrowserViewModel browser
            && sender is Avalonia.Controls.Control row
            && row.DataContext is EffectItemViewModel item)
        {
            browser.SetHoveredItem(item);
        }
    }

    private void OnRowExited(object? sender, PointerEventArgs e)
    {
        if (DataContext is EffectBrowserViewModel browser
            && sender is Avalonia.Controls.Control row
            && row.DataContext is EffectItemViewModel item
            && ReferenceEquals(browser.HoveredItem, item))
        {
            browser.SetHoveredItem(null);
        }
    }
}
