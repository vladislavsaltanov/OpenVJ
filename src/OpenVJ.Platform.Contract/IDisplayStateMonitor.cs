namespace OpenVJ.Platform.Contract;

/// <summary>
/// Host display state the engine pauses on (spec §11.5): a locked session or a display switched off suspends
/// rendering; the main window's minimized state is combined by the shell, not by the monitor.
/// </summary>
public interface IDisplayStateMonitor : IDisposable
{
    /// <summary>True while the session is locked or the console display is off.</summary>
    bool IsSuspended { get; }

    /// <summary>Raised when <see cref="IsSuspended"/> changes.</summary>
    event Action? Changed;

    /// <summary>Subscribes to the native notifications of <paramref name="hwnd"/>; idempotent.</summary>
    void Attach(nint hwnd);

    /// <summary>Unsubscribes every native notification; the state reads false afterwards.</summary>
    void Detach();
}
