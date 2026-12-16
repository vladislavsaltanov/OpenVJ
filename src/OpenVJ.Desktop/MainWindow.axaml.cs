using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop;

/// <summary>
/// Window: owns the GPU session and forwards the three intents the shell publishes (pause, new scene, queued command
/// edits). The UI thread never touches the swapchain, the backend or the frame context — it only renders metric
/// snapshots and hands commands to the control queue.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly IPlatformRigFactory _factory;
    private readonly ShellViewModel _shell = new();
    private readonly Queue<FrameCommand> _preSessionCommands = new();
    private SceneGraph? _preSessionScene;
    private ViewportSession? _session;
    private InspectorWindow? _inspector;
    private SettingsWindow? _settingsWindow;
    private MetricsWindow? _metricsWindow;
    private IDisplayStateMonitor? _displayMonitor;
    private bool _isMinimized;
    private bool _displaySuspended;
    private IMonitorWindow? _monitorWindow;
    private OutputWindow? _outputWindow;
    private DispatcherTimer? _previewTimer;
    private bool _attachedOutput;
    private bool _monitorTransitioning;
    private bool _closing;
    private int _monitorAttachedIndex;
    private int _monitorFailedIndex;
    private int _monitorOverride;
    private int _lastDesiredMonitor;
    private string? _projectPath;
    private string? _savedSnapshot;
    private string? _autosaveSnapshot;
    private bool _exitConfirmed;
    private int _autosaveMinutes = 5;
    private string _autosaveMode = "separate";
    private readonly DispatcherTimer _autosaveTimer = new();

    /// <summary>Runtime-XAML constructor: resolves the rig factory installed by <c>OpenVJDesktop.Run</c>.</summary>
    public MainWindow()
        : this(App.PlatformFactory
            ?? throw new InvalidOperationException("OpenVJDesktop.Run must install a platform rig factory."))
    {
    }

    public MainWindow(IPlatformRigFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;

        // Harness override (no user-facing UI): OPENVJ_MONITOR=1..8 pins the monitor display for automated runs.
        if (int.TryParse(Environment.GetEnvironmentVariable("OPENVJ_MONITOR"), out int monitorOverride)
            && monitorOverride is >= 1 and <= 8)
        {
            _monitorOverride = monitorOverride;
        }

        InitializeComponent();
        DataContext = _shell;

        ViewportHost viewport = ResolveViewport();
        viewport.Ready += OnViewportReady;
        viewport.Resized += OnViewportResized;

        // Wiring only: queue early UI edits made during async session startup so nothing is silently dropped.
        _shell.CommandSink = command =>
        {
            if (_session is { } live)
                return live.Commands.TryEnqueue(command);

            if (_preSessionCommands.Count < 256)
                _preSessionCommands.Enqueue(command);
            return true;
        };
        _shell.DeckGraphProvider = deck => _session?.GraphOf(deck);
        _shell.BankGraphProvider = index => _session is not null && (uint)index < (uint)_session.Banks.Count
            ? _session.Banks[index]
            : null;
        _shell.PauseChanged += paused => _session?.SetPaused(paused);
        _shell.AudioMonitorChanged += (volume, muted) => _session?.SetAudioMonitor(volume, muted);
        _shell.SceneChanged += graph =>
        {
            if (_session is null)
            {
                _preSessionScene = graph;
                return;
            }

            _session.SetScene(graph);
            if (_session.CurrentFile is not null && !HasAnyVideoFileNode(graph))
            {
                _session.CloseFile();
                _shell.UpdateVideoTimeline(false, false, 0, 0);
            }
        };
        _shell.LoadScene(SceneRenderer.DefaultScene); // default chain before the GPU session starts
        _shell.Nodes.MonitorLabelsProvider = BuildMonitorLabels; // lazy: read when the Output params popup opens
        _shell.Nodes.PropertyChanged += OnNodesPropertyChanged;
        _shell.PropertyChanged += OnShellPropertyChanged;
        _shell.OutputWindowRequested = open =>
        {
            if (open)
                OpenOutputWindow();
            else
                _ = CloseOutputWindowAsync();
        };
        _shell.ToggleMetricsWindowRequested = ToggleMetricsWindow;

        KeyDown += OnKeyDown;
        _autosaveTimer.Tick += OnAutosaveTick;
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

    /// <summary>
    /// [Command] Wires the live hover previews (nodes and palette): hover publishes which ids it wants, the
    /// render thread fills the stores at ~30 Hz, and one ~30 Hz UI timer copies the bytes into the card/row
    /// bitmaps. The UI thread never sees a GPU texture — it only moves ready bytes (invariant 4).
    /// </summary>
    private void AttachNodePreviews(ViewportSession session)
    {
        _shell.Nodes.PreviewRequestsChanged += () => session.NodePreviews.SetRequests(_shell.Nodes.PreviewRequests);
        session.NodePreviews.SetRequests(_shell.Nodes.PreviewRequests);
        _shell.Effects.PaletteRequestsChanged += () => session.PalettePreviews.SetRequests(_shell.Effects.PreviewRequests);
        session.PalettePreviews.SetRequests(_shell.Effects.PreviewRequests);

        _previewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _previewTimer.Tick += (_, _) =>
        {
            if (_session is null || _isMinimized || Volatile.Read(ref _displaySuspended))
                return;

            _shell.Nodes.RefreshPreviews(session.NodePreviews);
            _shell.Effects.RefreshPreviews(session.PalettePreviews);
        };
        _previewTimer.Start();
    }

    /// <summary>[Command] Stops the preview timer; safe to call when the session never started.</summary>
    private void DetachNodePreviews()
    {
        _previewTimer?.Stop();
        _previewTimer = null;
    }

    /// <summary>
    /// Startup adapter preference: OPENVJ_ADAPTER_INDEX=&lt;dxgi index&gt; (or "auto") for automated
    /// profiling runs, otherwise the saved setting. Runs off the UI thread (DXGI enumeration).
    /// </summary>
    private RenderAdapterIdentity? ResolveStartupAdapter(AppSettings settings)
    {
        string? overrideIndex = Environment.GetEnvironmentVariable("OPENVJ_ADAPTER_INDEX");
        if (string.IsNullOrWhiteSpace(overrideIndex))
            return settings.RenderAdapter;

        if (string.Equals(overrideIndex.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            return null;

        if (int.TryParse(overrideIndex, out int dxgiIndex))
        {
            foreach (RenderAdapterInfo adapter in _factory.EnumerateRenderAdapters())
            {
                if (adapter.DxgiIndex == dxgiIndex)
                    return adapter.Identity;
            }
        }

        System.Diagnostics.Trace.WriteLine($"[adapter] OPENVJ_ADAPTER_INDEX='{overrideIndex}' did not match a hardware adapter; using the saved setting.");
        return settings.RenderAdapter;
    }

    private async void OnViewportReady(nint childHwnd, int width, int height)
    {        if (_session is not null)
            return; // the child window is created once per attach: never replace a live GPU rig

        _shell.Status.Hint = "Инициализация GPU, камеры и инференса…";

        ViewportSession session;
        AppSettings startupSettings = AppSettingsStore.Load();
        try
        {
            // Camera/MF startup, ONNX session creation and the MIDI/WASAPI opens can take seconds. The rig is
            // built off the UI thread (spec §11.5: a frozen UI is a bug) and the render thread starts only once
            // every platform piece it reads is ready.
            session = await Task.Run(() =>
            {
                RenderAdapterIdentity? preferred = ResolveStartupAdapter(startupSettings);
                bool tearing = Environment.GetEnvironmentVariable("OPENVJ_TEARING") == "1"
                    || startupSettings.RenderTearing;
                // The live capture pool is sized from the saved record resolution (0 = 1080p): a fixed 720p
                // pool would upscale every camera/synthetic frame before effects and the encoder.
                IPlatformRig rig = _factory.Create(childHwnd, width, height, preferred, tearing,
                    startupSettings.Ffmpeg.RecordWidth, startupSettings.Ffmpeg.RecordHeight);
                try
                {
                    return new ViewportSession(rig, OnMetrics);
                }
                catch
                {
                    rig.Dispose(); // the session never took ownership
                    throw;
                }
            });
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"[session] initialization failed: {exception}");
            _shell.Status.Hint = $"Инициализация не удалась: {exception.Message}";
            return;
        }

        _session = session;
        _shell.Status.Hint = "Готово";
        if (_preSessionScene is { } pendingScene)
        {
            _preSessionScene = null;
            session.SetScene(pendingScene);
        }

        while (_preSessionCommands.TryDequeue(out FrameCommand early))
            session.Commands.TryEnqueue(early);

        // The child window is created before the first layout pass, so Ready often carries 1x1; a resize that
        // arrived while the session was starting had nowhere to go. Apply the laid-out size before the render
        // thread presents its first frame, or the whole preview stays a stretched single pixel.
        (int startupWidth, int startupHeight) = ResolveViewport().PixelSize;
        if (startupWidth > 1 && startupHeight > 1)
            _session.RequestResize(startupWidth, startupHeight);

        _session.SetDisplaySuspended(Volatile.Read(ref _displaySuspended));
        _session.SetAudioMonitor((float)_shell.AudioVolume, _shell.IsAudioMuted);
        _session.ThrottlePreviewOnRecord = startupSettings.ThrottlePreviewOnRecord;
        // The palette lists what the engine actually registered: titles, params and categories come from there.
        _shell.LoadCatalog(_session.Effects);

        AttachNodePreviews(session);

        // The drawer mirrors the session's clock and bank grid.
        _shell.AttachTransport(_session.Transport);
        _shell.LoadBanks(_session.Banks, _session.EditDeck);
        _shell.RecordToggle = async () =>
        {
            if (_session is null)
                return null;
            if (_session.IsRecording)
            {
                await _session.StopRecordingAsync().ConfigureAwait(true);
                return null;
            }

            return _session.StartRecording();
        };
        _shell.RecordStopSummary = () => _session?.LastRecordingSummary;
        _shell.RecordStartSummary = () => _session?.LastRecordingNote;

        // Offline render: the session drives the headless pass and reports frames; the shell shows them in the status row.
        _shell.RenderRequested = async onProgress =>
        {
            if (_session is null)
                return;

            (string path, long frames, long written, long failed, string? error) = string.IsNullOrEmpty(_session.CurrentFile)
                ? await _session.RenderCurrentSceneAsync(outputPath: null, onProgress).ConfigureAwait(true)
                : await _session.RenderFileAsync(outputPath: null, onProgress).ConfigureAwait(true);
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
        _shell.SetRenderAdapterContext(
            session.RenderAdapters, startupSettings.RenderAdapter, session.AdapterFallbackWarning);
        _shell.RenderTearingEnabled = startupSettings.RenderTearing;
        _shell.RenderTearingChanged = enabled =>
        {
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.RenderTearing = enabled;
                AppSettingsStore.Save(settings);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[present] saving tearing choice failed: {exception.Message}");
            }
        };
        _shell.LoadAutosaveSettings(startupSettings.AutosaveMinutes, startupSettings.AutosaveMode);
        _shell.AutosaveSettingsChanged = () =>
        {
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.AutosaveMinutes = _shell.AutosaveMinutesValue;
                settings.AutosaveMode = _shell.AutosaveModeValue;
                AppSettingsStore.Save(settings);
                ApplyAutosaveSettings(settings.AutosaveMinutes, settings.AutosaveMode);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[autosave] saving settings failed: {exception.Message}");
            }
        };
        ApplyAutosaveSettings(startupSettings.AutosaveMinutes, startupSettings.AutosaveMode);
        _shell.LoadFfmpegSettings(startupSettings.Ffmpeg);
        _shell.ThrottlePreviewOnRecord = startupSettings.ThrottlePreviewOnRecord;
        _shell.ThrottlePreviewOnRecordChanged = enabled =>
        {
            _session?.ThrottlePreviewOnRecord = enabled;
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.ThrottlePreviewOnRecord = enabled;
                AppSettingsStore.Save(settings);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[record] saving preview throttle failed: {exception.Message}");
            }
        };
        _shell.SetRecordingRecovery(session.PendingRecordingRecovery.Count);
        _shell.RecoverRecordingRequested = () =>
        {
            _ = Task.Run(() =>
            {
                string summary = session.RecoverPendingRecordings();
                Dispatcher.UIThread.Post(() =>
                {
                    _shell.ClearRecordingRecovery();
                    _shell.Status.Hint = summary;
                });
            });
        };
        _shell.SaveFfmpegRequested = () =>
        {
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.Ffmpeg = _shell.CaptureFfmpegSettings();
                AppSettingsStore.Save(settings);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[ffmpeg] saving settings failed: {exception.Message}");
            }
        };
        _shell.SaveRecordingPresetRequested = name =>
        {
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.Ffmpeg = _shell.CaptureFfmpegSettings();
                settings.Ffmpeg.UserPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.Ordinal));
                settings.Ffmpeg.UserPresets.Add(new RecordingPreset { Name = name, Values = _shell.CaptureFfmpegSettings() });
                AppSettingsStore.Save(settings);
                _shell.LoadFfmpegSettings(settings.Ffmpeg);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[ffmpeg] saving preset failed: {exception.Message}");
            }
        };
        _shell.DeleteRecordingPresetRequested = name =>
        {
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.Ffmpeg.UserPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.Ordinal));
                AppSettingsStore.Save(settings);
                _shell.LoadFfmpegSettings(settings.Ffmpeg);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[ffmpeg] deleting preset failed: {exception.Message}");
            }
        };
        _shell.BrowseFfmpegRequested = async () =>
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выбрать ffmpeg.exe",
                AllowMultiple = false,
                FileTypeFilter = [FfmpegFileType],
            }).ConfigureAwait(true);
            if (files.Count > 0 && LocalPathOf(files[0]) is { } ffmpegPath)
            {
                _shell.FfmpegPathText = ffmpegPath;
                _ffmpegProbedPath = null;
                KickFfmpegProbe();
            }
        };
        _shell.BrowseRecordDirectoryRequested = async () =>
        {
            try
            {
                IReadOnlyList<Avalonia.Platform.Storage.IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Папка записи",
                    AllowMultiple = false,
                }).ConfigureAwait(true);
                if (folders.Count > 0 && LocalPathOf(folders[0]) is { } folderPath)
                    _shell.RecordDirectoryText = folderPath;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[record] folder picker failed: {exception.GetType().Name}: {exception.Message}");
                _shell.Status.Hint = $"Не удалось выбрать папку: {exception.Message}";
            }
        };
        _shell.DownloadFfmpegRequested = () =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://www.gyan.dev/ffmpeg/builds/#release-builds") { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[ffmpeg] opening the download page failed: {exception.Message}");
            }
        };
        _shell.RenderAdapterChanged = index =>
        {
            try
            {
                AppSettings settings = AppSettingsStore.Load();
                settings.RenderAdapter = _shell.RenderAdapterIdentityAt(index);
                AppSettingsStore.Save(settings);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[adapter] saving the selection failed: {exception.Message}");
            }
        };
        _savedSnapshot = CurrentPresetJson(out _); // the untouched default scene starts clean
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
        _shell.Nodes.PickAssetFileRequested = PickAssetFileAsync;
        _shell.Nodes.GetEditDeckTag = () => _session?.EditDeck == OpenVJ.Control.Banks.Deck.B ? "B" : "A";
        _shell.Nodes.QueryAssetStatus = key => _session is not null && _session.Assets.TryGetStatus(key, out AssetStatus status)
            ? status
            : null;
        _shell.Nodes.SubscribeAssetStatus = handler =>
        {
            if (_session is { } session)
                session.Assets.StatusChanged += handler;
        };
        _shell.Nodes.UnsubscribeAssetStatus = handler =>
        {
            if (_session is { } session)
                session.Assets.StatusChanged -= handler;
        };
        _shell.Nodes.QueryAudioCatalog = () => _session?.AudioStreams?.Catalog;
        _shell.Nodes.QueryAudioStreamStatus = key => _session?.AudioStreams?.DescribeStatus(key) ?? string.Empty;
        _shell.Nodes.QueryAudioBands = (key, destination) => _session?.TryCopyAudioBands(key, destination) ?? false;
        _shell.Nodes.QueryAudioFileState = key =>
            _session is not null && _session.TryGetAudioFileState(key, out AudioFileState audioFileState)
                ? audioFileState
                : null;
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

        if (Environment.GetEnvironmentVariable("OPENVJ_PRESET") is { Length: > 0 } presetPath
            && File.Exists(presetPath))
        {
            _ = ApplyPresetFileWithRestoreCheckAsync(presetPath);
        }
    }

    private static readonly FilePickerFileType PresetFileType = new("OpenVJ Preset (scene/3)")
    {
        Patterns = ["*.openvj.json", "*.json"],
    };

    private static readonly FilePickerFileType VideoFileType = new("Video Files")
    {
        Patterns = ["*.mp4", "*.mov", "*.mkv", "*.avi", "*.wmv"],
    };

    private static readonly FilePickerFileType ImageFileType = new("Image Files")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"],
    };

    private static readonly FilePickerFileType AudioFileType = new("Audio Files")
    {
        Patterns = ["*.mp3", "*.wav", "*.m4a", "*.flac", "*.aac", "*.ogg", "*.wma", "*.mp4"],
    };

    private static readonly FilePickerFileType MidiMapFileType = new("OpenVJ MIDI Map (OpenVJ.map/1)")
    {
        Patterns = ["*.map.json", "*.json"],
    };

    private bool _ffmpegProbing;
    private string? _ffmpegProbedPath;

    private void KickFfmpegProbe()
    {
        string? path = FfmpegLocator.ResolvePath(_shell.FfmpegPathText);
        if (_ffmpegProbedPath == path || _ffmpegProbing)
            return;

        _ffmpegProbing = true;
        _ffmpegProbedPath = path;
        if (path is null)
        {
            _ffmpegProbing = false;
            _shell.SetFfmpegProbeResult(null, null);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                FfmpegProbeResult result = await FfmpegLocator.ProbeAsync(path).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(
                    () => _shell.SetFfmpegProbeResult(result.Version, result.WorkingCodecs));
            }
            catch (Exception exception)
            {
                await Dispatcher.UIThread.InvokeAsync(
                    () => _shell.SetFfmpegProbeResult($"ffmpeg: проба не удалась ({exception.Message})", null));
            }
            finally
            {
                _ffmpegProbing = false;
            }
        });
    }

    private void RefreshSettingsDiagnostics()
    {
        KickFfmpegProbe();
        if (_session is null)
            return;

        SessionDiagnostics diag = _session.GetDiagnostics();
        _shell.UpdateDiagnostics(diag.Capture, diag.Mask, diag.Audio, diag.Midi, diag.Quality, diag.OpenFile);
    }

    private static readonly FilePickerFileType FfmpegFileType = new("ffmpeg executable")
    {
        Patterns = ["ffmpeg.exe"],
    };

    /// <summary>
    /// A picker item's local path. Use the Avalonia helper instead of <c>Path.LocalPath</c>: for drive roots (or when
    /// the URI builder fails) <c>Path</c> is a relative URI and <c>LocalPath</c> throws (crash on folder pick).
    /// </summary>
    internal static string? LocalPathOf(IStorageItem? item) => item?.TryGetLocalPath();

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

        if (files.Count == 0 || LocalPathOf(files[0]) is not { } path)
            return null;

        _shell.Status.Hint = $"Загрузка видео: {Path.GetFileName(path)}…";
        try
        {
            await _session.OpenFileAsync(path).ConfigureAwait(true);
            RefreshSettingsDiagnostics();
            _shell.Status.Hint = $"Видео: {Path.GetFileName(path)}";
            return SceneRenderer.FileSourceId(path);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            _shell.Status.Hint = $"Не удалось открыть видео: {exception.Message}";
            return null;
        }
    }

    private async Task<string?> PickAssetFileAsync(string effectId)
    {
        bool isImage = string.Equals(effectId, OpenVJ.Core.Scene.AssetPathKey.ImageEffectId, StringComparison.Ordinal);
        bool isAudio = string.Equals(effectId, OpenVJ.Core.Scene.ControlNodeCatalog.AudioFileId, StringComparison.Ordinal);
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = isImage ? "Выбрать изображение" : isAudio ? "Выбрать аудиофайл" : "Выбрать видео для цикла",
            AllowMultiple = false,
            FileTypeFilter = [isImage ? ImageFileType : isAudio ? AudioFileType : VideoFileType],
        }).ConfigureAwait(true);

        return files.Count == 0 ? null : LocalPathOf(files[0]);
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

        if (files.Count == 0 || LocalPathOf(files[0]) is not { } path)
            return;

        _shell.Status.Hint = $"Загрузка видео: {Path.GetFileName(path)}…";
        try
        {
            await _session.OpenFileAsync(path).ConfigureAwait(true);
            if (_session is null || !string.Equals(_session.CurrentFile, path, StringComparison.Ordinal))
                return;

            SceneGraph fileScene = SceneRenderer.CreateFileScene(path);
            _session.SetScene(fileScene);
            _shell.LoadScene(fileScene, recordInHistory: true);
            _shell.Status.Hint = $"Видео: {Path.GetFileName(path)}";
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer open or closed cleanly.
        }
        catch (Exception exception)
        {
            _shell.Status.Hint = $"Не удалось открыть видео: {exception.Message}";
        }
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

        if (file is null || LocalPathOf(file) is not { } path)
            return;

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

        if (files.Count == 0 || LocalPathOf(files[0]) is not { } path)
            return;

        (string id, IReadOnlyList<ControlMappingEntry> entries) = ControlMapSerializer.Load(path);
        _session.ControlRouter.Load(entries);
        _shell.Status.Hint = $"MIDI-карта '{id}' ({entries.Count})";
    }

    private async Task<bool> SavePresetAsync()
    {
        if (_session is null)
            return false;

        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить пресет OpenVJ",
            SuggestedFileName = "show.openvj.json",
            DefaultExtension = "openvj.json",
            FileTypeChoices = [PresetFileType],
        }).ConfigureAwait(true);

        if (file is null || LocalPathOf(file) is not { } path)
            return false;

        string stem = Path.GetFileNameWithoutExtension(path);
        ScenePreset preset = _session.ExportPreset(stem, stem);
        ScenePresetSerializer.Save(preset, path);
        _projectPath = path;
        _savedSnapshot = ScenePresetSerializer.Serialize(preset);
        _shell.Status.ProjectText = preset.Title;
        _shell.Status.Hint = $"Сохранено: {Path.GetFileName(path)}";
        return true;
    }

    /// <summary>[Query] Current session preset serialized for dirty comparison; null without a session.</summary>
    private string? CurrentPresetJson(out ScenePreset? preset)
    {
        preset = null;
        if (_session is null)
            return null;

        string stem = _projectPath is not null ? Path.GetFileNameWithoutExtension(_projectPath) : "project";
        preset = _session.ExportPreset(stem, stem);
        return ScenePresetSerializer.Serialize(preset);
    }

    /// <summary>[Query] True when the live project differs from the last saved/loaded snapshot.</summary>
    private bool IsDirty()
        => _session is not null && CurrentPresetJson(out _) != _savedSnapshot;

    /// <summary>[Command] Ctrl+S path: write to the current project file, or Save As when untitled.</summary>
    private async Task<bool> SaveProjectAsync()
    {
        if (_session is null)
            return false;

        if (_projectPath is null)
            return await SavePresetAsync().ConfigureAwait(true);

        try
        {
            string stem = Path.GetFileNameWithoutExtension(_projectPath);
            ScenePreset preset = _session.ExportPreset(stem, stem);
            ScenePresetSerializer.Save(preset, _projectPath);
            _savedSnapshot = ScenePresetSerializer.Serialize(preset);
            _shell.Status.Hint = $"Сохранено: {Path.GetFileName(_projectPath)}";
            return true;
        }
        catch (Exception exception)
        {
            _shell.Status.Hint = $"Не удалось сохранить: {exception.Message}";
            return false;
        }
    }

    private void ApplyAutosaveSettings(int minutes, string mode)
    {
        _autosaveMinutes = Math.Clamp(minutes, 0, 60);
        _autosaveMode = mode is "project" or "appdata" ? mode : "separate";
        _autosaveTimer.Interval = TimeSpan.FromMinutes(Math.Max(_autosaveMinutes, 1));
        _autosaveTimer.IsEnabled = _autosaveMinutes > 0;
    }

    private void OnAutosaveTick(object? sender, EventArgs e)
    {
        if (_session is null || _autosaveMinutes <= 0)
            return;

        string? path = AppSettingsStore.AutosavePath(_autosaveMode, _projectPath);
        if (path is null)
            return;

        string? json = CurrentPresetJson(out ScenePreset? preset);
        if (json is null || preset is null || json == _autosaveSnapshot)
            return;

        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            ScenePresetSerializer.Save(preset, path);
            _autosaveSnapshot = json;
            if (_autosaveMode == "project")
                _savedSnapshot = json; // the project file itself is the autosave target: it is current now
            _shell.Status.Hint = $"Автосейв: {Path.GetFileName(path)}";
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"[autosave] write failed: {exception.Message}");
        }
    }

    private async Task ConfirmExitAsync()
    {
        ConfirmChoice choice = await ConfirmWindow.Show(this,
            "В проекте есть несохранённые изменения.",
            "Сохранить", "Не сохранять", "Отмена").ConfigureAwait(true);
        if (choice == ConfirmChoice.Cancel)
            return;
        if (choice == ConfirmChoice.Primary && !await SaveProjectAsync().ConfigureAwait(true))
            return;

        _exitConfirmed = true;
        Close();
    }

    private async Task MaybeRestoreStartupAutosaveAsync()
    {
        if (_session is null || _projectPath is not null || _autosaveMode == "project")
            return;

        string path = AppSettingsStore.AutosavePath("appdata", null)!;
        if (!File.Exists(path))
            return;

        ConfirmChoice choice = await ConfirmWindow.Show(this,
            "Найден автосейв от прошлого запуска. Восстановить его?",
            "Восстановить", "Отбросить").ConfigureAwait(true);
        if (choice == ConfirmChoice.Primary)
        {
            ApplyPresetFile(path);
            _projectPath = null; // restored autosave is not the saved project yet
            _savedSnapshot = null;
        }
        else if (choice == ConfirmChoice.Secondary)
        {
            try
            {
                File.Delete(path);
                _autosaveSnapshot = null;
            }
            catch (IOException)
            {
                // A locked autosave left behind is retried on the next start; never block startup on it.
            }
        }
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

        if (files.Count == 0 || LocalPathOf(files[0]) is not { } path)
            return;

        await ApplyPresetFileWithRestoreCheckAsync(path).ConfigureAwait(true);
    }

    private ScenePreset ApplyPresetFile(string path)
    {
        ScenePreset preset = ScenePresetSerializer.Load(path);
        if (_session is not null)
        {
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
                _shell.LoadScene(updated[0].Graph, recordInHistory: true);
            }
            else
            {
                _shell.LoadScene(preset.Graph, recordInHistory: true);
            }
        }

        _projectPath = path;
        _savedSnapshot = CurrentPresetJson(out _);
        _shell.Status.ProjectText = string.IsNullOrWhiteSpace(preset.Title) ? Path.GetFileNameWithoutExtension(path) : preset.Title;
        _shell.Status.Hint = $"Загружено: {Path.GetFileName(path)}";
        return preset;
    }

    /// <summary>
    /// Loads a project file, then (separate-autosave mode) offers a newer sibling .autosave file instead.
    /// Restoring keeps the project path, so the restored state stays dirty against the project snapshot.
    /// </summary>
    private async Task ApplyPresetFileWithRestoreCheckAsync(string path)
    {
        ScenePreset preset = ApplyPresetFile(path);
        if (_session is null || _autosaveMode != "separate")
            return;

        string? sibling = AppSettingsStore.AutosavePath("separate", path);
        if (sibling is null || !File.Exists(sibling)
            || File.GetLastWriteTimeUtc(sibling) <= File.GetLastWriteTimeUtc(path))
            return;

        ConfirmChoice choice = await ConfirmWindow.Show(this,
            "Найден более новый автосейв этого проекта. Восстановить его?",
            "Восстановить автосейв", "Загрузить проект").ConfigureAwait(true);
        if (choice != ConfirmChoice.Primary)
            return;

        ApplyPresetFile(sibling);
        _projectPath = path;
        _savedSnapshot = ScenePresetSerializer.Serialize(preset);
    }

    private void OnViewportResized(int width, int height) => _session?.RequestResize(width, height);

    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        // Emergency kill: the tunnel fires before focused text/numeric fields, and the NOACTIVATE monitor popup
        // leaves focus here, so these chords work in the stuck states. Ctrl+Alt+Shift+O is the advertised one:
        // Windows reserves Alt+Esc for window switching, which eats the Alt+Shift+Esc alias in practice.
        bool ctrlAltShift = e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if ((e.Key == Key.O && ctrlAltShift)
            || (e.Key == Key.Escape
                && e.KeyModifiers.HasFlag(KeyModifiers.Alt)
                && e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            DisableExtraOutputs();
            e.Handled = true;
            return;
        }

        if (TryHandleUndoRedoHotkey(e, this))
            return;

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

        if (e.Key == Key.F10)
        {
            ToggleMetricsWindow();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && !e.KeyModifiers.HasFlag(KeyModifiers.Alt | KeyModifiers.Shift))
        {
            e.Handled = true;
            _ = SaveProjectAsync();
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
    private static bool IsEditingTextIn(TopLevel? root)
    {
        Visual? current = root?.FocusManager?.GetFocusedElement() as Visual;
        while (current is not null)
        {
            if (current is TextBox or NumericUpDown)
                return true;
            current = current.GetVisualParent();
        }

        return false;
    }

    private bool IsEditingText() => IsEditingTextIn(this);

    private bool TryHandleUndoRedoHotkey(KeyEventArgs e, TopLevel? focusRoot)
    {
        if (e.Handled)
            return false;

        bool primaryMod = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (!primaryMod || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            return false;
        if (IsEditingTextIn(focusRoot))
            return false;

        bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (e.Key == Key.Z && !isShift)
        {
            if (FindNodeCanvas()?.CancelActiveInteraction() == true)
            {
                e.Handled = true;
                return true;
            }

            _shell.UndoCommand.Execute(null);
            e.Handled = true;
            return true;
        }

        if ((e.Key == Key.Z && isShift) || (e.Key == Key.Y && !isShift))
        {
            _shell.RedoCommand.Execute(null);
            e.Handled = true;
            return true;
        }

        return false;
    }

    private NodeCanvas? FindNodeCanvas()
        => this.FindControl<Shell>("ShellRoot")?.FindControl<NodeCanvas>("NodeCanvasView")
            ?? this.GetVisualDescendants().OfType<NodeCanvas>().FirstOrDefault();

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
            window.KeyDownForwarded += e => TryHandleUndoRedoHotkey(e, window);
            _inspector = window;
        }

        _inspector.ShowFor(_shell.Nodes.Params);
    }

    /// <summary>
    /// The settings window follows the shell's settings flag: opening lazily creates the hidden tool window,
    /// closing hides it. The window owns no state of its own — <c>IsSettingsOpen</c> stays the single switch.
    /// </summary>
    private void OnShellPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.IsSettingsOpen))
            return;

        if (!_shell.IsSettingsOpen)
        {
            _settingsWindow?.HideSettings();
            return;
        }

        if (_settingsWindow is null)
        {
            SettingsWindow window = new(this, _shell);
            window.CloseRequested += () => _shell.CloseSettingsCommand.Execute(null);
            _settingsWindow = window;
        }

        _settingsWindow.ShowSettings();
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
        ViewportSession? session = _session;
        Dispatcher.UIThread.Post(() =>
        {
            _shell.Status.HudText = line;
            _shell.RefreshTransport();
            _shell.UpdateVideoTimeline(metrics.HasVideo, metrics.VideoPaused, metrics.VideoPositionSeconds,
                metrics.VideoDurationSeconds);
            _shell.Nodes.UpdateControlLevels(metrics.ControlLevels);
            _shell.Nodes.UpdateControlPortLevels(metrics.ControlPortLevels);
            _shell.UpdateOutputAudio(metrics.OutputAudioLevel, metrics.OutputAudioDb);
            _shell.Nodes.UpdateOutputAudioLevel(metrics.OutputAudioLevel, metrics.OutputAudioDb);
            _shell.RecordingDropsText = session is { IsRecording: true } && session.RecordingDroppedFrames > 0
                ? $"пропущено кадров записи: {session.RecordingDroppedFrames}"
                : string.Empty;
            if (_metricsWindow is { IsVisible: true })
                _metricsWindow.Update(BuildMetricsReport(metrics, session, _shell.ThrottlePreviewOnRecord));
            ReconcileMonitor(metrics.MonitorIndex);
        });
    }

    private void ToggleMetricsWindow()
    {
        if (_metricsWindow is { IsVisible: true })
        {
            _metricsWindow.HideMetrics();
            return;
        }

        if (_metricsWindow is null)
            _metricsWindow = new MetricsWindow(this);
        _metricsWindow.ShowMetrics();
    }

    private static string BuildMetricsReport(FrameMetrics m, ViewportSession? session, bool throttlePreview)
    {
        var text = new StringBuilder(640);
        text.AppendLine("OpenVJ — метрики");
        text.AppendLine(FormattableString.Invariant(
            $"fps {m.Fps:0.0}   frame avg {m.MsAvg:0.00} ms   p95 {m.MsP95:0.00} ms   alloc {m.AllocBytesPerFrame} B/frame"));
        text.AppendLine(FormattableString.Invariant(
            $"work avg {m.WorkMsAvg:0.00} ms   p95 {m.WorkMsP95:0.00} ms   (авто-деградация смотрит на work p95)"));
        text.AppendLine(FormattableString.Invariant(
            $"pacer miss {m.PacerMisses}/{m.PacerFrames}   late p50 {m.PacerLateP50Ms:0.00} ms   p95 {m.PacerLateP95Ms:0.00} ms   p99 {m.PacerLateP99Ms:0.00} ms"));
        text.AppendLine(FormattableString.Invariant(
            $"acquire {m.AcquireWaitAvgMs:0.00} ms   present {m.PresentCallAvgMs:0.00} ms   e2p {(m.EventToPixelMs is { } e2p ? $"{e2p:0.0} ms" : "—")}"));
        text.AppendLine(FormattableString.Invariant(
            $"source: {(m.SourceSuffix.Length > 0 ? m.SourceSuffix : "-")}   deck: {m.DeckText}   bpm: {m.Bpm:0.##}"));
        string degrade = m.DegradeLabel.Length > 0 ? m.DegradeLabel : "полное качество";
        text.AppendLine($"quality: {degrade}   half-res: {(m.HalfResActive ? "да" : "нет")}   frame-skip: {(m.FrameSkipActive ? "да" : "нет")}");
        text.AppendLine($"recording: {(m.Recording ? "да" : "нет")}   preview throttle: {(throttlePreview ? "вкл" : "выкл")}");
        text.AppendLine(FormattableString.Invariant(
            $"mask: {(m.MaskProvider.Length > 0 && m.MaskHertz is { } mhz ? $"{m.MaskProvider} {mhz:0} Hz" : "не активна")}   audio: {(m.AudioPeak is { } peak ? $"{peak:0.00}" : "—")} / {m.OutputAudioDb:0.#} dB"));
        text.AppendLine($"drops: capture {m.CaptureDroppedFrames}   file {m.FileDroppedFrames}   mask {m.MaskDroppedFrames}");
        if (m.StressMs is { } stress)
            text.AppendLine(FormattableString.Invariant($"stress: {stress:0.00} ms"));
        if (m.MonitorActive)
            text.AppendLine($"monitor: {m.MonitorIndex}");
        if (session is not null)
        {
            text.AppendLine(FormattableString.Invariant(
                $"record frames: captured {session.RecordedFrames}   written {session.RecordingWrittenFrames}   dropped {session.RecordingDroppedFrames}   failures {session.RecordingWriteFailures}"));
            text.AppendLine($"encoder: {session.RecordingEncoderName ?? "—"}   {session.RecordingCodecConfiguration ?? "—"}");
            text.AppendLine($"pipeline: {session.RecordingPipelineStats ?? "—"}");
        }

        return text.ToString();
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
        if (metrics.DegradeLabel is { Length: > 0 } degrade)
            line = degrade + " | " + line;

        // Source label travels on the metrics snapshot (spec §5): the HUD never queries the capture source.
        if (metrics.SourceSuffix.Length > 0)
            line += "   + " + metrics.SourceSuffix;

        // Mask and stress lines appear only while active: both fields are null/empty when inactive.
        if (metrics.MaskProvider is { Length: > 0 } provider && metrics.MaskHertz is { } hertz)
        {
            line += string.Format(" | mask {0} {1:0} Hz", provider, hertz);
            if (metrics.MaskAgeMs is { } ageMs && metrics.MaskAgeFrames is { } ageFrames)
                line += string.Format(" ({0:0.0} ms/{1}f)", ageMs, ageFrames);
        }
        if (metrics.CaptureDroppedFrames > 0 || metrics.FileDroppedFrames > 0 || metrics.MaskDroppedFrames > 0)
            line += string.Format(" | drop cap:{0} file:{1} mask:{2}",
                metrics.CaptureDroppedFrames, metrics.FileDroppedFrames, metrics.MaskDroppedFrames);
        if (metrics.EventToPixelMs is { } e2p)
            line += string.Format(" | e2p {0:0.0} ms", e2p);
        if (metrics.StressMs is { } stressMs)
            line += string.Format(" | stress {0:0.00} ms", stressMs);
        if (metrics.PacerFrames > 0)
        {
            line += string.Format(" | pacer miss {0}/{1} late p50 {2:0.00} p95 {3:0.00} p99 {4:0.00}ms acq {5:0.00}ms pres {6:0.00}ms",
                metrics.PacerMisses, metrics.PacerFrames, metrics.PacerLateP50Ms,
                metrics.PacerLateP95Ms, metrics.PacerLateP99Ms, metrics.AcquireWaitAvgMs, metrics.PresentCallAvgMs);
        }
        if (metrics.AudioPeak is { } audio)
            line += string.Format(" | aud {0:0.00}", audio);
        if (metrics.MonitorActive)
            line += string.Format(" | monitor {0}", metrics.MonitorIndex);

        return line;
    }

    /// <summary>
    /// [Query] Labels for the Output node's monitor picker: display number, name, pixel size and which screen
    /// hosts this window. Evaluated when the popup opens, never per tick.
    /// </summary>
    private IReadOnlyList<string> BuildMonitorLabels()
    {
        IReadOnlyList<Screen> screens = Screens.All;
        Screen? owner = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        List<MonitorLabel> labels = new(screens.Count);
        for (int i = 0; i < screens.Count; i++)
        {
            Screen screen = screens[i];
            string name = screen.DisplayName ?? string.Empty;
            if (name.StartsWith(@"\\.\", StringComparison.Ordinal))
                name = name[4..];
            if (name.Length == 0)
                name = $"Дисплей {i + 1}";

            bool isOwner = ReferenceEquals(screen, owner)
                || (screen.DisplayName is { Length: > 0 } displayName
                    && string.Equals(displayName, owner?.DisplayName, StringComparison.Ordinal));
            labels.Add(new MonitorLabel(name, screen.Bounds.Width, screen.Bounds.Height, isOwner));
        }

        return MonitorDisplay.BuildLabels(labels);
    }

    /// <summary>
    /// [Command] UI thread: the Output node's monitor setting decides whether one native popup exists for one
    /// display. Runs on every metrics tick, but triggers async attach/detach only when the desired setting changes.
    /// </summary>
    private void ReconcileMonitor(int desiredSetting)
    {
        if (_session is null || _closing || _monitorTransitioning)
            return;

        int desired = _monitorOverride > 0 ? _monitorOverride : desiredSetting;
        _lastDesiredMonitor = desired;

        if (_monitorFailedIndex != desired)
            _monitorFailedIndex = 0;

        int screen = MonitorDisplay.Resolve(desired, Screens.All.Count);
        if (screen < 0 && _monitorWindow is null)
            return;
        if (screen >= 0 && _monitorWindow is not null && _monitorAttachedIndex == desired)
            return;
        if (screen >= 0 && _monitorFailedIndex == desired && _monitorWindow is null)
            return;

        _ = ReconcileMonitorAsync(desired);
    }

    private async Task ReconcileMonitorAsync(int desired)
    {
        if (_session is null || _closing || _monitorTransitioning)
            return;

        _monitorTransitioning = true;
        try
        {
            int screen = MonitorDisplay.Resolve(desired, Screens.All.Count);
            if (screen < 0)
            {
                await CloseMonitorAsync().ConfigureAwait(true);
                return;
            }

            // The setting already owns a window: a lost output may show a frozen frame until the setting changes,
            // but re-creating or retrying every tick would only churn the swapchain.
            if (_monitorWindow is not null && _monitorAttachedIndex == desired)
                return;

            await CloseMonitorAsync().ConfigureAwait(true);
            if (_closing || _session is null || _monitorFailedIndex == desired)
                return;

            Screen target = Screens.All[screen];
            if (_monitorOverride == 0)
            {
                Screen? owner = Screens.ScreenFromWindow(this) ?? Screens.Primary;
                if (owner is not null
                    && (ReferenceEquals(target, owner)
                        || (target.DisplayName is { Length: > 0 } targetName
                            && string.Equals(targetName, owner.DisplayName, StringComparison.Ordinal))))
                {
                    // A topmost popup on the UI's own display would cover the editor: refuse it like a failed attach.
                    _monitorFailedIndex = desired;
                    _shell.Status.Hint = "Выберите дисплей, отличный от окна программы";
                    return;
                }
            }

            IMonitorWindow window;
            try
            {
                PixelRect bounds = target.Bounds;
                window = _session.CreateMonitorWindow(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"[monitor] window creation failed: {exception}");
                _monitorFailedIndex = desired;
                _shell.Status.Hint = "Монитор недоступен";
                return;
            }

            bool attached = await _session.AttachMonitorAsync(window.Handle, window.Size.Width, window.Size.Height)
                .ConfigureAwait(true);
            if (!attached || _closing || _session is null)
            {
                if (attached && _session is not null)
                    await _session.DetachMonitorAsync().ConfigureAwait(true);
                window.Dispose();
                if (!_closing)
                {
                    _monitorFailedIndex = desired;
                    _shell.Status.Hint = "Монитор недоступен";
                }
                return;
            }

            _monitorWindow = window;
            _monitorAttachedIndex = desired;
            _shell.Status.Hint = $"Монитор: дисплей {desired} ({target.Bounds.Width}×{target.Bounds.Height}) — Ctrl+Alt+Shift+O отключит";
        }
        finally
        {
            _monitorTransitioning = false;
        }
    }

    /// <summary>[Command] UI thread: detaches the GPU surface on the render thread, then destroys its popup.</summary>
    private async Task CloseMonitorAsync()
    {
        IMonitorWindow? window = _monitorWindow;
        if (window is null)
            return;

        _monitorWindow = null;
        _monitorAttachedIndex = 0;
        if (_session is { } session)
            await session.DetachMonitorAsync().ConfigureAwait(true);
        window.Dispose();
    }

    /// <summary>
    /// [Command] UI thread: opens the clean output window (a plain Window around a second viewport) and attaches
    /// the GPU surface as soon as its child HWND exists. The render thread owns the swapchain; the window owns HWND.
    /// </summary>
    private void OpenOutputWindow()
    {
        if (_closing)
            return;
        if (_session is null)
        {
            _shell.Status.Hint = "GPU-сессия ещё не готова";
            _shell.SetOutputWindowOpen(false);
            return;
        }

        if (_outputWindow is not null)
            return;

        try
        {
            OutputWindow window = new();
            window.Ready += (hwnd, width, height) => _ = AttachOutputAsync(window, hwnd, width, height);
            window.Resized += (width, height) =>
            {
                if (_attachedOutput && ReferenceEquals(window, _outputWindow))
                    _session?.ResizeOutputWindow(width, height);
            };
            window.DetachRequestedAsync = async () =>
            {
                if (_session is { } session)
                    await session.DetachOutputWindowAsync().ConfigureAwait(true);
                _attachedOutput = false;
            };
            window.ClosedByUser += () =>
            {
                // A stale window must never clear the state of a live one.
                if (!ReferenceEquals(window, _outputWindow))
                    return;

                _outputWindow = null;
                _shell.SetOutputWindowOpen(false);
            };

            _outputWindow = window;
            window.Show(this);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"[output] window creation failed: {exception}");
            _ = CloseOutputWindowAsync();
            _shell.Status.Hint = "Окно вывода недоступно";
        }
    }

    private async Task AttachOutputAsync(OutputWindow window, nint hwnd, int width, int height)
    {
        if (_closing || _session is null || !ReferenceEquals(window, _outputWindow))
            return;

        bool attached = await _session.AttachOutputWindowAsync(hwnd, width, height).ConfigureAwait(true);
        if (!attached || _closing || _session is null || !ReferenceEquals(window, _outputWindow))
        {
            if (attached && _session is not null)
                await _session.DetachOutputWindowAsync().ConfigureAwait(true);
            if (!_closing && ReferenceEquals(window, _outputWindow))
            {
                _shell.Status.Hint = "Окно вывода недоступно";
                Dispatcher.UIThread.Post(() => _ = CloseOutputWindowAsync());
            }
            return;
        }

        _attachedOutput = true;
        _shell.Status.Hint = "Окно вывода открыто: источник для захвата окна";
    }

    /// <summary>
    /// [Command] UI thread: detaches the swapchain on the render thread while the HWND stays alive, then closes the
    /// window cleanly. Safe when none exists.
    /// </summary>
    private async Task CloseOutputWindowAsync()
    {
        OutputWindow? window = _outputWindow;
        _outputWindow = null;
        _attachedOutput = false;
        _shell.SetOutputWindowOpen(false);
        if (window is null)
            return;

        if (_session is { } session)
            await session.DetachOutputWindowAsync().ConfigureAwait(true);
        window.CloseDetached();
    }

    /// <summary>
    /// [Command] UI thread: emergency kill for both extra outputs (Ctrl+Alt+Shift+O). The bank's Output setting
    /// stays unchanged; the failed index only stops <see cref="ReconcileMonitor"/> from recreating the popup this run.
    /// </summary>
    private void DisableExtraOutputs()
    {
        int desired = _monitorAttachedIndex > 0 ? _monitorAttachedIndex : _lastDesiredMonitor;
        if (desired > 0)
            _monitorFailedIndex = desired;

        _ = CloseMonitorAsync();
        _ = CloseOutputWindowAsync();
        _shell.Status.Hint = "Вывод отключён: Ctrl+Alt+Shift+O";
    }

    // A display appeared or vanished: re-run the last setting against the new screen list (a removed display
    // closes the monitor, no primary fallback). Posted so the reconcile always runs on the UI thread.
    private void OnScreensChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => ReconcileMonitor(_lastDesiredMonitor));

    /// <summary>
    /// [Command] Host hook: installs the platform display-state monitor. The window combines its suspended state
    /// with <see cref="WindowState.Minimized"/> and pauses the session when either is active.
    /// </summary>
    public void AttachDisplayMonitor(IDisplayStateMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        _displayMonitor?.Dispose();
        _displayMonitor = monitor;
        monitor.Changed += UpdateDisplaySuspended;

        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd != 0)
            monitor.Attach(hwnd);
        UpdateDisplaySuspended();
    }

    // Teardown order: stop RenderLoop (its finally disposes monitor/output swapchains while HWNDs are still alive),
    // release backend and primary swapchain, then destroy monitor/output HWNDs on the UI thread.
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_exitConfirmed && _session is not null && IsDirty())
        {
            e.Cancel = true;
            _ = ConfirmExitAsync();
            return;
        }

        _closing = true;
        DetachNodePreviews();
        _inspector?.AllowClose(); // the owned tool window must not cancel the app's shutdown
        _inspector?.Close();      // a hidden tool window must not outlive the main window
        _settingsWindow?.AllowClose();
        _settingsWindow?.Close();
        _metricsWindow?.AllowClose();
        _metricsWindow?.Close();
        _shell.PropertyChanged -= OnShellPropertyChanged;
        if (_displayMonitor is { } monitor)
        {
            monitor.Changed -= UpdateDisplaySuspended;
            monitor.Dispose();
            _displayMonitor = null;
        }
        Volatile.Write(ref _displaySuspended, true);
        Screens.Changed -= OnScreensChanged;

        ViewportSession? session = _session;
        _session = null;
        session?.Dispose();

        IMonitorWindow? monitorWindow = _monitorWindow;
        _monitorWindow = null;
        _monitorAttachedIndex = 0;
        monitorWindow?.Dispose();

        OutputWindow? outputWindow = _outputWindow;
        _outputWindow = null;
        _attachedOutput = false;
        outputWindow?.CloseDetached();
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        _isMinimized = WindowState == WindowState.Minimized;
        Screens.Changed -= OnScreensChanged; // remove before add: one subscription even if Opened fires again
        Screens.Changed += OnScreensChanged;
        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd != 0)
            _displayMonitor?.Attach(hwnd);
        UpdateDisplaySuspended();
        _ = MaybeRestoreStartupAutosaveAsync();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty)
            return;

        _isMinimized = WindowState == WindowState.Minimized;
        UpdateDisplaySuspended();
    }

    private void UpdateDisplaySuspended()
    {
        bool suspended = _isMinimized || (_displayMonitor?.IsSuspended ?? false);
        Volatile.Write(ref _displaySuspended, suspended);
        _session?.SetDisplaySuspended(suspended);
    }
}
