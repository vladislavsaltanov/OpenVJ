using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Root view model of the window: owns the palette, the DAG panel, the status strip and the transport state, and
/// publishes the two things the window has to forward to the GPU session (a pause request and a new scene).
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    private bool _isPaused;

    public ShellViewModel()
    {
        Effects = new EffectBrowserViewModel();
        Nodes = new NodeCanvasViewModel(command => SendCommand(command));
        Status = new StatusViewModel();

        PauseCommand = new RelayCommand(() => IsPaused = !IsPaused);
        SettingsCommand = new RelayCommand(() => Status.Hint = "Настройки: панель настроек — следующий срез");
        MultiviewCommand = new RelayCommand(() => Status.Hint = "Вид мультивхода: мультивью — следующий срез");

        Effects.AddRequested += effect => Nodes.AddEffect(effect);
        Nodes.SceneChanged += graph => SceneChanged?.Invoke(graph);
    }

    public EffectBrowserViewModel Effects { get; }

    public NodeCanvasViewModel Nodes { get; }

    public StatusViewModel Status { get; }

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

    private bool SendCommand(FrameCommand command) => CommandSink?.Invoke(command) ?? false;
}
