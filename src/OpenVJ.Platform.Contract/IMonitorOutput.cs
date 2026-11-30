using OpenVJ.Plugin.Contract;

namespace OpenVJ.Platform.Contract;

/// <summary>
/// Second presentation surface (the monitor/wall output) fed the same program frame as the preview.
/// Implementations degrade instead of failing: <see cref="Present"/> reports unavailability and never
/// throws into the render loop.
/// </summary>
public interface IMonitorOutput : IDisposable
{
    bool IsAvailable { get; }

    /// <summary>Blits the program frame into the monitor back buffer and presents it; false = unavailable/lost.</summary>
    bool Present(GpuTextureRef frame);

    void Resize(int width, int height);
}
