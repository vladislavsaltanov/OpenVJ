using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The <c>⚙</c> popover for one node: one control per declared parameter, in declaration order. Auto-driven params
/// are written by the engine every frame, so they are filtered out here (they would fight the user); Texture and
/// Curve declarations carry no uniform slot and get their editor in a later slice.
/// </summary>
public sealed class NodeParamsViewModel
{
    private readonly Action<string, IReadOnlyList<Modulator>> _setRoutes;

    /// <param name="routesFor">Routes the node already declared; a matching route seeds one LFO editor.</param>
    /// <param name="setRoutes">Sink for the rebuilt route list. Both default to no-ops so the popover can be
    /// built without a shell (tests, previews).</param>
    public NodeParamsViewModel(NodeViewModel node, IEffect? effect, Action<FrameCommand> send, Action close,
        Func<string, IReadOnlyList<Modulator>>? routesFor = null,
        Action<string, IReadOnlyList<Modulator>>? setRoutes = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(send);

        Node = node;
        Title = node.Title;
        _setRoutes = setRoutes ?? IgnoreRoutes;
        CloseCommand = new RelayCommand(close);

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
                    parameters.Add(ParamViewModel.Create(node.Slot, slot, declaration, node.Params, send,
                        node.InstanceId, routesFor));
                }

                slot += width; // auto-driven slots stay addressable even though they have no control
            }
        }

        Params = parameters;
        HasParams = parameters.Count > 0;
        Hint = effect is null
            ? "У этого узла нет параметров"
            : HasParams ? string.Empty : "Нет редактируемых параметров";

        // One subscription per float param: any LFO edit republishes the node's whole route list.
        for (int i = 0; i < parameters.Count; i++)
        {
            if (parameters[i].Lfo is { } lfo)
                lfo.ModulationsChanged += PublishRoutes;
        }
    }

    public NodeViewModel Node { get; }

    public string Title { get; }

    public IReadOnlyList<ParamViewModel> Params { get; }

    public bool HasParams { get; }

    /// <summary>Why the popover is empty; empty string when there are controls.</summary>
    public string Hint { get; }

    public bool HasHint => Hint.Length > 0;

    public ICommand CloseCommand { get; }

    /// <summary>
    /// [Command] Rebuilds this node's routes from the enabled LFO editors and hands them to the shell as one
    /// immutable list; a node with every LFO off publishes an empty list, which removes its entry.
    /// </summary>
    private void PublishRoutes()
    {
        List<Modulator> routes = new();
        for (int i = 0; i < Params.Count; i++)
        {
            if (Params[i].Lfo is { Enabled: true } lfo)
                routes.Add(lfo.ToModulator());
        }

        _setRoutes(Node.InstanceId, routes);
    }

    private static void IgnoreRoutes(string instanceId, IReadOnlyList<Modulator> routes)
    {
    }
}

/// <summary>
/// One declared parameter as a control: slider for Float, ComboBox for Enum, CheckBox for Toggle and labelled numeric
/// fields for Vec2/Vec3/Color. Every edit is a <see cref="CommandKind.SetParam"/> command, so the render thread owns
/// the apply point. A Float also owns an <see cref="LfoViewModel"/> — the only type the LFO lane drives in this
/// slice.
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
        Action<FrameCommand> send, LfoViewModel? lfo)
    {
        _send = send;
        _nodeSlot = nodeSlot;
        _slot = slot;

        Title = declaration.Title;
        Type = declaration.Type;
        Lfo = lfo;
        _min = MathF.Min(declaration.Min, declaration.Max);
        _max = MathF.Max(declaration.Min, declaration.Max);
        Min = _min;
        Max = _max;
        Step = declaration.Step;
        _value = Math.Clamp(current.X, _min, _max);
        _selectedIndex = Math.Clamp((int)MathF.Round(current.X - _min), 0, Math.Max(0, EnumCount(declaration) - 1));
        _isChecked = current.X >= 0.5f;
        Options = declaration.Type == ParamType.Enum ? EnumOptions(declaration) : Array.Empty<string>();
        Components = CreateComponents(nodeSlot, slot, declaration, current, send);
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

    /// <summary>Editor of this parameter's LFO route; null for every type the lane does not drive.</summary>
    public LfoViewModel? Lfo { get; }

    public bool HasLfo => Lfo is not null;

    public IReadOnlyList<string> Options { get; }

    public IReadOnlyList<ParamComponentViewModel> Components { get; }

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
    /// the declaration's flattened slot so a vector component is addressable on its own. A Float also gets its LFO
    /// editor, seeded from the route the node already declares for that address.
    /// </summary>
    /// <param name="instanceId">Node instance id, the first half of the LFO target address.</param>
    /// <param name="routesFor">Lookup of the node's declared routes; null means "no modulation yet".</param>
    public static ParamViewModel Create(int nodeSlot, int slot, EffectParam declaration,
        IReadOnlyDictionary<string, ParamValue> overrides, Action<FrameCommand> send,
        string instanceId = "", Func<string, IReadOnlyList<Modulator>>? routesFor = null)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(send);

        ParamValue current = overrides is not null && overrides.TryGetValue(declaration.Id, out ParamValue stored)
            ? stored
            : ParamLayout.ToParamValue(declaration.Default);

        LfoViewModel? lfo = null;
        if (declaration.Type == ParamType.Float)
        {
            string address = instanceId + "/" + declaration.Id;
            lfo = new LfoViewModel(address, SeedRoute(routesFor, instanceId, address));
        }

        return new ParamViewModel(nodeSlot, slot, declaration, current, send, lfo);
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

    /// <summary>[Query] The route already declared for this address, or null; the first component-0 match wins.</summary>
    private static Modulator? SeedRoute(Func<string, IReadOnlyList<Modulator>>? routesFor, string instanceId,
        string address)
    {
        if (routesFor is null || instanceId.Length == 0)
            return null;

        IReadOnlyList<Modulator> routes = routesFor(instanceId);
        for (int i = 0; i < routes.Count; i++)
        {
            Modulator route = routes[i];
            if (route.Component == 0 && string.Equals(route.TargetAddress, address, StringComparison.Ordinal))
                return route;
        }

        return null;
    }

    private static IReadOnlyList<ParamComponentViewModel> CreateComponents(int nodeSlot, int slot,
        EffectParam declaration, ParamValue current, Action<FrameCommand> send)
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
            components[i] = new ParamComponentViewModel(labels[i], nodeSlot, slot + i, values[i], declaration.Step, send);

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
        Action<FrameCommand> send)
    {
        Label = label;
        _nodeSlot = nodeSlot;
        _slot = slot;
        _send = send;
        _text = ParamFormat.Scalar(value, step);
    }

    public string Label { get; }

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

/// <summary>
/// The LFO lane of one Float parameter (spec §7.3): shape, tempo sync, rate and depth of the single route that
/// addresses <c>"{instanceId}/{paramId}"</c>. Every setter raises <see cref="ModulationsChanged"/>, which makes the
/// owning popover rebuild the node's route list and publish it as one immutable table.
/// </summary>
public sealed class LfoViewModel : ObservableObject
{
    private const double RateFloor = 0.01;
    private const double RateCeiling = 20.0;
    private const double DepthFloor = 0.0;
    private const double DepthCeiling = 1.0;

    /// <summary>Shape labels in <see cref="LfoShape"/> declaration order, so the index is the enum value.</summary>
    private static readonly string[] ShapeNames = ["Синус", "Треугольник", "Пила", "Квадрат", "Шум"];

    private readonly string _targetAddress;
    private bool _enabled;
    private int _shapeIndex;
    private bool _tempoSynced = true;
    private double _rate = 1.0;
    private double _depth = 0.25;

    /// <param name="targetAddress">Route address, <c>"{instanceId}/{paramId}"</c>.</param>
    /// <param name="seed">Route the node already declares for this address; null starts the lane switched off.</param>
    public LfoViewModel(string targetAddress, Modulator? seed = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetAddress);

        _targetAddress = targetAddress;
        ToggleCommand = new RelayCommand(() => Enabled = !Enabled);
        TempoCommand = new RelayCommand(() => TempoSynced = !TempoSynced);

        if (seed is null)
            return;

        _enabled = true;
        _shapeIndex = Math.Clamp((int)seed.Shape, 0, ShapeNames.Length - 1);
        _tempoSynced = seed.TempoSynced;
        _rate = ClampRate(seed.RateHz);
        _depth = ClampDepth(seed.Depth);
    }

    /// <summary>Raised by every setter: the popover own the route list, the lane only describes its entry.</summary>
    public event Action? ModulationsChanged;

    public string TargetAddress => _targetAddress;

    public IReadOnlyList<string> Shapes => ShapeNames;

    /// <summary>[Command] The <c>LFO</c> chip: an enabled lane emits one route on the next publish.</summary>
    public ICommand ToggleCommand { get; }

    /// <summary>[Command] The <c>темп</c> chip: rate reads as cycles per beat instead of hertz.</summary>
    public ICommand TempoCommand { get; }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (SetProperty(ref _enabled, value))
                RaiseChanged();
        }
    }

    /// <summary>Index into <see cref="Shapes"/>; clamped so a slider or a stale preset cannot address a shape.</summary>
    public int ShapeIndex
    {
        get => _shapeIndex;
        set
        {
            if (SetProperty(ref _shapeIndex, Math.Clamp(value, 0, ShapeNames.Length - 1)))
                RaiseChanged();
        }
    }

    public bool TempoSynced
    {
        get => _tempoSynced;
        set
        {
            if (!SetProperty(ref _tempoSynced, value))
                return;

            OnPropertyChanged(nameof(RateLabel));
            RaiseChanged();
        }
    }

    /// <summary>Rate in hertz, or cycles per beat while <see cref="TempoSynced"/>; clamped to 0.01..20.</summary>
    public double Rate
    {
        get => _rate;
        set
        {
            if (!SetProperty(ref _rate, ClampRate(value)))
                return;

            OnPropertyChanged(nameof(RateText));
            RaiseChanged();
        }
    }

    /// <summary>Depth 0..1; the engine scales it by half the declared range around the parameter value.</summary>
    public double Depth
    {
        get => _depth;
        set
        {
            if (!SetProperty(ref _depth, ClampDepth(value)))
                return;

            OnPropertyChanged(nameof(DepthText));
            RaiseChanged();
        }
    }

    public double RateMinimum => RateFloor;

    public double RateMaximum => RateCeiling;

    public double DepthMinimum => DepthFloor;

    public double DepthMaximum => DepthCeiling;

    /// <summary>[Query] Slider readout, invariant culture like every other numeric label in the shell.</summary>
    public string RateText => _rate.ToString("F2", CultureInfo.InvariantCulture);

    /// <summary>[Query] The <c>35 %</c> label next to the depth slider.</summary>
    public string DepthText => (_depth * 100d).ToString("F0", CultureInfo.InvariantCulture) + " %";

    /// <summary>[Query] Unit of the rate slider: the beat grid or the render clock.</summary>
    public string RateLabel => _tempoSynced ? "цикл/такт" : "Гц";

    /// <summary>[Query] This lane as one route; component 0 is the only component a Float has.</summary>
    public Modulator ToModulator()
        => new(_targetAddress, (LfoShape)_shapeIndex, _rate, (float)_depth, _tempoSynced, 0);

    private static double ClampRate(double value)
        => double.IsFinite(value) ? Math.Clamp(value, RateFloor, RateCeiling) : RateFloor;

    private static double ClampDepth(double value)
        => double.IsFinite(value) ? Math.Clamp(value, DepthFloor, DepthCeiling) : DepthFloor;

    private void RaiseChanged() => ModulationsChanged?.Invoke();
}
