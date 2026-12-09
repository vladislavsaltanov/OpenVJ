using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace OpenVJ.Platform.Win.Rendering;

/*
 * Verified API surface (SkiaSharp 4.157.0 + SkiaSharp.Direct3D.Vortice 4.157.0, net10.0; reflection probe
 * 2026-11-18, step-2 pre-flight). Contract types in OpenVJ.Plugin.Contract MUST NOT change; adapt private
 * call-sites only. Copied verbatim from .pi/specs/step2-render-backend.md §0:
 *
 * - `static SKRuntimeEffect SKRuntimeEffect.CreateShader(string sksl, out string errors)` (NOT `Create`; also `CreateColorFilter`/`CreateBlender`; `BuildShader(sksl)` returns `SKRuntimeShaderBuilder`).
 * - `SKShader SKRuntimeEffect.ToShader(SKRuntimeEffectUniforms uniforms)` (+ overloads adding `SKRuntimeEffectChildren children`, `SKMatrix localMatrix`).
 * - `SKRuntimeEffectUniforms`: `ctor(SKRuntimeEffect effect)`; `int Size`; `void Reset()`; `bool Contains(string)`; indexer `this[string name] = SKRuntimeEffectUniform` (`set_Item`/`Add`); `SKData ToData()` — BANNED per frame (trap mono/SkiaSharp#3859); `Dispose()`.
 * - `SKRuntimeEffectUniform` (struct): implicit conversions from `float`, `ReadOnlySpan<float>`, `SKPoint`, `int`, `SKColor`, `SKMatrix`, ...; `void WriteTo(Span<byte> data)`; `int Size`. => Cache ONE `SKRuntimeEffectUniforms` per shader; write fields via indexer with struct values (blob-backed spans, zero byte[] alloc); ONE `ToShader(uniforms)` per frame.
 * - `GRD3DBackendContext`: parameterless ctor; `IntPtr Adapter`, `IntPtr Device`, `IntPtr Queue` settable props (feed Vortice COM object pointers).
 * - `static GRContext GRContext.CreateDirect3D(GRD3DBackendContext backendContext)` (+ overload with `GRContextOptions`).
 * - `GRBackendRenderTarget ctor(int width, int height, GRD3DTextureResourceInfo d3dTextureInfo)`; `GRD3DTextureResourceInfo`: parameterless ctor; `IntPtr Resource` (ID3D12Resource*), `uint ResourceState/Format/SampleCount/LevelCount/SampleQualityPattern` — wrap the swapchain backbuffer (Format=Rgba8Unorm).
 * - `static SKSurface SKSurface.Create(GRContext, GRBackendRenderTarget, GRSurfaceOrigin origin, SKColorType colorType)`.
 *
 * Addendum from the same probe, used by this file: `SKSurface.Create(GRContext context, bool budgeted,
 * SKImageInfo info)` is the only offscreen-surface factory (no 2-arg overload exists); DXGI swapchain
 * format R8G8B8A8_UNORM therefore pairs with SKColorType.Rgba8888, not Bgra8888.
 */

/// <summary>
/// Flip-model DXGI swapchain over a child HWND plus the D3D12 device/queue pair Skia renders with.
/// Owns the per-buffer frame fence that stops the CPU from reusing a back buffer the GPU still reads.
/// </summary>
public sealed class D3D12Swapchain : IDisposable, IRenderHost
{
    /// <summary>DXGI_FORMAT_R8G8B8A8_UNORM: matches TexturePixelFormat.Rgba8 and SKColorType.Rgba8888.</summary>
    public const uint BackBufferFormat = (uint)Format.R8G8B8A8_UNorm;

    internal const int BufferCount = 3;
    private const uint IdleTimeoutMilliseconds = 2000;
    private const int DxgiStatusOccluded = 0x087A0001; // DXGI_STATUS_OCCLUDED (not projected in Vortice.DXGI.ResultCode)

    private readonly IDXGIAdapter1? _adapter;
    private readonly ID3D12Device _device;
    private readonly ID3D12CommandQueue _queue;
    private readonly bool _ownsGpu;
    private readonly uint _syncInterval;
    private readonly bool _allowTearing;
    private SwapChainFlags _swapChainFlags = SwapChainFlags.None;
    private IDXGISwapChain3 _swapChain = null!;
    private ID3D12Fence _fence = null!;
    private readonly ID3D12Resource?[] _backBuffers = new ID3D12Resource?[BufferCount];
    private readonly ulong[] _bufferFenceValues = new ulong[BufferCount];
    private nint _fenceEvent;

    private ulong _fenceValue;
    private int _currentBufferIndex;
    private int _width;
    private int _height;
    private volatile bool _occluded;
    private bool _disposed;

    /// <summary>[Query] True when this DXGI factory reports PRESENT_ALLOW_TEARING feature support.</summary>
    internal static bool SupportsAllowTearing()
    {
        using IDXGIFactory2 factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(debug: false)
            ?? throw new InvalidOperationException("CreateDXGIFactory2 returned null.");
        using IDXGIFactory5 factory5 = factory.QueryInterface<IDXGIFactory5>();
        return factory5.CheckFeatureSupport<uint>(Vortice.DXGI.Feature.PresentAllowTearing, 0);
    }

    /// <summary>True when this swapchain presents with ALLOW_TEARING (no vsync; the pacer owns the rate).</summary>
    public bool TearingEnabled => _allowTearing;

    /// <param name="preferredAdapterIndex">Raw DXGI enumeration index of the chosen render adapter, or -1 for Auto (first hardware adapter).</param>
    /// <param name="allowTearing">Request vsync-free presenting (only when the platform reports support; otherwise ignored).</param>
    public D3D12Swapchain(nint hwnd, int width, int height, int preferredAdapterIndex = -1, bool allowTearing = false)
    {
        ValidateArguments(hwnd, width, height);

        _width = width;
        _height = height;
        _ownsGpu = true;
        _syncInterval = 1;
        _allowTearing = allowTearing && SupportsAllowTearing();
        Console.WriteLine($"[present] tearing requested={allowTearing} enabled={_allowTearing}");
        if (_allowTearing)
            _swapChainFlags = SwapChainFlags.AllowTearing;

        using IDXGIFactory2 factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(debug: false)
            ?? throw new InvalidOperationException("CreateDXGIFactory2 returned null.");

        // Ganesh requires the adapter alongside device + queue (GrD3DBackendContext.h: fAdapter
        // is a gr_cp<IDXGIAdapter1>); without it GRContext.CreateDirect3D returns null.
        IDXGIAdapter1? adapter = null;
        IDXGIAdapter1? firstHardware = null;
        for (uint i = 0; ; i++)
        {
            var enumResult = factory.EnumAdapters1(i, out IDXGIAdapter1 candidate);
            if (enumResult.Failure)
                break;

            if ((candidate.Description1.Flags & AdapterFlags.Software) != 0)
            {
                candidate.Dispose();
                continue;
            }

            firstHardware ??= candidate;
            if ((int)i == preferredAdapterIndex)
            {
                adapter = candidate;
                break;
            }

            if (!ReferenceEquals(candidate, firstHardware))
                candidate.Dispose();
        }

        if (adapter is null)
        {
            adapter = firstHardware
                ?? throw new InvalidOperationException("No hardware DXGI adapter is present.");
        }
        else if (firstHardware is not null && !ReferenceEquals(firstHardware, adapter))
        {
            firstHardware.Dispose();
        }

        _adapter = adapter;
        ID3D12Device? device = D3D12.D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0);
        if (device is null)
            throw new InvalidOperationException("D3D12CreateDevice returned null: the selected adapter is not D3D12-capable.");
        _device = device;

        _queue = _device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct, 0, CommandQueueFlags.None, 0));
        Initialize(hwnd, width, height);
    }

    /// <summary>
    /// Second swapchain on a device/queue this instance does not own (the preview's): it creates its own fence,
    /// factory and swapchain, and hands the borrowed COM wrappers back untouched on <see cref="Dispose"/>.
    /// <paramref name="syncInterval"/> 0 presents a monitor output without vblank pacing.
    /// </summary>
    internal D3D12Swapchain(nint hwnd, int width, int height, ID3D12Device device, ID3D12CommandQueue queue,
        uint syncInterval)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(queue);
        ValidateArguments(hwnd, width, height);

        _width = width;
        _height = height;
        _adapter = null;
        _device = device;
        _queue = queue;
        _ownsGpu = false;
        _syncInterval = syncInterval;
        Initialize(hwnd, width, height);
    }

    public int Width => _width;

    public int Height => _height;

    /// <summary>Native ID3D12Device* handed to Skia's GRD3DBackendContext.</summary>
    public nint DevicePointer => _device.NativePointer;

    /// <summary>Native ID3D12CommandQueue* handed to Skia's GRD3DBackendContext.</summary>
    public nint QueuePointer => _queue.NativePointer;

    /// <summary>The device this swapchain renders on; borrowed when this instance does not own the GPU.</summary>
    internal ID3D12Device DeviceObject => _device;

    /// <summary>The command queue this swapchain presents through; borrowed when this instance does not own the GPU.</summary>
    internal ID3D12CommandQueue QueueObject => _queue;

    /// <summary>Native IDXGIAdapter1* handed to Skia's GRD3DBackendContext (required: GrD3DBackendContext.fAdapter).</summary>
    public nint AdapterPointer => _adapter?.NativePointer ?? 0;

    /// <summary>Zero-based index of the back buffer the latest AcquireBackBuffer handed out.</summary>
    public int CurrentIndex => _currentBufferIndex;

    private long _acquireWaitTicks;
    private int _acquireCount;
    private long _presentTicks;
    private int _presentCount;

    /// <summary>[Query] Mean fence-wait duration inside AcquireBackBuffer (BeginFrame blocking attribution).</summary>
    public double AcquireWaitAvgMs => _acquireCount == 0 ? 0 : _acquireWaitTicks / (double)Stopwatch.Frequency * 1000.0 / _acquireCount;

    /// <summary>[Query] Mean duration of the DXGI Present call itself.</summary>
    public double PresentAvgMs => _presentCount == 0 ? 0 : _presentTicks / (double)Stopwatch.Frequency * 1000.0 / _presentCount;

    /// <summary>
    /// Waits until the GPU finished the last frame that used the current back buffer, then returns
    /// that buffer's native ID3D12Resource*. Never hands out a buffer that present still owns.
    /// </summary>
    public nint AcquireBackBuffer()
    {
        ThrowIfDisposed();

        int index = (int)_swapChain.CurrentBackBufferIndex;
        long waitStarted = Stopwatch.GetTimestamp();
        bool signaled = WaitForFenceValue(_bufferFenceValues[index], IdleTimeoutMilliseconds);
        _acquireWaitTicks += Stopwatch.GetTimestamp() - waitStarted;
        _acquireCount++;
        if (!signaled)
            throw new InvalidOperationException("GPU fence wait timed out on the frame path; the D3D12 device is wedged.");
        _currentBufferIndex = index;
        return _backBuffers[index]!.NativePointer;
    }

    /// <summary>[Query] True after DXGI reported DXGI_STATUS_OCCLUDED on Present; cleared once PresentFlags.Test succeeds.</summary>
    public bool IsOccluded => _occluded;

    /// <summary>[Query] Probes DXGI visibility without presenting; returns true while the swapchain stays occluded.</summary>
    public bool CheckOccluded()
    {
        if (_disposed)
            return false;

        Result probe = _swapChain.Present(0, PresentFlags.Test);
        bool stillOccluded = probe.Code == DxgiStatusOccluded;
        _occluded = stillOccluded;
        return stillOccluded;
    }

    /// <summary>[Command] Queues the frame fence, then flips with the configured sync interval (1 preview, 0 monitor); tracks DXGI occlusion.</summary>
    public void Present()
    {
        ThrowIfDisposed();

        _fenceValue++;
        _queue.Signal(_fence, _fenceValue);
        _bufferFenceValues[_currentBufferIndex] = _fenceValue;
        long presentStarted = Stopwatch.GetTimestamp();
        Result result = _allowTearing
            ? _swapChain.Present(0, PresentFlags.AllowTearing)
            : _swapChain.Present(_syncInterval, PresentFlags.None);
        _presentTicks += Stopwatch.GetTimestamp() - presentStarted;
        _presentCount++;
        if (result.Code == DxgiStatusOccluded)
        {
            _occluded = true;
            return;
        }

        _occluded = false;
        if (result == Vortice.DXGI.ResultCode.DeviceRemoved || result == Vortice.DXGI.ResultCode.DeviceReset)
            throw new InvalidOperationException($"DXGI device lost during Present (0x{result.Code:X8}).");
    }

    /// <summary>Blocks for the GPU, drops the cached back buffers, resizes and re-caches them.</summary>
    public void Resize(int width, int height)
    {
        ThrowIfDisposed();
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Swapchain dimensions must be positive.");
        if (width == _width && height == _height)
            return;

        WaitForGpuIdle();
        ReleaseBackBuffers();
        // CheckError fails loudly rather than leaving 1x1 back buffers stretched across the viewport.
        _swapChain.ResizeBuffers(BufferCount, (uint)width, (uint)height, Format.R8G8B8A8_UNorm, _swapChainFlags)
            .CheckError();
        CacheBackBuffers();
        Array.Clear(_bufferFenceValues);
        _width = width;
        _height = height;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        WaitForGpuIdle();
        ReleaseBackBuffers();
        _swapChain.Dispose();
        _fence.Dispose();
        if (_ownsGpu)
        {
            // Borrowed device/queue belong to the preview's swapchain: releasing them here would kill its reference.
            _queue.Dispose();
            _device.Dispose();
            _adapter?.Dispose();
        }

        CloseHandle(_fenceEvent);
    }

    // Shared setup for both constructors: frame fence, flip-model swapchain and cached back buffers.
    private void Initialize(nint hwnd, int width, int height)
    {
        using IDXGIFactory2 factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(debug: false)
            ?? throw new InvalidOperationException("CreateDXGIFactory2 returned null.");

        _fence = _device.CreateFence(0, FenceFlags.None);

        _fenceEvent = CreateEvent(0, manualReset: false, initialState: false, name: 0);
        if (_fenceEvent == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateEvent failed for the frame fence.");

        // FlipDiscard + 3 buffers. AllowTearing only when explicitly requested and supported (see ctor):
        // without it Present uses the caller's sync interval, so the Win10 path stays valid.
        SwapChainDescription1 description = new((uint)width, (uint)height, Format.R8G8B8A8_UNorm, stereo: false,
            Usage.RenderTargetOutput, BufferCount, Scaling.Stretch, SwapEffect.FlipDiscard, AlphaMode.Unspecified,
            _swapChainFlags);

        using IDXGISwapChain1 swapChain = factory.CreateSwapChainForHwnd(_queue, hwnd, description, null, null);
        // Disable DXGI Alt+Enter / window-state subclassing so secondary monitor popups and child HWNDs stay untouched.
        factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
        _swapChain = swapChain.QueryInterface<IDXGISwapChain3>();
        CacheBackBuffers();
    }

    private static void ValidateArguments(nint hwnd, int width, int height)
    {
        if (hwnd == 0)
            throw new ArgumentException("A parent window handle is required.", nameof(hwnd));
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Swapchain dimensions must be positive.");
    }

    private void CacheBackBuffers()
    {
        for (int i = 0; i < BufferCount; i++)
            _backBuffers[i] = _swapChain.GetBuffer<ID3D12Resource>((uint)i);
    }

    private void ReleaseBackBuffers()
    {
        for (int i = 0; i < BufferCount; i++)
        {
            _backBuffers[i]?.Dispose();
            _backBuffers[i] = null;
        }
    }

    // ResizeBuffers requires every back-buffer reference to be gone, so the GPU must be idle first.
    // The timeout bounds the wait when the device is already lost; the process is shutting down anyway.
    private void WaitForGpuIdle()
    {
        _fenceValue++;
        _queue.Signal(_fence, _fenceValue);
        WaitForFenceValue(_fenceValue, IdleTimeoutMilliseconds);
    }

    // [Query] true when the fence signaled in time. A missed deadline on the frame path is fatal;
    // teardown (WaitForGpuIdle) ignores the result as best-effort cleanup.
    private bool WaitForFenceValue(ulong fenceValue, uint timeoutMilliseconds)
    {
        if (fenceValue == 0)
            return true;

        _fence.SetEventOnCompletion(fenceValue, _fenceEvent);
        return WaitForSingleObject(_fenceEvent, timeoutMilliseconds) == 0; // WAIT_OBJECT_0
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateEvent(nint attributes, bool manualReset, bool initialState, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}
