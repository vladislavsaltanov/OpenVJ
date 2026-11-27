using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One card on the DAG canvas. The card owns its geometry (written by the layout pass) and exactly one command
/// contract of its own: the bypass checkbox enqueues <see cref="CommandKind.SetBypass"/> for this node's index.
/// </summary>
public sealed class NodeViewModel : ObservableObject
{
    private readonly Action<FrameCommand> _send;
    private bool _enabled;
    private bool _isSelected;
    private double _x;
    private double _y;

    /// <param name="slot">Index of the node in the scene graph the engine holds; the command address.</param>
    /// <param name="hasParams">True when the catalog declares editable params for this node kind.</param>
    public NodeViewModel(int slot, SceneNode node, string title, bool hasParams, Action<FrameCommand> send,
        Action<NodeViewModel> openParams)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(openParams);

        Slot = slot;
        InstanceId = node.InstanceId;
        EffectId = node.EffectId;
        Kind = node.Kind;
        Params = node.Params;
        Title = title;
        HasParams = hasParams;
        _enabled = node.Enabled;
        _send = send;
        EditParamsCommand = new RelayCommand(() => openParams(this));
    }

    public int Slot { get; }

    public string InstanceId { get; }

    public string EffectId { get; }

    public NodeKind Kind { get; }

    public string Title { get; }

    /// <summary>Node parameter overrides as the scene declared them, read when the popover opens.</summary>
    public IReadOnlyDictionary<string, ParamValue> Params { get; }

    public string Glyph => Kind switch
    {
        NodeKind.Source => "\u2192",
        NodeKind.Output => "\u2190",
        _ => string.Empty,
    };

    public bool HasGlyph => Glyph.Length > 0;

    /// <summary>True for nodes that feed downstream stages; Output nodes terminate the graph.</summary>
    public bool HasOutputPort => Kind != NodeKind.Output;

    /// <summary>True for single-input nodes (effects and output).</summary>
    public bool HasSingleInputPort => Kind is NodeKind.Effect or NodeKind.Output;

    /// <summary>True for multi-input merge nodes showing four top input pins.</summary>
    public bool HasMergeInputPorts => Kind == NodeKind.Merge;

    /// <summary>True when <c>⚙</c> has catalog effect parameters.</summary>
    public bool HasParams { get; }

    /// <summary>True when <c>⚙</c> or double-click can open an inspector (effects or media sources).</summary>
    public bool CanInspect => HasParams || Kind == NodeKind.Source;

    public ICommand EditParamsCommand { get; }

    /// <summary>Selection highlight: one card at a time, and the card owns the visual state.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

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

            _send(new FrameCommand(CommandKind.SetBypass, Slot, 0, value ? 1f : 0f, float.NaN));
        }
    }
}
