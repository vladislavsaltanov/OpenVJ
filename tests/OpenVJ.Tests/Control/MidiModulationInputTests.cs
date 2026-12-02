using OpenVJ.Control.Midi;
using OpenVJ.Core.Midi;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// MIDI in (spec §12.6, phase-1 MIDI): one drained stream becomes the matrix's controller and note view. The state is
/// plain preallocated arrays, so a batch is folded in at the frame boundary without allocating, and an address nothing
/// ever wrote stays "not seen" instead of reading as a hard zero.
/// </summary>
public sealed class MidiModulationInputTests
{
    private const double Frame = 1.0 / 60.0;

    [Fact]
    public void ControlChange_SurfacesAsANormalizedController()
    {
        MidiModulationInput input = new();
        input.Apply([Message(MidiKind.ControlChange, channel: 1, number: 74, value: 64)], 0.0);

        Assert.True(input.TryGetController(1, 74, out float value)); // wire channel 1 is address 1
        AssertNear(64.0 / 127.0, value);

        input.Apply([Message(MidiKind.ControlChange, channel: 1, number: 74, value: 127)], Frame);
        Assert.True(input.TryGetController(1, 74, out float top));
        AssertNear(1.0, top); // 7-bit 127 is the top of the 0..1 range the matrix normalizes against
    }

    [Fact]
    public void NoteGate_RisesOnNoteOnAndFallsOnNoteOff()
    {
        MidiModulationInput input = new();
        input.Apply([Message(MidiKind.NoteOn, channel: 1, number: 60, value: 100)], 0.0);
        Assert.True(input.TryGetTrigger(1, out float down, out _));
        AssertNear(1.0, down);

        // A note-on at velocity 0 is a note-off (MIDI 1.0), which is how most pad controllers release.
        input.Apply([Message(MidiKind.NoteOn, channel: 1, number: 60, value: 0)], Frame);
        Assert.True(input.TryGetTrigger(1, out float up, out _));
        AssertNear(0.0, up);

        // An explicit note-off lands on the same gate, and a note on another channel cannot lift it.
        input.Apply([Message(MidiKind.NoteOn, channel: 1, number: 60, value: 100)], Frame);
        input.Apply([Message(MidiKind.NoteOff, channel: 1, number: 60, value: 64)], Frame);
        Assert.True(input.TryGetTrigger(1, out float released, out _));
        AssertNear(0.0, released);

        input.Apply([Message(MidiKind.NoteOn, channel: 2, number: 61, value: 64)], Frame);
        Assert.True(input.TryGetTrigger(1, out float stillUp, out _));
        AssertNear(0.0, stillUp);
    }

    [Fact]
    public void NoteVelocityPulse_DecaysButSurvivesTwoFrames()
    {
        MidiModulationInput input = new(velocityDecayMilliseconds: 120f);
        input.Apply([Message(MidiKind.NoteOn, channel: 1, number: 60, value: 127)], 0.0);
        Assert.True(input.TryGetTrigger(1, out _, out float hit));
        AssertNear(1.0, hit); // the frame that saw the note gets its full velocity

        input.Apply(ReadOnlySpan<MidiMessage>.Empty, Frame);
        Assert.True(input.TryGetTrigger(1, out _, out float first));
        Assert.True(first > 0f && first < 1f, $"expected a decayed pulse, got {first}");

        input.Apply(ReadOnlySpan<MidiMessage>.Empty, Frame);
        Assert.True(input.TryGetTrigger(1, out _, out float second));
        Assert.True(second > 0f, $"the pulse must still be alive after two frames, got {second}");
        Assert.True(second < first, "each frame must decay the pulse further");
    }

    [Fact]
    public void OmniChannel_PicksUpAnyChannelAndTheNewestPulse()
    {
        MidiModulationInput input = new();
        input.Apply(
        [
            Message(MidiKind.ControlChange, channel: 2, number: 74, value: 20),
            Message(MidiKind.ControlChange, channel: 5, number: 74, value: 100),
        ], 0.0);

        Assert.True(input.TryGetController(0, 74, out float omni)); // address 0 reads every channel
        AssertNear(100.0 / 127.0, omni);                            // the last write wins

        // The per-channel read survives alongside the omni mirror.
        Assert.True(input.TryGetController(2, 74, out float channelValue));
        AssertNear(20.0 / 127.0, channelValue);

        input.Apply([Message(MidiKind.NoteOn, channel: 9, number: 36, value: 90)], Frame);
        Assert.True(input.TryGetTrigger(0, out float gate, out float velocity));
        AssertNear(1.0, gate);
        AssertNear(90.0 / 127.0, velocity);

        input.Apply([Message(MidiKind.NoteOn, channel: 1, number: 38, value: 40)], Frame);
        Assert.True(input.TryGetTrigger(0, out _, out float newest));
        AssertNear(40.0 / 127.0, newest); // the newest note-on owns the omni pulse
    }

    [Fact]
    public void ReservedControllers_CarryBendPressureAndProgram()
    {
        MidiModulationInput input = new();
        input.Apply(
        [
            Message(MidiKind.PitchBend, channel: 1, number: 0, value: 8192), // centre
            Message(MidiKind.ChannelPressure, channel: 1, number: 0, value: 64),
            Message(MidiKind.ProgramChange, channel: 1, number: 12, value: 12),
        ], 0.0);

        Assert.True(input.TryGetController(1, MidiModulationInput.PitchBendController, out float bend));
        AssertNear(0.5, bend, 1e-4); // centre is one step of 16384, so 8192/16383 is 0.50003
        Assert.True(input.TryGetController(1, MidiModulationInput.PressureController, out float pressure));
        AssertNear(64.0 / 127.0, pressure);
        Assert.True(input.TryGetController(1, MidiModulationInput.ProgramController, out float program));
        AssertNear(12.0 / 127.0, program);

        // The omni read of a reserved address answers the same way as a CC.
        Assert.True(input.TryGetController(0, MidiModulationInput.PitchBendController, out float omniBend));
        AssertNear(0.5, omniBend, 1e-4);
    }

    [Fact]
    public void UnknownAddressesAndAbsentInputAnswerFalse()
    {
        MidiModulationInput input = new();
        Assert.False(input.TryGetBands(out _));                              // no audio in this view
        Assert.False(input.TryGetController(1, 74, out _));                  // nothing written yet
        Assert.False(input.TryGetTrigger(1, out _, out _));                  // no note seen yet
        Assert.False(input.TryGetTrigger(0, out _, out _));                  // not even through omni

        input.Apply([Message(MidiKind.ControlChange, channel: 3, number: 7, value: 64)], 0.0);
        Assert.False(input.TryGetController(1, 7, out _));                   // a different channel
        Assert.False(input.TryGetController(3, 8, out _));                   // a different control
        Assert.False(input.TryGetController(3, 200, out _));                 // outside every mapped address
        Assert.False(input.TryGetController(16, 7, out _));                  // outside the wire channel range
        Assert.False(input.TryGetTrigger(3, out _, out _));                  // a CC does not open a gate
    }

    [Fact]
    public void EmptyBatchAtZeroTimeChangesNothing()
    {
        MidiModulationInput input = new();
        input.Apply(
        [
            Message(MidiKind.ControlChange, channel: 1, number: 74, value: 64),
            Message(MidiKind.NoteOn, channel: 1, number: 60, value: 100),
        ], 0.0);

        Assert.True(input.TryGetController(1, 74, out float controller));
        Assert.True(input.TryGetTrigger(1, out float gate, out float pulse));

        input.Apply(ReadOnlySpan<MidiMessage>.Empty, 0.0);

        Assert.True(input.TryGetController(1, 74, out float afterController));
        Assert.True(input.TryGetTrigger(1, out float afterGate, out float afterPulse));
        Assert.Equal(controller, afterController);
        Assert.Equal(gate, afterGate);
        Assert.Equal(pulse, afterPulse);
    }

    [Fact]
    public void Apply_AllocatesNothing()
    {
        MidiModulationInput input = new();
        MidiMessage[] batch =
        [
            Message(MidiKind.ControlChange, channel: 1, number: 74, value: 64),
            Message(MidiKind.NoteOn, channel: 1, number: 60, value: 100),
        ];

        for (int i = 0; i < 100; i++)
            input.Apply(batch, Frame); // warm the JIT and the arrays out of the measured window

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            input.Apply(batch, Frame);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void DrainedBatchFromTheAdapterReachesTheView()
    {
        using FakeMidiIn adapter = new();
        adapter.Enqueue(Message(MidiKind.ControlChange, channel: 1, number: 20, value: 100));
        adapter.Enqueue(Message(MidiKind.NoteOn, channel: 1, number: 60, value: 90));

        // What the frame boundary does: drain into a reused buffer, fold the batch in, then let the matrix read it.
        Span<MidiMessage> frame = stackalloc MidiMessage[64];
        int drained = adapter.DrainMessages(frame);
        MidiModulationInput input = new();
        input.Apply(frame[..drained], 0.0);

        Assert.Equal(2, drained);
        Assert.True(input.TryGetController(1, 20, out float value));
        AssertNear(100.0 / 127.0, value);
        Assert.True(input.TryGetTrigger(1, out float gate, out float velocity));
        AssertNear(1.0, gate);
        AssertNear(90.0 / 127.0, velocity);

        Assert.Equal(0, adapter.DrainMessages(frame)); // an empty ring drains nothing
    }

    private static MidiMessage Message(MidiKind kind, int channel, int number, int value)
        => new(0, kind, channel, number, value);

    private static void AssertNear(double expected, double actual, double tolerance = 1e-5)
        => Assert.True(Math.Abs(expected - actual) <= tolerance, $"expected {expected} ± {tolerance}, got {actual}");

    /// <summary>
    /// IMidiIn double: the queue the render loop's pump drains, with no device attached. It holds messages in order so
    /// a test can prove the drain-then-apply path end to end, including "a batch longer than the buffer stays queued".
    /// </summary>
    private sealed class FakeMidiIn : IMidiIn
    {
        private readonly Queue<MidiMessage> _queued = new();

        public void Enqueue(MidiMessage message) => _queued.Enqueue(message);

        public int DrainMessages(Span<MidiMessage> destination)
        {
            int count = Math.Min(_queued.Count, destination.Length);
            for (int i = 0; i < count; i++)
                destination[i] = _queued.Dequeue();

            return count;
        }

        public void Dispose()
        {
            // Nothing to release: the double holds no native handle.
        }
    }
}
