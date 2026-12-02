using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Boundary between the pure scheduler and the shell. The shell publishes the latest texture per capture id at
/// the frame boundary (spec §6.1); the scheduler owns no capture state and no platform type.
/// </summary>
public interface ISourceFrameProvider
{
    /// <summary>
    /// [Query] False when the source is not producing (unplugged, still warming up); <paramref name="texture"/>
    /// is then meaningless. Must not throw: it is polled on the frame path.
    /// </summary>
    bool TryGetSource(string sourceId, out GpuTextureRef texture);
}
