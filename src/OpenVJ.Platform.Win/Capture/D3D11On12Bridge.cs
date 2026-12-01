using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Core.Capture;
using OpenVJ.Plugin.Contract;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice;
using Vortice.Mathematics;
using ID3D11On12Device = Vortice.Direct3D11on12.ID3D11On12Device;
using ID3D11On12Device2 = Vortice.Direct3D11on12.ID3D11On12Device2;
// Layout and dimension in this file always describe a D3D12 resource; the D3D11 namesakes are unused.
using TextureLayout = Vortice.Direct3D12.TextureLayout;
using ResourceDimension = Vortice.Direct3D12.ResourceDimension;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// D3D11On12 bridge over the STEP 2 D3D12 device (step-3 §1, §3). It owns a fixed pool of NV12 staging
/// textures plus paired tight Y (R8) / UV (R8G8) planes; every texture is created on the D3D12 device and
/// wrapped into D3D11, so the capture thread writes through one 11 immediate context while Skia samples the
/// very same memory as D3D12 resources. No pixel data crosses the CPU boundary (invariant 2).
/// Entry lifecycle is the Core <see cref="FramePool"/> state machine
/// (Free -> Writing -> Ready -> Reading -> Free):
/// <c>PublishEntry</c> claims a free entry for writing, <c>BeginD3D11</c> acquires its wrapped resources,
/// <c>EndD3D11</c> releases them, flushes the 11 batch, signals the entry fence and publishes the entry as
/// Ready. The renderer acquires through <see cref="TryAcquireEntry"/> and returns it with
/// <see cref="ReleaseFrame"/>. An unread Ready frame is recycled by the pool and counted as a drop.
/// Threading: one producer thread only (the source that owns the bridge); D3D12 queue signals are free-threaded.
/// </summary>
public sealed class D3D11On12Bridge : IDisposable
{
    /// <summary>Pool depth from step-3 §3: absorbs camera/render FPS mismatch without stalling capture.</summary>
    public const int PoolDepth = 4;

    // STEP 2 discipline: a wedged device must surface as a bounded failure, never an infinite stall.
    private const uint FenceTimeoutMilliseconds = 2000;

    // Temporary probe (OPENVJ_PROBE_ROUTING): a 16x16 grid per stage separates a zero plane from a wrong
    // row pitch or a shifted ramp, and is cheap enough to never matter on a two-shot diagnostic.
    private const int ProbeSamples = 16;

    // Plane slots are entry-parity encoded (luma = 2n + 1, chroma = 2n + 2) so a released frame maps back to
    // its entry without a side table, and every slot id stays positive for GpuTextureRef.IsValid.
    // External wraps are keyed by entry: one converted texture per pool slot, slot ids stay positive.
    private const int RgbaSlotBase = 1;

    private readonly ID3D12Device _device12;
    private readonly ID3D12CommandQueue _queue12;
    private readonly ID3D11Device _device11;
    private readonly ID3D11DeviceContext _context11;
    private readonly ID3D11On12Device _device11On12;
    private readonly ID3D11On12Device2 _device11On12V2;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly ID3D11VideoProcessorEnumerator _videoEnumerator;
    private readonly ID3D11VideoProcessor _videoProcessor;
    private readonly ID3D11Texture2D _bltTarget;
    private readonly ID3D11VideoProcessorOutputView _bltTargetView;

    private readonly ID3D12Fence _fence;
    private readonly nint _fenceEvent;
    private readonly PoolEntry[] _entries;
    private readonly FramePool _pool;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stagingWidth;
    private readonly int _stagingHeight;

    // TEMPORARY diagnostic state (OPENVJ_PROBE_ROUTING / OPENVJ_PROBE_ROUTING_DUMP): staging readbacks that
    // split the NV12 -> Rgba8 conversion into its three GPU stages. The dump flag implies the probe.
    private readonly bool _probeRouting =
        Environment.GetEnvironmentVariable("OPENVJ_PROBE_ROUTING") is not null ||
        Environment.GetEnvironmentVariable("OPENVJ_PROBE_ROUTING_DUMP") is not null;
    private readonly bool _probeRoutingDump = Environment.GetEnvironmentVariable("OPENVJ_PROBE_ROUTING_DUMP") is not null;
    private ID3D11Texture2D? _probeLumaStaging;
    private ID3D11Texture2D? _probeRgbaStaging;
    private ID3D11Texture2D? _uploadStaging;
    private long _uploadsSeen;
    private long _conversionsSeen;

    private readonly object _fenceLock = new();
    private ulong _fenceValue;
    private bool _disposed;

    /// <summary>
    /// Session default (the ViewportSession model): the phase-0 720p geometry every capture path
    /// is verified against. Sources that negotiate their own size use the explicit overload.
    /// </summary>
    public D3D11On12Bridge(nint adapter, nint device, nint queue)
        : this(adapter, device, queue, SourceSettings.Default720p.Width, SourceSettings.Default720p.Height)
    {
    }

    public D3D11On12Bridge(nint adapter, nint device, nint queue, int width, int height)
    {
        // The adapter is carried for parity with the swapchain seam; 11On12 derives it from the D3D12 device.
        if (adapter == 0 || device == 0 || queue == 0)
            throw new ArgumentException("The bridge needs the live D3D12 adapter, device and direct queue.", nameof(device));
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Capture dimensions must be positive.");
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("NV12 needs even frame dimensions: 4:2:0 chroma is half-rate on both axes.", nameof(width));

        _width = width;
        _height = height;
        // Hardware VideoProcessor / 11on12 align NV12 subresource plane offsets to 16-pixel macroblocks.
        _stagingWidth = StrideMath.AlignUp16(width);
        _stagingHeight = StrideMath.AlignUp16(height);

        // Borrowed handles: the swapchain owns these D3D12 objects, so the wrappers take no reference and are
        // never disposed by the bridge.
        _device12 = new ID3D12Device(device);
        _queue12 = new ID3D12CommandQueue(queue);

        FeatureLevel[] featureLevels = [FeatureLevel.Level_11_0];
        IUnknown[] commandQueues = [_queue12];
        // Verified shape (Vortice 3.8.3): 8 params — no separate counts, node mask is a plain uint.
        var created = Vortice.Direct3D11on12.Apis.D3D11On12CreateDevice(
            _device12,
            DeviceCreationFlags.None,
            featureLevels,
            commandQueues,
            0u,
            out ID3D11Device device11,
            out ID3D11DeviceContext context11,
            out _);
        if (created.Failure)
            throw new InvalidOperationException($"D3D11On12CreateDevice failed: {created}");

        try
        {
            _device11 = device11;
            _context11 = context11;
            EnableMultithreadProtection(_context11.NativePointer);
            _device11On12 = _device11.QueryInterface<ID3D11On12Device>();
        _device11On12V2 = _device11.QueryInterface<ID3D11On12Device2>();

        // Hardware conversion (spec §5 F1): the 11on12 device exposes the video pipeline, so NV12
        // becomes Rgba8 with VideoProcessorBlt instead of a Skia-sampled chroma plane (Skia-D3D12
        // cannot texture R8G8_UNORM — verified gap, not a driver quirk).
        _videoDevice = _device11.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _context11.QueryInterface<ID3D11VideoContext>();
        VideoProcessorContentDescription content = new()
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)_stagingWidth,
            InputHeight = (uint)_stagingHeight,
            InputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
            OutputFrameRate = new Rational(60, 1),
            Usage = VideoUsage.PlaybackNormal,
        };
        _videoEnumerator = _videoDevice.CreateVideoProcessorEnumerator(content);
        _videoProcessor = _videoDevice.CreateVideoProcessor(_videoEnumerator, 0);
        _videoContext.VideoProcessorSetStreamColorSpace(_videoProcessor, 0, new VideoProcessorColorSpace
        {
            Usage = 0, // PlaybackNormal
            RGB_Range = 0,
            YCbCr_Matrix = 0, // BT.601
            YCbCr_xvYCC = 0,
            Nominal_Range = 1, // 16-235, limited-range codes in
        });
        _videoContext.VideoProcessorSetOutputColorSpace(_videoProcessor, new VideoProcessorColorSpace
        {
            Usage = 0,
            RGB_Range = 0, // full-range RGB out
            YCbCr_Matrix = 0,
            YCbCr_xvYCC = 0,
            Nominal_Range = 2, // 0-255
        });
        // Geometry is processor state that is NOT defaulted to the surface: an unset stream/output rectangle
        // blits nothing and leaves the target untouched, which reads back as a black frame. Pin both to the
        // frame, and pin the output rate to Normal (no rate conversion; only Custom/Half depend on the caps).
        // RawRect exposes readonly fields only, so the documented Rectangle -> RawRect conversion builds it.
        RawRect frameRect = new System.Drawing.Rectangle(0, 0, _width, _height);
        _videoContext.VideoProcessorSetStreamSourceRect(_videoProcessor, 0, new RawBool(true), frameRect);
        _videoContext.VideoProcessorSetOutputTargetRect(_videoProcessor, new RawBool(true), frameRect);
        _videoContext.VideoProcessorSetStreamDestRect(_videoProcessor, 0, new RawBool(true), frameRect);
        _videoContext.VideoProcessorSetStreamOutputRate(_videoProcessor, 0, VideoProcessorOutputRate.Normal,
            new RawBool(false), null);
        // The processor cannot render into a wrapped resource (output views need RenderTarget bind),
        // so frames land on this plain D3D11 target and are copied into the sampled texture below.
        _bltTarget = _device11.CreateTexture2D(new Texture2DDescription(
            Format.R8G8B8A8_UNorm, (uint)_width, (uint)_height, 1, 1,
            BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));
        _bltTargetView = _videoDevice.CreateVideoProcessorOutputView(_bltTarget, _videoEnumerator,
            new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
            });

        _fence = _device12.CreateFence(0, Vortice.Direct3D12.FenceFlags.None);
        _fenceEvent = CreateEvent(0, manualReset: false, initialState: false, name: 0);
        if (_fenceEvent == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateEvent failed for the capture fence.");

            _pool = new FramePool(PoolDepth);
            _entries = new PoolEntry[PoolDepth];
            for (int i = 0; i < _entries.Length; i++)
                _entries[i] = CreateEntry();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int Width => _width;

    public int Height => _height;

    /// <summary>[Query] Frames the capture side overwrote before the renderer acquired them.</summary>
    public long DroppedFrames => _pool.DroppedFrames;

    /// <summary>[Query] Native ID3D11Device* handed to the Media Foundation DXGI device manager.</summary>
    public nint Device11Pointer => _device11.NativePointer;

    /// <summary>[Query] Native ID3D11DeviceContext* for the ID3D10Multithread handshake.</summary>
    public nint Context11Pointer => _context11.NativePointer;

    /// <summary>
    /// [Command] Claims the next free entry for writing and waits (2 s bound) until the GPU finished the
    /// previous cycle of that entry. Newest-wins: the entry this write replaces goes Ready the moment
    /// <see cref="EndD3D11"/> publishes it, and an unread Ready frame is recycled by the pool as a drop.
    /// Returns <see cref="FramePool.NoEntry"/> when the renderer still holds every entry.
    /// </summary>
    public int PublishEntry()
    {
        ThrowIfDisposed();

        int entry = _pool.BeginWrite();
        if (entry == FramePool.NoEntry)
            return FramePool.NoEntry;

        if (WaitForFenceValue(_entries[entry].FenceValue, FenceTimeoutMilliseconds))
            return entry;

        _pool.CancelWrite(entry);
        throw new InvalidOperationException("GPU fence wait timed out while claiming a capture entry; the D3D12 device is wedged.");
    }

    /// <summary>
    /// [Command] Converts the entry's NV12 staging into its tight RGBA plane on the 11 context, in
    /// hardware (spec §5 F1: VideoProcessorBlt). Requires <see cref="BeginD3D11"/> on the entry; the
    /// fence handshake in EndD3D11 orders Skia's sampling after this write.
    /// </summary>
    public void ConvertToRgba(int entry)
    {
        ThrowIfDisposed();
        PoolEntry target = AcquiredEntry(entry);

        VideoProcessorStream stream = new()
        {
            Enable = true,
            OutputIndex = 0,
            InputFrameOrField = 0,
            PastFrames = 0,
            FutureFrames = 0,
            InputSurface = target.StagingView,
        };
        Result blt = _videoContext.VideoProcessorBlt(_videoProcessor, _bltTargetView, 0, [stream]);
        if (blt.Failure)
            throw new InvalidOperationException($"VideoProcessorBlt failed: {blt}");

        // Same-queue GPU copy into the wrapped texture Skia samples; ordered by the EndD3D11 fence.
        CopyPlane(_bltTarget, 0, _width, _height, target.Rgba.View11, 0, _width, _height);

        ProbeConversion(entry); // TEMPORARY (OPENVJ_PROBE_ROUTING)
    }

    /// <summary>
    /// [Command] Same plane split for a camera sample texture that never enters the pool as NV12: the two
    /// planes of <paramref name="source"/> are box-copied straight into the entry's tight Y/UV planes, so the
    /// camera buffer's padding and any oversize frame are clipped by the box math.
    /// </summary>
    public void CopyPlanesFrom(ID3D11Texture2D source, int entry)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(source);
        PoolEntry target = AcquiredEntry(entry);

        Texture2DDescription description = source.Description;
        int sourceWidth = (int)description.Width;
        int sourceHeight = (int)description.Height;

        CopyPlane(source, StrideMath.LumaSubresource, sourceWidth, sourceHeight, target.Staging, StrideMath.LumaSubresource, _width, _height);
        CopyPlane(source, StrideMath.ChromaSubresource, sourceWidth / 2, sourceHeight / 2, target.Staging, StrideMath.ChromaSubresource, _width / 2, _height / 2);
    }

    /// <summary>[Query] Native ID3D12Resource* of the entry's converted RGBA plane, for Skia's Ganesh wrap.</summary>
    public nint RgbaResource(int entry)
    {
        ThrowIfDisposed();
        return EntryAt(entry).Rgba.Resource12.NativePointer;
    }

    /// <summary>
    /// [Command] DEGRADATION, the import counterpart of the encoder readback: fills a claimed pool entry from one
    /// NV12 frame that Media Foundation decoded into system memory. The source reader hands back no D3D11 textures on
    /// this machine (measured: 89 of 90 samples), so the planes are uploaded with UpdateSubresource — the pool's
    /// staging texture is a DEFAULT resource created for exactly this primitive. Presentation stays a GPU texture.
    /// </summary>
    public void UploadEntry(int entry, nint luma, uint lumaPitch, nint chroma, uint chromaPitch)
    {
        ThrowIfDisposed();
        if (luma == 0 || chroma == 0)
            throw new ArgumentException("An upload needs both NV12 planes.", nameof(luma));

        PoolEntry target = EntryAt(entry);
        // Upload via Map(Write) + CopyResource on a 16-aligned NV12 staging surface: 11on12 UpdateSubresource
        // on subresource 1 misaligns chroma rows when srcRowPitch != width or height is non-16-aligned.
        _uploadStaging ??= _device11.CreateTexture2D(new Texture2DDescription(
            Format.NV12, (uint)_stagingWidth, (uint)_stagingHeight, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Write, 1, 0, ResourceOptionFlags.None));

        unsafe
        {
            MappedSubresource mapped = _context11.Map(_uploadStaging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte* dst = (byte*)mapped.DataPointer;
                uint dstPitch = mapped.RowPitch;
                byte* srcY = (byte*)luma;
                for (int y = 0; y < _height; y++)
                    Buffer.MemoryCopy(srcY + (long)y * lumaPitch, dst + (long)y * dstPitch, _width, _width);

                byte* dstUv = dst + (long)_stagingHeight * dstPitch;
                byte* srcUv = (byte*)chroma;
                int uvHeight = _height / 2;
                for (int y = 0; y < uvHeight; y++)
                    Buffer.MemoryCopy(srcUv + (long)y * chromaPitch, dstUv + (long)y * dstPitch, _width, _width);
            }
            finally
            {
                _context11.Unmap(_uploadStaging, 0);
            }

            _context11.CopyResource(target.Staging, _uploadStaging);
        }
    }

    /// <summary>[Command] Creates the encoder pair: a D3D12 resource Skia draws into and its 11on12 wrapped view. The
    /// zero-copy path copies that view into a shared texture the hardware MFT reads; the fallback reads it back.</summary>
    public EncoderSurface CreateEncoderSurface(int width, int height)
    {
        ThrowIfDisposed();
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Encoder dimensions must be positive.");

        // ALLOW_RENDER_TARGET is what makes the pair usable: D3D12 refuses an RTV on a resource without it. B8G8R8A8
        // because Media Foundation's RGB32 input type is B8G8R8A8 in memory, so the readback copies bytes 1:1 under
        // no channel swap. The view is only ever a copy source, so 11on12 acquires it straight into COPY_SOURCE.
        WrappedTexture texture = CreateTexture(
            Format.B8G8R8A8_UNorm, width, height, ResourceStates.Common,
            Vortice.Direct3D12.ResourceFlags.AllowRenderTarget, ResourceStates.CopySource);

        return new EncoderSurface(texture.Resource12, texture.View11, width, height);
    }

    /// <summary>
    /// [Command] CPU FALLBACK, used only when no hardware encoder MFT is available (spec §2.3.2 "degrade, never
    /// fail"). Media Foundation's SinkWriter rejects every texture sample on the tested hardware — RGB32 and NV12,
    /// an 11on12 view, a plain 11on12 texture, a shared one and a texture of a native D3D11 device all return
    /// E_INVALIDARG from WriteSample, while system-memory samples encode correctly — so the fallback records the
    /// composite through a staging texture. Presentation never takes this path.
    /// </summary>
    public void ReadbackEncoderSurface(in EncoderSurface surface, nint destination, int destinationStride)
    {
        ThrowIfDisposed();
        if (destination == 0)
            throw new ArgumentException("A readback needs a destination pointer.", nameof(destination));

        int rowBytes = surface.Width * 4;
        if (destinationStride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(destinationStride), destinationStride,
                $"A {surface.Width}-pixel row is {rowBytes} bytes.");

        ID3D11Texture2D staging = EnsureReadbackStaging(surface.Width, surface.Height);
        ID3D11Resource[] wrapped = [surface.View11];
        _device11On12.AcquireWrappedResources(wrapped, 1);
        try
        {
            _context11.CopyResource(staging, surface.View11);
        }
        finally
        {
            _device11On12.ReleaseWrappedResources(wrapped, 1);
        }

        // Map blocks until the copy lands: the caller reads finished pixels, not a partial frame.
        Result mappedResult = _context11.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None,
            out MappedSubresource mapped);
        if (mappedResult.Failure)
            throw new InvalidOperationException($"Mapping the encoder staging texture failed: {mappedResult}");

        try
        {
            unsafe
            {
                for (int y = 0; y < surface.Height; y++)
                {
                    byte* source = (byte*)mapped.DataPointer + (long)y * (int)mapped.RowPitch;
                    byte* target = (byte*)destination + (long)y * destinationStride;
                    Buffer.MemoryCopy(source, target, destinationStride, rowBytes);
                }
            }
        }
        finally
        {
            _context11.Unmap(staging, 0);
        }
    }

    /// <summary>
    /// [Command] Copies the encoder surface into a shared texture opened on this bridge's 11on12 device. The producer
    /// half of the zero-copy record path: the hardware MFT reads that texture through its own device, so the frame is
    /// never mapped on the CPU. The caller holds the shared texture's keyed mutex; this copy is ordered before its
    /// release on the same immediate context.
    /// </summary>
    public void CopyEncoderSurfaceToShared(in EncoderSurface surface, ID3D11Texture2D sharedTarget)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(sharedTarget);

        ID3D11Resource[] wrapped = [surface.View11];
        _device11On12.AcquireWrappedResources(wrapped, 1);
        try
        {
            _context11.CopyResource(sharedTarget, surface.View11);
        }
        finally
        {
            _device11On12.ReleaseWrappedResources(wrapped, 1);
        }

        // Flush the 11on12 immediate context before the caller releases the keyed mutex to the encoder device.
        _context11.Flush();
    }

    private ID3D11Texture2D? _readbackStaging;
    private int _readbackWidth;
    private int _readbackHeight;

    // [Query] One staging texture per encoder geometry; recording recreates its surface on every Start, not per frame.
    private ID3D11Texture2D EnsureReadbackStaging(int width, int height)
    {
        if (_readbackStaging is not null && _readbackWidth == width && _readbackHeight == height)
            return _readbackStaging;

        _readbackStaging?.Dispose();
        _readbackStaging = _device11.CreateTexture2D(new Texture2DDescription(
            Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        _readbackWidth = width;
        _readbackHeight = height;
        return _readbackStaging;
    }

    /// <summary>
    /// One encoder destination: the D3D12 resource the composite is drawn into, its 11on12 view (the copy source of
    /// the readback) and the geometry the readback and the encoder agree on. Ownership passes to the caller, which
    /// must dispose the surface before this bridge: the 11on12 wrap registration lives on this device.
    /// </summary>
    public readonly struct EncoderSurface : IDisposable
    {
        private readonly ID3D12Resource _resource12;

        internal EncoderSurface(ID3D12Resource resource12, ID3D11Texture2D view11, int width, int height)
        {
            _resource12 = resource12;
            View11 = view11;
            Width = width;
            Height = height;
        }

        /// <summary>[Query] Native ID3D12Resource* for the backend's external-texture wrap.</summary>
        public nint Resource12 => _resource12.NativePointer;

        /// <summary>[Query] 11on12 wrapped view; the copy source of the readback.</summary>
        public ID3D11Texture2D View11 { get; }

        /// <summary>[Query] Encoder width in pixels (even, so 4:2:0 chroma is whole).</summary>
        public int Width { get; }

        /// <summary>[Query] Encoder height in pixels (even, so 4:2:0 chroma is whole).</summary>
        public int Height { get; }

        /// <summary>[Command] Drops the wrapped view first (that releases the 11on12 registration), then the resource.</summary>
        public void Dispose()
        {
            View11?.Dispose();
            _resource12?.Dispose();
        }
    }


    /// <summary>
    /// [Command] Acquires the entry's wrapped resources for D3D11 use; 11on12 performs the D3D12 -> writing
    /// state transition at this point. Idempotent per entry until <see cref="EndD3D11"/>.
    /// </summary>
    public void BeginD3D11(int entry)
    {
        ThrowIfDisposed();
        PoolEntry target = EntryAt(entry);
        if (target.Acquired)
            return;

        _device11On12.AcquireWrappedResources(target.WrappedResources, (uint)target.WrappedResources.Length);
        target.Acquired = true;
    }

    /// <summary>
    /// [Command] Releases the entry's wrapped resources (11on12 transitions them back to their sampled state),
    /// flushes the 11 batch onto the shared D3D12 queue, records the fence value that marks the write complete
    /// and publishes the entry as Ready for the renderer.
    /// </summary>
    public void EndD3D11(int entry)
    {
        ThrowIfDisposed();
        PoolEntry target = EntryAt(entry);

        if (target.Acquired)
        {
            _device11On12.ReleaseWrappedResources(target.WrappedResources, (uint)target.WrappedResources.Length);
            target.Acquired = false;
        }

        // Flush submits 11on12's internal command lists; the signal then orders the renderer's sampling after
        // this write on the shared queue and gives the next reuse of the entry something to wait on.
        _context11.Flush();
        target.FenceValue = SignalFence();
        _pool.Publish(entry);
    }

    /// <summary>
    /// [Command] Returns a failed write to the pool without publishing it: releases the wrapped resources when
    /// they are still acquired and counts no drop, so a capture error can never leak an entry.
    /// </summary>
    public void AbandonEntry(int entry)
    {
        ThrowIfDisposed();
        PoolEntry target = EntryAt(entry);

        if (target.Acquired)
        {
            _device11On12.ReleaseWrappedResources(target.WrappedResources, (uint)target.WrappedResources.Length);
            target.Acquired = false;
            _context11.Flush();
            target.FenceValue = SignalFence();
        }

        _pool.CancelWrite(entry);
    }

    /// <summary>
    /// [Command] Uploads one NV12 staging plane from CPU memory (the synthetic writer's data prep,
    /// step-3 §7 exception). The staging texture is a D3D11 DEFAULT texture: upload heaps cannot host
    /// committed Texture2D staging on this stack (RowMajor creation returns E_INVALIDARG), and the
    /// staging is never sampled, so UpdateSubresource is the correct primitive. Requires BeginD3D11.
    /// </summary>
    public void UploadNv12Plane(int entry, Nv12Plane plane, Span<byte> bytes, int rowPitch)
    {
        ThrowIfDisposed();
        PoolEntry target = AcquiredEntry(entry);

        Box planeBox = plane == Nv12Plane.Luma
            ? new Box(0, 0, 0, _width, _height, 1)
            : new Box(0, 0, 0, _width / 2, _height / 2, 1);
        _context11.UpdateSubresource(bytes, target.Staging, (uint)StrideMath.Subresource(plane), (uint)rowPitch, 0u, planeBox);

        // Every Vortice UpdateSubresource overload is void, so a rejected upload is silent. The device removal
        // reason is the one HRESULT the upload can surface; the staging readback in ProbeConversion is the proof.
        _uploadsSeen++;
        if (_probeRouting && _uploadsSeen == 1)
        {
            Result removed = _device11.DeviceRemovedReason;
            if (removed.Failure)
                Console.WriteLine($"[gpu] upload device-removed hr=0x{removed.Code:X8}");
        }
    }

    /// <summary>[Query] Newest Ready entry for the renderer, or false when capture has not published one.</summary>
    public bool TryAcquireEntry(out int entry)
    {
        ThrowIfDisposed();
        entry = _pool.TryAcquire();
        return entry != FramePool.NoEntry;
    }

    /// <summary>[Command] Returns an acquired entry to the pool; unknown or already released frames are no-ops.</summary>
    public void ReleaseFrame(in VideoFrame frame)
    {
        if (!frame.Texture.IsValid)
            return;

        _pool.Release(frame.Texture.SlotId - RgbaSlotBase);
    }

    /// <summary>
    /// [Query] Describes a Ready entry as the Core frame: both plane handles point at the D3D12 resources Skia
    /// wraps, so the engine converts NV12 -> Rgba8 entirely on the GPU.
    /// </summary>
    public VideoFrame CreateFrame(int entry, long frameIndex, double timestampSeconds, ColorMatrix matrix, ColorRange range)
    {
        ThrowIfDisposed();
        PoolEntry target = EntryAt(entry);

        var texture = new GpuTextureRef(entry + RgbaSlotBase, _width, _height, TexturePixelFormat.Rgba8);
        return new VideoFrame(texture, target.Rgba.Resource12.NativePointer, frameIndex, timestampSeconds, matrix, range, _width, _height);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // Bounded drain first: unwrapping hands the D3D12 resources back and requires an idle 11 batch.
        if (_context11 is not null && _fence is not null && _fenceEvent != 0)
        {
            _context11.Flush();
            WaitForFenceValue(SignalFence(), FenceTimeoutMilliseconds);
        }

        if (_entries is not null)
        {
            foreach (PoolEntry entry in _entries)
            {
                if (entry is null)
                    continue;
                if (_device11On12V2 is not null)
                    Unwrap(entry);
                entry.Dispose();
            }
        }

        _probeLumaStaging?.Dispose();
        _probeRgbaStaging?.Dispose();
        _uploadStaging?.Dispose();
        _readbackStaging?.Dispose();
        _bltTargetView?.Dispose();
        _bltTarget?.Dispose();
        _videoProcessor?.Dispose();
        _videoEnumerator?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        _device11On12V2?.Dispose();
        _device11On12?.Dispose();
        _context11?.Dispose();
        _device11?.Dispose();
        _fence?.Dispose();
        if (_fenceEvent != 0)
            CloseHandle(_fenceEvent);
    }

    private PoolEntry CreateEntry()
    {
        // The NV12 staging is a pure D3D11 DEFAULT texture: it is only ever a copy source, never sampled,
        // so UpdateSubresource is the upload primitive (no Map, no wrap, no fence interplay of its own).
        // The converted plane lives on the D3D12 default heap because Skia samples it; it is created in
        // the sampled state, which is also the 11on12 acquire/release boundary.
        ID3D11Texture2D staging = _device11.CreateTexture2D(new Texture2DDescription(
            Format.NV12, (uint)_stagingWidth, (uint)_stagingHeight, 1, 1,
            BindFlags.None, ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));
        WrappedTexture rgba = CreateTexture(Format.R8G8B8A8_UNorm, _width, _height, ResourceStates.PixelShaderResource);

        VideoProcessorInputViewDescription inputDescription = new()
        {
            FourCC = 0, // resource format (NV12) is unambiguous
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
        };
        ID3D11VideoProcessorInputView stagingView =
            _videoDevice.CreateVideoProcessorInputView(staging, _videoEnumerator, inputDescription);

        return new PoolEntry(staging, rgba, stagingView);
    }

    private WrappedTexture CreateTexture(Format format, int width, int height, ResourceStates state)
        => CreateTexture(format, width, height, state, Vortice.Direct3D12.ResourceFlags.None);

    // [Command] Same pair with the resource flags spelled out: the capture pool samples its planes (no flag), an
    // encoder destination is drawn into (ALLOW_RENDER_TARGET), and 11on12 derives the 11 bind flags from them.
    // acquireState is the D3D12 state 11on12 transitions to while the wrapped view is in use; null means "same as
    // the resting state", which is right for a copy destination and wrong for a copy source.
    private WrappedTexture CreateTexture(Format format, int width, int height, ResourceStates state,
        Vortice.Direct3D12.ResourceFlags flags, ResourceStates? acquireState = null)
    {
        // Tight sampled planes only: default heap, unknown layout, PixelShaderResource boundary state.
        ResourceDescription description = new(
            ResourceDimension.Texture2D,
            0,
            (ulong)width,
            (uint)height,
            1,
            1,
            format,
            1,
            0,
            TextureLayout.Unknown,
            flags);

        // Verified overload (Vortice 3.8.3): 5-arg HeapType form returns the resource directly.
        ID3D12Resource resource12 = _device12.CreateCommittedResource(
            HeapType.Default,
            HeapFlags.None,
            description,
            state,
            null);

        // Generic form returns T directly; inference from args is impossible, so the type is explicit.
        ID3D11Resource resource11 = _device11On12.CreateWrappedResource<ID3D11Resource>(
            resource12, default, acquireState ?? state, state);
        return new WrappedTexture(resource12, resource11.QueryInterface<ID3D11Texture2D>());
    }

    private void CopyPlane(ID3D11Texture2D source, int sourceSubresource, int sourceWidth, int sourceHeight,
        ID3D11Texture2D destination, int destinationSubresource, int targetWidth, int targetHeight)
    {
        PlaneBox box = StrideMath.IntersectBox(sourceWidth, sourceHeight, targetWidth, targetHeight);
        if (box.IsEmpty)
            return;

        _context11.CopySubresourceRegion(
            destination,
            (uint)destinationSubresource,
            0,
            0,
            0,
            source,
            (uint)sourceSubresource,
            new Box(box.Left, box.Top, 0, box.Right, box.Bottom, 1));
    }

    /// <summary>
    /// [Command] TEMPORARY (OPENVJ_PROBE_ROUTING): reads the three conversion stages back on the first and the
    /// 61st converted frame, so a black frame is attributed to the upload, the blt or the 11on12 copy instead
    /// of guessed. A staging copy plus Map is a CPU readback: probe only, never on the shipped frame path.
    /// </summary>
    private void ProbeConversion(int entry)
    {
        _conversionsSeen++;
        if (!_probeRouting || (_conversionsSeen != 1 && _conversionsSeen != 61))
            return;

        PoolEntry target = EntryAt(entry);
        EnsureProbeStaging();
        Console.WriteLine($"[gpu] probe frame={_conversionsSeen - 1} {_width}x{_height}");

        // Stage 1: did the CPU upload land in the NV12 staging luma plane?
        CopyPlane(target.Staging, StrideMath.LumaSubresource, _width, _height, _probeLumaStaging!, 0, _width, _height);
        ReadMean("nv12-luma", _probeLumaStaging!, 0, _width, _height, 1, _probeRoutingDump);

        // Stage 2: did VideoProcessorBlt write its output target?
        CopyPlane(_bltTarget, 0, _width, _height, _probeRgbaStaging!, 0, _width, _height);
        ReadMean("blt-target", _probeRgbaStaging!, 0, _width, _height, 4, false);

        // Stage 3: did the 11on12 copy land in the plane Skia samples?
        CopyPlane(target.Rgba.View11, 0, _width, _height, _probeRgbaStaging!, 0, _width, _height);
        ReadMean("wrapped-rgba", _probeRgbaStaging!, 0, _width, _height, 4, false);
    }

    // Staging mirrors of the three stages, created on the first probe only.
    private void EnsureProbeStaging()
    {
        _probeLumaStaging ??= _device11.CreateTexture2D(new Texture2DDescription(
            Format.NV12, (uint)_stagingWidth, (uint)_stagingHeight, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        _probeRgbaStaging ??= _device11.CreateTexture2D(new Texture2DDescription(
            Format.R8G8B8A8_UNorm, (uint)_width, (uint)_height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
    }

    // Maps a staging subresource, averages a ProbeSamples grid and always unmaps, so the probe never leaves a
    // surface mapped behind it. `hr` stays on the line: Map is the one call here that can refuse.
    private void ReadMean(string stage, ID3D11Texture2D staging, uint subresource, int width, int height,
        int bytesPerTexel, bool dumpRow)
    {
        // Vortice.DXGI.MapFlags shares the name, so the D3D11 enum is spelled out here.
        Result mappedHr = _context11.Map(staging, subresource, MapMode.Read, Vortice.Direct3D11.MapFlags.None,
            out MappedSubresource mapped);
        if (mappedHr.Failure)
        {
            Console.WriteLine($"[gpu] {stage} {width}x{height} map-failed hr=0x{mappedHr.Code:X8}");
            return;
        }

        long r = 0, g = 0, b = 0, a = 0;
        for (int row = 0; row < ProbeSamples; row++)
        {
            nint rowStart = IntPtr.Add(mapped.DataPointer, (int)((long)(row * height / ProbeSamples) * mapped.RowPitch));
            for (int col = 0; col < ProbeSamples; col++)
            {
                nint texel = IntPtr.Add(rowStart, col * width / ProbeSamples * bytesPerTexel);
                byte first = Marshal.ReadByte(texel);
                if (bytesPerTexel == 1)
                {
                    // Single plane: the luma value is mirrored into RGB so a non-zero mean is unambiguous.
                    r += first;
                    g += first;
                    b += first;
                    a += 255;
                    continue;
                }

                r += first;
                g += Marshal.ReadByte(texel, 1);
                b += Marshal.ReadByte(texel, 2);
                a += Marshal.ReadByte(texel, 3);
            }
        }

        string row0 = dumpRow && bytesPerTexel == 1 ? $" row0={DumpRow(mapped, width)}" : string.Empty;
        _context11.Unmap(staging, subresource);

        int pixels = ProbeSamples * ProbeSamples;
        Console.WriteLine($"[gpu] {stage} {width}x{height} mean=({r / pixels},{g / pixels},{b / pixels},{a / pixels}) hr=0x{mappedHr.Code:X8}{row0}");
    }

    // First bytes of the top-left row: a wrong row pitch or a shifted ramp shows up here immediately.
    private static string DumpRow(in MappedSubresource mapped, int width)
    {
        const int DumpBytes = 8;
        string[] hex = new string[Math.Min(DumpBytes, width)];
        for (int i = 0; i < hex.Length; i++)
            hex[i] = Marshal.ReadByte(mapped.DataPointer, i).ToString("x2");

        return string.Join(' ', hex);
    }

    private void Unwrap(PoolEntry entry)
    {
        foreach (ID3D11Resource wrapped in entry.WrappedResources)
        {
            // Best-effort: the GPU may still reference the resource if the idle wait timed out, and the
            // 11on12 device teardown releases the wrap registration regardless. Refcounts stay balanced
            // without the unwrap, while a teardown crash would strand the whole session shutdown.
            try
            {
                using ID3D12Resource resource12 = _device11On12V2.UnwrapUnderlyingResource<ID3D12Resource>(wrapped, _queue12);
            }
            catch (Exception exception) when (exception is SharpGen.Runtime.SharpGenException or InvalidOperationException or COMException)
            {
                Trace.WriteLine($"[capture] unwrap skipped: {exception.Message}");
            }
        }
    }

    private static void EnableMultithreadProtection(nint context11)
    {
        Guid multithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
        if (Marshal.QueryInterface(context11, in multithreadId, out nint ptr) != 0 || ptr == 0)
            return;

        var multithread = (Windows.Win32.Graphics.Direct3D10.ID3D10Multithread)Marshal.GetObjectForIUnknown(ptr);
        Marshal.Release(ptr);
        try
        {
            multithread.SetMultithreadProtected(true);
        }
        finally
        {
            Marshal.ReleaseComObject(multithread);
        }
    }

    private ulong SignalFence()
    {
        ulong value = Interlocked.Increment(ref _fenceValue);
        _queue12.Signal(_fence, value);
        return value;
    }

    // [Query] true when the fence signalled in time. A missed deadline on the frame path is fatal (the device
    // is wedged); teardown ignores the result as best-effort cleanup, exactly like the STEP 2 swapchain.
    private bool WaitForFenceValue(ulong fenceValue, uint timeoutMilliseconds)
    {
        if (fenceValue == 0)
            return true;

        lock (_fenceLock)
        {
            _fence.SetEventOnCompletion(fenceValue, _fenceEvent);
            return WaitForSingleObject(_fenceEvent, timeoutMilliseconds) == 0; // WAIT_OBJECT_0
        }
    }

    private PoolEntry EntryAt(int entry)
        => (uint)entry < (uint)_entries.Length
            ? _entries[entry]
            : throw new ArgumentOutOfRangeException(nameof(entry), entry, "Unknown capture pool entry.");

    private PoolEntry AcquiredEntry(int entry)
    {
        PoolEntry target = EntryAt(entry);
        if (!target.Acquired)
            throw new InvalidOperationException($"Capture entry {entry} must be acquired with BeginD3D11 before the 11 context touches it.");

        return target;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateEvent(nint attributes, bool manualReset, bool initialState, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    /// <summary>One pool slot: a tight D3D12 side plus the D3D11 view 11on12 wrapped around the same memory.</summary>
    private readonly struct WrappedTexture : IDisposable
    {
        public WrappedTexture(ID3D12Resource resource12, ID3D11Texture2D view11)
        {
            Resource12 = resource12;
            View11 = view11;
        }

        public ID3D12Resource Resource12 { get; }

        public ID3D11Texture2D View11 { get; }

        public void Dispose()
        {
            View11.Dispose();
            Resource12.Dispose();
        }
    }

    private sealed class PoolEntry : IDisposable
    {
        public PoolEntry(ID3D11Texture2D staging, WrappedTexture rgba,
            ID3D11VideoProcessorInputView stagingView)
        {
            Staging = staging;
            Rgba = rgba;
            StagingView = stagingView;
            WrappedResources = [rgba.View11];
        }

        /// <summary>D3D11-only NV12 staging: conversion source, never wrapped or sampled.</summary>
        public ID3D11Texture2D Staging { get; }

        /// <summary>Tight converted plane Skia samples; the only wrapped texture in the entry.</summary>
        public WrappedTexture Rgba { get; }

        public ID3D11VideoProcessorInputView StagingView { get; }

        /// <summary>Acquire/release set for the 11on12 alternation; allocated once per entry.</summary>
        public ID3D11Resource[] WrappedResources { get; }

        /// <summary>Fence value of the last 11 batch that wrote this entry, or 0 when never written.</summary>
        public ulong FenceValue { get; set; }

        /// <summary>True between BeginD3D11 and EndD3D11: the 11 context owns the wrapped resources.</summary>
        public bool Acquired { get; set; }

        public void Dispose()
        {
            Staging.Dispose();
            Rgba.Dispose();
            StagingView.Dispose();
        }
    }
}
