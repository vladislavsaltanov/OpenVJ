using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using Windows.Win32.Media.Audio;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// WASAPI shared-mode audio capture source supporting render loopback (<c>eRender</c> + loopback flag) and
/// direct capture endpoints (<c>eCapture</c> without loopback flag). All Core Audio work runs on a dedicated
/// MTA thread and degrades gracefully to silence when the endpoint is missing or unavailable.
/// </summary>
public sealed class WasapiLoopbackSource : IDisposable
{
    private const int ShutdownTimeoutMilliseconds = 2000;

    private readonly SpectrumAnalyzer _analyzer;
    private readonly string? _deviceId;
    private readonly bool _isCapture;
    private readonly WasapiPcmPump _pump;
    private readonly object _gate = new();

    private CancellationTokenSource? _lifecycle;
    private Thread? _thread;
    private volatile bool _running;
    private volatile string _status = string.Empty;
    private bool _disposed;

    /// <param name="analyzer">Consumer of mono blocks; its sample rate defines the band edges.</param>
    /// <param name="time">Clock for idle-silence pacing; replaceable so pacing is testable.</param>
    /// <param name="deviceId">Optional explicit endpoint ID; null selects the default endpoint.</param>
    /// <param name="isCapture">True for microphone/line capture (<c>eCapture</c>); false for speaker loopback (<c>eRender</c>).</param>
    public WasapiLoopbackSource(SpectrumAnalyzer analyzer, TimeProvider? time = null,
        string? deviceId = null, bool isCapture = false,
        AudioOutputMixer? outputMixer = null, string? streamKey = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _isCapture = isCapture;
        _pump = new WasapiPcmPump(_analyzer, time ?? TimeProvider.System, outputMixer, streamKey);
    }

    /// <summary>[Query] True while the capture thread holds a started client.</summary>
    public bool IsRunning => _running;

    /// <summary>[Query] Concise status message when unavailable; empty when active or idle.</summary>
    public string Status => _status;

    /// <summary>[Query] Interleaved stereo int16 format while running; null when stopped.</summary>
    public AudioTrackOptions? Format
    {
        get
        {
            PcmTap? tap = _pump.Tap;
            return tap is null ? null : new AudioTrackOptions(tap.SampleRate, 2, 16);
        }
    }

    /// <summary>[Query] Copies buffered stereo PCM; bytes copied, 0 when not capturing or empty.</summary>
    public int ReadPcm(Span<byte> destination) => _pump.Tap?.Read(destination) ?? 0;

    /// <summary>[Command] Discards buffered PCM so the next take starts cleanly.</summary>
    public void ResetPcm() => _pump.Tap?.Reset();

    /// <summary>[Command] Starts the MTA capture thread and returns immediately.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
                throw new InvalidOperationException("The audio source is already started.");

            var lifecycle = new CancellationTokenSource();
            _lifecycle = lifecycle;
            CancellationToken cancellation = lifecycle.Token;
            _thread = new Thread(() => CaptureLoop(cancellation))
            {
                IsBackground = true,
                Name = _isCapture ? "OpenVJ WASAPI capture" : "OpenVJ WASAPI loopback",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>[Command] Cancels the pump and joins the capture thread up to the shutdown bound.</summary>
    public void Stop()
    {
        Thread? thread;
        CancellationTokenSource? lifecycle;
        lock (_gate)
        {
            thread = _thread;
            lifecycle = _lifecycle;
        }

        lifecycle?.Cancel();
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(ShutdownTimeoutMilliseconds);

        lock (_gate)
        {
            if (thread is null || !thread.IsAlive)
            {
                _lifecycle?.Dispose();
                _lifecycle = null;
                _thread = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }

    private unsafe void CaptureLoop(CancellationToken cancellation)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        bool started = false;
        WAVEFORMATEX* mixFormat = null;

        try
        {
            enumerator = CoreAudioCom.CreateDeviceEnumerator();
            device = CoreAudioCom.OpenEndpoint(enumerator, _deviceId, _isCapture);
            client = CoreAudioCom.ActivateClient(device);

            MixFormat format;
            if (_isCapture)
            {
                // Request uniform 48 kHz stereo float32 with WASAPI autoconvert; never pass LOOPBACK on eCapture.
                WAVEFORMATEX stereo48k = CoreAudioCom.CreateStereoFloatFormat(AudioOutputMixer.SampleRate);
                uint captureFlags = CoreAudioCom.StreamFlagAutoConvert | CoreAudioCom.StreamFlagSrcQuality;
                try
                {
                    client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, captureFlags,
                        CoreAudioCom.BufferDuration, 0, &stereo48k, null);
                    format = CoreAudioCom.Describe(&stereo48k);
                }
                catch (COMException)
                {
                    client.GetMixFormat(&mixFormat);
                    format = CoreAudioCom.Describe(mixFormat);
                    client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, 0u,
                        CoreAudioCom.BufferDuration, 0, mixFormat, null);
                }
            }
            else
            {
                client.GetMixFormat(&mixFormat);
                format = CoreAudioCom.Describe(mixFormat);
                client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, CoreAudioCom.StreamFlagLoopback,
                    CoreAudioCom.BufferDuration, 0, mixFormat, null);
            }

            _pump.WarnOnRateMismatch(format);
            capture = CoreAudioCom.GetCaptureClient(client);
            _pump.Prepare(format.SampleRate, enableTap: true);
            client.Start();
            started = true;
            _status = string.Empty;
            _running = true;

            _pump.Run(capture, format, cancellation);
        }
        catch (Exception failure)
        {
            _status = "Устройство недоступно";
            _analyzer.Reset();
            Trace.WriteLine($"[audio] {(_isCapture ? "capture" : "loopback")} unavailable: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            _running = false;
            if (started)
                CoreAudioCom.StopClient(client);

            if (mixFormat != null)
                CoreAudioCom.CoTaskMemFree((nint)mixFormat);

            CoreAudioCom.ReleaseCom(capture);
            CoreAudioCom.ReleaseCom(client);
            CoreAudioCom.ReleaseCom(device);
            CoreAudioCom.ReleaseCom(enumerator);
            _pump.Clear();
        }
    }
}
