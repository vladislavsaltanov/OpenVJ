namespace OpenVJ.Core.Midi;

/// <summary>
/// A MIDI input adapter (spec §12.5, §12.6). Declared in Core so the platform layer implements it and the control
/// layer consumes it: the callback side only ever writes into a preallocated ring, the frame side only ever drains
/// it, and neither side sees the transport. WinMM is the Win10 adapter; Windows MIDI Services/UMP lands behind this
/// same contract for Win11 without touching anything below it.
/// </summary>
public interface IMidiIn : IDisposable
{
    /// <summary>
    /// [Query] Copies the messages queued since the last drain into <paramref name="destination"/> and returns how
    /// many were copied. A batch longer than the span stays queued for the next frame; a device that is absent,
    /// unplugged or failed to open simply leaves the queue empty. Never blocks, never allocates.
    /// </summary>
    int DrainMessages(Span<MidiMessage> destination);
}
