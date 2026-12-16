using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Avalonia.Threading;
using MediaBrush = Avalonia.Media.IBrush;
using MediaColor = Avalonia.Media.Color;
using MediaSolidColorBrush = Avalonia.Media.SolidColorBrush;
using OpenVJ.Audio;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>Selectable OS audio endpoint or Windows process choice inside the audio node inspector.</summary>
public sealed record AudioTargetChoice(string? TargetId, string Label);

/// <summary>
/// Inspector popover for one node (video effect, merge, media source, or modular control node) or one
/// selected <see cref="ControlEdge"/> cable: edits parameters, asset bindings, incoming signal routes, and MIDI Learn.
/// </summary>
public sealed class NodeParamsViewModel : ObservableObject, IDisposable
{
    private readonly Action<string?>? _beginGesture;
    private readonly Action<string?>? _commitGesture;
    private readonly Action? _cancelGesture;
    private readonly Action<ControlTarget>? _beginLearn;
    private readonly Action? _cancelLearn;
    private readonly Func<ControlTarget, ControlBinding?>? _queryBinding;
    private readonly Func<ControlTarget, bool>? _unbind;
    private readonly ControlTarget _bypassTarget;
    private readonly Action<Action<string, AssetStatus>>? _unsubscribeAssetStatus;
    private readonly Action<string, AssetStatus>? _assetStatusHandler;
    private readonly Action<Action> _dispatchToUi;
    private readonly IAudioCaptureCatalog? _audioCatalog;
    private readonly Func<string, string>? _queryAudioStatus;
    private readonly Action<string?>? _setAudioTarget;
    private readonly IReadOnlyList<ControlEdge>? _incomingControlEdges;
    private readonly IReadOnlyDictionary<string, ControlSourceInfo>? _sources;
    private readonly string _deckTag;
    private readonly string? _assetSourceKey;
    private readonly ParamViewModel? _sourceModeParam;
    private readonly bool _isAudioReactNode;
    private readonly Func<string, string?>? _resolveAudioStreamKey;
    private readonly Func<string, float[], bool>? _readSpectrumBands;
    private readonly Func<string, AudioFileState?>? _queryAudioFileState;
    private ParamViewModel? _bandParam;
    private ParamViewModel? _rangeModeParam;
    private ParamViewModel? _freqLowParam;
    private ParamViewModel? _freqHighParam;
    private ParamViewModel? _audioPlayParam;
    private ParamViewModel? _audioStartParam;
    private double _audioTimelineValue;
    private double _audioTimelineMaximum = 1d;
    private double _audioSeekTarget = double.NaN;
    private double _audioSeekUntil;
    private double _lastTickSeconds;
    private string _audioTimeText = "0:00 / 0:00";
    private string _audioPlayPauseText = "Пауза";
    private bool _audioStateUpdating;
    private readonly float[][] _spectrumFrames =
    [
        new float[SpectrumAnalyzer.BandCount],
        new float[SpectrumAnalyzer.BandCount],
    ];
    private int _spectrumFrameIndex;
    private IReadOnlyList<float>? _spectrumBands;
    private double _spectrumLow;
    private double _spectrumHigh;
    private string _spectrumRangeText = string.Empty;
    private bool _spectrumRangeInitialized;
    private string? _assetPath;
    private string? _audioTarget;
    private string _customProcessText = string.Empty;
    private string _assetStatusText = string.Empty;
    private string _audioTargetHeader = string.Empty;
    private string _audioStreamStatusText = string.Empty;
    private bool _showAudioTargetSelector;
    private bool _showCustomProcessInput;
    private int _selectedAudioTargetIndex = -1;
    private bool _suppressAudioTargetWrite;
    private bool _isAssetError;
    private bool _disposed;
    private IReadOnlyDictionary<string, float>? _portLevels;
    private bool _isBypassLearning;
    private bool _hasBypassBinding;
    private string _bypassLearnText = "MIDI";

    public NodeParamsViewModel(NodeViewModel node, IEffect? effect, Action<FrameCommand> send, Action close,
        Action<ControlTarget>? beginLearn = null,
        Action? cancelLearn = null, Func<ControlTarget, ControlBinding?>? queryBinding = null,
        Func<ControlTarget, bool>? unbind = null, Func<ControlTarget?>? getPendingLearn = null,
        Action<string>? changeSource = null, Func<Task<string?>>? pickVideo = null, Action? deleteNode = null,
        Action<string, ParamValue>? onParamChanged = null,
        IReadOnlyList<ControlEdge>? incomingControlEdges = null,
        Func<string, string>? resolveNodeTitle = null,
        Action<ControlEdge>? onControlEdgeChanged = null,
        Action<ControlEdge>? onControlEdgeDeleted = null,
        IReadOnlyDictionary<string, ControlSourceInfo>? sources = null,
        IReadOnlyList<string>? monitorLabels = null,
        Func<string, Task<string?>>? pickAsset = null,
        Action<string?>? setNodeAsset = null,
        string deckTag = "A",
        Func<string, AssetStatus?>? queryAssetStatus = null,
        Action<Action<string, AssetStatus>>? subscribeAssetStatus = null,
        Action<Action<string, AssetStatus>>? unsubscribeAssetStatus = null,
        Action<Action>? dispatchToUi = null,
        IAudioCaptureCatalog? audioCatalog = null,
        Func<string, string>? queryAudioStatus = null,
        Action<string?>? setAudioTarget = null,
        IReadOnlyList<string>? exposedParams = null,
        Action<string, bool>? onTogglePin = null,
        Action<string?>? beginGesture = null,
        Action<string?>? commitGesture = null,
        Action? cancelGesture = null,
        Action<string, GradientValue>? onGradientChanged = null,
        Action<CustomNodeData>? onCustomChanged = null,
        Func<string, string?>? resolveAudioStreamKey = null,
        Func<string, float[], bool>? readSpectrumBands = null,
        Func<string, AudioFileState?>? queryAudioFileState = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        _portLevels = null;
        ArgumentNullException.ThrowIfNull(send);

        Node = node;
        Title = node.Title;
        Description = node.Description;
        CloseCommand = new RelayCommand(close);
        _beginGesture = beginGesture;
        _commitGesture = commitGesture;
        _cancelGesture = cancelGesture;
        _beginLearn = beginLearn;
        _cancelLearn = cancelLearn;
        _queryBinding = queryBinding;
        _unbind = unbind;
        _bypassTarget = new ControlTarget(ControlTargetKind.NodeBypass, node.InstanceId);
        _dispatchToUi = dispatchToUi ?? (action => Dispatcher.UIThread.Post(action));
        _unsubscribeAssetStatus = unsubscribeAssetStatus;
        _audioCatalog = audioCatalog;
        _queryAudioStatus = queryAudioStatus;
        _setAudioTarget = setAudioTarget;
        _incomingControlEdges = incomingControlEdges;
        _sources = sources;
        _deckTag = string.IsNullOrEmpty(deckTag) ? "A" : deckTag;
        _isAudioReactNode = string.Equals(node.EffectId, ControlNodeCatalog.AudioReactId, StringComparison.Ordinal);
        _resolveAudioStreamKey = resolveAudioStreamKey;
        _readSpectrumBands = readSpectrumBands;
        _queryAudioFileState = queryAudioFileState;
        ToggleAudioPlayCommand = new RelayCommand(ToggleAudioPlay);

        bool isAudioFileNode = string.Equals(node.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal);
        HasAudioTargetPicker = node.EffectId is ControlNodeCatalog.AudioInId or ControlNodeCatalog.AudioExtractId
            or ControlNodeCatalog.AudioReactId or ControlNodeCatalog.BeatReactId;
        _audioTarget = node.AssetOf(AudioStreamKey.TargetAssetKey);
        _customProcessText = _audioTarget ?? string.Empty;
        ApplyCustomProcessCommand = new RelayCommand(ApplyCustomProcessTarget);
        RefreshAudioCatalogCommand = new RelayCommand(RefreshAudioTargetPicker);

        HasLearn = beginLearn is not null;
        LearnBypassCommand = new RelayCommand(ToggleBypassLearn);
        UnbindBypassCommand = new RelayCommand(UnbindBypass);

        IsSourceNode = node.Kind == NodeKind.Source && changeSource is not null;
        SourceDetailsText = FormatSourceDetails(node.EffectId);
        HasAssetPicker = HasTextureAssetParam(node, effect) || isAudioFileNode;
        IsImageAsset = string.Equals(node.EffectId, AssetPathKey.ImageEffectId, StringComparison.Ordinal);
        IsAudioAsset = isAudioFileNode;
        _assetPath = node.AssetOf(AssetPathKey.PathParamId);
        ShowAudioTransport = isAudioFileNode && !string.IsNullOrWhiteSpace(_assetPath);
        if (HasAssetPicker && !string.IsNullOrWhiteSpace(_assetPath))
        {
            string canonical = AssetPathKey.Canonicalize(_assetPath);
            _assetSourceKey = IsImageAsset
                ? AssetPathKey.ImageSourceKey(canonical)
                : AssetPathKey.VideoLoopSourceKey(deckTag, node.InstanceId, canonical);
        }

        PickAssetCommand = new RelayCommand(async () =>
        {
            if (pickAsset is null || setNodeAsset is null)
                return;
            string? picked = await pickAsset(node.EffectId).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(picked))
                setNodeAsset(picked);
        });
        ClearAssetCommand = new RelayCommand(() => setNodeAsset?.Invoke(null));

        if (HasAssetPicker)
        {
            if (IsAudioAsset)
            {
                IsAssetError = false;
                _assetStatusText = HasAssetSelected ? "Аудиофайл готов" : string.Empty;
            }
            else
            {
                AssetStatus? current = _assetSourceKey is not null ? queryAssetStatus?.Invoke(_assetSourceKey) : null;
                ApplyAssetStatus(current);
                if (_assetSourceKey is not null && subscribeAssetStatus is not null)
                {
                    _assetStatusHandler = OnRenderAssetStatusChanged;
                    subscribeAssetStatus(_assetStatusHandler);
                }
            }
        }
        else
        {
            _assetStatusText = string.Empty;
        }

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

        if (string.Equals(node.EffectId, ControlNodeCatalog.CombineId, StringComparison.Ordinal))
        {
            CombineRack = new CombineRackViewModel(node, send, onParamChanged, incomingControlEdges);
            Params = Array.Empty<ParamViewModel>();
            HasParams = false;
            DirectEdges = Array.Empty<ControlEdgeRouteViewModel>();
            Hint = string.Empty;
            RefreshLearnState(getPendingLearn?.Invoke(), queryBinding);
            return;
        }

        IReadOnlyList<EffectParam>? declaredParams = effect?.Params;
        IReadOnlyDictionary<string, string[]>? enumLabels = null;
        if (declaredParams is null && node.Kind == NodeKind.Output)
        {
            declaredParams = OutputNodeCatalog.Params;
            // Copy on override: the catalog's dictionary is shared and must stay untouched.
            enumLabels = monitorLabels is null
                ? OutputNodeCatalog.EnumLabels
                : new Dictionary<string, string[]>(OutputNodeCatalog.EnumLabels, StringComparer.Ordinal)
                {
                    [OutputNodeCatalog.MonitorParamId] = [.. monitorLabels],
                };
        }
        else if (declaredParams is null && node.Kind.IsControl()
            && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? control))
        {
            declaredParams = control.Params;
            enumLabels = control.EnumLabels;
        }

        if (string.Equals(node.EffectId, CustomNodeRules.VideoEffectId, StringComparison.Ordinal)
            || string.Equals(node.EffectId, ControlNodeCatalog.CustomId, StringComparison.Ordinal))
        {
            CustomNodeDomain domain = string.Equals(node.EffectId, CustomNodeRules.VideoEffectId, StringComparison.Ordinal)
                ? CustomNodeDomain.Video
                : CustomNodeDomain.Control;
            CustomEditor = new CustomNodeEditorViewModel(node, domain, onCustomChanged);
            CustomNodeData customData = node.Custom ?? CustomNodeData.CreateDefault(domain);
            declaredParams = BuildCustomDeclarations(customData);
            enumLabels = null;
        }

        List<ParamViewModel> parameters = new();
        if (declaredParams is not null)
        {
            int slot = 0;
            for (int i = 0; i < declaredParams.Count; i++)
            {
                EffectParam declaration = declaredParams[i];
                int width = ParamValue.SlotCountOf(declaration.Type);
                if ((width > 0 || declaration.Type == ParamType.Gradient) && !declaration.AutoDriven)
                {
                    ControlTarget? target = beginLearn is null
                        || declaration.Type is ParamType.Vec2 or ParamType.Vec3 or ParamType.Color or ParamType.Gradient
                        ? null
                        : new ControlTarget(ControlTargetKind.NodeParam, node.InstanceId, declaration.Id, 0);
                    string[]? labels = enumLabels is not null && enumLabels.TryGetValue(declaration.Id, out string[]? found)
                        ? found
                        : null;
                    bool canPin = width > 0 && onTogglePin is not null && node.Kind is NodeKind.Effect or NodeKind.Merge;
                    bool isPinned = canPin && exposedParams is not null
                        && exposedParams.Any(p => string.Equals(p, declaration.Id, StringComparison.Ordinal));
                    GradientValue? initialGrad = declaration.Type == ParamType.Gradient
                        && node.Gradients is not null
                        && node.Gradients.TryGetValue(declaration.Id, out GradientValue? foundGrad)
                        ? foundGrad
                        : null;
                    ParamViewModel row = ParamViewModel.Create(
                        node.Slot, slot, declaration, node.Params, send,
                        target, beginLearn, cancelLearn, unbind, onParamChanged,
                        labels, incomingControlEdges, resolveNodeTitle, onControlEdgeChanged, onControlEdgeDeleted,
                        sources, canPin, isPinned, onTogglePin is null ? null : pinned => onTogglePin(declaration.Id, pinned),
                        initialGrad, onGradientChanged);
                    if (HasAudioTargetPicker && string.Equals(declaration.Id, "sourceMode", StringComparison.Ordinal))
                        _sourceModeParam = row;
                    if (isAudioFileNode && string.Equals(declaration.Id, "play", StringComparison.Ordinal))
                        _audioPlayParam = row;
                    if (isAudioFileNode && string.Equals(declaration.Id, "startSec", StringComparison.Ordinal))
                        _audioStartParam = row;

                    // AudioReact hides the legacy band enum and internal range params; the spectrum curve edits them.
                    if (_isAudioReactNode && declaration.Id is "band" or "rangeMode" or "freqLow" or "freqHigh")
                    {
                        switch (declaration.Id)
                        {
                            case "band":
                                _bandParam = row;
                                break;
                            case "rangeMode":
                                _rangeModeParam = row;
                                break;
                            case "freqLow":
                                _freqLowParam = row;
                                break;
                            case "freqHigh":
                                _freqHighParam = row;
                                break;
                        }
                    }
                    else
                    {
                        parameters.Add(row);
                    }
                }

                slot += width; // auto-driven slots stay addressable even though they have no control
            }
        }

        if (_isAudioReactNode)
            InitializeSpectrumRange();

        if (HasAudioTargetPicker)
        {
            if (_sourceModeParam is not null)
                _sourceModeParam.PropertyChanged += OnSourceModePropertyChanged;
            ApplyForcedInputSourceMode();
            RefreshAudioTargetPicker();
        }

        Params = parameters;
        HasParams = parameters.Count > 0;
        DirectEdges = Array.Empty<ControlEdgeRouteViewModel>();
        Hint = IsSourceNode || HasParams || HasAssetPicker || CustomEditor is not null
            ? string.Empty
            : (declaredParams is null ? "У этого узла нет параметров" : "Нет редактируемых параметров");

        RefreshLearnState(getPendingLearn?.Invoke(), queryBinding);
    }

    private NodeParamsViewModel(ControlEdge edge, string title, Action close,
        Action<ControlEdge> onChanged, Action<ControlEdge> onDeleted, ControlSourceInfo? source = null,
        Action<string?>? beginGesture = null, Action<string?>? commitGesture = null, Action? cancelGesture = null)
    {
        Node = null!;
        Title = title;
        Description = string.Empty;
        CloseCommand = new RelayCommand(close);
        _beginGesture = beginGesture;
        _commitGesture = commitGesture;
        _cancelGesture = cancelGesture;
        LearnBypassCommand = new RelayCommand(() => { });
        UnbindBypassCommand = new RelayCommand(() => { });
        SelectCamera1Command = new RelayCommand(() => { });
        SelectCamera2Command = new RelayCommand(() => { });
        SelectVideoFileCommand = new RelayCommand(() => { });
        PickAssetCommand = new RelayCommand(() => { });
        ClearAssetCommand = new RelayCommand(() => { });
        ApplyCustomProcessCommand = new RelayCommand(() => { });
        RefreshAudioCatalogCommand = new RelayCommand(() => { });
        ToggleAudioPlayCommand = new RelayCommand(() => { });
        _deckTag = "A";
        _dispatchToUi = static action => action();
        DeleteNodeCommand = new RelayCommand(() => { });
        Params = Array.Empty<ParamViewModel>();
        DirectEdges = [new ControlEdgeRouteViewModel(edge, title, onChanged, e =>
        {
            onDeleted(e);
            close();
        }, source)];
        Hint = string.Empty;
        SourceDetailsText = string.Empty;
    }

    /// <summary>[Query] Opens a focused parameter sheet for one control cable.</summary>
    public static NodeParamsViewModel ForControlEdge(
        ControlEdge edge,
        string sourceTitle,
        string targetTitle,
        Action close,
        Action<ControlEdge> onChanged,
        Action<ControlEdge> onDeleted,
        ControlSourceInfo? source = null,
        Action<string?>? beginGesture = null,
        Action<string?>? commitGesture = null,
        Action? cancelGesture = null)
    {
        ArgumentNullException.ThrowIfNull(edge);
        string title = $"{sourceTitle} ({edge.FromPortId}) → {targetTitle}.{edge.ToTargetId}";
        return new NodeParamsViewModel(edge, title, close, onChanged, onDeleted, source,
            beginGesture, commitGesture, cancelGesture);
    }

    /// <summary>[Command] Begins an Undo/Redo gesture transaction for continuous slider or color drags.</summary>
    public void BeginGesture(string? label = null) => _beginGesture?.Invoke(label);

    /// <summary>[Command] Commits an Undo/Redo gesture transaction when pointer drag ends.</summary>
    public void CommitGesture(string? label = null) => _commitGesture?.Invoke(label);

    /// <summary>[Command] Cancels an uncommitted Undo/Redo gesture transaction.</summary>
    public void CancelGesture() => _cancelGesture?.Invoke();

    public NodeViewModel Node { get; }

    public string Title { get; }

    /// <summary>One-line explanation of the inspected node; empty for a cable sheet or an undeclared node.</summary>
    public string Description { get; }

    public bool HasDescription => Description.Length > 0;

    public IReadOnlyList<ParamViewModel> Params { get; }

    public bool HasParams { get; }

    /// <summary>Populated only when inspecting a single <see cref="ControlEdge"/> cable directly.</summary>
    public IReadOnlyList<ControlEdgeRouteViewModel> DirectEdges { get; }

    /// <summary>[Command] UI tick: advance every route preview (called by the inspector window's timer).</summary>
    public void Tick(double timeSeconds, double bpm)
    {
        _lastTickSeconds = timeSeconds;
        CombineRack?.Tick(_portLevels);
        for (int i = 0; i < Params.Count; i++)
            Params[i].Tick(timeSeconds, bpm, _portLevels);
        for (int i = 0; i < DirectEdges.Count; i++)
            DirectEdges[i].Tick(timeSeconds, bpm, _portLevels);
        if (_isAudioReactNode)
            UpdateSpectrumBands();
        if (ShowAudioTransport)
            UpdateAudioTransport(timeSeconds);
    }

    /// <summary>[Query] True for an audio-file node with a selected file; exposes the transport timeline in the inspector.</summary>
    public bool ShowAudioTransport { get; }

    public double AudioTimelineMaximum
    {
        get => _audioTimelineMaximum;
        private set => SetProperty(ref _audioTimelineMaximum, value);
    }

    /// <summary>[Query/Command] Playback position in seconds; edits seek the file through its start-offset parameter.</summary>
    public double AudioTimelineValue
    {
        get => _audioTimelineValue;
        set
        {
            if (!double.IsFinite(value))
                return;
            double clamped = Math.Clamp(value, 0d, Math.Max(0.01d, _audioTimelineMaximum));
            if (Math.Abs(clamped - _audioTimelineValue) < 1e-4)
                return;

            _audioTimelineValue = clamped;
            OnPropertyChanged();
            if (_audioStateUpdating)
                return;

            _audioSeekTarget = clamped;
            _audioSeekUntil = _lastTickSeconds + 0.6d;
            if (_audioStartParam is not null)
                _audioStartParam.Value = clamped;
        }
    }

    public string AudioTimeText
    {
        get => _audioTimeText;
        private set => SetProperty(ref _audioTimeText, value);
    }

    public string AudioPlayPauseText
    {
        get => _audioPlayPauseText;
        private set => SetProperty(ref _audioPlayPauseText, value);
    }

    public ICommand ToggleAudioPlayCommand { get; }

    private void ToggleAudioPlay()
    {
        if (_audioPlayParam is not null)
            _audioPlayParam.IsChecked = !_audioPlayParam.IsChecked;
    }

    private void UpdateAudioTransport(double timeSeconds)
    {
        if (Node is null || string.IsNullOrWhiteSpace(_assetPath))
            return;

        string canonical = AssetPathKey.Canonicalize(_assetPath);
        string streamKey = AudioStreamKey.ForAudioFile(_deckTag, Node.InstanceId, canonical);
        AudioFileState? snapshot = _queryAudioFileState?.Invoke(streamKey);
        if (snapshot is not { } state)
        {
            AudioPlayPauseText = _audioPlayParam?.IsChecked == true ? "Пауза" : "Продолжить";
            return;
        }

        double duration = state.DurationSeconds > 0.05d ? state.DurationSeconds : 0d;
        bool seeking = timeSeconds < _audioSeekUntil
            && double.IsFinite(_audioSeekTarget)
            && Math.Abs(state.PositionSeconds - _audioSeekTarget) > 0.5d;
        AudioPlayPauseText = state.IsPlaying ? "Пауза" : "Продолжить";

        _audioStateUpdating = true;
        try
        {
            if (duration > 0d && Math.Abs(duration - _audioTimelineMaximum) > 0.001d)
                AudioTimelineMaximum = duration;

            double position = seeking
                ? _audioSeekTarget
                : duration > 0d ? Math.Clamp(state.PositionSeconds, 0d, duration) : Math.Max(0d, state.PositionSeconds);
            if (Math.Abs(position - _audioTimelineValue) > 0.02d)
            {
                _audioTimelineValue = position;
                OnPropertyChanged(nameof(AudioTimelineValue));
            }

            AudioTimeText = duration > 0d
                ? $"{FormatAudioTime(position)} / {FormatAudioTime(duration)}"
                : FormatAudioTime(position);
        }
        finally
        {
            _audioStateUpdating = false;
        }
    }

    private static string FormatAudioTime(double seconds)
    {
        int total = (int)Math.Floor(Math.Max(0d, seconds));
        int hours = total / 3600;
        int minutes = total % 3600 / 60;
        int secs = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes}:{secs:00}";
    }

    /// <summary>[Command] Latest per-port control telemetry, read by the next tick.</summary>
    public void UpdatePortLevels(IReadOnlyDictionary<string, float>? levels)
    {
        _portLevels = levels;
        CombineRack?.Tick(levels);
        if (HasAudioTargetPicker)
            RefreshAudioStreamStatus();
    }

    public bool HasAudioTargetPicker { get; }

    /// <summary>[Query] True for <c>ctrl.audio_react</c>: shows the live spectrum curve and frequency-range window.</summary>
    public bool HasSpectrumRange => _isAudioReactNode;

    /// <summary>[Query] Live analyzer band snapshot for the curve, updated on the inspector timer.</summary>
    public IReadOnlyList<float>? SpectrumBands
    {
        get => _spectrumBands;
        private set => SetProperty(ref _spectrumBands, value);
    }

    /// <summary>[Query] Selected frequency window formatted in hertz/kilohertz.</summary>
    public string SpectrumRangeText
    {
        get => _spectrumRangeText;
        private set => SetProperty(ref _spectrumRangeText, value);
    }

    /// <summary>[Command] Normalized lower frequency bound (0 = 20 Hz, 1 = 16 kHz) selected on the spectrum curve.</summary>
    public double SpectrumLow
    {
        get => _spectrumLow;
        set
        {
            if (!_spectrumRangeInitialized || !double.IsFinite(value))
                return;
            double high = Math.Clamp(_spectrumHigh, SpectrumRangeControl.MinSpan, 1d);
            double low = Math.Clamp(value, 0d, Math.Max(0d, high - SpectrumRangeControl.MinSpan));
            ApplySpectrumRange(low, high);
        }
    }

    /// <summary>[Command] Normalized upper frequency bound (0 = 20 Hz, 1 = 16 kHz) selected on the spectrum curve.</summary>
    public double SpectrumHigh
    {
        get => _spectrumHigh;
        set
        {
            if (!_spectrumRangeInitialized || !double.IsFinite(value))
                return;
            double low = Math.Clamp(_spectrumLow, 0d, 1d - SpectrumRangeControl.MinSpan);
            double high = Math.Clamp(value, low + SpectrumRangeControl.MinSpan, 1d);
            ApplySpectrumRange(low, high);
        }
    }

    public ObservableCollection<AudioTargetChoice> AudioTargetOptions { get; } = new();

    public bool ShowAudioTargetSelector
    {
        get => _showAudioTargetSelector;
        private set => SetProperty(ref _showAudioTargetSelector, value);
    }

    public bool ShowCustomProcessInput
    {
        get => _showCustomProcessInput;
        private set => SetProperty(ref _showCustomProcessInput, value);
    }

    public string AudioTargetHeader
    {
        get => _audioTargetHeader;
        private set => SetProperty(ref _audioTargetHeader, value);
    }

    public int SelectedAudioTargetIndex
    {
        get => _selectedAudioTargetIndex;
        set
        {
            int clamped = AudioTargetOptions.Count == 0
                ? -1
                : Math.Clamp(value, 0, AudioTargetOptions.Count - 1);
            if (!SetProperty(ref _selectedAudioTargetIndex, clamped) || _suppressAudioTargetWrite || clamped < 0)
                return;

            string? chosen = AudioTargetOptions[clamped].TargetId;
            _audioTarget = chosen;
            if (CurrentAudioMode == AudioSourceMode.Process)
                CustomProcessText = chosen ?? string.Empty;
            _setAudioTarget?.Invoke(chosen);
            RefreshAudioStreamStatus();
        }
    }

    public string CustomProcessText
    {
        get => _customProcessText;
        set => SetProperty(ref _customProcessText, value ?? string.Empty);
    }

    public string AudioStreamStatusText
    {
        get => _audioStreamStatusText;
        private set => SetProperty(ref _audioStreamStatusText, value);
    }

    public ICommand ApplyCustomProcessCommand { get; }

    public ICommand RefreshAudioCatalogCommand { get; }

    public CombineRackViewModel? CombineRack { get; }

    public bool IsCombineNode => CombineRack is not null;

    /// <summary>Custom function editor for <c>fx.custom</c> / <c>ctrl.custom</c>; null for built-in nodes.</summary>
    public CustomNodeEditorViewModel? CustomEditor { get; }

    public bool IsCustomNode => CustomEditor is not null;

    private static IReadOnlyList<EffectParam> BuildCustomDeclarations(CustomNodeData data)
    {
        if (data.Args.Count == 0)
            return Array.Empty<EffectParam>();

        EffectParam[] parameters = new EffectParam[data.Args.Count];
        for (int i = 0; i < parameters.Length; i++)
        {
            CustomArg arg = data.Args[i];
            parameters[i] = new EffectParam(
                CustomNodeRules.SlotIdOf(i), ParamType.Float, arg.Name, arg.Default, -4f, 4f, 0.01f,
                Description: $"Аргумент {i + 1} ({CustomNodeRules.SlotIdOf(i)}).");
        }

        return parameters;
    }

    public bool HasDirectEdges => DirectEdges.Count > 0;

    public bool IsSourceNode { get; }

    public string SourceDetailsText { get; }

    public bool HasAssetPicker { get; }

    public bool IsImageAsset { get; }

    public bool IsAudioAsset { get; }

    public string AssetPickerHeader => IsAudioAsset ? "Аудиофайл" : "Файл ассета";

    public bool HasAssetSelected => !string.IsNullOrWhiteSpace(_assetPath);

    public string AssetFileName => string.IsNullOrWhiteSpace(_assetPath) ? "Файл не выбран" : Path.GetFileName(_assetPath);

    public string AssetFileToolTip => string.IsNullOrWhiteSpace(_assetPath)
        ? (IsAudioAsset ? "Выберите аудиофайл" : "Выберите файл для генератора")
        : _assetPath;

    public string AssetPickerButtonText => IsImageAsset
        ? "Выбрать изображение..."
        : IsAudioAsset ? "Выбрать аудио..." : "Выбрать видео...";

    public string AssetStatusText
    {
        get => _assetStatusText;
        private set => SetProperty(ref _assetStatusText, value);
    }

    public bool IsAssetError
    {
        get => _isAssetError;
        private set => SetProperty(ref _isAssetError, value);
    }

    public ICommand PickAssetCommand { get; }

    public ICommand ClearAssetCommand { get; }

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
        if (Node is null)
            return;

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

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_sourceModeParam is not null)
            _sourceModeParam.PropertyChanged -= OnSourceModePropertyChanged;
        if (_assetStatusHandler is not null)
            _unsubscribeAssetStatus?.Invoke(_assetStatusHandler);
    }

    private AudioSourceMode CurrentAudioMode
    {
        get
        {
            if (Node is null)
                return AudioSourceMode.FromNode;

            float? paramValue = _sourceModeParam is not null ? (float)_sourceModeParam.SelectedIndex : null;
            return AudioStreamKey.ResolveMode(
                new SceneNode(Node.InstanceId, Node.Kind, Node.EffectId, Node.Enabled, SceneNode.EmptyParams),
                paramValue);
        }
    }

    private void OnSourceModePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || string.Equals(e.PropertyName, nameof(ParamViewModel.SelectedIndex), StringComparison.Ordinal))
            RefreshAudioTargetPicker();
    }

    private void RefreshAudioTargetPicker()
    {
        if (!HasAudioTargetPicker)
            return;

        AudioSourceMode mode = CurrentAudioMode;
        ShowAudioTargetSelector = mode is AudioSourceMode.Loopback or AudioSourceMode.Process or AudioSourceMode.Capture;
        ShowCustomProcessInput = mode == AudioSourceMode.Process;
        AudioTargetHeader = mode switch
        {
            AudioSourceMode.Loopback => "УСТРОЙСТВО ВЫВОДА (LOOPBACK)",
            AudioSourceMode.Process => "ПРОЦЕСС WINDOWS (EXE)",
            AudioSourceMode.Capture => "МИКРОФОН / АУДИОВХОД",
            _ => string.Empty,
        };

        _suppressAudioTargetWrite = true;
        try
        {
            AudioTargetOptions.Clear();
            int selected = -1;

            if (mode is AudioSourceMode.Loopback or AudioSourceMode.Capture)
            {
                bool isCapture = mode == AudioSourceMode.Capture;
                AudioTargetOptions.Add(new AudioTargetChoice(null, "По умолчанию (ОС)"));
                selected = 0;

                IReadOnlyList<AudioEndpointInfo> endpoints = _audioCatalog?.EnumerateEndpoints(isCapture) ?? [];
                for (int i = 0; i < endpoints.Count; i++)
                {
                    AudioEndpointInfo ep = endpoints[i];
                    string label = ep.IsDefault ? $"{ep.Name} (по умолч.)" : ep.Name;
                    AudioTargetOptions.Add(new AudioTargetChoice(ep.Id, label));
                    if (!string.IsNullOrWhiteSpace(_audioTarget)
                        && string.Equals(_audioTarget, ep.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = AudioTargetOptions.Count - 1;
                    }
                }
            }
            else if (mode == AudioSourceMode.Process)
            {
                AudioTargetOptions.Add(new AudioTargetChoice(null, "— Выберите процесс —"));
                selected = 0;

                IReadOnlyList<AudioProcessInfo> processes = _audioCatalog?.EnumerateProcesses() ?? [];
                bool matchedSaved = false;
                for (int i = 0; i < processes.Count; i++)
                {
                    AudioProcessInfo p = processes[i];
                    AudioTargetOptions.Add(new AudioTargetChoice(p.ProcessName, p.DisplayTitle));
                    if (!string.IsNullOrWhiteSpace(_audioTarget)
                        && string.Equals(_audioTarget, p.ProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = AudioTargetOptions.Count - 1;
                        matchedSaved = true;
                    }
                }

                // Keep a persisted exe target selectable even while that application is currently closed.
                if (!matchedSaved && !string.IsNullOrWhiteSpace(_audioTarget))
                {
                    string norm = NormalizeExecutableTarget(_audioTarget);
                    AudioTargetOptions.Add(new AudioTargetChoice(norm, $"{norm} (не запущен)"));
                    selected = AudioTargetOptions.Count - 1;
                }
            }

            _selectedAudioTargetIndex = selected;
            OnPropertyChanged(nameof(SelectedAudioTargetIndex));
        }
        finally
        {
            _suppressAudioTargetWrite = false;
        }

        RefreshAudioStreamStatus();
    }

    private void ApplyCustomProcessTarget()
    {
        if (CurrentAudioMode != AudioSourceMode.Process)
            return;

        string normalized = NormalizeExecutableTarget(_customProcessText);
        if (string.IsNullOrEmpty(normalized))
        {
            _audioTarget = null;
            _setAudioTarget?.Invoke(null);
            RefreshAudioTargetPicker();
            return;
        }

        _audioTarget = normalized;
        CustomProcessText = normalized;
        _setAudioTarget?.Invoke(normalized);
        RefreshAudioTargetPicker();
    }

    private void RefreshAudioStreamStatus()
    {
        if (!HasAudioTargetPicker || Node is null)
            return;

        AudioSourceMode mode = CurrentAudioMode;
        if (mode == AudioSourceMode.FromNode)
        {
            AudioStreamStatusText = ResolveFromNodeStatus();
            return;
        }

        if (mode == AudioSourceMode.Auto)
        {
            if (HasIncomingSpectrumWire())
            {
                AudioStreamStatusText = ResolveFromNodeStatus();
                return;
            }

            const string autoKey = AudioStreamKey.DefaultLoopback;
            string autoHostStatus = _queryAudioStatus?.Invoke(autoKey) ?? string.Empty;
            AudioStreamStatusText = !string.IsNullOrEmpty(autoHostStatus)
                ? autoHostStatus
                : "Авто: системный звук (ОС)";
            return;
        }

        if (mode == AudioSourceMode.Process && string.IsNullOrWhiteSpace(_audioTarget))
        {
            AudioStreamStatusText = "Выберите процесс или введите имя .exe";
            return;
        }

        string key = mode switch
        {
            AudioSourceMode.Loopback => AudioStreamKey.ForLoopback(_audioTarget),
            AudioSourceMode.Capture => AudioStreamKey.ForCapture(_audioTarget),
            AudioSourceMode.Process => AudioStreamKey.ForProcess(_audioTarget),
            _ => string.Empty,
        };

        string hostStatus = !string.IsNullOrEmpty(key) ? (_queryAudioStatus?.Invoke(key) ?? string.Empty) : string.Empty;
        if (!string.IsNullOrEmpty(hostStatus))
        {
            AudioStreamStatusText = hostStatus;
            return;
        }

        AudioStreamStatusText = mode switch
        {
            AudioSourceMode.Process => $"Активно: {NormalizeExecutableTarget(_audioTarget!)}",
            AudioSourceMode.Capture => "Микрофон / вход активен",
            AudioSourceMode.Loopback => "Loopback (ОС) активен",
            _ => string.Empty,
        };
    }

    private void ApplyForcedInputSourceMode()
    {
        if (_sourceModeParam is null)
            return;

        bool wired = HasIncomingSpectrumWire();
        if (wired)
        {
            int inputIndex = string.Equals(Node.EffectId, ControlNodeCatalog.BeatReactId, StringComparison.Ordinal) ? 4 : 0;
            _sourceModeParam.SetSelectedIndexVisual(inputIndex);
        }

        _sourceModeParam.SetLocked(wired);
    }

    private void InitializeSpectrumRange()
    {
        int band = _bandParam?.SelectedIndex ?? 2;
        (double low, double high) = BandGroupRange(band);
        if (_rangeModeParam?.IsChecked == true && _freqLowParam is not null && _freqHighParam is not null)
        {
            low = _freqLowParam.Value;
            high = _freqHighParam.Value;
            if (low > high)
                (low, high) = (high, low);
        }

        low = Math.Clamp(low, 0d, 1d - SpectrumRangeControl.MinSpan);
        high = Math.Clamp(high, low + SpectrumRangeControl.MinSpan, 1d);
        _spectrumLow = low;
        _spectrumHigh = high;
        _spectrumRangeText = FormatFrequencyRange(low, high);
        _spectrumBands = null;
        _spectrumRangeInitialized = true;
    }

    private static (double Low, double High) BandGroupRange(int band) => band switch
    {
        0 => (0d, 1d),
        1 => (0d, 2d / BandLayout.BandCount),
        2 => (2d / BandLayout.BandCount, 5d / BandLayout.BandCount),
        3 => (5d / BandLayout.BandCount, 9d / BandLayout.BandCount),
        4 => (9d / BandLayout.BandCount, 1d),
        _ => (2d / BandLayout.BandCount, 5d / BandLayout.BandCount),
    };

    private void ApplySpectrumRange(double low, double high)
    {
        if (!double.IsFinite(low) || !double.IsFinite(high))
            return;
        low = Math.Clamp(low, 0d, 1d - SpectrumRangeControl.MinSpan);
        high = Math.Clamp(high, low + SpectrumRangeControl.MinSpan, 1d);
        bool changed = Math.Abs(low - _spectrumLow) >= 1e-5 || Math.Abs(high - _spectrumHigh) >= 1e-5;
        _spectrumLow = low;
        _spectrumHigh = high;
        // Always notify the two-way control binding so a clamped drag snaps the handle back to the valid bound.
        OnPropertyChanged(nameof(SpectrumLow));
        OnPropertyChanged(nameof(SpectrumHigh));
        if (!changed)
            return;

        SpectrumRangeText = FormatFrequencyRange(low, high);

        if (_rangeModeParam is { IsChecked: false } mode)
            mode.IsChecked = true;
        if (_freqLowParam is { } lowParam && Math.Abs(lowParam.Value - low) > 1e-4)
            lowParam.Value = low;
        if (_freqHighParam is { } highParam && Math.Abs(highParam.Value - high) > 1e-4)
            highParam.Value = high;
    }

    private void UpdateSpectrumBands()
    {
        float[] frame = _spectrumFrames[_spectrumFrameIndex];
        _spectrumFrameIndex ^= 1;
        Array.Clear(frame);
        string? key = ResolveInspectedSpectrumStreamKey();
        if (!string.IsNullOrEmpty(key) && _readSpectrumBands is not null)
            _readSpectrumBands(key, frame);
        SpectrumBands = frame;
    }

    private string? ResolveInspectedSpectrumStreamKey()
    {
        if (!_isAudioReactNode || Node is null)
            return null;

        if (_incomingControlEdges is not null)
        {
            for (int i = 0; i < _incomingControlEdges.Count; i++)
            {
                ControlEdge edge = _incomingControlEdges[i];
                if (!edge.Bypass && string.Equals(edge.ToTargetId, "spectrum", StringComparison.Ordinal))
                    return _resolveAudioStreamKey?.Invoke(edge.FromInstanceId);
            }
        }

        return CurrentAudioMode switch
        {
            AudioSourceMode.Loopback => AudioStreamKey.ForLoopback(_audioTarget),
            AudioSourceMode.Capture => AudioStreamKey.ForCapture(_audioTarget),
            AudioSourceMode.Process => AudioStreamKey.ForProcess(_audioTarget),
            AudioSourceMode.Auto => AudioStreamKey.ForLoopback(_audioTarget),
            _ => null,
        };
    }

    private static string FormatFrequencyRange(double low, double high)
    {
        double ratio = BandLayout.HighestFrequency / BandLayout.LowestFrequency;
        double lowHz = BandLayout.LowestFrequency * Math.Pow(ratio, low);
        double highHz = BandLayout.LowestFrequency * Math.Pow(ratio, high);
        return FormatFrequency(lowHz) + " – " + FormatFrequency(highHz);
    }

    private static string FormatFrequency(double hz)
        => hz >= 1000d
            ? (hz / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " кГц"
            : hz.ToString("0", CultureInfo.InvariantCulture) + " Гц";

    private bool HasIncomingSpectrumWire()
    {
        if (_incomingControlEdges is null)
            return false;

        for (int i = 0; i < _incomingControlEdges.Count; i++)
        {
            ControlEdge edge = _incomingControlEdges[i];
            if (!edge.Bypass && string.Equals(edge.ToTargetId, "spectrum", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private string ResolveFromNodeStatus()
    {
        ControlEdge? spectrumWire = null;
        if (_incomingControlEdges is not null)
        {
            for (int i = 0; i < _incomingControlEdges.Count; i++)
            {
                ControlEdge edge = _incomingControlEdges[i];
                if (!edge.Bypass && string.Equals(edge.ToTargetId, "spectrum", StringComparison.Ordinal))
                {
                    spectrumWire = edge;
                    break;
                }
            }
        }

        if (spectrumWire is null)
            return "Вход «Источник / Спектр» не подключён — выход: тишина";

        if (_sources is not null && _sources.TryGetValue(spectrumWire.FromInstanceId, out ControlSourceInfo? src))
        {
            if (src.EffectId.StartsWith("src.file:", StringComparison.OrdinalIgnoreCase))
            {
                string path = src.EffectId["src.file:".Length..];
                string status = _queryAudioStatus?.Invoke(AudioStreamKey.ForVideoFile(path)) ?? string.Empty;
                return !string.IsNullOrEmpty(status)
                    ? status
                    : $"Видеопоток: {Path.GetFileName(path)}";
            }

            if (string.Equals(src.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
                return "Источник: аудиофайл";

            if (string.Equals(src.EffectId, AssetPathKey.VideoLoopEffectId, StringComparison.Ordinal))
                return "Источник: Видео луп";

            if (src.EffectId.StartsWith("src.camera.", StringComparison.OrdinalIgnoreCase))
                return "Камера без аудиопотока — выберите «Микрофон / вход» для звука камеры";
        }

        return "Источник подключён";
    }

    private static string NormalizeExecutableTarget(string raw)
    {
        string trimmed = Path.GetFileName(raw.Trim());
        if (string.IsNullOrWhiteSpace(trimmed))
            return string.Empty;

        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + ".exe";
    }

    private void OnRenderAssetStatusChanged(string key, AssetStatus status)
    {
        if (_disposed || _assetSourceKey is null || !string.Equals(key, _assetSourceKey, StringComparison.Ordinal))
            return;

        _dispatchToUi(() =>
        {
            if (!_disposed)
                ApplyAssetStatus(status);
        });
    }

    private void ApplyAssetStatus(AssetStatus? status)
    {
        if (!HasAssetSelected)
        {
            IsAssetError = false;
            AssetStatusText = "Плейсхолдер";
            return;
        }

        if (status is not { } current)
        {
            IsAssetError = false;
            AssetStatusText = "Ожидание загрузки...";
            return;
        }

        switch (current.State)
        {
            case AssetLoadState.Loading:
                IsAssetError = false;
                AssetStatusText = current.Message;
                break;
            case AssetLoadState.Ready:
                IsAssetError = false;
                AssetStatusText = $"Готово · {current.Message}";
                break;
            case AssetLoadState.Error:
                IsAssetError = true;
                AssetStatusText = $"Ошибка: {current.Message}";
                break;
            default:
                IsAssetError = false;
                AssetStatusText = "Плейсхолдер";
                break;
        }
    }

    private static bool HasTextureAssetParam(NodeViewModel node, IEffect? effect)
    {
        if (node.Kind != NodeKind.Effect || effect is null)
            return false;

        for (int i = 0; i < effect.Params.Count; i++)
        {
            if (effect.Params[i].Type == ParamType.Texture
                && string.Equals(effect.Params[i].Id, AssetPathKey.PathParamId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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
}

/// <summary>Editable view model for one incoming <see cref="ControlEdge"/> modulation cable.</summary>
public sealed class ControlEdgeRouteViewModel : ObservableObject
{
    private const int ScopeCapacity = 90;

    private static readonly IReadOnlyList<string> CurveNames =
    [
        "Линия",
        "Экспонента",
        "Логарифм",
        "Ступень",
        "S-кривая",
    ];

    private static readonly MediaBrush TealBrush = new MediaSolidColorBrush(MediaColor.Parse("#7DE8DC"));
    private static readonly MediaBrush AmberBrush = new MediaSolidColorBrush(MediaColor.Parse("#F0D089"));

    private readonly Action<ControlEdge> _onChanged;
    private readonly Action<ControlEdge> _onDeleted;
    private readonly ControlSourceInfo? _source;
    private readonly float? _targetMin;
    private readonly float? _targetMax;
    private readonly float[] _routed = new float[ScopeCapacity];
    private readonly float[] _raw = new float[ScopeCapacity];
    private IReadOnlyList<float>? _routedSamples;
    private IReadOnlyList<float>? _rawSamples;
    private int _head;
    private int _count;
    private double _currentDelta;
    private ControlEdge _edge;
    private bool _isSelected;
    private bool _isExpanded = true;
    private readonly Func<ControlEdge, ControlEdge>? _normalize;

    public ControlEdgeRouteViewModel(
        ControlEdge edge,
        string sourceLabel,
        Action<ControlEdge> onChanged,
        Action<ControlEdge> onDeleted,
        ControlSourceInfo? source = null,
        float? targetMin = null,
        float? targetMax = null,
        Func<ControlEdge, ControlEdge>? normalize = null)
    {
        _edge = edge ?? throw new ArgumentNullException(nameof(edge));
        SourceLabel = sourceLabel;
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        _onDeleted = onDeleted ?? throw new ArgumentNullException(nameof(onDeleted));
        _source = source;
        _targetMin = targetMin;
        _targetMax = targetMax;
        _normalize = normalize;
        DeleteCommand = new RelayCommand(() => _onDeleted(_edge));
        ToggleExpandCommand = new RelayCommand(() =>
        {
            IsSelected = true;
            Edited?.Invoke();
            IsExpanded = !IsExpanded;
        });
    }

    public string SourceLabel { get; }

    internal ControlEdge Edge => _edge;

    public IReadOnlyList<string> Curves => CurveNames;

    public ICommand DeleteCommand { get; }

    /// <summary>[Command] Selects this route as the slider band target and toggles its accordion body.</summary>
    public ICommand ToggleExpandCommand { get; }

    /// <summary>Compact multiplier badge shown in the collapsed accordion header.</summary>
    public string CompactAmountText => "×" + _edge.Amount.ToString("0.##", CultureInfo.InvariantCulture);

    public string ChevronGlyph => _isExpanded ? "▾" : "▸";

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value))
                return;

            OnPropertyChanged(nameof(ChevronGlyph));
        }
    }

    public double Amount
    {
        get => _edge.Amount;
        set
        {
            float next = Math.Clamp((float)value, -2f, 2f);
            if (MathF.Abs(next - _edge.Amount) < 1e-4f)
                return;
            Update(_edge with { Amount = next });
            OnPropertyChanged(nameof(AmountText));
        }
    }

    public string AmountText => _edge.Amount.ToString("0.00", CultureInfo.InvariantCulture);

    public double Offset
    {
        get => _edge.Offset;
        set
        {
            float next = Math.Clamp((float)value, -1f, 1f);
            if (MathF.Abs(next - _edge.Offset) < 1e-4f)
                return;
            Update(_edge with { Offset = next });
            OnPropertyChanged(nameof(OffsetText));
        }
    }

    public string OffsetText => _edge.Offset.ToString("0.00", CultureInfo.InvariantCulture);

    public double RangeMin
    {
        get => _edge.RangeMin;
        set
        {
            float next = Math.Clamp((float)value, 0f, 1f);
            if (MathF.Abs(next - _edge.RangeMin) < 1e-4f)
                return;
            // The handles never cross: dragging one past the other carries it along.
            Update(_edge with { RangeMin = next, RangeMax = MathF.Max(next, _edge.RangeMax) });
        }
    }

    public double RangeMax
    {
        get => _edge.RangeMax;
        set
        {
            float next = Math.Clamp((float)value, 0f, 1f);
            if (MathF.Abs(next - _edge.RangeMax) < 1e-4f)
                return;
            Update(_edge with { RangeMin = MathF.Min(next, _edge.RangeMin), RangeMax = next });
        }
    }

    public int CurveIndex
    {
        get => Math.Clamp((int)_edge.Curve, 0, CurveNames.Count - 1);
        set
        {
            ModCurve next = (ModCurve)Math.Clamp(value, 0, CurveNames.Count - 1);
            if (next == _edge.Curve)
                return;
            Update(_edge with { Curve = next });
        }
    }

    public bool Bipolar
    {
        get => _edge.Bipolar;
        set
        {
            if (value == _edge.Bipolar)
                return;
            Update(_edge with { Bipolar = value });
        }
    }

    public bool Bypass
    {
        get => _edge.Bypass;
        set
        {
            if (value == _edge.Bypass)
                return;
            Update(_edge with { Bypass = value });
        }
    }

    public bool Invert
    {
        get => _edge.Invert;
        set
        {
            if (value == _edge.Invert)
                return;
            Update(_edge with { Invert = value });
        }
    }

    public string RangeMinText => _edge.RangeMin.ToString("0.00", CultureInfo.InvariantCulture);

    public string RangeMaxText => _edge.RangeMax.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>[Query] True for an audio-domain source; the accent follows the domain, not the route.</summary>
    public bool IsAudio => _source is { } source
        && (source.EffectId.StartsWith("src.", StringComparison.Ordinal)
            || source.EffectId.StartsWith("ctrl.audio", StringComparison.Ordinal));

    /// <summary>[Query] Domain accent for the scope trace and the source dot.</summary>
    public MediaColor Accent => IsAudio ? MediaColor.Parse("#E2B74F") : MediaColor.Parse("#4FD1C5");

    /// <summary>[Query] Brush twin of <see cref="Accent"/> for XAML fills.</summary>
    public MediaBrush AccentBrush => IsAudio ? AmberBrush : TealBrush;

    /// <summary>[Query] True when the route targets a declared parameter (a cable into a control input has no span).</summary>
    public bool HasTargetSpan => _targetMin.HasValue && _targetMax.HasValue;

    /// <summary>[Query] Current parameter offset of this route, in the target's units.</summary>
    public double CurrentDelta => _currentDelta;

    /// <summary>[Query] Routed signal history (0..1) for the mini scope, newest at the right edge.</summary>
    public IReadOnlyList<float>? RoutedSamples
    {
        get => _routedSamples;
        private set => SetProperty(ref _routedSamples, value);
    }

    /// <summary>[Query] Raw source history (0..1) drawn as the faded ghost.</summary>
    public IReadOnlyList<float>? RawSamples
    {
        get => _rawSamples;
        private set => SetProperty(ref _rawSamples, value);
    }

    /// <summary>[Query] Source frequency for the header, or empty when the source is not periodic.</summary>
    public string FrequencyText
    {
        get
        {
            if (_source is null)
                return string.Empty;

            if (string.Equals(_source.EffectId, ControlNodeCatalog.SineId, StringComparison.Ordinal))
                return ModulationMath.ReadParam(_source, "rateHz", 0.5f).ToString("0.00", CultureInfo.InvariantCulture) + " Гц";
            if (string.Equals(_source.EffectId, ControlNodeCatalog.RandomId, StringComparison.Ordinal))
                return ModulationMath.ReadParam(_source, "rateHz", 1f).ToString("0.00", CultureInfo.InvariantCulture) + " Гц";

            return string.Empty;
        }
    }

    /// <summary>
    /// [Query] Window bounds printed beside the two sliders. An inverted or zero-width pair is the engine's
    /// "no window" pass-through, so it is named instead of printed as "0.58–0.00".
    /// </summary>
    public string WindowText => _edge.RangeMax > _edge.RangeMin
        ? _edge.RangeMin.ToString("0.00", CultureInfo.InvariantCulture)
            + "–" + _edge.RangeMax.ToString("0.00", CultureInfo.InvariantCulture)
        : "весь сигнал";

    /// <summary>[Query] Reachable offset range in target units; null when there is no declaration.</summary>
    internal (float Min, float Max)? DeltaRange
        => HasTargetSpan ? ModulationMath.DeltaRange(_edge, _targetMin!.Value, _targetMax!.Value) : null;

    /// <summary>[Query] This route's own reachable band, independent of other routes on the parameter.</summary>
    internal (double Lo, double Hi)? OwnBand(double baseValue, double min, double max)
        => DeltaRange is { } delta
            ? (Math.Clamp(baseValue + delta.Min, min, max), Math.Clamp(baseValue + delta.Max, min, max))
            : null;

    /// <summary>[Command] UI tick: sample the source and append to the scope history.</summary>
    internal void Tick(double timeSeconds, double bpm, IReadOnlyDictionary<string, float>? portLevels)
    {
        if (_edge.Bypass || _source is null)
        {
            _currentDelta = 0;
            ClearScope();
            return;
        }

        double sourceValue;
        double raw01;
        if (!ModulationMath.TryPeriodicValue(_source, timeSeconds, bpm, out sourceValue, out raw01))
        {
            string key = _edge.FromInstanceId + "/" + _edge.FromPortId;
            if (portLevels is null || !portLevels.TryGetValue(key, out float level))
            {
                _currentDelta = 0;
                ClearScope();
                return;
            }

            sourceValue = level;
            raw01 = Math.Clamp(level, 0f, 1f);
        }

        float windowed = ModMap.Window((float)sourceValue, _edge.RangeMin, _edge.RangeMax);
        double signed = ModMap.Signed(ModMap.Apply(_edge.Curve, windowed), _edge.Bipolar);
        Append(_edge.Bipolar ? (signed + 1.0) * 0.5 : signed, raw01);

        _currentDelta = HasTargetSpan
            ? ModulationMath.Delta(_edge, (float)sourceValue, _targetMin!.Value, _targetMax!.Value)
            : 0;
    }

    private void Append(double routed, double raw)
    {
        _routed[_head] = (float)Math.Clamp(routed, 0, 1);
        _raw[_head] = (float)Math.Clamp(raw, 0, 1);
        _head = _head + 1 == ScopeCapacity ? 0 : _head + 1;
        if (_count < ScopeCapacity)
            _count++;

        float[] routedSamples = new float[_count];
        float[] rawSamples = new float[_count];
        int start = _head - _count;
        if (start < 0)
            start += ScopeCapacity;
        for (int i = 0; i < _count; i++)
        {
            int index = start + i;
            if (index >= ScopeCapacity)
                index -= ScopeCapacity;
            routedSamples[i] = _routed[index];
            rawSamples[i] = _raw[index];
        }

        RoutedSamples = routedSamples;
        RawSamples = rawSamples;
    }

    private void ClearScope()
    {
        _head = 0;
        _count = 0;
        RoutedSamples = null;
        RawSamples = null;
    }

    /// <summary>Fires whenever this route becomes the edit target, even if it was already selected.</summary>
    internal event Action? Edited;

    /// <summary>[Query] Route currently edited by a band-edge drag; any slider edit selects its route.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value) && value)
                Edited?.Invoke();
        }
    }

    internal void SetSelectedSilently(bool selected) => SetProperty(ref _isSelected, selected, nameof(IsSelected));

    /// <summary>[Command] Replaces this route's depth/offset with the inverse of a desired output band.</summary>
    internal void SetBandBounds(double lo, double hi, double baseValue, double min, double max)
    {
        (float amount, float offset) = ModulationMath.InvertBand(baseValue, min, max, lo, hi,
            _edge.Bipolar, _edge.Amount < 0f);
        Update(_edge with { Amount = amount, Offset = offset });
    }

    private void Update(ControlEdge updated)
    {
        ControlEdge normalized = _normalize?.Invoke(updated) ?? updated;
        _edge = normalized;
        IsSelected = true;
        Edited?.Invoke(); // re-selecting an already selected route must still become the active target
        OnPropertyChanged(string.Empty);
        _onChanged(normalized);
    }
}

/// <summary>
/// One declared parameter as a control: slider for Float, ComboBox for Enum, CheckBox for Toggle and labelled numeric
/// fields for Vec2/Vec3/Color, plus incoming <see cref="ControlEdge"/> lanes.
/// </summary>
public sealed class ParamViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private readonly int _nodeSlot;
    private readonly int _slot;
    private readonly string _paramId;
    private readonly float _min;
    private readonly float _max;
    private readonly ParamValue _defaultValue;
    private readonly GradientValue _defaultGradient;
    private readonly ControlTarget? _learnTarget;
    private readonly Action<ControlTarget>? _beginLearn;
    private readonly Action? _cancelLearn;
    private readonly Func<ControlTarget, bool>? _unbind;
    private readonly Action<string, ParamValue>? _onParamChanged;
    private readonly Action<string, GradientValue>? _onGradientChanged;
    private ParamValue _currentValue;
    private GradientValue _gradient;
    private double _value;
    private int _selectedIndex;
    private bool _isChecked;
    private bool _locked;
    private bool _isLearning;
    private bool _hasBinding;
    private string _learnText = "MIDI";
    private readonly Action<bool>? _onTogglePin;
    private bool _isPinned;
    private double _bandLo = double.NaN;
    private double _bandHi = double.NaN;
    private double _liveValue = double.NaN;
    private bool _hasClip;
    private ControlEdgeRouteViewModel? _selectedRoute;

    private ParamViewModel(int nodeSlot, int slot, EffectParam declaration, ParamValue current,
        Action<FrameCommand> send,
        ControlTarget? learnTarget, Action<ControlTarget>? beginLearn, Action? cancelLearn, Func<ControlTarget, bool>? unbind,
        Action<string, ParamValue>? onParamChanged, string[]? customEnumLabels,
        IReadOnlyList<ControlEdge>? incomingControlEdges, Func<string, string>? resolveNodeTitle,
        Action<ControlEdge>? onControlEdgeChanged, Action<ControlEdge>? onControlEdgeDeleted,
        IReadOnlyDictionary<string, ControlSourceInfo>? sources = null,
        bool canPin = false, bool isPinned = false, Action<bool>? onTogglePin = null,
        GradientValue? currentGradient = null, Action<string, GradientValue>? onGradientChanged = null)
    {
        _send = send;
        _nodeSlot = nodeSlot;
        _slot = slot;
        _paramId = declaration.Id;
        _currentValue = current;
        _defaultValue = ParamLayout.ToParamValue(declaration.Default);
        _defaultGradient = declaration.Default as GradientValue ?? GradientPresets.Thermal;
        _gradient = currentGradient ?? _defaultGradient;
        _onGradientChanged = onGradientChanged;
        _learnTarget = learnTarget;
        _beginLearn = beginLearn;
        _cancelLearn = cancelLearn;
        _unbind = unbind;
        _onParamChanged = onParamChanged;
        _onTogglePin = onTogglePin;
        _isPinned = isPinned;
        CanPin = canPin && onTogglePin is not null;
        TogglePinCommand = new RelayCommand(() => IsPinned = !IsPinned);
        ResetToDefaultCommand = new RelayCommand(ResetToDefault);
        HasLearn = learnTarget is not null && beginLearn is not null;
        LearnCommand = new RelayCommand(ToggleLearn);
        UnbindCommand = new RelayCommand(Unbind);

        Title = declaration.Title;
        Description = declaration.Description ?? string.Empty;
        Type = declaration.Type;
        _min = MathF.Min(declaration.Min, declaration.Max);
        _max = MathF.Max(declaration.Min, declaration.Max);
        Min = _min;
        Max = _max;
        Step = declaration.Step;
        _value = Math.Clamp(current.X, _min, _max);
        _selectedIndex = Math.Clamp((int)MathF.Round(current.X - _min), 0, Math.Max(0, EnumCount(declaration) - 1));
        _isChecked = current.X >= 0.5f;
        Options = declaration.Type == ParamType.Enum
            ? (customEnumLabels is { Length: > 0 } ? customEnumLabels : EnumOptions(declaration))
            : Array.Empty<string>();

        IncomingRoutes = BuildRoutes(declaration.Id, 0, incomingControlEdges, resolveNodeTitle,
            onControlEdgeChanged, onControlEdgeDeleted, sources, _min, _max, NormalizeRoute);
        for (int i = 0; i < IncomingRoutes.Count; i++)
        {
            ControlEdgeRouteViewModel route = IncomingRoutes[i];
            route.Edited += () => SelectRoute(route);
        }
        if (IncomingRoutes.Count > 0)
        {
            ControlEdgeRouteViewModel initial = IncomingRoutes[0];
            for (int i = 0; i < IncomingRoutes.Count; i++)
            {
                if (!IncomingRoutes[i].Bypass)
                {
                    initial = IncomingRoutes[i];
                    break;
                }
            }

            if (IncomingRoutes.Count > 1)
            {
                for (int i = 0; i < IncomingRoutes.Count; i++)
                    IncomingRoutes[i].IsExpanded = ReferenceEquals(IncomingRoutes[i], initial);
            }
            SelectRoute(initial);
        }
        BandEdgeChangedCommand = new RelayCommand<ParamSlider.BandEdgeChange>(ApplyBandEdge);
        Components = CreateComponents(nodeSlot, slot, declaration, current, send, UpdateComponent,
            incomingControlEdges, resolveNodeTitle, onControlEdgeChanged, onControlEdgeDeleted);
    }

    public string Id => _paramId;

    public string Title { get; }

    /// <summary>One-line explanation of this parameter; empty when the declaration ships no text.</summary>
    public string Description { get; }

    public bool HasDescription => Description.Length > 0;

    /// <summary>[Query] Row tooltip: what the parameter changes, plus the double-click reset hint.</summary>
    public string ToolTip => HasDescription
        ? $"{Description}\n\nДвойной клик ЛКМ — сбросить по умолчанию"
        : "Двойной клик ЛКМ — сбросить по умолчанию";

    /// <summary>[Query] Slider tooltip: the explanation plus the band-edge hint.</summary>
    public string SliderToolTip
    {
        get
        {
            const string Hint = "Двойной клик ЛКМ — сбросить по умолчанию.\n"
                + "Тяните края зелёной полосы, чтобы задать нижнюю и верхнюю границу значения; «Сила» и «Сдвиг» маршрута пересчитаются.";
            return HasDescription ? $"{Description}\n\n{Hint}" : Hint;
        }
    }

    public ParamType Type { get; }

    public double Min { get; }

    public double Max { get; }

    public double Step { get; }

    public bool ShowSlider => Type == ParamType.Float;

    public bool ShowEnum => Type == ParamType.Enum;

    public bool ShowToggle => Type == ParamType.Toggle;

    public bool ShowColor => Type == ParamType.Color && Components.Count == 4;

    public bool ShowGradient => Type == ParamType.Gradient;

    public bool ShowVector => Components.Count > 0 && Type != ParamType.Color;

    public GradientValue Gradient
    {
        get => _gradient;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!SetProperty(ref _gradient, value))
                return;
            _onGradientChanged?.Invoke(_paramId, value);
        }
    }

    public bool CanPin { get; }

    public ICommand TogglePinCommand { get; }

    /// <summary>[Command] Restores this parameter to its declared default value.</summary>
    public ICommand ResetToDefaultCommand { get; }

    /// <summary>[Command] Restores this parameter (scalar, enum, toggle, color, gradient, or vector) to its declared default.</summary>
    public void ResetToDefault()
    {
        switch (Type)
        {
            case ParamType.Float:
                Value = _defaultValue.X;
                break;
            case ParamType.Enum:
                SelectedIndex = Math.Clamp((int)MathF.Round(_defaultValue.X - _min), 0, Math.Max(0, Options.Count - 1));
                break;
            case ParamType.Toggle:
                IsChecked = _defaultValue.X >= 0.5f;
                break;
            case ParamType.Gradient:
                Gradient = _defaultGradient;
                break;
            case ParamType.Color:
                SetColorComponent(0, _defaultValue.X, nameof(ColorR));
                SetColorComponent(1, _defaultValue.Y, nameof(ColorG));
                SetColorComponent(2, _defaultValue.Z, nameof(ColorB));
                SetColorComponent(3, _defaultValue.W, nameof(ColorA));
                break;
            case ParamType.Vec2:
            case ParamType.Vec3:
                float[] defaults = [_defaultValue.X, _defaultValue.Y, _defaultValue.Z, _defaultValue.W];
                for (int i = 0; i < Components.Count && i < defaults.Length; i++)
                    Components[i].SetScalar(defaults[i]);
                break;
        }
    }

    /// <summary>
    /// [Command] Parses keyboard input (supports '.' or ',' decimals) and clamps it to [Min, Max];
    /// returns true when a finite number was parsed and applied.
    /// </summary>
    public bool TrySetValueFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string normalized = text.Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed))
        {
            return false;
        }

        Value = parsed;
        return true;
    }

    /// <summary>[Query] Formats the current scalar value for inline editing, preserving decimals finer than display Step.</summary>
    public string FormatEditableValue()
    {
        string display = ValueText;
        if (double.TryParse(display, NumberStyles.Float, CultureInfo.InvariantCulture, out double displayed)
            && Math.Abs(displayed - _value) <= 1e-5)
        {
            return display;
        }

        return _value.ToString("0.#####", CultureInfo.InvariantCulture);
    }

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (!CanPin || !SetProperty(ref _isPinned, value))
                return;
            _onTogglePin?.Invoke(value);
        }
    }

    public float ColorR
    {
        get => Math.Clamp(_currentValue.X, 0f, 1f);
        set => SetColorComponent(0, value, nameof(ColorR));
    }

    public float ColorG
    {
        get => Math.Clamp(_currentValue.Y, 0f, 1f);
        set => SetColorComponent(1, value, nameof(ColorG));
    }

    public float ColorB
    {
        get => Math.Clamp(_currentValue.Z, 0f, 1f);
        set => SetColorComponent(2, value, nameof(ColorB));
    }

    public float ColorA
    {
        get => Math.Clamp(_currentValue.W, 0f, 1f);
        set => SetColorComponent(3, value, nameof(ColorA));
    }

    public IReadOnlyList<string> Options { get; }

    public IReadOnlyList<ParamComponentViewModel> Components { get; }

    public ObservableCollection<ControlEdgeRouteViewModel> IncomingRoutes { get; }

    public bool HasIncomingRoutes => IncomingRoutes.Count > 0;

    /// <summary>[Query] True when at least one incoming cable can move this value.</summary>
    public bool HasModulation => IncomingRoutes.Count > 0;

    /// <summary>[Command] Applies a dragged band edge to the selected incoming route.</summary>
    public ICommand BandEdgeChangedCommand { get; }

    /// <summary>[Query] Lower reachable value of the active routes, in declaration units (NaN when none).</summary>
    public double BandLo
    {
        get => _bandLo;
        private set
        {
            if (SetProperty(ref _bandLo, value))
                OnPropertyChanged(nameof(ReachText));
        }
    }

    /// <summary>[Query] Upper reachable value of the active routes (NaN when none).</summary>
    public double BandHi
    {
        get => _bandHi;
        private set
        {
            if (SetProperty(ref _bandHi, value))
                OnPropertyChanged(nameof(ReachText));
        }
    }

    /// <summary>[Query] Current modulated value (NaN when no route is live).</summary>
    public double LiveValue
    {
        get => _liveValue;
        private set => SetProperty(ref _liveValue, value);
    }

    /// <summary>[Query] True when a route asks for more than the declaration allows.</summary>
    public bool HasClip
    {
        get => _hasClip;
        private set
        {
            if (SetProperty(ref _hasClip, value))
                OnPropertyChanged(nameof(ReachText));
        }
    }

    /// <summary>[Query] "lo – hi" readout under the slider; empty when no band applies.</summary>
    public string ReachText
    {
        get
        {
            if (!double.IsFinite(_bandLo) || !double.IsFinite(_bandHi))
                return string.Empty;

            string text = ParamFormat.Scalar(_bandLo, Step) + " – " + ParamFormat.Scalar(_bandHi, Step);
            if (IncomingRoutes.Count > 1)
                text = $"{IncomingRoutes.Count} мод. · {text}";
            if (_hasClip)
                text += " · CLIP";
            return text;
        }
    }

    private void SelectRoute(ControlEdgeRouteViewModel active)
    {
        _selectedRoute = active;
        for (int i = 0; i < IncomingRoutes.Count; i++)
            IncomingRoutes[i].SetSelectedSilently(ReferenceEquals(IncomingRoutes[i], active));
    }

    private ControlEdge NormalizeRoute(ControlEdge edge)
    {
        if (_max <= _min)
            return edge;

        (float deltaMin, float deltaMax) = ModulationMath.DeltaRange(edge, _min, _max);
        double rawLo = _value + deltaMin;
        double rawHi = _value + deltaMax;
        double lo = Math.Clamp(rawLo, _min, _max);
        double hi = Math.Clamp(rawHi, _min, _max);
        if (Math.Abs(rawLo - lo) < 1e-5 && Math.Abs(rawHi - hi) < 1e-5)
            return edge; // already inside the declaration; keep strength and shift untouched

        (float amount, float offset) = ModulationMath.InvertBand(_value, _min, _max, lo, hi,
            edge.Bipolar, edge.Amount < 0f);
        return edge with { Amount = amount, Offset = offset };
    }

    private void ApplyBandEdge(ParamSlider.BandEdgeChange change)
    {
        if (IncomingRoutes.Count == 0)
            return;
        if (_selectedRoute is not null && !IncomingRoutes.Contains(_selectedRoute))
            _selectedRoute = null;

        ControlEdgeRouteViewModel? route = _selectedRoute is { Bypass: false } ? _selectedRoute : null;
        if (route is null)
        {
            for (int i = 0; i < IncomingRoutes.Count; i++)
            {
                if (!IncomingRoutes[i].Bypass)
                {
                    route = IncomingRoutes[i];
                    break;
                }
            }
        }
        route ??= IncomingRoutes[0];

        (double lowBound, double highBound) = route.OwnBand(_value, _min, _max)
            ?? (double.IsFinite(_bandLo) ? _bandLo : _value, double.IsFinite(_bandHi) ? _bandHi : _value);
        double lo = change.IsLow ? change.Value : lowBound;
        double hi = change.IsLow ? highBound : change.Value;
        route.SetBandBounds(lo, hi, _value, _min, _max);
    }

    /// <summary>[Command] UI tick: refresh every route and recompute the band, marker and clip flag.</summary>
    internal void Tick(double timeSeconds, double bpm, IReadOnlyDictionary<string, float>? portLevels)
    {
        if (IncomingRoutes.Count == 0)
        {
            BandLo = double.NaN;
            BandHi = double.NaN;
            LiveValue = double.NaN;
            HasClip = false;
            return;
        }

        List<(float Min, float Max)> ranges = new(IncomingRoutes.Count);
        double live = _value;
        bool clip = false;
        for (int i = 0; i < IncomingRoutes.Count; i++)
        {
            ControlEdgeRouteViewModel route = IncomingRoutes[i];
            route.Tick(timeSeconds, bpm, portLevels);
            if (route.Bypass || route.DeltaRange is not { } range)
                continue;

            ranges.Add(range);
            live += route.CurrentDelta;
            if (_value + range.Max > _max || _value + range.Min < _min)
                clip = true;
        }

        (double lo, double hi) = ModulationMath.Band(_value, _min, _max, ranges);
        BandLo = lo;
        BandHi = hi;
        HasClip = clip;
        LiveValue = ranges.Count > 0 ? Math.Clamp(live, _min, _max) : double.NaN;
    }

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

    /// <summary>[Query] False when an external override (for example a wired spectrum cable) locks this control.</summary>
    public bool CanEdit => !_locked;

    /// <summary>[Command] Updates the visible enum index without emitting a graph command (external override display).</summary>
    internal void SetSelectedIndexVisual(int index)
    {
        int clamped = Math.Clamp(index, 0, Math.Max(0, Options.Count - 1));
        if (_selectedIndex == clamped)
            return;
        _selectedIndex = clamped;
        OnPropertyChanged(nameof(SelectedIndex));
    }

    internal void SetLocked(bool locked)
    {
        if (_locked == locked)
            return;
        _locked = locked;
        OnPropertyChanged(nameof(CanEdit));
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
        float applied = Type == ParamType.Color ? Math.Clamp(value, 0f, 1f) : value;
        _currentValue = component switch
        {
            0 => new ParamValue(applied, _currentValue.Y, _currentValue.Z, _currentValue.W),
            1 => new ParamValue(_currentValue.X, applied, _currentValue.Z, _currentValue.W),
            2 => new ParamValue(_currentValue.X, _currentValue.Y, applied, _currentValue.W),
            _ => new ParamValue(_currentValue.X, _currentValue.Y, _currentValue.Z, applied),
        };
        _onParamChanged?.Invoke(_paramId, _currentValue);
        if (Type == ParamType.Color)
        {
            OnPropertyChanged(component switch
            {
                0 => nameof(ColorR),
                1 => nameof(ColorG),
                2 => nameof(ColorB),
                _ => nameof(ColorA),
            });
        }
    }

    private void SetColorComponent(int component, float value, string propertyName)
    {
        if (Type != ParamType.Color || Components.Count != 4 || !float.IsFinite(value))
            return;

        float clamped = Math.Clamp(value, 0f, 1f);
        float existing = component switch
        {
            0 => _currentValue.X,
            1 => _currentValue.Y,
            2 => _currentValue.Z,
            _ => _currentValue.W,
        };
        if (MathF.Abs(existing - clamped) < 1e-5f)
            return;

        _currentValue = component switch
        {
            0 => new ParamValue(clamped, _currentValue.Y, _currentValue.Z, _currentValue.W),
            1 => new ParamValue(_currentValue.X, clamped, _currentValue.Z, _currentValue.W),
            2 => new ParamValue(_currentValue.X, _currentValue.Y, clamped, _currentValue.W),
            _ => new ParamValue(_currentValue.X, _currentValue.Y, _currentValue.Z, clamped),
        };
        Components[component].SyncFromExternal(clamped);
        _onParamChanged?.Invoke(_paramId, _currentValue);
        _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot + component, clamped, float.NaN));
        OnPropertyChanged(propertyName);
    }

    public static ParamViewModel Create(int nodeSlot, int slot, EffectParam declaration,
        IReadOnlyDictionary<string, ParamValue> overrides, Action<FrameCommand> send,
        ControlTarget? learnTarget = null, Action<ControlTarget>? beginLearn = null,
        Action? cancelLearn = null, Func<ControlTarget, bool>? unbind = null,
        Action<string, ParamValue>? onParamChanged = null,
        string[]? customEnumLabels = null,
        IReadOnlyList<ControlEdge>? incomingControlEdges = null,
        Func<string, string>? resolveNodeTitle = null,
        Action<ControlEdge>? onControlEdgeChanged = null,
        Action<ControlEdge>? onControlEdgeDeleted = null,
        IReadOnlyDictionary<string, ControlSourceInfo>? sources = null,
        bool canPin = false,
        bool isPinned = false,
        Action<bool>? onTogglePin = null,
        GradientValue? currentGradient = null,
        Action<string, GradientValue>? onGradientChanged = null)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(send);

        ParamValue current = overrides is not null && overrides.TryGetValue(declaration.Id, out ParamValue stored)
            ? stored
            : ParamLayout.ToParamValue(declaration.Default);
        return new ParamViewModel(nodeSlot, slot, declaration, current, send,
            learnTarget, beginLearn, cancelLearn, unbind, onParamChanged, customEnumLabels,
            incomingControlEdges, resolveNodeTitle, onControlEdgeChanged, onControlEdgeDeleted, sources,
            canPin, isPinned, onTogglePin, currentGradient, onGradientChanged);
    }

    public static IReadOnlyList<string> EnumOptions(EffectParam declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        if (declaration.EnumLabels is { Count: > 0 } labels)
            return labels;

        int count = EnumCount(declaration);
        if (string.Equals(declaration.Id, "fit", StringComparison.Ordinal) && count == 3)
            return ["Cover", "Contain", "Stretch"];
        if (string.Equals(declaration.Id, "bayerLevel", StringComparison.Ordinal) && count == 3)
            return ["2x2", "4x4", "8x8"];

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

    private static ObservableCollection<ControlEdgeRouteViewModel> BuildRoutes(
        string paramId, int component, IReadOnlyList<ControlEdge>? edges,
        Func<string, string>? resolveTitle, Action<ControlEdge>? onChanged, Action<ControlEdge>? onDeleted,
        IReadOnlyDictionary<string, ControlSourceInfo>? sources = null,
        float? declaredMin = null, float? declaredMax = null,
        Func<ControlEdge, ControlEdge>? normalize = null)
    {
        ObservableCollection<ControlEdgeRouteViewModel> list = new();
        if (edges is null || onChanged is null || onDeleted is null)
            return list;

        for (int i = 0; i < edges.Count; i++)
        {
            ControlEdge edge = edges[i];
            if (!string.Equals(edge.ToTargetId, paramId, StringComparison.Ordinal) || edge.TargetComponent != component)
                continue;

            string src = resolveTitle?.Invoke(edge.FromInstanceId) ?? edge.FromInstanceId;
            string label = $"{src} · {edge.FromPortId}";
            ControlSourceInfo? source = null;
            sources?.TryGetValue(edge.FromInstanceId, out source);
            ControlEdgeRouteViewModel? vm = null;
            vm = new ControlEdgeRouteViewModel(edge, label, onChanged, deleted =>
            {
                if (vm is not null)
                    list.Remove(vm);
                onDeleted(deleted);
            }, source, declaredMin, declaredMax, normalize);
            list.Add(vm);
        }

        return list;
    }

    private static IReadOnlyList<ParamComponentViewModel> CreateComponents(int nodeSlot, int slot,
        EffectParam declaration, ParamValue current, Action<FrameCommand> send, Action<int, float> onComponentChanged,
        IReadOnlyList<ControlEdge>? incomingControlEdges, Func<string, string>? resolveNodeTitle,
        Action<ControlEdge>? onControlEdgeChanged, Action<ControlEdge>? onControlEdgeDeleted)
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
            ObservableCollection<ControlEdgeRouteViewModel> routes = BuildRoutes(
                declaration.Id, i, incomingControlEdges, resolveNodeTitle, onControlEdgeChanged, onControlEdgeDeleted);
            components[i] = new ParamComponentViewModel(labels[i], nodeSlot, slot + i, values[i], declaration.Step, send,
                val => onComponentChanged(componentIndex, val), routes);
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
    private readonly double _step;
    private readonly Action<float>? _onChanged;
    private string _text;

    public ParamComponentViewModel(string label, int nodeSlot, int slot, float value, double step,
        Action<FrameCommand> send, Action<float>? onChanged = null,
        ObservableCollection<ControlEdgeRouteViewModel>? incomingRoutes = null)
    {
        Label = label;
        _nodeSlot = nodeSlot;
        _slot = slot;
        _step = step;
        _send = send;
        _onChanged = onChanged;
        IncomingRoutes = incomingRoutes ?? new ObservableCollection<ControlEdgeRouteViewModel>();
        _text = ParamFormat.Scalar(value, step);
    }

    /// <summary>[Command] Updates displayed scalar text from the visual color picker without re-sending.</summary>
    internal void SyncFromExternal(float value)
    {
        string formatted = FormatPreservingPrecision(value, _step);
        SetProperty(ref _text, formatted, nameof(Text));
    }

    /// <summary>[Command] Sets a scalar value from code (e.g. default reset) and emits the frame command.</summary>
    internal void SetScalar(float value)
    {
        if (!float.IsFinite(value))
            return;

        string formatted = FormatPreservingPrecision(value, _step);
        SetProperty(ref _text, formatted, nameof(Text));
        _onChanged?.Invoke(value);
        _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, value, float.NaN));
    }

    private static string FormatPreservingPrecision(float value, double step)
    {
        string formatted = ParamFormat.Scalar(value, step);
        if (double.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out double rounded)
            && Math.Abs(rounded - value) <= 1e-5)
        {
            return formatted;
        }

        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    public string Label { get; }

    public ObservableCollection<ControlEdgeRouteViewModel> IncomingRoutes { get; }

    public bool HasIncomingRoutes => IncomingRoutes.Count > 0;

    public string Text
    {
        get => _text;
        set
        {
            if (!SetProperty(ref _text, value ?? string.Empty))
                return;

            string normalized = _text.Trim().Replace(',', '.');
            if (float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                && float.IsFinite(parsed))
            {
                _onChanged?.Invoke(parsed);
                _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, _slot, parsed, float.NaN));
            }
        }
    }
}
