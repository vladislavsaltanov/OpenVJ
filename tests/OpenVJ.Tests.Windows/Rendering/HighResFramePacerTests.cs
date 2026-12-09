using System.Diagnostics;
using OpenVJ.Platform.Win.Rendering;
using Xunit;

namespace OpenVJ.Tests.Windows.Rendering;

/// <summary>High-resolution waitable-timer pacer: deadline accuracy and stop responsiveness (real clock).</summary>
public sealed class HighResFramePacerTests
{
    [Fact]
    public void WaitUntil_ReturnsAtTheDeadlineNotBefore()
    {
        using ManualResetEventSlim stop = new(false);
        long target = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 40 / 1000;

        Stopwatch sw = Stopwatch.StartNew();
        HighResFramePacer.Instance.WaitUntil(stop, target, TimeProvider.System);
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
        HighResFramePacer.Instance.WaitUntil(stop, target, TimeProvider.System);
        sw.Stop();
        setter.Join();

        Assert.InRange(sw.ElapsedMilliseconds, 40, 2_000);
    }
}
