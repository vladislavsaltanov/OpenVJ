using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Owns the MPEG-4 Media Foundation sink and SinkWriter for <see cref="H264HardwareEncoder"/>.
/// Lazily initialized from the first encoded Annex B sample (to extract SPS/PPS) and writes both H.264 video
/// and optional AAC-LC audio (degrading to video-only if AAC setup fails). Not thread-safe: owned exclusively by
/// the submit worker, and finalized/closed after the worker stops.
/// </summary>
internal sealed class H264Mp4Muxer
{
    private const uint InterlaceProgressive = 2;

    private readonly string _path;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitrate;
    private readonly AudioTrackOptions? _audio;

    private IMFByteStream? _muxStream;
    private IMFMediaSink? _muxSink;
    private volatile IMFSinkWriter? _muxWriter;
    private volatile bool _audioUnavailable;

    public H264Mp4Muxer(string path, int width, int height, int fps, int bitrate, AudioTrackOptions? audio)
    {
        _path = path;
        _width = width;
        _height = height;
        _fps = fps;
        _bitrate = bitrate;
        _audio = audio;
    }

    public bool IsReady => _muxWriter is not null;

    public bool AudioUnavailable => _audioUnavailable;

    public string? AudioConfigurationFailure { get; private set; }

    /// <summary>[Command] Writes one encoded H.264 sample, initializing the MP4 muxer on the first sample.</summary>
    public void WriteVideoSample(IMFSample sample, Action flushPendingAudio, Action dropPendingAudio)
    {
        EnsureCreated(sample, flushPendingAudio, dropPendingAudio);
        _muxWriter!.WriteSample(0, sample);
    }

    /// <summary>[Command] Writes one queued PCM chunk into stream 1 when the muxer and AAC track are active.</summary>
    public unsafe bool TryWriteAudio(AudioJob job, out Exception? failure)
    {
        IMFSinkWriter? writer = _muxWriter;
        if (writer is null)
        {
            failure = null;
            return false;
        }

        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            buffer = MfH264SinkWriter.CreatePcmBuffer(job.Pcm);
            PInvoke.MFCreateSample(out IMFSample created);
            sample = created;
            sample.AddBuffer(buffer);
            sample.SetSampleTime(job.TimestampHns);
            sample.SetSampleDuration(job.DurationHns);
            writer.WriteSample(1, sample);
            failure = null;
            return true;
        }
        catch (Exception ex)
        {
            failure = ex;
            return false;
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    /// <summary>[Command] Finalizes the MPEG-4 index and closes all Media Foundation sink COM objects.</summary>
    public string? FinalizeAndClose()
    {
        string? finalizeFailure = null;
        try
        {
            _muxWriter?.Finalize();
        }
        catch (Exception failure)
        {
            finalizeFailure = FormatFailure(failure);
            Trace.WriteLine($"[encode] hardware finalize failed: {finalizeFailure}");
        }
        finally
        {
            Close();
        }

        return finalizeFailure;
    }

    public void Close()
    {
        ReleaseCom(_muxWriter);
        _muxWriter = null;
        ReleaseCom(_muxSink);
        _muxSink = null;
        ReleaseCom(_muxStream);
        _muxStream = null;
    }

    internal static unsafe void ConfigureVideoType(
        IMFMediaType type, Guid subtype, int width, int height, int fps, int bitrate, bool includeBitrate)
    {
        Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
        Guid videoId = PInvoke.MFMediaType_Video;
        type.SetGUID(&majorKey, &videoId);
        Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
        type.SetGUID(&subtypeKey, &subtype);
        Guid sizeKey = PInvoke.MF_MT_FRAME_SIZE;
        type.SetUINT64(&sizeKey, ((ulong)(uint)width << 32) | (uint)height);
        Guid rateKey = PInvoke.MF_MT_FRAME_RATE;
        type.SetUINT64(&rateKey, ((ulong)(uint)fps << 32) | 1u);
        Guid interlaceKey = PInvoke.MF_MT_INTERLACE_MODE;
        type.SetUINT32(&interlaceKey, InterlaceProgressive);
        if (includeBitrate)
        {
            Guid bitrateKey = PInvoke.MF_MT_AVG_BITRATE;
            type.SetUINT32(&bitrateKey, (uint)bitrate);
        }
    }

    // [Query] SPS (type 7) + PPS (type 8) NAL units with their Annex B start codes, as the MPEG-4 sink expects.
    internal static byte[] ExtractSpsPps(ReadOnlySpan<byte> annexB)
    {
        List<byte> header = [];
        int offset = 0;
        while (offset + 4 < annexB.Length)
        {
            if (annexB[offset] != 0 || annexB[offset + 1] != 0 || annexB[offset + 2] != 1)
            {
                offset++;
                continue;
            }

            int start = offset > 0 && annexB[offset - 1] == 0 ? offset - 1 : offset;
            int nalType = annexB[offset + 3] & 0x1F;
            int next = offset + 3;
            while (next + 3 < annexB.Length &&
                   !(annexB[next] == 0 && annexB[next + 1] == 0 && annexB[next + 2] == 1))
            {
                next++;
            }

            // A four-byte start code is a zero followed by the three-byte pattern; that zero belongs to the next
            // NAL, not to the payload of this one.
            int nextStart = next > 0 && next < annexB.Length && annexB[next - 1] == 0 ? next - 1 : next;
            if (nalType is 7 or 8)
                header.AddRange(annexB.Slice(start, nextStart - start));
            if (nalType == 5)
                break;
            offset = next;
        }
        return [.. header];
    }

    private void EnsureCreated(IMFSample sample, Action flushPendingAudio, Action dropPendingAudio)
    {
        if (_muxWriter is not null)
            return;

        byte[] sequenceHeader = ReadSequenceHeader(sample);
        if (sequenceHeader.Length == 0)
            throw new InvalidOperationException("The hardware encoder's first sample carries no SPS/PPS.");

        if (_audio is { } audio && !_audioUnavailable)
        {
            try
            {
                Create(sequenceHeader, audio);
                flushPendingAudio(); // chunks queued while the muxer did not exist, in timestamp order
                return;
            }
            catch (Exception failure)
            {
                // Degrade, never fail (invariant 8): a missing AAC encoder or converter leaves the take video only.
                AudioConfigurationFailure = $"{failure.GetType().Name}: {failure.Message}";
                _audioUnavailable = true;
                Trace.WriteLine($"[encode] hardware AAC track unavailable, rebuilding video only: {AudioConfigurationFailure}");
                Close();
                dropPendingAudio();
            }
        }

        try
        {
            Create(sequenceHeader, audio: null);
        }
        catch
        {
            Close();
            throw;
        }
    }

    private unsafe void Create(byte[] sequenceHeader, AudioTrackOptions? audio)
    {
        HRESULT opened = PInvoke.MFCreateFile(
            MF_FILE_ACCESSMODE.MF_ACCESSMODE_READWRITE,
            MF_FILE_OPENMODE.MF_OPENMODE_DELETE_IF_EXIST,
            MF_FILE_FLAGS.MF_FILEFLAGS_NONE,
            _path, out IMFByteStream stream);
        if (opened.Failed)
            throw new COMException($"MFCreateFile failed: {Describe(opened)}");
        _muxStream = stream;

        PInvoke.MFCreateMediaType(out IMFMediaType videoType);
        IMFMediaType? audioType = null;
        IMFMediaType? pcmType = null;
        try
        {
            ConfigureVideoType(videoType, PInvoke.MFVideoFormat_H264, _width, _height, _fps, _bitrate, includeBitrate: true);
            Guid sequenceKey = PInvoke.MF_MT_MPEG_SEQUENCE_HEADER;
            videoType.SetBlob(&sequenceKey, sequenceHeader, (uint)sequenceHeader.Length);

            if (audio is { } options)
            {
                audioType = CreateAacOutputType(options);
                pcmType = CreatePcmInputType(options);
            }

            HRESULT sinkResult = PInvoke.MFCreateMPEG4MediaSink(stream, videoType, audioType!, out IMFMediaSink sink);
            if (sinkResult.Failed)
                throw new COMException($"MFCreateMPEG4MediaSink failed: {Describe(sinkResult)}");
            _muxSink = sink;

            PInvoke.MFCreateAttributes(out IMFAttributes attributes, 2);
            try
            {
                if (audio is null)
                {
                    Guid disableKey = PInvoke.MF_READWRITE_DISABLE_CONVERTERS;
                    attributes.SetUINT32(&disableKey, 1);
                }

                HRESULT writerResult = PInvoke.MFCreateSinkWriterFromMediaSink(sink, attributes, out IMFSinkWriter writer);
                if (writerResult.Failed)
                    throw new COMException($"MFCreateSinkWriterFromMediaSink failed: {Describe(writerResult)}");
                _muxWriter = writer;
            }
            finally
            {
                ReleaseCom(attributes);
            }

            _muxWriter.SetInputMediaType(0, videoType, null);
            if (pcmType is not null)
                _muxWriter.SetInputMediaType(1, pcmType, null);
            _muxWriter.BeginWriting();
        }
        finally
        {
            ReleaseCom(pcmType);
            ReleaseCom(audioType);
            ReleaseCom(videoType);
        }
    }

    private static unsafe byte[] ReadSequenceHeader(IMFSample sample)
    {
        IMFMediaBuffer? buffer = null;
        try
        {
            sample.ConvertToContiguousBuffer(out buffer);
            buffer.Lock(out byte* data, out _, out uint length);
            try
            {
                ReadOnlySpan<byte> bytes = new(data, (int)length);
                return ExtractSpsPps(bytes);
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

    private static unsafe IMFMediaType CreateAacOutputType(AudioTrackOptions audio)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audioMajor = PInvoke.MFMediaType_Audio;
            type.SetGUID(&majorKey, &audioMajor);
            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid aac = PInvoke.MFAudioFormat_AAC;
            type.SetGUID(&subtypeKey, &aac);
            SetUint32(type, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)audio.SampleRate);
            SetUint32(type, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)audio.Channels);
            SetUint32(type, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)audio.BitsPerSample);
            SetUint32(type, PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24_000); // ~192 kbps
            SetUint32(type, PInvoke.MF_MT_AAC_PAYLOAD_TYPE, 0); // raw AAC, what the MP4 sink stores
            SetUint32(type, PInvoke.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29); // AAC-LC
            return type;
        }
        catch
        {
            ReleaseCom(type);
            throw;
        }
    }

    private static unsafe IMFMediaType CreatePcmInputType(AudioTrackOptions audio)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audioMajor = PInvoke.MFMediaType_Audio;
            type.SetGUID(&majorKey, &audioMajor);
            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid pcm = PInvoke.MFAudioFormat_PCM;
            type.SetGUID(&subtypeKey, &pcm);
            SetUint32(type, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)audio.SampleRate);
            SetUint32(type, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)audio.Channels);
            SetUint32(type, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)audio.BitsPerSample);
            SetUint32(type, PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)audio.BlockAlign);
            SetUint32(type, PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)audio.AverageBytesPerSecond);
            return type;
        }
        catch
        {
            ReleaseCom(type);
            throw;
        }
    }

    private static unsafe void SetUint32(IMFMediaType mediaType, Guid key, uint value)
        => mediaType.SetUINT32(&key, value);

    private static string Describe(HRESULT hr) => hr.Succeeded ? "S_OK" : $"0x{hr.Value:X8}";

    private static string FormatFailure(Exception failure)
    {
        string? stack = failure.StackTrace;
        string site = string.IsNullOrEmpty(stack)
            ? "no-stack"
            : stack.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        return $"{failure.GetType().Name} (0x{failure.HResult:X8}): {failure.Message} @ {site}";
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
