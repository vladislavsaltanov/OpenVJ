using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop;

/// <summary>
/// Normal resizable window that carries only the program picture: a <see cref="ViewportHost"/> and no chrome, so
/// an external tool (OBS Window Capture) can take a clean feed. The owner wires the host to a GPU session; closing
/// awaits render-thread swapchain disposal while the child HWND is still alive, then destroys the window.
/// </summary>
internal sealed class OutputWindow : Window
{
    private bool _programmaticClose;
    private bool _detached;
    private bool _detaching;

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

        // First close cancels once so the render thread can dispose its swapchain before the child HWND dies.
        Closing += (_, e) =>
        {
            if (e.IsProgrammatic)
                _programmaticClose = true;
            if (_detached)
                return;
            if (DetachRequestedAsync is not { } detach)
            {
                _detached = true;
                return;
            }

            e.Cancel = true;
            if (_detaching)
                return;
            _detaching = true;
            _ = CompleteDetachAndCloseAsync(detach);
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

    /// <summary>Awaited on the UI thread while the child HWND is still alive, before the window closes.</summary>
    public Func<Task>? DetachRequestedAsync { get; set; }

    /// <summary>Raised after the window closed; the owner clears its open state.</summary>
    public event Action? ClosedByUser;

    /// <summary>Closes the window without re-running async detach (caller already detached or stopped the loop).</summary>
    public void CloseDetached()
    {
        _detached = true;
        _programmaticClose = true;
        Close();
    }

    private async Task CompleteDetachAndCloseAsync(Func<Task> detach)
    {
        try
        {
            await detach().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"[output] async detach failed: {exception.Message}");
        }

        _detached = true;
        Close();
    }
}
