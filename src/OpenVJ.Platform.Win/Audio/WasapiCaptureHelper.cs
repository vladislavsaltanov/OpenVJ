using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;
using Windows.Win32.UI.Shell.PropertiesSystem;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// Shared Core Audio COM helpers and zero-alloc PCM downmix/silence pump used by both device and per-process
/// WASAPI capture sources so endpoint activation, downmix math, and idle decay never diverge.
/// </summary>
internal static partial class CoreAudioCom
{
    internal const long BufferDuration = 1_000_000;          // 100 ms in 100 ns REFERENCE_TIME units
    internal const uint StreamFlagLoopback = 0x00020000;      // AUDCLNT_STREAMFLAGS_LOOPBACK
    internal const uint StreamFlagSrcQuality = 0x08000000;    // AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY
    internal const uint StreamFlagAutoConvert = 0x80000000;   // AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
    internal const uint BufferFlagSilent = 0x00000002;        // AUDCLNT_BUFFERFLAGS_SILENT
    internal const uint ClsContextAll = 0x17;                 // CLSCTX_ALL
    internal const int AudclntDeviceInvalidated = unchecked((int)0x88890004);

    internal const ushort WaveFormatPcm = 0x0001;
    internal const ushort WaveFormatIeeeFloat = 0x0003;
    internal const ushort WaveFormatExtensible = 0xFFFE;
    internal const float PcmScale = 1f / 32768f;

    private static readonly Guid MmDeviceEnumeratorClassId = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    internal static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");

    /// <summary>[Query] Instantiates the Core Audio device enumerator via ole32.dll.</summary>
    internal static IMMDeviceEnumerator CreateDeviceEnumerator()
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
            Marshal.Release(pointer);
        }
    }

    /// <summary>[Query] Resolves either an explicit endpoint ID or the default render/capture endpoint.</summary>
    internal static unsafe IMMDevice OpenEndpoint(IMMDeviceEnumerator enumerator, string? deviceId, bool isCapture)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            IMMDevice explicitDevice;
            fixed (char* ptr = deviceId)
                enumerator.GetDevice(new PCWSTR(ptr), out explicitDevice);

            return explicitDevice
                ?? throw new InvalidOperationException($"Audio endpoint '{deviceId}' returned null.");
        }

        EDataFlow flow = isCapture ? EDataFlow.eCapture : EDataFlow.eRender;
        enumerator.GetDefaultAudioEndpoint(flow, ERole.eMultimedia, out IMMDevice defaultDevice);
        return defaultDevice
            ?? throw new InvalidOperationException("The default audio endpoint has no IMMDevice.");
    }

    /// <summary>[Query] Reads the opaque Windows endpoint identifier; caller never manages CoTaskMem.</summary>
    internal static unsafe string? ReadDeviceId(IMMDevice device)
    {
        PWSTR id = default;
        device.GetId(&id);
        if (id.Value == null)
            return null;

        try
        {
            return id.ToString();
        }
        finally
        {
            CoTaskMemFree((nint)id.Value);
        }
    }

    /// <summary>[Query] Reads the human-readable endpoint name from the device property store.</summary>
    internal static unsafe string ReadFriendlyName(IMMDevice device, string fallback)
    {
        IPropertyStore? store = null;
        PROPVARIANT value = default;
        try
        {
            device.OpenPropertyStore(STGM.STGM_READ, out store);
            if (store is null)
                return fallback;

            PROPERTYKEY key = PInvoke.PKEY_Device_FriendlyName;
            store.GetValue(&key, out value);
            if (value.vt == VARENUM.VT_LPWSTR && value.pwszVal.Value != null)
            {
                string name = value.pwszVal.ToString();
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }
        catch (COMException)
        {
            // Degrade to fallback name when driver properties are unreadable.
        }
        finally
        {
            PInvoke.PropVariantClear(ref value);
            ReleaseCom(store);
        }

        return fallback;
    }

    /// <summary>[Query] Activates <see cref="IAudioClient"/> from an <see cref="IMMDevice"/>.</summary>
    internal static IAudioClient ActivateClient(IMMDevice device)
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

    /// <summary>[Query] Obtains the capture client service from an initialized <see cref="IAudioClient"/>.</summary>
    internal static IAudioCaptureClient GetCaptureClient(IAudioClient client)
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

    /// <summary>[Command] Best-effort stop before releasing COM interfaces.</summary>
    internal static void StopClient(IAudioClient? client)
    {
        if (client is null)
            return;

        try
        {
            client.Stop();
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] client stop failed: {failure.GetType().Name}: {failure.Message}");
        }
    }

    /// <summary>[Query] Reduces a Core Audio WAVEFORMATEX pointer into validated channel/sample metadata.</summary>
    internal static unsafe MixFormat Describe(WAVEFORMATEX* format)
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

    /// <summary>[Query] Builds an explicit stereo 32-bit float WAVEFORMATEX for process loopback activation.</summary>
    internal static WAVEFORMATEX CreateStereoFloatFormat(int sampleRate)
    {
        const ushort channels = 2;
        const ushort bits = 32;
        ushort blockAlign = channels * (bits / 8);
        return new WAVEFORMATEX
        {
            wFormatTag = WaveFormatIeeeFloat,
            nChannels = channels,
            nSamplesPerSec = (uint)sampleRate,
            nAvgBytesPerSec = (uint)sampleRate * blockAlign,
            nBlockAlign = blockAlign,
            wBitsPerSample = bits,
            cbSize = 0,
        };
    }

    /// <summary>[Query] Averages interleaved float frames into mono samples in [-1, 1].</summary>
    internal static void DownmixFloat(ReadOnlySpan<byte> interleaved, int frames, int channels, float scale, Span<float> mono)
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

    /// <summary>[Query] Averages interleaved 16-bit PCM frames into normalized mono float samples.</summary>
    internal static void DownmixPcm16(ReadOnlySpan<byte> interleaved, int frames, int channels, float scale, Span<float> mono)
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

    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    internal static partial void CoTaskMemFree(nint pv);

    internal static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}

/// <summary>
/// Drains <see cref="IAudioCaptureClient"/> packets into a <see cref="SpectrumAnalyzer"/> and optional
/// <see cref="PcmTap"/> using preallocated chunk buffers, synthesizing wall-clock silence when idle.
/// </summary>
internal sealed class WasapiPcmPump
{
    private const int PollMilliseconds = 5;

    private readonly SpectrumAnalyzer _analyzer;
    private readonly TimeProvider _time;
    private readonly AudioOutputMixer? _outputMixer;
    private readonly string? _streamKey;

    private float[] _mono = [];
    private float[] _stereoFloat = [];
    private byte[] _stereo = [];
    private byte[] _silence = [];
    private volatile PcmTap? _tap;

    internal WasapiPcmPump(SpectrumAnalyzer analyzer, TimeProvider time,
        AudioOutputMixer? outputMixer = null, string? streamKey = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _outputMixer = outputMixer;
        _streamKey = streamKey;
    }

    internal PcmTap? Tap => _tap;

    // Optional drift diagnostics (OPENVJ_AUDIO_DRIFT_LOG=<csv>): per-packet device position vs QPC
    // position vs wall-clock drain time, to measure device-clock skew over long takes.
    private static readonly string? DriftLogPath = Environment.GetEnvironmentVariable("OPENVJ_AUDIO_DRIFT_LOG");
    private static StreamWriter? _driftWriter;
    private static readonly object _driftGate = new();
    private static int _driftLines;

    private void LogDriftPacket(ulong deviceQpcPosition, ulong devicePosition, uint frames, uint flags, int sampleRate)
    {
        if (DriftLogPath is null)
            return;

        lock (_driftGate)
        {
            _driftWriter ??= new StreamWriter(
                new FileStream(DriftLogPath, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024))
            {
                AutoFlush = false,
            };
            if (_driftLines == 0)
                _driftWriter.WriteLine("wallQpc,devicePos,qpcPos,frames,flags,sampleRate");
            _driftWriter.WriteLine(
                $"{_time.GetTimestamp()},{devicePosition},{deviceQpcPosition},{frames},{flags},{sampleRate}");
            if (++_driftLines % 256 == 0)
                _driftWriter.Flush();
        }
    }

    internal void Prepare(int sampleRate, bool enableTap)
    {
        _mono = new float[Math.Max(sampleRate / 5, 1024)];
        _stereoFloat = _outputMixer is not null ? new float[_mono.Length * AudioOutputMixer.Channels] : [];
        _stereo = enableTap ? new byte[_mono.Length * 4] : [];
        _silence = enableTap ? new byte[_mono.Length * 4] : [];
        _tap = enableTap ? new PcmTap(sampleRate) : null;
    }

    internal void Clear()
    {
        _tap = null;
        _mono = [];
        _stereoFloat = [];
        _stereo = [];
        _silence = [];
    }

    internal void WarnOnRateMismatch(in MixFormat format)
    {
        if (format.SampleRate == _analyzer.SampleRate)
            return;

        Trace.WriteLine($"[audio] mix rate {format.SampleRate} Hz differs from the analyzer's {_analyzer.SampleRate} Hz: band edges scale by {format.SampleRate / (double)_analyzer.SampleRate:F3}.");
    }

    /// <summary>[Command] Drains available packets and fills idle wall-clock silence until cancelled or aborted.</summary>
    internal void Run(IAudioCaptureClient capture, in MixFormat format, CancellationToken cancellation, Func<bool>? shouldAbort = null)
    {
        long startedAt = _time.GetTimestamp();
        long pushed = 0;

        while (!cancellation.IsCancellationRequested)
        {
            if (shouldAbort is not null && shouldAbort())
                return;

            pushed += Drain(capture, format, cancellation);
            pushed += FillIdleGap(startedAt, pushed, format);
            Thread.Sleep(PollMilliseconds);
        }
    }

    // [Query] Samples synthesized to keep spectral release envelopes moving during silent loopback periods.
    private int FillIdleGap(long startedAt, long pushed, in MixFormat format)
    {
        long expected = (long)(_time.GetElapsedTime(startedAt).TotalSeconds * format.SampleRate);
        long deficit = expected - pushed;

        // 50 ms of slack prevents engine jitter from injecting silence into live audio.
        int threshold = Math.Max(format.SampleRate / 20, 1);
        if (deficit < threshold)
            return 0;

        int fill = (int)Math.Min(deficit, Math.Max(format.SampleRate / 10, 1));
        PushSilence(fill);
        return fill;
    }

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
            LogDriftPacket(qcpPosition, devicePosition, frames, flags, format.SampleRate);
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

    private unsafe int Publish(byte* data, uint frameCount, uint flags, in MixFormat format)
    {
        int frames = (int)frameCount;
        if (frames <= 0)
            return 0;

        if ((flags & CoreAudioCom.BufferFlagSilent) != 0 || data == null)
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
                CoreAudioCom.DownmixFloat(slice, chunk, channels, format.ChannelScale, mono);
            else
                CoreAudioCom.DownmixPcm16(slice, chunk, channels, format.ChannelScale, mono);

            _analyzer.Push(mono.AsSpan(0, chunk));

            if (_outputMixer is not null && !string.IsNullOrEmpty(_streamKey)
                && format.SampleRate == AudioOutputMixer.SampleRate)
            {
                ForwardStereoFloat(slice, chunk, format);
            }

            if (tap is not null && stereo.Length >= chunk * 4)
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

    private void ForwardStereoFloat(ReadOnlySpan<byte> interleaved, int frames, in MixFormat format)
    {
        if (format.IsFloat && format.Channels == 2)
        {
            _outputMixer!.PushPcm(_streamKey!, MemoryMarshal.Cast<byte, float>(interleaved));
            return;
        }

        if (_stereoFloat.Length < frames * 2)
            return;

        Span<float> dst = _stereoFloat.AsSpan(0, frames * 2);
        if (format.IsFloat)
        {
            ReadOnlySpan<float> src = MemoryMarshal.Cast<byte, float>(interleaved);
            int ch = format.Channels;
            for (int f = 0; f < frames; f++)
            {
                int s = f * ch;
                dst[f * 2] = src[s];
                dst[f * 2 + 1] = ch > 1 ? src[s + 1] : src[s];
            }
        }
        else
        {
            ReadOnlySpan<short> src = MemoryMarshal.Cast<byte, short>(interleaved);
            int ch = format.Channels;
            for (int f = 0; f < frames; f++)
            {
                int s = f * ch;
                float l = src[s] * CoreAudioCom.PcmScale;
                float r = ch > 1 ? src[s + 1] * CoreAudioCom.PcmScale : l;
                dst[f * 2] = l;
                dst[f * 2 + 1] = r;
            }
        }

        _outputMixer!.PushPcm(_streamKey!, dst);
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
            if (tap is not null && silence.Length >= chunk * 4)
                tap.Write(silence.AsSpan(0, chunk * 4));
            frames -= chunk;
        }
    }
}
