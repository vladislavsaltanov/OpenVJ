using Avalonia;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop;

/// <summary>
/// Shell entry point (platform-seams Task 6): the Windows host owns the executable, the app manifest and the Win32
/// display hooks, and hands this library the rig factory and an optional window callback. Avalonia owns the UI
/// thread; the GPU frame loop runs on its own MTA thread (see <see cref="Rendering.RenderLoop"/>) so UI layout never
/// blocks on present.
/// </summary>
public static class OpenVJDesktop
{
    public static void Run(string[] args, AppBuilder builder, IPlatformRigFactory factory,
        Action<MainWindow>? windowCreated = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(factory);

        App.PlatformFactory = factory;
        App.WindowCreated = windowCreated;
        builder.StartWithClassicDesktopLifetime(args);
    }
}
