using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop;

/// <summary>
/// Normal resizable window that carries only the program picture: a <see cref="ViewportHost"/> and no chrome, so
/// an external tool (OBS Window Capture) can take a clean feed. The owner wires the host to a GPU session; closing
/// destroys the window, and reopening creates a new one.
/// </summary>
internal sealed class OutputWindow : Window
{
    private bool _programmaticClose;

    public OutputWindow()
    {
        Title = "OpenVJ Output"; // stable, so a capture source can be configured once
        ShowInTaskbar = true;
        CanResize = true;
        CanMinimize = true;
        Width = 960;
        Height = 540;
        MinWidth = 320;
        MinHeight = 180;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        ViewportHost viewport = new();
        viewport.Ready += (hwnd, width, height) => Ready?.Invoke(hwnd, width, height);
        viewport.Resized += (width, height) => Resized?.Invoke(width, height);
        Content = viewport;

        // Detach while the child HWND is still alive; the window then closes normally, never cancelled or hidden.
        Closing += (_, e) =>
        {
            _programmaticClose = e.IsProgrammatic;
            DetachRequested?.Invoke();
        };
        Closed += (_, _) =>
        {
            // Only the user's X/Alt+F4 reports a user close; the owner's Close() already reset its own state.
            if (!_programmaticClose)
                ClosedByUser?.Invoke();
        };
    }

    /// <summary>Raised on the UI thread once the child window exists; size is in physical pixels.</summary>
    public event Action<nint, int, int>? Ready;

    /// <summary>Raised on the UI thread when the host is resized; size is in physical pixels.</summary>
    public new event Action<int, int>? Resized;

    /// <summary>Raised while the child HWND is still alive, before the window is destroyed.</summary>
    public event Action? DetachRequested;

    /// <summary>Raised after the window closed; the owner clears its open state.</summary>
    public event Action? ClosedByUser;
}
