using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>Named video input pin rendered along the top edge of a multi-input effect card.</summary>
public sealed class VideoInputPin
{
    public const double HitRadius = 10d;
    public const double LabelHalfWidth = 18d;

    public VideoInputPin(int portIndex, string title, PortFallbackKind fallback, double centerX)
    {
        PortIndex = portIndex;
        PortTag = portIndex.ToString(CultureInfo.InvariantCulture);
        Title = title;
        ToolTip = fallback == PortFallbackKind.Transparent
            ? title
            : $"{title} (по умолч.: {fallback})";
        CenterX = centerX;
        CanvasLeft = centerX - HitRadius;
        LabelLeft = centerX - LabelHalfWidth;
    }

    public int PortIndex { get; }

    public string PortTag { get; }

    public string Title { get; }

    public string ToolTip { get; }

    public double CenterX { get; }

    public double CanvasLeft { get; }

    public double LabelLeft { get; }
}

/// <summary>Visual pin descriptor rendered on the left or right edge of a node card.</summary>
public sealed class ControlPortPin
{
    public const double HitRadius = 11d;

    public ControlPortPin(string portId, string title, PortKind kind, double centerY, double centerX = 0d,
        bool isExposedParam = false, bool showLabel = false)
    {
        PortId = portId;
        Title = title;
        Kind = kind;
        CenterY = centerY;
        CanvasLeft = centerX - HitRadius;
        CanvasTop = centerY - HitRadius;
        IsExposedParam = isExposedParam;
        ShowLabel = showLabel;
        ToolTip = isExposedParam ? $"Параметр: {title}" : $"{title} ({kind})";
    }

    public string PortId { get; }

    public string Title { get; }

    public PortKind Kind { get; }

    public double CenterY { get; }

    public double CanvasLeft { get; }

    public double CanvasTop { get; }

    public string ToolTip { get; }

    public bool IsExposedParam { get; }

    public bool IsSpectrum => Kind == PortKind.Spectrum;

    /// <summary>[Query] True when the pin paints its title next to the socket (the Output audio input).</summary>
    public bool ShowLabel { get; }
}

/// <summary>Descriptor for one parameter pin displayed on a video node card.</summary>
public readonly record struct ExposedParamPinSpec(string ParamId, string Label);

/// <summary>
/// One card on the DAG canvas. Video nodes flow top-to-bottom; control nodes flow left-to-right with side
/// signal pins and a live output level bar.
/// </summary>
public sealed class NodeViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private readonly Action<string, bool>? _onBypassChanged;
    private readonly Action<string, bool>? _onViewportMuteChanged;
    private readonly IReadOnlyList<EffectInputPort> _videoInputPorts;
    private bool _enabled;
    private bool _isSelected;
    private bool _isViewportMuted;
    private bool _isOutputAudioActive;
    private float _outputAudioDb = -48f;
    private double _x;
    private double _y;
    private double _liveSignal;
    private double _rawLiveSignal;
    private bool _hasLiveSignal;
    private int _incomingControlCount;
    private bool _isHovered;
    private WriteableBitmap? _preview;
    private byte[]? _previewScratch;
    private long _previewVersion;

    /// <param name="slot">Index of the node in the scene graph the engine holds; the command address.</param>
    /// <param name="hasParams">True when the catalog declares editable params for this node kind.</param>
    /// <param name="description">One-line explanation shown by the card tooltip and the inspector header.</param>
    public NodeViewModel(int slot, SceneNode node, string title, bool hasParams, Action<FrameCommand> send,
        Action<NodeViewModel> openParams, Action<string, bool>? onBypassChanged = null,
        Action<string, bool>? onViewportMuteChanged = null, PortKind? rerouteDomain = null,
        IReadOnlyList<ExposedParamPinSpec>? exposedParams = null,
        IReadOnlyList<EffectInputPort>? videoInputPorts = null,
        string description = "")
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(openParams);

        Slot = slot;
        InstanceId = node.InstanceId;
        EffectId = node.EffectId;
        Kind = node.Kind;
        RerouteDomain = rerouteDomain;
        Params = node.Params;
        Assets = node.Assets;
        Gradients = node.Gradients;
        Custom = node.Custom;
        Title = title;
        Description = description ?? string.Empty;
        HasParams = hasParams;
        _videoInputPorts = videoInputPorts ?? Array.Empty<EffectInputPort>();
        _enabled = node.Enabled;
        _isViewportMuted = AudioStreamKey.IsViewportMuted(node);
        _send = send;
        _onBypassChanged = onBypassChanged;
        _onViewportMuteChanged = onViewportMuteChanged;
        EditParamsCommand = new RelayCommand(() => openParams(this));
        ToggleViewportMuteCommand = new RelayCommand(() => IsViewportMuted = !IsViewportMuted);

        IReadOnlyList<ExposedParamPinSpec> exposedList = exposedParams ?? Array.Empty<ExposedParamPinSpec>();
        bool hasMultiEffectPins = Kind == NodeKind.Effect && _videoInputPorts.Count >= 2;
        if (Kind == NodeKind.Reroute)
        {
            Width = NodeCanvasViewModel.RerouteSize;
            Height = NodeCanvasViewModel.RerouteSize;
        }
        else
        {
            Height = ComputeHeight(node, exposedList.Count, hasMultiEffectPins);
        }

        VideoInputPins = hasMultiEffectPins ? BuildVideoInputPins(_videoInputPorts, Width) : Array.Empty<VideoInputPin>();
        (ControlInputs, ControlOutputs) = BuildControlPins(node, Width, Height, rerouteDomain, exposedList, hasMultiEffectPins);
        ExposedPins = ControlInputs.Where(p => p.IsExposedParam).ToArray();
    }

    public int Slot { get; }

    public string InstanceId { get; }

    public string EffectId { get; }

    public NodeKind Kind { get; }

    public PortKind? RerouteDomain { get; }

    public bool IsReroute => Kind == NodeKind.Reroute;

    public bool IsStandardCard => Kind != NodeKind.Reroute;

    public bool IsRerouteSpectrum => IsReroute && RerouteDomain == PortKind.Spectrum;

    public bool IsRerouteScalar => IsReroute && RerouteDomain is PortKind.Scalar or PortKind.Trigger;

    public bool IsRerouteVideo => IsReroute && RerouteDomain == PortKind.Video;

    public string Title { get; }

    /// <summary>One-line explanation of what this node does; empty when the node kind declares no text.</summary>
    public string Description { get; }

    public bool HasDescription => Description.Length > 0;

    /// <summary>[Query] Card tooltip: the title plus the explanation when there is one.</summary>
    public string ToolTip => HasDescription ? $"{Title}\n{Description}" : Title;

    /// <summary>Node parameter overrides as the scene declared them, updated in place on UI edits.</summary>
    public IReadOnlyDictionary<string, ParamValue> Params { get; private set; }

    /// <summary>Asset path bindings (e.g., <c>"path"</c>) for media generators, or null when unbound.</summary>
    public IReadOnlyDictionary<string, string>? Assets { get; private set; }

    public IReadOnlyDictionary<string, GradientValue>? Gradients { get; private set; }

    public CustomNodeData? Custom { get; private set; }

    /// <summary>[Query] Non-empty bound asset path for <paramref name="paramId"/>, or null when unset.</summary>
    public string? AssetOf(string paramId)
    {
        if (Assets is null || !Assets.TryGetValue(paramId, out string? value) || string.IsNullOrWhiteSpace(value))
            return null;
        return value;
    }

    /// <summary>[Command] Updates cached asset bindings in place.</summary>
    public void UpdateAssets(IReadOnlyDictionary<string, string>? assets)
    {
        Assets = assets;
        bool muted = assets is not null
            && assets.TryGetValue(AudioStreamKey.ViewportMuteAssetKey, out string? v)
            && (string.Equals(v, "1", StringComparison.Ordinal) || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
        if (SetProperty(ref _isViewportMuted, muted, nameof(IsViewportMuted)))
            OnPropertyChanged(nameof(ViewportMuteToolTip));
    }

    /// <summary>[Command] Replaces the cached parameter overrides when the UI edits a slider, toggle, enum, or vector.</summary>
    internal void UpdateParams(IReadOnlyDictionary<string, ParamValue> parameters)
    {
        Params = parameters ?? throw new ArgumentNullException(nameof(parameters));
        if (Kind == NodeKind.Output)
            OnPropertyChanged(nameof(CardTelemetryText));
    }

    public bool IsControlNode => Kind.IsControl();
    /// <summary>
    /// [Query] True for the node kinds that produce a picture, so the card may show a live thumbnail of its own
    /// output. Control nodes keep their live signal bar instead; reroutes and the Output sink show none.
    /// </summary>
    public bool CanPreview => Kind is NodeKind.Source or NodeKind.Effect or NodeKind.Merge;

    /// <summary>[Command] Canvas hover state: the preview thumbnail is captured and shown only while hovered.</summary>
    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (!SetProperty(ref _isHovered, value))
                return;

            OnPropertyChanged(nameof(ShowPreview));
            OnPropertyChanged(nameof(PreviewOpacity));
            OnPropertyChanged(nameof(PreviewZIndex));
            OnPropertyChanged(nameof(CardToolTip));
        }
    }

    /// <summary>[Query] Opacity of the floating thumbnail: fades in on hover (once captured), out on leave.</summary>
    public double PreviewOpacity => ShowPreview ? 1d : 0d;

    /// <summary>[Query] Canvas z-order lift for the hovered card's container, so its thumbnail floats above sibling cards.</summary>
    public int PreviewZIndex => _isHovered ? 100 : 0;

    /// <summary>[Query] True when the floating hover thumbnail should be on screen: previewable, hovered, captured.</summary>
    public bool ShowPreview => CanPreview && _isHovered && _preview is not null;

    /// <summary>[Query] Canvas top offset of the floating hover thumbnail: 10 px below this card's bottom edge.</summary>
    public double PreviewTop => Height + 10;

    /// <summary>
    /// [Query] Card tooltip text: the description, suppressed while the hover thumbnail is up so the tooltip
    /// popup does not cover the very picture the user hovered for.
    /// </summary>
    public string? CardToolTip => ShowPreview ? null : ToolTip;

    /// <summary>
    /// [Query] Lazily created 128x72 thumbnail of this node's output; null until the first frame was copied in.
    /// The UI thread owns the bitmap; the render thread never sees it (invariant 4).
    /// </summary>
    public WriteableBitmap? Preview => _preview;

    /// <summary>
    /// [Command] UI thread: copies a newer thumbnail out of <paramref name="store"/> into this card's bitmap.
    /// True only when something was copied, so an unchanged or off-screen card costs nothing.
    /// </summary>
    internal bool UpdatePreview(NodePreviewStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!CanPreview || !_isHovered)
            return false;

        if (!PreviewBitmap.TryCopy(store, InstanceId, ref _preview, ref _previewScratch, ref _previewVersion))
            return false;

        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(ShowPreview));
        OnPropertyChanged(nameof(PreviewOpacity));
        OnPropertyChanged(nameof(CardToolTip));
        return true;
    }

    public bool IsAudioControl => IsControlNode
        && (EffectId.StartsWith("ctrl.audio", StringComparison.Ordinal)
            || string.Equals(EffectId, ControlNodeCatalog.BeatReactId, StringComparison.Ordinal));

    public bool ShowAudioBar => IsControlNode || Kind == NodeKind.Output;

    public bool ShowAudioBarAsAudio => IsAudioControl || Kind == NodeKind.Output;

    public bool CanViewportMute
        => Kind is NodeKind.Source or NodeKind.Output
           || string.Equals(EffectId, AssetPathKey.VideoLoopEffectId, StringComparison.Ordinal)
           || IsAudioControl;

    public ICommand ToggleViewportMuteCommand { get; }

    public bool IsViewportMuted
    {
        get => _isViewportMuted;
        set
        {
            if (!SetProperty(ref _isViewportMuted, value))
                return;

            OnPropertyChanged(nameof(ViewportMuteToolTip));
            _onViewportMuteChanged?.Invoke(InstanceId, value);
        }
    }

    public string ViewportMuteToolTip => _isViewportMuted
        ? "Мьют во вьюпорте включён (в выход звук может идти)"
        : "Мьют только для вьюпорта (в выход звук остаётся)";

    public bool IsOutputAudioEnabled
    {
        get
        {
            if (Kind != NodeKind.Output || !Enabled)
                return false;
            if (Params is null || !Params.TryGetValue(OutputNodeCatalog.AudioParamId, out ParamValue v) || !float.IsFinite(v.X))
                return true;
            return v.X >= 0.5f;
        }
    }

    /// <summary>[Command] Updates live Output audio VU level on <see cref="NodeKind.Output"/> cards.</summary>
    public void UpdateOutputAudio(float meterLevel, float db)
    {
        if (Kind != NodeKind.Output)
            return;

        bool active = IsOutputAudioEnabled;
        LiveSignal = active ? meterLevel : 0d;
        _isOutputAudioActive = active && meterLevel > 0.01f;
        _outputAudioDb = float.IsFinite(db) ? db : -48f;
        OnPropertyChanged(nameof(CardTelemetryText));
    }

    public string Glyph => Kind switch
    {
        NodeKind.Source => "\u2192",
        NodeKind.Output => "\u2190",
        NodeKind.ControlSource or NodeKind.ControlProcessor => "~",
        _ => string.Empty,
    };

    public bool HasGlyph => Glyph.Length > 0;

    /// <summary>True for video nodes (or video reroutes) that feed downstream video stages.</summary>
    public bool HasOutputPort => Kind is NodeKind.Source or NodeKind.Effect or NodeKind.Merge
        || (IsReroute && RerouteDomain == PortKind.Video);

    /// <summary>True for single-input video nodes (single-port effects, output, and video/unwired reroutes).</summary>
    public bool HasSingleInputPort => (Kind == NodeKind.Effect && VideoInputPins.Count == 0)
        || Kind == NodeKind.Output
        || (IsReroute && RerouteDomain is null or PortKind.Video);

    /// <summary>True for multi-input merge nodes showing four top input pins.</summary>
    public bool HasMergeInputPorts => Kind == NodeKind.Merge;

    /// <summary>Named top video input pins for multi-input catalog effects (2..4 ports).</summary>
    public IReadOnlyList<VideoInputPin> VideoInputPins { get; }

    /// <summary>True when this effect card draws 2..4 named top video pins instead of a single centered pin.</summary>
    public bool HasMultiEffectInputPorts => VideoInputPins.Count >= 2;

    /// <summary>[Query] Effective number of video input ports on this card.</summary>
    public int VideoInputPortCount => Kind == NodeKind.Merge
        ? 4
        : Kind == NodeKind.Effect && VideoInputPins.Count >= 2 ? VideoInputPins.Count : 1;

    /// <summary>[Query] Scene X coordinate of top video input pin <paramref name="port"/>.</summary>
    public double GetVideoInputCenterX(int port)
    {
        if (Kind == NodeKind.Merge)
            return X + ((Math.Clamp(port, 0, 3) + 1) / 5.0) * Width;
        if (VideoInputPins.Count >= 2)
            return X + VideoInputPins[Math.Clamp(port, 0, VideoInputPins.Count - 1)].CenterX;
        return X + Width / 2d;
    }

    /// <summary>[Query] Edge label shown on a video cable entering <paramref name="port"/>.</summary>
    public string? GetVideoInputLabel(int port)
    {
        if (Kind == NodeKind.Merge)
            return (port + 1).ToString(CultureInfo.InvariantCulture);
        if (VideoInputPins.Count >= 2)
            return VideoInputPins[Math.Clamp(port, 0, VideoInputPins.Count - 1)].Title;
        return null;
    }

    /// <summary>Left-edge control input pins (aggregated pin + exposed param pins on video Effect/Merge, typed pins on control nodes).</summary>
    public IReadOnlyList<ControlPortPin> ControlInputs { get; }

    /// <summary>Subset of <see cref="ControlInputs"/> representing pinned/modulated parameter sockets drawn with labels.</summary>
    public IReadOnlyList<ControlPortPin> ExposedPins { get; }

    public bool HasExposedPins => ExposedPins.Count > 0;

    /// <summary>Right-edge control output pins (only on control-domain nodes).</summary>
    public IReadOnlyList<ControlPortPin> ControlOutputs { get; }

    /// <summary>True when <c>⚙</c> has catalog effect or control node parameters.</summary>
    public bool HasParams { get; }

    /// <summary>True when <c>⚙</c> or double-click can open an inspector (effects, media sources, or control nodes).</summary>
    /// <summary>[Command] Keeps the view-model's snapshot aligned when gradients change inside the inspector.</summary>
    internal void UpdateGradients(IReadOnlyDictionary<string, GradientValue>? gradients) => Gradients = gradients;

    internal void UpdateCustom(CustomNodeData? custom) => Custom = custom;

    public bool CanInspect => HasParams || Kind == NodeKind.Source || IsControlNode;

    public ICommand EditParamsCommand { get; }

    /// <summary>Selection highlight: one card at a time, and the card owns the visual state.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>Total incoming control cables targeting this node (used for the multi-modulator socket badge).</summary>
    public int IncomingControlCount
    {
        get => _incomingControlCount;
        internal set
        {
            if (!SetProperty(ref _incomingControlCount, value))
                return;

            OnPropertyChanged(nameof(HasMultiControlBadge));
            OnPropertyChanged(nameof(MultiControlBadgeText));
        }
    }

    public bool HasMultiControlBadge => !IsControlNode && Kind is NodeKind.Effect or NodeKind.Merge && _incomingControlCount >= 2;

    public string MultiControlBadgeText => _incomingControlCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public double X
    {
        get => _x;
        set => SetProperty(ref _x, value);
    }

    public double Y
    {
        get => _y;
        set => SetProperty(ref _y, value);
    }

    public double Width { get; set; } = NodeCanvasViewModel.NodeWidth;

    public double Height { get; set; } = NodeCanvasViewModel.NodeHeight;

    /// <summary>Normalized live primary output level (0..1) reported by the engine for control-node mini-meters.</summary>
    public double LiveSignal
    {
        get => _liveSignal;
        set
        {
            double raw = double.IsFinite(value) ? value : 0d;
            bool rawChanged = !_hasLiveSignal || Math.Abs(_rawLiveSignal - raw) > 1e-4;
            _hasLiveSignal = true;
            _rawLiveSignal = raw;

            double clamped = Math.Clamp(raw, 0d, 1d);
            if (SetProperty(ref _liveSignal, clamped))
                OnPropertyChanged(nameof(LiveMeterWidth));
            if (rawChanged)
            {
                OnPropertyChanged(nameof(LiveSignalText));
                OnPropertyChanged(nameof(CardTelemetryText));
            }
        }
    }

    /// <summary>Pixel width (0..Width-20) of the live signal bar rendered inside control cards.</summary>
    public double LiveMeterWidth => _liveSignal * Math.Max(0d, Width - 20.0);

    /// <summary>Unclamped live numeric readout rendered on control and Output cards.</summary>
    public string LiveSignalText => _hasLiveSignal
        ? _rawLiveSignal.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
        : "—";

    /// <summary>Compact center readout shown on control cards (signal value) and Output cards (audio dB / off).</summary>
    public string CardTelemetryText => Kind == NodeKind.Output
        ? (!IsOutputAudioEnabled ? "выкл" : (_isOutputAudioActive ? $"{_outputAudioDb:0} dB" : "—"))
        : LiveSignalText;

    /// <summary>[Query] Scene Y-coordinate of a right-edge control output pin.</summary>
    public double ControlOutputSceneY(string portId)
    {
        for (int i = 0; i < ControlOutputs.Count; i++)
        {
            if (string.Equals(ControlOutputs[i].PortId, portId, StringComparison.Ordinal))
                return Y + ControlOutputs[i].CenterY;
        }
        return Y + Height / 2d;
    }

    /// <summary>[Query] Scene Y-coordinate of a left-edge control input pin.</summary>
    public double ControlInputSceneY(string targetId)
    {
        for (int i = 0; i < ControlInputs.Count; i++)
        {
            if (string.Equals(ControlInputs[i].PortId, targetId, StringComparison.Ordinal))
                return Y + ControlInputs[i].CenterY;
        }
        return Y + Height / 2d;
    }

    /// <summary>
    /// Bypass switch: checked means the node runs. The setter is a command producer, so the value only reaches the
    /// engine through the queue at the next frame boundary.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!SetProperty(ref _enabled, value))
                return;

            _onBypassChanged?.Invoke(InstanceId, value);
            _send(new FrameCommand(CommandKind.SetBypass, Slot, 0, value ? 1f : 0f, float.NaN));
        }
    }

    /// <summary>[Query] True when this card exposes a dedicated left-edge socket for <paramref name="paramId"/>.</summary>
    public bool HasExposedPin(string paramId)
    {
        for (int i = 0; i < ControlInputs.Count; i++)
        {
            if (ControlInputs[i].IsExposedParam && string.Equals(ControlInputs[i].PortId, paramId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static VideoInputPin[] BuildVideoInputPins(IReadOnlyList<EffectInputPort> ports, double cardWidth)
    {
        VideoInputPin[] pins = new VideoInputPin[ports.Count];
        for (int i = 0; i < ports.Count; i++)
        {
            double centerX = (i + 1.0) / (ports.Count + 1.0) * cardWidth;
            pins[i] = new VideoInputPin(i, ports[i].Title, ports[i].Fallback, centerX);
        }

        return pins;
    }

    private static double ComputeHeight(SceneNode node, int exposedPinCount, bool hasMultiEffectPins)
    {
        double extraTop = hasMultiEffectPins ? 12d : 0d;
        // The hover thumbnail floats outside the card, so cards stay compact (no preview band in the height).
        double height = NodeCanvasViewModel.NodeHeight + extraTop;
        if (node.Kind.IsControl() && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? desc))
        {
            int maxSidePorts = Math.Max(desc.Inputs.Count, desc.Outputs.Count);
            if (maxSidePorts > 2)
                height = Math.Max(height, maxSidePorts * 16d + 14d);
        }
        else if (exposedPinCount > 0 && node.Kind is NodeKind.Effect or NodeKind.Merge)
        {
            height = Math.Max(height, 44d + extraTop + exposedPinCount * 16d);
        }
        return height;
    }

    private static (IReadOnlyList<ControlPortPin> Inputs, IReadOnlyList<ControlPortPin> Outputs) BuildControlPins(
        SceneNode node, double cardWidth, double cardHeight, PortKind? rerouteDomain,
        IReadOnlyList<ExposedParamPinSpec> exposedParams, bool hasMultiEffectPins)
    {
        double extraTop = hasMultiEffectPins ? 12d : 0d;
        if (node.Kind == NodeKind.Reroute)
        {
            if (rerouteDomain == PortKind.Video)
                return (Array.Empty<ControlPortPin>(), Array.Empty<ControlPortPin>());

            PortKind pinKind = rerouteDomain ?? PortKind.Scalar;
            ControlPortPin[] inPins =
            [
                new ControlPortPin(SceneGraph.RerouteInputPortId, "Вход", pinKind, cardHeight / 2d, centerX: 0d),
            ];
            ControlPortPin[] outPins = rerouteDomain is not null
                ? [new ControlPortPin(SceneGraph.RerouteOutputPortId, "Выход", pinKind, cardHeight / 2d, centerX: cardWidth)]
                : Array.Empty<ControlPortPin>();
            return (inPins, outPins);
        }

        if (node.Kind is NodeKind.Effect or NodeKind.Merge)
        {
            if (exposedParams.Count == 0)
            {
                return (
                    [new ControlPortPin("__param__", "Модуляция параметров", PortKind.Scalar, cardHeight / 2d, centerX: 0d)],
                    Array.Empty<ControlPortPin>());
            }

            ControlPortPin[] pins = new ControlPortPin[exposedParams.Count + 1];
            pins[0] = new ControlPortPin("__param__", "Модуляция параметров", PortKind.Scalar, 22d + extraTop, centerX: 0d);
            for (int i = 0; i < exposedParams.Count; i++)
            {
                double y = 46d + extraTop + i * 16d;
                pins[i + 1] = new ControlPortPin(
                    exposedParams[i].ParamId,
                    exposedParams[i].Label,
                    PortKind.Scalar,
                    y,
                    centerX: 0d,
                    isExposedParam: true);
            }
            return (pins, Array.Empty<ControlPortPin>());
        }

        if (!ControlNodeCatalog.TryGetForNode(node, out ControlNodeDescriptor? desc))
            return (Array.Empty<ControlPortPin>(), Array.Empty<ControlPortPin>());

        ControlPortPin[] inputs = DistributePins(desc.Inputs, cardHeight, centerX: 0d, showLabel: node.Kind == NodeKind.Output);
        ControlPortPin[] outputs = DistributePins(desc.Outputs, cardHeight, centerX: cardWidth);
        return (inputs, outputs);
    }

    private static ControlPortPin[] DistributePins(
        IReadOnlyList<ControlPortDescriptor> ports, double cardHeight, double centerX, bool showLabel = false)
    {
        if (ports.Count == 0)
            return Array.Empty<ControlPortPin>();

        ControlPortPin[] result = new ControlPortPin[ports.Count];
        for (int i = 0; i < ports.Count; i++)
        {
            double y = (i + 1.0) / (ports.Count + 1.0) * cardHeight;
            result[i] = new ControlPortPin(ports[i].Id, ports[i].Title, ports[i].Kind, y, centerX, showLabel: showLabel);
        }
        return result;
    }
}

/// <summary>
/// Shared UI-thread copy for hover thumbnails (node cards and palette rows): pulls a newer frame out of the
/// store into the caller's own bitmap. The render thread never sees the bitmap (invariant 4).
/// </summary>
internal static class PreviewBitmap
{
    /// <summary>
    /// [Command] UI thread: copies a newer thumbnail for <paramref name="id"/> when one was published since
    /// <paramref name="version"/>. True only when bytes were copied.
    /// </summary>
    public static bool TryCopy(NodePreviewStore store, string id, ref WriteableBitmap? bitmap, ref byte[]? scratch, ref long version)
    {
        scratch ??= new byte[NodePreviewStore.ByteCount];
        if (!store.TryRead(id, version, scratch, out long newVersion))
            return false;

        bitmap ??= new WriteableBitmap(
            new PixelSize(NodePreviewStore.Width, NodePreviewStore.Height),
            new Vector(96, 96),
            PixelFormat.Rgba8888,
            AlphaFormat.Premul);

        using (ILockedFramebuffer locked = bitmap.Lock())
        {
            // Row pitch can exceed width*4, so the copy walks rows instead of assuming one contiguous block.
            int rowBytes = NodePreviewStore.Width * 4;
            for (int row = 0; row < NodePreviewStore.Height; row++)
            {
                Marshal.Copy(
                    scratch,
                    row * rowBytes,
                    locked.Address + row * locked.RowBytes,
                    rowBytes);
            }
        }

        version = newVersion;
        return true;
    }

    /// <summary>
    /// [Command] Subscribes <paramref name="image"/> to repaint whenever <paramref name="source"/> announces a
    /// fresh bitmap copy. Mutating the same <see cref="WriteableBitmap"/> instance does not by itself
    /// invalidate the owning Image (the property value is unchanged), so without this the thumbnail freezes
    /// on its first frame once the fade-in animation — the only thing forcing repaints — completes.
    /// </summary>
    public static PropertyChangedEventHandler AttachInvalidation(Image image, INotifyPropertyChanged source, string propertyName)
    {
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == propertyName)
                image.InvalidateVisual();
        };
        source.PropertyChanged += handler;
        return handler;
    }
}
