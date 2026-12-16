using System.Diagnostics;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Owns the keyed-mutex BGRA shared-texture ring and D3D11 VideoProcessor NV12 conversion targets.
/// Producer calls (<see cref="TryAcquireRenderSlot"/>, <see cref="AbortRenderSlot"/>,
/// <see cref="ReleaseRenderSlotToEncoder"/>, <see cref="DisposeRenderSide"/>) run on the 11on12 render thread;
/// consumer calls (<see cref="ConvertSlotToNv12"/>, <see cref="DisposeEncoderSide"/>) run on the encoder side.
/// </summary>
internal sealed class D3D11Nv12SurfacePool
{
    private const int WaitTimeoutHResult = 0x00000102;

    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly ID3D11VideoProcessorEnumerator _videoEnumerator;
    private readonly ID3D11VideoProcessor _videoProcessor;
    private readonly SharedSlot[] _slots;
    private readonly ID3D11Texture2D[] _nv12Textures;
    private readonly ID3D11VideoProcessorInputView[] _sharedInputViews;
    private readonly ID3D11VideoProcessorOutputView[] _nv12OutputViews;
    private readonly int _width;
    private readonly int _height;
    private ID3D11Texture2D? _nv12Staging;
    private int _nextSlot;

    private D3D11Nv12SurfacePool(
        ID3D11DeviceContext context,
        ID3D11VideoDevice videoDevice,
        ID3D11VideoContext videoContext,
        ID3D11VideoProcessorEnumerator videoEnumerator,
        ID3D11VideoProcessor videoProcessor,
        SharedSlot[] slots,
        ID3D11Texture2D[] nv12Textures,
        ID3D11VideoProcessorInputView[] sharedInputViews,
        ID3D11VideoProcessorOutputView[] nv12OutputViews,
        int width,
        int height)
    {
        _width = width;
        _height = height;
        _context = context;
        _videoDevice = videoDevice;
        _videoContext = videoContext;
        _videoEnumerator = videoEnumerator;
        _videoProcessor = videoProcessor;
        _slots = slots;
        _nv12Textures = nv12Textures;
        _sharedInputViews = sharedInputViews;
        _nv12OutputViews = nv12OutputViews;
    }

    public int SlotCount => _slots.Length;

    /// <summary>[Command] Creates the video processor and the shared BGRA/NV12 texture ring on the encoder device.</summary>
    public static unsafe D3D11Nv12SurfacePool Create(
        ID3D11Device encoderDevice,
        ID3D11DeviceContext encoderContext,
        ID3D11Device renderDevice,
        int width,
        int height,
        int fps,
        int slotCount)
    {
        ID3D11VideoDevice? videoDevice = null;
        ID3D11VideoContext? videoContext = null;
        ID3D11VideoProcessorEnumerator? enumerator = null;
        ID3D11VideoProcessor? processor = null;
        SharedSlot[]? slots = null;
        ID3D11Texture2D[]? nv12Textures = null;
        ID3D11VideoProcessorInputView[]? sharedViews = null;
        ID3D11VideoProcessorOutputView[]? outputViews = null;

        try
        {
            videoDevice = encoderDevice.QueryInterface<ID3D11VideoDevice>();
            videoContext = encoderContext.QueryInterface<ID3D11VideoContext>();

            VideoProcessorContentDescription content = new()
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputWidth = (uint)width,
                InputHeight = (uint)height,
                InputFrameRate = new Rational((uint)fps, 1),
                OutputWidth = (uint)width,
                OutputHeight = (uint)height,
                OutputFrameRate = new Rational((uint)fps, 1),
                Usage = VideoUsage.PlaybackNormal,
            };
            enumerator = videoDevice.CreateVideoProcessorEnumerator(content);
            processor = videoDevice.CreateVideoProcessor(enumerator, 0);
            videoContext.VideoProcessorSetStreamColorSpace(processor, 0, new VideoProcessorColorSpace
            {
                Usage = 0,
                RGB_Range = 0,
                YCbCr_Matrix = 0,
                YCbCr_xvYCC = 0,
                Nominal_Range = 2, // full-range BGRA in
            });
            videoContext.VideoProcessorSetOutputColorSpace(processor, new VideoProcessorColorSpace
            {
                Usage = 0,
                RGB_Range = 0,
                YCbCr_Matrix = 1, // BT.709: the HD matrix players assume for untagged/HD H.264
                YCbCr_xvYCC = 0,
                Nominal_Range = 1, // limited-range YCbCr out
            });
            RawRect frameRect = new System.Drawing.Rectangle(0, 0, width, height);
            videoContext.VideoProcessorSetStreamSourceRect(processor, 0, new RawBool(true), frameRect);
            videoContext.VideoProcessorSetStreamDestRect(processor, 0, new RawBool(true), frameRect);
            videoContext.VideoProcessorSetOutputTargetRect(processor, new RawBool(true), frameRect);
            videoContext.VideoProcessorSetStreamOutputRate(processor, 0, VideoProcessorOutputRate.Normal, new RawBool(false), null);

            nv12Textures = new ID3D11Texture2D[slotCount];
            sharedViews = new ID3D11VideoProcessorInputView[slotCount];
            outputViews = new ID3D11VideoProcessorOutputView[slotCount];
            slots = new SharedSlot[slotCount];
            for (int i = 0; i < slotCount; i++)
            {
                // The private NV12 target is what the MFT reads. RenderTarget is what the video processor output needs.
                ID3D11Texture2D nv12 = encoderDevice.CreateTexture2D(new Texture2DDescription(
                    Format.NV12, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget,
                    ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));
                nv12Textures[i] = nv12;
                slots[i] = CreateSharedSlot(encoderDevice, renderDevice, width, height);
                sharedViews[i] = videoDevice.CreateVideoProcessorInputView(slots[i].EncoderTexture, enumerator,
                    new VideoProcessorInputViewDescription
                    {
                        FourCC = 0,
                        ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
                    });
                outputViews[i] = videoDevice.CreateVideoProcessorOutputView(nv12, enumerator,
                    new VideoProcessorOutputViewDescription
                    {
                        ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
                    });
            }

            return new D3D11Nv12SurfacePool(
                encoderContext, videoDevice, videoContext, enumerator, processor,
                slots, nv12Textures, sharedViews, outputViews, width, height);
        }
        catch
        {
            DisposeCreatedArrays(slots, nv12Textures, sharedViews, outputViews, includeRenderSide: true);
            processor?.Dispose();
            enumerator?.Dispose();
            videoContext?.Dispose();
            videoDevice?.Dispose();
            throw;
        }
    }

    /// <summary>[Command] Claims a free BGRA shared texture on the 11on12 render device.</summary>
    public bool TryAcquireRenderSlot(out int slot, out ID3D11Texture2D target)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            int index = (_nextSlot + i) % _slots.Length;
            SharedSlot candidate = _slots[index];
            if (candidate.RenderOwned)
                continue;

            try
            {
                if (TryAcquireKeyedMutex(candidate.RenderMutex, 0, 0, out _))
                {
                    candidate.RenderOwned = true;
                    _nextSlot = (index + 1) % _slots.Length;
                    slot = index;
                    target = candidate.RenderTexture;
                    return true;
                }
            }
            catch
            {
                // A slot that cannot be entered is simply busy; try the next one.
            }
        }

        slot = -1;
        target = null!;
        return false;
    }

    /// <summary>[Command] Returns a claimed render slot back to key 0 without submitting.</summary>
    public void AbortRenderSlot(int slot)
    {
        if ((uint)slot >= (uint)_slots.Length)
            return;

        SharedSlot shared = _slots[slot];
        if (!shared.RenderOwned)
            return;

        shared.RenderOwned = false;
        try
        {
            shared.RenderMutex.ReleaseSync(0);
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[encode] hardware slot abort failed: {failure.Message}");
        }
    }

    /// <summary>[Command] Releases the render mutex to key 1 so the encoder worker can consume the slot.</summary>
    public bool TryReleaseRenderSlotToEncoder(int slot, out Exception? failure)
    {
        failure = null;
        if ((uint)slot >= (uint)_slots.Length)
            return false;

        SharedSlot shared = _slots[slot];
        if (!shared.RenderOwned)
            return false;

        shared.RenderOwned = false;
        try
        {
            shared.RenderMutex.ReleaseSync(1);
            return true;
        }
        catch (Exception ex)
        {
            failure = ex;
            return false;
        }
    }

    /// <summary>[Command] Acquires key 1 on the encoder device, converts BGRA->NV12, and releases back to key 0.</summary>
    public bool TryConvertSlotToNv12(
        int slot, int acquireTimeoutMs, out ID3D11Texture2D nv12Texture, out bool timedOut, out Exception? mutexFailure)
    {
        nv12Texture = _nv12Textures[slot];
        SharedSlot shared = _slots[slot];
        timedOut = false;
        mutexFailure = null;

        try
        {
            if (!TryAcquireKeyedMutex(shared.EncoderMutex, 1, (uint)acquireTimeoutMs, out int hr))
            {
                if (hr != WaitTimeoutHResult)
                    Trace.WriteLine($"[encode] encoder mutex acquire returned 0x{hr:X8} on slot {slot}");
                timedOut = true;
                return false;
            }

            shared.EncoderOwned = true;
        }
        catch (Exception failure)
        {
            mutexFailure = failure;
            return false;
        }

        try
        {
            _videoContext.VideoProcessorBlt(_videoProcessor, _nv12OutputViews[slot], 0,
                [new VideoProcessorStream { Enable = true, InputSurface = _sharedInputViews[slot] }])
                .CheckError();
            _context.Flush();
            return true;
        }
        finally
        {
            if (shared.EncoderOwned)
            {
                shared.EncoderOwned = false;
                shared.EncoderMutex.ReleaseSync(0);
            }
        }
    }

    /// <summary>
    /// [Command] Copies one converted NV12 slot into packed destination bytes (width*height*3/2) on the
    /// encoder context: staging copy + Map on the calling (worker) thread, rows repacked to tight width.
    /// </summary>
    public bool TryReadbackNv12(int slot, Span<byte> destination, out Exception? failure)
    {
        failure = null;
        if ((uint)slot >= (uint)_slots.Length || destination.Length < _width * _height * 3 / 2)
        {
            failure = new ArgumentException("NV12 readback slot or destination is out of range.", nameof(slot));
            return false;
        }

        try
        {
            _nv12Staging ??= CreateNv12Staging();
            _context.CopyResource(_nv12Staging, _nv12Textures[slot]);
            Result mappedResult = _context.Map(_nv12Staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None,
                out MappedSubresource mapped);
            if (mappedResult.Failure)
                throw new InvalidOperationException($"Mapping the NV12 staging texture failed: {mappedResult}");
            try
            {
                int pitch = (int)mapped.RowPitch;
                unsafe
                {
                    byte* source = (byte*)mapped.DataPointer;
                    if (pitch == _width)
                    {
                        // Tight rows (the common 4K/1080p pitch): both planes are contiguous blocks.
                        new Span<byte>(source, _width * _height).CopyTo(destination);
                        byte* chroma = source + (long)pitch * _height;
                        new Span<byte>(chroma, _width * _height / 2)
                            .CopyTo(destination.Slice(_width * _height));
                    }
                    else
                    {
                        for (int y = 0; y < _height; y++)
                            new Span<byte>(source + (long)y * pitch, _width)
                                .CopyTo(destination.Slice(y * _width, _width));

                        byte* chroma = source + (long)pitch * _height;
                        int chromaOffset = _width * _height;
                        for (int y = 0; y < _height / 2; y++)
                            new Span<byte>(chroma + (long)y * pitch, _width)
                                .CopyTo(destination.Slice(chromaOffset + y * _width, _width));
                    }
                }
            }
            finally
            {
                _context.Unmap(_nv12Staging, 0);
            }

            return true;
        }
        catch (Exception ex)
        {
            failure = ex;
            return false;
        }
    }

    private ID3D11Texture2D CreateNv12Staging()
    {
        using ID3D11Device device = ((ID3D11DeviceChild)_nv12Textures[0]).Device;
        {
            return device.CreateTexture2D(new Texture2DDescription(
                Format.NV12, (uint)_width, (uint)_height, 1, 1,
                BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        }
    }

    public void DisposeEncoderSide()
    {
        _nv12Staging?.Dispose();
        _nv12Staging = null;
        DisposeCreatedArrays(_slots, _nv12Textures, _sharedInputViews, _nv12OutputViews, includeRenderSide: false);
        _videoProcessor.Dispose();
        _videoEnumerator.Dispose();
        _videoContext.Dispose();
        _videoDevice.Dispose();
    }

    public void DisposeRenderSide()
    {
        for (int i = 0; i < _slots.Length; i++)
            _slots[i].DisposeRenderSide();
    }

    private static void DisposeCreatedArrays(
        SharedSlot[]? slots,
        ID3D11Texture2D[]? nv12Textures,
        ID3D11VideoProcessorInputView[]? sharedViews,
        ID3D11VideoProcessorOutputView[]? outputViews,
        bool includeRenderSide)
    {
        int count = nv12Textures?.Length ?? slots?.Length ?? 0;
        for (int i = 0; i < count; i++)
        {
            if (sharedViews is not null && i < sharedViews.Length)
                sharedViews[i]?.Dispose();
            if (outputViews is not null && i < outputViews.Length)
                outputViews[i]?.Dispose();
            if (slots is not null && i < slots.Length && slots[i] is { } slot)
            {
                if (includeRenderSide)
                    slot.Dispose();
                else
                    slot.DisposeEncoderSide();
            }
            if (nv12Textures is not null && i < nv12Textures.Length)
                nv12Textures[i]?.Dispose();
        }
    }

    private static SharedSlot CreateSharedSlot(
        ID3D11Device encoderDevice, ID3D11Device renderDevice, int width, int height)
    {
        // Created on the encoder device, opened on the 11on12 device: both are D3D11, so the keyed mutex is legal.
        ID3D11Texture2D texture = encoderDevice.CreateTexture2D(new Texture2DDescription(
            Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None,
            1, 0, ResourceOptionFlags.SharedKeyedMutex));
        try
        {
            using IDXGIResource resource = texture.QueryInterface<IDXGIResource>();
            ID3D11Texture2D renderTexture = renderDevice.OpenSharedResource<ID3D11Texture2D>(resource.SharedHandle);
            try
            {
                return new SharedSlot(
                    texture,
                    renderTexture,
                    texture.QueryInterface<IDXGIKeyedMutex>(),
                    renderTexture.QueryInterface<IDXGIKeyedMutex>());
            }
            catch
            {
                renderTexture.Dispose();
                throw;
            }
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    // IDXGIKeyedMutex::AcquireSync returns WAIT_TIMEOUT (0x102) and WAIT_ABANDONED (0x80) as non-negative HRESULTs;
    // Vortice's void projection suppresses them without throwing, so query the raw COM HRESULT strictly for S_OK (0).
    private static unsafe bool TryAcquireKeyedMutex(IDXGIKeyedMutex mutex, ulong key, uint timeoutMs, out int hr)
    {
        nint ptr = mutex.NativePointer;
        if (ptr == 0)
        {
            hr = unchecked((int)0x80070006); // E_HANDLE
            return false;
        }

        hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)(*(nint**)ptr)[8])(ptr, key, timeoutMs);
        return hr == 0;
    }

    private sealed class SharedSlot : IDisposable
    {
        private bool _encoderDisposed;
        private bool _renderDisposed;

        public SharedSlot(ID3D11Texture2D encoderTexture, ID3D11Texture2D renderTexture,
            IDXGIKeyedMutex encoderMutex, IDXGIKeyedMutex renderMutex)
        {
            EncoderTexture = encoderTexture;
            RenderTexture = renderTexture;
            EncoderMutex = encoderMutex;
            RenderMutex = renderMutex;
        }

        public ID3D11Texture2D EncoderTexture { get; }
        public ID3D11Texture2D RenderTexture { get; }
        public IDXGIKeyedMutex EncoderMutex { get; }
        public IDXGIKeyedMutex RenderMutex { get; }
        public bool RenderOwned { get; set; }
        public bool EncoderOwned { get; set; }

        public void DisposeEncoderSide()
        {
            if (_encoderDisposed)
                return;
            _encoderDisposed = true;
            EncoderMutex.Dispose();
            EncoderTexture.Dispose();
        }

        public void DisposeRenderSide()
        {
            if (_renderDisposed)
                return;
            _renderDisposed = true;
            RenderMutex.Dispose();
            RenderTexture.Dispose();
        }

        public void Dispose()
        {
            DisposeRenderSide();
            DisposeEncoderSide();
        }
    }
}
