using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OpenVJ.Audio;

/// <summary>Desired mix weights for one active stream key, updated cleanly when graphs or crossfader change.</summary>
public readonly record struct AudioOutputSlotSpec(string StreamKey, float OutputGain, float ViewportGain);

/// <summary>
/// Thread-safe, zero-alloc-on-audio-thread 48 kHz stereo IEEE float32 mixer and Output VU meter:
/// keeps a bounded ~170 ms ring buffer per active stream, smooths gain transitions (~8 ms ramp) to avoid clicks,
/// and computes both dB-scaled Output meter levels (independent of viewport mute) and speaker monitor PCM.
/// </summary>
public sealed class AudioOutputMixer
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int RingFrames = 12288; // 256 ms bounded ring per stream (>= 3x lookahead headroom)
    public const float MinMeterDb = -48f;

    private const int RingSamples = RingFrames * Channels;
    private const int OutputTapBytesPerFrame = Channels * sizeof(short);
    private const int OutputTapRingSamples = SampleRate * 2 * Channels; // 2 s bounded take tap at 48 kHz
    private const int GainRampFrames = 384; // 8 ms at 48 kHz
    private const float MeterReleaseTauSeconds = 0.28f;

    private readonly ConcurrentDictionary<string, StreamSlot> _byKey = new(StringComparer.Ordinal);
    private readonly List<StreamSlot> _slots = [];
    private readonly object _routesGate = new();
    private readonly float[] _outAccum = new float[RingSamples];
    private readonly float[] _spkAccum = new float[RingSamples];
    private readonly float[] _slotScratch = new float[RingSamples];
    private readonly short[] _outputTapRing = new short[OutputTapRingSamples];
    private readonly object _outputTapGate = new();
    private volatile StreamSlot[] _renderSnapshot = [];
    private volatile bool _hasOutputRoutes;

    private int _outputTapRead;
    private int _outputTapWrite;
    private int _outputTapCount;
    private volatile bool _outputTapActive;
    private float _targetMasterGain = 1f;
    private float _currentMasterGain = 1f;
    private volatile bool _hardwareMuted;
    private float _smoothedLinearPeak;
    private volatile float _outputMeterLevel; // 0..1 normalized (-48..0 dB)
    private volatile float _outputPeakLinear; // 0..1 raw peak for diagnostics
    private volatile float _outputDb = MinMeterDb;

    /// <summary>[Query] Smoothed normalized Output VU level in [0, 1] mapped over -48..0 dB (ignores viewport mute).</summary>
    public float OutputMeterLevel => _outputMeterLevel;

    /// <summary>[Query] Current Output bus peak in dBFS clamped to [<see cref="MinMeterDb"/>, 0].</summary>
    public float OutputDb => _outputDb;

    /// <summary>[Query] Raw linear peak amplitude of the last Output mix quantum.</summary>
    public float OutputPeakLinear => _outputPeakLinear;

    /// <summary>[Query] True while at least one synced route feeds the Output bus (and therefore a live take).</summary>
    public bool HasOutputRoutes => _hasOutputRoutes;

    /// <summary>[Command] Sets Master viewport volume [0, 1] (quadratic taper <c>v*v</c>) and Master mute cleanly.</summary>
    public void SetMaster(float volume, bool muted)
    {
        float v = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 0f;
        Volatile.Write(ref _targetMasterGain, muted ? 0f : v * v);
    }

    /// <summary>[Command] Silences speaker monitor output cleanly (e.g. during headless offline render passes).</summary>
    public void SetHardwareMuted(bool muted) => _hardwareMuted = muted;

    /// <summary>
    /// [Command] Updates active mix streams and target Output/Viewport gains off the audio render thread.
    /// Existing rings stay open so volume/crossfader moves never clear buffers or click.
    /// </summary>
    public void SyncRoutes(IReadOnlyList<AudioOutputSlotSpec> routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        lock (_routesGate)
        {
            for (int i = 0; i < _slots.Count; i++)
                _slots[i].Marked = false;

            for (int i = 0; i < routes.Count; i++)
            {
                AudioOutputSlotSpec spec = routes[i];
                if (string.IsNullOrWhiteSpace(spec.StreamKey))
                    continue;

                StreamSlot slot = _byKey.GetOrAdd(spec.StreamKey, static key => new StreamSlot(key));
                if (!_slots.Contains(slot))
                    _slots.Add(slot);

                slot.Marked = true;
                slot.SetTargetGains(spec.OutputGain, spec.ViewportGain);
            }

            for (int i = _slots.Count - 1; i >= 0; i--)
            {
                StreamSlot slot = _slots[i];
                if (slot.Marked)
                    continue;

                _slots.RemoveAt(i);
                _byKey.TryRemove(slot.StreamKey, out _);
                slot.Clear();
            }

            _renderSnapshot = _slots.Count == 0 ? [] : _slots.ToArray();
            _hasOutputRoutes = _renderSnapshot.Length > 0;
        }
    }

    /// <summary>[Command] Pushes interleaved 48 kHz stereo float32 PCM into a routed stream ring with zero heap allocs.</summary>
    public void PushPcm(string streamKey, ReadOnlySpan<float> interleavedStereo)
    {
        if (interleavedStereo.IsEmpty || string.IsNullOrEmpty(streamKey))
            return;

        if (_byKey.TryGetValue(streamKey, out StreamSlot? slot))
            slot.Write(interleavedStereo);
    }

    /// <summary>[Command] Clears buffered audio for one stream (e.g. on video pause or seek jump) to prevent stale tails.</summary>
    public void ClearStream(string streamKey)
    {
        if (!string.IsNullOrEmpty(streamKey) && _byKey.TryGetValue(streamKey, out StreamSlot? slot))
            slot.Clear();
    }

    /// <summary>[Command] Arms and clears the Output-bus PCM tap for a live recording take.</summary>
    public void StartOutputTap()
    {
        lock (_outputTapGate)
        {
            _outputTapRead = 0;
            _outputTapWrite = 0;
            _outputTapCount = 0;
            _outputTapActive = true;
        }
    }

    /// <summary>[Command] Disarms the Output-bus PCM tap and drops buffered samples.</summary>
    public void StopOutputTap()
    {
        lock (_outputTapGate)
        {
            _outputTapActive = false;
            _outputTapRead = 0;
            _outputTapWrite = 0;
            _outputTapCount = 0;
        }
    }

    /// <summary>
    /// [Query] Copies buffered Output-bus interleaved stereo int16 PCM (48 kHz) into <paramref name="destination"/>;
    /// returns whole-frame bytes copied, 0 when disarmed or empty. While armed the mixer writes silence when no
    /// route is active, so a take's audio timeline keeps advancing in wall-clock time.
    /// </summary>
    public int ReadOutputPcm(Span<byte> destination)
    {
        if (!_outputTapActive || destination.Length < OutputTapBytesPerFrame)
            return 0;

        int maxFrames = destination.Length / OutputTapBytesPerFrame;
        lock (_outputTapGate)
        {
            if (!_outputTapActive)
                return 0;

            int frames = Math.Min(maxFrames, _outputTapCount / Channels);
            if (frames <= 0)
                return 0;

            int samples = frames * Channels;
            Span<short> dest = MemoryMarshal.Cast<byte, short>(destination[..(samples * sizeof(short))]);
            int first = Math.Min(samples, OutputTapRingSamples - _outputTapRead);
            _outputTapRing.AsSpan(_outputTapRead, first).CopyTo(dest[..first]);
            int remaining = samples - first;
            if (remaining > 0)
                _outputTapRing.AsSpan(0, remaining).CopyTo(dest.Slice(first, remaining));

            _outputTapRead = (_outputTapRead + samples) % OutputTapRingSamples;
            _outputTapCount -= samples;
            return samples * sizeof(short);
        }
    }

    /// <summary>
    /// [Command] Mixes up to <paramref name="frames"/> stereo frames into <paramref name="interleavedStereoOut"/> for
    /// speaker playback while updating Output VU levels. Zero allocations; safe on the real-time WASAPI render thread.
    /// </summary>
    public void RenderMix(Span<float> interleavedStereoOut, int frames)
    {
        if (frames <= 0)
            return;

        int maxFrames = Math.Min(frames, interleavedStereoOut.Length / Channels);
        int offset = 0;
        while (offset < maxFrames)
        {
            int chunk = Math.Min(maxFrames - offset, RingFrames);
            RenderMixChunk(interleavedStereoOut.Slice(offset * Channels, chunk * Channels), chunk);
            offset += chunk;
        }
    }

    private void RenderMixChunk(Span<float> spkDest, int frames)
    {
        int sampleCount = frames * Channels;
        Span<float> outAccum = _outAccum.AsSpan(0, sampleCount);
        Span<float> spkAccum = _spkAccum.AsSpan(0, sampleCount);
        outAccum.Clear();
        spkAccum.Clear();

        float masterTarget = _hardwareMuted ? 0f : Volatile.Read(ref _targetMasterGain);
        float masterCur = _currentMasterGain;
        float masterStep = (masterTarget - masterCur) / Math.Max(frames, GainRampFrames);

        StreamSlot[] slots = _renderSnapshot;
        if (slots.Length == 0)
        {
            WriteOutputTap(outAccum, frames);
            spkDest.Clear();
            _currentMasterGain = AdvanceGain(masterCur, masterTarget, masterStep, frames);
            UpdateMeter(0f, frames);
            return;
        }

        Span<float> scratch = _slotScratch.AsSpan(0, sampleCount);
        for (int s = 0; s < slots.Length; s++)
            slots[s].Accumulate(frames, scratch, outAccum, spkAccum);
        WriteOutputTap(outAccum, frames);

        float blockPeak = 0f;
        for (int f = 0; f < frames; f++)
        {
            masterCur = StepToward(masterCur, masterTarget, masterStep);
            int idx = f * Channels;

            float peak = MathF.Max(MathF.Abs(outAccum[idx]), MathF.Abs(outAccum[idx + 1]));
            if (peak > blockPeak)
                blockPeak = peak;

            spkDest[idx] = SoftClip(spkAccum[idx] * masterCur);
            spkDest[idx + 1] = SoftClip(spkAccum[idx + 1] * masterCur);
        }

        _currentMasterGain = masterCur;
        UpdateMeter(MathF.Min(blockPeak, 1f), frames);
    }

    private void UpdateMeter(float blockPeak, int frames)
    {
        _outputPeakLinear = blockPeak;
        double dt = frames / (double)SampleRate;
        float release = MathF.Exp((float)(-dt / MeterReleaseTauSeconds));
        _smoothedLinearPeak = blockPeak >= _smoothedLinearPeak
            ? blockPeak
            : _smoothedLinearPeak * release;

        float db = _smoothedLinearPeak <= 1e-5f
            ? MinMeterDb
            : Math.Clamp(20f * MathF.Log10(_smoothedLinearPeak), MinMeterDb, 0f);
        _outputDb = db;
        _outputMeterLevel = Math.Clamp((db - MinMeterDb) / -MinMeterDb, 0f, 1f);
    }

    private static float StepToward(float current, float target, float signedStep)
    {
        if (MathF.Abs(target - current) <= MathF.Abs(signedStep))
            return target;
        return current + signedStep;
    }

    private static float AdvanceGain(float current, float target, float signedStep, int frames)
    {
        float next = current + signedStep * frames;
        return signedStep >= 0f ? MathF.Min(next, target) : MathF.Max(next, target);
    }

    private void WriteOutputTap(ReadOnlySpan<float> output, int frames)
    {
        if (!_outputTapActive)
            return;

        int sampleCount = frames * Channels;
        lock (_outputTapGate)
        {
            if (!_outputTapActive)
                return;

            int overflow = (_outputTapCount + sampleCount) - OutputTapRingSamples;
            if (overflow > 0)
            {
                int drop = Math.Min(overflow, _outputTapCount);
                _outputTapRead = (_outputTapRead + drop) % OutputTapRingSamples;
                _outputTapCount -= drop;
            }

            int first = Math.Min(sampleCount, OutputTapRingSamples - _outputTapWrite);
            ConvertOutputToPcm16(output[..first], _outputTapRing.AsSpan(_outputTapWrite, first));
            int remaining = sampleCount - first;
            if (remaining > 0)
                ConvertOutputToPcm16(output.Slice(first, remaining), _outputTapRing.AsSpan(0, remaining));

            _outputTapWrite = (_outputTapWrite + sampleCount) % OutputTapRingSamples;
            _outputTapCount += sampleCount;
        }
    }

    private static void ConvertOutputToPcm16(ReadOnlySpan<float> source, Span<short> destination)
    {
        for (int i = 0; i < destination.Length; i++)
            destination[i] = (short)Math.Clamp(MathF.Round(SoftClip(source[i]) * 32768f), short.MinValue, short.MaxValue);
    }

    private static float SoftClip(float sample)
    {
        if (sample is >= -1f and <= 1f)
            return sample;
        return MathF.Tanh(sample);
    }

    private sealed class StreamSlot(string streamKey)
    {
        private readonly float[] _ring = new float[RingSamples];
        private readonly object _ringGate = new();
        private int _readIndex;
        private int _writeIndex;
        private int _count;

        private float _targetOutGain;
        private float _currentOutGain;

        private float _targetViewportGain;
        private float _currentViewportGain;

        public string StreamKey { get; } = streamKey;
        public bool Marked { get; set; }

        public void SetTargetGains(float outputGain, float viewportGain)
        {
            Volatile.Write(ref _targetOutGain, Math.Clamp(outputGain, 0f, 1f));
            Volatile.Write(ref _targetViewportGain, Math.Clamp(viewportGain, 0f, 1f));
        }

        public void Write(ReadOnlySpan<float> interleaved)
        {
            lock (_ringGate)
            {
                if (interleaved.Length >= RingSamples)
                {
                    ReadOnlySpan<float> tail = interleaved.Slice(interleaved.Length - RingSamples, RingSamples);
                    tail.CopyTo(_ring);
                    _readIndex = 0;
                    _writeIndex = 0;
                    _count = RingSamples;
                    return;
                }

                int overflow = (_count + interleaved.Length) - RingSamples;
                if (overflow > 0)
                {
                    // Align dropped samples cleanly to stereo frames so L/R never swap.
                    int drop = overflow + (overflow & 1);
                    drop = Math.Min(drop, _count);
                    _readIndex = (_readIndex + drop) % RingSamples;
                    _count -= drop;
                }

                int firstPart = Math.Min(interleaved.Length, RingSamples - _writeIndex);
                interleaved.Slice(0, firstPart).CopyTo(_ring.AsSpan(_writeIndex, firstPart));
                int remaining = interleaved.Length - firstPart;
                if (remaining > 0)
                    interleaved.Slice(firstPart).CopyTo(_ring.AsSpan(0, remaining));

                _writeIndex = (_writeIndex + interleaved.Length) % RingSamples;
                _count += interleaved.Length;
            }
        }

        public void Clear()
        {
            lock (_ringGate)
            {
                _readIndex = 0;
                _writeIndex = 0;
                _count = 0;
            }
        }

        public void Accumulate(int frames, Span<float> scratch, Span<float> outAccum, Span<float> spkAccum)
        {
            int samplesToRead;
            lock (_ringGate)
            {
                int available = _count - (_count & 1);
                samplesToRead = Math.Min(frames * Channels, available);
                if (samplesToRead > 0)
                {
                    int firstPart = Math.Min(samplesToRead, RingSamples - _readIndex);
                    _ring.AsSpan(_readIndex, firstPart).CopyTo(scratch.Slice(0, firstPart));
                    int remaining = samplesToRead - firstPart;
                    if (remaining > 0)
                        _ring.AsSpan(0, remaining).CopyTo(scratch.Slice(firstPart, remaining));

                    _readIndex = (_readIndex + samplesToRead) % RingSamples;
                    _count -= samplesToRead;
                }
            }

            if (samplesToRead < frames * Channels)
                scratch.Slice(samplesToRead, frames * Channels - samplesToRead).Clear();

            float tOut = Volatile.Read(ref _targetOutGain);
            float tSpk = Volatile.Read(ref _targetViewportGain);
            int ramp = Math.Max(frames, GainRampFrames);
            float stepOut = (tOut - _currentOutGain) / ramp;
            float stepSpk = (tSpk - _currentViewportGain) / ramp;
            float curOut = _currentOutGain;
            float curSpk = _currentViewportGain;

            for (int f = 0; f < frames; f++)
            {
                curOut = StepToward(curOut, tOut, stepOut);
                curSpk = StepToward(curSpk, tSpk, stepSpk);
                int idx = f * Channels;
                float l = scratch[idx];
                float r = scratch[idx + 1];
                outAccum[idx] += l * curOut;
                outAccum[idx + 1] += r * curOut;
                spkAccum[idx] += l * curSpk;
                spkAccum[idx + 1] += r * curSpk;
            }

            _currentOutGain = curOut;
            _currentViewportGain = curSpk;
        }
    }
}
