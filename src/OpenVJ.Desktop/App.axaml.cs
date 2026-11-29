using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop;

/// <summary>Application bootstrap: loads the XAML shell and opens the single viewport window.</summary>
public partial class App : Application
{
    /// <summary>Rig factory the host installs before <c>StartWithClassicDesktopLifetime</c>.</summary>
    public static IPlatformRigFactory? PlatformFactory { get; set; }

    /// <summary>Host hook to attach platform services (the display-state monitor) to the created window.</summary>
    public static Action<MainWindow>? WindowCreated { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The inspector lives as a hidden owned window when idle. OnLastWindowClose counts it as open
            // and keeps the process alive after the main window is gone; the main window is the app.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            IPlatformRigFactory factory = PlatformFactory
                ?? throw new InvalidOperationException("OpenVJDesktop.Run must install a platform rig factory.");
            MainWindow window = new(factory);
            desktop.MainWindow = window;
            WindowCreated?.Invoke(window);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
