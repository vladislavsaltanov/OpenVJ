using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Diagnostic probe for an MP4 the record path wrote: which tracks it carries and how long each one runs. Used by
/// the integration tests and the record harness. Track length comes from a read-to-EOS drain because the source
/// reader's MF_PD_DURATION is presentation-wide: with a 2 s video and a 1 s audio track it cannot answer per-track
/// length. Media Foundation is started and stopped around the readers, and the work hops to MTA when a caller is STA,
/// exactly like the sink writer.
/// </summary>
internal static class MfMp4Probe
{
    private const uint MfVersion = 0x00020070; // MF_VERSION: SDK 2, API 0x70 (mfapi.h)

    // MF_SOURCE_READER_FIRST_VIDEO_STREAM (mfreadwrite.h). The audio selector comes from the projected enum.
    private const uint FirstVideoStream = 0xFFFFFFFC;

    internal static (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) Probe(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) result = default;
        MfH264SinkWriter.RunOnMta(() => result = ProbeCore(path));
        return result;
    }

    private static (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) ProbeCore(string path)
    {
        bool started = false;
        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            started = true;

            // One reader per stream: draining the whole source once would advance the media source to EOS and starve
            // the second stream's read.
            double videoSeconds = ProbeStream(path, FirstVideoStream, out bool hasVideo);
            double audioSeconds = ProbeStream(
                path, unchecked((uint)MF_SOURCE_READER_CONSTANTS.MF_SOURCE_READER_FIRST_AUDIO_STREAM), out bool hasAudio);
            return (hasVideo, hasAudio, videoSeconds, audioSeconds);
        }
        finally
        {
            if (started)
                PInvoke.MFShutdown();
        }
    }

    // [Query] Whether the file has a stream of this kind and, when it does, the presentation time at which its last
    // sample ends. Decoding is on demand; the reader stamps every sample with the container time and duration.
    private static double ProbeStream(string path, uint selector, out bool exists)
    {
        exists = false;
        IMFSourceReader? reader = null;
        IMFMediaType? native = null;
        try
        {
            PInvoke.MFCreateSourceReaderFromURL(path, null, out reader);
            try
            {
                reader.GetNativeMediaType(selector, 0, out native);
            }
            catch (COMException)
            {
                return 0d; // no stream of this kind in the file
            }
            if (native is null)
                return 0d;
            exists = true;

            long endTicks = 0;
            while (true)
            {
                reader.ReadSample(selector, 0, out _, out uint flags, out long timestamp, out IMFSample? sample);
                try
                {
                    if ((flags & (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ERROR) != 0)
                        throw new InvalidOperationException($"Media Foundation failed while reading '{path}'.");
                    if ((flags & (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                        break;
                    if (sample is null)
                        continue; // stream tick, not media data

                    sample.GetSampleDuration(out long duration);
                    long end = timestamp + Math.Max(0, duration);
                    if (end > endTicks)
                        endTicks = end;
                }
                finally
                {
                    ReleaseCom(sample);
                }
            }

            return endTicks / (double)TimeSpan.TicksPerSecond;
        }
        finally
        {
            ReleaseCom(native);
            ReleaseCom(reader);
        }
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
