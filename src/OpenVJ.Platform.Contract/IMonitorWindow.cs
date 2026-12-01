namespace OpenVJ.Platform.Contract;

/// <summary>
/// Platform monitor popup window owned by the UI thread: exposes its native handle and physical pixel size so the
/// shared desktop shell never links Win32 or OS windowing P/Invokes directly.
/// </summary>
public interface IMonitorWindow : IDisposable
{
    /// <summary>Native window handle; 0 once disposed.</summary>
    nint Handle { get; }

    /// <summary>Display bounds in physical pixels the window was created at.</summary>
    (int Width, int Height) Size { get; }
}
