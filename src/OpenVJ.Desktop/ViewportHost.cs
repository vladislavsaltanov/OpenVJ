using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace OpenVJ.Desktop;

/// <summary>
/// Hosts the GPU viewport as a child HWND. WS_EX_NOREDIRECTIONBITMAP keeps that window out of the GDI
/// redirection surface, which is what a DXGI flip-model swapchain needs to present into it directly.
/// Avalonia lays out this control; the child window is positioned with MoveWindow from the layout bounds.
/// </summary>
public sealed class ViewportHost : NativeControlHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsExNoRedirectionBitmap = 0x00200000;

    /// <summary>Child window handle, 0 while detached.</summary>
    public nint ChildHwnd { get; private set; }

    /// <summary>Raised on the UI thread once the child window exists; size is in physical pixels.</summary>
    public event Action<nint, int, int>? Ready;

    /// <summary>Raised on the UI thread when the host is resized; size is in physical pixels.</summary>
    public event Action<int, int>? Resized;

    /// <summary>
    /// [Query] Current host size in physical pixels. The child window exists before the first layout pass, so
    /// <see cref="Ready"/> can carry a 1x1 size; the session reads this after it finishes starting.
    /// </summary>
    public (int Width, int Height) PixelSize
    {
        get
        {
            (_, _, int width, int height) = MeasureInPhysicalPixels();
            return (Math.Max(width, 1), Math.Max(height, 1));
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        ArgumentNullException.ThrowIfNull(parent);

        (int x, int y, int width, int height) = MeasureInPhysicalPixels();
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);

        nint hwnd = CreateWindowEx(WsExNoRedirectionBitmap, "STATIC", null, WsChild | WsVisible,
            x, y, width, height, parent.Handle, 0, 0, 0);
        if (hwnd == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed for the viewport child window.");

        ChildHwnd = hwnd;
        Ready?.Invoke(hwnd, width, height);
        return new PlatformHandle(hwnd, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (ChildHwnd == 0)
            return;

        DestroyWindow(ChildHwnd);
        ChildHwnd = 0;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (ChildHwnd == 0)
            return;

        (int x, int y, int width, int height) = MeasureInPhysicalPixels();
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        MoveWindow(ChildHwnd, x, y, width, height, repaint: true);
        Resized?.Invoke(width, height);
    }

    /// <summary>Control bounds in physical pixels: the child window lives in the top level client coordinate space.</summary>
    private (int X, int Y, int Width, int Height) MeasureInPhysicalPixels()
    {
        TopLevel? root = TopLevel.GetTopLevel(this);
        double scale = root?.RenderScaling ?? 1.0;
        double offsetX = 0;
        double offsetY = 0;
        if (root is not null && this.TransformToVisual(root) is { } transform)
        {
            offsetX = transform.M31;
            offsetY = transform.M32;
        }

        return ((int)Math.Round(offsetX * scale),
                (int)Math.Round(offsetY * scale),
                (int)Math.Round(Bounds.Width * scale),
                (int)Math.Round(Bounds.Height * scale));
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(int exStyle, string className, string? windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(nint hwnd, int x, int y, int width, int height, bool repaint);
}
