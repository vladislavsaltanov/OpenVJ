using OpenVJ.Core.Midi;
using OpenVJ.Core.Modulation;

namespace OpenVJ.Control.Midi;

/// <summary>
/// The MIDI half of the matrix input (spec §12.6, phase-1 MIDI): a batch drained from <see cref="IMidiIn"/> becomes
/// the per-frame view a <see cref="ModSourceKind.Midi"/> source reads. Every value lives in a preallocated array, so
/// <see cref="Apply"/> allocates nothing, and an address nothing ever wrote answers "not seen" instead of a zero, so
/// its routes stay silent rather than pinning a parameter at the bottom of its range.
/// <para>
/// Channels are the zero-based wire channels 0..15, and address 0 is the omni read that
/// <see cref="ModSource.MidiChannel"/> defaults to: it answers the last value written on <em>any</em> channel, so a
/// controller on channel 5 still moves a source that was never configured. Wire channel 0 is therefore reachable only
/// through omni — the price of the default working with no setup.
/// </para>
/// <para>
/// Runs on the render thread: <see cref="Apply"/> runs at the frame boundary and the queries follow it in the same
/// frame, so there is one writer and no lock is needed or taken.
/// </para>
/// </summary>
public sealed class MidiModulationInput : IModulationInput
{
    /// <summary>Controller address of the 14-bit pitch bend, normalized around centre: 8192 reads as 0.5.</summary>
    public const int PitchBendController = 128;

    /// <summary>Controller address of channel pressure (aftertouch), the 7-bit pressure over 127.</summary>
    public const int PressureController = 129;

    /// <summary>Controller address of the last program change, the program number over 127.</summary>
    public const int ProgramController = 130;

    private const int ChannelCount = 16;
    private const int ControllerCount = 128;
    private const int ReservedCount = 3;

    /// <summary>A pulse below this is flushed, so an idle controller costs no denormal multiplications.</summary>
    private const float PulseFloor = 1e-4f;

    private readonly float[] _controllers = new float[ChannelCount * ControllerCount];
    private readonly bool[] _controllerSeen = new bool[ChannelCount * ControllerCount];

    // Omni mirrors: the write path is the only place that knows which channel moved last, so it keeps the answer
    // address 0 needs instead of a 16-channel scan on every frame.
    private readonly float[] _omniControllers = new float[ControllerCount];
    private readonly bool[] _omniControllerSeen = new bool[ControllerCount];

    // ponytail: one gate per channel, not a note stack — a chord's first note-off clears the channel gate. Pad-style
    // controllers are the target; a per-channel note count is the upgrade if a keyboard player needs sustained chords.
    private readonly bool[] _gates = new bool[ChannelCount];
    private readonly float[] _pulses = new float[ChannelCount];
    private readonly bool[] _triggerSeen = new bool[ChannelCount];
    private int _heldChannels;
    private float _omniPulse;
    private bool _omniTriggerSeen;

    private readonly float[] _reserved = new float[ChannelCount * ReservedCount];
    private readonly bool[] _reservedSeen = new bool[ChannelCount * ReservedCount];
    private readonly float[] _omniReserved = new float[ReservedCount];
    private readonly bool[] _omniReservedSeen = new bool[ReservedCount];

    private readonly float _decayMilliseconds;

    /// <param name="velocityDecayMilliseconds">
    /// Time constant of the note pulse: 120 ms reads as a hit rather than a tail. Must be positive and finite.
    /// </param>
    public MidiModulationInput(float velocityDecayMilliseconds = 120f)
    {
        if (!float.IsFinite(velocityDecayMilliseconds) || velocityDecayMilliseconds <= 0f)
            throw new ArgumentOutOfRangeException(nameof(velocityDecayMilliseconds),
                "The velocity decay must be a positive, finite number of milliseconds.");

        _decayMilliseconds = velocityDecayMilliseconds;
    }

    /// <summary>[Query] No audio in this view: bands belong to the analyzer half of the composite input.</summary>
    public bool TryGetBands(out ReadOnlySpan<float> bands)
    {
        bands = default;
        return false;
    }

    /// <summary>
    /// [Query] The normalized 0..1 value of one address, <paramref name="controller"/> being a CC number or one of the
    /// three reserved addresses. <paramref name="channel"/> 0 is omni. False when nothing was ever written there.
    /// </summary>
    public bool TryGetController(int channel, int controller, out float value)
    {
        value = 0f;
        if ((uint)channel >= ChannelCount)
            return false;
        if ((uint)controller >= ControllerCount)
            return TryGetReservedController(channel, controller, out value);

        if (channel == 0)
        {
            if (!_omniControllerSeen[controller])
                return false;

            value = _omniControllers[controller];
            return true;
        }

        int address = (channel * ControllerCount) + controller;
        if (!_controllerSeen[address])
            return false;

        value = _controllers[address];
        return true;
    }

    /// <summary>
    /// [Query] The 0..1 gate (a note is held on the channel) and the 0..1 pulse of the newest note-on, both for one
    /// address; <paramref name="channel"/> 0 is omni. False until a note was seen on that address at all.
    /// </summary>
    public bool TryGetTrigger(int channel, out float gate, out float velocity)
    {
        gate = 0f;
        velocity = 0f;
        if ((uint)channel >= ChannelCount)
            return false;

        if (channel == 0)
        {
            if (!_omniTriggerSeen)
                return false;

            gate = _heldChannels > 0 ? 1f : 0f;
            velocity = _omniPulse;
            return true;
        }

        if (!_triggerSeen[channel])
            return false;

        gate = _gates[channel] ? 1f : 0f;
        velocity = _pulses[channel];
        return true;
    }

    /// <summary>
    /// [Command] Folds one drained batch into the frame's values. The pulses decay by <paramref name="deltaSeconds"/>
    /// first, so a note that arrived in this batch keeps its full velocity for this frame.
    /// </summary>
    public void Apply(ReadOnlySpan<MidiMessage> batch, double deltaSeconds)
    {
        Decay(deltaSeconds);
        for (int i = 0; i < batch.Length; i++)
            ApplyOne(batch[i]);
    }

    private void ApplyOne(in MidiMessage message)
    {
        int channel = message.Channel;
        if ((uint)channel >= ChannelCount)
            return; // a channel outside the wire range cannot address the preallocated state

        switch (message.Kind)
        {
            case MidiKind.NoteOn:
                // MIDI 1.0: a note-on at velocity 0 is a note-off, and some adapters publish it that way.
                if (message.Value <= 0)
                    NoteOff(channel);
                else
                    NoteOn(channel, message.Value);
                break;
            case MidiKind.NoteOff:
                NoteOff(channel);
                break;
            case MidiKind.ControlChange:
                ControlChange(channel, message.Number, message.Value);
                break;
            case MidiKind.PitchBend:
                Reserved(channel, PitchBendController, Unit(message.Value, 16383));
                break;
            case MidiKind.ChannelPressure:
                Reserved(channel, PressureController, Unit(message.Value, 127));
                break;
            case MidiKind.ProgramChange:
                Reserved(channel, ProgramController, Unit(message.Value, 127));
                break;
            default:
                break; // an unmapped kind is silence, never a throw on the frame path
        }
    }

    private void NoteOn(int channel, int velocity)
    {
        float pulse = Unit(velocity, 127);
        if (!_gates[channel])
        {
            _gates[channel] = true;
            _heldChannels++;
        }

        _pulses[channel] = pulse;
        _omniPulse = pulse; // the newest note-on owns the omni read, whichever channel sent it
        _triggerSeen[channel] = true;
        _omniTriggerSeen = true;
    }

    private void NoteOff(int channel)
    {
        if (!_gates[channel])
            return; // a note-off for a note never seen: the gate is already down

        _gates[channel] = false;
        _heldChannels--;
    }

    private void ControlChange(int channel, int controller, int value)
    {
        if ((uint)controller >= ControllerCount)
            return; // not a CC address: bend, pressure and program arrive as their own kinds

        float normalized = Unit(value, 127);
        int address = (channel * ControllerCount) + controller;
        _controllers[address] = normalized;
        _controllerSeen[address] = true;
        _omniControllers[controller] = normalized;
        _omniControllerSeen[controller] = true;
    }

    private void Reserved(int channel, int controller, float normalized)
    {
        int slot = controller - PitchBendController;
        int address = (channel * ReservedCount) + slot;
        _reserved[address] = normalized;
        _reservedSeen[address] = true;
        _omniReserved[slot] = normalized;
        _omniReservedSeen[slot] = true;
    }

    // [Command] Exponential release of the note pulses, advanced by the frame step only — no timer, so the decay is
    // a pure function of the batches the frame saw and an offline render reproduces it exactly.
    private void Decay(double deltaSeconds)
    {
        if (!(deltaSeconds > 0.0))
            return; // a NaN or a non-positive step leaves the pulses alone instead of poisoning them

        float factor = (float)Math.Exp(-(deltaSeconds * 1000.0) / _decayMilliseconds);
        for (int channel = 0; channel < ChannelCount; channel++)
            _pulses[channel] = Decayed(_pulses[channel], factor);

        _omniPulse = Decayed(_omniPulse, factor);
    }

    private static float Decayed(float pulse, float factor)
    {
        if (pulse <= 0f)
            return 0f;

        float decayed = pulse * factor;
        return decayed < PulseFloor ? 0f : decayed;
    }

    private bool TryGetReservedController(int channel, int controller, out float value)
    {
        value = 0f;
        int slot = controller - PitchBendController;
        if ((uint)slot >= ReservedCount)
            return false; // a controller number no message kind maps to

        if (channel == 0)
        {
            if (!_omniReservedSeen[slot])
                return false;

            value = _omniReserved[slot];
            return true;
        }

        int address = (channel * ReservedCount) + slot;
        if (!_reservedSeen[address])
            return false;

        value = _reserved[address];
        return true;
    }

    /// <summary>[Query] A raw MIDI value as 0..1; anything outside the wire range clamps instead of overdriving a route.</summary>
    private static float Unit(int value, int maximum)
    {
        if (value <= 0)
            return 0f;
        if (value >= maximum)
            return 1f;

        return value / (float)maximum;
    }
}
