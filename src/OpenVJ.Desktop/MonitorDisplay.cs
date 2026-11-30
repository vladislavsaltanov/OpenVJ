namespace OpenVJ.Desktop;

/// <summary>
/// The Output node's monitor setting is a 1-based display number (0 = off), while the shell's screen list is
/// indexed from zero. Pure so the mapping is pinned without a window or a device.
/// </summary>
internal static class MonitorDisplay
{
    /// <summary>0-based screen index for a 1-based setting, or -1 when off/out of range.</summary>
    public static int Resolve(int monitorIndex, int screenCount)
        => monitorIndex >= 1 && monitorIndex <= screenCount ? monitorIndex - 1 : -1;
}
