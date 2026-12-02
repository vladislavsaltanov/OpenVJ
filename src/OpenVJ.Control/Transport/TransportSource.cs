namespace OpenVJ.Control.Transport;

/// <summary>
/// Where the beat grid comes from (spec §12.4): the BPM the operator set, or a human tap tempo. Declared on its
/// own so the transport drawer can display the source without touching the clock.
/// </summary>
public enum TransportSource
{
    Internal,
    Tap,
}
