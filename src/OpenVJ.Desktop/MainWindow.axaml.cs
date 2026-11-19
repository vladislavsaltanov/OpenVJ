using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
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

        // The drawer mirrors the session's clock and bank grid; the LFO editor publishes routes back into it.
        _shell.AttachTransport(_session.Transport);
        _shell.LoadBanks(_session.Banks, _session.EditDeck);
        _shell.RecordToggle = () =>
        {
            if (_session is null)
                return null;
            if (_session.IsRecording)
            {
                _session.StopRecording();
                return null;
            }

            return _session.StartRecording();
        };

        // Offline render: the session drives the headless pass and reports frames; the shell shows them in the status row.
        _shell.RenderRequested = async onProgress =>
        {
            if (_session is null)
                return;

            (string path, long frames, long written, long failed, string? error) = await _session.RenderFileAsync(outputPath: null, onProgress)
                .ConfigureAwait(true);
            _shell.Status.Hint = error is null
                ? $"Рендер готов: {written}/{frames} кадров -> {path}"
                : $"Рендер остановлен: {error} ({frames} кадров)";
        };
    }

    private void OnViewportResized(int width, int height) => _session?.RequestResize(width, height);

    // [Command] VJ shortcuts (spec §11.4): tap, bank stepping, direct bank pads and the drawer. F9 stays the perf
    // monitor. A focused text or numeric field owns the keyboard, and only an acted-on key is marked handled.
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F9)
        {
            _session?.ToggleStress();
            e.Handled = true;
            return;
        }

        if (e.Handled || IsEditingText())
            return;

        if (e.KeyModifiers == KeyModifiers.Alt && e.Key >= Key.D1 && e.Key <= Key.D8)
        {
            _shell.Transport.SetFlaggedBank(e.Key - Key.D1);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
            return;

        switch (e.Key)
        {
            case Key.Space:
                _shell.Transport.TapCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemOpenBrackets:
                _shell.Transport.PreviousBankCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemCloseBrackets:
                _shell.Transport.NextBankCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.B:
                _shell.Transport.ToggleCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// [Query] True while the keyboard focus sits in a text or numeric field, or in a descendant of one (the
    /// TextBox inside a NumericUpDown), which is the one case where VJ keys must stay out of the way.
    /// </summary>
    private bool IsEditingText()
    {
        Visual? current = FocusManager?.GetFocusedElement() as Visual;
        while (current is not null)
        {
            if (current is TextBox or NumericUpDown)
                return true;
            current = current.GetVisualParent();
        }

        return false;
    }

    // [Command] metrics travel render thread -> Dispatcher -> status row; no GPU object crosses this boundary.
    private void OnMetrics(FrameMetrics metrics)
    {
        // Measurement harness (spec §9): echo metrics to stdout when OPENVJ_METRICS_STDOUT is set,
        // so automated runs capture the DoD bytes/frame number without reading the HUD.
        string line = FormatMetrics(metrics);
        if (Environment.GetEnvironmentVariable("OPENVJ_METRICS_STDOUT") is not null)
            Console.WriteLine(line);

        // One dispatcher hop for both readouts: the status row and the transport drawer share the metrics tick.
        Dispatcher.UIThread.Post(() =>
        {
            _shell.Status.HudText = line;
            _shell.RefreshTransport();
        });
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
        if (metrics.AudioPeak is { } audio)
            line += string.Format(" | aud {0:0.00}", audio);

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
