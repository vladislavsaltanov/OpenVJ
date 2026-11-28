namespace OpenVJ.Core.Scene;

/// <summary>Stream domain carried by a node port or cable (TZ §3.1).</summary>
public enum PortKind
{
    /// <summary>GPU texture stream (<c>GpuTextureRef</c>).</summary>
    Video,

    /// <summary>Numeric control signal (typically normalized <c>0..1</c>, or unbounded from math nodes).</summary>
    Scalar,

    /// <summary>Single-frame trigger pulse (<c>0</c> or <c>1</c>).</summary>
    Trigger,

    /// <summary>Reference to a shared 12-band spectrum snapshot from an audio input node.</summary>
    Spectrum,
}
