using System.Windows.Input;
using OpenVJ.Control.Banks;
using OpenVJ.Platform.Contract;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Root view model of the window: owns the palette, the DAG panel, the transport drawer and the status strip, and
/// publishes the things the window forwards to the GPU session (pause, new scene).
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    private bool _isPaused;
    private bool _isRecording;
    private bool _isRendering;
    private bool _isRecordingToggling;
    private bool _isSettingsOpen;
    private bool _isOutputWindowOpen;
    private bool _isPaletteCollapsed;
    private bool _autoDegradeEnabled = true;
    private IReadOnlyList<string> _renderAdapterOptions = ["Auto (первый доступный)"];
    private IReadOnlyList<RenderAdapterInfo> _renderAdapters = [];
    private RenderAdapterIdentity? _activeAdapterPreference;
    private int _selectedRenderAdapterIndex;
    private bool _suppressAdapterCallback;
    private int _selectedSettingsTab;

    /// <summary>Settings tab: 0 render, 1 recording, 2 diagnostics.</summary>
    public int SelectedSettingsTab
    {
        get => _selectedSettingsTab;
        set
        {
            if (!SetProperty(ref _selectedSettingsTab, value))
                return;
            OnPropertyChanged(nameof(SettingsTabIsRender));
            OnPropertyChanged(nameof(SettingsTabIsRecording));
            OnPropertyChanged(nameof(SettingsTabIsDiagnostics));
        }
    }

    public bool SettingsTabIsRender => _selectedSettingsTab == 0;

    public bool SettingsTabIsRecording => _selectedSettingsTab == 1;

    public bool SettingsTabIsDiagnostics => _selectedSettingsTab == 2;
    private bool _renderAdapterRestartVisible;
    private string? _renderAdapterWarning;
    private bool _renderAdapterWarningVisible;
    private bool _hasVideo;
    private bool _videoPaused;
    private double _videoPositionSeconds;
    private double _videoDurationSeconds;
    private bool _isVideoScrubbing;
    private bool _suppressVideoSeek;
    private double _audioVolume = 1.0;
    private bool _isAudioMuted;
    private double _outputAudioLevel;
    private float _outputAudioDb = -48f;
    private string _diagCapture = "—";
    private string _diagMask = "—";
    private string _diagAudio = "—";
    private string _diagMidi = "—";
    private string _diagQuality = "Полное качество";
    private string _diagFile = "Нет";
    private IReadOnlyList<SceneBank> _banks = Array.Empty<SceneBank>();
    private readonly SceneHistory _historyA = new();
    private readonly SceneHistory _historyB = new();
    private readonly TimeProvider _timeProvider;
    private Deck _activeDeck = Deck.A;
    private bool _hasDeckAInitialized;
    private bool _hasDeckBInitialized;

    public ShellViewModel(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        Effects = new EffectBrowserViewModel();
        Transport = new TransportViewModel(command => SendCommand(command));
        Nodes = new NodeCanvasViewModel(command => SendCommand(command));
        Status = new StatusViewModel();
        UndoCommand = new RelayCommand(() => Undo());
        RedoCommand = new RelayCommand(() => Redo());

        // A bank or deck switch reloads the canvas from the live engine graph when bound, falling back to bank list.
        Transport.BankSelected += index =>
        {
            if (BankGraphProvider?.Invoke(index) is { } liveBank)
            {
                LoadScene(liveBank.Graph);
                return;
            }

            if (index >= 0 && index < _banks.Count)
                LoadScene(_banks[index].Graph);
        };
        Transport.DeckSelected += deck =>
        {
            _activeDeck = deck;
            if (DeckGraphProvider?.Invoke(deck) is { } deckGraph)
            {
                Nodes.Load(deckGraph);
                bool initialized = deck == Deck.B ? _hasDeckBInitialized : _hasDeckAInitialized;
                if (!initialized)
                {
                    ActiveHistory.Reset(deckGraph);
                    if (deck == Deck.B)
                        _hasDeckBInitialized = true;
                    else
                        _hasDeckAInitialized = true;
                }
            }
            NotifyHistoryChanged();
        };

        PauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        RecordCommand = new RelayCommand(ToggleRecording);
        RenderCommand = new RelayCommand(RenderNow);
        SavePresetCommand = new RelayCommand(SavePresetNow);
        LoadPresetCommand = new RelayCommand(LoadPresetNow);
        SettingsCommand = new RelayCommand(ToggleSettings);
        CloseSettingsCommand = new RelayCommand(() => IsSettingsOpen = false);
        ShowRenderSettingsCommand = new RelayCommand(() => SelectedSettingsTab = 0);
        ShowRecordingSettingsCommand = new RelayCommand(() => SelectedSettingsTab = 1);
        ShowDiagnosticsSettingsCommand = new RelayCommand(() => SelectedSettingsTab = 2);
        BrowseFfmpegCommand = new RelayCommand(() => BrowseFfmpegRequested?.Invoke());
        BrowseRecordDirectoryCommand = new RelayCommand(() => BrowseRecordDirectoryRequested?.Invoke());
        RecoverRecordingCommand = new RelayCommand(() => RecoverRecordingRequested?.Invoke());
        DownloadFfmpegCommand = new RelayCommand(() => DownloadFfmpegRequested?.Invoke());
        SaveRecordingPresetCommand = new RelayCommand(SaveCurrentAsRecordingPreset);
        DeleteRecordingPresetCommand = new RelayCommand(DeleteSelectedRecordingPreset);
        OutputWindowCommand = new RelayCommand(ToggleOutputWindow);
        OpenVideoFileCommand = new RelayCommand(OpenVideoFileNow);
        CloseVideoFileCommand = new RelayCommand(CloseVideoFileNow);
        ToggleVideoPlayPauseCommand = new RelayCommand(ToggleVideoPlayPauseNow);
        RestartVideoCommand = new RelayCommand(RestartVideoNow);
        ToggleAudioMuteCommand = new RelayCommand(() => IsAudioMuted = !IsAudioMuted);
        SaveMidiMapCommand = new RelayCommand(SaveMidiMapNow);
        LoadMidiMapCommand = new RelayCommand(LoadMidiMapNow);
        MultiviewCommand = new RelayCommand(() => Status.Hint = "Вид мультивхода: фаза 2 (PGM/PST)");
        TogglePaletteCommand = new RelayCommand(() => IsPaletteCollapsed = !IsPaletteCollapsed);
        ToggleMetricsWindowCommand = new RelayCommand(() => ToggleMetricsWindowRequested?.Invoke());

        Effects.AddRequested += effect => Nodes.AddEffect(effect);
        Nodes.GestureStarted += label => ActiveHistory.BeginGesture(Nodes.Graph, label);
        Nodes.GestureCommitted += (graph, label) =>
        {
            if (ActiveHistory.CommitGesture(graph, NowMs(), label))
                NotifyHistoryChanged();
        };
        Nodes.GestureCancelled += () => ActiveHistory.CancelGesture();
        Nodes.GraphEditCommitted += (graph, mergeKey, label) =>
        {
            if (!Nodes.IsHistorySuppressed && !Nodes.IsGestureActive
                && ActiveHistory.Record(graph, NowMs(), mergeKey, label))
            {
                NotifyHistoryChanged();
            }
        };
        Nodes.SceneChanged += graph =>
        {
            if (!Nodes.IsHistorySuppressed && !Nodes.IsGestureActive
                && ActiveHistory.Record(graph, NowMs()))
            {
                NotifyHistoryChanged();
            }
            SceneChanged?.Invoke(graph);
        };
    }

    private SceneHistory ActiveHistory => _activeDeck == Deck.B ? _historyB : _historyA;

    public bool CanUndo => ActiveHistory.CanUndo;

    public bool CanRedo => ActiveHistory.CanRedo;

    public ICommand UndoCommand { get; }

    public ICommand RedoCommand { get; }

    /// <summary>[Command] Reverts the active deck's graph by one Undo step.</summary>
    public bool Undo()
    {
        if (!ActiveHistory.TryUndo(out SceneGraph previous))
            return false;

        Nodes.ApplyHistorySnapshot(previous);
        NotifyHistoryChanged();
        return true;
    }

    /// <summary>[Command] Reapplies the active deck's most recently undone graph snapshot.</summary>
    public bool Redo()
    {
        if (!ActiveHistory.TryRedo(out SceneGraph next))
            return false;

        Nodes.ApplyHistorySnapshot(next);
        NotifyHistoryChanged();
        return true;
    }

    private long NowMs() => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    public EffectBrowserViewModel Effects { get; }

    public NodeCanvasViewModel Nodes { get; }

    public TransportViewModel Transport { get; }

    public StatusViewModel Status { get; }

    /// <summary>
    /// Producer end of the control queue. The window sets this once the GPU session exists; until then edits are
    /// accepted and dropped, which keeps the UI usable while the device is still coming up.
    /// </summary>
    public Func<FrameCommand, bool>? CommandSink { get; set; }

    /// <summary>[Query] Live deck graph lookup so switching EditDeck A/B syncs the canvas and parameter sheet.</summary>
    public Func<Deck, SceneGraph?>? DeckGraphProvider { get; set; }

    /// <summary>[Query] Live bank lookup so switching banks restores edits persisted in the engine bank grid.</summary>
    public Func<int, SceneBank?>? BankGraphProvider { get; set; }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (!SetProperty(ref _isPaused, value))
                return;

            OnPropertyChanged(nameof(PauseLabel));
            PauseChanged?.Invoke(value);
        }
    }

    public string PauseLabel => _isPaused ? "Продолжить" : "Пауза";

    /// <summary>
    /// [Command] Record toggle. The window points this at the session, which returns the file it opened or null when
    /// it just stopped; null delegate means the GPU session is not up yet.
    /// </summary>
    public Func<Task<string?>>? RecordToggle { get; set; }

    /// <summary>[Query] Summary of the last finalized recording or error shown in the status bar on stop.</summary>
    public Func<string?>? RecordStopSummary { get; set; }

    /// <summary>[Query] Encoder engaged for the take just started (codec/rate after fallback), shown right after start.</summary>
    public Func<string?>? RecordStartSummary { get; set; }

    public bool IsRecording
    {
        get => _isRecording;
        private set
        {
            if (!SetProperty(ref _isRecording, value))
                return;

            OnPropertyChanged(nameof(RecordLabel));
        }
    }

    public string RecordLabel => _isRecording ? "Стоп" : "Запись";

    public ICommand PauseCommand { get; }

    public ICommand RecordCommand { get; }

    /// <summary>
    /// [Command] Offline render of the open file (spec 10.3). The window points this at the session; the delegate
    /// reports progress and the finished path through the status row, and a null delegate means no GPU session yet.
    /// </summary>
    public Func<Action<string>, Task>? RenderRequested { get; set; }

    public ICommand RenderCommand { get; }

    public Func<Task>? SavePresetRequested { get; set; }

    public Func<Task>? LoadPresetRequested { get; set; }

    public ICommand SavePresetCommand { get; }

    public ICommand LoadPresetCommand { get; }

    public ICommand SettingsCommand { get; }

    public ICommand ToggleMetricsWindowCommand { get; }

    /// <summary>Invoked by the metrics button (Settings > Diagnostics) to show/hide the separate metrics window.</summary>
    public Action? ToggleMetricsWindowRequested { get; set; }

    public ICommand CloseSettingsCommand { get; }

    public ICommand ShowRenderSettingsCommand { get; }

    public ICommand ShowRecordingSettingsCommand { get; }

    public ICommand ShowDiagnosticsSettingsCommand { get; }

    public ICommand BrowseFfmpegCommand { get; }

    public ICommand BrowseRecordDirectoryCommand { get; }

    public ICommand RecoverRecordingCommand { get; }

    /// <summary>Invoked to mux crashed ffmpeg takes found at startup (runs off the UI thread in the window).</summary>
    public Action? RecoverRecordingRequested { get; set; }

    private bool _recordingRecoveryVisible;
    private string _recordingRecoveryText = string.Empty;

    public bool RecordingRecoveryVisible
    {
        get => _recordingRecoveryVisible;
        private set => SetProperty(ref _recordingRecoveryVisible, value);
    }

    public string RecordingRecoveryText
    {
        get => _recordingRecoveryText;
        private set => SetProperty(ref _recordingRecoveryText, value);
    }

    /// <summary>[Command] Publishes the startup recovery offer (count of unfinished takes).</summary>
    public void SetRecordingRecovery(int pendingCount)
    {
        RecordingRecoveryVisible = pendingCount > 0;
        RecordingRecoveryText = pendingCount > 0
            ? $"Найдена незавершённая запись ({pendingCount} шт.) — можно смонтировать."
            : string.Empty;
    }

    /// <summary>[Command] Hides the recovery offer after a successful or failed attempt.</summary>
    public void ClearRecordingRecovery()
    {
        RecordingRecoveryVisible = false;
        RecordingRecoveryText = string.Empty;
    }

    public ICommand DownloadFfmpegCommand { get; }

    public ICommand SaveRecordingPresetCommand { get; }

    public ICommand DeleteRecordingPresetCommand { get; }

    /// <summary>[Command] Opens or closes the clean output window (program picture only, for external capture).</summary>
    public ICommand OutputWindowCommand { get; }

    public string OutputWindowLabel => _isOutputWindowOpen ? "Закрыть окно" : "Окно вывода";

    public bool IsOutputWindowOpen
    {
        get => _isOutputWindowOpen;
        private set
        {
            if (!SetProperty(ref _isOutputWindowOpen, value))
                return;

            OnPropertyChanged(nameof(OutputWindowLabel));
        }
    }

    /// <summary>Raised when the user toggles the output window; the window opens or closes it.</summary>
    public Action<bool>? OutputWindowRequested { get; set; }

    /// <summary>[Command] Mirrors the output window's real state without invoking the request again.</summary>
    public void SetOutputWindowOpen(bool open) => IsOutputWindowOpen = open;

    public ICommand OpenVideoFileCommand { get; }

    public ICommand CloseVideoFileCommand { get; }

    public ICommand SaveMidiMapCommand { get; }

    public ICommand LoadMidiMapCommand { get; }

    public ICommand MultiviewCommand { get; }

    /// <summary>[Command] Collapses or expands the EffectBrowser palette above the node canvas.</summary>
    public ICommand TogglePaletteCommand { get; }

    public bool IsPaletteCollapsed
    {
        get => _isPaletteCollapsed;
        private set
        {
            if (!SetProperty(ref _isPaletteCollapsed, value))
                return;

            OnPropertyChanged(nameof(PaletteToggleLabel));
        }
    }

    public string PaletteToggleLabel => _isPaletteCollapsed ? "▸ Эффекты и узлы" : "▾ Эффекты и узлы";

    public Func<Task>? OpenVideoFileRequested { get; set; }

    public Action? CloseVideoFileRequested { get; set; }

    public Action? ToggleVideoPlayPauseRequested { get; set; }

    public Action? RestartVideoRequested { get; set; }

    public Action<double>? SeekVideoRequested { get; set; }

    public ICommand ToggleVideoPlayPauseCommand { get; }

    public ICommand RestartVideoCommand { get; }

    public ICommand ToggleAudioMuteCommand { get; }

    /// <summary>Raised when viewport audio volume [0, 1] or mute toggle changes.</summary>
    public event Action<float, bool>? AudioMonitorChanged;

    public double AudioVolume
    {
        get => _audioVolume;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0d, 1d) : 0d;
            if (!SetProperty(ref _audioVolume, clamped))
                return;

            OnPropertyChanged(nameof(AudioVolumeText));
            AudioMonitorChanged?.Invoke((float)_audioVolume, _isAudioMuted);
        }
    }

    public bool IsAudioMuted
    {
        get => _isAudioMuted;
        set
        {
            if (!SetProperty(ref _isAudioMuted, value))
                return;

            OnPropertyChanged(nameof(AudioMuteLabel));
            OnPropertyChanged(nameof(AudioVolumeText));
            AudioMonitorChanged?.Invoke((float)_audioVolume, _isAudioMuted);
        }
    }

    public string AudioMuteLabel => _isAudioMuted ? "Без звука" : "Звук";

    public string AudioVolumeText => _isAudioMuted ? "MUTE" : $"{Math.Round(_audioVolume * 100):0}%";

    public double OutputAudioLevel => _outputAudioLevel;

    public double OutputAudioMeterWidth => _outputAudioLevel * 72d;

    public string OutputAudioDbText => _outputAudioLevel <= 0.01d
        ? "—"
        : $"{_outputAudioDb:0} dB";

    /// <summary>[Command] Updates the live Output VU indicator from frame metrics telemetry.</summary>
    public void UpdateOutputAudio(float meterLevel, float db)
    {
        double clamped = float.IsFinite(meterLevel) ? Math.Clamp(meterLevel, 0d, 1d) : 0d;
        float clampedDb = float.IsFinite(db) ? Math.Clamp(db, -48f, 0f) : -48f;
        bool levelChanged = Math.Abs(clamped - _outputAudioLevel) > 0.005d;
        bool dbChanged = Math.Abs(clampedDb - _outputAudioDb) > 0.25f;
        if (!levelChanged && !dbChanged)
            return;

        _outputAudioLevel = clamped;
        _outputAudioDb = clampedDb;
        OnPropertyChanged(nameof(OutputAudioLevel));
        OnPropertyChanged(nameof(OutputAudioMeterWidth));
        OnPropertyChanged(nameof(OutputAudioDbText));
    }

    public bool HasVideo
    {
        get => _hasVideo;
        private set => SetProperty(ref _hasVideo, value);
    }

    public bool VideoPaused
    {
        get => _videoPaused;
        private set
        {
            if (!SetProperty(ref _videoPaused, value))
                return;

            OnPropertyChanged(nameof(VideoPlayPauseLabel));
            OnPropertyChanged(nameof(IsVideoPlaying));
        }
    }

    public bool IsVideoPlaying => !_videoPaused;

    public string VideoPlayPauseLabel => _videoPaused ? "Старт" : "Пауза";

    public double VideoDurationSeconds
    {
        get => _videoDurationSeconds;
        private set
        {
            if (SetProperty(ref _videoDurationSeconds, value))
            {
                OnPropertyChanged(nameof(VideoSliderMaximum));
                OnPropertyChanged(nameof(VideoTimeText));
            }
        }
    }

    // Avalonia Slider requires Maximum > Minimum to stay interactive before stream duration arrives.
    public double VideoSliderMaximum => Math.Max(0.1d, _videoDurationSeconds);

    public double VideoPositionSeconds
    {
        get => _videoPositionSeconds;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0d, VideoSliderMaximum) : 0d;
            if (!SetProperty(ref _videoPositionSeconds, clamped))
                return;

            OnPropertyChanged(nameof(VideoTimeText));
            if (!_suppressVideoSeek)
                SeekVideoRequested?.Invoke(clamped);
        }
    }

    public string VideoTimeText => $"{FormatVideoTime(_videoPositionSeconds)} / {FormatVideoTime(_videoDurationSeconds)}";

    /// <summary>[Command] Prevents render metrics from overwriting the slider thumb while the user drags it.</summary>
    public void BeginVideoScrub() => _isVideoScrubbing = true;

    /// <summary>[Command] Re-enables live position updates after pointer scrubbing completes.</summary>
    public void EndVideoScrub() => _isVideoScrubbing = false;

    /// <summary>[Command] Refreshes the video timeline bar from a render-loop metrics snapshot.</summary>
    public void UpdateVideoTimeline(bool hasVideo, bool paused, double positionSeconds, double durationSeconds)
    {
        HasVideo = hasVideo;
        if (!hasVideo)
        {
            _isVideoScrubbing = false;
            VideoPaused = false;
            VideoDurationSeconds = 0d;
            SetVideoPositionSilent(0d);
            return;
        }

        VideoPaused = paused;
        double safeDuration = double.IsFinite(durationSeconds) && durationSeconds > 0d ? durationSeconds : 0d;
        VideoDurationSeconds = safeDuration;

        if (_isVideoScrubbing)
            return;

        double maxPos = safeDuration > 0d ? safeDuration : Math.Max(0d, positionSeconds);
        double safePos = double.IsFinite(positionSeconds) ? Math.Clamp(positionSeconds, 0d, maxPos) : 0d;
        SetVideoPositionSilent(safePos);
    }

    public Func<Task>? SaveMidiMapRequested { get; set; }

    public Func<Task>? LoadMidiMapRequested { get; set; }

    public Action<bool>? AutoDegradeChanged { get; set; }

    public Action? RefreshSettingsRequested { get; set; }

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        private set => SetProperty(ref _isSettingsOpen, value);
    }

    public bool AutoDegradeEnabled
    {
        get => _autoDegradeEnabled;
        set
        {
            if (!SetProperty(ref _autoDegradeEnabled, value))
                return;

            AutoDegradeChanged?.Invoke(value);
        }
    }

    /// <summary>Picker entries for the render adapter: Auto first, then every hardware adapter.</summary>
    public IReadOnlyList<string> RenderAdapterOptions
    {
        get => _renderAdapterOptions;
        private set => SetProperty(ref _renderAdapterOptions, value);
    }

    /// <summary>Selected picker index (0 = Auto). Changes persist via <see cref="RenderAdapterChanged"/> and apply on restart.</summary>
    public int SelectedRenderAdapterIndex
    {
        get => _selectedRenderAdapterIndex;
        set
        {
            if (!SetProperty(ref _selectedRenderAdapterIndex, value))
                return;

            UpdateRenderAdapterRestartNote();
            if (!_suppressAdapterCallback)
                RenderAdapterChanged?.Invoke(value);
        }
    }

    /// <summary>True when the picker selection differs from the adapter the live rig was built with.</summary>
    public bool RenderAdapterRestartVisible
    {
        get => _renderAdapterRestartVisible;
        private set => SetProperty(ref _renderAdapterRestartVisible, value);
    }

    public string? RenderAdapterWarning
    {
        get => _renderAdapterWarning;
        private set
        {
            if (SetProperty(ref _renderAdapterWarning, value))
                RenderAdapterWarningVisible = !string.IsNullOrEmpty(value);
        }
    }

    public bool RenderAdapterWarningVisible
    {
        get => _renderAdapterWarningVisible;
        private set => SetProperty(ref _renderAdapterWarningVisible, value);
    }

    /// <summary>Invoked with the new picker index when the user changes the render adapter selection.</summary>
    public Action<int>? RenderAdapterChanged { get; set; }

    /// <summary>
    /// [Command] Publishes the adapter catalog and the startup resolution: the picker shows the saved
    /// preference (Auto when it did not resolve), and the restart note appears only when the saved
    /// preference differs from the preference the live rig actually honored.
    /// </summary>
    public void SetRenderAdapterContext(
        IReadOnlyList<RenderAdapterInfo> adapters, RenderAdapterIdentity? savedPreference, string? fallbackWarning)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        _renderAdapters = adapters;
        RenderAdapterInfo? resolved = RenderAdapterSelection.Resolve(adapters, savedPreference, out bool fellBack);
        _activeAdapterPreference = fallbackWarning is null && !fellBack ? savedPreference : null;

        List<string> options = ["Auto (первый доступный)"];
        for (int i = 0; i < adapters.Count; i++)
            options.Add(RenderAdapterSelection.Label(adapters[i]));
        RenderAdapterOptions = options;

        int selected = 0;
        if (savedPreference is not null && !fellBack && resolved is not null)
        {
            for (int i = 0; i < adapters.Count; i++)
            {
                if (ReferenceEquals(adapters[i], resolved))
                    selected = i + 1;
            }
        }

        _suppressAdapterCallback = true;
        SelectedRenderAdapterIndex = selected;
        _suppressAdapterCallback = false;
        UpdateRenderAdapterRestartNote();

        RenderAdapterWarning = fallbackWarning
            ?? (fellBack && savedPreference is not null
                ? "Сохранённый GPU-адаптер не найден, использован Auto."
                : null);
    }

    private bool _renderTearingEnabled;
    private bool _throttlePreviewOnRecord;

    /// <summary>Invoked when the tearing choice changes (persisted; applies on restart).</summary>
    public Action<bool>? RenderTearingChanged { get; set; }

    /// <summary>Invoked when the recording-preview sacrifice toggle changes (persisted; applies live).</summary>
    public Action<bool>? ThrottlePreviewOnRecordChanged { get; set; }

    /// <summary>Present every 4th preview frame while recording; the recorded file stays full-rate/full-res.</summary>
    public bool ThrottlePreviewOnRecord
    {
        get => _throttlePreviewOnRecord;
        set
        {
            if (SetProperty(ref _throttlePreviewOnRecord, value))
                ThrottlePreviewOnRecordChanged?.Invoke(value);
        }
    }

    /// <summary>Present without vsync (tearing) when supported; the FPS pacer owns the rate. Applies on restart.</summary>
    public bool RenderTearingEnabled
    {
        get => _renderTearingEnabled;
        set
        {
            if (!SetProperty(ref _renderTearingEnabled, value))
                return;
            if (RenderTearingChanged is not null)
                RenderAdapterRestartVisible = true;
            RenderTearingChanged?.Invoke(value);
        }
    }

    /// <summary>[Query] Identity behind a picker index (null for Auto), or null when the index is out of range.</summary>
    public RenderAdapterIdentity? RenderAdapterIdentityAt(int pickerIndex)
        => pickerIndex >= 1 && pickerIndex <= _renderAdapters.Count
            ? _renderAdapters[pickerIndex - 1].Identity
            : null;

    private void UpdateRenderAdapterRestartNote()
        => RenderAdapterRestartVisible = RenderAdapterIdentityAt(_selectedRenderAdapterIndex) != _activeAdapterPreference;

    // ---- ffmpeg recording settings (persisted through SaveFfmpegRequested) ----

    private bool _suppressFfmpegSave;
    private FfmpegSettings _ffmpegSnapshot = new();
    private int _selectedFfmpegBackendIndex;
    private string _ffmpegPathText = string.Empty;
    private string _recordDirectoryText = string.Empty;
    private string _ffmpegStatusText = "ffmpeg: не проверен";
    private IReadOnlyList<string> _ffmpegCodecOptions = [.. FfmpegCandidateCodecs];
    private int _selectedFfmpegCodecIndex;
    private int _selectedFfmpegContainerIndex;
    private int _selectedFfmpegQualityModeIndex;
    private string _ffmpegQualityValueText = "18";
    private int _selectedFfmpegRateControlIndex;
    private string _ffmpegPresetText = string.Empty;
    private string _ffmpegProfileText = string.Empty;
    private int _selectedFfmpegPixelFormatIndex;
    private int _selectedRecordResolutionIndex;
    private string _recordCustomSizeText = "1920x1080";
    private string _recordFpsText = "0";
    private string _autosaveMinutesText = "5";
    private int _selectedAutosaveModeIndex;
    private int _selectedAudioCodecIndex;
    private string _audioBitrateText = "192";
    private string _audioSampleRateText = "0";
    private string _audioChannelsText = "0";
    private string _extraArgsText = string.Empty;
    private IReadOnlyList<string> _recordingPresetOptions = [];
    private int _selectedRecordingPresetIndex = -1;
    private string _recordingPresetNameText = string.Empty;

    /// <summary>Video codecs the probe tries, in preference order.</summary>
    public static readonly string[] FfmpegCandidateCodecs =
    [
        "h264_nvenc", "hevc_nvenc", "av1_nvenc",
        "h264_amf", "hevc_amf", "av1_amf",
        "h264_qsv", "hevc_qsv",
        "libx264", "libx265", "libvpx-vp9", "libsvtav1",
    ];

    private static readonly string[] FfmpegContainers = ["mp4", "mkv", "mov"];
    private static readonly string[] FfmpegPixelFormats = ["yuv420p", "yuv444p", "p010le"];
    private static readonly string[] AudioCodecs = ["aac", "opus", "flac", "pcm_s16le"];

    /// <summary>Built-in recording presets (name + settings snapshot).</summary>
    public static readonly (string Name, FfmpegSettings Values)[] BuiltInRecordingPresets =
    [
        ("Fast 1080p60", new FfmpegSettings
        {
            Backend = "ffmpeg", Container = "mp4", VideoCodec = "h264_nvenc", QualityMode = "crf", Crf = 20,
            Preset = "p5", RecordWidth = 1920, RecordHeight = 1080, RecordFps = 60,
            AudioCodec = "aac", AudioBitrateKbps = 192,
        }),
        ("High quality 4K60", new FfmpegSettings
        {
            Backend = "ffmpeg", Container = "mkv", VideoCodec = "hevc_nvenc", QualityMode = "crf", Crf = 16,
            Preset = "p4", RecordWidth = 3840, RecordHeight = 2160, RecordFps = 60,
            AudioCodec = "aac", AudioBitrateKbps = 192,
        }),
        ("High quality 4K60 MP4", new FfmpegSettings
        {
            Backend = "ffmpeg", Container = "mp4", VideoCodec = "hevc_nvenc", QualityMode = "crf", Crf = 16,
            Preset = "p4", RecordWidth = 3840, RecordHeight = 2160, RecordFps = 60,
            AudioCodec = "aac", AudioBitrateKbps = 192,
        }),
        // "Near-lossless", not lossless: CRF/QP 12 keeps visible artifacts on grain/glitch content, and
        // yuv444p from the NV12 pipe would only fake-upsample chroma (plane is 4:2:0 by construction).
        ("Near-lossless (x264 slow)", new FfmpegSettings
        {
            Backend = "ffmpeg", Container = "mkv", VideoCodec = "libx264", QualityMode = "crf", Crf = 12,
            Preset = "slow", PixelFormat = "yuv420p", AudioCodec = "flac",
        }),
        ("Near-lossless NVENC", new FfmpegSettings
        {
            Backend = "ffmpeg", Container = "mkv", VideoCodec = "h264_nvenc", QualityMode = "crf", Crf = 12,
            Preset = "p5", PixelFormat = "yuv420p", AudioCodec = "flac",
        }),
    ];

    /// <summary>Invoked after any ffmpeg setting change so the window can persist the snapshot.</summary>
    public Action? SaveFfmpegRequested { get; set; }

    /// <summary>Invoked with the preset name to save (MainWindow persists it).</summary>
    public Action<string>? SaveRecordingPresetRequested { get; set; }

    /// <summary>Invoked with the preset name to delete a user preset (builtin rows are ignored there).</summary>
    public Action<string>? DeleteRecordingPresetRequested { get; set; }

    /// <summary>Invoked when the user asks to browse for the ffmpeg executable.</summary>
    public Action? BrowseFfmpegRequested { get; set; }

    /// <summary>Invoked when the user asks to browse for the recording folder.</summary>
    public Action? BrowseRecordDirectoryRequested { get; set; }

    /// <summary>Invoked when the user asks to download ffmpeg (LGPL build page).</summary>
    public Action? DownloadFfmpegRequested { get; set; }

    public IReadOnlyList<string> FfmpegBackendOptions => ["Built-in (Media Foundation)", "ffmpeg (внешний)"];

    public int SelectedFfmpegBackendIndex
    {
        get => _selectedFfmpegBackendIndex;
        set
        {
            if (SetProperty(ref _selectedFfmpegBackendIndex, value))
                PersistFfmpeg();
        }
    }

    public string FfmpegPathText
    {
        get => _ffmpegPathText;
        set
        {
            if (SetProperty(ref _ffmpegPathText, value))
                PersistFfmpeg();
        }
    }

    public string FfmpegStatusText
    {
        get => _ffmpegStatusText;
        private set => SetProperty(ref _ffmpegStatusText, value);
    }

    /// <summary>Recording destination folder; empty falls back to the user's Videos folder. Not part of presets.</summary>
    public string RecordDirectoryText
    {
        get => _recordDirectoryText;
        set
        {
            if (SetProperty(ref _recordDirectoryText, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> FfmpegCodecOptions
    {
        get => _ffmpegCodecOptions;
        private set => SetProperty(ref _ffmpegCodecOptions, value);
    }

    public int SelectedFfmpegCodecIndex
    {
        get => _selectedFfmpegCodecIndex;
        set
        {
            if (SetProperty(ref _selectedFfmpegCodecIndex, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> FfmpegContainerOptions => FfmpegContainers;

    public int SelectedFfmpegContainerIndex
    {
        get => _selectedFfmpegContainerIndex;
        set
        {
            if (SetProperty(ref _selectedFfmpegContainerIndex, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> FfmpegQualityModeOptions => ["crf", "bitrate"];

    public int SelectedFfmpegQualityModeIndex
    {
        get => _selectedFfmpegQualityModeIndex;
        set
        {
            if (!SetProperty(ref _selectedFfmpegQualityModeIndex, value))
                return;
            // Keep the numeric box meaningful across mode switches.
            _ffmpegQualityValueText = value == 1
                ? CaptureFfmpegSettings().BitrateKbps.ToString()
                : CaptureFfmpegSettings().Crf.ToString();
            OnPropertyChanged(nameof(FfmpegQualityValueText));
            PersistFfmpeg();
        }
    }

    public string FfmpegQualityValueText
    {
        get => _ffmpegQualityValueText;
        set
        {
            if (SetProperty(ref _ffmpegQualityValueText, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> FfmpegRateControlOptions => ["vbr", "cbr"];

    public int SelectedFfmpegRateControlIndex
    {
        get => _selectedFfmpegRateControlIndex;
        set
        {
            if (SetProperty(ref _selectedFfmpegRateControlIndex, value))
                PersistFfmpeg();
        }
    }

    public string FfmpegPresetText
    {
        get => _ffmpegPresetText;
        set
        {
            if (SetProperty(ref _ffmpegPresetText, value))
                PersistFfmpeg();
        }
    }

    public string FfmpegProfileText
    {
        get => _ffmpegProfileText;
        set
        {
            if (SetProperty(ref _ffmpegProfileText, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> FfmpegPixelFormatOptions => FfmpegPixelFormats;

    public int SelectedFfmpegPixelFormatIndex
    {
        get => _selectedFfmpegPixelFormatIndex;
        set
        {
            if (SetProperty(ref _selectedFfmpegPixelFormatIndex, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> RecordResolutionOptions => ["Same as output", "720p", "1080p", "Custom"];

    public int SelectedRecordResolutionIndex
    {
        get => _selectedRecordResolutionIndex;
        set
        {
            if (SetProperty(ref _selectedRecordResolutionIndex, value))
                PersistFfmpeg();
        }
    }

    public string RecordCustomSizeText
    {
        get => _recordCustomSizeText;
        set
        {
            if (SetProperty(ref _recordCustomSizeText, value))
                PersistFfmpeg();
        }
    }

    public string RecordFpsText
    {
        get => _recordFpsText;
        set
        {
            if (SetProperty(ref _recordFpsText, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> AudioCodecOptions => AudioCodecs;

    public int SelectedAudioCodecIndex
    {
        get => _selectedAudioCodecIndex;
        set
        {
            if (SetProperty(ref _selectedAudioCodecIndex, value))
                PersistFfmpeg();
        }
    }

    public string AudioBitrateText
    {
        get => _audioBitrateText;
        set
        {
            if (SetProperty(ref _audioBitrateText, value))
                PersistFfmpeg();
        }
    }

    public string AudioSampleRateText
    {
        get => _audioSampleRateText;
        set
        {
            if (SetProperty(ref _audioSampleRateText, value))
                PersistFfmpeg();
        }
    }

    public string AudioChannelsText
    {
        get => _audioChannelsText;
        set
        {
            if (SetProperty(ref _audioChannelsText, value))
                PersistFfmpeg();
        }
    }

    public string ExtraArgsText
    {
        get => _extraArgsText;
        set
        {
            if (SetProperty(ref _extraArgsText, value))
                PersistFfmpeg();
        }
    }

    public IReadOnlyList<string> FfmpegFrameTimingOptions => ["VFR (wall-clock)", "CFR (постоянный fps)"];

    private int _selectedFfmpegFrameTimingIndex;

    public int SelectedFfmpegFrameTimingIndex
    {
        get => _selectedFfmpegFrameTimingIndex;
        set
        {
            if (!SetProperty(ref _selectedFfmpegFrameTimingIndex, value))
                return;
            OnPropertyChanged(nameof(FfmpegFrameTimingNote));
            PersistFfmpeg();
        }
    }

    /// <summary>Explains the timing mode consequence next to the picker.</summary>
    public string FfmpegFrameTimingNote => _selectedFfmpegFrameTimingIndex == 1
        ? "CFR: wall-clock метки, дропы заполняются дублями под постоянный fps, длительность = время записи."
        : "VFR: честные wall-clock метки, дропы остаются гэпами, длительность = время записи.";

    private string _recordingDropsText = string.Empty;

    /// <summary>Live dropped-frame counter while recording (updated from the metrics tick).</summary>
    public string RecordingDropsText
    {
        get => _recordingDropsText;
        set => SetProperty(ref _recordingDropsText, value);
    }

    public IReadOnlyList<string> RecordingPresetOptions
    {
        get => _recordingPresetOptions;
        private set => SetProperty(ref _recordingPresetOptions, value);
    }

    public int SelectedRecordingPresetIndex
    {
        get => _selectedRecordingPresetIndex;
        set
        {
            if (!SetProperty(ref _selectedRecordingPresetIndex, value))
                return;
            if (_suppressFfmpegSave || value < 0 || value >= _recordingPresetOptions.Count)
                return;
            ApplyRecordingPreset(value);
        }
    }

    public string RecordingPresetNameText
    {
        get => _recordingPresetNameText;
        set => SetProperty(ref _recordingPresetNameText, value);
    }

    /// <summary>[Command] Saves the current fields under the typed preset name via the window callback.</summary>
    public void SaveCurrentAsRecordingPreset()
    {
        string name = _recordingPresetNameText.Trim();
        if (name.Length == 0)
            return;
        SaveRecordingPresetRequested?.Invoke(name);
    }

    /// <summary>[Command] Deletes the selected user preset by name via the window callback.</summary>
    public void DeleteSelectedRecordingPreset()
    {
        if (_selectedRecordingPresetIndex < 0 || _selectedRecordingPresetIndex >= _recordingPresetOptions.Count)
            return;
        DeleteRecordingPresetRequested?.Invoke(_recordingPresetOptions[_selectedRecordingPresetIndex]);
    }

    /// <summary>[Command] Publishes saved settings into the picker fields without firing save callbacks.</summary>
    public void LoadFfmpegSettings(FfmpegSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _ffmpegSnapshot = settings;
        _suppressFfmpegSave = true;
        try
        {
            SelectedFfmpegBackendIndex = string.Equals(settings.Backend, "ffmpeg", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _ffmpegPathText = settings.PathOverride ?? string.Empty;
            OnPropertyChanged(nameof(FfmpegPathText));
            _recordDirectoryText = settings.RecordDirectory ?? string.Empty;
            OnPropertyChanged(nameof(RecordDirectoryText));
            EnsureCodecOption(settings.VideoCodec);
            SelectedFfmpegCodecIndex = IndexOf(FfmpegCodecOptions, settings.VideoCodec);
            SelectedFfmpegContainerIndex = IndexOf(FfmpegContainers, NormalizeContainer(settings.Container));
            SelectedFfmpegQualityModeIndex = string.Equals(settings.QualityMode, "bitrate", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _ffmpegQualityValueText = SelectedFfmpegQualityModeIndex == 1
                ? settings.BitrateKbps.ToString()
                : settings.Crf.ToString();
            OnPropertyChanged(nameof(FfmpegQualityValueText));
            SelectedFfmpegRateControlIndex = string.Equals(settings.RateControl, "cbr", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _ffmpegPresetText = settings.Preset;
            OnPropertyChanged(nameof(FfmpegPresetText));
            _ffmpegProfileText = settings.Profile;
            OnPropertyChanged(nameof(FfmpegProfileText));
            SelectedFfmpegPixelFormatIndex = Math.Max(0, IndexOf(FfmpegPixelFormats, settings.PixelFormat));
            (SelectedRecordResolutionIndex, _recordCustomSizeText) = ResolutionOptionFor(settings);
            OnPropertyChanged(nameof(RecordCustomSizeText));
            _recordFpsText = settings.RecordFps.ToString();
            OnPropertyChanged(nameof(RecordFpsText));
            SelectedAudioCodecIndex = Math.Max(0, IndexOf(AudioCodecs, settings.AudioCodec));
            _audioBitrateText = settings.AudioBitrateKbps.ToString();
            OnPropertyChanged(nameof(AudioBitrateText));
            _audioSampleRateText = settings.AudioSampleRate.ToString();
            OnPropertyChanged(nameof(AudioSampleRateText));
            _audioChannelsText = settings.AudioChannels.ToString();
            OnPropertyChanged(nameof(AudioChannelsText));
            _extraArgsText = settings.ExtraArgs;
            OnPropertyChanged(nameof(ExtraArgsText));
            SelectedFfmpegFrameTimingIndex = string.Equals(settings.FrameTiming, "cfr", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            RefreshRecordingPresetOptions(presets: settings.UserPresets);
        }
        finally
        {
            _suppressFfmpegSave = false;
        }
    }

    /// <summary>[Query] Snapshot of the current picker fields as settings (invalid numbers fall back to defaults).</summary>
    public FfmpegSettings CaptureFfmpegSettings()
    {
        (int recordWidth, int recordHeight) = SelectedRecordResolutionIndex switch
        {
            1 => (1280, 720),
            2 => (1920, 1080),
            3 => ParseCustomSize(_recordCustomSizeText),
            _ => (0, 0),
        };
        bool bitrateMode = _selectedFfmpegQualityModeIndex == 1;
        int qualityValue = ParseInt(_ffmpegQualityValueText, _ffmpegSnapshot.Crf);
        return new FfmpegSettings
        {
            Backend = _selectedFfmpegBackendIndex == 1 ? "ffmpeg" : "builtin",
            PathOverride = string.IsNullOrWhiteSpace(_ffmpegPathText) ? null : _ffmpegPathText.Trim(),
            RecordDirectory = _recordDirectoryText.Trim(),
            Container = FfmpegContainers[Math.Clamp(_selectedFfmpegContainerIndex, 0, FfmpegContainers.Length - 1)],
            VideoCodec = CodecAt(_selectedFfmpegCodecIndex),
            QualityMode = bitrateMode ? "bitrate" : "crf",
            Crf = bitrateMode ? _ffmpegSnapshot.Crf : Math.Clamp(qualityValue, 0, 63),
            BitrateKbps = bitrateMode ? Math.Max(1, qualityValue) : _ffmpegSnapshot.BitrateKbps,
            RateControl = _selectedFfmpegRateControlIndex == 1 ? "cbr" : "vbr",
            Preset = _ffmpegPresetText.Trim(),
            Profile = _ffmpegProfileText.Trim(),
            PixelFormat = FfmpegPixelFormats[Math.Clamp(_selectedFfmpegPixelFormatIndex, 0, FfmpegPixelFormats.Length - 1)],
            RecordWidth = recordWidth,
            RecordHeight = recordHeight,
            RecordFps = Math.Max(0, ParseInt(_recordFpsText, 0)),
            AudioCodec = AudioCodecs[Math.Clamp(_selectedAudioCodecIndex, 0, AudioCodecs.Length - 1)],
            AudioBitrateKbps = Math.Max(1, ParseInt(_audioBitrateText, 192)),
            AudioSampleRate = Math.Max(0, ParseInt(_audioSampleRateText, 0)),
            AudioChannels = Math.Max(0, ParseInt(_audioChannelsText, 0)),
            ExtraArgs = _extraArgsText.Trim(),
            FrameTiming = _selectedFfmpegFrameTimingIndex == 1 ? "cfr" : "vfr",
            UserPresets = _ffmpegSnapshot.UserPresets,
        };
    }

    /// <summary>[Command] Shows probe results: version line and the actually-working codec list.</summary>
    public void SetFfmpegProbeResult(string? version, string[]? workingCodecs)
    {
        FfmpegStatusText = version is null
            ? "ffmpeg: не найден (укажите путь или скачайте LGPL-сборку)"
            : $"{version} · кодеков работает: {(workingCodecs?.Length ?? 0)}";

        if (workingCodecs is { Length: > 0 })
        {
            string current = CodecAt(_selectedFfmpegCodecIndex);
            List<string> options = [.. workingCodecs];
            if (!options.Contains(current))
                options.Add(current);
            _suppressFfmpegSave = true;
            FfmpegCodecOptions = options;
            SelectedFfmpegCodecIndex = IndexOf(options, current);
            _suppressFfmpegSave = false;
        }
    }

    private void PersistFfmpeg()
    {
        if (_suppressFfmpegSave)
            return;
        _ffmpegSnapshot = CaptureFfmpegSettings();
        SaveFfmpegRequested?.Invoke();
    }

    // ---- project autosave settings (persisted through AutosaveSettingsChanged) ----

    private static readonly string[] AutosaveModes = ["separate", "project", "appdata"];

    /// <summary>[Command] Raised when autosave interval/mode changes; the owner persists and re-arms the timer.</summary>
    public Action? AutosaveSettingsChanged { get; set; }

    public IReadOnlyList<string> AutosaveModeOptions =>
        ["Отдельный .autosave файл", "Прямо в файл проекта", "Один файл в LocalAppData"];

    public string AutosaveMinutesText
    {
        get => _autosaveMinutesText;
        set
        {
            if (SetProperty(ref _autosaveMinutesText, value))
                AutosaveSettingsChanged?.Invoke();
        }
    }

    public int SelectedAutosaveModeIndex
    {
        get => _selectedAutosaveModeIndex;
        set
        {
            if (SetProperty(ref _selectedAutosaveModeIndex, Math.Clamp(value, 0, AutosaveModes.Length - 1)))
                AutosaveSettingsChanged?.Invoke();
        }
    }

    /// <summary>[Query] Effective autosave interval in minutes (0 = off), clamped to the settings range.</summary>
    public int AutosaveMinutesValue => Math.Clamp(ParseInt(_autosaveMinutesText, 5), 0, 60);

    /// <summary>[Query] Effective autosave mode id ("separate" / "project" / "appdata").</summary>
    public string AutosaveModeValue => AutosaveModes[Math.Clamp(_selectedAutosaveModeIndex, 0, AutosaveModes.Length - 1)];

    /// <summary>[Command] Seeds the autosave controls from persisted settings without raising the change callback.</summary>
    public void LoadAutosaveSettings(int minutes, string? mode)
    {
        _autosaveMinutesText = Math.Clamp(minutes, 0, 60).ToString();
        int modeIndex = Array.IndexOf(AutosaveModes, mode);
        _selectedAutosaveModeIndex = modeIndex >= 0 ? modeIndex : 0;
        OnPropertyChanged(nameof(AutosaveMinutesText));
        OnPropertyChanged(nameof(SelectedAutosaveModeIndex));
    }

    private void ApplyRecordingPreset(int optionIndex)
    {
        FfmpegSettings? values = null;
        int builtinCount = BuiltInRecordingPresets.Length;
        if (optionIndex < builtinCount)
            values = BuiltInRecordingPresets[optionIndex].Values;
        else if (optionIndex - builtinCount < _ffmpegSnapshot.UserPresets.Count)
            values = _ffmpegSnapshot.UserPresets[optionIndex - builtinCount].Values;

        if (values is null)
            return;

        FfmpegSettings applied = new()
        {
            Backend = values.Backend,
            PathOverride = values.PathOverride ?? _ffmpegSnapshot.PathOverride,
            RecordDirectory = _ffmpegSnapshot.RecordDirectory,
            Container = values.Container,
            VideoCodec = values.VideoCodec,
            QualityMode = values.QualityMode,
            Crf = values.Crf,
            BitrateKbps = values.BitrateKbps,
            RateControl = values.RateControl,
            Preset = values.Preset,
            Profile = values.Profile,
            PixelFormat = values.PixelFormat,
            RecordWidth = values.RecordWidth,
            RecordHeight = values.RecordHeight,
            RecordFps = values.RecordFps,
            AudioCodec = values.AudioCodec,
            AudioBitrateKbps = values.AudioBitrateKbps,
            AudioSampleRate = values.AudioSampleRate,
            AudioChannels = values.AudioChannels,
            ExtraArgs = values.ExtraArgs,
            FrameTiming = values.FrameTiming,
            UserPresets = _ffmpegSnapshot.UserPresets,
        };
        LoadFfmpegSettings(applied);
        PersistFfmpeg();
    }

    private void RefreshRecordingPresetOptions(List<RecordingPreset> presets)
    {
        List<string> options = [];
        foreach ((string name, _) in BuiltInRecordingPresets)
            options.Add(name);
        foreach (RecordingPreset preset in presets)
            options.Add(preset.Name);

        // Replacing the ItemsSource instance resets the ComboBox selection (it shows the first entry
        // while the applied preset is another one), so keep the same list when nothing changed and
        // restore the selection by name when it did.
        string? selectedName = (uint)_selectedRecordingPresetIndex < (uint)_recordingPresetOptions.Count
            ? _recordingPresetOptions[_selectedRecordingPresetIndex]
            : null;
        if (!options.SequenceEqual(_recordingPresetOptions))
            RecordingPresetOptions = options;
        if (selectedName is not null)
        {
            int index = options.IndexOf(selectedName);
            if (index >= 0 && index != _selectedRecordingPresetIndex)
                SelectedRecordingPresetIndex = index;
        }
    }

    private void EnsureCodecOption(string codec)
    {
        if (!FfmpegCodecOptions.Contains(codec))
            FfmpegCodecOptions = [.. FfmpegCodecOptions, codec];
    }

    private string CodecAt(int index)
        => (uint)index < (uint)FfmpegCodecOptions.Count ? FfmpegCodecOptions[index] : "h264_nvenc";

    private static int IndexOf(IReadOnlyList<string> options, string value)
    {
        for (int i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i], value, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private static string NormalizeContainer(string? container)
        => container?.Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "mkv" => "mkv",
            "mov" => "mov",
            _ => "mp4",
        };

    private static (int Index, string CustomText) ResolutionOptionFor(FfmpegSettings settings)
    {
        if (settings.RecordWidth == 1280 && settings.RecordHeight == 720)
            return (1, "1280x720");
        if (settings.RecordWidth == 1920 && settings.RecordHeight == 1080)
            return (2, "1920x1080");
        if (settings.RecordWidth > 0 && settings.RecordHeight > 0)
            return (3, $"{settings.RecordWidth}x{settings.RecordHeight}");
        return (0, "1920x1080");
    }

    private static (int Width, int Height) ParseCustomSize(string text)
    {
        string[] parts = text.Split('x', 'X', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && int.TryParse(parts[0], out int width) && int.TryParse(parts[1], out int height)
            && width > 0 && height > 0)
        {
            return (width, height);
        }

        return (1920, 1080);
    }

    private static int ParseInt(string? text, int fallback)
        => int.TryParse(text?.Trim(), out int value) ? value : fallback;

    public string DiagCapture
    {
        get => _diagCapture;
        private set => SetProperty(ref _diagCapture, value);
    }

    public string DiagMask
    {
        get => _diagMask;
        private set => SetProperty(ref _diagMask, value);
    }

    public string DiagAudio
    {
        get => _diagAudio;
        private set => SetProperty(ref _diagAudio, value);
    }

    public string DiagMidi
    {
        get => _diagMidi;
        private set => SetProperty(ref _diagMidi, value);
    }

    public string DiagQuality
    {
        get => _diagQuality;
        private set => SetProperty(ref _diagQuality, value);
    }

    public string DiagFile
    {
        get => _diagFile;
        private set => SetProperty(ref _diagFile, value);
    }

    public void UpdateDiagnostics(string capture, string mask, string audio, string midi, string quality, string file)
    {
        DiagCapture = capture;
        DiagMask = mask;
        DiagAudio = audio;
        DiagMidi = midi;
        DiagQuality = quality;
        DiagFile = file;
    }

    /// <summary>Raised when the transport pause state changes; the render loop freezes the last frame.</summary>
    public event Action<bool>? PauseChanged;

    /// <summary>Raised with the scene the engine must run next (a palette insertion).</summary>
    public event Action<SceneGraph>? SceneChanged;

    /// <summary>[Command] Takes the catalog the session registered: titles, params and the palette all come from it.</summary>
    public void LoadCatalog(IReadOnlyList<IEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);

        Effects.Load(effects);
        Nodes.SetCatalog(effects);
    }

    /// <summary>[Command] Draws a scene; optionally records the load as a reversible Undo step (preset load).</summary>
    public void LoadScene(SceneGraph graph, bool recordInHistory = false)
    {
        ArgumentNullException.ThrowIfNull(graph);

        Nodes.Load(graph);
        if (recordInHistory)
            ActiveHistory.Record(graph, NowMs(), label: "Загрузка пресета");
        else
            ActiveHistory.Reset(graph);

        if (_activeDeck == Deck.B)
            _hasDeckBInitialized = true;
        else
            _hasDeckAInitialized = true;

        NotifyHistoryChanged();
    }

    /// <summary>[Command] Binds the clock the transport readout mirrors (the session owns it).</summary>
    public void AttachTransport(ITransportClock clock) => Transport.Attach(clock);

    /// <summary>[Command] Hands the drawer the session's bank grid and the deck being edited.</summary>
    public void LoadBanks(IReadOnlyList<SceneBank> banks, Deck editDeck)
    {
        ArgumentNullException.ThrowIfNull(banks);

        _banks = banks;
        _activeDeck = editDeck;
        Transport.LoadBanks(banks, editDeck);
        NotifyHistoryChanged();
    }

    /// <summary>[Command] Repaints the transport readout from the clock; the window calls it from the metrics tick.</summary>
    public void RefreshTransport() => Transport.Refresh();

    private bool SendCommand(FrameCommand command) => CommandSink?.Invoke(command) ?? false;

    /// <summary>
    /// [Command] One-click headless render: the session renders the open file at its own rate and reports progress here.
    /// The button never blocks the UI thread; the pass runs on the render thread and reports through the status row.
    /// </summary>
    private async void RenderNow()
    {
        if (_isRendering)
        {
            Status.Hint = "Рендер: уже выполняется";
            return;
        }
        if (RenderRequested is null)
        {
            Status.Hint = "Рендер: GPU-сессия ещё не готова";
            return;
        }

        _isRendering = true;
        try
        {
            Status.Hint = "Рендер: подготовка";
            await RenderRequested(text => Status.Hint = text).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            // A render that cannot start is a session condition: report it and keep the show running.
            Status.Hint = "Рендер не удался: " + exception.Message;
        }
        finally
        {
            _isRendering = false;
        }
    }

    /// <summary>[Command] One button, two states: start opens a new MP4, stop finalises it off the UI thread.</summary>
    private async void ToggleRecording()
    {
        if (RecordToggle is null)
        {
            Status.Hint = "Запись: GPU-сессия ещё не готова";
            return;
        }

        if (_isRecordingToggling)
            return;

        _isRecordingToggling = true;
        try
        {
            if (IsRecording)
                Status.Hint = "Финализация записи…";

            string? path = await RecordToggle().ConfigureAwait(true);
            IsRecording = path is not null;
            Status.Hint = path is null
                ? (RecordStopSummary?.Invoke() is { Length: > 0 } summary ? summary : "Запись остановлена")
                : "Запись: " + path
                    + (RecordStartSummary?.Invoke() is { Length: > 0 } engaged ? $" ({engaged})" : string.Empty);
        }
        catch (Exception exception)
        {
            // A refused encoder is a session condition, not a UI crash: report it and keep the show running.
            IsRecording = false;
            Status.Hint = "Запись не удалась: " + exception.Message;
        }
        finally
        {
            _isRecordingToggling = false;
        }
    }

    private async void SavePresetNow()
    {
        if (SavePresetRequested is null)
        {
            Status.Hint = "Сохранение: GPU-сессия ещё не готова";
            return;
        }

        try
        {
            await SavePresetRequested().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            Status.Hint = "Сохранение не удалось: " + exception.Message;
        }
    }

    private async void LoadPresetNow()
    {
        if (LoadPresetRequested is null)
        {
            Status.Hint = "Открытие: GPU-сессия ещё не готова";
            return;
        }

        try
        {
            await LoadPresetRequested().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            Status.Hint = "Открытие не удалось: " + exception.Message;
        }
    }

    private void ToggleSettings()
    {
        IsSettingsOpen = !IsSettingsOpen;
        if (IsSettingsOpen)
            RefreshSettingsRequested?.Invoke();
    }

    private void ToggleOutputWindow()
    {
        IsOutputWindowOpen = !IsOutputWindowOpen;
        OutputWindowRequested?.Invoke(IsOutputWindowOpen);
    }

    private async void OpenVideoFileNow()
    {
        if (OpenVideoFileRequested is null)
        {
            Status.Hint = "Видео: GPU-сессия ещё не готова";
            return;
        }

        try
        {
            await OpenVideoFileRequested().ConfigureAwait(true);
            RefreshSettingsRequested?.Invoke();
        }
        catch (Exception exception)
        {
            Status.Hint = "Видео не открылось: " + exception.Message;
        }
    }

    private void CloseVideoFileNow()
    {
        CloseVideoFileRequested?.Invoke();
        RefreshSettingsRequested?.Invoke();
    }

    private void ToggleVideoPlayPauseNow()
    {
        if (!_hasVideo)
            return;

        VideoPaused = !VideoPaused;
        ToggleVideoPlayPauseRequested?.Invoke();
    }

    private void RestartVideoNow()
    {
        if (!_hasVideo)
            return;

        VideoPaused = false;
        SetVideoPositionSilent(0d);
        RestartVideoRequested?.Invoke();
    }

    private void SetVideoPositionSilent(double seconds)
    {
        _suppressVideoSeek = true;
        try
        {
            VideoPositionSeconds = seconds;
        }
        finally
        {
            _suppressVideoSeek = false;
        }
    }

    private static string FormatVideoTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0d)
            seconds = 0d;

        TimeSpan span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1d
            ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private async void SaveMidiMapNow()
    {
        if (SaveMidiMapRequested is null)
        {
            Status.Hint = "MIDI-карта: GPU-сессия ещё не готова";
            return;
        }

        try
        {
            await SaveMidiMapRequested().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            Status.Hint = "Сохранение MIDI-карты не удалось: " + exception.Message;
        }
    }

    private async void LoadMidiMapNow()
    {
        if (LoadMidiMapRequested is null)
        {
            Status.Hint = "MIDI-карта: GPU-сессия ещё не готова";
            return;
        }

        try
        {
            await LoadMidiMapRequested().ConfigureAwait(true);
            RefreshSettingsRequested?.Invoke();
        }
        catch (Exception exception)
        {
            Status.Hint = "Загрузка MIDI-карты не удалась: " + exception.Message;
        }
    }
}
