using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;

namespace OpenVJ.Desktop;

/// <summary>
/// Window: owns the GPU session and forwards the three intents the shell publishes (pause, new scene, queued command
/// edits). The UI thread never touches the swapchain, the backend or the frame context — it only renders metric
/// snapshots and hands commands to the control queue.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly ShellViewModel _shell = new();
    private ViewportSession? _session;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _shell;

        ViewportHost viewport = ResolveViewport();
        viewport.Ready += OnViewportReady;
        viewport.Resized += OnViewportResized;

        // Wiring only: the shell raises intent, the window forwards it to the session it owns.
        _shell.CommandSink = command => _session != null && _session.Commands.TryEnqueue(command);
        _shell.PauseChanged += paused => _session?.SetPaused(paused);
        _shell.SceneChanged += graph => _session?.SetScene(graph);
        _shell.LoadScene(SceneRenderer.ReferenceScene); // the canvas draws the mockup DAG before the GPU is up

        KeyDown += OnKeyDown;
        Closing += OnClosing;
    }

    /// <summary>[Query] The native viewport slot inside the shell layout; the window feeds it the GPU session.</summary>
    private ViewportHost ResolveViewport()
    {
        Shell? shell = this.FindControl<Shell>("ShellRoot");
        ViewportHost? viewport = shell?.ViewportHost;
        if (viewport is null)
            throw new InvalidOperationException("The shell XAML lost its viewport host.");

        return viewport;
    }

    private void OnViewportReady(nint childHwnd, int width, int height)
    {
        _session = new ViewportSession(childHwnd, width, height, OnMetrics);
        // The palette lists what the engine actually registered: titles, params and categories come from there.
        _shell.LoadCatalog(_session.Effects);
    }

    private void OnViewportResized(int width, int height) => _session?.RequestResize(width, height);

    // [Command] F9 arms the DoD stress chain; the session forwards it to the render thread and nothing else moves.
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F9)
            return;

        _session?.ToggleStress();
        e.Handled = true;
    }

    // [Command] metrics travel render thread -> Dispatcher -> status row; no GPU object crosses this boundary.
    private void OnMetrics(FrameMetrics metrics)
    {
        // Measurement harness (spec §9): echo metrics to stdout when OPENVJ_METRICS_STDOUT is set,
        // so automated runs capture the DoD bytes/frame number without reading the HUD.
        string line = FormatMetrics(metrics);
        if (Environment.GetEnvironmentVariable("OPENVJ_METRICS_STDOUT") is not null)
            Console.WriteLine(line);

        Dispatcher.UIThread.Post(() => _shell.Status.HudText = line);
    }

    private static string FormatMetrics(FrameMetrics metrics)
    {
        string line = string.Format(
            "{0:0.0} fps   {1:0.00} ms avg   {2:0.00} ms p95   {3} B/frame",
            metrics.Fps, metrics.MsAvg, metrics.MsP95, metrics.AllocBytesPerFrame);

        // Source label travels on the metrics snapshot (spec §5): the HUD never queries the capture source.
        if (metrics.SourceSuffix.Length > 0)
            line += "   + " + metrics.SourceSuffix;

        // Mask and stress lines appear only while active: both fields are null/empty when inactive.
        if (metrics.MaskProvider is { Length: > 0 } provider && metrics.MaskHertz is { } hertz)
            line += string.Format(" | mask {0} {1:0} Hz", provider, hertz);
        if (metrics.StressMs is { } stressMs)
            line += string.Format(" | stress {0:0.00} ms", stressMs);

        return line;
    }

    // Teardown order: stop and join the render thread, release backend, then the swapchain, and only then
    // does Avalonia destroy the child HWND (DestroyNativeControlCore).
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        ViewportSession? session = _session;
        _session = null;
        session?.Dispose();
    }
}
