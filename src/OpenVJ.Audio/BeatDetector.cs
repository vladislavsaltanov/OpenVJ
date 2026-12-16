namespace OpenVJ.Audio;

/// <summary>
/// Lightweight real-time beat tracker fed by the analyzer's per-frame band magnitudes. Positive spectral flux across
/// the 12 log bands drives an adaptive onset gate; accepted onsets are folded into a tempo estimate and a beat gate
/// that rejects sub-beat subdivisions. Exposes a decaying pulse, beat phase, BPM, confidence and strength as lock-free
/// snapshots for the render thread. Zero allocation after construction.
/// </summary>
internal sealed class BeatDetector
{
    private const int BandCount = BandLayout.BandCount;
    private const float MinTempoBpm = 55f;
    private const float MaxTempoBpm = 210f;
    private const float NormalizedTempoMinBpm = 60f;
    private const float NormalizedTempoMaxBpm = 200f;
    private const float PulseDecaySeconds = 0.14f;
    private const float EnergySmoothingSeconds = 0.55f;
    private const float FluxSmoothingSeconds = 0.65f;
    private const float MinOnsetIntervalSeconds = 0.11f;
    private const float BeatGateFraction = 0.65f;
    private const float MinFluxFloor = 0.12f;

    private readonly float[] _previousBands = new float[BandCount];
    private readonly float _hopSeconds;
    private readonly float _energySmoothing;
    private readonly float _fluxSmoothing;
    private readonly float _pulseDecay;

    private double _time;
    private float _energyAverage;
    private float _fluxAverage;
    private float _previousFlux;
    private double _lastOnsetTime = -1;
    private double _lastBeatTime = -1;
    private float _tempoBpm;
    private float _confidence;
    private long _beatCount;

    private volatile float _pulse;
    private volatile float _phase;
    private volatile float _bpm;
    private volatile float _publishedConfidence;
    private volatile float _strength;

    public BeatDetector(float hopSeconds)
    {
        _hopSeconds = Math.Max(hopSeconds, 0.001f);
        _energySmoothing = 1f - MathF.Exp(-_hopSeconds / EnergySmoothingSeconds);
        _fluxSmoothing = 1f - MathF.Exp(-_hopSeconds / FluxSmoothingSeconds);
        _pulseDecay = MathF.Exp(-_hopSeconds / PulseDecaySeconds);
    }

    public float Pulse => _pulse;

    /// <summary>Beat phase in [0, 1): 0 right on a detected beat, advancing toward the next beat.</summary>
    public float Phase => _phase;

    public float Bpm => _bpm;

    public float Confidence => _publishedConfidence;

    public float Strength => _strength;

    public long BeatCount => Volatile.Read(ref _beatCount);

    /// <summary>[Query] Tempo mapped linearly from 60..200 BPM into 0..1 for direct parameter modulation.</summary>
    public float NormalizedTempo
    {
        get
        {
            float bpm = _bpm;
            if (bpm <= 0f)
                return 0f;
            return Math.Clamp((bpm - NormalizedTempoMinBpm) / (NormalizedTempoMaxBpm - NormalizedTempoMinBpm), 0f, 1f);
        }
    }

    public void Process(ReadOnlySpan<float> bandEnergies)
    {
        _time += _hopSeconds;

        float totalEnergy = 0f;
        float positiveFlux = 0f;
        int count = Math.Min(bandEnergies.Length, BandCount);
        for (int i = 0; i < count; i++)
        {
            float energy = bandEnergies[i];
            if (!float.IsFinite(energy) || energy < 0f)
                energy = 0f;
            totalEnergy += energy;
            float delta = energy - _previousBands[i];
            if (delta > 0f)
                positiveFlux += delta;
            _previousBands[i] = energy;
        }

        float meanEnergy = count > 0 ? totalEnergy / count : 0f;
        _energyAverage += (meanEnergy - _energyAverage) * _energySmoothing;
        float flux = count > 0
            ? positiveFlux / count / MathF.Max(_energyAverage, 1e-6f)
            : 0f;
        if (!float.IsFinite(flux))
            flux = 0f;

        float threshold = _fluxAverage * 1.8f + MinFluxFloor;
        bool rising = flux > _previousFlux;
        bool onset = flux > threshold
            && rising
            && (_lastOnsetTime < 0 || _time - _lastOnsetTime >= MinOnsetIntervalSeconds);

        if (onset)
        {
            float strength = Math.Clamp((flux - threshold) / MathF.Max(threshold, 0.25f), 0f, 1f);
            AcceptOnset(strength);
        }

        _fluxAverage += (flux - _fluxAverage) * _fluxSmoothing;
        _previousFlux = flux;

        _pulse *= _pulseDecay;
        if (_pulse < 0.0005f)
            _pulse = 0f;

        float beatInterval = _tempoBpm > 1f ? 60f / _tempoBpm : 0f;
        if (_beatCount > 0 && beatInterval > 0f && _lastBeatTime >= 0)
        {
            double elapsed = _time - _lastBeatTime;
            float phase = (float)(elapsed / beatInterval);
            phase -= MathF.Floor(phase);
            _phase = phase;
        }
        else
        {
            _phase = 0f;
        }

        // No beats for a while: let tempo confidence decay while keeping the last pulse/metronome readable.
        if (_lastBeatTime >= 0 && _time - _lastBeatTime > 2.5)
            _confidence = MathF.Max(0f, _confidence - _hopSeconds * 0.15f);

        _bpm = _tempoBpm;
        _publishedConfidence = _confidence;
    }

    private void AcceptOnset(float strength)
    {
        bool haveInterval = false;
        float candidateBpm = 0f;
        if (_lastOnsetTime >= 0)
        {
            float dt = (float)(_time - _lastOnsetTime);
            if (dt >= 0.22f && dt <= 1.6f)
            {
                candidateBpm = 60f / dt;
                while (candidateBpm < MinTempoBpm)
                    candidateBpm *= 2f;
                while (candidateBpm > MaxTempoBpm)
                    candidateBpm *= 0.5f;
                haveInterval = true;
            }
        }

        if (haveInterval)
        {
            if (_tempoBpm <= 1f)
            {
                _tempoBpm = candidateBpm;
                _confidence = 0.25f;
            }
            else
            {
                float relative = MathF.Abs(candidateBpm - _tempoBpm) / _tempoBpm;
                if (relative < 0.08f)
                {
                    _tempoBpm += (candidateBpm - _tempoBpm) * 0.25f;
                    _confidence = MathF.Min(1f, _confidence + 0.12f);
                }
                else if (relative < 0.2f)
                {
                    _tempoBpm += (candidateBpm - _tempoBpm) * 0.08f;
                    _confidence = MathF.Max(0.05f, _confidence - 0.02f);
                }
                else
                {
                    _tempoBpm += (candidateBpm - _tempoBpm) * 0.02f;
                    _confidence = MathF.Max(0.05f, _confidence - 0.05f);
                }
            }
        }

        _lastOnsetTime = _time;

        bool isBeat;
        if (_beatCount == 0 || _tempoBpm <= 1f)
        {
            isBeat = true;
        }
        else
        {
            float beatInterval = 60f / _tempoBpm;
            float sinceBeat = (float)(_time - _lastBeatTime);
            isBeat = sinceBeat >= beatInterval * BeatGateFraction;
        }

        if (!isBeat)
            return;

        _lastBeatTime = _time;
        _pulse = 1f;
        _phase = 0f;
        _strength = strength;
        Interlocked.Increment(ref _beatCount);
    }

    public void Reset()
    {
        Array.Clear(_previousBands);
        _time = 0;
        _energyAverage = 0f;
        _fluxAverage = 0f;
        _previousFlux = 0f;
        _lastOnsetTime = -1;
        _lastBeatTime = -1;
        _tempoBpm = 0f;
        _confidence = 0f;
        _beatCount = 0;
        _pulse = 0f;
        _phase = 0f;
        _bpm = 0f;
        _publishedConfidence = 0f;
        _strength = 0f;
    }
}
