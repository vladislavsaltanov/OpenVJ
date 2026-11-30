using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenVJ.Desktop.Ui;

namespace OpenVJ.Desktop;

/// <summary>
/// Floating global-settings window, mirroring <see cref="Ui.InspectorWindow"/>: a separate top-level window
/// owned by the main window, hidden instead of closed — <c>Show(owner)</c> throws once a window is closed —
/// so its size and position survive the session. The shell's <c>IsSettingsOpen</c> flag stays the single
/// open/close state; this window only presents <see cref="SettingsPanel"/>.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private const double PanelMinWidth = 320;
    private const double PanelMinHeight = 320;
    private const double PanelMaxWidth = 560;
    private const double PanelMaxHeight = 760;

    private readonly Window _owner;
    private bool _allowClose;

    public SettingsWindow(Window owner, ShellViewModel shell)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        ArgumentNullException.ThrowIfNull(shell);

        Title = "Настройки";
        ShowInTaskbar = false;
        CanResize = true;
        CanMinimize = false;
        CanMaximize = false;
        MinWidth = PanelMinWidth;
        MinHeight = PanelMinHeight;
        MaxWidth = PanelMaxWidth;
        MaxHeight = PanelMaxHeight;
        Width = 360;
        Height = 520;
        Background = new SolidColorBrush(Color.Parse("#101010"));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = new SettingsPanel { DataContext = shell };

        CapToScreen();
        Position = InitialPosition();

        Closing += OnClosing;
    }

    /// <summary>Raised when the user closes the tool window; the owner clears the settings state, then hides.</summary>
    public event Action? CloseRequested;

    /// <summary>[Command] Shows the window; a hidden window is reused so size and position stay.</summary>
    public void ShowSettings()
    {
        if (IsVisible)
            return;

        Show(_owner);
    }

    /// <summary>[Command] Hides the window; it stays alive for the next open.</summary>
    public void HideSettings()
    {
        if (IsVisible)
            Hide();
    }

    /// <summary>[Command] Lets the owner's shutdown really close this window.</summary>
    public void AllowClose() => _allowClose = true;

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose)
            return;

        e.Cancel = true;
        CloseRequested?.Invoke();
        HideSettings();
    }

    private void CapToScreen()
    {
        if (Screens.Primary is not { } primary)
            return;

        double scale = _owner.RenderScaling <= 0 ? 1 : _owner.RenderScaling;
        MaxWidth = Math.Max(PanelMinWidth, Math.Min(PanelMaxWidth, primary.WorkingArea.Width / scale - 64));
        MaxHeight = Math.Max(PanelMinHeight, Math.Min(PanelMaxHeight, primary.WorkingArea.Height / scale - 64));
    }

    private PixelPoint InitialPosition()
    {
        double scale = _owner.RenderScaling <= 0 ? 1 : _owner.RenderScaling;
        int x = _owner.Position.X + (int)Math.Round(24 * scale);
        int y = _owner.Position.Y + (int)Math.Round(96 * scale);

        if (Screens.Primary is not { } primary)
            return new PixelPoint(Math.Max(0, x), Math.Max(0, y));

        // Clamp so the whole window lands inside the primary working area even when the owner sits near an edge.
        PixelRect area = primary.WorkingArea;
        int width = (int)Math.Round(Math.Min(Width, MaxWidth) * scale);
        int height = (int)Math.Round(Math.Min(Height, MaxHeight) * scale);
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - height));
        return new PixelPoint(x, y);
    }
}
