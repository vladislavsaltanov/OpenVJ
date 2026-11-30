using System.Runtime.InteropServices;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>Device mix format reduced to what the PCM conversions need, read once per start.</summary>
internal readonly record struct MixFormat(int SampleRate, int Channels, int BytesPerSample, bool IsFloat, float ChannelScale);

/// <summary>
/// Two seconds of interleaved stereo int16 at the device rate, fed by <see cref="WasapiLoopbackSource"/> from the
/// same packets the analyzer sees and drained by the record path. One lock: the capture thread writes, the render
/// thread reads. A full ring drops the oldest bytes, so the newest audio survives and the tap never throws into
/// the capture thread.
/// </summary>
internal sealed class PcmTap
{
    private const int BytesPerFrame = 4; // stereo int16
    private const int CapacitySeconds = 2;

    private readonly byte[] _ring;
    private readonly object _gate = new();
    private int _read;
    private int _count;

    public PcmTap(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        SampleRate = sampleRate;
        _ring = new byte[sampleRate * BytesPerFrame * CapacitySeconds];
    }

    public int SampleRate { get; }

    /// <summary>Appends <paramref name="pcm"/>; when the ring overflows, the oldest bytes are dropped.</summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_gate)
        {
            if (pcm.Length >= _ring.Length)
            {
                // One block larger than the ring keeps only its newest tail.
                _read = 0;
                _count = _ring.Length;
                pcm[^_ring.Length..].CopyTo(_ring);
                return;
            }

            int overflow = _count + pcm.Length - _ring.Length;
            if (overflow > 0)
            {
                _read = (_read + overflow) % _ring.Length;
                _count -= overflow;
            }

            int write = (_read + _count) % _ring.Length;
            int first = Math.Min(pcm.Length, _ring.Length - write);
            pcm[..first].CopyTo(_ring.AsSpan(write));
            pcm[first..].CopyTo(_ring);
            _count += pcm.Length;
        }
    }

    /// <summary>Copies the oldest buffered bytes and consumes them; returns the byte count, 0 when empty.</summary>
    public int Read(Span<byte> destination)
    {
        lock (_gate)
        {
            int copied = Math.Min(destination.Length, _count);
            if (copied == 0)
                return 0;

            int first = Math.Min(copied, _ring.Length - _read);
            _ring.AsSpan(_read, first).CopyTo(destination);
            _ring.AsSpan(0, copied - first).CopyTo(destination[first..]);
            _read = (_read + copied) % _ring.Length;
            _count -= copied;
            return copied;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _read = 0;
            _count = 0;
        }
    }

    /// <summary>
    /// Converts <paramref name="frames"/> device-layout frames to interleaved stereo int16: mono is duplicated,
    /// two or more channels take channels 0/1, and float or int16 samples are clamped to [-32768, 32767].
    /// </summary>
    public static void Downmix(ReadOnlySpan<byte> interleaved, int frames, in MixFormat format, Span<byte> stereo16)
    {
        int channels = format.Channels;
        Span<short> output = MemoryMarshal.Cast<byte, short>(stereo16);

        if (!format.IsFloat)
        {
            if (channels == 2)
            {
                interleaved[..(frames * BytesPerFrame)].CopyTo(stereo16);
                return;
            }

            ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(interleaved);
            for (int frame = 0; frame < frames; frame++)
            {
                int start = frame * channels;
                short left = samples[start];
                output[frame * 2] = left;
                output[frame * 2 + 1] = channels == 1 ? left : samples[start + 1];
            }

            return;
        }

        ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(interleaved);
        for (int frame = 0; frame < frames; frame++)
        {
            int start = frame * channels;
            short left = ToPcm16(floats[start]);
            output[frame * 2] = left;
            output[frame * 2 + 1] = channels == 1 ? left : ToPcm16(floats[start + 1]);
        }
    }

    private static short ToPcm16(float value)
        => (short)Math.Clamp(MathF.Round(value * 32768f), short.MinValue, short.MaxValue);
}
