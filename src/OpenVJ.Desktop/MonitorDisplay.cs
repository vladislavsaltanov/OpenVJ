using OpenVJ.Core.Scene;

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

    /// <summary>[Query] Picker labels aligned with <see cref="OutputNodeCatalog.MonitorLabels"/>; "—" marks absent displays.</summary>
    public static IReadOnlyList<string> BuildLabels(IReadOnlyList<MonitorLabel> screens)
    {
        ArgumentNullException.ThrowIfNull(screens);

        string[] labels = new string[OutputNodeCatalog.MonitorLabels.Length];
        labels[0] = OutputNodeCatalog.MonitorLabels[0];
        for (int i = 1; i < labels.Length; i++)
        {
            if (i > screens.Count)
            {
                labels[i] = "—";
                continue;
            }

            MonitorLabel screen = screens[i - 1];
            string label = string.IsNullOrEmpty(screen.Name)
                ? $"Дисплей {i}"
                : $"{i}: {screen.Name} {screen.Width}×{screen.Height}";
            labels[i] = screen.IsOwner ? label + " (окно программы)" : label;
        }

        return labels;
    }
}

/// <summary>One physical display as the Output node's monitor picker needs it: name, pixel size, and whether it hosts the UI.</summary>
internal readonly record struct MonitorLabel(string Name, int Width, int Height, bool IsOwner);
