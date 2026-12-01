namespace OpenVJ.Platform.Contract;

/// <summary>
/// Platform child viewport handle hosted inside Avalonia's <c>NativeControlHost</c>; moves all Win32/OS window
/// creation and positioning P/Invokes out of the shared desktop assembly.
/// </summary>
public interface IViewportSurface : IDisposable
{
    /// <summary>Native child surface handle (HWND on Windows, NSView/MTKView on macOS); 0 once disposed.</summary>
    nint Handle { get; }

    /// <summary>Avalonia <c>PlatformHandle</c> descriptor (e.g. <c>"HWND"</c>).</summary>
    string HandleDescriptor { get; }

    /// <summary>Updates child surface bounds in physical pixels relative to the parent window.</summary>
    void Move(int x, int y, int width, int height);
}
