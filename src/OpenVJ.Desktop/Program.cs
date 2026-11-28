using Avalonia;

namespace OpenVJ.Desktop;

/// <summary>
/// Desktop entry point. Avalonia owns the UI thread; the GPU frame loop runs on its own MTA thread
/// (see <see cref="Rendering.RenderLoop"/>) so UI layout never blocks on present.
/// </summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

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
