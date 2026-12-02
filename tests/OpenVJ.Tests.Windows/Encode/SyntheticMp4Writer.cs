using System.Buffers.Binary;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Encode;
using Xunit;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// Shared helper for creating self-contained synthetic H.264/AAC MP4 clips in Windows integration tests
/// so CI runs do not depend on gitignored local media files.
/// </summary>
internal static class SyntheticMp4Writer
{
    private const int AudioSampleRate = 48_000;
    private const int AudioChunkMs = 20;
    private const int AudioChunksPerSecond = 1000 / AudioChunkMs;
    private const int AudioChunkBytes = AudioSampleRate / AudioChunksPerSecond * 4; // 48 kHz stereo 16-bit
    private const long AudioChunkDurationHns = AudioChunkMs * 10_000L;

    /// <summary>
    /// [Command] Encodes a synthetic MP4 file and fully finalizes and disposes the writer before returning
    /// so downstream Media Foundation readers can open the file immediately.
    /// </summary>
    public static void CreateMp4(
        string path,
        int width,
        int height,
        int fps,
        int frameCount,
        int audioSeconds = 0,
        float audioAmplitude = 0.5f)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
        ArgumentOutOfRangeException.ThrowIfNegative(audioSeconds);

        using MfH264SinkWriter writer = new(
            path,
            width,
            height,
            fps,
            audio: audioSeconds > 0 ? AudioTrackOptions.Default : null);

        writer.Start();
        WriteAnimatedVideo(writer, width, height, fps, frameCount);
        if (audioSeconds > 0)
            WriteSineAudio(writer, audioSeconds, audioAmplitude);
        writer.Stop();

        Assert.Equal(frameCount, writer.FramesWritten);
        Assert.Equal(0, writer.WriteFailures);
        Assert.Null(writer.FinalizeFailure);
        if (audioSeconds > 0)
        {
            Assert.True(writer.AudioSamplesWritten > 0,
                $"Expected AAC samples written, got failure: {writer.AudioConfigurationFailure ?? "none"}");
            Assert.Equal(0, writer.AudioWriteFailures);
        }
    }

    /// <summary>
    /// [Command] Feeds <paramref name="frameCount"/> non-black animated BGRA32 frames into <paramref name="writer"/>
    /// with a moving high-contrast bar so decode and scaling tests observe distinct pixels per frame.
    /// </summary>
    public static void WriteAnimatedVideo(MfH264SinkWriter writer, int width, int height, int fps, int frameCount)
    {
        ArgumentNullException.ThrowIfNull(writer);
        byte[] frame = new byte[width * height * 4];
        int barWidth = Math.Max(16, width / 8);

        for (int i = 0; i < frameCount; i++)
        {
            int barX = (i * Math.Max(4, width / Math.Max(1, frameCount))) % width;
            byte shift = (byte)((i * 9) & 0xFF);

            for (int y = 0; y < height; y++)
            {
                bool topHalf = y < height / 2;
                int rowOffset = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    bool inBar = ((x - barX + width) % width) < barWidth;
                    int px = rowOffset + x * 4;
                    if (inBar)
                    {
                        frame[px] = 0xF0;     // B
                        frame[px + 1] = 0xF0; // G
                        frame[px + 2] = 0x20; // R
                    }
                    else if (x < width / 2)
                    {
                        frame[px] = topHalf ? (byte)0x30 : (byte)0xB0;
                        frame[px + 1] = (byte)(0x80 + (shift >> 2));
                        frame[px + 2] = topHalf ? (byte)0xE0 : (byte)0x40;
                    }
                    else
                    {
                        frame[px] = topHalf ? (byte)0xD0 : (byte)0x40;
                        frame[px + 1] = topHalf ? (byte)0x40 : (byte)0xD0;
                        frame[px + 2] = (byte)(0x60 + (shift >> 2));
                    }
                    frame[px + 3] = 0xFF; // A
                }
            }

            writer.WriteFrame(frame, width * 4, MfH264SinkWriter.TimestampHns(i, fps));
        }
    }

    /// <summary>
    /// [Command] Feeds <paramref name="seconds"/> of 440 Hz stereo 16-bit PCM into <paramref name="writer"/>.
    /// </summary>
    public static void WriteSineAudio(MfH264SinkWriter writer, int seconds, float amplitude = 0.5f)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);

        // 440 Hz completes an exact integer number of cycles (440) per 1.0 s at 48 kHz, so looping 1 s is phase-continuous.
        float clamped = Math.Clamp(amplitude, 0f, 1f);
        byte[] oneSecondPcm = new byte[AudioSampleRate * 4];
        for (int frameIndex = 0; frameIndex < AudioSampleRate; frameIndex++)
        {
            short sample = (short)(Math.Sin(2 * Math.PI * 440 * frameIndex / AudioSampleRate) * (32_767f * clamped));
            BinaryPrimitives.WriteInt16LittleEndian(oneSecondPcm.AsSpan(frameIndex * 4), sample);
            BinaryPrimitives.WriteInt16LittleEndian(oneSecondPcm.AsSpan(frameIndex * 4 + 2), sample);
        }

        int totalChunks = seconds * AudioChunksPerSecond;
        for (int chunk = 0; chunk < totalChunks; chunk++)
        {
            int chunkInSecond = chunk % AudioChunksPerSecond;
            writer.WriteAudio(
                oneSecondPcm.AsSpan(chunkInSecond * AudioChunkBytes, AudioChunkBytes),
                chunk * AudioChunkDurationHns);
        }
    }
}
