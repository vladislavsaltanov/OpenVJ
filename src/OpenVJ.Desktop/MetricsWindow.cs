using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenVJ.Desktop;

/// <summary>
/// Separate always-on-top metrics window for diagnostics and screen capture: full-width monospaced text with
/// frame/work timings, pacer, quality state and encoder pipeline stats that do not fit the status row.
/// Hidden instead of closed so size/position survive; owned by the main window.
/// </summary>
internal sealed class MetricsWindow : Window
{
    private readonly Window _owner;
    private readonly TextBlock _text;
    private bool _allowClose;

    public MetricsWindow(Window owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Title = "Метрики OpenVJ";
        ShowInTaskbar = false;
        CanResize = true;
        CanMinimize = true;
        CanMaximize = false;
        Width = 620;
        Height = 700;
        MinWidth = 380;
        MinHeight = 280;
        Background = new SolidColorBrush(Color.Parse("#0B0B0B"));
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _text = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#E6E6E6")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 4, 12, 12),
            Text = "Ожидание метрик…",
        };

        var topmost = new CheckBox
        {
            Content = "Поверх всех окон",
            IsChecked = true,
            Foreground = new SolidColorBrush(Color.Parse("#D8D8D8")),
            FontSize = 11,
            Margin = new Thickness(10, 8, 10, 2),
        };
        topmost.IsCheckedChanged += (_, _) => Topmost = topmost.IsChecked == true;

        var copy = new Button
        {
            Content = "Копировать",
            FontSize = 11,
            Padding = new Thickness(8, 2),
            Margin = new Thickness(0, 6, 10, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    await clipboard.SetTextAsync(_text.Text ?? string.Empty);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[metrics] clipboard copy failed: {exception.Message}");
            }
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(topmost);
        Grid.SetColumn(copy, 1);
        header.Children.Add(copy);

        var scroll = new ScrollViewer
        {
            Content = _text,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(scroll);
        Content = dock;

        Position = InitialPosition();
        Closing += (_, e) =>
        {
            if (_allowClose)
                return;

            e.Cancel = true;
            HideMetrics();
        };
    }

    /// <summary>[Command] Shows/activates the window; a hidden instance keeps its size and position.</summary>
    public void ShowMetrics()
    {
        if (IsVisible)
        {
            Activate();
            return;
        }

        Show(_owner);
    }

    /// <summary>[Command] Hides the window without destroying it.</summary>
    public void HideMetrics()
    {
        if (IsVisible)
            Hide();
    }

    /// <summary>[Command] Replaces the displayed report text (UI thread only).</summary>
    public void Update(string report) => _text.Text = report;

    /// <summary>[Command] Lets the owner's shutdown really close this window.</summary>
    public void AllowClose() => _allowClose = true;

    private PixelPoint InitialPosition()
    {
        double scale = _owner.RenderScaling <= 0 ? 1 : _owner.RenderScaling;
        int x = _owner.Position.X + (int)Math.Round((_owner.Bounds.Width + 12) * scale);
        int y = _owner.Position.Y + (int)Math.Round(64 * scale);
        if (Screens.Primary is { } primary)
        {
            PixelRect area = primary.WorkingArea;
            int width = (int)Math.Round(Width * scale);
            int height = (int)Math.Round(Height * scale);
            if (x + width > area.Right)
                x = area.Right - width - (int)(16 * scale);
            x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width));
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - height));
        }

        return new PixelPoint(Math.Max(0, x), Math.Max(0, y));
    }
}
