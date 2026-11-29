using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenVJ.Control.Banks;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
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
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmWtsSessionChange = 0x02B1;
    private const int PbtPowerSettingChange = 0x8013;
    private const int WtsSessionLock = 7;
    private const int WtsSessionUnlock = 8;
    private const uint NotifyForThisSession = 0;
    private const uint DeviceNotifyWindowHandle = 0;
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly ShellViewModel _shell = new();
    private ViewportSession? _session;
    private InspectorWindow? _inspector;
    private Win32Properties.CustomWndProcHookCallback? _wndProcHook;
    private nint _hookHwnd;
    private nint _powerNotifyHandle;
    private bool _wtsRegistered;
    private bool _isMinimized;
    private bool _isSessionLocked;
    private bool _isDisplayOff;
    private bool _displaySuspended;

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
        _shell.SceneChanged += graph =>
        {
            _session?.SetScene(graph);
            if (_session is { CurrentFile: not null } && !HasAnyVideoFileNode(graph))
            {
                _session.CloseFile();
                _shell.UpdateVideoTimeline(false, false, 0, 0);
            }
        };
        _shell.LoadScene(SceneRenderer.DefaultScene); // default chain before the GPU session starts
        _shell.Nodes.PropertyChanged += OnNodesPropertyChanged;

        KeyDown += OnKeyDown;
        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PropertyChanged += OnWindowPropertyChanged;
        Opened += OnWindowOpened;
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

    private async void OnViewportReady(nint childHwnd, int width, int height)
    {
        if (_session is not null)
            return; // the child window is created once per attach: never replace a live GPU rig

        _shell.Status.Hint = "Инициализация GPU, камеры и инференса…";

        ViewportSession session;
        try
        {
            // Camera/MF startup, ONNX session creation and the MIDI/WASAPI opens can take seconds. The rig is
            // built off the UI thread (spec §11.5: a frozen UI is a bug) and the render thread starts only once
            // every platform piece it reads is ready.
            session = await Task.Run(() => new ViewportSession(childHwnd, width, height, OnMetrics));
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"[session] initialization failed: {exception}");
            _shell.Status.Hint = $"Инициализация не удалась: {exception.Message}";
            return;
        }

        _session = session;
        _shell.Status.Hint = "Готово";

        // The child window is created before the first layout pass, so Ready often carries 1x1; a resize that
        // arrived while the session was starting had nowhere to go. Apply the laid-out size before the render
        // thread presents its first frame, or the whole preview stays a stretched single pixel.
        (int startupWidth, int startupHeight) = ResolveViewport().PixelSize;
        if (startupWidth > 1 && startupHeight > 1)
            _session.RequestResize(startupWidth, startupHeight);

        _session.SetDisplaySuspended(Volatile.Read(ref _displaySuspended));
        // The palette lists what the engine actually registered: titles, params and categories come from there.
        _shell.LoadCatalog(_session.Effects);

        // The drawer mirrors the session's clock and bank grid.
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
        _shell.RecordStopSummary = () => _session?.LastRecordingSummary;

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

        _shell.SavePresetRequested = SavePresetAsync;
        _shell.LoadPresetRequested = LoadPresetAsync;
        _shell.OpenVideoFileRequested = OpenVideoFileAsync;
        _shell.CloseVideoFileRequested = () =>
        {
            _session?.CloseFile();
            _shell.UpdateVideoTimeline(false, false, 0, 0);
            _shell.Status.Hint = "Видеофайл закрыт — активна камера/генератор";
        };
        _shell.ToggleVideoPlayPauseRequested = () => _session?.ToggleFilePause();
        _shell.RestartVideoRequested = () => _session?.RestartFile();
        _shell.SeekVideoRequested = seconds => _session?.SeekFile(seconds);
        _shell.SaveMidiMapRequested = SaveMidiMapAsync;
        _shell.LoadMidiMapRequested = LoadMidiMapAsync;
        _shell.AutoDegradeChanged = enabled =>
        {
            if (_session is not null)
                _session.AutoDegradeEnabled = enabled;
        };
        _shell.RefreshSettingsRequested = RefreshSettingsDiagnostics;
        RefreshSettingsDiagnostics();

        _shell.Nodes.BeginLearnRequested = target =>
        {
            _session?.ControlRouter.BeginLearn(target);
            _shell.Nodes.NotifyLearnState(target);
            _shell.Status.Hint = $"MIDI Learn: пошевелите контроллер ({target.Kind})...";
        };
        _shell.Nodes.CancelLearnRequested = () =>
        {
            if (_session?.ControlRouter.PendingLearn is null)
                return;
            _session.ControlRouter.CancelLearn();
            _shell.Nodes.NotifyLearnState(null);
            _shell.Status.Hint = "MIDI Learn отменён";
        };
        _shell.Nodes.GetPendingLearn = () => _session?.ControlRouter.PendingLearn;
        _shell.Nodes.QueryLearnBinding = target =>
        {
            if (_session is null)
                return null;
            IReadOnlyList<ControlMappingEntry> all = _session.ControlRouter.Bindings;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].Target == target)
                    return all[i].Binding;
            }
            return null;
        };
        _shell.Nodes.UnbindLearnRequested = target =>
        {
            if (_session is null)
                return false;
            bool removed = _session.ControlRouter.Unbind(target);
            if (removed)
            {
                _shell.Nodes.NotifyLearnState(_session.ControlRouter.PendingLearn);
                _shell.Status.Hint = $"MIDI привязка сброшена ({target.Kind})";
            }
            return removed;
        };
        _shell.Nodes.PickVideoSourceRequested = PickVideoSourceAsync;
        _session.ControlRouter.LearnCompleted += (target, binding) => Dispatcher.UIThread.Post(() =>
        {
            _shell.Nodes.NotifyLearnState(null);
            _shell.Status.Hint = $"MIDI Learn: {binding.Kind} #{binding.Number} -> {target.Kind}";
        });
        _session.MidiShellAction = kind => Dispatcher.UIThread.Post(() =>
        {
            switch (kind)
            {
                case ControlTargetKind.ToggleRecord:
                    _shell.RecordCommand.Execute(null);
                    break;
                case ControlTargetKind.TogglePause:
                    _shell.PauseCommand.Execute(null);
                    break;
            }
        });
    }

    private static readonly FilePickerFileType PresetFileType = new("OpenVJ Preset (scene/3)")
    {
        Patterns = ["*.openvj.json", "*.json"],
    };

    private static readonly FilePickerFileType VideoFileType = new("Video Files")
    {
        Patterns = ["*.mp4", "*.mov", "*.mkv", "*.avi", "*.wmv"],
    };

    private static readonly FilePickerFileType MidiMapFileType = new("OpenVJ MIDI Map (OpenVJ.map/1)")
    {
        Patterns = ["*.map.json", "*.json"],
    };

    private void RefreshSettingsDiagnostics()
    {
        if (_session is null)
            return;

        SessionDiagnostics diag = _session.GetDiagnostics();
        _shell.UpdateDiagnostics(diag.Capture, diag.Mask, diag.Audio, diag.Midi, diag.Quality, diag.OpenFile);
    }

    private async Task<string?> PickVideoSourceAsync()
    {
        if (_session is null)
            return null;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выбрать видеоисточник",
            AllowMultiple = false,
            FileTypeFilter = [VideoFileType],
        }).ConfigureAwait(true);

        if (files.Count == 0)
            return null;

        string path = files[0].Path.LocalPath;
        _session.OpenFile(path);
        RefreshSettingsDiagnostics();
        _shell.Status.Hint = $"Видео: {Path.GetFileName(path)}";
        return SceneRenderer.FileSourceId(path);
    }

    private async Task OpenVideoFileAsync()
    {
        if (_session is null)
            return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Открыть видеофайл",
            AllowMultiple = false,
            FileTypeFilter = [VideoFileType],
        }).ConfigureAwait(true);

        if (files.Count == 0)
            return;

        string path = files[0].Path.LocalPath;
        _session.OpenFile(path);
        SceneGraph fileScene = SceneRenderer.CreateFileScene(path);
        _session.SetScene(fileScene);
        _shell.LoadScene(fileScene);
        _shell.Status.Hint = $"Видео: {Path.GetFileName(path)}";
    }

    private async Task SaveMidiMapAsync()
    {
        if (_session is null)
            return;

        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить MIDI-карту",
            SuggestedFileName = "controller.map.json",
            DefaultExtension = "map.json",
            FileTypeChoices = [MidiMapFileType],
        }).ConfigureAwait(true);

        if (file is null)
            return;

        string path = file.Path.LocalPath;
        ControlMapSerializer.Save(Path.GetFileNameWithoutExtension(path), _session.ControlRouter.Bindings, path);
        _shell.Status.Hint = $"MIDI-карта сохранена: {Path.GetFileName(path)}";
    }

    private async Task LoadMidiMapAsync()
    {
        if (_session is null)
            return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Загрузить MIDI-карту",
            AllowMultiple = false,
            FileTypeFilter = [MidiMapFileType],
        }).ConfigureAwait(true);

        if (files.Count == 0)
            return;

        string path = files[0].Path.LocalPath;
        (string id, IReadOnlyList<ControlMappingEntry> entries) = ControlMapSerializer.Load(path);
        _session.ControlRouter.Load(entries);
        _shell.Status.Hint = $"MIDI-карта '{id}' ({entries.Count})";
    }

    private async Task SavePresetAsync()
    {
        if (_session is null)
            return;

        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить пресет OpenVJ",
            SuggestedFileName = "show.openvj.json",
            DefaultExtension = "openvj.json",
            FileTypeChoices = [PresetFileType],
        }).ConfigureAwait(true);

        if (file is null)
            return;

        string path = file.Path.LocalPath;
        string stem = Path.GetFileNameWithoutExtension(path);
        ScenePreset preset = _session.ExportPreset(stem, stem);
        ScenePresetSerializer.Save(preset, path);
        _shell.Status.ProjectText = preset.Title;
        _shell.Status.Hint = $"Сохранено: {Path.GetFileName(path)}";
    }

    private async Task LoadPresetAsync()
    {
        if (_session is null)
            return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Открыть пресет OpenVJ",
            AllowMultiple = false,
            FileTypeFilter = [PresetFileType],
        }).ConfigureAwait(true);

        if (files.Count == 0)
            return;

        string path = files[0].Path.LocalPath;
        ScenePreset preset = ScenePresetSerializer.Load(path);
        _session.LoadPreset(preset);

        if (preset.Banks.Count > 0)
        {
            SceneBank[] updated = _session.Banks.ToArray();
            int count = Math.Min(preset.Banks.Count, updated.Length);
            for (int i = 0; i < count; i++)
            {
                PresetBank bank = preset.Banks[i];
                updated[i] = new SceneBank(bank.Id, bank.Title, bank.Graph, bank.Sources, bank.Routes);
            }
            _shell.LoadBanks(updated, _session.EditDeck);
            _shell.LoadScene(updated[0].Graph);
        }
        else
        {
            _shell.LoadScene(preset.Graph);
        }

        _shell.Status.ProjectText = string.IsNullOrWhiteSpace(preset.Title) ? Path.GetFileNameWithoutExtension(path) : preset.Title;
        _shell.Status.Hint = $"Загружено: {Path.GetFileName(path)}";
    }

    private void OnViewportResized(int width, int height) => _session?.RequestResize(width, height);

    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _session?.ControlRouter.PendingLearn is null)
            return;

        _session.ControlRouter.CancelLearn();
        _shell.Nodes.NotifyLearnState(null);
        _shell.Status.Hint = "MIDI Learn отменён";
        e.Handled = true;
    }

    // [Command] VJ shortcuts (spec §11.4): tap, bank stepping, direct bank pads and the drawer. F9 stays the perf
    // monitor. A focused text or numeric field owns the keyboard, and only an acted-on key is marked handled.
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _session?.ControlRouter.PendingLearn is not null)
        {
            _session.ControlRouter.CancelLearn();
            _shell.Nodes.NotifyLearnState(null);
            _shell.Status.Hint = "MIDI Learn отменён";
            e.Handled = true;
            return;
        }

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

        if (e.KeyModifiers == KeyModifiers.Shift && e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            ToggleBypassNode(e.Key - Key.D1);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
            return;

        if (e.Key >= Key.D1 && e.Key <= Key.D9)
        {
            ToggleSoloNode(e.Key - Key.D1);
            e.Handled = true;
            return;
        }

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
            case Key.R:
                _shell.RecordCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F:
                _shell.PauseCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void ToggleSoloNode(int index)
    {
        List<NodeViewModel> targets = EditableNodes();
        if ((uint)index >= (uint)targets.Count)
            return;

        NodeViewModel picked = targets[index];
        bool alreadySolo = picked.Enabled && targets.All(n => ReferenceEquals(n, picked) || !n.Enabled);
        for (int i = 0; i < targets.Count; i++)
            targets[i].Enabled = alreadySolo || i == index;
    }

    private void ToggleBypassNode(int index)
    {
        List<NodeViewModel> targets = EditableNodes();
        if ((uint)index >= (uint)targets.Count)
            return;

        targets[index].Enabled = !targets[index].Enabled;
    }

    private List<NodeViewModel> EditableNodes()
    {
        List<NodeViewModel> result = new();
        foreach (NodeViewModel node in _shell.Nodes.Nodes)
        {
            if (node.Kind is NodeKind.Effect or NodeKind.Merge)
                result.Add(node);
        }

        return result;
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

    /// <summary>
    /// The inspector follows the shell's params state: a new node while it is open swaps the data context,
    /// closing the params hides it. Both <c>Params</c> and <c>IsParamsOpen</c> change, and the flag stays true
    /// when switching nodes, so the handler listens to either.
    /// </summary>
    private void OnNodesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(NodeCanvasViewModel.Params) or nameof(NodeCanvasViewModel.IsParamsOpen)))
            return;

        if (_shell.Nodes.Params is null)
        {
            _inspector?.HideInspector();
            return;
        }

        if (_inspector is null)
        {
            InspectorWindow window = new(this, () => _shell.Transport.Bpm);
            window.CloseRequested += () => _shell.Nodes.CloseParams();
            _inspector = window;
        }

        _inspector.ShowFor(_shell.Nodes.Params);
    }

    // [Command] metrics travel render thread -> Dispatcher -> status row; no GPU object crosses this boundary.
    private void OnMetrics(FrameMetrics metrics)
    {
        if (_session is null || Volatile.Read(ref _displaySuspended))
            return;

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
            _shell.UpdateVideoTimeline(metrics.HasVideo, metrics.VideoPaused, metrics.VideoPositionSeconds,
                metrics.VideoDurationSeconds);
            _shell.Nodes.UpdateControlLevels(metrics.ControlLevels);
            _shell.Nodes.UpdateControlPortLevels(metrics.ControlPortLevels);
        });
    }

    private static bool HasAnyVideoFileNode(SceneGraph graph)
    {
        foreach (SceneNode node in graph.Nodes)
        {
            if (node.Kind == NodeKind.Source
                && node.EffectId.StartsWith("src.file:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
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
        if (metrics.DegradeLabel is { Length: > 0 } degrade)
            line += " | " + degrade;

        return line;
    }

    // Teardown order: stop and join the render thread, release backend, then the swapchain, and only then
    // does Avalonia destroy the child HWND (DestroyNativeControlCore).
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        _inspector?.AllowClose(); // the owned tool window must not cancel the app's shutdown
        _inspector?.Close();      // a hidden tool window must not outlive the main window
        UnregisterDisplayHooks();
        Volatile.Write(ref _displaySuspended, true);

        ViewportSession? session = _session;
        _session = null;
        session?.Dispose();
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        _isMinimized = WindowState == WindowState.Minimized;
        UpdateDisplaySuspended();

        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0 || _wndProcHook is not null)
            return;

        _hookHwnd = hwnd;
        _wndProcHook = WndProcHook;
        Win32Properties.AddWndProcHookCallback(this, _wndProcHook);
        _wtsRegistered = WTSRegisterSessionNotification(hwnd, NotifyForThisSession);
        Guid displayGuid = GuidConsoleDisplayState;
        _powerNotifyHandle = RegisterPowerSettingNotification(hwnd, in displayGuid, DeviceNotifyWindowHandle);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty)
            return;

        _isMinimized = WindowState == WindowState.Minimized;
        UpdateDisplaySuspended();
    }

    private nint WndProcHook(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmWtsSessionChange)
        {
            int state = unchecked((int)wParam);
            if (state == WtsSessionLock)
                _isSessionLocked = true;
            else if (state == WtsSessionUnlock)
                _isSessionLocked = false;
            UpdateDisplaySuspended();
        }
        else if (msg == WmPowerBroadcast && unchecked((int)wParam) == PbtPowerSettingChange && lParam != 0)
        {
            // POWERBROADCAST_SETTING: GUID (16B) + DWORD DataLength (4B) + DWORD Data at offset 20.
            Guid setting = Marshal.PtrToStructure<Guid>(lParam);
            int length = Marshal.ReadInt32(lParam, 16);
            if (setting == GuidConsoleDisplayState && length >= 4)
            {
                int displayState = Marshal.ReadInt32(lParam, 20);
                _isDisplayOff = displayState == 0;
                UpdateDisplaySuspended();
            }
        }

        return 0;
    }

    private void UpdateDisplaySuspended()
    {
        bool suspended = _isMinimized || _isSessionLocked || _isDisplayOff;
        Volatile.Write(ref _displaySuspended, suspended);
        _session?.SetDisplaySuspended(suspended);
    }

    private void UnregisterDisplayHooks()
    {
        if (_wndProcHook is not null)
        {
            Win32Properties.RemoveWndProcHookCallback(this, _wndProcHook);
            _wndProcHook = null;
        }

        if (_powerNotifyHandle != 0)
        {
            UnregisterPowerSettingNotification(_powerNotifyHandle);
            _powerNotifyHandle = 0;
        }

        if (_wtsRegistered && _hookHwnd != 0)
        {
            WTSUnRegisterSessionNotification(_hookHwnd);
            _wtsRegistered = false;
        }

        _hookHwnd = 0;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, in Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);
}
