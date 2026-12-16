using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Transport;
using OpenVJ.Desktop.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

public sealed class FrameMetricsTrackerTests
{
    [Fact]
    public void ComputePercentile95_ReturnsExpectedQuantileWithoutMutatingRing()
    {
        double[] ring = new double[120];
        double[] scratch = new double[120];
        for (int i = 0; i < 20; i++)
            ring[i] = 20 - i; // 20, 19, ..., 1

        double p95 = FrameMetricsTracker.ComputePercentile95(ring, scratch, 20);

        Assert.Equal(19d, p95);
        Assert.Equal(20d, ring[0]); // input ring order preserved
    }

    [Fact]
    public void RecordFrame_EmitsMetricsAfterReportInterval_AndResetsWindow()
    {
        FakeTimeProvider time = new();
        AutoDegradeController degrade = new(time, budgetMs: 16.67);
        List<FrameMetrics> emitted = [];
        FrameMetricsTracker tracker = new(time, degrade, "SYN 720p", emitted.Add);
        tracker.Initialize(0);

        FrameMetricsSnapshotInput snapshot = new(
            Scene: null,
            MaskHertz: 60d,
            MaskProvider: "Cpu",
            StressMs: null,
            Bpm: 120d,
            DeckText: "A",
            AudioPeak: null,
            HasVideo: false,
            VideoPaused: false,
            VideoPositionSeconds: 0d,
            VideoDurationSeconds: 0d,
            MonitorIndex: 0,
            MonitorActive: false,
            MaskAgeMs: null,
            MaskAgeFrames: null,
            CaptureDroppedFrames: 1,
            FileDroppedFrames: 2,
            MaskDroppedFrames: 3,
            EventToPixelMs: 4.5,
            OutputAudioLevel: 0.25f,
            OutputAudioDb: -12f,
            DegradeLabel: "AUTO (запись: full-res)",
            Recording: true);

        long start1 = time.GetTimestamp();
        time.Advance(TimeSpan.FromMilliseconds(10));
        long end1 = time.GetTimestamp();
        tracker.RecordFrame(start1, end1, 0.25, hasFastTelemetry: false, () => snapshot);
        Assert.Empty(emitted);

        long start2 = time.GetTimestamp();
        time.Advance(TimeSpan.FromMilliseconds(10));
        long end2 = time.GetTimestamp();
        tracker.RecordFrame(start2, end2, 0.60, hasFastTelemetry: false, () => snapshot);

        FrameMetrics metrics = Assert.Single(emitted);
        Assert.Equal("SYN 720p", metrics.SourceSuffix);
        Assert.Equal(120d, metrics.Bpm);
        Assert.Equal("A", metrics.DeckText);
        Assert.Equal(1, metrics.CaptureDroppedFrames);
        Assert.Equal(2, metrics.FileDroppedFrames);
        Assert.Equal(3, metrics.MaskDroppedFrames);
        Assert.Equal(4.5, metrics.EventToPixelMs);
        Assert.InRange(metrics.MsAvg, 9.9, 10.1);
        Assert.InRange(metrics.WorkMsAvg, 9.9, 10.1);
        Assert.InRange(metrics.WorkMsP95, 9.9, 10.1);
        Assert.Equal("AUTO (запись: full-res)", metrics.DegradeLabel);
        Assert.True(metrics.Recording);
    }

    [Fact]
    public void RecordFrame_EndingRecordingResetsHeavyRecordingRing()
    {
        FakeTimeProvider time = new();
        AutoDegradeController degrade = new(time, budgetMs: 16.67);
        FrameMetricsTracker tracker = new(time, degrade, "SYN 1080p", _ => { });
        tracker.Initialize(0);
        FrameMetricsSnapshotInput Snapshot(bool recording) => new(
            Scene: null, MaskHertz: null, MaskProvider: string.Empty, StressMs: null,
            Bpm: 120d, DeckText: "A", AudioPeak: null, HasVideo: false, VideoPaused: false,
            VideoPositionSeconds: 0d, VideoDurationSeconds: 0d, MonitorIndex: 0, MonitorActive: false,
            MaskAgeMs: null, MaskAgeFrames: null, CaptureDroppedFrames: 0, FileDroppedFrames: 0,
            MaskDroppedFrames: 0, EventToPixelMs: null, OutputAudioLevel: 0f, OutputAudioDb: -48f,
            Recording: recording);

        // Heat the 120-frame ring with 45 ms recording work (observe skipped while recording).
        for (int i = 0; i < 120; i++)
        {
            long start = time.GetTimestamp();
            time.Advance(TimeSpan.FromMilliseconds(45));
            long end = time.GetTimestamp();
            tracker.RecordFrame(start, end, i * 0.001, hasFastTelemetry: false, () => Snapshot(true), recording: true);
        }
        Assert.Equal(DegradeLevel.Full, degrade.Level);

        // First light non-recording frame must clear the ring before it can be observed.
        for (int i = 0; i < 4; i++)
        {
            long start = time.GetTimestamp();
            time.Advance(TimeSpan.FromMilliseconds(1));
            long end = time.GetTimestamp();
            tracker.RecordFrame(start, end, 10.0 + i * 0.6, hasFastTelemetry: false, () => Snapshot(false), recording: false);
        }
        Assert.Equal(DegradeLevel.Full, degrade.Level);
    }

    [Fact]
    public void RecordFrame_DoesNotFeedAutoDegradeWhileRecording()
    {
        FakeTimeProvider time = new();
        AutoDegradeController degrade = new(time, budgetMs: 16.67);
        FrameMetricsTracker tracker = new(time, degrade, "SYN 1080p", _ => { });
        tracker.Initialize(0);

        FrameMetricsSnapshotInput Snapshot(bool recording) => new(
            Scene: null, MaskHertz: null, MaskProvider: string.Empty, StressMs: null,
            Bpm: 120d, DeckText: "A", AudioPeak: null, HasVideo: false, VideoPaused: false,
            VideoPositionSeconds: 0d, VideoDurationSeconds: 0d, MonitorIndex: 0, MonitorActive: false,
            MaskAgeMs: null, MaskAgeFrames: null, CaptureDroppedFrames: 0, FileDroppedFrames: 0,
            MaskDroppedFrames: 0, EventToPixelMs: null, OutputAudioLevel: 0f, OutputAudioDb: -48f,
            Recording: recording);

        // Four heavy work windows while recording must not escalate auto-degrade.
        for (int i = 0; i < 4; i++)
        {
            long start = time.GetTimestamp();
            time.Advance(TimeSpan.FromMilliseconds(30));
            long end = time.GetTimestamp();
            tracker.RecordFrame(start, end, (i + 1) * 0.6, hasFastTelemetry: false,
                () => Snapshot(recording: true), recording: true);
        }
        Assert.Equal(DegradeLevel.Full, degrade.Level);

        // Once not recording, the same over-budget work escalates after 3 windows (the first frame resets the ring).
        for (int i = 0; i < 4; i++)
        {
            long start = time.GetTimestamp();
            time.Advance(TimeSpan.FromMilliseconds(30));
            long end = time.GetTimestamp();
            tracker.RecordFrame(start, end, (i + 6) * 0.6, hasFastTelemetry: false,
                () => Snapshot(recording: false), recording: false);
        }
        Assert.Equal(DegradeLevel.HalfRes, degrade.Level);
    }
}
