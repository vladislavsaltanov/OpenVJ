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
/// Standalone Media Foundation audio-file player/analyzer behind <c>ctrl.audio_file</c>: decodes any MF-supported
/// audio file (mp3/wav/m4a/flac/...) on an MTA background thread, paces playback to the wall clock, honors live
/// play/pause, loop, volume and start-offset options, feeds the per-stream <see cref="SpectrumAnalyzer"/> and
/// pushes 48 kHz stereo float PCM into the Output mixer when a route exists.
/// </summary>
public sealed class LiveAudioFileAnalyzer : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint FirstAudioStream = 0xFFFFFFFD;
    private const uint AllStreams = 0xFFFFFFFE;
    private const uint StreamFlagEndOfStream = 2;
    private const uint StreamFlagError = 1;
    private const int MfEInvalidStreamNumber = unchecked((int)0xC00D36B3);
    private const int MfEAtEndOfStream = unchecked((int)0xC00D36BB);
    private const int IdlePollMilliseconds = 8;
    private const int PlayingPollMilliseconds = 5;
    private const int ShutdownTimeoutMilliseconds = 2000;
    private const uint MediaSourceStream = 0xFFFFFFFF;
    private const double LookaheadSeconds = 0.09;
    private const double StartSeekThresholdSeconds = 0.05;

    private readonly string _path;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly Func<AudioFileOptions> _readOptions;
    private readonly TimeProvider _time;
    private readonly AudioOutputMixer? _outputMixer;
    private readonly string? _streamKey;
    private readonly object _gate = new();

    private CancellationTokenSource? _lifecycle;
    private Thread? _thread;
    private volatile bool _hasAudioTrack;
    private volatile string _status = string.Empty;
    private double _durationSeconds;
    private double _positionSeconds;
    private bool _playbackActive;
    private bool _disposed;

    public LiveAudioFileAnalyzer(string path, SpectrumAnalyzer analyzer,
        Func<AudioFileOptions> readOptions, TimeProvider? time = null,
        AudioOutputMixer? outputMixer = null, string? streamKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _readOptions = readOptions ?? throw new ArgumentNullException(nameof(readOptions));
        _time = time ?? TimeProvider.System;
        _outputMixer = outputMixer;
        _streamKey = streamKey;
    }

    /// <summary>[Query] True once the file's audio stream is open and ready.</summary>
    public bool HasAudioTrack => _hasAudioTrack;

    /// <summary>[Query] Concise stream status (<c>""</c> while active, localized failure text otherwise).</summary>
    public string Status => _status;

    /// <summary>[Query] Current transport snapshot: playback position, track duration and whether audio is playing.</summary>
    public bool TryGetState(out AudioFileState state)
    {
        if (!_hasAudioTrack)
        {
            state = default;
            return false;
        }

        state = new AudioFileState(
            Volatile.Read(ref _positionSeconds),
            Volatile.Read(ref _durationSeconds),
            Volatile.Read(ref _playbackActive));
        return true;
    }

    /// <summary>[Command] Starts the background MTA decode thread and returns immediately.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
                throw new InvalidOperationException("The audio file analyzer is already started.");

            var lifecycle = new CancellationTokenSource();
            _lifecycle = lifecycle;
            CancellationToken cancellation = lifecycle.Token;
            _thread = new Thread(() => RunLoop(cancellation))
            {
                IsBackground = true,
                Name = $"OpenVJ Audio File ({Path.GetFileName(_path)})",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>[Command] Cancels playback and joins the MTA thread within 2 seconds.</summary>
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
            Volatile.Write(ref _durationSeconds, ReadDurationSeconds(reader));
            Volatile.Write(ref _positionSeconds, 0d);
            Volatile.Write(ref _playbackActive, false);
            _hasAudioTrack = true;
            _status = string.Empty;

            PlaybackLoop(reader, pcmFormat, cancellation);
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
            _status = "Ошибка декодирования";
            _analyzer.Reset();
            Trace.WriteLine($"[audio] file playback unavailable ({Path.GetFileName(_path)}): {failure.GetType().Name}: {failure.Message}");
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

    private void PlaybackLoop(IMFSourceReader reader, AudioTrackOptions format, CancellationToken cancellation)
    {
        int sampleRate = Math.Max(format.SampleRate, 1);
        int channels = Math.Max(format.Channels, 1);
        int bytesPerFrame = Math.Max(format.BlockAlign, channels * (format.BitsPerSample / 8));
        int maxFrames = Math.Max(sampleRate / 5, 1024);
        float[] mono = new float[maxFrames];
        float[] stereoScratch = _outputMixer is not null ? new float[maxFrames * AudioOutputMixer.Channels] : [];
        bool canForwardStereo = _outputMixer is not null && !string.IsNullOrEmpty(_streamKey)
            && sampleRate == AudioOutputMixer.SampleRate;

        double audioCursorSeconds = 0;
        double wallPositionSeconds = 0;
        double pausePositionSeconds = 0;
        double lastStartSeconds = double.NaN;
        bool reachedEos = false;
        bool firstPass = true;
        bool wasPlaying = false;
        bool resumeNeedsSeek = false;
        long lastStamp = _time.GetTimestamp();

        while (!cancellation.IsCancellationRequested)
        {
            AudioFileOptions options = _readOptions();
            float volume = float.IsFinite(options.Volume) ? Math.Clamp(options.Volume, 0f, 2f) : 1f;
            double startSeconds = double.IsFinite(options.StartSeconds)
                ? Math.Clamp(options.StartSeconds, 0d, 3600d)
                : 0d;

            if (firstPass || Math.Abs(startSeconds - lastStartSeconds) > StartSeekThresholdSeconds)
            {
                if (!firstPass || startSeconds > 0.001)
                    SeekReader(reader, startSeconds);
                audioCursorSeconds = startSeconds;
                wallPositionSeconds = startSeconds;
                pausePositionSeconds = startSeconds;
                reachedEos = false;
                resumeNeedsSeek = false;
                ClearOutputRing();
                _analyzer.Reset();
                lastStartSeconds = startSeconds;
                firstPass = false;
                Volatile.Write(ref _positionSeconds, startSeconds);
                Volatile.Write(ref _playbackActive, false);
            }

            long now = _time.GetTimestamp();
            double elapsed = Math.Clamp(_time.GetElapsedTime(lastStamp).TotalSeconds, 0d, 0.25);
            lastStamp = now;

            if (!options.Play)
            {
                if (wasPlaying)
                {
                    pausePositionSeconds = ClampPosition(wallPositionSeconds);
                    resumeNeedsSeek = true;
                    ClearOutputRing();
                    Volatile.Write(ref _positionSeconds, pausePositionSeconds);
                    Volatile.Write(ref _playbackActive, false);
                }
                wasPlaying = false;
                _analyzer.AdvanceIdle(elapsed);
                if (cancellation.WaitHandle.WaitOne(IdlePollMilliseconds))
                    return;
                continue;
            }

            if (!wasPlaying)
            {
                wasPlaying = true;
                if (resumeNeedsSeek)
                {
                    // Resume from the audible pause point instead of the decoded lookahead cursor.
                    SeekReader(reader, pausePositionSeconds);
                    audioCursorSeconds = pausePositionSeconds;
                    wallPositionSeconds = pausePositionSeconds;
                    reachedEos = false;
                    ClearOutputRing();
                    _analyzer.Reset();
                    resumeNeedsSeek = false;
                }
                else
                {
                    wallPositionSeconds = audioCursorSeconds;
                }
                lastStamp = now;
            }
            else
            {
                wallPositionSeconds += elapsed;
            }

            if (reachedEos)
            {
                if (options.Loop)
                {
                    SeekReader(reader, startSeconds);
                    audioCursorSeconds = startSeconds;
                    wallPositionSeconds = startSeconds;
                    pausePositionSeconds = startSeconds;
                    reachedEos = false;
                    ClearOutputRing();
                }
                else
                {
                    Volatile.Write(ref _positionSeconds, ClampPosition(wallPositionSeconds));
                    Volatile.Write(ref _playbackActive, false);
                    _analyzer.AdvanceIdle(elapsed);
                    if (cancellation.WaitHandle.WaitOne(IdlePollMilliseconds))
                        return;
                    continue;
                }
            }

            while (!cancellation.IsCancellationRequested
                && audioCursorSeconds < wallPositionSeconds + LookaheadSeconds)
            {
                int framesRead = ReadOneSample(reader, format, bytesPerFrame, mono, stereoScratch, volume,
                    canForwardStereo, out double durationSeconds);
                if (framesRead < 0)
                {
                    reachedEos = true;
                    break;
                }

                if (framesRead == 0)
                    continue;

                audioCursorSeconds += durationSeconds;
            }

            Volatile.Write(ref _positionSeconds, ClampPosition(wallPositionSeconds));
            Volatile.Write(ref _playbackActive, true);

            if (cancellation.WaitHandle.WaitOne(PlayingPollMilliseconds))
                return;
        }
    }

    private double ClampPosition(double seconds)
    {
        double duration = Volatile.Read(ref _durationSeconds);
        if (!double.IsFinite(seconds) || seconds < 0d)
            return 0d;
        return duration > 0d ? Math.Clamp(seconds, 0d, duration) : seconds;
    }

    private static unsafe double ReadDurationSeconds(IMFSourceReader reader)
    {
        PROPVARIANT prop = default;
        try
        {
            Guid key = PInvoke.MF_PD_DURATION;
            reader.GetPresentationAttribute(MediaSourceStream, in key, out prop);
            long hns = prop.vt == VARENUM.VT_UI8 ? (long)prop.uhVal : prop.vt == VARENUM.VT_I8 ? prop.hVal : 0L;
            return hns > 0 ? hns / (double)TimeSpan.TicksPerSecond : 0d;
        }
        catch (COMException)
        {
            return 0d;
        }
        finally
        {
            PInvoke.PropVariantClear(ref prop);
        }
    }

    private unsafe int ReadOneSample(
        IMFSourceReader reader,
        AudioTrackOptions format,
        int bytesPerFrame,
        float[] mono,
        float[] stereoScratch,
        float volume,
        bool forwardStereo,
        out double durationSeconds)
    {
        durationSeconds = 0;
        IMFSample? sample = null;

        try
        {
            reader.ReadSample(FirstAudioStream, 0, out _, out uint flags, out _, out sample);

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

                    durationSeconds = frames / (double)format.SampleRate;
                    ReadOnlySpan<byte> bytes = new(data, frames * bytesPerFrame);
                    PushDecodedFrames(bytes, frames, format, mono, stereoScratch, volume, forwardStereo);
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

    private void PushDecodedFrames(
        ReadOnlySpan<byte> interleaved,
        int frames,
        AudioTrackOptions format,
        float[] mono,
        float[] stereoScratch,
        float volume,
        bool forwardStereo)
    {
        int channels = Math.Max(format.Channels, 1);
        int frameBytes = Math.Max(format.BlockAlign, channels * (format.BitsPerSample / 8));
        float downmixScale = volume / channels;
        int offset = 0;
        int remaining = frames;

        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, mono.Length);
            ReadOnlySpan<byte> slice = interleaved.Slice(offset * frameBytes, chunk * frameBytes);
            if (format.BitsPerSample == 32)
                Audio.CoreAudioCom.DownmixFloat(slice, chunk, channels, downmixScale, mono);
            else
                Audio.CoreAudioCom.DownmixPcm16(slice, chunk, channels, downmixScale, mono);

            _analyzer.Push(mono.AsSpan(0, chunk));

            if (forwardStereo && stereoScratch.Length >= chunk * AudioOutputMixer.Channels)
            {
                if (format.BitsPerSample == 32 && channels == 2)
                {
                    ReadOnlySpan<float> src = MemoryMarshal.Cast<byte, float>(slice);
                    if (MathF.Abs(volume - 1f) < 1e-4f)
                    {
                        _outputMixer!.PushPcm(_streamKey!, src);
                    }
                    else
                    {
                        Span<float> dst = stereoScratch.AsSpan(0, chunk * 2);
                        for (int i = 0; i < dst.Length; i++)
                            dst[i] = src[i] * volume;
                        _outputMixer!.PushPcm(_streamKey!, dst);
                    }
                }
                else
                {
                    ConvertToStereoFloat(slice, chunk, channels, format.BitsPerSample, volume, stereoScratch);
                    _outputMixer!.PushPcm(_streamKey!, stereoScratch.AsSpan(0, chunk * 2));
                }
            }

            offset += chunk;
            remaining -= chunk;
        }
    }

    private static void ConvertToStereoFloat(
        ReadOnlySpan<byte> interleaved, int frames, int channels, int bitsPerSample, float volume, Span<float> dst)
    {
        if (bitsPerSample == 32)
        {
            ReadOnlySpan<float> src = MemoryMarshal.Cast<byte, float>(interleaved);
            for (int f = 0; f < frames; f++)
            {
                int s = f * channels;
                dst[f * 2] = src[s] * volume;
                dst[f * 2 + 1] = (channels > 1 ? src[s + 1] : src[s]) * volume;
            }
            return;
        }

        ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(interleaved);
        for (int f = 0; f < frames; f++)
        {
            int s = f * channels;
            float l = pcm[s] * Audio.CoreAudioCom.PcmScale * volume;
            float r = (channels > 1 ? pcm[s + 1] * Audio.CoreAudioCom.PcmScale : pcm[s] * Audio.CoreAudioCom.PcmScale) * volume;
            dst[f * 2] = l;
            dst[f * 2 + 1] = r;
        }
    }

    private static AudioTrackOptions ConfigurePcmOutput(
        IMFSourceReader reader, IMFMediaType native, int desiredSampleRate, out IMFMediaType? configuredTarget)
    {
        configuredTarget = null;
        uint nativeRate = GetUint32(native, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)desiredSampleRate);
        int requestedRate = desiredSampleRate > 0 ? desiredSampleRate : AudioOutputMixer.SampleRate;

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

    private void ClearOutputRing()
    {
        if (_outputMixer is not null && !string.IsNullOrEmpty(_streamKey))
            _outputMixer.ClearStream(_streamKey);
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
