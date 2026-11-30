using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// WASAPI loopback capture for the §13 modulation path: the default render endpoint opens a shared-mode
/// <see cref="IAudioClient"/> with the loopback flag, its packets are downmixed to mono float and pushed into a
/// <see cref="SpectrumAnalyzer"/>. The same packets are converted to interleaved stereo int16 and appended to a
/// two-second <see cref="PcmTap"/> for the record path. All Core Audio work runs on one MTA thread this source owns
/// and every interface is released on that thread, mirroring the MF camera source; the analyzer never sees a
/// channel layout or a sample width.
/// Degrade, never fail: a missing endpoint, an unreadable mix format or a dead audio service is logged once and
/// leaves <see cref="IsRunning"/> false, so the renderer keeps its last modulation values and no exception ever
/// reaches the frame path. An idle endpoint renders nothing at all, so silence is filled against wall clock to keep
/// the envelopes releasing in real time.
/// </summary>
public sealed partial class WasapiLoopbackSource : IDisposable
{
    // REFERENCE_TIME is 100 ns units: 100 ms of shared-mode buffer absorbs render-side jitter without adding
    // latency the analyzer cares about (its own window already spans 42.7 ms).
    private const long BufferDuration = 1_000_000;

    // audioclient.h names these as DWORD bits and the coclass CLSID lives in a midl-hosted GUID that CsWin32
    // does not emit; the raw values are pinned here instead of guessing at projected symbol shapes.
    private const uint StreamFlagLoopback = 0x00020000; // AUDCLNT_STREAMFLAGS_LOOPBACK
    private const uint BufferFlagSilent = 0x00000002;   // AUDCLNT_BUFFERFLAGS_SILENT
    private const uint ClsContextAll = 0x17;            // CLSCTX_ALL

    private const ushort WaveFormatPcm = 0x0001;
    private const ushort WaveFormatIeeeFloat = 0x0003;
    private const ushort WaveFormatExtensible = 0xFFFE;
    private const float PcmScale = 1f / 32768f;

    // 5 ms poll: the stream is drained non-blocking, so this only bounds how late a packet is picked up.
    // ponytail: event-driven mode (SetEventHandle) removes the poll; it also adds an audio handle to the
    // lifecycle, which is the part of loopback capture most likely to wedge on a device change.
    private const int PollMilliseconds = 5;

    private const int ShutdownTimeoutMilliseconds = 2000;

    private static readonly Guid MmDeviceEnumeratorClassId = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");

    private readonly SpectrumAnalyzer _analyzer;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    // Sized for one 200 ms device block; a longer block is pushed in chunks, so the ring in the analyzer sees
    // the same mono stream either way and nothing allocates after the format is known.
    private float[] _mono = [];
    private byte[] _stereo = [];
    private byte[] _silence = [];
    private volatile PcmTap? _tap;
    private CancellationTokenSource? _lifecycle;
    private Thread? _thread;
    private volatile bool _running;
    private bool _disposed;

    /// <param name="analyzer">Consumer of the mono blocks; its sample rate defines the band edges.</param>
    /// <param name="time">Clock for the idle-silence pacing; replaceable so the pacing is testable.</param>
    public WasapiLoopbackSource(SpectrumAnalyzer analyzer, TimeProvider? time = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// [Query] True while the capture thread holds a started client. False also means "the endpoint was not
    /// available": the source degrades to no signal instead of failing the start.
    /// </summary>
    public bool IsRunning => _running;

    /// <summary>
    /// [Query] Interleaved stereo int16 at the device rate while capture runs; null before the client starts and
    /// after it stops, so a take opened then records video only.
    /// </summary>
    public AudioTrackOptions? Format
    {
        get
        {
            PcmTap? tap = _tap;
            return tap is null ? null : new AudioTrackOptions(tap.SampleRate, 2, 16);
        }
    }

    /// <summary>[Query] Copies buffered stereo PCM; bytes copied, 0 when not capturing or when empty.</summary>
    public int ReadPcm(Span<byte> destination) => _tap?.Read(destination) ?? 0;

    /// <summary>[Command] Discards buffered PCM so the next take starts at the current wall clock.</summary>
    public void ResetPcm() => _tap?.Reset();

    /// <summary>
    /// [Command] Starts the MTA capture thread and returns immediately. An absent or unusable endpoint does not
    /// throw here: the thread logs once through <see cref="Trace"/> and leaves <see cref="IsRunning"/> false.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
                throw new InvalidOperationException("The loopback source is already started.");

            var lifecycle = new CancellationTokenSource();
            _lifecycle = lifecycle;
            CancellationToken cancellation = lifecycle.Token; // captured now: Stop may null the field
            _thread = new Thread(() => CaptureLoop(cancellation))
            {
                IsBackground = true,
                Name = "OpenVJ WASAPI loopback",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>
    /// [Command] Cancels the pump and joins the capture thread with the same 2 s bound the MF source uses: a
    /// wedged audio service must not hang the close path.
    /// </summary>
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

    // [Command] Everything Core Audio happens here, on the MTA thread this source owns for its whole life.
    // Every failure path collapses into the same message: the loopback is optional, the show is not.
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
            enumerator = CreateDeviceEnumerator();
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            if (device is null)
                throw new InvalidOperationException("The render endpoint has no audio client.");

            client = ActivateClient(device);
            client.GetMixFormat(&mixFormat);
            MixFormat format = Describe(mixFormat);
            WarnOnRateMismatch(format);

            client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, StreamFlagLoopback, BufferDuration, 0, mixFormat, null);
            capture = GetCaptureClient(client);
            _mono = new float[Math.Max(format.SampleRate / 5, 1024)];
            _stereo = new byte[_mono.Length * 4];
            _silence = new byte[_mono.Length * 4]; // stays zero: silent and idle packets reuse it
            client.Start();
            started = true;
            _tap = new PcmTap(format.SampleRate);
            _running = true;

            Pump(capture, format, cancellation);
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] loopback unavailable: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            _running = false;
            _tap = null;
            if (started)
                StopClient(client);

            if (mixFormat != null)
                CoTaskMemFree((nint)mixFormat);

            ReleaseCom(capture);
            ReleaseCom(client);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            _mono = [];
            _stereo = [];
            _silence = [];
        }
    }

    // [Command] Poll pump. The stream is drained first, then wall-clock pacing fills whatever the endpoint did not
    // render: loopback stays silent (no packets at all) while nothing plays, and a frozen envelope would look like
    // a stuck effect rather than silence.
    private void Pump(IAudioCaptureClient capture, in MixFormat format, CancellationToken cancellation)
    {
        long startedAt = _time.GetTimestamp();
        long pushed = 0;

        while (!cancellation.IsCancellationRequested)
        {
            pushed += Drain(capture, format, cancellation);
            pushed += FillIdleGap(startedAt, pushed, format);
            Thread.Sleep(PollMilliseconds);
        }
    }

    // [Query] Samples to synthesise so the analyzer's time base matches wall clock; returns what it pushed.
    private int FillIdleGap(long startedAt, long pushed, in MixFormat format)
    {
        long expected = (long)(_time.GetElapsedTime(startedAt).TotalSeconds * format.SampleRate);
        long deficit = expected - pushed;

        // 50 ms of slack: engine jitter must never inject silence into live audio, only a genuinely idle
        // endpoint may lag wall clock by that much without producing a packet.
        int threshold = Math.Max(format.SampleRate / 20, 1);
        if (deficit < threshold)
            return 0;

        // Capped at 100 ms per pass, so a stalled machine catches up over several passes instead of pushing a
        // multi-second block in one go.
        int fill = (int)Math.Min(deficit, Math.Max(format.SampleRate / 10, 1));
        PushSilence(fill);
        return fill;
    }

    // [Command] Drains every queued packet. Each buffer is released exactly once; a silent packet carries no
    // defined data pointer and is zero-filled at the analyzer boundary.
    private unsafe int Drain(IAudioCaptureClient capture, in MixFormat format, CancellationToken cancellation)
    {
        int pushed = 0;
        while (!cancellation.IsCancellationRequested)
        {
            capture.GetNextPacketSize(out uint packetFrames);
            if (packetFrames == 0)
                return pushed;

            byte* data;
            uint frames;
            uint flags;
            ulong devicePosition;
            ulong qcpPosition;
            capture.GetBuffer(&data, out frames, out flags, &devicePosition, &qcpPosition);
            try
            {
                pushed += Publish(data, frames, flags, format);
            }
            finally
            {
                capture.ReleaseBuffer(frames);
            }
        }

        return pushed;
    }

    // [Command] Interleaved device frames -> mono float -> analyzer, and the same frames -> stereo int16 -> tap.
    // The spectral code never sees channels or sample widths, so a format change cannot leak into the analysis path.
    // ponytail: a mono downmix is what phase-free band energy needs; per-channel analysis (stereo width as a
    // modulation source) is the upgrade path and only touches this method.
    private unsafe int Publish(byte* data, uint frameCount, uint flags, in MixFormat format)
    {
        int frames = (int)frameCount;
        if (frames <= 0)
            return 0;

        if ((flags & BufferFlagSilent) != 0 || data == null)
        {
            PushSilence(frames);
            return frames;
        }

        int channels = format.Channels;
        int frameBytes = channels * format.BytesPerSample;
        ReadOnlySpan<byte> source = new(data, frames * frameBytes);
        float[] mono = _mono;
        byte[] stereo = _stereo;
        PcmTap? tap = _tap;

        int read = 0;
        int remaining = frames;
        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, mono.Length);
            ReadOnlySpan<byte> slice = source.Slice(read * frameBytes, chunk * frameBytes);
            if (format.IsFloat)
                DownmixFloat(slice, chunk, channels, format.ChannelScale, mono);
            else
                DownmixPcm16(slice, chunk, channels, format.ChannelScale, mono);

            _analyzer.Push(mono.AsSpan(0, chunk));

            if (tap is not null)
            {
                Span<byte> pcm = stereo.AsSpan(0, chunk * 4);
                PcmTap.Downmix(slice, chunk, format, pcm);
                tap.Write(pcm);
            }

            read += chunk;
            remaining -= chunk;
        }

        return frames;
    }

    // [Query] Channel mean of interleaved float frames: the analyzer is mono by contract (§13).
    private static void DownmixFloat(ReadOnlySpan<byte> interleaved, int frames, int channels, float scale, Span<float> mono)
    {
        ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(interleaved);
        for (int frame = 0; frame < frames; frame++)
        {
            float sum = 0f;
            int start = frame * channels;
            for (int channel = 0; channel < channels; channel++)
                sum += samples[start + channel];

            mono[frame] = sum * scale;
        }
    }

    // [Query] Channel mean of interleaved 16-bit PCM frames, scaled to -1..1.
    private static void DownmixPcm16(ReadOnlySpan<byte> interleaved, int frames, int channels, float scale, Span<float> mono)
    {
        ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(interleaved);
        for (int frame = 0; frame < frames; frame++)
        {
            float sum = 0f;
            int start = frame * channels;
            for (int channel = 0; channel < channels; channel++)
                sum += samples[start + channel];

            mono[frame] = sum * scale * PcmScale;
        }
    }

    private void PushSilence(int frames)
    {
        float[] mono = _mono;
        byte[] silence = _silence;
        PcmTap? tap = _tap;
        while (frames > 0)
        {
            int chunk = Math.Min(frames, mono.Length);
            mono.AsSpan(0, chunk).Clear();
            _analyzer.Push(mono.AsSpan(0, chunk));
            if (tap is not null)
                tap.Write(silence.AsSpan(0, chunk * 4));
            frames -= chunk;
        }
    }

    // [Query] Device mix format reduced to what the conversion needs, read once per start. The caller keeps the
    // CoTaskMem pointer alive until Initialize has copied it and frees it in its own finally.
    private static unsafe MixFormat Describe(WAVEFORMATEX* format)
    {
        if (format == null)
            throw new InvalidOperationException("The endpoint reported no mix format.");

        ushort tag = format->wFormatTag;
        int channels = format->nChannels;
        int bits = format->wBitsPerSample;
        if (channels is < 1 or > 8)
            throw new NotSupportedException($"A {channels}-channel mix format is not convertible to mono.");

        bool isFloat;
        if (tag == WaveFormatExtensible)
        {
            Guid subFormat = ((WAVEFORMATEXTENSIBLE*)format)->SubFormat;
            isFloat = subFormat == SubTypeIeeeFloat;
            if (!isFloat && subFormat != SubTypePcm)
                throw new NotSupportedException($"The mix sub-format {subFormat} is neither PCM nor IEEE float.");
        }
        else if (tag == WaveFormatIeeeFloat)
        {
            isFloat = true;
        }
        else if (tag == WaveFormatPcm)
        {
            isFloat = false;
        }
        else
        {
            throw new NotSupportedException($"The mix format tag 0x{tag:X4} is neither PCM nor IEEE float.");
        }

        if (isFloat ? bits != 32 : bits != 16)
            throw new NotSupportedException($"A {bits}-bit {(isFloat ? "float" : "PCM")} mix format is not supported.");

        return new MixFormat((int)format->nSamplesPerSec, channels, bits / 8, isFloat, 1f / channels);
    }

    // The analyzer maps bands for its own rate; a 44.1 kHz engine on a 48 kHz analyzer shifts every edge by 8 %,
    // which reads as "the bass is a little high" and is not worth a resampler.
    private void WarnOnRateMismatch(in MixFormat format)
    {
        if (format.SampleRate == _analyzer.SampleRate)
            return;

        Trace.WriteLine($"[audio] mix rate {format.SampleRate} Hz differs from the analyzer's {_analyzer.SampleRate} Hz: band edges scale by {format.SampleRate / (double)_analyzer.SampleRate:F3}.");
    }

    // [Query] COM coclass activation for MMDeviceEnumerator. The CLSID is spelled out, so the one import CsWin32
    // cannot generate is declared by hand against ole32.dll, like MFEnumDeviceSources in MfCameraSource.
    private static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        Guid classId = MmDeviceEnumeratorClassId;
        Guid interfaceId = typeof(IMMDeviceEnumerator).GUID;

        int result = CoCreateInstance(in classId, 0, ClsContextAll, in interfaceId, out nint pointer);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);

        try
        {
            return (IMMDeviceEnumerator)Marshal.GetObjectForIUnknown(pointer);
        }
        finally
        {
            Marshal.Release(pointer); // the RCW holds its own reference now
        }
    }

    // [Query] The endpoint's audio client. The activation parameters stay null: loopback needs no session GUID.
    // CsWin32 projects the trailing void** as an IUnknown out-param, so the RCW is cast instead of wrapped.
    private static IAudioClient ActivateClient(IMMDevice device)
    {
        Guid interfaceId = typeof(IAudioClient).GUID;
        object activated;
        unsafe
        {
            device.Activate(&interfaceId, CLSCTX.CLSCTX_ALL, null, out activated);
        }

        return activated as IAudioClient
            ?? throw new InvalidOperationException("IMMDevice.Activate returned no IAudioClient.");
    }

    // [Query] The capture side of the client: GetService is the only way to reach it, a QueryInterface on the
    // client itself does not expose the packet API.
    private static IAudioCaptureClient GetCaptureClient(IAudioClient client)
    {
        Guid interfaceId = typeof(IAudioCaptureClient).GUID;
        object service;
        unsafe
        {
            client.GetService(&interfaceId, out service);
        }

        return service as IAudioCaptureClient
            ?? throw new InvalidOperationException("IAudioClient.GetService returned no IAudioCaptureClient.");
    }

    // [Command] Stops the stream before the interfaces die; a service that is already gone makes this fail, which
    // is the degraded path we are closing anyway.
    private static void StopClient(IAudioClient? client)
    {
        if (client is null)
            return;

        try
        {
            client.Stop();
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] loopback stop failed: {failure.GetType().Name}: {failure.Message}");
        }
    }

    // CsWin32 0.3.333 does not project a coclass activator for MMDeviceEnumerator, so the one missing import is
    // declared by hand against ole32.dll; the CoTaskMemFree pairing for the mix format lives in the same module.
    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pv);

    // CsWin32 projects COM types as interfaces backed by plain RCWs, so lifetimes are reference counts on the
    // same MTA thread that created them (the MfCameraSource rule).
    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
