using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Encode;
using Xunit;
using Xunit.Abstractions;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// CPU record path end to end without a GPU: 60 H.264 frames plus one second of 48 kHz stereo PCM must produce an
/// MP4 with a real AAC stream whose duration matches the feed within one video frame. The probe reads the file
/// back. A box without the AAC encoder fails here with the Media Foundation error in the message instead of
/// silently recording video only.
/// </summary>
public sealed class SinkWriterAudioTests
{
    private const int Width = 64;
    private const int Height = 64;
    private const int Fps = 30;
    private const int Frames = 60;
    private const int SampleRate = 48_000;

    // 1 s of stereo 16-bit PCM in 50 chunks: 20 ms = 960 frames = 3840 bytes each.
    private const int AudioChunkBytes = SampleRate / 50 * 4;

    private readonly ITestOutputHelper _output;

    public SinkWriterAudioTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void SinkWriter_WithAudio_WritesAacTrack()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = TempPath("openvj-sink-audio-");
        MfH264SinkWriter? writer = null;
        try
        {
            writer = new MfH264SinkWriter(path, Width, Height, Fps, audio: AudioTrackOptions.Default);
            writer.Start();
            WriteVideo(writer);
            WriteAudio(writer);
            writer.Stop();

            Assert.True(writer.AudioSamplesWritten > 0,
                $"the writer accepted no PCM; audio configuration: {writer.AudioConfigurationFailure ?? "none"}"
                + $", write failures: {writer.AudioWriteFailures}, first failure: {writer.FirstFailure ?? "none"}");
            Assert.Equal(0, writer.AudioWriteFailures);
            Assert.Equal(Frames, writer.FramesWritten);
            Assert.Null(writer.FinalizeFailure);

            (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) probe = MfMp4Probe.Probe(path);
            _output.WriteLine(
                $"[audio] probe: video={probe.HasVideo} {probe.VideoSeconds:F4}s, audio={probe.HasAudio} {probe.AudioSeconds:F4}s");

            Assert.True(probe.HasVideo, "the MP4 carries no video stream");
            Assert.True(probe.HasAudio,
                $"the MP4 carries no audio stream; audio configuration: {writer.AudioConfigurationFailure ?? "none"}");
            Assert.InRange(probe.VideoSeconds, 2d - 1d / Fps, 2d + 1d / Fps);
            Assert.InRange(probe.AudioSeconds, 1d - 1d / Fps, 1d + 1d / Fps);
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void SinkWriter_WithoutAudioOptions_WritesNoAudioTrack()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = TempPath("openvj-sink-video-only-");
        MfH264SinkWriter? writer = null;
        try
        {
            writer = new MfH264SinkWriter(path, Width, Height, Fps);
            writer.Start();
            WriteVideo(writer);
            writer.WriteAudio(new byte[AudioChunkBytes], 0); // a video-only take ignores PCM silently
            writer.Stop();

            Assert.Equal(0, writer.AudioSamplesWritten);
            Assert.Equal(0, writer.AudioWriteFailures);
            Assert.Null(writer.FinalizeFailure);

            (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) probe = MfMp4Probe.Probe(path);
            _output.WriteLine(
                $"[audio] probe: video={probe.HasVideo} {probe.VideoSeconds:F4}s, audio={probe.HasAudio} {probe.AudioSeconds:F4}s");

            Assert.True(probe.HasVideo, "the MP4 carries no video stream");
            Assert.False(probe.HasAudio, "a video-only take wrote an audio stream");
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void SinkWriter_AudioInputTypeRejected_DegradesToVideoOnly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = TempPath("openvj-sink-degrade-");
        MfH264SinkWriter? writer = null;
        try
        {
            writer = new MfH264SinkWriter(path, Width, Height, Fps, 12_000_000, AudioTrackOptions.Default,
                forceAudioInputTypeFailure: true);
            writer.Start(); // the rejected audio stream must rebuild the writer, never fail the take
            WriteVideo(writer);
            writer.Stop();

            Assert.NotNull(writer.AudioConfigurationFailure);
            Assert.Equal(Frames, writer.FramesWritten);
            Assert.Equal(0, writer.WriteFailures);
            Assert.Null(writer.FinalizeFailure);
            Assert.Equal(0, writer.AudioSamplesWritten);

            (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) probe = MfMp4Probe.Probe(path);
            _output.WriteLine(
                $"[audio] degrade probe: video={probe.HasVideo} {probe.VideoSeconds:F4}s, audio={probe.HasAudio} {probe.AudioSeconds:F4}s");

            Assert.True(probe.HasVideo, "the rebuilt MP4 carries no video stream");
            Assert.False(probe.HasAudio, "the degraded take kept an audio stream");
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static void WriteVideo(MfH264SinkWriter writer)
        => SyntheticMp4Writer.WriteAnimatedVideo(writer, Width, Height, Fps, Frames);

    private static void WriteAudio(MfH264SinkWriter writer)
        => SyntheticMp4Writer.WriteSineAudio(writer, seconds: 1, amplitude: 0.25f);

    private static string TempPath(string prefix)
        => Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}.mp4");
}
