using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// CPU fallback for H.264 MP4 recording (spec §10.2, invariant 2 degrade): the shell reads the encoder surface back
/// into a pinned buffer and this writer copies it into a system-memory Media Foundation sample. The SinkWriter rejects
/// every DXGI texture sample on the tested hardware (measured matrix in the P1-04 audit entry), so the zero-copy path
/// lives in <see cref="H264HardwareEncoder"/> and this writer is used when that path is unavailable.
/// Threading: Start, WriteFrame, WriteAudio, Stop and Dispose belong to one MTA thread (the render loop's); MFStartup
/// and MFShutdown are balanced here, so recording works in a session that never opened a capture source.
/// A failed Start throws COMException and the caller reports it while rendering continues; failures after the
/// file exists are traced and counted instead, because the frame loop must never see an encoder error.
/// </summary>
public sealed partial class MfH264SinkWriter : IDisposable
{
    // Media Foundation timestamps are REFERENCE_TIME: 100 ns ticks, so one second is 10_000_000.
    private const long HnsPerSecond = 10_000_000;

    private const uint MfVersion = 0x00020070; // MF_VERSION: SDK 2, API 0x70 (mfapi.h)

    // MFVideoInterlace_Progressive. Pinned rather than taken from the generated enum: the member name CsWin32
    // projects for MFVideoInterlaceMode is unverified on this metadata line, and a guessed identifier is a build
    // break (same rule as the pinned DWORDs in WasapiLoopbackSource).
    private const uint InterlaceProgressive = 2;

    // IID_ID3D11Texture2D is no longer needed: the encoder is fed system memory (see ReadbackEncoderSurface).

    private readonly string _path;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitrate;
    private readonly long _frameDurationHns;
    private string _configStep = string.Empty;
    private readonly AudioTrackOptions? _audio;
    private readonly bool _forceAudioInputTypeFailure;

    private IMFSinkWriter? _writer;
    private uint _streamIndex;
    private uint? _audioStreamIndex;
    private long _framesWritten;
    private long _writeFailures;
    private long _audioSamplesWritten;
    private long _audioWriteFailures;
    private bool _mediaFoundationStarted;
    private bool _disposed;

    /// <param name="path">Output file; the extension picks the container (MP4).</param>
    /// <param name="audio">Adds an AAC track fed with interleaved PCM in this format; null records video only.</param>
    public MfH264SinkWriter(string path, int width, int height, int fps = 60, int bitrate = 12_000_000,
        AudioTrackOptions? audio = null)
        : this(path, width, height, fps, bitrate, audio, forceAudioInputTypeFailure: false)
    {
    }

    /// <param name="forceAudioInputTypeFailure">
    /// Test seam: rejects the audio input type once the stream was added, which is the missing-AAC-encoder path.
    /// It verifies the video-only rebuild; production always passes false.
    /// </param>
    internal MfH264SinkWriter(string path, int width, int height, int fps, int bitrate,
        AudioTrackOptions? audio, bool forceAudioInputTypeFailure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("H.264 4:2:0 needs even frame dimensions: chroma is half-rate on both axes.", nameof(width));

        _path = path;
        _width = width;
        _height = height;
        _fps = fps;
        _bitrate = bitrate;
        _frameDurationHns = TimestampHns(1, fps);
        _audio = audio;
        _forceAudioInputTypeFailure = forceAudioInputTypeFailure;
    }

    /// <summary>[Query] Samples the SinkWriter accepted; a dropped frame never increments it.</summary>
    public long FramesWritten => Volatile.Read(ref _framesWritten);

    /// <summary>[Query] Frames that failed after the file was opened; each one is also traced once.</summary>
    public long WriteFailures => Volatile.Read(ref _writeFailures);

    /// <summary>[Query] PCM chunks the SinkWriter accepted for the AAC track.</summary>
    public long AudioSamplesWritten => Volatile.Read(ref _audioSamplesWritten);

    /// <summary>[Query] PCM chunks rejected after the file was opened; each one is also traced once.</summary>
    public long AudioWriteFailures => Volatile.Read(ref _audioWriteFailures);

    /// <summary>
    /// [Query] Why the AAC track could not be configured and the take recorded video only, or null. A missing
    /// encoder degrades instead of failing the take, so this is the only place the real Media Foundation error
    /// remains.
    /// </summary>
    internal string? AudioConfigurationFailure { get; private set; }

    /// <summary>[Query] Why the last Finalize failed, or null when the MP4 index was written (diagnostics only).</summary>
    public string? FinalizeFailure { get; private set; }

    /// <summary>[Query] The first WriteSample rejection of this recording, or null (diagnostics only).</summary>
    public string? FirstFailure { get; private set; }

    /// <summary>
    /// [Command] Creates the writer, adds the H.264 stream and starts writing on an MTA thread (the UI thread
    /// is STA, and IMFSinkWriter calls fail across STA/MTA when frames arrive from the MTA render thread).
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writer is not null)
            throw new InvalidOperationException("The sink writer is already started.");

        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        RunOnMta(StartCore);
    }

    private void StartCore()
    {
        IMFSinkWriter? writer = null;
        bool mediaFoundationStarted = false;
        bool started = false;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mediaFoundationStarted = true;

            writer = CreateConfiguredWriter();
            writer.BeginWriting();

            _writer = writer;
            writer = null; // ownership moves to the field
            started = true;
        }
        finally
        {
            // A failed Start releases everything it created, so a retry never inherits a half-open writer.
            ReleaseCom(writer);

            if (mediaFoundationStarted)
            {
                if (started)
                    _mediaFoundationStarted = true;
                else
                    PInvoke.MFShutdown();
            }
        }
    }

    // MF_E_INVALIDMEDIATYPE: the encoder behind the sink writer refused the video media type
    // (measured at high fps/resolution on some encoder builds). The configuration ladder below
    // retries at lower frame rates before giving up.
    private const int InvalidMediaTypeHResult = unchecked((int)0xC00D36BA);

    /// <summary>[Query] Frame-rate ladder for video media-type configuration: requested, then 60, then 30 (distinct, clamped).</summary>
    internal static int[] FpsAttempts(int fps)
    {
        List<int> attempts = [fps];
        if (fps > 60)
            attempts.Add(60);
        if (fps > 30)
            attempts.Add(30);
        return [.. attempts];
    }

    // H.264 level limits (Annex A): level, max macroblock rate, max frame size (macroblocks), max bitrate (kbps).
    private static readonly (int Level, int MaxMacroblocksPerSecond, int MaxFrameMacroblocks, int MaxBitrateKbps)[] H264Levels =
    [
        (40, 245_760, 8_192, 20_000),
        (41, 245_760, 8_192, 50_000),
        (42, 522_240, 8_704, 62_500),
        (50, 589_824, 22_080, 135_000),
        (51, 983_040, 36_864, 240_000),
        (52, 2_073_600, 36_864, 240_000),
    ];

    /// <summary>
    /// [Query] First H.264 level (×10) whose macroblock-rate, frame-size and bitrate limits admit the mode,
    /// or 999 when no level does (e.g. 4K120). Macroblocks round partial blocks up, so odd sizes cost full blocks.
    /// </summary>
    internal static int RequiredH264Level(int width, int height, int fps, int bitrate)
    {
        long macroblocks = (long)((width + 15) / 16) * ((height + 15) / 16);
        long macroblocksPerSecond = macroblocks * fps;
        long bitrateKbps = bitrate / 1000L;
        foreach ((int level, int maxRate, int maxFrame, int maxBitrate) in H264Levels)
        {
            if (macroblocksPerSecond <= maxRate && macroblocks <= maxFrame && bitrateKbps <= maxBitrate)
                return level;
        }

        return 999;
    }

    /// <summary>
    /// [Query] Codec/fps ladder for video configuration: H.264 at the requested rate stepping down, then
    /// HEVC at 30 fps when even 30 fps exceeds the top H.264 level at this size/bitrate.
    /// </summary>
    internal static (string Codec, int Fps)[] VideoAttempts(int width, int height, int fps, int bitrate)
    {
        List<(string, int)> attempts = [];
        foreach (int attempt in FpsAttempts(fps))
            attempts.Add(("H.264", attempt));
        if (RequiredH264Level(width, height, 30, bitrate) > 52)
            attempts.Add(("HEVC", Math.Min(30, fps)));
        return [.. attempts];
    }

    /// <summary>[Query] Codec and frame rate the live writer was actually configured with ("H.264@60", "HEVC@30"); empty before Start.</summary>
    internal string EffectiveVideo { get; private set; } = string.Empty;

    // [Command] Opens the SinkWriter and configures the video stream. A rejected audio configuration leaves the
    // stream registered with no input type, and BeginWriting rejects that writer, so this rebuilds it video-only
    // over the same path (the URL factory opens the file delete-if-exist).
    private IMFSinkWriter CreateConfiguredWriter()
    {
        IMFSinkWriter? writer = null;
        try
        {
            // No MF_SINK_WRITER_D3D_MANAGER and no MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS: with a device attached
            // Media Foundation picks a GPU encoder that never drains the software samples this writer feeds it —
            // WriteSample succeeds, nothing reaches the muxer and Finalize blocks forever (measured). The plain
            // software chain writes the file. Hardware encode needs a D3D surface path that this device accepts first.
            //
            // Throttling stays ON: disabling it lets the writer accept samples faster than the encoder drains them and
            // the muxer then drops most of the file (measured: 174 of 240 frames kept). Back-pressure is what makes the
            // offline pass write every frame it renders.
            (string Codec, int Fps)[] attempts = VideoAttempts(_width, _height, _fps, _bitrate);
            string effectiveCodec = attempts[0].Codec;
            int effectiveFps = attempts[0].Fps;
            for (int attemptIndex = 0; attemptIndex < attempts.Length; attemptIndex++)
            {
                (effectiveCodec, effectiveFps) = attempts[attemptIndex];
                try
                {
                    _configStep = "MFCreateSinkWriterFromURL";
                    PInvoke.MFCreateSinkWriterFromURL(_path, null, null, out writer);
                    if (writer is null)
                        throw new COMException($"Media Foundation could not open '{_path}' for H.264 encoding.");

                    ConfigureVideoStreams(writer, effectiveCodec, effectiveFps);
                    break;
                }
                catch (COMException failure) when (failure.HResult == InvalidMediaTypeHResult
                    && attemptIndex + 1 < attempts.Length)
                {
                    Trace.WriteLine(
                        $"[encode] media type rejected at {_configStep} ({effectiveCodec} {_width}x{_height}@{effectiveFps}fps), retrying {attempts[attemptIndex + 1].Codec}@{attempts[attemptIndex + 1].Fps}fps: {failure.Message}");
                    ReleaseCom(writer);
                    writer = null;
                }
                catch (COMException failure)
                {
                    throw new InvalidOperationException(
                        $"Запись не настроилась: {_configStep} отклонил медиа-тип {effectiveCodec} {_width}x{_height}@{effectiveFps}fps "
                        + $"bitrate={_bitrate} вход=RGB32 requiredLevel={RequiredH264Level(_width, _height, _fps, _bitrate)} "
                        + $"(0x{failure.HResult:X8}): {failure.Message}",
                        failure);
                }
            }

            EffectiveVideo = $"{effectiveCodec}@{effectiveFps}";
            if (effectiveCodec != "H.264" || effectiveFps != _fps)
            {
                // Sample durations stay at the caller's cadence: live stamps are wall-clock based, so the
                // muxed duration follows real time even when the encoder media type runs at a lower rate.
                Trace.WriteLine($"[encode] recording {_width}x{_height} as {EffectiveVideo} (requested H.264@{_fps}fps was rejected)");
            }

            if (_audio is { } audio)
            {
                try
                {
                    ConfigureAudioStreams(writer!, audio);
                }
                catch (Exception failure)
                {
                    // Degrade, never fail (invariant 8): a missing AAC encoder or converter leaves the take video only.
                    AudioConfigurationFailure = $"{failure.GetType().Name}: {failure.Message}";
                    _audioStreamIndex = null;
                    Trace.WriteLine($"[encode] AAC track unavailable, rebuilding video only: {AudioConfigurationFailure}");

                    ReleaseCom(writer);
                    writer = null;
                    PInvoke.MFCreateSinkWriterFromURL(_path, null, null, out writer);
                    if (writer is null)
                        throw new COMException($"Media Foundation could not reopen '{_path}' for H.264 encoding.");
                    ConfigureVideoStreams(writer, effectiveCodec, effectiveFps);
                }
            }

            IMFSinkWriter configured = writer!;
            writer = null; // ownership moves to the caller
            return configured;
        }
        finally
        {
            ReleaseCom(writer);
        }
    }

    /// <summary>
    /// [Command] Encodes one frame of packed RGB32 system memory, stamped in 100 ns units and pushed to the
    /// SinkWriter. A failure never escapes into the frame loop: it is traced and counted, and the file keeps the
    /// prior frames.
    /// </summary>
    public void WriteFrame(ReadOnlySpan<byte> rgb32, int stride, long timestampHns)
    {
        IMFSinkWriter? writer = _writer;
        if (writer is null)
        {
            // Lifecycle race (the shell stops at a frame boundary): drop the frame, never fault the loop.
            _writeFailures++;
            Trace.WriteLine("[encode] frame dropped: the sink writer is not started.");
            return;
        }

        int rowBytes = _width * 4;
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, $"A row is {rowBytes} bytes at {_width} px.");
        if (rgb32.Length < stride * (_height - 1) + rowBytes)
            throw new ArgumentException("The frame does not cover the encoder geometry.", nameof(rgb32));

        // A fresh buffer per frame: the SinkWriter may hold a sample while its MFT runs on another thread, so a
        // shared buffer would be overwritten under the encoder. The COM allocation is the cost of that safety.
        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        string step = "MFCreateMemoryBuffer";
        try
        {
            buffer = CreateFrameBuffer(rgb32, stride);
            step = "MFCreateSample";
            sample = CreateSample(buffer, timestampHns);
            step = "WriteSample";
            writer.WriteSample(_streamIndex, sample);
            Interlocked.Increment(ref _framesWritten);
        }
        catch (Exception failure)
        {
            // Everything created for this frame is released in the finally below: one bad frame leaks nothing.
            long failed = Interlocked.Increment(ref _writeFailures);
            long written = Interlocked.Read(ref _framesWritten);
            FirstFailure ??= $"{step} -> {failure.GetType().Name}: {failure.Message}";
            Trace.WriteLine($"[encode] frame {written + failed} dropped at {step}: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    /// <summary>
    /// [Command] Encodes one interleaved PCM chunk in the constructor's audio format. Like <see cref="WriteFrame"/>
    /// a failure is traced and counted, never thrown, so an audio glitch cannot stop the frame loop.
    /// </summary>
    public void WriteAudio(ReadOnlySpan<byte> pcm, long timestampHns)
    {
        if (pcm.IsEmpty || _audio is not { } audio)
            return; // a video-only take drops audio silently: the caller asked for no track

        IMFSinkWriter? writer = _writer;
        if (writer is null || _audioStreamIndex is not { } audioStream)
        {
            long failed = Interlocked.Increment(ref _audioWriteFailures);
            Trace.WriteLine($"[encode] audio chunk {failed} dropped: no AAC stream is open.");
            return;
        }

        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        string step = "MFCreateMemoryBuffer";
        try
        {
            buffer = CreatePcmBuffer(pcm);
            step = "MFCreateSample";
            sample = CreateAudioSample(buffer, pcm.Length / audio.BlockAlign, timestampHns, audio.SampleRate);
            step = "WriteSample";
            writer.WriteSample(audioStream, sample);
            Interlocked.Increment(ref _audioSamplesWritten);
        }
        catch (Exception failure)
        {
            long failed = Interlocked.Increment(ref _audioWriteFailures);
            Trace.WriteLine($"[encode] audio chunk {failed} dropped at {step}: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    /// <summary>
    /// [Command] Finalizes the movie so the MP4 index is written, then releases the writer on an MTA thread.
    /// Idempotent, and safe before Start. A Finalize failure is traced and stored in <see cref="FinalizeFailure"/>.
    /// </summary>
    public void Stop()
    {
        IMFSinkWriter? writer = _writer;
        _writer = null;
        bool releaseMf = _mediaFoundationStarted;
        _mediaFoundationStarted = false;
        if (writer is null && !releaseMf)
            return;

        RunOnMta(() =>
        {
            try
            {
                writer?.Finalize();
            }
            catch (Exception failure)
            {
                FinalizeFailure = $"{failure.GetType().Name}: {failure.Message}";
                Trace.WriteLine($"[encode] finalize failed: {FinalizeFailure}");
            }
            finally
            {
                ReleaseCom(writer);
                if (releaseMf)
                    PInvoke.MFShutdown();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Stop(); // Finalize first: the writer is only released once the index is on disk
    }

    // [Command] Guarantees Media Foundation COM creation and Finalize run inside MTA even when toggled from STA UI.
    // The MP4 probe calls this too: both files live in this assembly and share the same apartment rule.
    internal static void RunOnMta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            action();
            return;
        }

        Exception? captured = null;
        Thread worker = new(() =>
        {
            try { action(); }
            catch (Exception failure) { captured = failure; }
        })
        {
            IsBackground = true,
            Name = "OpenVJ MF sink writer MTA",
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }

    /// <summary>
    /// [Query] Presentation time of a frame in 100 ns units. Multiplies before dividing, so a cadence that does
    /// not divide 10 MHz (30 fps) rounds per frame instead of accumulating a truncated step: returned values are
    /// strictly increasing and never drift off the wall clock.
    /// </summary>
    public static long TimestampHns(long frameIndex, int fps)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);

        return frameIndex * HnsPerSecond / fps;
    }

    // [Command] Output type describes the file, input type describes the textures handed over. The SinkWriter
    // negotiates the conversion between them itself (that is what the hardware-transform flag enables).
    private unsafe void ConfigureVideoStreams(IMFSinkWriter writer, string codec, int effectiveFps)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType outputType);
        try
        {
            // MFVideoFormat_HEVC is not in this CsWin32 metadata line; the fourcc GUID is stable in mfmedia.h.
            Guid outputSubtype = codec == "HEVC"
                ? new Guid(0x43564548, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71)
                : PInvoke.MFVideoFormat_H264;
            ConfigureVideoType(outputType, outputSubtype, effectiveFps);

            Guid bitrateKey = PInvoke.MF_MT_AVG_BITRATE;
            outputType.SetUINT32(&bitrateKey, (uint)_bitrate);

            _configStep = $"AddStream({codec})";
            writer.AddStream(outputType, out _streamIndex);
        }
        finally
        {
            ReleaseCom(outputType);
        }

        // Input is MFVideoFormat_RGB32 (B8G8R8A8 in memory) because the encoder is fed the readback of a B8G8R8A8
        // surface: the byte order matches Media Foundation's type 1:1, so nothing swaps channels on the host. An
        // NV12 input type was measured too and behaves identically — the SinkWriter rejects texture samples either way.
        PInvoke.MFCreateMediaType(out IMFMediaType inputType);
        try
        {
            ConfigureVideoType(inputType, PInvoke.MFVideoFormat_RGB32, effectiveFps);
            _configStep = "SetInputMediaType(RGB32)";
            writer.SetInputMediaType(_streamIndex, inputType, null);
        }
        finally
        {
            ReleaseCom(inputType);
        }
    }

    // [Command] Output type describes the stored AAC-LC track, input type the PCM the render loop hands over; the
    // SinkWriter inserts the AAC encoder between them.
    private unsafe void ConfigureAudioStreams(IMFSinkWriter writer, AudioTrackOptions audio)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType outputType);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audioMajor = PInvoke.MFMediaType_Audio;
            outputType.SetGUID(&majorKey, &audioMajor);

            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid aac = PInvoke.MFAudioFormat_AAC;
            outputType.SetGUID(&subtypeKey, &aac);

            SetUint32(outputType, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)audio.SampleRate);
            SetUint32(outputType, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)audio.Channels);
            SetUint32(outputType, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)audio.BitsPerSample);
            SetUint32(outputType, PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24_000); // ~192 kbps
            SetUint32(outputType, PInvoke.MF_MT_AAC_PAYLOAD_TYPE, 0); // raw AAC, what the MP4 sink stores
            SetUint32(outputType, PInvoke.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29); // AAC-LC

            writer.AddStream(outputType, out uint audioStream);
            _audioStreamIndex = audioStream;

            // Test seam: AddStream already registered this track, the state the failing encoder is rejected from.
            if (_forceAudioInputTypeFailure)
                throw new InvalidOperationException("forced audio input-type failure (test seam)");
        }
        finally
        {
            ReleaseCom(outputType);
        }

        PInvoke.MFCreateMediaType(out IMFMediaType inputType);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audioMajor = PInvoke.MFMediaType_Audio;
            inputType.SetGUID(&majorKey, &audioMajor);

            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid pcm = PInvoke.MFAudioFormat_PCM;
            inputType.SetGUID(&subtypeKey, &pcm);

            SetUint32(inputType, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)audio.SampleRate);
            SetUint32(inputType, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)audio.Channels);
            SetUint32(inputType, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)audio.BitsPerSample);
            SetUint32(inputType, PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)audio.BlockAlign);
            SetUint32(inputType, PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)audio.AverageBytesPerSecond);

            writer.SetInputMediaType(_audioStreamIndex!.Value, inputType, null);
        }
        finally
        {
            ReleaseCom(inputType);
        }
    }

    private static unsafe void SetUint32(IMFMediaType mediaType, Guid key, uint value)
        => mediaType.SetUINT32(&key, value);

    // [Command] Frame size, rate and progressive sweep are the same on both sides: only the subtype differs.
    private unsafe void ConfigureVideoType(IMFMediaType mediaType, Guid subtype, int effectiveFps)
    {
        Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
        Guid videoId = PInvoke.MFMediaType_Video;
        mediaType.SetGUID(&majorKey, &videoId);

        Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
        mediaType.SetGUID(&subtypeKey, &subtype);

        Guid frameSizeKey = PInvoke.MF_MT_FRAME_SIZE;
        mediaType.SetUINT64(&frameSizeKey, PackPair(_width, _height));

        Guid frameRateKey = PInvoke.MF_MT_FRAME_RATE;
        mediaType.SetUINT64(&frameRateKey, PackPair(effectiveFps, 1));

        Guid interlaceKey = PInvoke.MF_MT_INTERLACE_MODE;
        mediaType.SetUINT32(&interlaceKey, InterlaceProgressive);
    }

    // [Command] Copies a packed RGB32 frame into a system-memory media buffer: the shape the SinkWriter accepts
    // (see ReadbackEncoderSurface for why the encoder is fed the CPU copy). Rows are re-packed to Width * 4 so the
    // caller's stride may carry padding.
    private unsafe IMFMediaBuffer CreateFrameBuffer(ReadOnlySpan<byte> rgb32, int stride)
    {
        int rowBytes = _width * 4;
        uint size = (uint)(rowBytes * _height);
        nint bufferPointer = 0;
        int result = MFCreateMemoryBuffer(size, &bufferPointer);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
        if (bufferPointer == 0)
            throw new COMException("MFCreateMemoryBuffer returned no buffer.");

        IMFMediaBuffer buffer = (IMFMediaBuffer)Marshal.GetObjectForIUnknown(bufferPointer);
        Marshal.Release(bufferPointer);
        try
        {
            buffer.Lock(out byte* destination, out _, out _);
            try
            {
                for (int y = 0; y < _height; y++)
                    rgb32.Slice(y * stride, rowBytes).CopyTo(new Span<byte>(destination + y * rowBytes, rowBytes));

                // A fresh memory buffer reports length 0 until it is set: a zero-length sample is E_INVALIDARG.
                buffer.SetCurrentLength(size);
            }
            finally
            {
                buffer.Unlock();
            }

            return buffer;
        }
        catch
        {
            ReleaseCom(buffer);
            throw;
        }
    }

    private IMFSample CreateSample(IMFMediaBuffer buffer, long timestampHns)
    {
        PInvoke.MFCreateSample(out IMFSample sample);
        try
        {
            sample.AddBuffer(buffer);
            sample.SetSampleTime(timestampHns);
            sample.SetSampleDuration(_frameDurationHns);
            return sample;
        }
        catch
        {
            ReleaseCom(sample);
            throw;
        }
    }

    // [Command] Copies one PCM chunk into a fresh system-memory buffer: the SinkWriter may hold the sample while
    // the AAC encoder drains it on another thread, so a shared buffer would be overwritten under the encoder.
    // The hardware encoder's audio queue shares this buffer path (internal, same assembly).
    internal static unsafe IMFMediaBuffer CreatePcmBuffer(ReadOnlySpan<byte> pcm)
    {
        uint size = (uint)pcm.Length;
        nint bufferPointer = 0;
        int result = MFCreateMemoryBuffer(size, &bufferPointer);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
        if (bufferPointer == 0)
            throw new COMException("MFCreateMemoryBuffer returned no buffer.");

        IMFMediaBuffer buffer = (IMFMediaBuffer)Marshal.GetObjectForIUnknown(bufferPointer);
        Marshal.Release(bufferPointer);
        try
        {
            buffer.Lock(out byte* destination, out _, out _);
            try
            {
                pcm.CopyTo(new Span<byte>(destination, pcm.Length));
                buffer.SetCurrentLength(size);
            }
            finally
            {
                buffer.Unlock();
            }

            return buffer;
        }
        catch
        {
            ReleaseCom(buffer);
            throw;
        }
    }

    // [Command] Sample duration comes from the byte count so a caller need not track chunk lengths.
    private static IMFSample CreateAudioSample(IMFMediaBuffer buffer, int frames, long timestampHns, int sampleRate)
    {
        PInvoke.MFCreateSample(out IMFSample sample);
        try
        {
            sample.AddBuffer(buffer);
            sample.SetSampleTime(timestampHns);
            sample.SetSampleDuration((long)frames * HnsPerSecond / sampleRate);
            return sample;
        }
        catch
        {
            ReleaseCom(sample);
            throw;
        }
    }

    // [Query] Media Foundation packs ratio-style attributes as high DWORD = numerator, low DWORD = denominator.
    private static ulong PackPair(int numerator, int denominator)
        => ((ulong)(uint)numerator << 32) | (uint)denominator;

    // One MF export is declared by hand: the projection does not carry it, and its DWORD/IMFMediaBuffer** shape
    // would cross CsWin32 as an RCW either way. Documented export (mfplat.dll): HRESULT(DWORD, IMFMediaBuffer**).
    [LibraryImport("mfplat.dll")]
    private static unsafe partial int MFCreateMemoryBuffer(uint maxLength, nint* buffer);

    // CsWin32 projects COM types as interfaces backed by plain RCWs (the runtime type is System.__ComObject),
    // so lifetimes use ReleaseComObject; raw pointers cross only the hand-declared surface-buffer import.
    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
