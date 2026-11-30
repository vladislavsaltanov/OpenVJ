using System.Diagnostics;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// Windows loopback capture over one <see cref="WasapiLoopbackSource"/>. Starting is best-effort: an absent endpoint
/// logs once and leaves <see cref="IsRunning"/> false, so band modulation goes silent without failing the app.
/// </summary>
public sealed class WindowsAudioCapture : IAudioCapture
{
    private WasapiLoopbackSource? _source;
    private bool _disposed;

    public WindowsAudioCapture(SpectrumAnalyzer analyzer)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        _source = new WasapiLoopbackSource(analyzer);
    }

    public bool IsRunning => _source is { IsRunning: true };

    public AudioTrackOptions? Format => _source?.Format;

    public int ReadPcm(Span<byte> destination) => _source?.ReadPcm(destination) ?? 0;

    public void ResetPcm() => _source?.ResetPcm();

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_source is null)
            return;

        try
        {
            _source.Start();
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[audio] loopback unavailable, band modulation stays silent: {exception.Message}");
            _source.Dispose();
            _source = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _source?.Dispose();
        _source = null;
    }
}
