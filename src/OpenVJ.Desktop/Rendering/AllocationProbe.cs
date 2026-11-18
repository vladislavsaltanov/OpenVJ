namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Managed-allocation probe for the frame path (step-2 §9). GPU allocation cannot be asserted from
/// xunit (CI runners have no reliable D3D12 device), so this runs only on a dev machine and the
/// measured number goes into the HUD readout and .pi/active-task.md.
/// </summary>
internal static class AllocationProbe
{
    /// <summary>Warms the path, then returns the average managed bytes per frame over <paramref name="n"/> frames.</summary>
    public static long MeasureAvg(Action frame, int warmup = 120, int n = 600)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (warmup < 0)
            throw new ArgumentOutOfRangeException(nameof(warmup), "Warmup frame count cannot be negative.");
        if (n <= 0)
            throw new ArgumentOutOfRangeException(nameof(n), "Measured frame count must be positive.");

        for (int i = 0; i < warmup; i++)
            frame();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < n; i++)
            frame();

        return (GC.GetAllocatedBytesForCurrentThread() - before) / n;
    }
}
