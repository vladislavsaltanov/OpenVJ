using System.ComponentModel;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Platform.Win;

/// <summary>
/// Win32 child HWND for the GPU swapchain. <c>WS_EX_NOREDIRECTIONBITMAP</c> keeps the window out of GDI redirection,
/// which DXGI flip-model swapchains require for zero-copy presentation.
/// </summary>
internal sealed class WindowsViewportSurface : IViewportSurface
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsExNoRedirectionBitmap = 0x00200000;

    public WindowsViewportSurface(nint parentHandle, int x, int y, int width, int height)
    {
        if (parentHandle == 0)
            throw new ArgumentException("A parent window handle is required.", nameof(parentHandle));

        int w = Math.Max(width, 1);
        int h = Math.Max(height, 1);
        nint hwnd = CreateWindowEx(WsExNoRedirectionBitmap, "STATIC", null, WsChild | WsVisible,
            x, y, w, h, parentHandle, 0, 0, 0);
        if (hwnd == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed for the viewport child window.");

        Handle = hwnd;
    }

    public nint Handle { get; private set; }

    public string HandleDescriptor => "HWND";

    public void Move(int x, int y, int width, int height)
    {
        if (Handle == 0)
            return;

        MoveWindow(Handle, x, y, Math.Max(width, 1), Math.Max(height, 1), repaint: true);
    }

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
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(nint hwnd, int x, int y, int width, int height, bool repaint);
}
