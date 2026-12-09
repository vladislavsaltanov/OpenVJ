namespace OpenVJ.Platform.Contract;

/// <summary>
/// Frame-loop pacing seam (spec §2.3.4 / §10.3): production timing on OS waits instead of
/// <c>Task.Delay</c> jitter, with a poll-based fallback every platform can run.
/// </summary>
public interface IFramePacer
{
    bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds);

    void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider time);

    /// <summary>Sleeps at most <paramref name="milliseconds"/> unless the stop signal fires first (via <see cref="WaitForStop"/> in callers).</summary>
    void SleepMilliseconds(int milliseconds);
}

/// <summary>
/// Platform-neutral pacer: sleeps most of the remaining interval on the stop signal, then spins the
/// sub-2ms tail. Overshoot is bounded by the wait granularity (~1 ms), which is the fallback floor.
/// </summary>
public sealed class PollFramePacer : IFramePacer
{
    public static PollFramePacer Instance { get; } = new();

    public bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds)
        => stopSignal.Wait(milliseconds);

    public void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider time)
    {
        while (!stopSignal.IsSet)
        {
            long now = time.GetTimestamp();
            if (now >= targetTimestamp)
                return;

            double remainingMs = time.GetElapsedTime(now, targetTimestamp).TotalMilliseconds;
            if (remainingMs > 2.0)
                stopSignal.Wait((int)(remainingMs - 1.0));
        }
    }

    public void SleepMilliseconds(int milliseconds)
    {
        if (milliseconds > 0)
            Thread.Sleep(milliseconds);
    }
}
