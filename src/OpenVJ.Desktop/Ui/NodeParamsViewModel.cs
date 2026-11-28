using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The <c>⚙</c> popover for one node: shows declared effect parameters plus modulation lanes, or media source
/// switcher controls when inspecting a <see cref="NodeKind.Source"/> node, as well as MIDI Learn / Unbind.
/// </summary>
public sealed class NodeParamsViewModel : ObservableObject
{
    private readonly ModulationViewModel? _modulation;
    private readonly Action<ControlTarget>? _beginLearn;
    private readonly Action? _cancelLearn;
    private readonly Func<ControlTarget, ControlBinding?>? _queryBinding;
    private readonly Func<ControlTarget, bool>? _unbind;
    private readonly ControlTarget _bypassTarget;
    private Action? _onModRoutesChanged;
    private bool _isBypassLearning;
    private bool _hasBypassBinding;
    private string _bypassLearnText = "MIDI";

    public NodeParamsViewModel(NodeViewModel node, IEffect? effect, Action<FrameCommand> send, Action close,
        ModulationViewModel? modulation = null, Action<ControlTarget>? beginLearn = null,
        Action? cancelLearn = null, Func<ControlTarget, ControlBinding?>? queryBinding = null,
        Func<ControlTarget, bool>? unbind = null, Func<ControlTarget?>? getPendingLearn = null,
        Action<string>? changeSource = null, Func<Task<string?>>? pickVideo = null, Action? deleteNode = null,
        Action<string, ParamValue>? onParamChanged = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(send);

        Node = node;
        Title = node.Title;
        CloseCommand = new RelayCommand(close);
        Modulation = modulation;
        _modulation = modulation;
        _beginLearn = beginLearn;
        _cancelLearn = cancelLearn;
        _queryBinding = queryBinding;
        _unbind = unbind;
        _bypassTarget = new ControlTarget(ControlTargetKind.NodeBypass, node.InstanceId);

        if (modulation is not null)
        {
            _onModRoutesChanged = () => OnPropertyChanged(nameof(HasSources));
            modulation.RoutesChanged += _onModRoutesChanged;
        }

        HasLearn = beginLearn is not null;
        LearnBypassCommand = new RelayCommand(ToggleBypassLearn);
        UnbindBypassCommand = new RelayCommand(UnbindBypass);

        IsSourceNode = node.Kind == NodeKind.Source && changeSource is not null;
        SourceDetailsText = FormatSourceDetails(node.EffectId);
        CanDeleteNode = deleteNode is not null;
        DeleteNodeCommand = new RelayCommand(() =>
        {
            close();
            deleteNode?.Invoke();
        });
        SelectCamera1Command = new RelayCommand(() =>
        {
            if (changeSource is null)
                return;
            changeSource("src.camera.1");
            close();
        });
        SelectCamera2Command = new RelayCommand(() =>
        {
            if (changeSource is null)
                return;
            changeSource("src.camera.bg");
            close();
        });
        SelectVideoFileCommand = new RelayCommand(async () =>
        {
            if (pickVideo is null || changeSource is null)
                return;
            string? sourceId = await pickVideo().ConfigureAwait(true);
            if (!string.IsNullOrEmpty(sourceId))
            {
                changeSource(sourceId);
                close();
            }
        });

        List<ParamViewModel> parameters = new();
        if (effect is not null)
        {
            int slot = 0;
            for (int i = 0; i < effect.Params.Count; i++)
            {
                EffectParam declaration = effect.Params[i];
                int width = ParamValue.SlotCountOf(declaration.Type);
                if (width > 0 && !declaration.AutoDriven)
                {
                    string address = node.InstanceId + "/" + declaration.Id;
                    ParamModViewModel? mod = modulation is not null && declaration.Type == ParamType.Float
                        ? modulation.ForParam(address, declaration.Title)
                        : null;
                    ControlTarget? target = beginLearn is null || declaration.Type is ParamType.Vec2 or ParamType.Vec3 or ParamType.Color
                        ? null
                        : new ControlTarget(ControlTargetKind.NodeParam, node.InstanceId, declaration.Id, 0);
                    parameters.Add(ParamViewModel.Create(
                        node.Slot, slot, declaration, node.Params, send, mod, modulation, address,
                        target, beginLearn, cancelLearn, unbind, onParamChanged));
                }

                slot += width; // auto-driven slots stay addressable even though they have no control
            }
        }

        Params = parameters;
        HasParams = parameters.Count > 0;
        Hint = IsSourceNode || HasParams
            ? string.Empty
            : (effect is null ? "У этого узла нет параметров" : "Нет редактируемых параметров");

        RefreshLearnState(getPendingLearn?.Invoke(), queryBinding);
    }

    public ModulationViewModel? Modulation { get; }

    public ObservableCollection<ModSourceViewModel> Sources => Modulation?.Sources ?? EmptySources;

    public bool HasSources => Sources.Count > 0;

    private static readonly ObservableCollection<ModSourceViewModel> EmptySources = new();

    public NodeViewModel Node { get; }

    public string Title { get; }

    public IReadOnlyList<ParamViewModel> Params { get; }

    public bool HasParams { get; }

    public bool IsSourceNode { get; }

    public string SourceDetailsText { get; }

    public bool CanDeleteNode { get; }

    public string Hint { get; }

    public bool HasHint => Hint.Length > 0;

    public ICommand CloseCommand { get; }

    public ICommand LearnBypassCommand { get; }

    public ICommand UnbindBypassCommand { get; }

    public ICommand SelectCamera1Command { get; }

    public ICommand SelectCamera2Command { get; }

    public ICommand SelectVideoFileCommand { get; }

    public ICommand DeleteNodeCommand { get; }

    public bool HasLearn { get; }

    public bool IsBypassLearning
    {
        get => _isBypassLearning;
        private set => SetProperty(ref _isBypassLearning, value);
    }

    public bool HasBypassBinding
    {
        get => _hasBypassBinding;
        private set => SetProperty(ref _hasBypassBinding, value);
    }

    public string BypassLearnText
    {
        get => _bypassLearnText;
        private set => SetProperty(ref _bypassLearnText, value);
    }

    /// <summary>[Command] Refreshes Learn/bound indicators for bypass and all parameter controls.</summary>
    public void RefreshLearnState(ControlTarget? pending, Func<ControlTarget, ControlBinding?>? queryBinding = null)
    {
        Func<ControlTarget, ControlBinding?>? query = queryBinding ?? _queryBinding;
        bool waitingBypass = pending is { } active && active == _bypassTarget;
        ControlBinding? boundBypass = query?.Invoke(_bypassTarget);
        IsBypassLearning = waitingBypass;
        HasBypassBinding = boundBypass is not null;
        BypassLearnText = FormatLearnLabel(waitingBypass, boundBypass);

        for (int i = 0; i < Params.Count; i++)
            Params[i].RefreshLearnState(pending, query);
    }

    private void ToggleBypassLearn()
    {
        if (_beginLearn is null)
            return;

        if (IsBypassLearning)
        {
            _cancelLearn?.Invoke();
            RefreshLearnState(null);
            return;
        }

        _beginLearn(_bypassTarget);
        RefreshLearnState(_bypassTarget);
    }

    private void UnbindBypass()
    {
        if (_unbind?.Invoke(_bypassTarget) == true)
            RefreshLearnState(null);
    }

    internal static string FormatLearnLabel(bool learning, ControlBinding? binding)
    {
        if (learning)
            return "Ждёт...";
        if (binding is null)
            return "MIDI";
        return binding.Kind == MidiKind.ControlChange ? $"CC #{binding.Number}" : $"{binding.Kind} #{binding.Number}";
    }

    private static string FormatSourceDetails(string effectId)
    {
        if (effectId.StartsWith("src.file:", StringComparison.Ordinal))
        {
            string path = effectId["src.file:".Length..];
            return $"Файл: {Path.GetFileName(path)}\n{path}";
        }

        return effectId switch
        {
            "src.camera.1" => "Текущий источник: Камера 1",
            "src.camera.bg" => "Текущий источник: Камера 2 (фон)",
            _ => effectId,
        };
    }

    internal void Detach()
    {
        if (_modulation is not null && _onModRoutesChanged is not null)
        {
            _modulation.RoutesChanged -= _onModRoutesChanged;
            _onModRoutesChanged = null;
        }

        for (int i = 0; i < Params.Count; i++)
        {
            Params[i].Mod?.Detach();
            for (int c = 0; c < Params[i].Components.Count; c++)
                Params[i].Components[c].Mod?.Detach();
        }
    }
}

/// <summary>
/// One declared parameter as a control: slider for Float, ComboBox for Enum, CheckBox for Toggle and labelled numeric
/// fields for Vec2/Vec3/Color.
/// </summary>
public sealed class ParamViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private readonly int _nodeSlot;
    private readonly int _slot;
    private readonly string _paramId;
    private readonly float _min;
    private readonly float _max;
    private readonly ControlTarget? _learnTarget;
    private readonly Action<ControlTarget>? _beginLearn;
    private readonly Action? _cancelLearn;
    private readonly Func<ControlTarget, bool>? _unbind;
    private readonly Action<string, ParamValue>? _onParamChanged;
    private ParamValue _currentValue;
    private double _value;
    private int _selectedIndex;
    private bool _isChecked;
    private bool _isLearning;
    private bool _hasBinding;
    private string _learnText = "MIDI";

    private ParamViewModel(int nodeSlot, int slot, EffectParam declaration, ParamValue current,
        Action<FrameCommand> send, ParamModViewModel? mod, ModulationViewModel? modulation, string? address,
        ControlTarget? learnTarget, Action<ControlTarget>? beginLearn, Action? cancelLearn, Func<ControlTarget, bool>? unbind,
        Action<string, ParamValue>? onParamChanged)
    {
        _send = send;
        _nodeSlot = nodeSlot;
        _slot = slot;
        _paramId = declaration.Id;
        _currentValue = current;
        Mod = mod;
        _learnTarget = learnTarget;
        _beginLearn = beginLearn;
        _cancelLearn = cancelLearn;
        _unbind = unbind;
        _onParamChanged = onParamChanged;
        HasLearn = learnTarget is not null && beginLearn is not null;
        LearnCommand = new RelayCommand(ToggleLearn);
        UnbindCommand = new RelayCommand(Unbind);

        Title = declaration.Title;
        Type = declaration.Type;
        _min = MathF.Min(declaration.Min, declaration.Max);
        _max = MathF.Max(declaration.Min, declaration.Max);
        Min = _min;
        Max = _max;
        Step = declaration.Step;
        _value = Math.Clamp(current.X, _min, _max);
        _selectedIndex = Math.Clamp((int)MathF.Round(current.X - _min), 0, Math.Max(0, EnumCount(declaration) - 1));
        _isChecked = current.X >= 0.5f;
        Options = declaration.Type == ParamType.Enum ? EnumOptions(declaration) : Array.Empty<string>();
        Components = CreateComponents(nodeSlot, slot, declaration, current, send, modulation, address, UpdateComponent);
    }

    public string Title { get; }

    public ParamType Type { get; }

    public double Min { get; }

    public double Max { get; }

    public double Step { get; }

    public bool ShowSlider => Type == ParamType.Float;

    public bool ShowEnum => Type == ParamType.Enum;

    public bool ShowToggle => Type == ParamType.Toggle;

    public bool ShowVector => Components.Count > 0;

    public IReadOnlyList<string> Options { get; }

    public IReadOnlyList<ParamComponentViewModel> Components { get; }

    public ParamModViewModel? Mod { get; }

    public bool HasMod => Mod is not null;

    public bool HasLearn { get; }

    public ICommand LearnCommand { get; }

    public ICommand UnbindCommand { get; }

    public bool IsLearning
    {
        get => _isLearning;
        private set => SetProperty(ref _isLearning, value);
    }

    public bool HasBinding
    {
        get => _hasBinding;
        private set => SetProperty(ref _hasBinding, value);
    }

    public string LearnText
    {
        get => _learnText;
        private set => SetProperty(ref _learnText, value);
    }

    public void RefreshLearnState(ControlTarget? pending, Func<ControlTarget, ControlBinding?>? queryBinding)
    {
        if (_learnTarget is not { } target)
            return;

        bool waiting = pending is { } active && active == target;
        ControlBinding? binding = queryBinding?.Invoke(target);
        IsLearning = waiting;
        HasBinding = binding is not null;
        LearnText = NodeParamsViewModel.FormatLearnLabel(waiting, binding);
    }

    private void ToggleLearn()
    {
        if (_learnTarget is not { } target || _beginLearn is null)
            return;

        if (IsLearning)
        {
            _cancelLearn?.Invoke();
            RefreshLearnState(null, null);
            return;
        }

        _beginLearn(target);
        RefreshLearnState(target, null);
    }

    private void Unbind()
    {
        if (_learnTarget is { } target && _unbind?.Invoke(target) == true)
            RefreshLearnState(null, null);
    }

    public double Value
    {
        get => _value;
        set
        {
            double clamped = Math.Clamp(value, Min, Max);
            if (!SetProperty(ref _value, clamped))
                return;

            OnPropertyChanged(nameof(ValueText));
            float scalar = (float)clamped;
            _currentValue = new ParamValue(scalar, _currentValue.Y, _currentValue.Z, _currentValue.W);
            _onParamChanged?.Invoke(_paramId, _currentValue);
            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, scalar, float.NaN));
        }
    }

    public string ValueText => ParamFormat.Scalar(_value, Step);

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, Math.Max(0, Options.Count - 1));
            if (!SetProperty(ref _selectedIndex, clamped))
                return;

            float encoded = _min + clamped;
            _currentValue = new ParamValue(encoded, _currentValue.Y, _currentValue.Z, _currentValue.W);
            _onParamChanged?.Invoke(_paramId, _currentValue);
            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, encoded, float.NaN));
        }
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (!SetProperty(ref _isChecked, value))
                return;

            float encoded = value ? 1f : 0f;
            _currentValue = new ParamValue(encoded, _currentValue.Y, _currentValue.Z, _currentValue.W);
            _onParamChanged?.Invoke(_paramId, _currentValue);
            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, encoded, float.NaN));
        }
    }

    private void UpdateComponent(int component, float value)
    {
        _currentValue = component switch
        {
            0 => new ParamValue(value, _currentValue.Y, _currentValue.Z, _currentValue.W),
            1 => new ParamValue(_currentValue.X, value, _currentValue.Z, _currentValue.W),
            2 => new ParamValue(_currentValue.X, _currentValue.Y, value, _currentValue.W),
            _ => new ParamValue(_currentValue.X, _currentValue.Y, _currentValue.Z, value),
        };
        _onParamChanged?.Invoke(_paramId, _currentValue);
    }

    public static ParamViewModel Create(int nodeSlot, int slot, EffectParam declaration,
        IReadOnlyDictionary<string, ParamValue> overrides, Action<FrameCommand> send,
        ParamModViewModel? mod = null, ModulationViewModel? modulation = null, string? address = null,
        ControlTarget? learnTarget = null, Action<ControlTarget>? beginLearn = null,
        Action? cancelLearn = null, Func<ControlTarget, bool>? unbind = null,
        Action<string, ParamValue>? onParamChanged = null)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(send);

        ParamValue current = overrides is not null && overrides.TryGetValue(declaration.Id, out ParamValue stored)
            ? stored
            : ParamLayout.ToParamValue(declaration.Default);
        return new ParamViewModel(nodeSlot, slot, declaration, current, send, mod, modulation, address,
            learnTarget, beginLearn, cancelLearn, unbind, onParamChanged);
    }

    public static ParamViewModel Create(int nodeSlot, int slot, EffectParam declaration,
        IReadOnlyDictionary<string, ParamValue> overrides, Action<FrameCommand> send,
        ParamModViewModel? mod, ModulationViewModel? modulation, string? address, Action? learn)
        => Create(nodeSlot, slot, declaration, overrides, send, mod, modulation, address,
            learn is null ? null : new ControlTarget(ControlTargetKind.NodeParam, string.Empty, declaration.Id, 0),
            learn is null ? null : _ => learn(), null, null);

    public static IReadOnlyList<string> EnumOptions(EffectParam declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        int count = EnumCount(declaration);
        string[] options = new string[count];
        bool named = string.Equals(declaration.Id, "blendMode", StringComparison.Ordinal)
            && count == Enum.GetValues<BlendMode>().Length;
        int first = (int)MathF.Round(MathF.Min(declaration.Min, declaration.Max));

        for (int i = 0; i < count; i++)
            options[i] = named
                ? ((BlendMode)(first + i)).ToString()
                : (i + 1).ToString(CultureInfo.InvariantCulture);

        return options;
    }

    private static int EnumCount(EffectParam declaration)
        => Math.Clamp((int)MathF.Round(MathF.Abs(declaration.Max - declaration.Min)) + 1, 1, 16);

    private static IReadOnlyList<ParamComponentViewModel> CreateComponents(int nodeSlot, int slot,
        EffectParam declaration, ParamValue current, Action<FrameCommand> send,
        ModulationViewModel? modulation, string? address, Action<int, float> onComponentChanged)
    {
        int width = ParamValue.SlotCountOf(declaration.Type);
        if (width <= 1)
            return Array.Empty<ParamComponentViewModel>();

        string[] labels = declaration.Type == ParamType.Color
            ? ["R", "G", "B", "A"]
            : ["X", "Y", "Z", "W"];
        float[] values = [current.X, current.Y, current.Z, current.W];

        ParamComponentViewModel[] components = new ParamComponentViewModel[width];
        for (int i = 0; i < width; i++)
        {
            int componentIndex = i;
            ParamModViewModel? mod = modulation is not null && !string.IsNullOrEmpty(address)
                ? modulation.ForParam(address, $"{declaration.Title} · {labels[i]}", i)
                : null;
            components[i] = new ParamComponentViewModel(labels[i], nodeSlot, slot + i, values[i], declaration.Step, send,
                mod, val => onComponentChanged(componentIndex, val));
        }

        return components;
    }
}

/// <summary>One labelled numeric field of a vector parameter.</summary>
public sealed class ParamComponentViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private readonly int _nodeSlot;
    private readonly int _slot;
    private readonly Action<float>? _onChanged;
    private string _text;

    public ParamComponentViewModel(string label, int nodeSlot, int slot, float value, double step,
        Action<FrameCommand> send, ParamModViewModel? mod = null, Action<float>? onChanged = null)
    {
        Label = label;
        _nodeSlot = nodeSlot;
        _slot = slot;
        _send = send;
        Mod = mod;
        _onChanged = onChanged;
        _text = ParamFormat.Scalar(value, step);
    }

    public string Label { get; }

    public ParamModViewModel? Mod { get; }

    public bool HasMod => Mod is not null;

    public string Text
    {
        get => _text;
        set
        {
            if (!SetProperty(ref _text, value ?? string.Empty))
                return;

            if (float.TryParse(_text, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                _onChanged?.Invoke(parsed);
                _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, parsed, float.NaN));
            }
        }
    }
}
