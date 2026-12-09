namespace OpenVJ.Core.Scene;

/// <summary>Role of a node in the frame DAG (spec §7.1).</summary>
public enum NodeKind
{
    /// <summary>Capture input (camera, video file, LAN peer): produces a texture, takes no stream in.</summary>
    Source,

    /// <summary>One catalog effect: exactly one input stream in, one out.</summary>
    Effect,

    /// <summary><c>core.merge</c>: 2..4 input ports, one output stream.</summary>
    Merge,

    /// <summary>Terminal node: preview / record / vcam. Consumes a stream, produces none.</summary>
    Output,

    /// <summary>Control signal generator or external input (audio in, LFO, random, MIDI in).</summary>
    ControlSource,

    /// <summary>Control signal or spectrum processor (audio react, math/remap, signal mix).</summary>
    ControlProcessor,

    /// <summary>Domain-adaptive cable waypoint collapsed at compile time with zero runtime cost.</summary>
    Reroute,
}

/// <summary>Domain helpers for <see cref="NodeKind"/>.</summary>
public static class NodeKindExtensions
{
    /// <summary>[Query] True for control-domain nodes that evaluate scalars/triggers/spectrum on the frame boundary.</summary>
    public static bool IsControl(this NodeKind kind)
        => kind is NodeKind.ControlSource or NodeKind.ControlProcessor;

    /// <summary>[Query] True for video-domain nodes that consume or produce GPU textures.</summary>
    public static bool IsVideo(this NodeKind kind)
        => kind is NodeKind.Source or NodeKind.Effect or NodeKind.Merge or NodeKind.Output;
}
