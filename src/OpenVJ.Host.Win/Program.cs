using Avalonia;
using OpenVJ.Desktop;
using OpenVJ.Platform.Win;

namespace OpenVJ.Host.Win;

/// <summary>
/// Windows host (platform-seams Task 6): owns the executable, the app manifest and the Win32 display hooks; the
/// shared shell lives in OpenVJ.Desktop and receives the Windows rig factory.
/// </summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => OpenVJDesktop.Run(args, BuildAvaloniaApp(),
        new WindowsPlatformRigFactory(),
        window => window.AttachDisplayMonitor(new WindowsDisplayStateMonitor(window)));

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .With(new Win32PlatformOptions
        {
            // Avoid ANGLE/WinUIComposition DXGI device-loss adapter churn when displays sleep or lock;
            // the live video viewport already renders natively on D3D12 inside ViewportHost.
            RenderingMode = [Win32RenderingMode.Wgl, Win32RenderingMode.Software],
            CompositionMode = [Win32CompositionMode.RedirectionSurface],
        });
}
