using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Transport;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Transport clock (spec §12.4): the phase must be a pure function of the timestamp, a slow frame must emit every
/// missed beat, and tap tempo must converge on a human grid instead of oscillating.
/// </summary>
public sealed class TransportClockTests
{
    [Fact]
    public void CurrentBeat_IsPureInTheTimestamp()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);

        BeatState atZero = clock.CurrentBeat;
        Assert.Equal(TransportSource.Internal, clock.Source);
        Assert.Equal(0L, atZero.Bar);
        Assert.Equal(0, atZero.BeatInBar);
        Assert.Equal(0.0, atZero.BeatPhase, 9);
        Assert.Equal(120.0, atZero.Bpm, 9);
        Assert.Equal(0.5, atZero.SecondsPerBeat, 9);
        Assert.Equal(4, atZero.BeatsPerBar);
        Assert.Equal(0.0, atZero.ContinuousBeats, 9);

        time.Advance(TimeSpan.FromMilliseconds(500)); // one beat at 120 BPM

        BeatState atOne = clock.CurrentBeat;
        Assert.Equal(1, atOne.BeatInBar);
        Assert.Equal(0.0, atOne.BeatPhase, 9);
        Assert.Equal(1.0, atOne.ContinuousBeats, 9);
        Assert.Equal(atOne, clock.CurrentBeat); // the same timestamp yields the same state

        time.Advance(TimeSpan.FromMilliseconds(750)); // two and a half beats in total

        BeatState atTwoAndAHalf = clock.CurrentBeat;
        Assert.Equal(0L, atTwoAndAHalf.Bar);
        Assert.Equal(2, atTwoAndAHalf.BeatInBar);
        Assert.Equal(0.5, atTwoAndAHalf.BeatPhase, 9);
        Assert.Equal(2.5, atTwoAndAHalf.ContinuousBeats, 9);
    }

    [Fact]
    public void Poll_ThreeBeatJump_EmitsEveryCrossedBeat()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        List<BeatEvent> events = [];
        clock.BeatTriggered += events.Add;

        time.Advance(TimeSpan.FromMilliseconds(1500)); // three beats at 120 BPM

        BeatState beat = clock.Poll();

        Assert.Equal(3.0, beat.ContinuousBeats, 9);
        Assert.Equal(3, events.Count); // a slow frame reports all three, not one
        Assert.All(events, e => Assert.Equal(0L, e.Bar));
        Assert.Equal(new[] { 1, 2, 3 }, events.Select(e => e.BeatInBar));
        Assert.Equal(0.5, events[0].TimestampSeconds, 9); // beats land where they happened, not when polled
        Assert.Equal(1.0, events[1].TimestampSeconds, 9);
        Assert.Equal(1.5, events[2].TimestampSeconds, 9);

        clock.Poll();
        Assert.Equal(3, events.Count); // a beat is never emitted twice
    }

    [Fact]
    public void Tap_FiveHundredMillisecondIntervals_ConvergeTo120()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 90.0);

        clock.Tap(); // the first tap only anchors the grid
        Assert.Equal(90.0, clock.Bpm, 9);
        Assert.Equal(TransportSource.Tap, clock.Source);

        for (int i = 0; i < 5; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(500));
            clock.Tap();
        }

        Assert.Equal(120.0, clock.Bpm, 1); // ±0.05 BPM, far inside the required ±0.5
    }

    [Fact]
    public void Tap_SingleTap_OnlyAnchorsThePhase()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 90.0);
        time.Advance(TimeSpan.FromMilliseconds(420)); // the grid had moved before the first tap

        clock.Tap();

        Assert.Equal(90.0, clock.Bpm, 9); // no interval yet, so the tempo is untouched
        Assert.Equal(TransportSource.Tap, clock.Source);
        Assert.Equal(0.0, clock.CurrentBeat.ContinuousBeats, 9);
    }

    [Fact]
    public void Tap_JitteredIntervals_StayNearTheAverage()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 90.0);
        clock.Tap();

        for (int i = 0; i < 8; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(i % 2 == 0 ? 480 : 520));
            clock.Tap();
        }

        Assert.True(Math.Abs(clock.Bpm - 120.0) <= 5.0, $"jittered taps landed on {clock.Bpm} BPM");
    }

    [Fact]
    public void SetBpm_ClampsToTheSupportedRange()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);

        clock.SetBpm(0);
        Assert.Equal(TransportClock.MinBpm, clock.Bpm, 9);

        clock.SetBpm(10_000);
        Assert.Equal(TransportClock.MaxBpm, clock.Bpm, 9);

        clock.SetBpm(double.NaN); // a NaN fader leaves the tempo alone instead of poisoning the grid
        Assert.Equal(TransportClock.MaxBpm, clock.Bpm, 9);
    }

    [Fact]
    public void SetBpm_KeepsTheCurrentBeatPosition()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        time.Advance(TimeSpan.FromMilliseconds(1250)); // two and a half beats at 120 BPM
        double before = clock.CurrentBeat.ContinuousBeats;

        clock.SetBpm(180.0);

        double after = clock.CurrentBeat.ContinuousBeats;
        Assert.Equal(180.0, clock.Bpm, 9);
        Assert.True(Math.Abs(after - before) <= 1e-9, $"phase jumped from {before} to {after}");
        Assert.Equal(2.5, after, 9);
    }

    [Fact]
    public void Start_ReAnchorsAtBeatZero()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        List<BeatEvent> events = [];
        clock.BeatTriggered += events.Add;

        time.Advance(TimeSpan.FromMilliseconds(1000)); // two beats passed before the restart
        clock.Poll();
        Assert.Equal(2, events.Count);

        clock.Start();
        Assert.Equal(0.0, clock.CurrentBeat.ContinuousBeats, 9);

        events.Clear();
        time.Advance(TimeSpan.FromMilliseconds(500));
        clock.Poll();

        BeatEvent restarted = Assert.Single(events); // the new grid counts from beat 1 again
        Assert.Equal(1, restarted.BeatInBar);
    }
}
