using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop;

/// <summary>
/// Hosts the platform GPU viewport inside Avalonia's <see cref="NativeControlHost"/>. Delegates native surface
/// creation, sizing and disposal through <see cref="IPlatformRigFactory"/> so no Win32 P/Invokes live in Desktop.
/// </summary>
public sealed class ViewportHost : NativeControlHost
{
    private IViewportSurface? _surface;

    /// <summary>Child window/surface handle, 0 while detached.</summary>
    public nint ChildHwnd { get; private set; }

    /// <summary>Raised on the UI thread once the child surface exists; size is in physical pixels.</summary>
    public event Action<nint, int, int>? Ready;

    /// <summary>Raised on the UI thread when the host is resized; size is in physical pixels.</summary>
    public event Action<int, int>? Resized;

    /// <summary>
    /// [Query] Current host size in physical pixels. The child surface exists before the first layout pass, so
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
        IPlatformRigFactory factory = App.PlatformFactory
            ?? throw new InvalidOperationException("App.PlatformFactory must be installed before creating ViewportHost.");

        (int x, int y, int width, int height) = MeasureInPhysicalPixels();
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);

        _surface = factory.CreateViewportSurface(parent.Handle, x, y, width, height);
        ChildHwnd = _surface.Handle;
        Ready?.Invoke(_surface.Handle, width, height);
        return new PlatformHandle(_surface.Handle, _surface.HandleDescriptor);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _surface?.Dispose();
        _surface = null;
        ChildHwnd = 0;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_surface is null || ChildHwnd == 0)
            return;

        (int x, int y, int width, int height) = MeasureInPhysicalPixels();
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        _surface.Move(x, y, width, height);
        Resized?.Invoke(width, height);
    }

    /// <summary>Control bounds in physical pixels: the child surface lives in the top level client coordinate space.</summary>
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
}
