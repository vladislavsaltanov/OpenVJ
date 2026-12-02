using System.Diagnostics;
using OpenVJ.Core.Midi;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Platform.Win.Midi;

/// <summary>
/// Windows MIDI input over one <see cref="WinMmMidiSource"/>. Opening is best-effort: no device or a failed open logs
/// once and leaves <see cref="Input"/> null, so MIDI routes stay silent without failing the app.
/// </summary>
public sealed class WinMmMidiAdapter : IMidiAdapter
{
    private WinMmMidiSource? _source;
    private bool _disposed;

    public WinMmMidiAdapter()
    {
        WinMmMidiSource? source = null;
        try
        {
            source = new WinMmMidiSource();
            source.Start();
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[midi] no controller, MIDI sources stay silent: {exception.Message}");
            source?.Dispose();
            source = null;
        }

        _source = source;
    }

    public IMidiIn? Input => _source;

    public bool IsRunning => _source is { IsRunning: true };

    public string Describe() => IsRunning ? "WinMM открыт" : "Не подключен";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _source?.Dispose();
        _source = null;
    }
}
