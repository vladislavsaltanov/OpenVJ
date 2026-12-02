using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace OpenVJ.Platform.Win.Decode;

/// <summary>
/// Analysis-only Media Foundation audio reader for live video playback (<c>src.file:*</c> and <c>gen.video_loop</c>):
/// extracts PCM synced to <see cref="AudioPlaybackState"/> play/pause/seek/loop without opening a speaker output,
/// decays smoothly toward 0 while paused, and handles audio-less clips (<c>MF_E_INVALIDSTREAMNUMBER</c>) cleanly.
/// </summary>
public sealed class LiveVideoAudioAnalyzer : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint FirstAudioStream = 0xFFFFFFFD;
    private const uint AllStreams = 0xFFFFFFFE;
    private const uint StreamFlagEndOfStream = 2;
    private const uint StreamFlagError = 1;
    private const int MfEInvalidStreamNumber = unchecked((int)0xC00D36B3);
    private const int MfEAtEndOfStream = unchecked((int)0xC00D36BB);
    private const int IdlePollMilliseconds = 15;
    private const int ShutdownTimeoutMilliseconds = 2000;
    private const double LookaheadSeconds = 0.08;
    private const double SeekThresholdSeconds = 0.25;
    private const double SeekPrerollToleranceSeconds = 0.02;

    private readonly string _path;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly Func<AudioPlaybackState> _readPlayback;
    private readonly TimeProvider _time;
    private readonly AudioOutputMixer? _outputMixer;
    private readonly string? _streamKey;
    private readonly object _gate = new();

    private CancellationTokenSource? _lifecycle;
    private Thread? _thread;
    private volatile bool _hasAudioTrack;
    private volatile string _status = string.Empty;
    private bool _disposed;

    public LiveVideoAudioAnalyzer(string path, SpectrumAnalyzer analyzer,
        Func<AudioPlaybackState> readPlayback, TimeProvider? time = null,
        AudioOutputMixer? outputMixer = null, string? streamKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _readPlayback = readPlayback ?? throw new ArgumentNullException(nameof(readPlayback));
        _time = time ?? TimeProvider.System;
        _outputMixer = outputMixer;
        _streamKey = streamKey;
    }

    /// <summary>[Query] True once the file's audio stream is open and ready.</summary>
    public bool HasAudioTrack => _hasAudioTrack;

    /// <summary>[Query] Concise status message (<c>"Нет аудиодорожки"</c> for silent clips, <c>""</c> when active).</summary>
    public string Status => _status;

    /// <summary>[Command] Starts the background MTA decode/sync thread and returns immediately.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
                throw new InvalidOperationException("The video audio analyzer is already started.");

            var lifecycle = new CancellationTokenSource();
            _lifecycle = lifecycle;
            CancellationToken cancellation = lifecycle.Token;
            _thread = new Thread(() => RunLoop(cancellation))
            {
                IsBackground = true,
                Name = $"OpenVJ Video Audio ({Path.GetFileName(_path)})",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>[Command] Cancels the sync loop and joins the MTA thread within 2 seconds.</summary>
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

    private unsafe void RunLoop(CancellationToken cancellation)
    {
        bool mfStarted = false;
        IMFSourceReader? reader = null;
        IMFMediaType? native = null;
        IMFMediaType? target = null;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mfStarted = true;

            PInvoke.MFCreateSourceReaderFromURL(_path, null, out reader);
            reader.SetStreamSelection(AllStreams, false);

            try
            {
                reader.SetStreamSelection(FirstAudioStream, true);
                reader.GetNativeMediaType(FirstAudioStream, 0, out native);
            }
            catch (COMException missingAudio) when (missingAudio.HResult == MfEInvalidStreamNumber)
            {
                // Clips without an audio track are normal in VJ workflows; report status and emit silence cleanly.
                _hasAudioTrack = false;
                _status = "Нет аудиодорожки";
                _analyzer.Reset();
                return;
            }

            if (native is null)
            {
                _hasAudioTrack = false;
                _status = "Нет аудиодорожки";
                _analyzer.Reset();
                return;
            }

            AudioTrackOptions pcmFormat = ConfigurePcmOutput(reader, native, _analyzer.SampleRate, out target);
            _hasAudioTrack = true;
            _status = string.Empty;

            SyncPlaybackLoop(reader, pcmFormat, cancellation);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (COMException comFailure) when (comFailure.HResult == MfEInvalidStreamNumber)
        {
            _hasAudioTrack = false;
            _status = "Нет аудиодорожки";
            _analyzer.Reset();
        }
        catch (Exception failure)
        {
            _hasAudioTrack = false;
            _status = "Аудиодорожка недоступна";
            _analyzer.Reset();
            Trace.WriteLine($"[audio] live video track unavailable ({Path.GetFileName(_path)}): {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            ReleaseCom(target);
            ReleaseCom(native);
            ReleaseCom(reader);
            if (mfStarted)
                PInvoke.MFShutdown();
        }
    }

    private static AudioTrackOptions ConfigurePcmOutput(
        IMFSourceReader reader, IMFMediaType native, int desiredSampleRate, out IMFMediaType? configuredTarget)
    {
        configuredTarget = null;
        uint nativeRate = GetUint32(native, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)desiredSampleRate);
        int requestedRate = desiredSampleRate > 0 ? desiredSampleRate : AudioOutputMixer.SampleRate;

        // Uniform 48 kHz 2 ch IEEE Float32 ensures clips of any native rate/channels mix cleanly without pitch shift.
        IMFMediaType floatTarget = CreateAudioType(Audio.CoreAudioCom.SubTypeIeeeFloat, (uint)requestedRate, channels: 2, bitsPerSample: 32);
        try
        {
            unsafe
            {
                reader.SetCurrentMediaType(FirstAudioStream, null, floatTarget);
            }
            configuredTarget = floatTarget;
            return new AudioTrackOptions(requestedRate, 2, 32);
        }
        catch (COMException)
        {
            ReleaseCom(floatTarget);
        }

        IMFMediaType pcm48Target = CreateAudioType(PInvoke.MFAudioFormat_PCM, (uint)requestedRate, channels: 2, bitsPerSample: 16);
        try
        {
            unsafe
            {
                reader.SetCurrentMediaType(FirstAudioStream, null, pcm48Target);
            }
            configuredTarget = pcm48Target;
            return new AudioTrackOptions(requestedRate, 2, 16);
        }
        catch (COMException)
        {
            ReleaseCom(pcm48Target);
        }

        // Fall back to the stream's native sample rate if the MF resampler DSP rejects rate conversion.
        int fallbackRate = checked((int)nativeRate);
        IMFMediaType nativeRateTarget = CreateAudioType(PInvoke.MFAudioFormat_PCM, nativeRate, channels: 2, bitsPerSample: 16);
        try
        {
            unsafe
            {
                reader.SetCurrentMediaType(FirstAudioStream, null, nativeRateTarget);
            }
            configuredTarget = nativeRateTarget;
            return new AudioTrackOptions(fallbackRate, 2, 16);
        }
        catch (COMException)
        {
            ReleaseCom(nativeRateTarget);
            reader.SetCurrentMediaType(FirstAudioStream, native);
            int ch = checked((int)GetUint32(native, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, 2));
            int bits = checked((int)GetUint32(native, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, 16));
            return new AudioTrackOptions(fallbackRate, ch, bits);
        }
    }

    private void SyncPlaybackLoop(IMFSourceReader reader, AudioTrackOptions format, CancellationToken cancellation)
    {
        float[] mono = new float[Math.Max(format.SampleRate / 5, 1024)];
        float[] stereoScratch = _outputMixer is not null ? new float[mono.Length * AudioOutputMixer.Channels] : [];
        int bytesPerFrame = Math.Max(format.BlockAlign, format.Channels * (format.BitsPerSample / 8));
        double audioCursorSeconds = 0;
        bool reachedEos = false;
        bool wasPaused = true;
        double discardPrerollBeforeSeconds = -1;
        long lastIdleStamp = _time.GetTimestamp();

        while (!cancellation.IsCancellationRequested)
        {
            AudioPlaybackState playback = _readPlayback();
            if (!playback.HasVideo)
            {
                if (!wasPaused)
                    ClearOutputRing();
                wasPaused = true;
                audioCursorSeconds = 0;
                discardPrerollBeforeSeconds = -1;
                AdvanceIdleStep(ref lastIdleStamp);
                if (cancellation.WaitHandle.WaitOne(IdlePollMilliseconds))
                    return;
                continue;
            }

            if (Math.Abs(playback.PositionSeconds - audioCursorSeconds) > SeekThresholdSeconds)
            {
                SeekReader(reader, playback.PositionSeconds);
                audioCursorSeconds = playback.PositionSeconds;
                reachedEos = false;
                discardPrerollBeforeSeconds = Math.Max(0, playback.PositionSeconds - SeekPrerollToleranceSeconds);
                _analyzer.Reset();
                ClearOutputRing();
            }

            if (playback.IsPaused)
            {
                if (!wasPaused)
                {
                    wasPaused = true;
                    lastIdleStamp = _time.GetTimestamp();
                    ClearOutputRing();
                }

                AdvanceIdleStep(ref lastIdleStamp);
                if (cancellation.WaitHandle.WaitOne(IdlePollMilliseconds))
                    return;
                continue;
            }

            wasPaused = false;
            lastIdleStamp = _time.GetTimestamp();

            if (reachedEos)
            {
                AdvanceIdleStep(ref lastIdleStamp);
                if (cancellation.WaitHandle.WaitOne(IdlePollMilliseconds))
                    return;
                continue;
            }

            while (!cancellation.IsCancellationRequested && audioCursorSeconds < playback.PositionSeconds + LookaheadSeconds)
            {
                int readResult = ReadOneSample(reader, format, bytesPerFrame, mono, stereoScratch,
                    discardPrerollBeforeSeconds, out double sampleDurationSeconds, out double sampleStartSeconds);
                if (readResult < 0)
                {
                    reachedEos = true;
                    break;
                }

                if (readResult == 0)
                    continue;

                if (discardPrerollBeforeSeconds >= 0 && sampleStartSeconds >= 0
                    && sampleStartSeconds + sampleDurationSeconds >= discardPrerollBeforeSeconds)
                {
                    discardPrerollBeforeSeconds = -1;
                }

                if (sampleStartSeconds >= 0 && Math.Abs(sampleStartSeconds - audioCursorSeconds) > 0.25)
                    audioCursorSeconds = sampleStartSeconds + sampleDurationSeconds;
                else
                    audioCursorSeconds += sampleDurationSeconds;
            }

            if (cancellation.WaitHandle.WaitOne(5))
                return;
        }
    }

    private void ClearOutputRing()
    {
        if (_outputMixer is not null && !string.IsNullOrEmpty(_streamKey))
            _outputMixer.ClearStream(_streamKey);
    }

    private void AdvanceIdleStep(ref long lastStamp)
    {
        double elapsed = _time.GetElapsedTime(lastStamp).TotalSeconds;
        lastStamp = _time.GetTimestamp();
        if (elapsed > 0)
            _analyzer.AdvanceIdle(Math.Min(elapsed, 0.1));
    }

    private static unsafe void SeekReader(IMFSourceReader reader, double seconds)
    {
        long hns = (long)(Math.Max(0, seconds) * 10_000_000.0);
        Guid guidNull = Guid.Empty;
        PROPVARIANT position = default;
        position.vt = VARENUM.VT_I8;
        position.hVal = hns;
        reader.Flush(FirstAudioStream);
        reader.SetCurrentPosition(&guidNull, in position);
    }

    private unsafe int ReadOneSample(IMFSourceReader reader, AudioTrackOptions format, int bytesPerFrame, float[] mono,
        float[] stereoScratch, double skipBeforeSeconds, out double sampleDurationSeconds, out double sampleStartSeconds)
    {
        sampleDurationSeconds = 0;
        sampleStartSeconds = -1;
        IMFSample? sample = null;

        try
        {
            reader.ReadSample(FirstAudioStream, 0, out _, out uint flags, out long timestamp, out sample);

            if ((flags & (StreamFlagEndOfStream | StreamFlagError)) != 0)
                return -1;

            if (sample is null)
                return 0;

            IMFMediaBuffer? buffer = null;
            try
            {
                sample.ConvertToContiguousBuffer(out buffer);
                buffer.Lock(out byte* data, out _, out uint length);
                try
                {
                    int frames = checked((int)(length / (uint)bytesPerFrame));
                    if (frames <= 0)
                        return 0;

                    sampleDurationSeconds = frames / (double)format.SampleRate;
                    sampleStartSeconds = timestamp >= 0 ? timestamp / 10_000_000.0 : -1;
                    if (skipBeforeSeconds >= 0 && sampleStartSeconds >= 0 && sampleStartSeconds + sampleDurationSeconds < skipBeforeSeconds)
                        return frames; // discard stale keyframe pre-roll before target position after explicit seek

                    ReadOnlySpan<byte> bytes = new(data, frames * bytesPerFrame);
                    PushDecodedFrames(bytes, frames, format, mono, stereoScratch);
                    return frames;
                }
                finally
                {
                    buffer.Unlock();
                }
            }
            finally
            {
                ReleaseCom(buffer);
            }
        }
        catch (COMException ex) when (ex.HResult == MfEAtEndOfStream)
        {
            return -1;
        }
        finally
        {
            ReleaseCom(sample);
        }
    }

    private void PushDecodedFrames(ReadOnlySpan<byte> interleaved, int frames, AudioTrackOptions format,
        float[] mono, float[] stereoScratch)
    {
        int channels = Math.Max(format.Channels, 1);
        int frameBytes = Math.Max(format.BlockAlign, channels * (format.BitsPerSample / 8));
        float scale = 1f / channels;
        bool forwardStereo = _outputMixer is not null && !string.IsNullOrEmpty(_streamKey)
            && format.SampleRate == AudioOutputMixer.SampleRate;
        int offset = 0;
        int remaining = frames;

        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, mono.Length);
            ReadOnlySpan<byte> slice = interleaved.Slice(offset * frameBytes, chunk * frameBytes);
            if (format.BitsPerSample == 32)
                Audio.CoreAudioCom.DownmixFloat(slice, chunk, channels, scale, mono);
            else
                Audio.CoreAudioCom.DownmixPcm16(slice, chunk, channels, scale, mono);

            _analyzer.Push(mono.AsSpan(0, chunk));

            if (forwardStereo)
            {
                if (format.BitsPerSample == 32 && channels == 2)
                {
                    _outputMixer!.PushPcm(_streamKey!, MemoryMarshal.Cast<byte, float>(slice));
                }
                else if (stereoScratch.Length >= chunk * 2)
                {
                    ConvertToStereoFloat(slice, chunk, channels, format.BitsPerSample, stereoScratch);
                    _outputMixer!.PushPcm(_streamKey!, stereoScratch.AsSpan(0, chunk * 2));
                }
            }

            offset += chunk;
            remaining -= chunk;
        }
    }

    private static void ConvertToStereoFloat(
        ReadOnlySpan<byte> interleaved, int frames, int channels, int bitsPerSample, Span<float> dst)
    {
        if (bitsPerSample == 32)
        {
            ReadOnlySpan<float> src = MemoryMarshal.Cast<byte, float>(interleaved);
            for (int f = 0; f < frames; f++)
            {
                int s = f * channels;
                dst[f * 2] = src[s];
                dst[f * 2 + 1] = channels > 1 ? src[s + 1] : src[s];
            }
            return;
        }

        ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(interleaved);
        for (int f = 0; f < frames; f++)
        {
            int s = f * channels;
            float l = pcm[s] * Audio.CoreAudioCom.PcmScale;
            float r = channels > 1 ? pcm[s + 1] * Audio.CoreAudioCom.PcmScale : l;
            dst[f * 2] = l;
            dst[f * 2 + 1] = r;
        }
    }

    private static IMFMediaType CreateAudioType(Guid subtype, uint sampleRate, int channels, int bitsPerSample)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type);
        try
        {
            type.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Audio);
            type.SetGUID(PInvoke.MF_MT_SUBTYPE, subtype);
            int blockAlign = channels * (bitsPerSample / 8);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)channels);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)bitsPerSample);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)blockAlign);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, sampleRate * (uint)blockAlign);
            return type;
        }
        catch
        {
            ReleaseCom(type);
            throw;
        }
    }

    private static uint GetUint32(IMFMediaType type, Guid key, uint fallback)
    {
        try
        {
            type.GetUINT32(key, out uint value);
            return value == 0 ? fallback : value;
        }
        catch
        {
            return fallback;
        }
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
