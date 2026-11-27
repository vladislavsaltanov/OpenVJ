using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The <c>⚙</c> popover for one node: one control per declared parameter, in declaration order. Auto-driven params
/// are written by the engine every frame, so they are filtered out here (they would fight the user); Texture and
/// Curve declarations carry no uniform slot and get their editor in a later slice.
/// <para>
/// Built fresh every time the popover opens, so the modulation lanes below it are seeded from the routes the deck
/// runs at that moment instead of from a stale copy.
/// </para>
/// </summary>
public sealed class NodeParamsViewModel : ObservableObject
{
    private readonly ModulationViewModel? _modulation;
    private Action? _onModRoutesChanged;

    public NodeParamsViewModel(NodeViewModel node, IEffect? effect, Action<FrameCommand> send, Action close,
        ModulationViewModel? modulation = null, Action<ControlTarget>? beginLearn = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(send);

        Node = node;
        Title = node.Title;
        CloseCommand = new RelayCommand(close);
        Modulation = modulation;
        _modulation = modulation;
        if (modulation is not null)
        {
            _onModRoutesChanged = () => OnPropertyChanged(nameof(HasSources));
            modulation.RoutesChanged += _onModRoutesChanged;
        }
        HasLearn = beginLearn is not null;
        LearnBypassCommand = beginLearn is null
            ? new RelayCommand(() => { })
            : new RelayCommand(() => beginLearn(new ControlTarget(ControlTargetKind.NodeBypass, node.InstanceId)));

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
                    Action? learnAction = beginLearn is null || declaration.Type is ParamType.Vec2 or ParamType.Vec3 or ParamType.Color
                        ? null
                        : () => beginLearn(new ControlTarget(ControlTargetKind.NodeParam, node.InstanceId, declaration.Id, 0));
                    parameters.Add(ParamViewModel.Create(
                        node.Slot, slot, declaration, node.Params, send, mod, modulation, address, learnAction));
                }

                slot += width; // auto-driven slots stay addressable even though they have no control
            }
        }

        Params = parameters;
        HasParams = parameters.Count > 0;
        Hint = effect is null
            ? "У этого узла нет параметров"
            : HasParams ? string.Empty : "Нет редактируемых параметров";
    }

    /// <summary>The deck's modulation table, shared with the popover so sources can be edited where they are used.</summary>
    public ModulationViewModel? Modulation { get; }

    /// <summary>[Query] Shared sources of this deck; an empty list means every parameter runs on its base value.</summary>
    public ObservableCollection<ModSourceViewModel> Sources
        => Modulation?.Sources ?? EmptySources;

    public bool HasSources => Sources.Count > 0;

    private static readonly ObservableCollection<ModSourceViewModel> EmptySources = new();

    public NodeViewModel Node { get; }

    public string Title { get; }

    public IReadOnlyList<ParamViewModel> Params { get; }

    public bool HasParams { get; }

    /// <summary>Why the popover is empty; empty string when there are controls.</summary>
    public string Hint { get; }

    public bool HasHint => Hint.Length > 0;

    public ICommand CloseCommand { get; }

    public ICommand LearnBypassCommand { get; }

    public bool HasLearn { get; }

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
/// fields for Vec2/Vec3/Color. Every edit is a <see cref="CommandKind.SetParam"/> command, so the render thread owns
/// the apply point.
/// </summary>
public sealed class ParamViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private readonly int _nodeSlot;
    private readonly int _slot;
    private readonly float _min;
    private readonly float _max;
    private double _value;
    private int _selectedIndex;
    private bool _isChecked;

    private ParamViewModel(int nodeSlot, int slot, EffectParam declaration, ParamValue current,
        Action<FrameCommand> send, ParamModViewModel? mod, ModulationViewModel? modulation, string? address,
        Action? learn)
    {
        _send = send;
        _nodeSlot = nodeSlot;
        _slot = slot;
        Mod = mod;
        HasLearn = learn is not null;
        LearnCommand = learn is null ? new RelayCommand(() => { }) : new RelayCommand(learn);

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
        Components = CreateComponents(nodeSlot, slot, declaration, current, send, modulation, address);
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

    /// <summary>Modulation lane of this parameter, null when it has none (non-Float, or no deck table wired).</summary>
    public ParamModViewModel? Mod { get; }

    public bool HasMod => Mod is not null;

    public bool HasLearn { get; }

    public ICommand LearnCommand { get; }

    /// <summary>Slider value; the number next to it is <see cref="ValueText"/>.</summary>
    public double Value
    {
        get => _value;
        set
        {
            double clamped = Math.Clamp(value, Min, Max);
            if (!SetProperty(ref _value, clamped))
                return;

            OnPropertyChanged(nameof(ValueText));
            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, (float)clamped, float.NaN));
        }
    }

    public string ValueText => ParamFormat.Scalar(_value, Step);

    /// <summary>Enum option index; the wire value is <c>Min + index</c>, the encoding the catalog declares.</summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, Math.Max(0, Options.Count - 1));
            if (!SetProperty(ref _selectedIndex, clamped))
                return;

            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, _min + clamped, float.NaN));
        }
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (!SetProperty(ref _isChecked, value))
                return;

            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, value ? 1f : 0f, float.NaN));
        }
    }

    /// <summary>
    /// [Query] Builds the control for one declaration, seeded from the node's override or the declared default, at
    /// the declaration's flattened slot so a vector component is addressable on its own.
    /// </summary>
    public static ParamViewModel Create(int nodeSlot, int slot, EffectParam declaration,
        IReadOnlyDictionary<string, ParamValue> overrides, Action<FrameCommand> send,
        ParamModViewModel? mod = null, ModulationViewModel? modulation = null, string? address = null,
        Action? learn = null)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(send);

        ParamValue current = overrides is not null && overrides.TryGetValue(declaration.Id, out ParamValue stored)
            ? stored
            : ParamLayout.ToParamValue(declaration.Default);
        return new ParamViewModel(nodeSlot, slot, declaration, current, send, mod, modulation, address, learn);
    }

    /// <summary>[Query] Option labels: the blend-mode enum by name where the contract defines it, ordinal otherwise.</summary>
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

    /// <summary>[Query] Declared option count, clamped: an Enum with a wild range still renders a usable list.</summary>
    private static int EnumCount(EffectParam declaration)
        => Math.Clamp((int)MathF.Round(MathF.Abs(declaration.Max - declaration.Min)) + 1, 1, 16);

    private static IReadOnlyList<ParamComponentViewModel> CreateComponents(int nodeSlot, int slot,
        EffectParam declaration, ParamValue current, Action<FrameCommand> send,
        ModulationViewModel? modulation, string? address)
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
            ParamModViewModel? mod = modulation is not null && !string.IsNullOrEmpty(address)
                ? modulation.ForParam(address, $"{declaration.Title} · {labels[i]}", i)
                : null;
            components[i] = new ParamComponentViewModel(labels[i], nodeSlot, slot + i, values[i], declaration.Step, send, mod);
        }

        return components;
    }
}

/// <summary>
/// One labelled numeric field of a vector parameter. Invalid text is ignored rather than reported: a half-typed
/// number must not throw on the UI thread, and the engine clamps the accepted value anyway.
/// </summary>
public sealed class ParamComponentViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private readonly int _nodeSlot;
    private readonly int _slot;
    private string _text;

    public ParamComponentViewModel(string label, int nodeSlot, int slot, float value, double step,
        Action<FrameCommand> send, ParamModViewModel? mod = null)
    {
        Label = label;
        _nodeSlot = nodeSlot;
        _slot = slot;
        _send = send;
        Mod = mod;
        _text = ParamFormat.Scalar(value, step);
    }

    public string Label { get; }

    /// <summary>Per-component modulation lane, null when no deck table is wired.</summary>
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
                _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, parsed, float.NaN));
        }
    }
}
