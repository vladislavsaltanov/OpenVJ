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

    public ICommand CloseSettingsCommand { get; }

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

    /// <summary>[Query] Identity behind a picker index (null for Auto), or null when the index is out of range.</summary>
    public RenderAdapterIdentity? RenderAdapterIdentityAt(int pickerIndex)
        => pickerIndex >= 1 && pickerIndex <= _renderAdapters.Count
            ? _renderAdapters[pickerIndex - 1].Identity
            : null;

    private void UpdateRenderAdapterRestartNote()
        => RenderAdapterRestartVisible = RenderAdapterIdentityAt(_selectedRenderAdapterIndex) != _activeAdapterPreference;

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
