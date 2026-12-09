using System.Diagnostics;
using OpenVJ.Platform.Contract;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>Real-clock pacing: deadline accuracy and stop responsiveness of the waitable-timer path.</summary>
public sealed class FramePacerTests
{
    [Fact]
    public void WaitUntil_ReturnsAtTheDeadlineNotBefore()
    {
        using ManualResetEventSlim stop = new(false);
        long target = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 40 / 1000;

        Stopwatch sw = Stopwatch.StartNew();
        PollFramePacer.Instance.WaitUntil(stop, target, TimeProvider.System);
        sw.Stop();

        Assert.InRange(sw.ElapsedMilliseconds, 35, 500);
    }

    [Fact]
    public void WaitUntil_StopSignalInterruptsTheWait()
    {
        using ManualResetEventSlim stop = new(false);
        long target = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 30;
        Thread setter = new(() =>
        {
            Thread.Sleep(60);
            stop.Set();
        });

        Stopwatch sw = Stopwatch.StartNew();
        setter.Start();
        PollFramePacer.Instance.WaitUntil(stop, target, TimeProvider.System);
        sw.Stop();
        setter.Join();

        Assert.InRange(sw.ElapsedMilliseconds, 40, 2_000);
    }
}
