namespace OpenVJ.Control.Transport;

/// <summary>
/// The only time source of the control path (spec §12.4). Every beat position derives from the pair
/// (anchor, current timestamp), never from an accumulated delta, so a dropped frame cannot drift the grid and an
/// offline render with fixed timesteps is reproducible.
/// <para>
/// The anchor lives in one immutable snapshot that commands swap with <see cref="Interlocked.Exchange{T}(ref T, T)"/>,
/// so the UI thread reads a consistent beat while the render thread applies a command, and
/// <see cref="CurrentBeat"/> costs no allocation. There is no timer thread: the render loop calls
/// <see cref="Poll"/> once per frame.
/// </para>
/// </summary>
public sealed class TransportClock : ITransportClock, IDisposable
{
    /// <summary>Slowest accepted tempo: anything below is a wrong number, not a groove.</summary>
    public const double MinBpm = 30.0;

    /// <summary>Fastest accepted tempo.</summary>
    public const double MaxBpm = 300.0;

    /// <summary>Intervals a tap tempo averages over: long enough for human jitter, short enough to track a change.</summary>
    private const int TapWindow = 8;

    /// <summary>
    /// Boundary slack for the beat emitter, in beats. A render clock that lands one tick short of the grid line
    /// still counts as having crossed it; the cursor below only moves forward, so this can never double-fire.
    /// </summary>
    private const double BeatEpsilon = 1e-9;

    private readonly TimeProvider _time;
    private readonly long _origin;
    private readonly int _beatsPerBar;

    private TimeBase _state;

    /// <summary>Render-thread cursor: the next whole beat index <see cref="Poll"/> has still to emit.</summary>
    private long _nextBeat = 1;
    private bool _disposed;

    public TransportClock(TimeProvider time, double bpm = 120.0, int beatsPerBar = 4)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(beatsPerBar, 1);

        _time = time;
        _beatsPerBar = beatsPerBar;
        _origin = time.GetTimestamp();
        double initial = double.IsFinite(bpm) ? Math.Clamp(bpm, MinBpm, MaxBpm) : 120.0;
        // Beat 0 is the grid origin, so the first beat that can be emitted is beat 1.
        _state = new TimeBase(_origin, 0.0, 0.0, initial, TransportSource.Internal, TapTrack.Empty);
    }

    public event Action<BeatEvent>? BeatTriggered;

    public TransportSource Source => Volatile.Read(ref _state).Source;

    public double Bpm => Volatile.Read(ref _state).Bpm;

    public BeatState CurrentBeat => BeatAt(Volatile.Read(ref _state), _time.GetTimestamp());

    public BeatState Poll()
    {
        TimeBase state = Volatile.Read(ref _state);
        BeatState beat = BeatAt(state, _time.GetTimestamp());
        if (_disposed)
            return beat;

        long reached = (long)Math.Floor(beat.ContinuousBeats + BeatEpsilon);
        long next = Interlocked.Read(ref _nextBeat);
        if (reached < next)
            return beat;

        // Whoever wins the claim emits the range, so a second poller (UI plus render thread) never repeats a beat.
        if (Interlocked.CompareExchange(ref _nextBeat, reached + 1, next) != next)
            return beat;

        Action<BeatEvent>? handler = BeatTriggered;
        if (handler is null)
            return beat;

        double secondsPerBeat = state.SecondsPerBeat;
        for (long whole = next; whole <= reached; whole++)
        {
            (long bar, int beatInBar) = Split(whole);
            handler(new BeatEvent(bar, beatInBar, state.AnchorSeconds + (whole - state.AnchorBeat) * secondsPerBeat));
        }

        return beat;
    }

    private readonly object _gate = new();

    public void Tap()
    {
        lock (_gate)
        {
            TimeBase current = Volatile.Read(ref _state);
            long now = _time.GetTimestamp();

            if (!current.Tap.Started)
            {
                // The first tap only starts the grid: there is no interval to average, so the tempo stays untouched.
                Publish(current with
                {
                    AnchorTimestamp = now,
                    AnchorSeconds = SecondsAt(now),
                    AnchorBeat = 0.0,
                    Source = TransportSource.Tap,
                    Tap = new TapTrack(true, now, Array.Empty<double>(), 0.0),
                });
                Interlocked.Exchange(ref _nextBeat, 1);
                return;
            }

            double interval = _time.GetElapsedTime(current.Tap.LastTimestamp, now).TotalSeconds;
            if (!double.IsFinite(interval) || interval <= 0)
                return; // a second tap on the same timestamp carries no interval; averaging it would divide by zero

            TapTrack tap = current.Tap.Record(interval, now);
            Publish(current with
            {
                AnchorTimestamp = now,
                AnchorSeconds = SecondsAt(now),
                // Preserve the position: a new average shifts the grid's speed, never its phase.
                AnchorBeat = PositionAt(current, now),
                Bpm = Math.Clamp(60.0 / tap.AverageInterval, MinBpm, MaxBpm),
                Source = TransportSource.Tap,
                Tap = tap,
            });
        }
    }

    public void SetBpm(double bpm)
    {
        lock (_gate)
        {
            TimeBase current = Volatile.Read(ref _state);
            double clamped = !double.IsFinite(bpm) ? current.Bpm : Math.Clamp(bpm, MinBpm, MaxBpm);
            if (clamped == current.Bpm)
                return;

            long now = _time.GetTimestamp();
            Publish(current with
            {
                AnchorTimestamp = now,
                AnchorSeconds = SecondsAt(now),
                AnchorBeat = PositionAt(current, now), // the beat position survives the tempo change: no phase jump
                Bpm = clamped,
            });
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            TimeBase current = Volatile.Read(ref _state);
            long now = _time.GetTimestamp();
            Publish(current with
            {
                AnchorTimestamp = now,
                AnchorSeconds = SecondsAt(now),
                AnchorBeat = 0.0,
                Tap = TapTrack.Empty, // a restarted grid invalidates the taps that defined the previous one
            });
            Interlocked.Exchange(ref _nextBeat, 1);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        BeatTriggered = null;
    }

    /// <summary>[Query] State at one timestamp; the only place beat arithmetic happens.</summary>
    private BeatState BeatAt(TimeBase state, long timestamp)
    {
        double secondsPerBeat = state.SecondsPerBeat;
        double position = PositionAt(state, timestamp);
        long whole = (long)Math.Floor(position);
        (long bar, int beatInBar) = Split(whole);
        return new BeatState(bar, beatInBar, position - whole, state.Bpm, secondsPerBeat, _beatsPerBar);
    }

    /// <summary>[Query] Continuous beat position at one timestamp, derived from the anchor every call.</summary>
    private double PositionAt(TimeBase state, long timestamp)
        => state.AnchorBeat + _time.GetElapsedTime(state.AnchorTimestamp, timestamp).TotalSeconds / state.SecondsPerBeat;

    /// <summary>[Query] Seconds on the clock timeline, for beat timestamps that lie before the anchor.</summary>
    private double SecondsAt(long timestamp) => _time.GetElapsedTime(_origin, timestamp).TotalSeconds;

    private (long Bar, int BeatInBar) Split(long wholeBeat)
    {
        // Floor division, so a position before bar 0 still lands in a non-negative beat in bar.
        long bar = wholeBeat < 0 ? (wholeBeat - _beatsPerBar + 1) / _beatsPerBar : wholeBeat / _beatsPerBar;
        return (bar, (int)(wholeBeat - bar * _beatsPerBar));
    }

    private void Publish(TimeBase next) => Interlocked.Exchange(ref _state, next);

    /// <summary>
    /// The immutable anchor: beat position <see cref="AnchorBeat"/> sits at <see cref="AnchorTimestamp"/>, whose
    /// position on the clock timeline is <see cref="AnchorSeconds"/>. Commands replace the whole record, so a
    /// reader never observes a half-applied tempo change.
    /// </summary>
    private sealed record TimeBase(
        long AnchorTimestamp,
        double AnchorSeconds,
        double AnchorBeat,
        double Bpm,
        TransportSource Source,
        TapTrack Tap)
    {
        public double SecondsPerBeat => 60.0 / Bpm;
    }

    /// <summary>
    /// Tap history: the last timestamp plus the most recent intervals, kept oldest-first and truncated to
    /// <see cref="TapWindow"/>. The sum travels with them so a tap costs no scan of the frame path.
    /// </summary>
    private sealed record TapTrack(bool Started, long LastTimestamp, double[] Intervals, double Sum)
    {
        public static readonly TapTrack Empty = new(false, 0L, Array.Empty<double>(), 0.0);

        public double AverageInterval => Sum / Intervals.Length;

        public TapTrack Record(double interval, long timestamp)
        {
            int keep = Intervals.Length < TapWindow ? Intervals.Length : TapWindow - 1;
            double[] next = new double[keep + 1];
            Array.Copy(Intervals, Intervals.Length - keep, next, 0, keep);
            next[keep] = interval;

            double sum = 0.0;
            for (int i = 0; i < next.Length; i++)
                sum += next[i];
            return new TapTrack(true, timestamp, next, sum);
        }
    }
}
