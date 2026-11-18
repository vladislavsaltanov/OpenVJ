using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenVJ.Core.Capture;
using OpenVJ.Plugin.Contract;
using Vortice.Direct3D11;
using Windows.Win32;
using Windows.Win32.Graphics.Direct3D10;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// Media Foundation camera source over the same 11On12 pool the synthetic source uses (step-3 §1, §4).
/// The reader is created with the bridge's ID3D11Device as its DXGI device manager, so samples arrive as
/// D3D11 NV12 textures: the capture loop box-copies their two planes into the pool's tight Y/UV textures and
/// never touches pixels on the CPU.
/// Apartment contract: MFStartup, negotiation and the blocking ReadSample all run on one MTA thread this
/// source owns, and every interface is released on that thread. No device -> <see cref="NoCameraException"/>,
/// and the caller degrades to <see cref="SyntheticNv12Source"/>.
/// </summary>
public sealed partial class MfCameraSource : IVideoSource
{
    private const uint MfVersion = 0x00020070; // MF_VERSION: SDK 2, API 0x70 (mfapi.h)
    private const uint FirstVideoStream = 0xFFFFFFFC; // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    private const uint StreamFlagEndOfStream = 0x2; // MF_SOURCE_READERF_ENDOFSTREAM
    private const uint ShutdownTimeoutMilliseconds = 2000;

    // IIDs the CsWin32 surface does not carry as symbols: IID_IMFMediaSource, IID_ID3D11Texture2D,
    // IID_ID3D10Multithread (midl-hosted GUIDs, stable since Vista).
    private static readonly Guid MediaSourceId = new("279a808d-aec7-40c8-9c6b-a6b492c78a66");
    private static readonly Guid DxgiBufferId = new("e7174cfa-1c9e-48b1-898a-6b0cf3e2f3ce");
    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid MultithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");

    private readonly nint _adapter;
    private readonly nint _device12;
    private readonly nint _queue12;
    private readonly D3D11On12Bridge? _externalBridge;
    private readonly TimeProvider _time;

    private CancellationTokenSource? _lifecycle;
    private Thread? _captureThread;
    private volatile D3D11On12Bridge? _bridge;
    private SourceInfo _info = new("CAM", 0, 0, 0);
    private long _startedAt;
    private long _framesCopied;
    private bool _disposed;

    public MfCameraSource(nint adapter, nint device12, nint queue12, TimeProvider? timeProvider = null)
    {
        _adapter = adapter;
        _device12 = device12;
        _queue12 = queue12;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Session-owned bridge (the ViewportSession model): the pool is fixed, so the media type
    /// conforms to the bridge geometry instead of the requested mode.
    /// </summary>
    public MfCameraSource(D3D11On12Bridge bridge, TimeProvider? timeProvider = null)
    {
        _externalBridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>[Query] Camera label and requested mode; zero before <see cref="StartAsync"/> returns.</summary>
    public SourceInfo Info => _info;

    /// <summary>[Query] Frames the camera overwrote before the renderer acquired them.</summary>
    public long DroppedFrames => _bridge?.DroppedFrames ?? 0;

    /// <summary>
    /// [Command] Starts the capture thread and completes once the device, the D3D11 device manager and the
    /// NV12 media type are live, so an absent or unusable camera fails the start instead of the frame path.
    /// A blocking ReadSample cannot be interrupted, so the token only bounds the wait for the first frame.
    /// </summary>
    public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_captureThread is not null)
            throw new InvalidOperationException("The camera source is already started.");

        SourceSettings mode = Normalize(settings);
        _lifecycle = new CancellationTokenSource();
        _startedAt = _time.GetTimestamp();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _captureThread = new Thread(() => CaptureLoop(mode, ready))
        {
            IsBackground = true,
            Name = "OpenVJ MF capture",
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();

        return ready.Task;
    }

    public bool TryAcquireLatestFrame(out VideoFrame frame)
    {
        frame = default;

        D3D11On12Bridge? bridge = _bridge;
        if (bridge is null || !bridge.TryAcquireEntry(out int entry))
            return false;

        frame = bridge.CreateFrame(
            entry,
            Volatile.Read(ref _framesCopied),
            _time.GetElapsedTime(_startedAt).TotalSeconds,
            ColorMatrix.Bt601,
            ColorRange.Limited);
        return true;
    }

    public void ReleaseFrame(in VideoFrame frame) => _bridge?.ReleaseFrame(frame);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lifecycle?.Cancel();

        Thread? captureThread = _captureThread;
        if (captureThread is not null && captureThread != Thread.CurrentThread)
            await Task.Run(() => captureThread.Join((int)ShutdownTimeoutMilliseconds)).ConfigureAwait(false);

        _lifecycle?.Dispose();
        _lifecycle = null;
        _captureThread = null;
    }

    // [Command] Everything MF happens here, on the MTA thread this source owns for its whole life.
    private void CaptureLoop(SourceSettings mode, TaskCompletionSource ready)
    {
        CancellationToken cancellation = _lifecycle!.Token;
        D3D11On12Bridge? bridge = null;
        D3D11On12Bridge? owned = null;
        bool mediaFoundationStarted = false;
        bool started = false;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mediaFoundationStarted = true;

            // An externally owned bridge fixes the pool geometry: the media type conforms to it.
            if (_externalBridge is not null)
                mode = new SourceSettings(_externalBridge.Width, _externalBridge.Height, mode.Fps);

            owned = _externalBridge is null
                ? new D3D11On12Bridge(_adapter, _device12, _queue12, mode.Width, mode.Height)
                : null;
            bridge = _externalBridge ?? owned;
            if (bridge is null)
                throw new InvalidOperationException("Capture bridge was not created.");
            EnableMultithreadProtection(bridge.Context11Pointer);

            IMFMediaSource mediaSource = CreateDeviceSource();
            try
            {
                IMFSourceReader reader = CreateReader(mediaSource, bridge);
                try
                {
                    (int width, int height) = NegotiateNv12(reader);
                    ApplyNv12(reader, width, height, mode.Fps);

                    _info = new SourceInfo("CAM", width, height, mode.Fps);
                    _bridge = bridge;
                    started = true;
                    ready.TrySetResult();

                    ReadFrames(bridge, reader, cancellation);
                }
                finally
                {
                    ReleaseCom(reader);
                }
            }
            finally
            {
                ReleaseCom(mediaSource);
            }
        }
        catch (Exception failure)
        {
            // Startup failures degrade: the session falls back to the synthetic source (spec §4,
            // "degrade, never fail"). Failures after the first published frame surface as-is.
            Trace.WriteLine($"[capture] start failed: {failure.GetType().Name}: {failure.Message}");
            ready.TrySetException(started
                ? failure
                : new NoCameraException("No usable camera; degrading to the synthetic NV12 source.", failure));
        }
        finally
        {
            // The capture thread disposes only the bridge it created; a session-owned bridge
            // outlives the source and is torn down by its owner.
            if (_bridge == bridge)
                _bridge = null;

            owned?.Dispose();

            if (mediaFoundationStarted)
                PInvoke.MFShutdown();
        }
    }

    private void ReadFrames(D3D11On12Bridge bridge, IMFSourceReader reader, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            // CsWin32 0.3.x projects the reader outs as raw pointers, not out params. The sample
            // arrives as an IMFSample_unmanaged slot and is wrapped into an RCW interface next.
            uint streamFlags;
            IMFSample sample;
            unsafe
            {
                uint actualStream;
                long timestamp;
                IMFSample_unmanaged storage = default;
                reader.ReadSample(FirstVideoStream, 0, &actualStream, &streamFlags, &timestamp, (IMFSample_unmanaged**)&storage);
                nint samplePointer = Unsafe.As<IMFSample_unmanaged, nint>(ref storage);
                if (samplePointer == 0)
                    return; // no sample yet: keep polling instead of publishing nothing
                sample = (IMFSample)Marshal.GetObjectForIUnknown(samplePointer);
                Marshal.Release(samplePointer); // the RCW holds its own reference now
            }

            if ((streamFlags & StreamFlagEndOfStream) != 0)
                return; // device unplugged or stream closed: stop publishing, the renderer keeps its last frame

            try
            {
                if (CopySampleToEntry(bridge, sample))
                    _framesCopied++;
            }
            finally
            {
                ReleaseCom(sample);
            }
        }
    }

    private static bool CopySampleToEntry(D3D11On12Bridge bridge, IMFSample sample)
    {
        IMFMediaBuffer buffer;
        try
        {
            // CsWin32 void-returning methods throw on failure: a missing buffer is a dropped frame.
            sample.GetBufferByIndex(0, out buffer);
        }
        catch (COMException)
        {
            return false;
        }

        try
        {
            nint bufferPointer = Marshal.GetIUnknownForObject(buffer);
            try
            {
                Guid dxgiBufferId = DxgiBufferId;
                if (Marshal.QueryInterface(bufferPointer, in dxgiBufferId, out nint dxgiBuffer) != 0 || dxgiBuffer == 0)
                    return false;

            try
            {
                // CsWin32 0.3.333 does not project IMFDXGIBuffer: slot 3 of its vtable (GetResource
                // in mfobjects.idl order) is called by hand. No RCW is created, so the CsWin32 wrappers
                // keep sole ownership of every lifetime.
                nint texturePointer = GetDxgiResource(dxgiBuffer, Texture2DId);
                if (texturePointer == 0)
                    return false;

                // The Vortice wrapper takes ownership of the QueryInterface reference without AddRef.
                using var texture = new ID3D11Texture2D(texturePointer);
                PublishTexture(bridge, texture);
                return true;
            }
            finally
            {
                Marshal.Release(dxgiBuffer);
            }
        }
        finally
        {
            Marshal.Release(bufferPointer);
        }
        }
        finally
        {
            ReleaseCom(buffer);
        }
    }

    private static void PublishTexture(D3D11On12Bridge bridge, ID3D11Texture2D texture)
    {
        int entry = bridge.PublishEntry();
        if (entry == FramePool.NoEntry)
            return; // the renderer holds every entry: newest-wins drop instead of a stall

        try
        {
            bridge.BeginD3D11(entry);
            bridge.CopyPlanesFrom(texture, entry);
            bridge.EndD3D11(entry);
        }
        catch
        {
            bridge.AbandonEntry(entry);
            throw;
        }
    }

    private static IMFMediaSource CreateDeviceSource()
    {
        PInvoke.MFCreateAttributes(out IMFAttributes attributes, 1);
        try
        {
            SetGuid(attributes, PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);

            // The attributes cross the hand-declared import as a raw pointer; the callee takes no ownership.
            nint attributesPointer = Marshal.GetIUnknownForObject(attributes);
            uint deviceCount;
            nint arrayPointer;
            try
            {
                int enumerated = MFEnumDeviceSources(attributesPointer, out arrayPointer, out deviceCount);
                if (enumerated < 0)
                    Marshal.ThrowExceptionForHR(enumerated);
            }
            finally
            {
                Marshal.Release(attributesPointer);
            }

            try
            {
                if (deviceCount == 0)
                    throw new NoCameraException("No video capture device is attached; the caller degrades to the synthetic NV12 source.");

                Guid mediaSourceId = MediaSourceId;
                IMFActivate activate = (IMFActivate)Marshal.GetObjectForIUnknown(Marshal.ReadIntPtr(arrayPointer));
                try
                {
                    object raw;
                    unsafe { raw = activate.ActivateObject(&mediaSourceId); }
                    // Ownership transfers to the caller with the cast: no ReleaseComObject here.
                    return (IMFMediaSource)raw;
                }
                finally
                {
                    Marshal.ReleaseComObject(activate);
                }
            }
            finally
            {
                for (uint i = 0; i < deviceCount; i++)
                    Marshal.Release(Marshal.ReadIntPtr(arrayPointer, (int)(i * (uint)nint.Size)));
                CoTaskMemFree(arrayPointer);
            }
        }
        finally
        {
            ReleaseCom(attributes);
        }
    }

    private static IMFSourceReader CreateReader(IMFMediaSource mediaSource, D3D11On12Bridge bridge)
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

                PInvoke.MFCreateSourceReaderFromMediaSource(mediaSource, attributes, out IMFSourceReader reader);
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

    // [Query] First NV12 video mode the device natively offers; the reader converts nothing itself,
    // so requesting a non-native subtype fails with MF_E_TOPO_CODEC_NOT_FOUND (spec §8).
    private static unsafe (int Width, int Height) NegotiateNv12(IMFSourceReader reader)
    {
        Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
        Guid videoId = PInvoke.MFMediaType_Video;
        Guid subKey = PInvoke.MF_MT_SUBTYPE;
        Guid nv12Id = PInvoke.MFVideoFormat_NV12;
        Guid sizeKey = PInvoke.MF_MT_FRAME_SIZE;

        for (uint index = 0; ; index++)
        {
            IMFMediaType native;
            try
            {
                reader.GetNativeMediaType(FirstVideoStream, index, out native);
            }
            catch (COMException)
            {
                break; // MF_E_NO_MORE_TYPES ends the enumeration.
            }

            try
            {
                Guid major = default;
                native.GetGUID(&majorKey, &major);
                if (major != videoId)
                    continue;

                Guid subtype = default;
                native.GetGUID(&subKey, &subtype);
                if (subtype != nv12Id)
                    continue;

                native.GetUINT64(&sizeKey, out ulong packed);
                return ((int)(packed >> 32), (int)(packed & 0xFFFF_FFFF));
            }
            finally
            {
                ReleaseCom(native);
            }
        }

        throw new NoCameraException("The capture device offers no NV12 mode; degrading to the synthetic NV12 source.");
    }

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

    // [Query] NV12 needs even dimensions; unset fields fall back to the phase-0 720p default.
    private static SourceSettings Normalize(SourceSettings settings)
    {
        SourceSettings fallback = SourceSettings.Default720p;
        int width = (settings.Width > 0 ? settings.Width : fallback.Width) & ~1;
        int height = (settings.Height > 0 ? settings.Height : fallback.Height) & ~1;
        double fps = settings.Fps > 0 ? settings.Fps : fallback.Fps;

        return new SourceSettings(width, height, fps);
    }

    // [Query] Media Foundation packs ratio-style attributes as high DWORD = numerator, low DWORD = denominator.
    private static ulong PackPair(int numerator, int denominator)
        => ((ulong)(uint)numerator << 32) | (uint)denominator;

    // CsWin32 0.3.333 does not project MFEnumDeviceSources, so the one missing import is declared
    // by hand against mf.dll; the CoTaskMemFree pairing for the returned array lives in ole32.dll.
    // Native parameter order is (attributes, array, count): verified empirically on 2026-11-18 —
    // the documented (attributes, count, array) order returns S_OK with swapped garbage (a heap
    // pointer lands in count, the count lands in the array slot; cross-checked in both orders).
    [LibraryImport("mf.dll")]
    private static partial int MFEnumDeviceSources(nint attributes, out nint videoSourceArray, out uint sourceCount);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pv);

    private static unsafe void SetGuid(IMFAttributes attributes, Guid key, Guid value)
        => attributes.SetGUID(&key, &value);

    private static unsafe void SetUnknown(IMFAttributes attributes, Guid key, object value)
        => attributes.SetUnknown(&key, value);

    // CsWin32 0.3.x projects COM types as interfaces backed by plain RCWs (verified: the runtime
    // type is System.__ComObject). Lifetimes use ReleaseComObject; raw pointers cross only the two
    // hand-declared boundaries (MFEnumDeviceSources, IMFDXGIBuffer vtable).
    private static void ReleaseCom(object com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }

    // Manual vtable call for the single IMFDXGIBuffer slot the capture path needs: vtable[3] is
    // GetResource in mfobjects.idl order. A negative HRESULT surfaces as a zero handle, so the
    // caller keeps its boolean contract instead of catching.
    private static unsafe nint GetDxgiResource(nint buffer, Guid iid)
    {
        nint result = 0;
        nint* vtable = *(nint**)buffer;
        var getResource = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[3];
        return getResource(buffer, &iid, &result) < 0 ? 0 : result;
    }
}
