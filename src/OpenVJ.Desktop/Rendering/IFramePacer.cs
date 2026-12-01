namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Frame-loop pacing seam (spec §2.3.4 / §10.3): keeps production timing on <see cref="ManualResetEventSlim"/> /
/// <see cref="Thread.Sleep(int)"/> (avoiding Windows 15.6 ms <c>Task.Delay</c> timer jitter at 1080p60) while letting
/// headless tests drive <see cref="RenderLoop"/> deterministically with a <c>FakeTimeProvider</c>.
/// </summary>
internal interface IFramePacer
{
    bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds);

    void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider time);

    void SleepMilliseconds(int milliseconds);
}

internal sealed class SystemFramePacer : IFramePacer
{
    public static SystemFramePacer Instance { get; } = new();

    private SystemFramePacer() { }

    public bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds)
        => stopSignal.Wait(milliseconds);

    public void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider time)
    {
        while (!stopSignal.IsSet && time.GetTimestamp() < targetTimestamp)
            stopSignal.Wait(2);
    }

    public void SleepMilliseconds(int milliseconds)
    {
        if (milliseconds > 0)
            Thread.Sleep(milliseconds);
    }
}
