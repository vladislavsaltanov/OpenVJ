using System.Windows.Input;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Root view model of the window: owns the palette, the DAG panel, the transport drawer, the status strip and the
/// modulation routes, and publishes the things the window forwards to the GPU session (pause, new scene, new
/// routes).
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    private static readonly IReadOnlyList<Modulator> NoRoutes = Array.Empty<Modulator>();

    // Routes per node instance id; the flattened list below is the engine's whole table, rebuilt only on an edit.
    private readonly Dictionary<string, IReadOnlyList<Modulator>> _routes = new(StringComparer.Ordinal);
    private IReadOnlyList<Modulator> _flattenedRoutes = NoRoutes;
    private bool _isPaused;

    public ShellViewModel()
    {
        Effects = new EffectBrowserViewModel();
        Transport = new TransportViewModel(command => SendCommand(command));
        Nodes = new NodeCanvasViewModel(
            command => SendCommand(command),
            instanceId => RoutesFor(instanceId),
            (instanceId, routes) => SetNodeModulators(instanceId, routes));
        Status = new StatusViewModel();

        PauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        SettingsCommand = new RelayCommand(() => Status.Hint = "Настройки: панель настроек — следующий срез");
        MultiviewCommand = new RelayCommand(() => Status.Hint = "Вид мультивхода: мультивью — следующий срез");

        Effects.AddRequested += effect => Nodes.AddEffect(effect);
        Nodes.SceneChanged += graph => SceneChanged?.Invoke(graph);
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

    /// <summary>
    /// [Command] Consumer end of the modulation table. The window points this at the session; a null sink (no GPU
    /// yet) still records the routes, so an LFO edited before the viewport is up is not lost.
    /// </summary>
    public Action<IReadOnlyList<Modulator>>? ModulatorSink { get; set; }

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

    public ICommand PauseCommand { get; }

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
    public void LoadBanks(IReadOnlyList<SceneBank> banks, Deck editDeck) => Transport.LoadBanks(banks, editDeck);

    /// <summary>[Command] Repaints the transport readout from the clock; the window calls it from the metrics tick.</summary>
    public void RefreshTransport() => Transport.Refresh();

    /// <summary>[Query] Routes declared for one node; an unknown id reads as "no modulation", never as null.</summary>
    public IReadOnlyList<Modulator> RoutesFor(string instanceId)
        => instanceId is not null && _routes.TryGetValue(instanceId, out IReadOnlyList<Modulator>? routes)
            ? routes
            : NoRoutes;

    /// <summary>
    /// [Command] Replaces one node's routes and publishes the flattened table once. An empty list removes the
    /// entry, so an LFO switched off leaves nothing behind in the engine's table.
    /// </summary>
    public void SetNodeModulators(string instanceId, IReadOnlyList<Modulator> routes)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentNullException.ThrowIfNull(routes);

        if (routes.Count == 0)
            _routes.Remove(instanceId);
        else
            _routes[instanceId] = routes;

        // The table is rebuilt here, on the edit, not per frame: the engine then sees one immutable list.
        List<Modulator> flattened = new();
        foreach (IReadOnlyList<Modulator> perNode in _routes.Values)
        {
            for (int i = 0; i < perNode.Count; i++)
                flattened.Add(perNode[i]);
        }

        _flattenedRoutes = flattened;
        ModulatorSink?.Invoke(_flattenedRoutes);
    }

    private bool SendCommand(FrameCommand command) => CommandSink?.Invoke(command) ?? false;
}
