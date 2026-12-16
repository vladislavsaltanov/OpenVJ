namespace OpenVJ.Audio;

/// <summary>
/// Spectral modulation source of §13: 48 kHz mono float in, 13 log bands 20 Hz..16 kHz out as 0..1 levels.
/// A 2048-point Hann window advances by 512 samples per analysis frame, the magnitude spectrum folds into the
/// band ranges, and every band keeps its own attack/release envelope plus a sliding-peak normaliser — the band's
/// own peak, not the overall loudness, which is what stops the bass band "breathing" with the mix.
/// Threading: one producer (<see cref="Push"/> from the capture thread) and any number of readers of
/// <see cref="Bands"/>/<see cref="Peak"/>/<see cref="Frames"/>. Readers may observe a frame boundary mid-read;
/// every published value is already clamped to 0..1, so a torn frame stays in range. <see cref="Reset"/> is a
/// producer-side command (call it while capture is stopped).
/// Allocation: none after construction — the ring, window, transform scratch, band sums and envelopes are all
/// preallocated, so the steady state is a pure arithmetic loop.
/// </summary>
public sealed class SpectrumAnalyzer
{
    /// <summary>Analysis rate from spec §13.</summary>
    public const int DefaultSampleRate = 48000;

    /// <summary>Hann window length from spec §13.</summary>
    public const int DefaultWindowSize = 2048;

    /// <summary>Hop between analysis frames from spec §13: 10.7 ms of fresh audio per frame.</summary>
    public const int DefaultHopSize = 512;

    /// <summary>Band count from spec §13.</summary>
    public const int BandCount = BandLayout.BandCount;

    /// <summary>Shortest configurable attack of §13.</summary>
    public const float MinimumAttackMilliseconds = 5f;

    /// <summary>Longest configurable attack of §13.</summary>
    public const float MaximumAttackMilliseconds = 50f;

    /// <summary>Shortest configurable release of §13.</summary>
    public const float MinimumReleaseMilliseconds = 100f;

    /// <summary>Longest configurable release of §13.</summary>
    public const float MaximumReleaseMilliseconds = 500f;

    /// <summary>Sliding-peak fall time: slow enough to hold a groove, fast enough to follow a breakdown.</summary>
    public const float DefaultPeakReleaseMilliseconds = 2000f;

    // Bands below this magnitude stay at 0 instead of amplifying the noise floor to full scale.
    private const float SilenceFloor = 1e-4f;
    // A peak above the sustained reference must persist this many analysis hops (~170 ms) before becoming
    // the reference: short hits clamp their own bands at 1 but never duck the following steady signal.
    private const int PeakQualifyHops = 16;
    private const float PeakJumpRatio = 1.25f;
    private const float SilenceSettleLevel = 0.003f;
    // Reference offset of the A-weighting curve in dB (IEC 61672 defines 0 dB at 1 kHz plus this offset).
    private const double AWeightingOffset = 1.2589254117941673;

    private readonly int _sampleRate;
    private readonly int _windowSize;
    private readonly int _hopSize;
    private readonly int _ringMask;
    private readonly BandLayout _layout;
    private readonly Fft _fft;
    private readonly float[] _hann;
    private readonly float[] _ring;
    private readonly float[] _real;
    private readonly float[] _imaginary;
    private readonly float[] _binWeight;
    private readonly float[] _bandEnergy = new float[BandCount];
    private readonly float[] _envelope = new float[BandCount];
    private readonly float[] _bands = new float[BandCount];
    private readonly BeatDetector _beatDetector;
    private readonly float _attackCoefficient;
    private readonly float _releaseCoefficient;
    private readonly float _peakDecay;

    // One sustained sliding peak for the whole spectrum, not one per band: a per-band peak divides noise by
    // itself and reports every band (leakage included) as full scale. Transient hits are only promoted to the
    // sustained reference after PeakQualifyHops.
    private float _spectrumPeakHold;
    private float _spectrumPeakCandidate;
    private int _spectrumPeakCandidateHops;
    private float _spectrumStartupPeak;
    private float _broadbandEnvelope;
    private float _broadbandPeakHold;
    private float _broadbandPeakCandidate;
    private int _broadbandPeakCandidateHops;
    private float _broadbandStartupPeak;
    private float _peak;
    private int _write;
    private int _sinceHop;
    private int _warmup;
    private int _silentSamples;
    private bool _idleDecayed;
    private long _frames;

    /// <param name="sampleRate">Input rate in hertz; every pushed block is assumed to be at this rate.</param>
    /// <param name="windowSize">Hann window length (power of two); 2048 per spec §13.</param>
    /// <param name="hopSize">Samples between analysis frames; 512 per spec §13.</param>
    /// <param name="attackMilliseconds">Envelope attack, 5..50 ms.</param>
    /// <param name="releaseMilliseconds">Envelope release, 100..500 ms.</param>
    /// <param name="peakReleaseMilliseconds">Fall time of the sliding spectrum peak that every band is scaled by.</param>
    public SpectrumAnalyzer(
        int sampleRate = DefaultSampleRate,
        int windowSize = DefaultWindowSize,
        int hopSize = DefaultHopSize,
        float attackMilliseconds = 10f,
        float releaseMilliseconds = 180f,
        float peakReleaseMilliseconds = DefaultPeakReleaseMilliseconds)
    {
        if (windowSize < 64 || (windowSize & (windowSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(windowSize), windowSize, "The window must be a power of two of at least 64.");
        if (hopSize < 1 || hopSize > windowSize)
            throw new ArgumentOutOfRangeException(nameof(hopSize), hopSize, "The hop must be in 1..windowSize.");
        if (!(attackMilliseconds is >= MinimumAttackMilliseconds and <= MaximumAttackMilliseconds))
            throw new ArgumentOutOfRangeException(nameof(attackMilliseconds), attackMilliseconds, "Attack must be 5..50 ms (§13).");
        if (!(releaseMilliseconds is >= MinimumReleaseMilliseconds and <= MaximumReleaseMilliseconds))
            throw new ArgumentOutOfRangeException(nameof(releaseMilliseconds), releaseMilliseconds, "Release must be 100..500 ms (§13).");
        if (!float.IsFinite(peakReleaseMilliseconds) || peakReleaseMilliseconds <= 0f)
            throw new ArgumentOutOfRangeException(nameof(peakReleaseMilliseconds), peakReleaseMilliseconds, "The peak release must be positive.");

        _sampleRate = sampleRate;
        _windowSize = windowSize;
        _hopSize = hopSize;
        _ringMask = windowSize - 1;
        _layout = new BandLayout(sampleRate, windowSize);
        _fft = new Fft(windowSize);

        // Periodic Hann: the window is applied to a sliding frame, so the periodic form (division by N, not
        // N - 1) is the one whose spectrum matches the sample-rate bin grid.
        _hann = new float[windowSize];
        for (int index = 0; index < windowSize; index++)
            _hann[index] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * index / windowSize));

        _ring = new float[windowSize];
        _real = new float[windowSize];
        _imaginary = new float[windowSize];
        _binWeight = BuildBinWeights(sampleRate, windowSize, _layout.BinCount);

        float frameSeconds = hopSize / (float)sampleRate;
        _attackCoefficient = SmoothingCoefficient(attackMilliseconds / 1000f, frameSeconds);
        _releaseCoefficient = SmoothingCoefficient(releaseMilliseconds / 1000f, frameSeconds);
        _peakDecay = MathF.Exp(-frameSeconds / (peakReleaseMilliseconds / 1000f));
        _beatDetector = new BeatDetector(frameSeconds);
    }

    /// <summary>[Query] Input rate the band edges and windows were derived for.</summary>
    public int SampleRate => _sampleRate;

    /// <summary>[Query] Hann window length.</summary>
    public int WindowSize => _windowSize;

    /// <summary>[Query] Samples between analysis frames.</summary>
    public int HopSize => _hopSize;

    /// <summary>[Query] Band edges for the visualiser and for callers that label a band.</summary>
    public BandLayout Layout => _layout;

    /// <summary>
    /// [Query] The 13 band levels, 0..1, A-weighted and peak-normalised. The span points at the live frame:
    /// copy it if it has to outlive the call.
    /// </summary>
    public ReadOnlySpan<float> Bands => _bands;

    /// <summary>
    /// [Query] Overall level 0..1: the A-weighted broadband energy through the same envelope and sliding-peak
    /// normaliser as the bands, for "any energy" mappings that should not pick a band.
    /// </summary>
    public float Peak => Volatile.Read(ref _peak);

    /// <summary>[Query] Analysis frames produced since construction or the last <see cref="Reset"/>.</summary>
    public long Frames => Volatile.Read(ref _frames);

    /// <summary>[Query] Decaying beat pulse in [0, 1], refreshed on every detected beat (beat tracker output).</summary>
    public float BeatPulse => _beatDetector.Pulse;

    /// <summary>[Query] Beat phase in [0, 1): 0 on a detected beat, advancing toward the next one.</summary>
    public float BeatPhase => _beatDetector.Phase;

    /// <summary>[Query] Detected tempo in BPM, or 0 until the beat tracker locks.</summary>
    public float BeatBpm => _beatDetector.Bpm;

    /// <summary>[Query] Detected tempo mapped linearly from 60..200 BPM into 0..1 for direct modulation.</summary>
    public float BeatTempoNormalized => _beatDetector.NormalizedTempo;

    /// <summary>[Query] Confidence of the current tempo estimate in [0, 1].</summary>
    public float BeatConfidence => _beatDetector.Confidence;

    /// <summary>[Query] Strength of the most recent detected beat in [0, 1].</summary>
    public float BeatStrength => _beatDetector.Strength;

    /// <summary>[Query] Count of detected beats since construction or the last <see cref="Reset"/>.</summary>
    public long BeatCount => _beatDetector.BeatCount;

    /// <summary>
    /// [Command] Consumes any block length: samples land in a ring, and a frame is analysed every
    /// <see cref="HopSize"/> samples once a full window exists. Non-finite samples are dropped to silence so one
    /// broken device cannot latch the envelopes at NaN. No allocation at any block size.
    /// </summary>
    public void Push(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
            return;

        float[] ring = _ring;
        int mask = _ringMask;
        int windowSize = _windowSize;
        int hopSize = _hopSize;
        int write = _write;
        int sinceHop = _sinceHop;
        int warmup = _warmup;
        int silent = _silentSamples;

        for (int index = 0; index < samples.Length; index++)
        {
            float sample = samples[index];
            float clean = float.IsFinite(sample) ? sample : 0f;
            ring[write] = clean;
            if (clean == 0f)
            {
                if (silent < windowSize)
                    silent++;
            }
            else
            {
                silent = 0;
            }
            write = (write + 1) & mask;

            // The first window is gated: a freshly reset ring is zero-padded, and publishing that window would
            // show up as a broadband click in every band.
            if (warmup < windowSize)
            {
                warmup++;
                continue;
            }

            if (++sinceHop < hopSize)
                continue;

            sinceHop = 0;
            _write = write;
            AnalyzeFrame();
        }

        _write = write;
        _sinceHop = sinceHop;
        _warmup = warmup;
        _silentSamples = silent;
        _idleDecayed = false;
    }

    /// <summary>
    /// [Command] Pushes <paramref name="sampleCount"/> zero samples without allocating so envelopes and peak
    /// holds decay smoothly toward zero when a capture endpoint or paused video produces no packets.
    /// </summary>
    public void PushSilence(int sampleCount)
    {
        if (sampleCount <= 0)
            return;

        // Bound work per call to ~1 window + 32 hops so long pauses decay smoothly in bounded time without
        // blocking the caller thread.
        int capped = Math.Min(sampleCount, _windowSize + (_hopSize * 32));
        float[] ring = _ring;
        int mask = _ringMask;
        int windowSize = _windowSize;
        int hopSize = _hopSize;
        int write = _write;
        int sinceHop = _sinceHop;
        int warmup = _warmup;
        int silent = _silentSamples;

        for (int index = 0; index < capped; index++)
        {
            ring[write] = 0f;
            if (silent < windowSize)
                silent++;
            write = (write + 1) & mask;

            if (warmup < windowSize)
            {
                warmup++;
                continue;
            }

            if (++sinceHop < hopSize)
                continue;

            sinceHop = 0;
            _write = write;
            AnalyzeFrame();
        }

        _write = write;
        _sinceHop = sinceHop;
        _warmup = warmup;
        _silentSamples = silent;
        _idleDecayed = false;
    }

    /// <summary>
    /// [Command] Advances silent decay by <paramref name="elapsedSeconds"/> when no audio packets arrive
    /// (idle WASAPI loopback or paused video file). No-op until at least one analysis frame was produced,
    /// and O(1) once the decayed signal has settled to silence (avoids running FFTs on silence forever).
    /// </summary>
    public void AdvanceIdle(double elapsedSeconds)
    {
        if (Frames <= 0 || !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0d || _idleDecayed)
            return;

        if (CanSettleToSilence())
        {
            SnapToSilence();
            return;
        }

        int samples = (int)Math.Clamp(Math.Round(elapsedSeconds * _sampleRate), 0d, _sampleRate * 0.5);
        PushSilence(samples);
    }

    private bool CanSettleToSilence()
    {
        if (_silentSamples < _windowSize || _beatDetector.Pulse > 1e-3f)
            return false;
        if (Volatile.Read(ref _peak) > SilenceSettleLevel)
            return false;
        for (int i = 0; i < _bands.Length; i++)
        {
            if (_bands[i] > SilenceSettleLevel)
                return false;
        }

        return true;
    }

    private void SnapToSilence()
    {
        Array.Clear(_bandEnergy);
        Array.Clear(_envelope);
        Array.Clear(_bands);
        _spectrumPeakHold = 0f;
        _spectrumPeakCandidate = 0f;
        _spectrumPeakCandidateHops = 0;
        _spectrumStartupPeak = 0f;
        _broadbandEnvelope = 0f;
        _broadbandPeakHold = 0f;
        _broadbandPeakCandidate = 0f;
        _broadbandPeakCandidateHops = 0;
        _broadbandStartupPeak = 0f;
        Volatile.Write(ref _peak, 0f);
        _idleDecayed = true;
    }

    /// <summary>
    /// [Command] Drops the ring, the envelopes, the sliding peaks and the frame counter, so a source switch
    /// (live loopback to a decoded file track, §10.3) restarts from silence instead of inheriting the old level.
    /// </summary>
    public void Reset()
    {
        Array.Clear(_ring);
        Array.Clear(_bandEnergy);
        Array.Clear(_envelope);
        Array.Clear(_bands);

        _spectrumPeakHold = 0f;
        _spectrumPeakCandidate = 0f;
        _spectrumPeakCandidateHops = 0;
        _spectrumStartupPeak = 0f;
        _broadbandEnvelope = 0f;
        _broadbandPeakHold = 0f;
        _broadbandPeakCandidate = 0f;
        _broadbandPeakCandidateHops = 0;
        _broadbandStartupPeak = 0f;
        Volatile.Write(ref _peak, 0f);
        _write = 0;
        _sinceHop = 0;
        _warmup = 0;
        _silentSamples = 0;
        _idleDecayed = false;
        _beatDetector.Reset();
        Interlocked.Exchange(ref _frames, 0);
    }

    // [Command] One analysis frame. The newest window in the ring starts at the write cursor: the cursor
    // advanced past the newest sample, so it points at the oldest one.
    private void AnalyzeFrame()
    {
        float[] ring = _ring;
        float[] real = _real;
        float[] imaginary = _imaginary;
        float[] hann = _hann;
        int mask = _ringMask;
        int write = _write;

        for (int index = 0; index < _windowSize; index++)
        {
            real[index] = ring[(write + index) & mask] * hann[index];
            imaginary[index] = 0f;
        }

        _fft.Forward(real, imaginary);
        Fold(real, imaginary);
        _beatDetector.Process(_bandEnergy);
        Advance();
        Interlocked.Increment(ref _frames);
    }

    // [Query] Magnitude spectrum -> band energies. Only bins 0..Nyquist are visited: a real input mirrors the
    // upper half. Energy is the band mean rather than the sum, so wide high bands do not read hotter than the
    // narrow bass bands before normalisation.
    private void Fold(float[] real, float[] imaginary)
    {
        int binCount = _layout.BinCount;
        float[] weight = _binWeight;
        for (int bin = 0; bin < binCount; bin++)
        {
            float value = MathF.Sqrt(real[bin] * real[bin] + imaginary[bin] * imaginary[bin]) * weight[bin];
            real[bin] = value;
        }

        ReadOnlySpan<int> firstBin = _layout.FirstBin;
        ReadOnlySpan<int> binsPerBand = _layout.BinsPerBand;
        for (int band = 0; band < BandCount; band++)
        {
            int count = binsPerBand[band];
            if (count == 0)
            {
                _bandEnergy[band] = 0f; // band narrower than the bin spacing: reported as silence
                continue;
            }

            int start = firstBin[band];
            int end = start + count;
            float sum = 0f;
            for (int bin = start; bin < end; bin++)
                sum += real[bin];

            _bandEnergy[band] = sum / count;
        }
    }

    // [Command] Envelope and sliding-peak step for every band, then for the broadband level.
    private void Advance()
    {
        float broadband = 0f;
        float loudest = 0f;
        for (int band = 0; band < BandCount; band++)
        {
            float target = _bandEnergy[band];
            broadband += target;
            if (target > loudest)
                loudest = target;
        }

        // Hold the recent sustained loudest band; brief hits spike only their own clamped bands instead of
        // raising the normaliser and ducking everything after the hit.
        float peak = TrackPeakReference(
            ref _spectrumPeakHold, ref _spectrumPeakCandidate, ref _spectrumPeakCandidateHops,
            ref _spectrumStartupPeak, loudest);
        float scale = 1f / MathF.Max(peak, SilenceFloor);

        for (int band = 0; band < BandCount; band++)
            AdvanceBand(band, scale);

        AdvanceBroadband(broadband);
    }

    // Sustained peak reference: a rise larger than PeakJumpRatio must survive PeakQualifyHops before it
    // replaces the reference; while no reference exists yet the current frame scales the bands so envelope
    // attacks stay observable, and a decaying startup peak covers short bursts followed by silence.
    private float TrackPeakReference(
        ref float hold, ref float candidate, ref int candidateHops, ref float startupPeak, float loudest)
    {
        if (hold <= SilenceFloor)
        {
            if (loudest <= 0f)
            {
                startupPeak *= _peakDecay;
                return MathF.Max(startupPeak, SilenceFloor);
            }

            startupPeak = loudest;
            if (candidate <= 0f || loudest < candidate * 0.5f)
            {
                candidate = loudest;
                candidateHops = 1;
            }
            else
            {
                if (loudest > candidate)
                    candidate = loudest;
                candidateHops++;
            }

            if (candidateHops >= PeakQualifyHops)
            {
                hold = loudest;
                candidate = 0f;
                candidateHops = 0;
                startupPeak = 0f;
            }

            return MathF.Max(loudest, SilenceFloor);
        }

        startupPeak = 0f;
        float decayed = hold * _peakDecay;
        if (loudest > decayed)
        {
            if (loudest > decayed * PeakJumpRatio)
            {
                if (candidate <= 0f || loudest < candidate * 0.5f)
                {
                    candidate = loudest;
                    candidateHops = 1;
                }
                else
                {
                    if (loudest > candidate)
                        candidate = loudest;
                    candidateHops++;
                }

                if (candidateHops >= PeakQualifyHops)
                {
                    hold = loudest;
                    candidate = 0f;
                    candidateHops = 0;
                }
                else
                {
                    hold = decayed;
                }
            }
            else
            {
                hold = loudest;
                candidate = 0f;
                candidateHops = 0;
            }
        }
        else
        {
            hold = decayed;
            if (candidate > 0f && loudest < candidate * 0.5f)
            {
                candidate = 0f;
                candidateHops = 0;
            }
        }

        if (hold <= SilenceFloor)
            hold = 0f;
        return MathF.Max(hold, SilenceFloor);
    }

    // [Command] One band's envelope step, scaled by the shared spectrum peak: leakage between bands stays near 0
    // instead of being normalised up to full scale by its own peak.
    private void AdvanceBand(int band, float scale)
    {
        float target = _bandEnergy[band];
        float envelope = _envelope[band];
        float coefficient = target > envelope ? _attackCoefficient : _releaseCoefficient;
        envelope += (target - envelope) * coefficient;
        _envelope[band] = envelope;

        _bands[band] = Math.Clamp(envelope * scale, 0f, 1f);
    }

    private void AdvanceBroadband(float target)
    {
        float coefficient = target > _broadbandEnvelope ? _attackCoefficient : _releaseCoefficient;
        _broadbandEnvelope += (target - _broadbandEnvelope) * coefficient;

        float peak = TrackPeakReference(
            ref _broadbandPeakHold, ref _broadbandPeakCandidate, ref _broadbandPeakCandidateHops,
            ref _broadbandStartupPeak, target);

        Volatile.Write(ref _peak, Math.Clamp(_broadbandEnvelope / MathF.Max(peak, SilenceFloor), 0f, 1f));
    }

    // [Query] A-weighting gain per bin, IEC 61672 formula plus its reference offset, evaluated once. The
    // per-band constant would cancel in the sliding-peak normaliser anyway; what this shapes is which partials
    // inside a band count, so a 50 Hz rumble does not weigh as much as 2 kHz.
    private static float[] BuildBinWeights(int sampleRate, int windowSize, int binCount)
    {
        float[] weights = new float[binCount];
        for (int bin = 0; bin < binCount; bin++)
            weights[bin] = (float)AWeightingGain((double)bin * sampleRate / windowSize);

        return weights;
    }

    private static double AWeightingGain(double frequency)
    {
        if (frequency <= 0.0)
            return 0.0; // DC carries no pitch information

        const double lowPole = 20.6;
        const double midPole = 107.7;
        const double highPole = 737.9;
        const double topPole = 12194.0;

        double square = frequency * frequency;
        double numerator = topPole * topPole * square * square;
        double denominator = (square + lowPole * lowPole)
            * Math.Sqrt((square + midPole * midPole) * (square + highPole * highPole))
            * (square + topPole * topPole);

        return numerator / denominator * AWeightingOffset;
    }

    // [Query] One-pole coefficient for a frame cadence: the envelope covers 63 % of a step inside the configured
    // time constant. A hop longer than the constant (5 ms attack over a 10.7 ms hop) saturates at 1, never overshoots.
    private static float SmoothingCoefficient(float timeConstantSeconds, float frameSeconds)
    {
        if (timeConstantSeconds <= 0f)
            return 1f;

        return MathF.Min(1f, 1f - MathF.Exp(-frameSeconds / timeConstantSeconds));
    }
}
