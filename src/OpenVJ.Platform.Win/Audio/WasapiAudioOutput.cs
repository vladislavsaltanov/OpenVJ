using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using Windows.Win32.Media.Audio;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// WASAPI shared-mode audio output rendering mixed 48 kHz stereo IEEE float32 frames from an
/// <see cref="AudioOutputMixer"/> into the default Windows render endpoint. Recovers cleanly across
/// <c>AUDCLNT_E_DEVICE_INVALIDATED</c> device swaps and keeps Output VU metering alive even when speakers are absent.
/// </summary>
public sealed class WasapiAudioOutput : IAudioMonitorOutput
{
    private const long RenderBufferDurationHns = 400_000; // 40 ms shared-mode latency budget
    private const int PollMilliseconds = 5;
    private const int OfflineDevicePollMs = 20;
    private const int FallbackChunkFrames = AudioOutputMixer.SampleRate / 50; // 20 ms at 48 kHz
    private const int ShutdownTimeoutMilliseconds = 2000;

    private readonly AudioOutputMixer _mixer;
    private readonly object _gate = new();

    private CancellationTokenSource? _lifecycle;
    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    public WasapiAudioOutput(AudioOutputMixer mixer)
        => _mixer = mixer ?? throw new ArgumentNullException(nameof(mixer));

    /// <summary>[Query] True while a hardware WASAPI render client is actively pulling frames.</summary>
    public bool IsRunning => _running;

    /// <summary>[Command] Starts the dedicated MTA audio render thread and returns immediately.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
                throw new InvalidOperationException("The audio output is already started.");

            var lifecycle = new CancellationTokenSource();
            _lifecycle = lifecycle;
            CancellationToken cancellation = lifecycle.Token;
            _thread = new Thread(() => RenderLoop(cancellation))
            {
                IsBackground = true,
                Name = "OpenVJ WASAPI output",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>[Command] Cancels the render loop and joins the MTA thread within 2 seconds.</summary>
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

    private void RenderLoop(CancellationToken cancellation)
    {
        float[] fallbackBuffer = new float[FallbackChunkFrames * AudioOutputMixer.Channels];

        while (!cancellation.IsCancellationRequested)
        {
            bool connected = PumpDefaultEndpoint(cancellation);
            _running = false;

            if (cancellation.IsCancellationRequested)
                return;

            // Keep Output VU meters draining cleanly even when headphones/speakers disconnect or swap.
            _mixer.RenderMix(fallbackBuffer, FallbackChunkFrames);
            if (cancellation.WaitHandle.WaitOne(connected ? PollMilliseconds : OfflineDevicePollMs))
                return;
        }
    }

    private unsafe bool PumpDefaultEndpoint(CancellationToken cancellation)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioRenderClient? renderClient = null;
        bool started = false;

        try
        {
            enumerator = CoreAudioCom.CreateDeviceEnumerator();
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            if (device is null)
                return false;

            client = CoreAudioCom.ActivateClient(device);
            WAVEFORMATEX stereoFloat = CoreAudioCom.CreateStereoFloatFormat(AudioOutputMixer.SampleRate);
            uint flags = CoreAudioCom.StreamFlagAutoConvert | CoreAudioCom.StreamFlagSrcQuality;

            client.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                flags,
                RenderBufferDurationHns,
                0,
                &stereoFloat,
                null);

            client.GetBufferSize(out uint bufferFrames);
            if (bufferFrames == 0)
                return false;

            renderClient = GetRenderClient(client);
            client.Start();
            started = true;
            _running = true;

            while (!cancellation.IsCancellationRequested)
            {
                client.GetCurrentPadding(out uint padding);
                int writable = Math.Clamp((int)bufferFrames - (int)padding, 0, (int)bufferFrames);
                if (writable > 0)
                {
                    byte* data = null;
                    renderClient.GetBuffer((uint)writable, &data);
                    try
                    {
                        if (data != null)
                        {
                            Span<float> dst = new(data, writable * AudioOutputMixer.Channels);
                            _mixer.RenderMix(dst, writable);
                        }
                    }
                    finally
                    {
                        renderClient.ReleaseBuffer((uint)writable, 0);
                    }
                }

                if (cancellation.WaitHandle.WaitOne(PollMilliseconds))
                    return true;
            }

            return true;
        }
        catch (COMException comEx) when (comEx.HResult == CoreAudioCom.AudclntDeviceInvalidated)
        {
            // Expected when the user switches playback devices or unplugs headphones; outer loop reconnects.
            Trace.WriteLine("[audio] output device invalidated; reconnecting.");
            return true;
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] output unavailable: {failure.GetType().Name}: {failure.Message}");
            return false;
        }
        finally
        {
            _running = false;
            if (started)
                CoreAudioCom.StopClient(client);

            CoreAudioCom.ReleaseCom(renderClient);
            CoreAudioCom.ReleaseCom(client);
            CoreAudioCom.ReleaseCom(device);
            CoreAudioCom.ReleaseCom(enumerator);
        }
    }

    private static IAudioRenderClient GetRenderClient(IAudioClient client)
    {
        Guid iid = typeof(IAudioRenderClient).GUID;
        object service;
        unsafe
        {
            client.GetService(&iid, out service);
        }

        return service as IAudioRenderClient
            ?? throw new InvalidOperationException("IAudioClient.GetService returned no IAudioRenderClient.");
    }
}
