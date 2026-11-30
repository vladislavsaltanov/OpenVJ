using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;

namespace OpenVJ.Desktop;

/// <summary>
/// Borderless, topmost, non-activating popup sized to one physical display: the monitor swapchain presents
/// into its HWND. The window paints nothing and runs no message loop; create and destroy it on the UI thread.
/// WS_EX_NOREDIRECTIONBITMAP keeps it out of the GDI redirection surface, which a flip-model swapchain needs.
/// </summary>
internal sealed class MonitorWindow : IDisposable
{
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsVisible = 0x10000000;
    private const int WsExTopmost = 0x00000008;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExNoRedirectionBitmap = 0x00200000;
    private const int SwShowNoActivate = 4;
    private const int HwndTopmost = -1;
    private const int SwpNoSize = 0x0001;
    private const int SwpNoMove = 0x0002;
    private const int SwpShowWindow = 0x0040;

    public MonitorWindow(Screen screen)
    {
        ArgumentNullException.ThrowIfNull(screen);

        // Physical pixels: negative X/Y position a display left of or above the primary exactly.
        PixelRect bounds = screen.Bounds;
        Size = (bounds.Width, bounds.Height);
        Handle = CreateWindowEx(
            WsExTopmost | WsExNoActivate | WsExNoRedirectionBitmap,
            "STATIC", "OpenVJ Monitor", WsPopup | WsVisible,
            bounds.X, bounds.Y, bounds.Width, bounds.Height, 0, 0, 0, 0);
        if (Handle == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed for the monitor window.");

        ShowWindow(Handle, SwShowNoActivate);
        SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
    }

    /// <summary>Native popup handle; 0 once disposed.</summary>
    public nint Handle { get; private set; }

    /// <summary>The display bounds in physical pixels the popup was created at.</summary>
    public (int Width, int Height) Size { get; }

    public void Dispose()
    {
        if (Handle == 0)
            return;

        DestroyWindow(Handle);
        Handle = 0;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(int exStyle, string className, string? windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(nint hwnd, int cmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);
}
