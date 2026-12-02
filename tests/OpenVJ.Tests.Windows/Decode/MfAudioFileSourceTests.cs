using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Decode;
using OpenVJ.Platform.Win.Encode;
using Xunit;
using Xunit.Abstractions;

namespace OpenVJ.Tests.Decode;

/// <summary>
/// File audio decode guard (plan Task 5): a 48 kHz/16-bit/stereo WAV must come back as one second of PCM-16 stereo
/// with non-decreasing timestamps, and a file with no audio track (a real video-only MP4 or plain garbage) must
/// return false, never throw, so an import degrades to video only instead of failing.
/// </summary>
public sealed class MfAudioFileSourceTests
{
    private const int SampleRate = 48_000;
    private const int ByteRate = SampleRate * 4; // stereo 16-bit
    private const int Block20Ms = ByteRate / 50;
    private const int VideoWidth = 64;
    private const int VideoHeight = 64;
    private const int VideoFps = 30;
    private const int VideoFrames = 10;

    private readonly ITestOutputHelper _output;

    public MfAudioFileSourceTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void TryOpen_WavFile_DecodesOneSecondOfPcm16Stereo()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = TempPath(".wav");
        MfAudioFileSource? source = null;
        try
        {
            WriteWav(path, seconds: 1);

            Assert.True(MfAudioFileSource.TryOpen(path, out source));
            MfAudioFileSource decoder = source!;
            using (decoder)
            {
                Assert.Equal(new AudioTrackOptions(48_000, 2, 16), decoder.Format);

                long totalBytes = 0;
                long blocks = 0;
                long previous = -1;
                while (decoder.TryRead(out ReadOnlyMemory<byte> pcm, out long timestamp))
                {
                    totalBytes += pcm.Length;
                    blocks++;
                    Assert.True(previous < 0 || timestamp >= previous,
                        $"timestamp {timestamp} went backwards from {previous}");
                    if (previous < 0)
                        Assert.InRange(timestamp, 0, 200_000); // the first block lands at the file start
                    previous = timestamp;
                }

                _output.WriteLine(
                    $"[audio] decoded {totalBytes} bytes in {blocks} blocks = {totalBytes / (double)ByteRate:F4}s");
                Assert.InRange(totalBytes, ByteRate - Block20Ms, ByteRate + Block20Ms);
            }
        }
        finally
        {
            source?.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public void TryOpen_VideoOnlyMp4_ReturnsFalseWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = TempPath(".mp4");
        MfH264SinkWriter? writer = null;
        try
        {
            writer = new MfH264SinkWriter(path, VideoWidth, VideoHeight, VideoFps);
            writer.Start();
            byte[] frame = new byte[VideoWidth * VideoHeight * 4];
            for (int offset = 3; offset < frame.Length; offset += 4)
                frame[offset] = 0xFF; // opaque black RGB32
            for (int i = 0; i < VideoFrames; i++)
                writer.WriteFrame(frame, VideoWidth * 4, MfH264SinkWriter.TimestampHns(i, VideoFps));
            writer.Stop();

            Assert.Equal(VideoFrames, writer.FramesWritten);
            Assert.Null(writer.FinalizeFailure);

            Assert.False(MfAudioFileSource.TryOpen(path, out MfAudioFileSource? source));
            Assert.Null(source);
        }
        finally
        {
            writer?.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public void TryOpen_GarbageFile_ReturnsFalseWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = TempPath(".mp4");
        try
        {
            File.WriteAllBytes(path, [0x00, 0x01, 0x02, 0x03, 0xFE, 0xFF, 0x10, 0x20]);

            Assert.False(MfAudioFileSource.TryOpen(path, out MfAudioFileSource? source));
            Assert.Null(source);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void WriteWav(string path, int seconds)
    {
        int dataBytes = ByteRate * seconds;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);          // PCM fmt chunk size
        writer.Write((short)1);    // PCM
        writer.Write((short)2);    // stereo
        writer.Write(SampleRate);
        writer.Write(ByteRate);
        writer.Write((short)4);    // block align
        writer.Write((short)16);   // bits per sample
        writer.Write("data"u8);
        writer.Write(dataBytes);

        for (int frame = 0; frame < SampleRate * seconds; frame++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * 440 * frame / SampleRate) * 8_192);
            writer.Write(value);
            writer.Write(value);
        }
    }

    private static string TempPath(string extension)
        => Path.Combine(Path.GetTempPath(), $"openvj-file-audio-{Guid.NewGuid():N}{extension}");
}
