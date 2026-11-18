namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// Raised when the machine exposes no video-capture device, so the caller degrades to the synthetic NV12
/// source (spec "degrade, never fail"). Deviation from step-3 §4: the spec named the type without a home
/// module and Core carries no platform capture types, so it lives with the Windows capture adapters.
/// </summary>
public sealed class NoCameraException : Exception
{
    public NoCameraException(string message)
        : base(message)
    {
    }

    public NoCameraException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
