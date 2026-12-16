using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Encode;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace OpenVJ.Platform.Win.Decode;

/// <summary>
/// Media Foundation audio-file decoder behind <see cref="IAudioFileSource"/>: converts a file's own audio track to
/// interleaved 16-bit stereo PCM at the track's native sample rate, so an offline pass can mux the clip's sound next
/// to its decoded video. A file with no decodable track returns false, never an exception, and the pass degrades to
/// video only (invariant 8). Reader creation hops to an MTA thread and never runs on the STA UI thread; the offline
/// render pass reads the instance from its MTA render thread (Task 6 wiring).
/// </summary>
public sealed class MfAudioFileSource : IAudioFileSource
{
    private const uint MfVersion = 0x00020070;
    private const uint AllStreams = unchecked((uint)MF_SOURCE_READER_CONSTANTS.MF_SOURCE_READER_ALL_STREAMS);
    private const uint AudioStream = unchecked((uint)MF_SOURCE_READER_CONSTANTS.MF_SOURCE_READER_FIRST_AUDIO_STREAM);
    private const uint StreamFlagError = (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ERROR;
    private const uint StreamFlagEndOfStream = (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM;
    private const int MaxStreamEvents = 16;

    private IMFSourceReader? _reader;
    private bool _failed;
    private int _disposed;

    private MfAudioFileSource(IMFSourceReader reader, AudioTrackOptions format, double durationSeconds)
    {
        _reader = reader;
        Format = format;
        DurationSeconds = durationSeconds;
    }

    /// <inheritdoc />
    public AudioTrackOptions Format { get; }

    /// <inheritdoc />
    public double DurationSeconds { get; }

    private const uint MediaSourceStream = 0xFFFFFFFF;

    /// <summary>
    /// [Query] Opens the file's first audio stream as PCM 16-bit stereo; false when the file has no audio track or
    /// Media Foundation cannot decode it, and never throws. Dispose the instance to balance this open's MFStartup.
    /// </summary>
    internal static bool TryOpen(string path, out MfAudioFileSource? source)
    {
        source = null;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        MfAudioFileSource? opened = null;
        MfH264SinkWriter.RunOnMta(() => opened = OpenOnMta(path));
        source = opened;
        return opened is not null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A decode failure traces once and returns false for every later call; calls after <see cref="Dispose"/> also
    /// return false instead of throwing, matching the seam's degrade contract.
    /// </remarks>
    public bool TryRead(out ReadOnlyMemory<byte> pcm, out long timestampHns)
    {
        pcm = default;
        timestampHns = 0;

        IMFSourceReader? reader = Volatile.Read(ref _reader);
        if (reader is null || _failed)
            return false;

        try
        {
            int events = 0; // bounded so a driver quirk cannot spin the render thread
            while (true)
            {
                reader.ReadSample(AudioStream, 0, out _, out uint flags, out long timestamp, out IMFSample? sample);
                try
                {
                    if ((flags & StreamFlagEndOfStream) != 0)
                        return false;
                    if ((flags & StreamFlagError) != 0)
                    {
                        Fail("the source reader reported a decode error");
                        return false;
                    }
                    if (sample is null)
                    {
                        if (++events > MaxStreamEvents)
                        {
                            Fail("the source reader kept returning stream events without media data");
                            return false;
                        }
                        continue; // a stream event, not media data
                    }

                    pcm = CopyPcm(sample);
                    timestampHns = timestamp;
                    return true;
                }
                finally
                {
                    ReleaseCom(sample);
                }
            }
        }
        catch (Exception failure)
        {
            Fail($"{failure.GetType().Name}: {failure.Message}");
            return false;
        }
    }

    /// <summary>Releases the reader and balances the MFStartup of the open. Idempotent, including a concurrent double call.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        IMFSourceReader? reader = Interlocked.Exchange(ref _reader, null);
        try
        {
            ReleaseCom(reader);
        }
        finally
        {
            PInvoke.MFShutdown();
        }
    }

    private static MfAudioFileSource? OpenOnMta(string path)
    {
        bool started = false;
        IMFSourceReader? reader = null;
        IMFMediaType? native = null;
        IMFMediaType? target = null;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            started = true;

            PInvoke.MFCreateSourceReaderFromURL(path, null, out reader);
            reader.SetStreamSelection(AllStreams, false);
            reader.SetStreamSelection(AudioStream, true);
            reader.GetNativeMediaType(AudioStream, 0, out native);

            uint rate = GetUint32(native, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND);
            AudioTrackOptions format = new(checked((int)rate), 2, 16);

            target = CreatePcmType(rate, format);
            try
            {
                reader.SetCurrentMediaType(AudioStream, target);
            }
            catch (COMException) when (IsPcm16Stereo(native))
            {
                // The converter rejected the target, but the track already decodes to exactly the format we want.
                reader.SetCurrentMediaType(AudioStream, native);
            }

            MfAudioFileSource source = new(reader, format, ReadDurationSeconds(reader));
            reader = null;   // the instance owns the reader now
            started = false; // and balances its MFStartup in Dispose
            return source;
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] file track unavailable: {failure.GetType().Name}: {failure.Message}");
            return null;
        }
        finally
        {
            ReleaseCom(target);
            ReleaseCom(native);
            ReleaseCom(reader);
            if (started)
                PInvoke.MFShutdown();
        }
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

    private static IMFMediaType CreatePcmType(uint sampleRate, AudioTrackOptions format)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audio = PInvoke.MFMediaType_Audio;
            type.SetGUID(majorKey, audio);

            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid pcm = PInvoke.MFAudioFormat_PCM;
            type.SetGUID(subtypeKey, pcm);

            type.SetUINT32(PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)format.Channels);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)format.BitsPerSample);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)format.BlockAlign);
            type.SetUINT32(PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)format.AverageBytesPerSecond);
            return type;
        }
        catch
        {
            ReleaseCom(type);
            throw;
        }
    }

    private static bool IsPcm16Stereo(IMFMediaType type)
    {
        try
        {
            type.GetMajorType(out Guid major);
            if (major != PInvoke.MFMediaType_Audio)
                return false;

            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            type.GetGUID(subtypeKey, out Guid subtype);
            return subtype == PInvoke.MFAudioFormat_PCM
                && GetUint32(type, PInvoke.MF_MT_AUDIO_NUM_CHANNELS) == 2
                && GetUint32(type, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE) == 16;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private static uint GetUint32(IMFMediaType type, Guid key)
    {
        type.GetUINT32(key, out uint value);
        return value;
    }

    private static unsafe byte[] CopyPcm(IMFSample sample)
    {
        IMFMediaBuffer? buffer = null;
        try
        {
            sample.ConvertToContiguousBuffer(out buffer);
            buffer.Lock(out byte* data, out _, out uint length);
            try
            {
                return new ReadOnlySpan<byte>(data, checked((int)length)).ToArray();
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

    private void Fail(string reason)
    {
        if (_failed)
            return;
        _failed = true;
        Trace.WriteLine($"[audio] file track read failed: {reason}");
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
