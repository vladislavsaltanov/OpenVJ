using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenVJ.Core.Capture;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Plugin.Contract;
using Vortice.Direct3D11;
using Windows.Win32;
using Windows.Win32.Graphics.Direct3D10;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Decode;

/// <summary>
/// Media Foundation video-FILE decoder into the session's 11On12 pool (spec §9.1 <c>FileSource</c>): the reader
/// is created from a URL with the bridge's ID3D11Device as its DXGI device manager, so samples arrive as D3D11
/// NV12 textures and the shared <see cref="MfSampleTransfer"/> box-copies them into the pool — no pixel crosses
/// the CPU. Advanced video processing is enabled, which is what lets the reader's Video Processor MFT scale an
/// arbitrary file geometry into the bridge's fixed pool size.
/// Pacing: samples carry 100 ns PTS and are published against the wall clock, newest-wins, so a slow renderer
/// only ever sees the newest due frame; end of stream rewinds the reader, so the file loops.
/// Apartment contract: MFStartup, negotiation, the blocking ReadSample and MFShutdown all run on one MTA thread
/// this source owns, and every interface is released on that thread. A missing, unreadable or undecodable file
/// fails <see cref="StartAsync"/>; a failure after the first frame only stops publishing.
/// </summary>
public sealed class MfVideoFileSource : IVideoSource
{
    private const uint MfVersion = 0x00020070; // MF_VERSION: SDK 2, API 0x70 (mfapi.h)
    private const uint FirstVideoStream = 0xFFFFFFFC; // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    private const uint StreamFlagEndOfStream = 0x2; // MF_SOURCE_READERF_ENDOFSTREAM
    private const uint ShutdownTimeoutMilliseconds = 2000;
    private const double FallbackFps = 30;
    private const ushort VtInt64 = 8; // VT_I8: the union arm a GUID_NULL position travels in
    private const double WaitChunkSeconds = 0.05; // pacing sleeps stay well inside the shutdown budget

    // Offline bounds: a render waits for its frame instead of dropping it, but a wedged renderer must never park the
    // decode thread forever.
    private const int OfflineConsumeTimeoutMilliseconds = 15_000;
    private const int OfflinePublishAttempts = 15_000;

    // IID_ID3D10Multithread (midl-hosted GUID, stable since Vista): CsWin32 carries no symbol for it.
    private static readonly Guid MultithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");

    private readonly D3D11On12Bridge _bridge; // borrowed: the session owns the pool, its geometry and its life
    private readonly string _path;
    private readonly TimeProvider _time;

    private CancellationTokenSource? _lifecycle;
    private Thread? _decodeThread;
    private SourceInfo _info = new("FILE", 0, 0, 0);
    private long _startedAt;
    private long _framesCopied;
    private long _samplesSeen;
    private long _samplesWithoutTexture;
    private int _stride; // row pitch Media Foundation negotiated for the NV12 output
    private double _passStartedSeconds; // wall clock at which the current pass through the file began
    private bool _disposed;
    private volatile bool _offline;
    private readonly ManualResetEventSlim _consumed = new(false);

    /// <param name="offline">
    /// True for a headless render: the source is in the deterministic pull before its decode thread starts, so the first
    /// frame of the file cannot be consumed (and dropped) by the live path before the pass is armed.
    /// </param>
    public MfVideoFileSource(D3D11On12Bridge bridge, string path, TimeProvider? timeProvider = null,
        bool offline = false)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _time = timeProvider ?? TimeProvider.System;
        _offline = offline;
    }

    /// <summary>[Query] File label, pool geometry and the file's own frame rate; zero before <see cref="StartAsync"/> returns.</summary>
    public SourceInfo Info => _info;

    /// <summary>[Query] Decoded samples read so far, including the ones that carried no D3D11 buffer (diagnostics).</summary>
    public long SamplesSeen => Volatile.Read(ref _samplesSeen);

    /// <summary>
    /// [Query] One-line decoder state for harnesses: what the reader delivered, what reached the pool and why the
    /// thread stopped. Kept as a single member on purpose — the shell only ever needs the rendered line, and every
    /// extra cross-project member is another symbol a single-file analyzer reports missing.
    /// </summary>
    public string Describe()
        => $"seen={SamplesSeen} noTexture={Volatile.Read(ref _samplesWithoutTexture)}"
            + $" copied={Volatile.Read(ref _framesCopied)} failure={LastFailure ?? "none"}";

    /// <summary>[Query] Why the decode thread stopped, or null while it runs.</summary>
    public string? LastFailure { get; private set; }

    /// <summary>
    /// [Query] True once an offline pass reached the end of the file. A live source loops, an offline one stops: a
    /// render must produce exactly the frames the file holds.
    /// </summary>
    public bool OfflineCompleted { get; private set; }

    /// <summary>
    /// [Command] Switches between the live pull (wall-clock paced, newest-wins drops, loops at EOS) and the offline
    /// pull (every sample published, one frame in flight, stops at EOS) that the headless render drives.
    /// </summary>
    public void SetOffline(bool offline)
    {
        _offline = offline;
        OfflineCompleted = false;
    }

    /// <summary>
    /// [Command] Render loop side of the offline handshake: the producer decodes the next sample only after this, so
    /// every frame of the file is rendered exactly once instead of being overwritten in the pool.
    /// </summary>
    public void NotifyFrameConsumed()
    {
        if (_offline)
            _consumed.Set();
    }

    /// <summary>[Query] Frames the decoder overwrote before the renderer acquired them.</summary>
    public long DroppedFrames => _bridge.DroppedFrames;

    /// <summary>
    /// [Command] Starts the decode thread and completes once the reader is open and its NV12 output type is set,
    /// so a missing or undecodable file fails the start instead of the frame path. The requested
    /// <paramref name="settings"/> are not consulted: the borrowed pool fixes the geometry and the file fixes
    /// the rate, exactly as the camera path conforms to an externally owned bridge.
    /// </summary>
    public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_decodeThread is not null)
            throw new InvalidOperationException("The video file source is already started.");

        _lifecycle = new CancellationTokenSource();
        _startedAt = _time.GetTimestamp();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _decodeThread = new Thread(() => DecodeLoop(ready))
        {
            IsBackground = true,
            Name = "OpenVJ MF file decode",
        };
        _decodeThread.SetApartmentState(ApartmentState.MTA);
        _decodeThread.Start();

        return ready.Task;
    }

    /// <summary>[Query] Newest ready frame; a file is Rec.709 limited-range, never the camera's Rec.601.</summary>
    public bool TryAcquireLatestFrame(out VideoFrame frame)
    {
        frame = default;

        if (!_bridge.TryAcquireEntry(out int entry))
            return false;

        frame = _bridge.CreateFrame(
            entry,
            Volatile.Read(ref _framesCopied),
            NowSeconds(),
            ColorMatrix.Bt709,
            ColorRange.Limited);
        return true;
    }

    public void ReleaseFrame(in VideoFrame frame) => _bridge.ReleaseFrame(frame);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lifecycle?.Cancel();

        Thread? decodeThread = _decodeThread;
        if (decodeThread is not null && decodeThread != Thread.CurrentThread)
            await Task.Run(() => decodeThread.Join((int)ShutdownTimeoutMilliseconds)).ConfigureAwait(false);

        _lifecycle?.Dispose();
        _lifecycle = null;
        _decodeThread = null;
    }

    // [Command] Everything MF happens here, on the MTA thread this source owns for its whole life.
    private void DecodeLoop(TaskCompletionSource ready)
    {
        CancellationToken cancellation = _lifecycle!.Token;
        bool mediaFoundationStarted = false;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mediaFoundationStarted = true;
            EnableMultithreadProtection(_bridge.Context11Pointer);

            IMFSourceReader reader = OpenReader(_path, _bridge, out double fps);
            _stride = ReadStride(reader) ?? _bridge.Width;
            try
            {
                _info = new SourceInfo("FILE", _bridge.Width, _bridge.Height, fps);
                ready.TrySetResult();

                DecodeFrames(reader, cancellation);
            }
            finally
            {
                ReleaseCom(reader);
            }
        }
        catch (Exception failure)
        {
            // Before the first frame this fails StartAsync; afterwards TrySetException is a no-op and the
            // renderer simply keeps its last frame (degrade, never fail).
            Trace.WriteLine($"[decode] stopped: {failure.GetType().Name}: {failure.Message}");
            LastFailure = $"{failure.GetType().Name}: {failure.Message} @ {FirstStackFrame(failure)}";
            ready.TrySetException(failure);
        }
        finally
        {
            if (mediaFoundationStarted)
                PInvoke.MFShutdown();
        }
    }

    // [Command] Sequential pull loop: one sample in flight, paced against the wall clock, looping at end of stream.
    private void DecodeFrames(IMFSourceReader reader, CancellationToken cancellation)
    {
        _passStartedSeconds = NowSeconds();

        while (!cancellation.IsCancellationRequested)
        {
            IMFSample? sample = TryReadSample(reader, out uint streamFlags, out long timestamp);
            bool endOfStream = (streamFlags & StreamFlagEndOfStream) != 0;

            // The flag can travel WITH the last sample, so the sample is published first: ending the pass before it
            // would cost the file's final frame (measured: a 240-frame clip rendered 239).
            if (sample is not null)
                PublishSample(sample, timestamp, cancellation);

            if (!endOfStream)
                continue;

            if (_offline)
            {
                // A render covers the file once: no rewind, and the render loop learns that it is done.
                OfflineCompleted = true;
                return;
            }

            // The file loops: rewind, and pace the next pass from the wall clock of the seek.
            SeekToStart(reader);
            _passStartedSeconds = NowSeconds();
        }
    }

    // [Command] One decoded sample: paced to its PTS, dropped when it fell behind, else transferred to the pool.
    // The sample's COM reference is released on every path.
    private void PublishSample(IMFSample sample, long timestamp, CancellationToken cancellation)
    {
        _samplesSeen++;
        try
        {
            if (_offline)
            {
                // Offline pull: no wall-clock pacing and no newest-wins drop, and the next sample is decoded only after
                // the renderer took this frame — that handshake is what makes the render frame-exact.
                _consumed.Reset();
                PublishOffline(sample, cancellation);
                _consumed.Wait(OfflineConsumeTimeoutMilliseconds, cancellation);
                return;
            }

            // Samples carry 100 ns PTS: the due instant is the wall clock this pass started at plus that offset.
            double due = _passStartedSeconds + timestamp / (double)TimeSpan.TicksPerSecond;
            if (!WaitUntilDue(due, cancellation))
                return;

            if (NowSeconds() - due > FrameInterval)
                return; // decoder fell behind the clock: newest-wins drop instead of replaying a stale frame

            if (!MfSampleTransfer.TryResolveTexture(sample, out ID3D11Texture2D? texture))
            {
                // No D3D11 buffer: Media Foundation decoded this frame into system memory. Upload it rather than drop
                // it — the reader never hands back textures on this machine (measured: 89 of 90 samples).
                _samplesWithoutTexture++;
                if (MfSampleTransfer.TryPublishSystemMemory(_bridge, sample, _stride))
                    _framesCopied++;
                return;
            }

            using (texture)
                MfSampleTransfer.PublishTexture(_bridge, texture);

            _framesCopied++;
        }
        finally
        {
            ReleaseCom(sample);
        }
    }

    // [Command] Offline publication: every sample has to reach the pool, so a full pool is waited out instead of
    // dropped. A texture sample takes the camera route, a system-memory one the upload route (see MfSampleTransfer).
    private void PublishOffline(IMFSample sample, CancellationToken cancellation)
    {
        for (int attempt = 0; attempt < OfflinePublishAttempts; attempt++)
        {
            if (cancellation.IsCancellationRequested)
                return;

            if (MfSampleTransfer.TryResolveTexture(sample, out ID3D11Texture2D? texture))
            {
                using (texture)
                    MfSampleTransfer.PublishTexture(_bridge, texture);

                _framesCopied++;
                return;
            }

            if (MfSampleTransfer.TryPublishSystemMemory(_bridge, sample, _stride))
            {
                _framesCopied++;
                return;
            }

            Thread.Sleep(1); // the renderer is draining: a full pool must not cost a frame offline
        }
    }

    // [Query] The throwing frame of a stack, so a failure names its own call site instead of just an HRESULT.
    private static string FirstStackFrame(Exception failure)
    {
        string? stack = failure.StackTrace;
        if (string.IsNullOrEmpty(stack))
            return "no-stack";

        int end = stack.IndexOf(" at ", startIndex: 3, StringComparison.Ordinal);
        return end > 0 ? stack[..end] : stack;
    }

    // [Query] True once the wall clock reached the sample's due instant; false when shutdown was requested while
    // waiting. Chunked sleeps keep the 2 s join budget without allocating a WaitHandle per frame.
    private bool WaitUntilDue(double dueSeconds, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            double remaining = dueSeconds - NowSeconds();
            if (remaining <= 0)
                return true;

            Thread.Sleep(remaining > WaitChunkSeconds ? 50 : Math.Max(1, (int)(remaining * 1000)));
        }

        return false;
    }

    // [Query] One frame of the file's rate bounds how late a sample may still be published.
    private double FrameInterval => _info.Fps > 0 ? 1 / _info.Fps : 1 / FallbackFps;

    // [Query] This source's own timeline: frame timestamps and pacing share it.
    private double NowSeconds() => _time.GetElapsedTime(_startedAt).TotalSeconds;

    // [Command] Opens the file and pins its NV12 output type; every MF failure becomes one exception that names
    // the file, so a bad path or a codec-less container is legible at the call site.
    private static IMFSourceReader OpenReader(string path, D3D11On12Bridge bridge, out double fps)
    {
        fps = FallbackFps;
        IMFSourceReader? reader = null;

        try
        {
            reader = CreateReader(path, bridge);
            fps = ReadFileFps(reader);
            ApplyNv12(reader, bridge.Width, bridge.Height, fps);
            return reader;
        }
        catch (COMException failure)
        {
            ReleaseCom(reader);
            throw new InvalidOperationException(
                $"Media Foundation cannot decode the video file '{path}' (0x{failure.HResult:X8}): {failure.Message}",
                failure);
        }
    }

    private static IMFSourceReader CreateReader(string path, D3D11On12Bridge bridge)
    {
        PInvoke.MFCreateAttributes(out IMFAttributes attributes, 2);
        try
        {
            PInvoke.MFCreateDXGIDeviceManager(out uint resetToken, out IMFDXGIDeviceManager manager);
            try
            {
                // The manager needs the bridge's D3D11 device as IUnknown: the RCW takes its own
                // reference and releases it after the call, the bridge keeps owning its device.
                object deviceUnknown = Marshal.GetObjectForIUnknown(bridge.Device11Pointer);
                try
                {
                    manager.ResetDevice(deviceUnknown, resetToken);
                }
                finally
                {
                    Marshal.ReleaseComObject(deviceUnknown);
                }
                SetUnknown(attributes, PInvoke.MF_SOURCE_READER_D3D_MANAGER, manager);

                // Advanced video processing inserts the Video Processor MFT, which is the only way the reader
                // may rescale a file of any size into the fixed pool geometry.
                SetUint32(attributes, PInvoke.MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, 1);

                PInvoke.MFCreateSourceReaderFromURL(path, attributes, out IMFSourceReader reader);
                return reader;
            }
            finally
            {
                ReleaseCom(manager);
            }
        }
        finally
        {
            ReleaseCom(attributes);
        }
    }

    // [Query] Row pitch Media Foundation negotiated for the NV12 output. A YUV buffer's own Lock reports no
    // pitch, so an upload needs this; null when the type carries none, and then the frame width is the tight pitch.
    private static unsafe int? ReadStride(IMFSourceReader reader)
    {
        IMFMediaType? type = null;
        try
        {
            reader.GetCurrentMediaType(FirstVideoStream, out type);
            if (type is null)
                return null;

            // CsWin32 methods throw on failure, so a missing attribute lands in the catch below.
            Guid strideKey = PInvoke.MF_MT_DEFAULT_STRIDE;
            type.GetUINT32(&strideKey, out uint stride);
            if (stride == 0 || stride > int.MaxValue)
                return null;

            return (int)stride;
        }
        catch (COMException)
        {
            return null; // MF_E_ATTRIBUTENOTFOUND: the negotiated type carries no stride
        }
        finally
        {
            ReleaseCom(type);
        }
    }

    // [Query] The file's own rate: MF packs MF_MT_FRAME_RATE as high DWORD = numerator, low DWORD = denominator,
    // and a native type that carries none (some containers) falls back to 30.
    private static unsafe double ReadFileFps(IMFSourceReader reader)
    {
        IMFMediaType? native = null;
        try
        {
            reader.GetNativeMediaType(FirstVideoStream, 0, out native);
        }
        catch (COMException)
        {
            return FallbackFps; // MF_E_NO_MORE_TYPES: no native video type to ask
        }

        try
        {
            if (native is null)
                return FallbackFps;

            Guid frameRateKey = PInvoke.MF_MT_FRAME_RATE;
            native.GetUINT64(&frameRateKey, out ulong packed);

            int numerator = (int)(packed >> 32);
            int denominator = (int)(packed & 0xFFFF_FFFF);
            return numerator > 0 && denominator > 0 ? Math.Round((double)numerator / denominator) : FallbackFps;
        }
        catch (COMException)
        {
            return FallbackFps; // MF_E_ATTRIBUTENOTFOUND: the native type carries no rate (e.g. raw H.264)
        }
        finally
        {
            ReleaseCom(native);
        }
    }

    // [Command] NV12 at the bridge geometry: the pool is fixed-size, so the reader's video processor does the
    // scaling and the sink never has to.
    private static unsafe void ApplyNv12(IMFSourceReader reader, int width, int height, double fps)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType mediaType);
        try
        {
            Guid major = PInvoke.MF_MT_MAJOR_TYPE;
            Guid video = PInvoke.MFMediaType_Video;
            mediaType.SetGUID(&major, &video);

            Guid subtype = PInvoke.MF_MT_SUBTYPE;
            Guid nv12 = PInvoke.MFVideoFormat_NV12;
            mediaType.SetGUID(&subtype, &nv12);

            Guid frameSize = PInvoke.MF_MT_FRAME_SIZE;
            mediaType.SetUINT64(&frameSize, PackPair(width, height));

            Guid frameRate = PInvoke.MF_MT_FRAME_RATE;
            mediaType.SetUINT64(&frameRate, PackPair((int)Math.Round(fps), 1));

            reader.SetCurrentMediaType(FirstVideoStream, null, mediaType);
        }
        finally
        {
            ReleaseCom(mediaType);
        }
    }

    // [Query] Next decoded sample, or null when the reader produced none; the out flags carry ENDOFSTREAM.
    // CsWin32 0.3.x projects the reader outs as raw pointers, not out params, so the sample arrives as an
    // IMFSample_unmanaged slot and is wrapped into an RCW interface next.
    private static unsafe IMFSample? TryReadSample(IMFSourceReader reader, out uint streamFlags, out long timestamp)
    {
        // The reader outs must be addressable locals, not the method's ref parameters.
        uint actualStream;
        uint flags;
        long sampleTimestamp;
        IMFSample_unmanaged storage = default;
        reader.ReadSample(FirstVideoStream, 0, &actualStream, &flags, &sampleTimestamp, (IMFSample_unmanaged**)&storage);

        streamFlags = flags;
        timestamp = sampleTimestamp;

        nint samplePointer = Unsafe.As<IMFSample_unmanaged, nint>(ref storage);
        if (samplePointer == 0)
            return null;

        IMFSample sample = (IMFSample)Marshal.GetObjectForIUnknown(samplePointer);
        Marshal.Release(samplePointer); // the RCW holds its own reference now
        return sample;
    }

    // [Command] Rewinds for the next pass. GUID_NULL is MF's 100 ns time format, carried as a VT_I8 PROPVARIANT —
    // the very unit the samples use, so zero is the first frame. (The position-format GUID named on the spec
    // sheet is in neither the SDK 10.0.26100 headers nor win32metadata 71.0.14, so GUID_NULL is the documented
    // 100 ns form.) CsWin32 0.3.333 does not project REFPROPVARIANT's union, so the call goes through vtable[8]
    // (SetCurrentPosition = slot 3 + index 5 in mfreadwrite.h order) like IMFDXGIBuffer.GetResource.
    private static unsafe void SeekToStart(IMFSourceReader reader)
    {
        nint readerPointer = Marshal.GetIUnknownForObject(reader);
        try
        {
            Guid timeFormat = Guid.Empty; // GUID_NULL
            var position = new PositionVariant { VariantType = VtInt64 };

            nint* vtable = *(nint**)readerPointer;
            var setCurrentPosition = (delegate* unmanaged[Stdcall]<nint, Guid*, PositionVariant*, int>)vtable[8];
            int result = setCurrentPosition(readerPointer, &timeFormat, &position);
            if (result < 0)
                Marshal.ThrowExceptionForHR(result);
        }
        finally
        {
            Marshal.Release(readerPointer);
        }
    }

    // [Command] Same handshake as the camera: MF's own 11 contexts share the bridge device, so protection is
    // enabled before any reader exists.
    private static void EnableMultithreadProtection(nint context11)
    {
        // The readonly IID field cannot travel as ref: copy it onto the stack first.
        Guid multithreadId = MultithreadId;
        if (Marshal.QueryInterface(context11, in multithreadId, out nint multithreadPointer) != 0 || multithreadPointer == 0)
            throw new InvalidOperationException("ID3D10Multithread query failed: multithread protection cannot be enabled.");

        ID3D10Multithread multithread = (ID3D10Multithread)Marshal.GetObjectForIUnknown(multithreadPointer);
        Marshal.Release(multithreadPointer); // the RCW holds its own reference now
        try
        {
            multithread.SetMultithreadProtected(true);
        }
        finally
        {
            Marshal.ReleaseComObject(multithread);
        }
    }

    private static unsafe void SetUint32(IMFAttributes attributes, Guid key, uint value)
        => attributes.SetUINT32(&key, value);

    private static unsafe void SetUnknown(IMFAttributes attributes, Guid key, object value)
        => attributes.SetUnknown(&key, value);

    // [Query] Media Foundation packs ratio-style attributes as high DWORD = numerator, low DWORD = denominator.
    private static ulong PackPair(int numerator, int denominator)
        => ((ulong)(uint)numerator << 32) | (uint)denominator;

    // CsWin32 projects COM types as interfaces backed by plain RCWs (the runtime type is System.__ComObject),
    // so lifetimes use ReleaseComObject; the only raw pointer here is the hand-declared seek slot.
    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }

    // PROPVARIANT layout on both widths: an 8-byte header (VARTYPE + three reserved WORDs) plus a 16-byte union.
    // The seek only needs the VT_I8 arm, so the rest of the union stays zero.
    [StructLayout(LayoutKind.Sequential)]
    private struct PositionVariant
    {
        public ushort VariantType;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public long Value;
        public long UnionTail;
    }
}
