namespace OpenVJ.Control.Transport;

/// <summary>
/// The single time source of the control path (spec §12.4). Time-based parameters, tempo-synced LFOs and the
/// beat indicator all read the same grid, so they cannot drift apart.
/// </summary>
public interface ITransportClock
{
    /// <summary>[Query] Which grid is running: the internal BPM or a tap tempo.</summary>
    TransportSource Source { get; }

    /// <summary>[Query] Current tempo in beats per minute, always inside 30..300.</summary>
    double Bpm { get; }

    /// <summary>[Query] Pure: the same timestamp yields the same phase, and reading it allocates nothing.</summary>
    BeatState CurrentBeat { get; }

    /// <summary>Raised from <see cref="Poll"/> once per whole beat crossed, oldest first.</summary>
    event Action<BeatEvent>? BeatTriggered;

    /// <summary>[Command] Emits every beat crossed since the previous poll (a three-beat jump emits three).</summary>
    BeatState Poll();

    /// <summary>[Command] Records one tempo tap; the first tap only anchors the grid at beat 0.</summary>
    void Tap();

    /// <summary>[Command] Sets the tempo, clamped to 30..300, re-anchoring so the phase does not jump.</summary>
    void SetBpm(double bpm);

    /// <summary>[Command] Re-anchors the grid at beat 0.</summary>
    void Start();
}
