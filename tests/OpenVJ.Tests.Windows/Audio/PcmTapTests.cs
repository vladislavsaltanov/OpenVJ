using System.Runtime.InteropServices;
using OpenVJ.Platform.Win.Audio;
using Xunit;

namespace OpenVJ.Tests.Audio;

/// <summary>
/// Headless guard for the record-path PCM tap (plan Task 2): the device mix layout becomes stereo int16 on the
/// capture thread and a full ring keeps the newest audio instead of failing the take. The tap is internal, so these
/// tests exercise the same helpers <see cref="WasapiLoopbackSource"/> calls.
/// </summary>
public sealed class PcmTapTests
{
    private const int RingSampleRate = 10; // two seconds of stereo int16 = 80 bytes, small enough to wrap by hand
    private const int RingBytes = RingSampleRate * 4 * 2;

    [Fact]
    public void Downmix_FloatStereo_ConvertsChannelsToInt16()
    {
        byte[] input = BytesOf(0.5f, -0.5f, 0.25f, -0.25f);
        byte[] output = new byte[8];

        PcmTap.Downmix(input, frames: 2, new MixFormat(48_000, 2, 4, IsFloat: true, 0.5f), output);

        short[] pcm = Shorts(output);
        Assert.Equal(new short[] { 16_384, -16_384, 8_192, -8_192 }, pcm);
    }

    [Fact]
    public void Downmix_FloatMono_DuplicatesIntoBothChannels()
    {
        byte[] input = BytesOf(0.5f, -0.25f);
        byte[] output = new byte[8];

        PcmTap.Downmix(input, frames: 2, new MixFormat(48_000, 1, 4, IsFloat: true, 1f), output);

        Assert.Equal(new short[] { 16_384, 16_384, -8_192, -8_192 }, Shorts(output));
    }

    [Fact]
    public void Downmix_FloatOutOfRange_ClampsToInt16Bounds()
    {
        byte[] input = BytesOf(4f, -4f, 1.5f, -1.5f);
        byte[] output = new byte[8];

        PcmTap.Downmix(input, frames: 2, new MixFormat(48_000, 2, 4, IsFloat: true, 0.5f), output);

        Assert.Equal(new short[] { short.MaxValue, short.MinValue, short.MaxValue, short.MinValue }, Shorts(output));
    }

    [Fact]
    public void Downmix_Int16Stereo_PassesThroughUnchanged()
    {
        short[] source = [1, -2, 300, -400];
        byte[] input = MemoryMarshal.AsBytes(source.AsSpan()).ToArray();
        byte[] output = new byte[input.Length];

        PcmTap.Downmix(input, frames: 2, new MixFormat(48_000, 2, 2, IsFloat: false, 0.5f), output);

        Assert.Equal(input, output);
    }

    [Fact]
    public void Read_AfterWraparound_ReturnsBytesInWriteOrder()
    {
        var tap = new PcmTap(RingSampleRate);
        tap.Write(Ramp(0, 60));
        Assert.Equal(40, tap.Read(new byte[40]));
        tap.Write(Ramp(60, 60)); // wraps: the last 40 bytes land at the start of the ring

        byte[] output = new byte[RingBytes];
        Assert.Equal(RingBytes, tap.Read(output));
        Assert.Equal(Ramp(40, RingBytes), output);
    }

    [Fact]
    public void Write_Overflow_DropsTheOldestBytes()
    {
        var tap = new PcmTap(RingSampleRate);

        tap.Write(Ramp(0, 100)); // larger than the ring: only the newest 80 bytes survive
        byte[] first = new byte[RingBytes];
        Assert.Equal(RingBytes, tap.Read(first));
        Assert.Equal(Ramp(20, RingBytes), first);

        tap.Write(Ramp(0, RingBytes));
        tap.Write(Ramp(RingBytes, 16)); // 16 bytes overflow the full ring
        byte[] second = new byte[RingBytes];
        Assert.Equal(RingBytes, tap.Read(second));
        Assert.Equal(Ramp(16, RingBytes), second);
    }

    [Fact]
    public void Reset_DiscardsBufferedPcm()
    {
        var tap = new PcmTap(RingSampleRate);
        tap.Write(Ramp(0, 40));

        tap.Reset();

        Assert.Equal(0, tap.Read(new byte[RingBytes]));
    }

    [Fact]
    public void Read_WhenEmpty_ReturnsZero()
        => Assert.Equal(0, new PcmTap(RingSampleRate).Read(new byte[4]));

    private static byte[] BytesOf(params float[] samples) => MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();

    private static short[] Shorts(byte[] bytes) => MemoryMarshal.Cast<byte, short>(bytes).ToArray();

    private static byte[] Ramp(int start, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)(start + i);
        return bytes;
    }
}
