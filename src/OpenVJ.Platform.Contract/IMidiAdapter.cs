using OpenVJ.Core.Midi;

namespace OpenVJ.Platform.Contract;

/// <summary>
/// MIDI-input seam: the controller feed behind the modulation path and MIDI Learn, so the shell names no WinMM type.
/// Degrade, never fail: no device or a failed open leaves <see cref="Input"/> null and the show keeps running.
/// </summary>
public interface IMidiAdapter : IDisposable
{
    /// <summary>
    /// The platform input; null only when the open failed outright. A machine without a controller keeps a silent
    /// input, so callers check <see cref="IsRunning"/> for an actual device.
    /// </summary>
    IMidiIn? Input { get; }

    /// <summary>True while the platform input holds an open device.</summary>
    bool IsRunning { get; }

    /// <summary>Human-readable status for the diagnostics panel.</summary>
    string Describe();
}
