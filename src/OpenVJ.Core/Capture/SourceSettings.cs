namespace OpenVJ.Core.Capture;

/// <summary>[Command] Requested capture geometry; a source clamps it to the modes its device supports.</summary>
public readonly record struct SourceSettings(int Width, int Height, double Fps)
{
    /// <summary>Phase-0 default: the size every capture path is verified against.</summary>
    public static SourceSettings Default720p => new(1280, 720, 60);
}
