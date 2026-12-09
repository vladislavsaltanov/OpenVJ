using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Floating parameter inspector. A separate top-level window owned by the main window: it can exceed the
/// right column and still float above the native viewport HWND (Avalonia content cannot paint over a
/// child HWND). The window is hidden instead of closed — <c>Show(owner)</c> throws once a window is closed —
/// so its size and position survive the session. A UI timer advances the route previews while visible.
/// </summary>
internal sealed class InspectorWindow : Window
{
    public const double PanelMinWidth = 320;
    public const double PanelMinHeight = 320;
    public const double PanelMaxWidth = 560;
    public const double PanelMaxHeight = 760;

    private readonly NodeParamsPopup _popup = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Window _owner;
    private readonly Func<double> _bpm;
    private NodeParamsViewModel? _parameters;
    private bool _allowClose;

    public InspectorWindow(Window owner, Func<double> bpm)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _bpm = bpm ?? throw new ArgumentNullException(nameof(bpm));

        Title = "Параметры";
        ShowInTaskbar = false;
        CanResize = true;
        CanMinimize = false;
        CanMaximize = false;
        MinWidth = PanelMinWidth;
        MinHeight = PanelMinHeight;
        MaxWidth = PanelMaxWidth;
        MaxHeight = PanelMaxHeight;
        Width = 400;
        Height = 640;
        Background = new SolidColorBrush(Color.Parse("#101010"));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _popup;

        CapToScreen();
        Position = InitialPosition();

        Closing += OnClosing;
        AddHandler(KeyDownEvent, OnInspectorKeyDownTunnel, RoutingStrategies.Tunnel);
        _timer.Tick += (_, _) => _parameters?.Tick(_clock.Elapsed.TotalSeconds, _bpm());
    }

    /// <summary>Raised when the user presses Undo/Redo inside the floating inspector window.</summary>
    public event Action<KeyEventArgs>? KeyDownForwarded;

    private void OnInspectorKeyDownTunnel(object? sender, KeyEventArgs e)
        => KeyDownForwarded?.Invoke(e);

    /// <summary>Raised when the user closes the tool window; the owner clears the params state, then hides.</summary>
    public event Action? CloseRequested;

    /// <summary>[Command] Shows the window for a node's parameters, or hides it when null.</summary>
    public void ShowFor(NodeParamsViewModel? parameters)
    {
        if (parameters is null)
        {
            HideInspector();
            return;
        }

        _parameters = parameters;
        _popup.DataContext = parameters;
        Title = "Параметры: " + parameters.Title;

        if (IsVisible)
            return;

        Show(_owner);
        _clock.Restart();
        _timer.Start();
    }

    /// <summary>[Command] Hides the window and stops its timer; size and position stay for the next open.</summary>
    public void HideInspector()
    {
        _timer.Stop();
        _parameters = null;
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
        HideInspector();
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
        int x = _owner.Position.X
            + (int)Math.Round(_owner.Bounds.Width * scale)
            - (int)Math.Round(Width * scale)
            - (int)Math.Round(24 * scale);
        int y = _owner.Position.Y + (int)Math.Round(96 * scale);
        return new PixelPoint(Math.Max(0, x), Math.Max(0, y));
    }
}
