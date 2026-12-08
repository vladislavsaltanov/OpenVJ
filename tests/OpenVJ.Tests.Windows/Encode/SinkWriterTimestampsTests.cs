using OpenVJ.Platform.Win.Encode;
using Xunit;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// Timestamp contract of the H.264 sink writer (spec §10.2 gate 3): Media Foundation samples carry REFERENCE_TIME
/// values (100 ns units), so a cadence that does not divide 10 MHz must round per frame instead of accumulating a
/// truncated step. The encoder itself needs a D3D11 device, so it stays out of the headless suite.
/// </summary>
public sealed class SinkWriterTimestampsTests
{
    private const long OneSecondHns = 10_000_000;

    [Fact]
    public void TimestampHns_FirstFrame_IsZero()
        => Assert.Equal(0L, MfH264SinkWriter.TimestampHns(0, 60));

    [Fact]
    public void TimestampHns_SixtyFramesAtSixtyFps_IsExactlyOneSecond()
        => Assert.Equal(OneSecondHns, MfH264SinkWriter.TimestampHns(60, 60));

    [Fact]
    public void TimestampHns_ThirtyFpsSteps_StayStrictlyIncreasing()
    {
        Assert.Equal(333_333L, MfH264SinkWriter.TimestampHns(1, 30));

        long previous = MfH264SinkWriter.TimestampHns(0, 30);
        for (long frame = 1; frame <= 120; frame++)
        {
            long current = MfH264SinkWriter.TimestampHns(frame, 30);
            Assert.True(current > previous, $"frame {frame} did not advance: {current} <= {previous}");
            previous = current;
        }

        // Rounding per frame rather than per step: 30 frames at 30 fps is one second, while a truncated
        // 333_333 step would land 10 hns short of it.
        Assert.Equal(OneSecondHns, MfH264SinkWriter.TimestampHns(30, 30));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    public void TimestampHns_NonPositiveFps_Throws(int fps)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            MfH264SinkWriter.TimestampHns(1, fps);
        });

    [Fact]
    public void TimestampHns_NegativeFrameIndex_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            MfH264SinkWriter.TimestampHns(-1, 60);
        });

    [Theory]
    [InlineData(1280, 720, 60, 40)]
    [InlineData(1166, 684, 60, 40)]
    [InlineData(1920, 1080, 60, 42)]
    [InlineData(1920, 1080, 120, 51)]
    [InlineData(3840, 2160, 60, 52)]
    [InlineData(3840, 2160, 120, 999)]
    public void RequiredH264Level_MatchesAnnexALimits(int width, int height, int fps, int expected)
        => Assert.Equal(expected, MfH264SinkWriter.RequiredH264Level(width, height, fps, 12_000_000));

    [Fact]
    public void VideoAttempts_AddsHevcOnlyWhenH264LevelIsExceededAt30Fps()
    {
        // 4K at 30 fps still fits H.264 level 5.2; 8K does not fit any H.264 level.
        (string Codec, int Fps)[] heavy4k = MfH264SinkWriter.VideoAttempts(3840, 2160, 120, 12_000_000);
        Assert.Equal(("H.264", 30), heavy4k[^1]);

        (string Codec, int Fps)[] huge = MfH264SinkWriter.VideoAttempts(7680, 4320, 120, 12_000_000);
        Assert.Equal(("HEVC", 30), huge[^1]);

        (string Codec, int Fps)[] light = MfH264SinkWriter.VideoAttempts(1280, 720, 120, 12_000_000);
        Assert.All(light, attempt => Assert.Equal("H.264", attempt.Codec));
    }

    [Fact]
    public void ReducedMediaFps_KeepsRealTimestamps_Mp4DurationMatchesStampSpan()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = Path.Combine(Path.GetTempPath(), $"openvj-recdur-{Guid.NewGuid():N}.mp4");
        Exception? staError = null;
        MfH264SinkWriter? writer = null;
        try
        {
            RunOnThread(ApartmentState.STA, () =>
            {
                try
                {
                    // Media type at 30 fps; stamps below arrive at a 120 fps cadence (0.5 s span).
                    writer = new MfH264SinkWriter(path, 64, 64, fps: 30);
                    writer.Start();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            Assert.Null(staError);
            Assert.NotNull(writer);

            byte[] frame = new byte[64 * 64 * 4];
            RunOnThread(ApartmentState.MTA, () =>
            {
                for (int i = 0; i < 60; i++)
                    writer!.WriteFrame(frame, 64 * 4, MfH264SinkWriter.TimestampHns(i, 120));
            });

            RunOnThread(ApartmentState.STA, () => writer!.Stop());
            Assert.Null(writer!.FirstFailure);

            double durationSeconds = ReadMp4DurationSeconds(path);
            Assert.InRange(durationSeconds, 0.0, 1.0); // stamps span 0.5 s; tolerance ±0.5 s
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static double ReadMp4DurationSeconds(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        for (int i = 0; i + 32 < bytes.Length - 4; i++)
        {
            if (bytes[i] == (byte)'m' && bytes[i + 1] == (byte)'v' && bytes[i + 2] == (byte)'h' && bytes[i + 3] == (byte)'d')
            {
                // mvhd v0: version/flags(4) creation(4) modification(4) timescale(4) duration(4) after the type.
                uint timescale = ReadBigEndianUInt32(bytes, i + 16);
                uint duration = ReadBigEndianUInt32(bytes, i + 20);
                return timescale == 0 ? 0 : duration / (double)timescale;
            }
        }

        return -1;
    }

    private static uint ReadBigEndianUInt32(byte[] bytes, int offset)
        => ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];

    [Theory]
    [InlineData(120, new[] { 120, 60, 30 })]
    [InlineData(60, new[] { 60, 30 })]
    [InlineData(30, new[] { 30 })]
    [InlineData(24, new[] { 24 })]
    public void FpsAttempts_LaddersDownTo60Then30(int fps, int[] expected)
        => Assert.Equal(expected, MfH264SinkWriter.FpsAttempts(fps));

    [Fact]
    public void StartAt120Fps_ProducesNonEmptyMp4()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = Path.Combine(Path.GetTempPath(), $"openvj-rec120-{Guid.NewGuid():N}.mp4");
        Exception? staError = null;
        MfH264SinkWriter? writer = null;
        try
        {
            RunOnThread(ApartmentState.STA, () =>
            {
                try
                {
                    writer = new MfH264SinkWriter(path, 64, 64, fps: 120);
                    writer.Start();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            Assert.Null(staError);
            Assert.NotNull(writer);

            byte[] frame = new byte[64 * 64 * 4];
            RunOnThread(ApartmentState.MTA, () =>
            {
                for (int i = 0; i < 15; i++)
                    writer!.WriteFrame(frame, 64 * 4, MfH264SinkWriter.TimestampHns(i, 120));
            });

            RunOnThread(ApartmentState.STA, () => writer!.Stop());

            Assert.Null(writer!.FirstFailure);
            Assert.Equal(15, writer.FramesWritten);
            Assert.True(new FileInfo(path).Length > 0);
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void StartFromStaThread_WriteFromMtaThread_ProducesNonEmptyMp4()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = Path.Combine(Path.GetTempPath(), $"openvj-rec-{Guid.NewGuid():N}.mp4");
        Exception? staError = null;
        MfH264SinkWriter? writer = null;
        try
        {
            RunOnThread(ApartmentState.STA, () =>
            {
                try
                {
                    writer = new MfH264SinkWriter(path, 64, 64, fps: 30);
                    writer.Start();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            Assert.Null(staError);
            Assert.NotNull(writer);

            byte[] frame = new byte[64 * 64 * 4];
            RunOnThread(ApartmentState.MTA, () =>
            {
                for (int i = 0; i < 15; i++)
                    writer!.WriteFrame(frame, 64 * 4, MfH264SinkWriter.TimestampHns(i, 30));
            });

            RunOnThread(ApartmentState.STA, () => writer!.Stop());

            Assert.Null(writer!.FirstFailure);
            Assert.Null(writer.FinalizeFailure);
            Assert.Equal(15, writer.FramesWritten);
            Assert.Equal(0, writer.WriteFailures);
            Assert.True(new FileInfo(path).Length > 0);
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void StartFromPersistentStaThread_WriteFromMtaThread_ProducesNonEmptyMp4()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string path = Path.Combine(Path.GetTempPath(), $"openvj-sta-persist-{Guid.NewGuid():N}.mp4");
        MfH264SinkWriter? writer = null;
        using ManualResetEventSlim started = new(false);
        using ManualResetEventSlim writeDone = new(false);
        Exception? staError = null;
        try
        {
            Thread sta = new(() =>
            {
                try
                {
                    writer = new MfH264SinkWriter(path, 64, 64, fps: 30);
                    writer.Start();
                    started.Set();
                    writeDone.Wait();
                    writer.Stop();
                }
                catch (Exception ex)
                {
                    staError = ex;
                    started.Set();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            started.Wait();
            Assert.Null(staError);

            byte[] frame = new byte[64 * 64 * 4];
            RunOnThread(ApartmentState.MTA, () =>
            {
                for (int i = 0; i < 15; i++)
                    writer!.WriteFrame(frame, 64 * 4, MfH264SinkWriter.TimestampHns(i, 30));
            });
            writeDone.Set();
            sta.Join();

            Assert.Null(staError);
            Assert.Null(writer!.FirstFailure);
            Assert.Null(writer.FinalizeFailure);
            Assert.Equal(15, writer.FramesWritten);
            Assert.Equal(0, writer.WriteFailures);
            Assert.True(new FileInfo(path).Length > 0);
        }
        finally
        {
            writer?.Dispose();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static void RunOnThread(ApartmentState apartment, Action action)
    {
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(apartment);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new AggregateException(failure);
    }
}
