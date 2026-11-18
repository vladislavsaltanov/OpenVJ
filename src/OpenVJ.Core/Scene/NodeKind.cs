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
}
