using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// H.264 MP4 sink writer (spec §10.2) that encodes the composite straight off the GPU: the SinkWriter's DXGI
/// device manager is reset with the bridge's ID3D11Device, so it reads the D3D11 texture the renderer just drew
/// and no pixel ever reaches the CPU (invariant 2). Each frame the shell blits the composite into a
/// <c>D3D11On12Bridge.CreateEncoderSurface</c> pair and hands this writer the pair's ID3D11 view.
/// Threading: Start, WriteFrame, Stop and Dispose belong to one MTA thread (the render loop's); MFStartup and
/// MFShutdown are balanced here, so recording works in a session that never opened a capture source.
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

    // IID_ID3D11Texture2D (midl-hosted GUID, stable since Vista): what MFCreateDXGISurfaceBuffer QIs the surface
    // for, so the media buffer type-checks against a texture and never against an arbitrary view.
    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly nint _device11;
    private readonly string _path;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitrate;
    private readonly long _frameDurationHns;

    private IMFDXGIDeviceManager? _manager;
    private IMFSinkWriter? _writer;
    private uint _streamIndex;
    private long _framesWritten;
    private long _writeFailures;
    private bool _mediaFoundationStarted;
    private bool _disposed;

    /// <param name="device11">Native ID3D11Device* of the bridge: the encoder reads textures of this device.</param>
    /// <param name="path">Output file; the extension picks the container (MP4).</param>
    public MfH264SinkWriter(nint device11, string path, int width, int height, int fps = 60, int bitrate = 12_000_000)
    {
        if (device11 == 0)
            throw new ArgumentException("The SinkWriter needs the bridge's live ID3D11Device.", nameof(device11));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("H.264 4:2:0 needs even frame dimensions: chroma is half-rate on both axes.", nameof(width));

        _device11 = device11;
        _path = path;
        _width = width;
        _height = height;
        _fps = fps;
        _bitrate = bitrate;
        _frameDurationHns = TimestampHns(1, fps);
    }

    /// <summary>[Query] Samples the SinkWriter accepted; a dropped frame never increments it.</summary>
    public long FramesWritten => Volatile.Read(ref _framesWritten);

    /// <summary>[Query] Frames that failed after the file was opened; each one is also traced once.</summary>
    public long WriteFailures => Volatile.Read(ref _writeFailures);

    /// <summary>
    /// [Command] Creates the writer, adds the H.264 stream and starts writing. Any HRESULT failure surfaces as a
    /// <see cref="COMException"/>: the caller reports it and keeps rendering (degrade, never fail).
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writer is not null)
            throw new InvalidOperationException("The sink writer is already started.");

        IMFDXGIDeviceManager? manager = null;
        IMFAttributes? attributes = null;
        IMFSinkWriter? writer = null;
        bool mediaFoundationStarted = false;
        bool started = false;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mediaFoundationStarted = true;

            PInvoke.MFCreateDXGIDeviceManager(out uint resetToken, out IMFDXGIDeviceManager createdManager);
            manager = createdManager;

            // The manager needs the bridge's D3D11 device as IUnknown: the RCW takes its own reference and
            // releases it after the call, the caller keeps owning the device.
            object deviceUnknown = Marshal.GetObjectForIUnknown(_device11);
            try
            {
                createdManager.ResetDevice(deviceUnknown, resetToken);
            }
            finally
            {
                Marshal.ReleaseComObject(deviceUnknown);
            }

            PInvoke.MFCreateAttributes(out IMFAttributes createdAttributes, 2);
            attributes = createdAttributes;
            SetUint32(createdAttributes, PInvoke.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
            SetUnknown(createdAttributes, PInvoke.MF_SINK_WRITER_D3D_MANAGER, createdManager);

            PInvoke.MFCreateSinkWriterFromURL(_path, null, createdAttributes, out IMFSinkWriter created);
            writer = created;
            if (writer is null)
                throw new COMException($"Media Foundation could not open '{_path}' for H.264 encoding.");

            ConfigureStreams(writer);
            writer.BeginWriting();

            _writer = writer;
            writer = null; // ownership moves to the field
            _manager = manager;
            manager = null;
            started = true;
        }
        finally
        {
            // A failed Start releases everything it created, so a retry never inherits a half-open writer.
            ReleaseCom(writer);
            ReleaseCom(attributes);
            ReleaseCom(manager);

            if (mediaFoundationStarted)
            {
                if (started)
                    _mediaFoundationStarted = true;
                else
                    PInvoke.MFShutdown();
            }
        }
    }

    /// <summary>
    /// [Command] Encodes one GPU frame. The texture is wrapped into an MF media buffer (zero copy: the buffer
    /// references the D3D11 surface, MF uploads nothing), stamped in 100 ns units and pushed to the SinkWriter.
    /// A failure never escapes into the frame loop: it is traced and counted, and the file keeps the prior frames.
    /// </summary>
    public void WriteFrame(ID3D11Texture2D texture, long timestampHns)
    {
        ArgumentNullException.ThrowIfNull(texture);

        IMFSinkWriter? writer = _writer;
        if (writer is null)
        {
            // Lifecycle race (the shell stops at a frame boundary): drop the frame, never fault the loop.
            _writeFailures++;
            Trace.WriteLine("[encode] frame dropped: the sink writer is not started.");
            return;
        }

        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            buffer = WrapSurface(texture);
            sample = CreateSample(buffer, timestampHns);
            writer.WriteSample(_streamIndex, sample);
            _framesWritten++;
        }
        catch (Exception failure)
        {
            // Everything created for this frame is released in the finally below: one bad frame leaks nothing.
            _writeFailures++;
            Trace.WriteLine($"[encode] frame {_framesWritten + _writeFailures} dropped: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    /// <summary>
    /// [Command] Finalizes the movie so the MP4 index is written, then releases the writer. Idempotent, and safe
    /// before Start. A Finalize failure is traced: the file is already unusable, and Dispose must not throw.
    /// </summary>
    public void Stop()
    {
        IMFSinkWriter? writer = _writer;
        _writer = null;
        if (writer is null)
            return;

        try
        {
            writer.Finalize();
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[encode] finalize failed: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            ReleaseCom(writer);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Stop(); // Finalize first: the writer and its manager are only released once the index is on disk

        ReleaseCom(_manager);
        _manager = null;

        if (_mediaFoundationStarted)
        {
            _mediaFoundationStarted = false;
            PInvoke.MFShutdown();
        }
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
    private unsafe void ConfigureStreams(IMFSinkWriter writer)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType outputType);
        try
        {
            ConfigureVideoType(outputType, PInvoke.MFVideoFormat_H264);

            Guid bitrateKey = PInvoke.MF_MT_AVG_BITRATE;
            outputType.SetUINT32(&bitrateKey, (uint)_bitrate);

            writer.AddStream(outputType, out _streamIndex);
        }
        finally
        {
            ReleaseCom(outputType);
        }

        // Input is MFVideoFormat_RGB32, not NV12: the encoder surface is a 32-bit RGBA resource Skia can draw
        // into, and NV12 is not a Skia-renderable format. With hardware transforms enabled the SinkWriter inserts
        // the color conversion (RGB32 -> NV12) as a GPU video-processor pass, so the encoder still sees NV12 with
        // no readback. RGB32 is BGRX in memory while the surface is R8G8B8A8: channel order is the one item a
        // device test must confirm before the recorded file is trusted.
        PInvoke.MFCreateMediaType(out IMFMediaType inputType);
        try
        {
            ConfigureVideoType(inputType, PInvoke.MFVideoFormat_RGB32);
            writer.SetInputMediaType(_streamIndex, inputType, null);
        }
        finally
        {
            ReleaseCom(inputType);
        }
    }

    // [Command] Frame size, rate and progressive sweep are the same on both sides: only the subtype differs.
    private unsafe void ConfigureVideoType(IMFMediaType mediaType, Guid subtype)
    {
        Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
        Guid videoId = PInvoke.MFMediaType_Video;
        mediaType.SetGUID(&majorKey, &videoId);

        Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
        mediaType.SetGUID(&subtypeKey, &subtype);

        Guid frameSizeKey = PInvoke.MF_MT_FRAME_SIZE;
        mediaType.SetUINT64(&frameSizeKey, PackPair(_width, _height));

        Guid frameRateKey = PInvoke.MF_MT_FRAME_RATE;
        mediaType.SetUINT64(&frameRateKey, PackPair(_fps, 1));

        Guid interlaceKey = PInvoke.MF_MT_INTERLACE_MODE;
        mediaType.SetUINT32(&interlaceKey, InterlaceProgressive);
    }

    // [Command] D3D11 surface -> IMFSample without a CPU copy: the media buffer owns a reference to the texture,
    // the sample owns a reference to the buffer, and both are released by the caller's finally.
    private static IMFMediaBuffer WrapSurface(ID3D11Texture2D texture)
    {
        Guid textureId = Texture2DId;
        nint bufferPointer = 0;
        int result;
        unsafe
        {
            // FALSE: a D3D11 surface keeps its own top-down orientation; the flag only flips a linear CPU copy.
            result = MFCreateDXGISurfaceBuffer(&textureId, texture.NativePointer, 0u, 0, &bufferPointer);
        }

        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
        if (bufferPointer == 0)
            throw new COMException("MFCreateDXGISurfaceBuffer returned no buffer for the D3D11 surface.");

        IMFMediaBuffer buffer = (IMFMediaBuffer)Marshal.GetObjectForIUnknown(bufferPointer);
        Marshal.Release(bufferPointer); // the RCW holds its own reference now
        return buffer;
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

    // [Query] Media Foundation packs ratio-style attributes as high DWORD = numerator, low DWORD = denominator.
    private static ulong PackPair(int numerator, int denominator)
        => ((ulong)(uint)numerator << 32) | (uint)denominator;

    private static unsafe void SetUint32(IMFAttributes attributes, Guid key, uint value)
        => attributes.SetUINT32(&key, value);

    private static unsafe void SetUnknown(IMFAttributes attributes, Guid key, object value)
        => attributes.SetUnknown(&key, value);

    // One MF export is declared by hand: its IUnknown* parameter would have to cross a CsWin32 projection as an
    // RCW, while the encoder already holds a raw Vortice texture pointer. The declared shape is the documented
    // export (mfplat.dll): HRESULT(REFIID, IUnknown*, UINT, BOOL, IMFMediaBuffer**).
    [LibraryImport("mfplat.dll")]
    private static unsafe partial int MFCreateDXGISurfaceBuffer(Guid* riid, nint surface, uint subresourceIndex,
        int bottomUpWhenLinear, nint* buffer);

    // CsWin32 projects COM types as interfaces backed by plain RCWs (the runtime type is System.__ComObject),
    // so lifetimes use ReleaseComObject; raw pointers cross only the hand-declared surface-buffer import.
    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
