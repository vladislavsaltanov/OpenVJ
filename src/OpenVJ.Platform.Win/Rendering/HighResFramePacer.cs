using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Windows pacer on a high-resolution waitable timer: sleeps until 0.3 ms before the deadline
/// (immune to Win11's coarse default timer resolution), then spins the tail on the timestamp.
/// Falls back to <see cref="PollFramePacer"/> behavior when timer creation fails.
/// </summary>
public sealed class HighResFramePacer : IFramePacer
{
    public static HighResFramePacer Instance { get; } = new();

    public bool WaitForStop(ManualResetEventSlim stopSignal, int milliseconds)
        => stopSignal.Wait(milliseconds);

    public void WaitUntil(ManualResetEventSlim stopSignal, long targetTimestamp, TimeProvider time)
    {
        if (stopSignal.IsSet)
            return;

        long now = time.GetTimestamp();
        if (now >= targetTimestamp)
            return;

        IntPtr timer = TimerHandle;
        if (timer == 0)
        {
            PollFramePacer.Instance.WaitUntil(stopSignal, targetTimestamp, time);
            return;
        }

        double remainingMs = time.GetElapsedTime(now, targetTimestamp).TotalMilliseconds;
        double waitMs = Math.Max(0.0, remainingMs - 0.3);
        long due100ns = -(long)(waitMs * 10_000.0);
        if (!SetWaitableTimer(timer, ref due100ns, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            PollFramePacer.Instance.WaitUntil(stopSignal, targetTimestamp, time);
            return;
        }

        nint[] handles = [stopSignal.WaitHandle.SafeWaitHandle.DangerousGetHandle(), timer];
        nint handlesPtr = Marshal.AllocHGlobal(IntPtr.Size * 2);
        try
        {
            Marshal.Copy(handles, 0, handlesPtr, 2);
            uint waitResult = WaitForMultipleObjects(2, handlesPtr, false, 0xFFFFFFFF);
            if (waitResult == 0 || stopSignal.IsSet)
                return; // stop signaled (index 0) or timer fired (index 1)
        }
        finally
        {
            Marshal.FreeHGlobal(handlesPtr);
        }

        long spinStarted = Stopwatch.GetTimestamp();
        double spinBudgetTicks = Stopwatch.Frequency * 0.005;
        while (!stopSignal.IsSet && time.GetTimestamp() < targetTimestamp
            && Stopwatch.GetTimestamp() - spinStarted < spinBudgetTicks)
        {
            Thread.SpinWait(50);
        }
    }

    public void SleepMilliseconds(int milliseconds)
    {
        if (milliseconds > 0)
            Thread.Sleep(milliseconds);
    }

    [ThreadStatic]
    private static IntPtr _timerHandle;

    [ThreadStatic]
    private static bool _timerBroken;

    private static IntPtr TimerHandle
    {
        get
        {
            if (_timerBroken)
                return 0;
            if (_timerHandle == 0)
            {
                // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION (0x2) | TIMER_MODIFY_STATE (0x2) | SYNCHRONIZE (0x100000).
                _timerHandle = CreateWaitableTimerEx(IntPtr.Zero, null, 0x00000002, 0x00100002);
                if (_timerHandle == 0)
                    _timerBroken = true;
            }

            return _timerHandle;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerEx(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint nCount, IntPtr lpHandles, bool bWaitAll, uint dwMilliseconds);
}
