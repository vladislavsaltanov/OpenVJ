using System.Windows.Input;
using OpenVJ.Control.Banks;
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
    private IReadOnlyList<SceneBank> _banks = Array.Empty<SceneBank>();

    public ShellViewModel()
    {
        Effects = new EffectBrowserViewModel();
        Transport = new TransportViewModel(command => SendCommand(command));
        Nodes = new NodeCanvasViewModel(command => SendCommand(command), Modulation);
        Status = new StatusViewModel();

        // A bank holds its own sources and routes, so switching slots reloads the popover's modulation table with
        // whatever the deck is about to run.
        Transport.BankSelected += index =>
        {
            if (index >= 0 && index < _banks.Count)
                Modulation.Load(_banks[index].Sources, _banks[index].Routes);
        };

        PauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        RecordCommand = new RelayCommand(ToggleRecording);
        RenderCommand = new RelayCommand(RenderNow);
        SettingsCommand = new RelayCommand(() => Status.Hint = "Настройки: панель настроек — следующий срез");
        MultiviewCommand = new RelayCommand(() => Status.Hint = "Вид мультивхода: мультивью — следующий срез");

        Effects.AddRequested += effect => Nodes.AddEffect(effect);
        Nodes.SceneChanged += graph => SceneChanged?.Invoke(graph);
    }

    public EffectBrowserViewModel Effects { get; }

    public NodeCanvasViewModel Nodes { get; }

    public TransportViewModel Transport { get; }

    public StatusViewModel Status { get; }

    /// <summary>Modulation table of the edited deck: shared sources plus the routes that read them.</summary>
    public ModulationViewModel Modulation { get; } = new();

    /// <summary>
    /// Producer end of the control queue. The window sets this once the GPU session exists; until then edits are
    /// accepted and dropped, which keeps the UI usable while the device is still coming up.
    /// </summary>
    public Func<FrameCommand, bool>? CommandSink { get; set; }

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
    public Func<string?>? RecordToggle { get; set; }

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

    public ICommand SettingsCommand { get; }

    public ICommand MultiviewCommand { get; }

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

    /// <summary>[Command] Draws a scene; the engine is started from the same graph in the session ctor.</summary>
    public void LoadScene(SceneGraph graph) => Nodes.Load(graph);

    /// <summary>[Command] Binds the clock the transport readout mirrors (the session owns it).</summary>
    public void AttachTransport(ITransportClock clock) => Transport.Attach(clock);

    /// <summary>[Command] Hands the drawer the session's bank grid and the deck being edited.</summary>
    public void LoadBanks(IReadOnlyList<SceneBank> banks, Deck editDeck)
    {
        ArgumentNullException.ThrowIfNull(banks);

        _banks = banks;
        Transport.LoadBanks(banks, editDeck);
        if (banks.Count > 0)
            Modulation.Load(banks[0].Sources, banks[0].Routes);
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
        if (RenderRequested is null)
        {
            Status.Hint = "Рендер: GPU-сессия ещё не готова";
            return;
        }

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
    }

    /// <summary>[Command] One button, two states: start opens a new MP4, stop finalises it and names the file.</summary>
    private void ToggleRecording()
    {
        if (RecordToggle is null)
        {
            Status.Hint = "Запись: GPU-сессия ещё не готова";
            return;
        }

        try
        {
            string? path = RecordToggle();
            IsRecording = path is not null;
            Status.Hint = path is null ? "Запись остановлена" : "Запись: " + path;
        }
        catch (Exception exception)
        {
            // A refused encoder is a session condition, not a UI crash: report it and keep the show running.
            IsRecording = false;
            Status.Hint = "Запись не удалась: " + exception.Message;
        }
    }
}
