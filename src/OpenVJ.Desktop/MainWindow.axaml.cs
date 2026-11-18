using Avalonia.Controls;
using Avalonia.Threading;
using OpenVJ.Desktop.Rendering;

namespace OpenVJ.Desktop;

/// <summary>
/// UI shell: one native viewport plus a metrics line. The UI thread never touches the swapchain,
/// the backend or the frame context — it only forwards size hints and renders metric snapshots.
/// </summary>
public sealed partial class MainWindow : Window
{
    private ViewportSession? _session;

    public MainWindow()
    {
        InitializeComponent();
        Viewport.Ready += OnViewportReady;
        Viewport.Resized += OnViewportResized;
        Closing += OnClosing;
    }

    private void OnViewportReady(nint childHwnd, int width, int height)
        => _session = new ViewportSession(childHwnd, width, height, OnMetrics);

    private void OnViewportResized(int width, int height) => _session?.RequestResize(width, height);

    // [Command] metrics travel render thread -> Dispatcher -> label; no GPU object crosses this boundary.
    private void OnMetrics(FrameMetrics metrics)
    {
        // Measurement harness (spec §9): echo metrics to stdout when OPENVJ_METRICS_STDOUT is set,
        // so automated runs capture the DoD bytes/frame number without reading the HUD.
        if (Environment.GetEnvironmentVariable("OPENVJ_METRICS_STDOUT") is not null)
            Console.WriteLine(FormatMetrics(metrics));

        Dispatcher.UIThread.Post(() => HudLabel.Text = FormatMetrics(metrics));
    }

    private static string FormatMetrics(FrameMetrics metrics)
    {
        string line = $"{metrics.Fps:0.0} fps   {metrics.MsAvg:0.00} ms avg   {metrics.MsP95:0.00} ms p95   {metrics.AllocBytesPerFrame} B/frame";

        // Source label travels on the metrics snapshot (spec §5): the HUD never queries the capture source.
        return metrics.SourceSuffix.Length == 0 ? line : $"{line}   + {metrics.SourceSuffix}";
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
