using OpenVJ.Control.Transport;
using OpenVJ.Core.Modulation;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Resolves every bound <see cref="ModSource"/> into one normalized <c>0..1</c> value per source for the current
/// frame (spec phase-1 modulation v2). Values are cached by <see cref="FrameContext.FrameIndex"/>, so N routes
/// reading the same source pay for one evaluation, and every route of one frame sees an identical phase: the result
/// is a pure function of the timeline and the probe input, never of the frame cadence.
/// <para>
/// Runs on the render thread. <see cref="Bind"/> replaces the source table between frames (the arrays are allocated
/// there, never here); the frame path allocates nothing, uses no LINQ and no dictionary, and never throws. A source
/// that cannot produce — no <see cref="Input"/>, no analyzer, no controller — is published as not-valid, and its
/// routes are skipped instead of contributing a stale value.
/// </para>
/// </summary>
public sealed class SourceResolver
{
    /// <summary>
    /// Ceiling for the cycle count handed to <c>Math.Floor</c>. A free-running clock times a fast rate can leave
    /// <see cref="long"/> range; clamping keeps the cast from wrapping to a negative cycle index.
    /// </summary>
    private const double MaxCycleCount = 1e15;

    private readonly ITransportClock _clock;

    private ModSource[] _sources = Array.Empty<ModSource>();
    private float[] _values = Array.Empty<float>();
    private bool[] _valid = Array.Empty<bool>();

    /// <summary>Raw band of the previous resolved frame, per source: audio one-shot edge detection.</summary>
    private float[] _previousBand = Array.Empty<float>();

    private long _resolvedFrame = -1;
    private BeatState _beat;
    private IModulationInput? _input;

    public SourceResolver(ITransportClock clock)
        => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    /// <summary>
    /// [Command] Audio bands and MIDI values; set between frames from any thread, null means "no probe connected".
    /// Read once per frame through a volatile read, so a probe swapped mid-frame is never observed half-way.
    /// </summary>
    public IModulationInput? Input
    {
        get => Volatile.Read(ref _input);
        set => Volatile.Write(ref _input, value);
    }

    /// <summary>[Query] The bound sources in index order, as the preset writer stores them.</summary>
    public IReadOnlyList<ModSource> Sources => Volatile.Read(ref _sources);

    /// <summary>[Query] Normalized <c>0..1</c> value per source for the frame resolved last; index order matches <see cref="Sources"/>.</summary>
    public ReadOnlySpan<float> Values => _values;

    /// <summary>[Query] Whether that source produced a value this frame; a false entry silences its routes.</summary>
    public ReadOnlySpan<bool> Validity => _valid;

    /// <summary>
    /// [Command] Replaces the source table between frames. Definitions are sanitised here — a NaN rate, threshold or
    /// band index is a preset/editor bug, and the frame path must not inherit it — so the render thread reads plain
    /// numbers only.
    /// </summary>
    public void Bind(IReadOnlyList<ModSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        int count = sources.Count;
        ModSource[] bound = new ModSource[count];
        for (int i = 0; i < count; i++)
            bound[i] = Sanitize(sources[i]);

        _values = new float[count];
        _valid = new bool[count];
        _previousBand = new float[count];
        Volatile.Write(ref _sources, bound);
        _resolvedFrame = -1;
    }

    /// <summary>
    /// [Query] Fills <see cref="Values"/>/<see cref="Validity"/> for <paramref name="ctx"/>, once per frame index.
    /// Called from the frame path by the first node that has routes; a frame with no routed node resolves nothing,
    /// which is also why the audio one-shot state advances only on frames that actually read it.
    /// </summary>
    public void Resolve(in FrameContext ctx)
    {
        if (ctx.FrameIndex == _resolvedFrame)
            return;

        _resolvedFrame = ctx.FrameIndex;

        ModSource[] sources = _sources;
        if (sources.Length == 0)
            return;

        // One clock read per frame: every source and every route of this frame shares the same beat.
        _beat = _clock.CurrentBeat;
        IModulationInput? input = Input;
        for (int i = 0; i < sources.Length; i++)
            _valid[i] = ResolveOne(sources[i], i, in ctx, input);
    }

    /// <summary>Resolves one source in place; false means "contributed nothing this frame".</summary>
    private bool ResolveOne(ModSource source, int index, in FrameContext ctx, IModulationInput? input)
        => source.Kind switch
        {
            ModSourceKind.Lfo => ResolveLfo(source, index, in ctx),
            ModSourceKind.Random => ResolveRandom(source, index, in ctx),
            ModSourceKind.Audio => ResolveAudio(source, index, input),
            ModSourceKind.Midi => ResolveMidi(source, index, input),
            _ => false, // an unknown kind is silence, never an exception on the frame path
        };

    private bool ResolveLfo(ModSource source, int index, in FrameContext ctx)
    {
        SplitCycles(Cycles(source, in ctx), out long cycleIndex, out double phase);
        // Lfo is -1..1; the pipeline is normalized 0..1 for every kind, so the routes share one rule.
        _values[index] = (float)((Lfo.Evaluate(source.Shape, phase, cycleIndex) + 1.0) * 0.5);
        return true;
    }

    private bool ResolveRandom(ModSource source, int index, in FrameContext ctx)
    {
        SplitCycles(Cycles(source, in ctx), out long cycleIndex, out double phase);
        _values[index] = source.Random switch
        {
            RandomMode.Smooth => (float)Interpolate(
                Hash01(cycleIndex, source.Seed), Hash01(cycleIndex + 1, source.Seed), phase),
            RandomMode.Trigger => (float)(Hash01(cycleIndex, source.Seed) * (1.0 - phase)),
            _ => (float)Hash01(cycleIndex, source.Seed),
        };
        return true;
    }

    /// <summary>
    /// Band energy, gated by <see cref="ModSource.Threshold"/> so a quiet room does not wobble the look. The value
    /// arrives already enveloped (<c>AttackMs</c>/<c>ReleaseMs</c> are the analysis side's) and normalized 0..1 by
    /// the probe; here it is only gated and renormalized to the band's remaining <c>0..1</c> travel.
    /// </summary>
    private bool ResolveAudio(ModSource source, int index, IModulationInput? input)
    {
        if (input is null)
            return false;
        if (!input.TryGetBands(out ReadOnlySpan<float> bands))
            return false;

        // A band index the analyzer does not publish is silence, not a read past the span.
        float raw = (uint)source.Band < (uint)bands.Length ? bands[source.Band] : 0f;
        raw = Unit(raw);

        float previous = _previousBand[index];
        _previousBand[index] = raw; // advanced once per resolved frame, so a re-rendered frame cannot double-fire

        if (source.TriggerOnly)
        {
            // A one-shot: exactly one full frame on an upward crossing of the threshold, zero everywhere else.
            _values[index] = raw >= source.Threshold && previous < source.Threshold ? 1f : 0f;
            return true;
        }

        float span = 1f - source.Threshold;
        _values[index] = raw < source.Threshold || span <= 0f ? 0f : (raw - source.Threshold) / span;
        return true;
    }

    private bool ResolveMidi(ModSource source, int index, IModulationInput? input)
    {
        if (input is null)
            return false;

        switch (source.Midi)
        {
            case MidiMode.NoteGate:
                if (!input.TryGetTrigger(source.MidiChannel, out float gate, out _))
                    return false;
                _values[index] = Unit(gate);
                return true;
            case MidiMode.NoteVelocity:
                if (!input.TryGetTrigger(source.MidiChannel, out _, out float velocity))
                    return false;
                _values[index] = Unit(velocity);
                return true;
            default:
                if (!input.TryGetController(source.MidiChannel, source.MidiController, out float controller))
                    return false;
                _values[index] = Unit(controller);
                return true;
        }
    }

    /// <summary>[Query] Continuous cycle count of a source: beats when tempo-synced, seconds otherwise.</summary>
    private double Cycles(ModSource source, in FrameContext ctx)
        => (source.TempoSynced ? _beat.ContinuousBeats : ctx.TimeSeconds) * source.RateHz;

    /// <summary>[Query] Integer cycle and its phase in <c>[0, 1)</c>; a non-finite count reads as time zero.</summary>
    private static void SplitCycles(double cycles, out long cycleIndex, out double phase)
    {
        if (!double.IsFinite(cycles))
        {
            cycleIndex = 0;
            phase = 0.0;
            return;
        }

        double bounded = Math.Clamp(cycles, -MaxCycleCount, MaxCycleCount);
        double edge = Math.Floor(bounded);
        cycleIndex = (long)edge;
        phase = bounded - edge;
    }

    /// <summary>
    /// [Query] splitmix64 of the cycle index with the seed folded in, mapped to <c>[0, 1)</c>: a stateless hash, so a
    /// re-render of the same timeline at another frame cadence produces the same values.
    /// </summary>
    private static double Hash01(long cycleIndex, int seed)
    {
        ulong z = unchecked((ulong)cycleIndex + ((ulong)(uint)seed * 0x9E3779B97F4A7C15UL));
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;
        // The top 53 bits are the mantissa width, so the conversion to double is exact and stays below 1.
        return (z >> 11) * (1.0 / 9007199254740992.0);
    }

    private static double Interpolate(double from, double to, double phase) => from + (to - from) * phase;

    /// <summary>[Query] Clamps a probe value into <c>0..1</c>; a NaN read is silence rather than a poisoned uniform.</summary>
    private static float Unit(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    /// <summary>
    /// [Query] A source with every frame-path argument made safe: rate, threshold and MIDI numbers are plain finite
    /// values. A null entry becomes an inert source, so indices stay aligned with the preset's list.
    /// </summary>
    private static ModSource Sanitize(ModSource? source)
    {
        if (source is null)
            return Inert;

        double rate = double.IsFinite(source.RateHz) ? source.RateHz : 0.0;
        float threshold = float.IsFinite(source.Threshold) ? Math.Clamp(source.Threshold, 0f, 1f) : 0f;
        int band = Math.Max(source.Band, 0);
        int channel = Math.Max(source.MidiChannel, 0);
        int controller = Math.Max(source.MidiController, 0);

        return rate == source.RateHz && threshold == source.Threshold && band == source.Band
            && channel == source.MidiChannel && controller == source.MidiController
            ? source
            : source with
            {
                RateHz = rate,
                Threshold = threshold,
                Band = band,
                MidiChannel = channel,
                MidiController = controller,
            };
    }

    /// <summary>Placeholder for a null source entry: it resolves to a constant and no route can address it.</summary>
    private static ModSource Inert { get; } = new(string.Empty, ModSourceKind.Lfo, string.Empty);
}
