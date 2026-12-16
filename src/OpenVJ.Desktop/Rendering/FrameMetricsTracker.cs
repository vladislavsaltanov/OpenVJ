using OpenVJ.Control.Transport;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Tracks rolling frame/work timings, p95 percentiles, per-frame GC allocation rate, and double-buffered
/// control-node telemetry on the render thread, emitting periodic <see cref="FrameMetrics"/> snapshots to the UI.
/// </summary>
internal sealed class FrameMetricsTracker
{
    private const int RingSize = 120;
    private const double ReportIntervalSeconds = 0.5;
    private const double VideoReportIntervalSeconds = 0.12;

    private readonly TimeProvider _time;
    private readonly AutoDegradeController _degrade;
    private readonly string _sourceSuffix;
    private readonly Action<FrameMetrics> _onMetrics;

    private readonly double[] _frameTimesMs = new double[RingSize];
    private readonly double[] _workTimesMs = new double[RingSize];
    private readonly double[] _sortScratch = new double[RingSize];
    private readonly Dictionary<string, float> _controlLevelsA = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _controlLevelsB = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _controlPortsA = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _controlPortsB = new(StringComparer.Ordinal);

    private bool _controlSwap;
    private bool _controlPortsSwap;
    private long _lastAllocBytes;
    private long _allocBytesInWindow;
    private int _framesInWindow;
    private int _ringIndex;
    private int _ringCount;
    private double _windowStart;
    private bool _wasRecording;

    public FrameMetricsTracker(
        TimeProvider time,
        AutoDegradeController degrade,
        string sourceSuffix,
        Action<FrameMetrics> onMetrics)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _degrade = degrade ?? throw new ArgumentNullException(nameof(degrade));
        _sourceSuffix = sourceSuffix ?? string.Empty;
        _onMetrics = onMetrics ?? throw new ArgumentNullException(nameof(onMetrics));
    }

    public void Initialize(double initialElapsedSeconds)
    {
        _lastAllocBytes = GC.GetAllocatedBytesForCurrentThread();
        _windowStart = initialElapsedSeconds;
    }

    public void RecordFrame(
        long frameStart,
        long renderEnd,
        double loopElapsedSeconds,
        bool hasFastTelemetry,
        Func<FrameMetricsSnapshotInput> captureSnapshot,
        bool recording = false)
    {
        // Recording renders full-res and bypasses auto-degrade; its work timings must not leak into the
        // preview ring when the take ends (otherwise the first post-take p95 re-enables half-res).
        if (recording != _wasRecording)
            ResetCore(loopElapsedSeconds);
        _wasRecording = recording;

        long now = _time.GetTimestamp();
        _frameTimesMs[_ringIndex] = _time.GetElapsedTime(frameStart, now).TotalMilliseconds;
        _workTimesMs[_ringIndex] = _time.GetElapsedTime(frameStart, renderEnd).TotalMilliseconds;
        _ringIndex = (_ringIndex + 1) % RingSize;
        if (_ringCount < RingSize)
            _ringCount++;

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        _allocBytesInWindow += allocated - _lastAllocBytes;
        _lastAllocBytes = allocated;
        _framesInWindow++;

        double elapsed = loopElapsedSeconds - _windowStart;
        double reportInterval = hasFastTelemetry ? VideoReportIntervalSeconds : ReportIntervalSeconds;
        if (elapsed >= reportInterval)
            Report(elapsed, loopElapsedSeconds, captureSnapshot());
    }

    private void ResetCore(double loopElapsedSeconds)
    {
        _ringIndex = 0;
        _ringCount = 0;
        _framesInWindow = 0;
        _allocBytesInWindow = 0;
        _windowStart = loopElapsedSeconds;
        _lastAllocBytes = GC.GetAllocatedBytesForCurrentThread();
    }

    internal static double ComputePercentile95(double[] ring, double[] scratch, int count)
    {
        if (count <= 0)
            return 0;

        for (int i = 0; i < count; i++)
            scratch[i] = ring[i];
        Array.Sort(scratch, 0, count);

        int index = Math.Max((int)Math.Ceiling(0.95 * count) - 1, 0);
        return scratch[index];
    }

    private void Report(double elapsedSeconds, double loopElapsedSeconds, FrameMetricsSnapshotInput input)
    {
        int frames = _framesInWindow;
        double totalMs = 0;
        double workTotalMs = 0;
        for (int i = 0; i < _ringCount; i++)
        {
            totalMs += _frameTimesMs[i];
            workTotalMs += _workTimesMs[i];
        }

        double p95 = ComputePercentile95(_frameTimesMs, _sortScratch, _ringCount);
        double workP95 = ComputePercentile95(_workTimesMs, _sortScratch, _ringCount);
        double workAvg = _ringCount == 0 ? 0 : workTotalMs / _ringCount;
        // Recording bypasses auto-degrade (full-res take); feeding its encoder-heavy workP95 into the
        // controller would leave the preview stuck in half-res/half-rate after the take ends.
        if (!input.Recording)
            _degrade.Observe(workP95);

        Dictionary<string, float>? controlLevels = null;
        Dictionary<string, float>? portLevels = null;
        if (input.Scene is not null)
        {
            Dictionary<string, float> levelsBuffer = _controlSwap ? _controlLevelsA : _controlLevelsB;
            _controlSwap = !_controlSwap;
            input.Scene.SnapshotControlOutputs(levelsBuffer);
            if (levelsBuffer.Count > 0)
                controlLevels = levelsBuffer;

            Dictionary<string, float> portsBuffer = _controlPortsSwap ? _controlPortsA : _controlPortsB;
            _controlPortsSwap = !_controlPortsSwap;
            input.Scene.SnapshotControlPortOutputs(portsBuffer);
            // The inspector reads this at 30 fps while the render thread reuses the buffer; hand it a copy.
            if (portsBuffer.Count > 0)
                portLevels = new Dictionary<string, float>(portsBuffer, StringComparer.Ordinal);
        }

        FrameMetrics metrics = new(
            elapsedSeconds > 0 ? frames / elapsedSeconds : 0d,
            _ringCount == 0 ? 0 : totalMs / _ringCount,
            p95,
            frames == 0 ? 0 : _allocBytesInWindow / frames,
            _sourceSuffix,
            input.MaskHertz,
            input.MaskProvider,
            input.StressMs,
            input.Bpm,
            input.DeckText,
            input.AudioPeak,
            input.DegradeLabel ?? _degrade.Label,
            input.HasVideo,
            input.VideoPaused,
            input.VideoPositionSeconds,
            input.VideoDurationSeconds,
            controlLevels,
            portLevels,
            input.MonitorIndex,
            input.MonitorActive,
            input.MaskAgeMs,
            input.MaskAgeFrames,
            input.CaptureDroppedFrames,
            input.FileDroppedFrames,
            input.MaskDroppedFrames,
            input.EventToPixelMs,
            input.OutputAudioLevel,
            input.OutputAudioDb,
            input.PacerMisses,
            input.PacerFrames,
            input.AcquireWaitAvgMs,
            input.PresentCallAvgMs,
            input.PacerLateP50Ms,
            input.PacerLateP95Ms,
            input.PacerLateP99Ms,
            workAvg,
            workP95,
            input.HalfResActive,
            input.FrameSkipActive,
            input.Recording);

        _framesInWindow = 0;
        _allocBytesInWindow = 0;
        _windowStart = loopElapsedSeconds;
        _onMetrics(metrics);
        _lastAllocBytes = GC.GetAllocatedBytesForCurrentThread();
    }
}

internal readonly record struct FrameMetricsSnapshotInput(
    SceneRenderer? Scene,
    double? MaskHertz,
    string MaskProvider,
    double? StressMs,
    double Bpm,
    string DeckText,
    double? AudioPeak,
    bool HasVideo,
    bool VideoPaused,
    double VideoPositionSeconds,
    double VideoDurationSeconds,
    int MonitorIndex,
    bool MonitorActive,
    double? MaskAgeMs,
    long? MaskAgeFrames,
    long CaptureDroppedFrames,
    long FileDroppedFrames,
    long MaskDroppedFrames,
    double? EventToPixelMs,
    float OutputAudioLevel,
    float OutputAudioDb,
    long PacerMisses = 0,
    long PacerFrames = 0,
    double AcquireWaitAvgMs = 0,
    double PresentCallAvgMs = 0,
    double PacerLateP50Ms = 0,
    double PacerLateP95Ms = 0,
    double PacerLateP99Ms = 0,
    string? DegradeLabel = null,
    bool HalfResActive = false,
    bool FrameSkipActive = false,
    bool Recording = false);
