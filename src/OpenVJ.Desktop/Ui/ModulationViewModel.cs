using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Core.Modulation;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The modulation table of the edited deck (spec phase-1 modulation v2): a list of shared sources, and the routes
/// that map them onto parameters. One source can feed many parameters, so the same LFO is edited once and shown as
/// "×N" on every parameter it moves. Every edit rebuilds the two immutable lists and publishes them through
/// <see cref="Sink"/>; the engine applies them at the next frame boundary.
/// </summary>
public sealed class ModulationViewModel : ObservableObject
{
    private readonly List<ModSource> _sources = new();
    private readonly List<ModRoute> _routes = new();
    private Action<IReadOnlyList<ModSource>, IReadOnlyList<ModRoute>>? _sink;

    /// <summary>[Command] Consumer end: the shell points this at the session once the GPU is up.</summary>
    public Action<IReadOnlyList<ModSource>, IReadOnlyList<ModRoute>>? Sink
    {
        get => _sink;
        set => _sink = value;
    }

    /// <summary>Shared sources of the edited deck, in declaration order; the editor writes through these.</summary>
    public ObservableCollection<ModSourceViewModel> Sources { get; } = new();

    /// <summary>[Command] Seeds the table from the bank that just loaded on the edited deck.</summary>
    public void Load(IReadOnlyList<ModSource>? sources, IReadOnlyList<ModRoute>? routes, bool notifySink = true)
    {
        _sources.Clear();
        _routes.Clear();
        if (sources is not null)
            _sources.AddRange(sources);
        if (routes is not null)
            _routes.AddRange(routes);

        RebuildSources();
        if (notifySink)
            Publish();
        else
            RoutesChanged?.Invoke();
    }

    /// <summary>
    /// [Query] One parameter (or vector component) modulation lane, built fresh when the popover opens and seeded
    /// from the routes that are loaded right now. It holds no engine state: every edit lands in <see cref="SetRoute"/>.
    /// </summary>
    public ParamModViewModel ForParam(string address, string title, int component = 0)
        => new(this, address, component, title);

    /// <summary>[Query] Routes that read one source, so the editor can show what else the source moves.</summary>
    public int FanOutOf(string sourceId)
    {
        int count = 0;
        for (int i = 0; i < _routes.Count; i++)
        {
            if (string.Equals(_routes[i].SourceId, sourceId, StringComparison.Ordinal))
                count++;
        }

        return count;
    }

    /// <summary>
    /// [Command] Writes one parameter's modulation: a route for the chosen source, or no route when the parameter is
    /// unmodulated. Every knob the owner asked for lives on the route.
    /// </summary>
    public void SetRoute(string address, ModSource? source, int component, float depth, float rangeMin,
        float rangeMax, ModCurve curve, bool bipolar)
    {
        RemoveRoutesOf(address, component);

        if (source is not null && !_sources.Contains(source))
            _sources.Add(source);

        if (source is not null && depth > 0f)
            _routes.Add(new ModRoute(source.Id, address, component, depth, rangeMin, rangeMax, curve, bipolar));

        RebuildSources();
        Publish();
    }

    /// <summary>[Command] Adds a source and returns it, so the caller can route a parameter at it in the same gesture.</summary>
    public ModSource AddSource(ModSourceKind kind, LfoShape shape = LfoShape.Sine)
    {
        string id = NextSourceId(kind);
        ModSource source = new(id, kind, DefaultTitle(kind, id), shape, RateHz: kind == ModSourceKind.Lfo ? 0.5 : 0.7,
            TempoSynced: kind == ModSourceKind.Lfo);
        _sources.Add(source);
        RebuildSources();
        Publish();
        return source;
    }

    /// <summary>[Command] Replaces one source in place; every route of it keeps working because the id is stable.</summary>
    public void ReplaceSource(ModSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        for (int i = 0; i < _sources.Count; i++)
        {
            if (!string.Equals(_sources[i].Id, source.Id, StringComparison.Ordinal))
                continue;

            _sources[i] = source;
            if (i < Sources.Count && string.Equals(Sources[i].Id, source.Id, StringComparison.Ordinal))
                Sources[i].Apply(source, FanOutOf(source.Id));
            else
                RebuildSources();
            Publish();
            return;
        }
    }

    /// <summary>[Command] Deletes a source together with every route that reads it.</summary>
    public void RemoveSource(string sourceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);

        _sources.RemoveAll(source => string.Equals(source.Id, sourceId, StringComparison.Ordinal));
        _routes.RemoveAll(route => string.Equals(route.SourceId, sourceId, StringComparison.Ordinal));
        RebuildSources();
        Publish();
    }

    /// <summary>[Query] The source a route of this parameter reads, if any.</summary>
    public ModRoute? RouteOf(string address, int component = 0)
    {
        for (int i = 0; i < _routes.Count; i++)
        {
            ModRoute route = _routes[i];
            if (route.Component == component && string.Equals(route.TargetAddress, address, StringComparison.Ordinal))
                return route;
        }

        return null;
    }

    /// <summary>[Query] Source by id, null when it is gone (a stale route is dropped by the engine anyway).</summary>
    public ModSource? SourceOf(string sourceId)
    {
        for (int i = 0; i < _sources.Count; i++)
        {
            if (string.Equals(_sources[i].Id, sourceId, StringComparison.Ordinal))
                return _sources[i];
        }

        return null;
    }

    /// <summary>Raised after routes changed, so an open popover can refresh its "×N" badges.</summary>
    public event Action? RoutesChanged;

    private void RemoveRoutesOf(string address, int component)
        => _routes.RemoveAll(route => route.Component == component
            && string.Equals(route.TargetAddress, address, StringComparison.Ordinal));

    private void RebuildSources()
    {
        Sources.Clear();
        for (int i = 0; i < _sources.Count; i++)
            Sources.Add(new ModSourceViewModel(_sources[i], this, FanOutOf(_sources[i].Id)));
    }

    private void Publish()
    {
        _sink?.Invoke(_sources.ToArray(), _routes.ToArray());
        RoutesChanged?.Invoke();
    }

    private string NextSourceId(ModSourceKind kind)
    {
        string prefix = kind switch
        {
            ModSourceKind.Lfo => "sin_",
            ModSourceKind.Random => "rnd_",
            ModSourceKind.Audio => "audio_",
            _ => "midi_",
        };

        for (int i = 1; ; i++)
        {
            string candidate = prefix + i.ToString(CultureInfo.InvariantCulture);
            if (SourceOf(candidate) is null)
                return candidate;
        }
    }

    private static string DefaultTitle(ModSourceKind kind, string id) => kind switch
    {
        ModSourceKind.Lfo => "Синус " + id[^1..],
        ModSourceKind.Random => "Случайный " + id[^1..],
        ModSourceKind.Audio => "Аудио " + id[^1..],
        _ => "MIDI " + id[^1..],
    };
}

/// <summary>
/// One shared source with its own knobs. Editing here changes every route that reads the source — that is what makes
/// fan-out usable: set the LFO once, watch three parameters move.
/// </summary>
public sealed class ModSourceViewModel : ObservableObject
{
    private static readonly string[] ShapeNames = ["Синус", "Треугольник", "Пила", "Квадрат", "Шум"];
    private static readonly string[] BandNames =
        ["низ", "низ-сред", "сред", "верх-сред", "верх", "воздух", "низ 2", "сред 2", "верх 2", "суб", "презенс", "край"];

    private readonly ModulationViewModel _owner;
    private ModSource _source;
    private int _fanOut;

    public ModSourceViewModel(ModSource source, ModulationViewModel owner, int fanOut)
    {
        _source = source;
        _owner = owner;
        _fanOut = fanOut;
        RemoveCommand = new RelayCommand(() => owner.RemoveSource(source.Id));
    }

    internal void Apply(ModSource source, int fanOut)
    {
        _source = source;
        if (_fanOut != fanOut)
        {
            _fanOut = fanOut;
            OnPropertyChanged(nameof(FanOut));
            OnPropertyChanged(nameof(FanOutText));
        }
    }

    public string Id => _source.Id;

    public string KindText => _source.Kind switch
    {
        ModSourceKind.Lfo => "LFO",
        ModSourceKind.Random => "Случайный",
        ModSourceKind.Audio => "Аудио",
        _ => "MIDI",
    };

    public bool IsLfo => _source.Kind == ModSourceKind.Lfo;

    public bool IsRandom => _source.Kind == ModSourceKind.Random;

    public bool IsAudio => _source.Kind == ModSourceKind.Audio;

    public bool IsMidi => _source.Kind == ModSourceKind.Midi;

    /// <summary>How many parameters this source drives; "×3" is the fan-out the owner asked to see.</summary>
    public int FanOut => _fanOut;

    public string FanOutText => "×" + FanOut.ToString(CultureInfo.InvariantCulture);

    public IReadOnlyList<string> Shapes => ShapeNames;

    public IReadOnlyList<string> Bands => BandNames;

    public ICommand RemoveCommand { get; }

    public string Title => _source.Title;

    /// <summary>LFO shape; index maps 1:1 onto <see cref="LfoShape"/> declaration order.</summary>
    public int ShapeIndex
    {
        get => (int)_source.Shape;
        set
        {
            int clamped = Math.Clamp(value, 0, ShapeNames.Length - 1);
            if (clamped == (int)_source.Shape)
                return;
            Push(_source with { Shape = (LfoShape)clamped });
            OnPropertyChanged();
        }
    }

    /// <summary>Audio band index; the analyzer publishes the same order.</summary>
    public int BandIndex
    {
        get => Math.Clamp(_source.Band, 0, BandNames.Length - 1);
        set
        {
            int clamped = Math.Clamp(value, 0, BandNames.Length - 1);
            if (clamped == _source.Band)
                return;
            Push(_source with { Band = clamped });
            OnPropertyChanged();
        }
    }

    /// <summary>Cycles per beat when tempo-synced, cycles per second otherwise.</summary>
    public double Rate
    {
        get => _source.RateHz;
        set => Push(_source with { RateHz = Math.Clamp(value, 0.01, 20) });
    }

    public bool TempoSynced
    {
        get => _source.TempoSynced;
        set => Push(_source with { TempoSynced = value });
    }

    /// <summary>Audio activation threshold: a band quieter than this contributes nothing.</summary>
    public double Threshold
    {
        get => _source.Threshold;
        set => Push(_source with { Threshold = (float)Math.Clamp(value, 0f, 1f) });
    }

    public int MidiController
    {
        get => _source.MidiController;
        set => Push(_source with { MidiController = Math.Clamp(value, 0, 127) });
    }

    private void Push(ModSource updated) => _owner.ReplaceSource(updated with { Title = _source.Title });
}

/// <summary>
/// One parameter's modulation lane inside the <c>⚙</c> popover: pick a shared source (or create one), then set the
/// window, strength, remap curve and polarity that this particular target uses.
/// </summary>
public sealed class ParamModViewModel : ObservableObject
{
    private static readonly string[] CurveNames = ["лин", "exp", "log", "ступ", "S"];
    private static readonly string[] NewSourceNames = ["новый Sin", "новый Random", "новый Audio", "новый MIDI"];

    private readonly ModulationViewModel _owner;
    private readonly string _address;
    private readonly int _component;
    private int _sourceIndex = -1;
    private string? _selectedSourceId;
    private bool _updatingOptions;
    private double _rangeMin;
    private double _rangeMax;
    private double _depth;
    private int _curveIndex;
    private bool _bipolar = true;

    public ParamModViewModel(ModulationViewModel owner, string address, int component, string title)
    {
        _owner = owner;
        _address = address;
        _component = component;
        Title = title;

        ModRoute? existing = owner.RouteOf(address, component);
        _depth = existing?.Depth ?? 0.5f;
        _rangeMin = existing?.RangeMin ?? 0;
        _rangeMax = existing?.RangeMax ?? 1;
        _curveIndex = existing is null ? 0 : (int)existing.Curve;
        _bipolar = existing?.Bipolar ?? true;
        _selectedSourceId = existing?.SourceId;
        SyncOptions();
        _sourceIndex = IndexOfSource(_selectedSourceId);
        ToggleCommand = new RelayCommand(Toggle);
        ClearCommand = new RelayCommand(Clear);
        _owner.RoutesChanged += OnOwnerRoutesChanged;
    }

    public string Title { get; }

    /// <summary>Live option list synced with shared deck sources plus "create new" entries (never mutated inside getters).</summary>
    public ObservableCollection<string> Options { get; } = new();

    public IReadOnlyList<string> Curves => CurveNames;

    public bool IsModulated => _sourceIndex >= 0;

    public bool ShowSettings => IsModulated;

    /// <summary>[Command] Chip click: clears the route when modulated, otherwise routes the first shared source.</summary>
    public ICommand ToggleCommand { get; }

    /// <summary>[Command] Removes the route, so the parameter runs on its base value again.</summary>
    public ICommand ClearCommand { get; }

    /// <summary>Short chip label: source title, or "МОД" when the parameter runs clean.</summary>
    public string ChipText => SelectedSource()?.Title ?? "МОД";

    public int SourceIndex
    {
        get => _sourceIndex;
        set
        {
            if (_updatingOptions)
                return; // ignore transient SelectingItemsControl reset while Options items are refreshed

            int count = _owner.Sources.Count;
            if (value >= count && value - count < NewSourceNames.Length)
            {
                ModSource created = _owner.AddSource((ModSourceKind)(value - count));
                _selectedSourceId = created.Id;
                SyncOptions();
                value = IndexOfSource(created.Id);
            }

            int index = Math.Clamp(value, -1, _owner.Sources.Count - 1);
            if (index == _sourceIndex)
                return;

            _sourceIndex = index;
            _selectedSourceId = index >= 0 && index < _owner.Sources.Count ? _owner.Sources[index].Id : null;
            Push();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsModulated));
            OnPropertyChanged(nameof(ShowSettings));
            OnPropertyChanged(nameof(ChipText));
        }
    }

    /// <summary>Window start of the normalized source; with the end it decides which slice of the swing reaches the param.</summary>
    public double RangeMin
    {
        get => _rangeMin;
        set
        {
            if (!SetProperty(ref _rangeMin, Math.Clamp(value, 0, 1)))
                return;
            if (_rangeMax < _rangeMin)
                RangeMax = _rangeMin;
            Push();
        }
    }

    public double RangeMax
    {
        get => _rangeMax;
        set
        {
            if (!SetProperty(ref _rangeMax, Math.Clamp(value, 0, 1)))
                return;
            if (_rangeMin > _rangeMax)
                RangeMin = _rangeMax;
            Push();
        }
    }

    /// <summary>Strength: 0..1 of the declared span.</summary>
    public double Depth
    {
        get => _depth;
        set
        {
            if (!SetProperty(ref _depth, Math.Clamp(value, 0, 1)))
                return;
            OnPropertyChanged(nameof(DepthText));
            Push();
        }
    }

    public string DepthText => ((int)Math.Round(_depth * 100)).ToString(CultureInfo.InvariantCulture) + " %";

    public int CurveIndex
    {
        get => _curveIndex;
        set
        {
            if (!SetProperty(ref _curveIndex, Math.Clamp(value, 0, CurveNames.Length - 1)))
                return;
            Push();
        }
    }

    public bool Bipolar
    {
        get => _bipolar;
        set
        {
            if (!SetProperty(ref _bipolar, value))
                return;
            Push();
        }
    }

    /// <summary>[Command] Clears the route: the parameter runs on its base value again.</summary>
    public void Clear()
    {
        _sourceIndex = -1;
        _selectedSourceId = null;
        Push();
        OnPropertyChanged(nameof(SourceIndex));
        OnPropertyChanged(nameof(IsModulated));
        OnPropertyChanged(nameof(ShowSettings));
        OnPropertyChanged(nameof(ChipText));
    }

    /// <summary>
    /// [Command] One-click routing for the chip: off means "route the first shared source, or create a sine when the
    /// deck has none yet", on means "clear". The combo below refines it to any source.
    /// </summary>
    private void Toggle()
    {
        if (IsModulated)
        {
            Clear();
            return;
        }

        if (_owner.Sources.Count > 0)
        {
            SourceIndex = 0;
            return;
        }

        ModSource created = _owner.AddSource(ModSourceKind.Lfo);
        _selectedSourceId = created.Id;
        SyncOptions();
        SourceIndex = IndexOfSource(created.Id);
    }

    private void Push()
    {
        ModSource? source = SelectedSource();
        _owner.SetRoute(_address, source, _component, (float)_depth, (float)_rangeMin, (float)_rangeMax,
            (ModCurve)_curveIndex, _bipolar);
    }

    private void OnOwnerRoutesChanged()
    {
        if (_updatingOptions)
            return;

        SyncOptions();
        int nextIndex = IndexOfSource(_selectedSourceId);
        if (nextIndex != _sourceIndex)
        {
            _sourceIndex = nextIndex;
            if (nextIndex < 0)
                _selectedSourceId = null;
            OnPropertyChanged(nameof(SourceIndex));
            OnPropertyChanged(nameof(IsModulated));
            OnPropertyChanged(nameof(ShowSettings));
            OnPropertyChanged(nameof(ChipText));
        }
        else
        {
            OnPropertyChanged(nameof(SourceIndex));
            OnPropertyChanged(nameof(ChipText));
        }
    }

    private void SyncOptions()
    {
        _updatingOptions = true;
        try
        {
            Options.Clear();
            for (int i = 0; i < _owner.Sources.Count; i++)
                Options.Add(_owner.Sources[i].Title + " · " + _owner.Sources[i].FanOutText);
            for (int i = 0; i < NewSourceNames.Length; i++)
                Options.Add(NewSourceNames[i]);
        }
        finally
        {
            _updatingOptions = false;
        }
    }

    /// <summary>[Query] Returns the selected shared source cleanly without mutating deck sources.</summary>
    private ModSource? SelectedSource()
    {
        if (_sourceIndex < 0 || _sourceIndex >= _owner.Sources.Count)
            return null;
        return _owner.SourceOf(_owner.Sources[_sourceIndex].Id);
    }

    internal void Detach() => _owner.RoutesChanged -= OnOwnerRoutesChanged;

    private int IndexOfSource(string? sourceId)
    {
        if (sourceId is null)
            return -1;

        for (int i = 0; i < _owner.Sources.Count; i++)
        {
            if (string.Equals(_owner.Sources[i].Id, sourceId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }
}
