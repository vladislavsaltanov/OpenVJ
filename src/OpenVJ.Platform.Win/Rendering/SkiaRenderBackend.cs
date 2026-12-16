using System.Runtime.InteropServices;
using OpenVJ.Control.Banks;
using OpenVJ.Core.Inference;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using SkiaSharp;

namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Skia render backend over the D3D12 device/queue owned by <see cref="D3D12Swapchain"/>.
/// Public surface is the plugin contract only: textures are opaque slot indices, nothing Skia-typed
/// crosses it. Every frame wraps the current back buffer once, then drops the wrapper in EndFrame.
/// </summary>
public sealed class SkiaRenderBackend : IEngineRenderBackend
{
    /// <summary>D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE: the state the 12-side hands a sampled plane back in.</summary>
    private const uint PlaneResourceState = 0x80;

    /// <summary>DXGI_FORMAT_R8G8B8A8_UNORM: the only external format (spec §5 F1 output).</summary>
    private const uint DxgiRgba8Unorm = 28;
    private const uint DxgiBgra8Unorm = 87;

    /// <summary>Child slot every pass shader declares for its source texture (spec §3, PassEffects contract).</summary>
    private const string PassSourceChild = "srcTex";

    private static readonly string[] MultiSourceChildren = ["srcTex0", "srcTex1", "srcTex2", "srcTex3"];

    /// <summary>History child slot a feedback pass reads its previous frame through (spec §7.4).</summary>

    /// <summary>Mask child slot a cutout/replace pass reads the mask bus through (spec §7.4, §8).</summary>
    private const string MaskChild = "maskTex";

    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear);

    private readonly D3D12Swapchain _swapchain;
    private readonly GRContext _gr;
    private readonly Dictionary<int, TextureSlot> _slots = new();
    private readonly Dictionary<long, CompiledSkShader> _shaders = new();
    private readonly Dictionary<CompiledSkShader, bool> _declaresMaskChild = new();
    private readonly Dictionary<TempKey, List<GpuTextureRef>> _tempPools = new();
    private readonly List<RentedTemp> _frameRented = new();
    private GpuTextureRef _maskTexture;

    // Deck-scoped history (spec §6.2.4, §12.3): each A/B deck owns its ring, so a crossfade never feeds deck A's
    // feedback from deck B's picture, and a sleeping deck can free its ~60 MB. Textures are created on the first
    // commit after a size change, never before, so a session that reads no history holds none.
    private readonly DeckHistory _historyA = new();
    private readonly DeckHistory _historyB = new();

    /// <summary>Frame the shell published as history 0 for this frame (the raw input, pre-scene).</summary>
    private GpuTextureRef _currentInput;

    /// <summary>1x1 transparent slot bound as <c>srcTex</c> when a port has no producer.</summary>
    private GpuTextureRef _emptyTexture;
    private GpuTextureRef _fallbackBlack;
    private GpuTextureRef _fallbackWhite;
    private GpuTextureRef _fallbackGray05;

    // Mask bus seam: the sampler lives on the mask slot's image cache, rebuilt only by UploadMask (<= 8 Hz) and
    // re-bound by every cutout call; plus the offscreen surface and readback scratch CaptureRgb256 needs.
    private SKSurface? _captureSurface;
    private int _captureSize;
    private byte[] _captureRgba = Array.Empty<byte>();
    private GCHandle _capturePin;

    // Node mini-previews: a second, independent readback cache (its own surface and pinned scratch) so the square
    // mask capture keeps its geometry and nothing is shared between the two paths.
    private SKSurface? _previewSurface;
    private int _previewWidth;
    private int _previewHeight;
    private byte[] _previewRgba = Array.Empty<byte>();
    private GCHandle _previewPin;

    // Sampled capture planes live outside the slot table: Skia references the D3D12 resource but never owns it
    // (no releaseProc), so a wrap is cached per (resource, size, format) and dropped when the session ends.
    private readonly Dictionary<ExternalKey, ExternalTexture> _externalTextures = new();
    private readonly Dictionary<int, ExternalTexture> _externalBySlot = new();

    private int _nextSlot = 1;
    // Per-buffer-index wraps reused across frames: the ID3D12Resource is stable until ResizeBuffers,
    // so recreating them every frame was the dominant per-frame allocation (DoD < 2 KB, spec §17.1).
    private readonly GRBackendRenderTarget?[] _bufferTargets = new GRBackendRenderTarget?[D3D12Swapchain.BufferCount];
    private readonly SKSurface?[] _bufferSurfaces = new SKSurface?[D3D12Swapchain.BufferCount];
    private GRBackendRenderTarget? _backBufferTarget;
    private SKSurface? _backBufferSurface;

    /// <summary>Native ID3D12Resource* of the back buffer the current frame draws into; set in BeginFrame, dropped in EndFrame.</summary>
    private nint _backBufferResource;
    private readonly SKPaint _shaderPaint = new() { IsAntialias = false };
    private readonly SKPaint _blitPaint = new();
    private readonly SKPaint _maskPaint = new() { IsAntialias = false };
    private RenderFrameContext? _frameContext;
    private bool _disposed;

    public SkiaRenderBackend(D3D12Swapchain swapchain)
    {
        _swapchain = swapchain ?? throw new ArgumentNullException(nameof(swapchain));

        // Ganesh requires all three native pointers (GrD3DBackendContext.h: fAdapter/fDevice/fQueue);
        // without the adapter CreateDirect3D returns null.
        using GRD3DBackendContext backendContext = new()
        {
            Adapter = _swapchain.AdapterPointer,
            Device = _swapchain.DevicePointer,
            Queue = _swapchain.QueuePointer,
        };

        _gr = GRContext.CreateDirect3D(backendContext)
            ?? throw new InvalidOperationException("GRContext.CreateDirect3D returned null: the D3D12 device could not back a Skia context.");

        _maskTexture = CreateSlot(1, 1, TexturePixelFormat.Rgba8, shared: true, temp: false);
        ClearSlot(_slots[_maskTexture.SlotId], SKColors.White);

        // Neutral samplers for unbound input ports (1x1 shared slots: Transparent, Black, White, Gray05).
        _emptyTexture = CreateSlot(1, 1, TexturePixelFormat.Rgba8, shared: true, temp: false);
        ClearSlot(_slots[_emptyTexture.SlotId], SKColors.Transparent);

        _fallbackBlack = CreateSlot(1, 1, TexturePixelFormat.Rgba8, shared: true, temp: false);
        ClearSlot(_slots[_fallbackBlack.SlotId], SKColors.Black);

        _fallbackWhite = CreateSlot(1, 1, TexturePixelFormat.Rgba8, shared: true, temp: false);
        ClearSlot(_slots[_fallbackWhite.SlotId], SKColors.White);

        _fallbackGray05 = CreateSlot(1, 1, TexturePixelFormat.Rgba8, shared: true, temp: false);
        ClearSlot(_slots[_fallbackGray05.SlotId], new SKColor(128, 128, 128, 255));
    }

    /// <summary>
    /// Shared R8 slot for the mask bus: white 1x1 until the first upload, then exactly the uploaded mask size.
    /// Inactive mask == full white == "keep every pixel", so the cutout is a no-op without a mask source.
    /// </summary>
    public GpuTextureRef MaskTexture => _maskTexture;

    public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
    {
        ThrowIfDisposed();
        ValidateSize(width, height);
        return CreateSlot(width, height, format, shared: false, temp: false);
    }

    /// <summary>
    /// Disposes a persistent texture and returns its slot to the free list. Unknown, already released,
    /// shared and pooled temp refs are silent no-ops: a double release must never throw.
    /// </summary>
    public void ReleaseTexture(GpuTextureRef texture)
    {
        if (_disposed || texture.SlotId <= 0)
            return;
        if (!_slots.TryGetValue(texture.SlotId, out TextureSlot? slot))
            return;
        if (slot.Shared || slot.IsTemp)
            return;

        _slots.Remove(texture.SlotId);
        slot.Dispose();
        if (_drawableTargets.Remove(texture.SlotId, out GRBackendRenderTarget? target))
            target.Dispose(); // the Skia views die with the slot; the D3D12 resource belongs to the caller
    }

    /// <summary>Backend render targets of the slots Skia draws into for a consumer outside Skia (the recorder).</summary>
    private readonly Dictionary<int, GRBackendRenderTarget> _drawableTargets = new();

    /// <summary>
    /// [Command] Wraps a D3D12 resource we own as a backend slot Skia can DRAW into (the recorder's surface). The caller
    /// keeps ownership of the resource: releasing the slot drops the Skia views only. Same wrap the swapchain back
    /// buffer uses — that is the supported mechanism; wrapping a flip-model buffer through 11on12 removes the device.
    /// </summary>
    public GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height,
        TexturePixelFormat format = TexturePixelFormat.Rgba8)
    {
        ThrowIfDisposed();
        if (resource12 == 0)
            throw new ArgumentException("A drawable target needs a live ID3D12Resource pointer.", nameof(resource12));
        ValidateSize(width, height);

        // The encoder surface is Bgra8 because Media Foundation's RGB32 input type is B8G8R8A8: a D3D-aware MFT
        // rejects a surface whose DXGI format differs from its input type (measured: E_INVALIDARG per sample).
        (uint dxgiFormat, SKColorType colorType) = format switch
        {
            TexturePixelFormat.Bgra8 => (DxgiBgra8Unorm, SKColorType.Bgra8888),
            TexturePixelFormat.Rgba8 => (DxgiRgba8Unorm, SKColorType.Rgba8888),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "A drawable target is 32-bit RGBA or BGRA."),
        };

        using GRD3DTextureResourceInfo info = new()
        {
            Resource = resource12,
            // 0 == D3D12_RESOURCE_STATE_PRESENT == COMMON: Ganesh transitions per submit and back, exactly as it
            // does for the back buffer, so the encoder surface needs no state management from the caller.
            ResourceState = 0,
            Format = dxgiFormat,
            SampleCount = 1,
            LevelCount = 1,
        };

        GRBackendRenderTarget target = new(width, height, info);
        SKSurface surface = SKSurface.Create(_gr, target, GRSurfaceOrigin.TopLeft, colorType)
            ?? throw new InvalidOperationException(
                $"Skia rejected the {width}x{height} encoder surface: the handle must be a live ID3D12Resource* on this device.");

        int slotId = _nextSlot++;
        _slots.Add(slotId, new TextureSlot(surface, width, height, shared: false, temp: false));
        _drawableTargets.Add(slotId, target);
        return new GpuTextureRef(slotId, width, height, format);
    }

    /// <summary>[Command] Submits queued draw work; a consumer outside Skia (the encoder) needs it before it reads.</summary>
    public void Submit()
    {
        ThrowIfDisposed();
        _gr.Flush(submit: true);
    }

    /// <summary>[Command] Releases unlocked GPU cache entries in Ganesh so native driver allocations stay bounded.</summary>
    public void PurgeUnlockedResources()
    {
        if (_disposed)
            return;

        _gr.PurgeUnlockedResources(scratchResourcesOnly: false);
    }

    public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout)
    {
        ThrowIfDisposed();
        if (lang != ShaderLanguage.SkSl)
            throw new NotSupportedException($"Shader language {lang} is not supported by the Skia backend.");
        if (string.IsNullOrWhiteSpace(shaderSource))
            throw new ArgumentException("Shader source is empty.", nameof(shaderSource));

        long key = ComputeShaderKey(shaderSource, layout);
        if (_shaders.TryGetValue(key, out CompiledSkShader? cached))
            return cached;

        SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(shaderSource, out string errors);
        if (effect is null || !string.IsNullOrEmpty(errors))
        {
            effect?.Dispose();
            throw new ArgumentException($"SkSL compilation failed: {errors}", nameof(shaderSource));
        }

        CompiledSkShader compiled = new(effect, layout.ToArray());
        _shaders.Add(key, compiled);
        return compiled;
    }

    public IRenderContext BeginFrame()
    {
        ThrowIfDisposed();
        if (_frameContext is not null)
            throw new InvalidOperationException("BeginFrame was called before the matching EndFrame.");

        nint backBuffer = _swapchain.AcquireBackBuffer();
        int index = _swapchain.CurrentIndex;

        if (_bufferSurfaces[index] is null)
        {
            _bufferSurfaces[index] = CreateBackBufferSurface(backBuffer, _swapchain.Width, _swapchain.Height,
                out GRBackendRenderTarget target);
            _bufferTargets[index] = target;
        }

        _backBufferTarget = _bufferTargets[index];
        _backBufferSurface = _bufferSurfaces[index];
        _backBufferResource = backBuffer; // the pointer this frame's draw targets; Present's hook hands it out

        _frameContext = new RenderFrameContext(this);
        return _frameContext;
    }

    public void EndFrame(IRenderContext context)
    {
        if (_frameContext is null || !ReferenceEquals(context, _frameContext))
            throw new ArgumentException("The context was not produced by the current BeginFrame.", nameof(context));

        _frameContext = null;
        ReturnFrameTemps();
        // Wraps stay cached per buffer index; only resize/Dispose drops them.
        _backBufferSurface = null;
        _backBufferTarget = null;
        _backBufferResource = 0;
    }

    /// <summary>
    /// Drops the cached back-buffer wraps. MUST run before D3D12Swapchain.Resize: the wraps hold COM
    /// references to the current ID3D12Resources and ResizeBuffers fails while those are alive.
    /// Back buffers are not slots, so no cached slot image is dropped here.
    /// </summary>
    public void InvalidateBackBuffers()
    {
        foreach (SKSurface? surface in _bufferSurfaces)
            surface?.Dispose();
        foreach (GRBackendRenderTarget? target in _bufferTargets)
            target?.Dispose();
        Array.Clear(_bufferSurfaces);
        Array.Clear(_bufferTargets);
        _backBufferSurface = null;
        _backBufferTarget = null;
        _backBufferResource = 0;

        // Skia's D3D12 backend keeps command-list/cache refs to wrapped back buffers until a synchronous flush + purge.
        FlushAndPurge();
    }

    /// <summary>[Command] Called with the back-buffer resource right after the frame is drawn into it and before the
    /// DXGI present, so a consumer (the recorder) can copy the exact pixels the audience is about to see. The pointer
    /// belongs to the swapchain for the duration of the call only, so a consumer copies from it, never keeps it.</summary>
    public Action<nint>? BackBufferDrawn { get; set; }

    /// <summary>
    /// Copies the finished frame onto the back buffer, submits the queue and flips. Submit has to happen
    /// here (not in EndFrame): DXGI presents whatever the queue has already executed.
    /// STEP 2 honours Preview only; Record/Vcam arrive with the capture rig.
    /// </summary>
    public double SwapchainAcquireWaitAvgMs => _swapchain.AcquireWaitAvgMs;

    public double SwapchainPresentAvgMs => _swapchain.PresentAvgMs;

    public void Present(GpuTextureRef frame, OutputTargets targets)
    {
        ThrowIfDisposed();
        if (_backBufferSurface is null)
            throw new InvalidOperationException("Present was called outside BeginFrame/EndFrame.");
        if ((targets & OutputTargets.Preview) == 0)
        {
            // Non-preview targets still need the queued GPU work submitted or the queue stalls.
            _gr.Flush(submit: true, synchronous: false);
            return;
        }

        // DrawFrame no-ops on an invalid/unknown ref: the flip still presents whatever the back buffer holds.
        DrawFrame(frame, _backBufferSurface, _swapchain.Width, _swapchain.Height);

        _gr.Flush(submit: true, synchronous: false);

        // After the submit the draw is ordered on the device queue and Skia has transitioned the back buffer back
        // to PRESENT, so a consumer copy queued here reads the exact presented pixels and still precedes the flip.
        // Fires even when the frame ref was invalid: the flip presents whatever the back buffer holds, and the
        // recording has to match the audience. The hook runs on the render thread inside the frame: a throw costs
        // this frame's only queue advance.
        BackBufferDrawn?.Invoke(_backBufferResource);
        _swapchain.Present();
    }

    /// <summary>
    /// [Command] Wraps an RGBA8 ID3D12Resource* as a surface Skia can draw into, exactly like <see cref="BeginFrame"/>
    /// wraps the preview back buffer: same resource state, swapchain format and color type. The caller owns the
    /// returned surface and <paramref name="target"/> and disposes both before the swapchain resizes or dies.
    /// </summary>
    internal SKSurface CreateBackBufferSurface(nint resource, int width, int height,
        out GRBackendRenderTarget target)
    {
        ThrowIfDisposed();
        ValidateSize(width, height);

        using GRD3DTextureResourceInfo info = new()
        {
            Resource = resource,
            // 0 == D3D12_RESOURCE_STATE_PRESENT: Skia transitions to render-target per flush and back afterwards.
            ResourceState = 0,
            Format = D3D12Swapchain.BackBufferFormat,
            SampleCount = 1,
            LevelCount = 1,
        };

        GRBackendRenderTarget created = new(width, height, info);
        SKSurface? surface = SKSurface.Create(_gr, created, GRSurfaceOrigin.TopLeft, SKColorType.Rgba8888);
        if (surface is null)
        {
            created.Dispose();
            throw new InvalidOperationException("SKSurface.Create over the swapchain back buffer returned null: the D3D12 wrap failed.");
        }

        target = created;
        return surface;
    }

    /// <summary>
    /// [Command] Draws <paramref name="frame"/> into a presentation surface with the one scaling rule: a direct draw
    /// when the sizes match, otherwise <see cref="PresentFit"/> over a black clear. An invalid or unknown slot draws
    /// nothing (the surface keeps its pixels and is still presented), exactly like the preview.
    /// </summary>
    internal void DrawFrame(GpuTextureRef frame, SKSurface target, int width, int height)
    {
        ThrowIfDisposed();
        if (!frame.IsValid || !_slots.TryGetValue(frame.SlotId, out TextureSlot? slot))
            return;

        // Read, not write: the target is not a slot, so nothing cached is invalidated here.
        _blitPaint.BlendMode = SKBlendMode.SrcOver;
        SKCanvas canvas = target.Canvas;
        if (slot.Width == width && slot.Height == height)
        {
            slot.Surface.Draw(canvas, 0, 0, _blitPaint);
        }
        else
        {
            // Letterbox, never stretch: the picture keeps the program frame's aspect, exactly as the file records it.
            (float scale, float x, float y) = PresentFit(slot.Width, slot.Height, width, height);
            canvas.Clear(SKColors.Black);
            canvas.Save();
            canvas.Translate(x, y);
            canvas.Scale(scale, scale);
            slot.Surface.Draw(canvas, 0, 0, _blitPaint);
            canvas.Restore();
        }
    }

    /// <summary>
    /// [Command] Blocks until the GPU finished every queued draw, then purges unlocked cache entries. A monitor back
    /// buffer that is about to be resized or dropped needs this: the flush releases the Skia references to it. Only a
    /// synchronous flush happens here, so the preview's cached back-buffer wraps stay valid (unlike InvalidateBackBuffers).
    /// </summary>
    public void FlushSynchronous()
    {
        if (_disposed)
            return;

        FlushAndPurge();
    }

    private void FlushAndPurge()
    {
        _gr.Flush(submit: true, synchronous: true);
        _gr.PurgeResources();
    }

    /// <summary>Rents a pooled temp texture for this frame; EndFrame returns it to the pool.</summary>
    public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format)
    {
        ThrowIfDisposed();
        ValidateSize(width, height);

        TempKey key = new(width, height, format);
        if (_tempPools.TryGetValue(key, out List<GpuTextureRef>? pool) && pool.Count > 0)
        {
            GpuTextureRef reused = pool[^1];
            pool.RemoveAt(pool.Count - 1);
            _frameRented.Add(new RentedTemp(reused, key));
            return reused;
        }

        try
        {
            GpuTextureRef created = CreateSlot(width, height, format, shared: false, temp: true);
            _frameRented.Add(new RentedTemp(created, key));
            return created;
        }
        catch (InvalidOperationException)
        {
            return default; // degrade-never-fail: callers fall back cleanly when temp pool allocation fails
        }
    }

    /// <summary>
    /// [Command] Wraps an external ID3D12Resource (the converted RGBA plane owned by the capture pool)
    /// into the slot universe for the frame pass. Skia gets no releaseProc: the pool owns the resource and
    /// unwraps it only after this wrap is released. Cached per (resource, size, format), because a pool entry
    /// keeps its resource for the whole source lifetime.
    /// </summary>
    public GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format)
    {
        ThrowIfDisposed();
        if (resource == 0)
            throw new ArgumentException("An external texture needs a native ID3D12Resource pointer.", nameof(resource));
        ValidateSize(width, height);
        if (format != TexturePixelFormat.Rgba8)
            throw new ArgumentOutOfRangeException(nameof(format), format,
                "Only the converted Rgba8 plane can be wrapped as an external texture (spec §5 F1).");
        const uint dxgiFormat = DxgiRgba8Unorm;
        const SKColorType colorType = SKColorType.Rgba8888;

        ExternalKey key = new(resource, width, height, format);
        if (_externalTextures.TryGetValue(key, out ExternalTexture? cached))
            return cached.Ref;

        using GRD3DTextureResourceInfo info = new()
        {
            Resource = resource,
            ResourceState = PlaneResourceState,
            Format = dxgiFormat,
            SampleCount = 1,
            LevelCount = 1,
        };

        GRBackendTexture backendTexture = new(width, height, info);
        SKImage? image = SKImage.FromTexture(_gr, backendTexture, GRSurfaceOrigin.TopLeft, colorType, SKAlphaType.Opaque);
        if (image is null)
        {
            backendTexture.Dispose();
            throw new InvalidOperationException(
                $"Skia rejected the external {width}x{height} {format} texture: the handle must be a live ID3D12Resource*.");
        }

        // Slot ids are monotonic across both tables, so an external id can never alias a persistent slot.
        int slotId = _nextSlot++;
        GpuTextureRef reference = new(slotId, width, height, format);
        ExternalTexture external = new(reference, key, backendTexture, image,
            image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling, SKMatrix.Identity));
        _externalTextures.Add(key, external);
        _externalBySlot.Add(slotId, external);
        return reference;
    }

    /// <summary>
    /// [Command] Drops one plane wrap: disposes the Skia image, its cached shader and the backend texture, but
    /// never the native resource (the pool owns it). Unknown and already released refs are silent no-ops.
    /// </summary>
    public void ReleaseExternalTexture(GpuTextureRef texture)
    {
        if (texture.SlotId <= 0)
            return;
        if (!_externalBySlot.Remove(texture.SlotId, out ExternalTexture? external))
            return;

        _externalTextures.Remove(external.Key);
        external.Dispose();
    }

    /// <summary>
    /// [Command] Publishes the frame history 0 resolves to. The raw input, not the composited frame: a feedback
    /// effect asks for "what came in", and the shell may overwrite its presentation target later in the frame.
    /// </summary>
    public void SetCurrentInput(GpuTextureRef frame) => _currentInput = frame;

    /// <summary>
    /// [Command] Copies one deck's finished output into that deck's ring and advances its write head. A size change
    /// drops the old ring first: sampling a texture of the previous geometry is a wrong-image defect, not a visual
    /// glitch. Runs right after the deck executes, before the crossfade merge, so a feedback pass only ever sees its
    /// own deck, and the next deck's passes cannot overwrite the pooled output before this copy is ordered.
    /// </summary>
    public void CommitHistory(DeckSlot deck, GpuTextureRef frame, int requiredFrames)
    {
        if (_disposed || !frame.IsValid || requiredFrames <= 0)
            return;

        int capacity = Math.Clamp(requiredFrames, 1, HistoryRing.DefaultCapacity);
        DeckHistory history = HistoryOf(deck == DeckSlot.A ? Deck.A : Deck.B);
        // The ring is sized to what the deck's plan actually reads (16 was the spec maximum, allocated
        // unconditionally per deck). A depth change (feedback effect added/removed) drops the ring and
        // reallocates cleared textures below, so reads never see a stale geometry or uninitialised slot.
        if (history.Ring.Remember(frame.Width, frame.Height)
            || history.Ring.Capacity != capacity
            || history.Textures.Length != capacity)
        {
            ReleaseHistoryTextures(history); // also frees the "nothing allocated yet" case, which is a no-op
            history.Ring = new HistoryRing(capacity);
            history.Ring.Remember(frame.Width, frame.Height);
        }

        if (!_slots.TryGetValue(frame.SlotId, out TextureSlot? source))
            return; // an external wrap or a released slot: nothing to copy, no throw on the frame path

        EnsureHistoryTextures(history, frame.Width, frame.Height);
        int index = history.Ring.ReserveWriteSlot();
        GpuTextureRef target = history.Textures[index];
        if (!_slots.TryGetValue(target.SlotId, out TextureSlot? targetSlot))
            return;

        _blitPaint.BlendMode = SKBlendMode.Src; // the ring frame is replaced, not blended over the older one
        try
        {
            DrawScaled(source.Surface, source.Width, source.Height, targetSlot.Surface.Canvas, _blitPaint,
                targetSlot.Width, targetSlot.Height);
        }
        finally
        {
            _blitPaint.BlendMode = SKBlendMode.SrcOver;
        }

        MarkWritten(targetSlot); // write site: the ring slot now holds this frame
        history.Ring.CommitWrite(); // publish only after copy succeeds so failed writes never expose stale slots
    }

    /// <summary>
    /// [Query] Ring frame <paramref name="framesAgo"/> back (0 = current input, 1..16 = committed frames) or an
    /// invalid ref. Never throws and never hands out a released slot: effects treat an invalid frame as "no
    /// history yet" (degrade, never fail).
    /// </summary>
    public GpuTextureRef HistoryFrame(DeckSlot deck, int framesAgo)
    {
        if (_disposed)
            return default;

        if (framesAgo == 0)
            return IsAlive(_currentInput) ? _currentInput : default;

        DeckHistory history = HistoryOf(deck == DeckSlot.A ? Deck.A : Deck.B);
        if (!history.Ring.TrySlotFor(framesAgo, out int index) || index >= history.Textures.Length)
            return default;

        GpuTextureRef texture = history.Textures[index];
        return IsAlive(texture) ? texture : default;
    }

    /// <summary>
    /// [Command] Drops both rings and their textures; the next commit allocates at the new frame size. Called on a
    /// viewport resize, before the rings are ever re-read at the new geometry.
    /// </summary>
    public void ResetHistory()
    {
        ReleaseHistoryTextures(_historyA);
        ReleaseHistoryTextures(_historyB);
        _historyA.Ring.Reset();
        _historyB.Ring.Reset();
        _currentInput = default;
    }

    /// <summary>[Command] Frees one deck's ring; the next commit allocates it again (spec §12.3: sleeping deck).</summary>
    public void ReleaseHistory(DeckSlot deck)
    {
        DeckHistory history = HistoryOf(deck == DeckSlot.A ? Deck.A : Deck.B);
        ReleaseHistoryTextures(history);
        history.Ring.Reset();
    }

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
    {
        if (shader is not CompiledSkShader compiled)
            throw new ArgumentException("The shader was not compiled by this backend.", nameof(shader));

        TextureSlot slot = RequireSlot(target, nameof(target));
        using SKShader? skShader = compiled.Build(uniformBlock);
        if (skShader is null)
            return;
        // Cached paint: the per-frame allocation budget (spec §17.1) does not cover a new SKPaint per draw.
        // Src, not SrcOver: the slot is a pooled texture that still holds the previous frame's pixels, so a
        // source-over pass with alpha < 1 would ghost that frame into this one.
        _shaderPaint.Shader = skShader;
        _shaderPaint.BlendMode = SKBlendMode.Src;
        slot.Surface.Canvas.DrawRect(0, 0, slot.Width, slot.Height, _shaderPaint);
        _shaderPaint.Shader = null; // unref before the frame shader wrapper is disposed
        _shaderPaint.BlendMode = SKBlendMode.SrcOver;
        MarkWritten(slot); // write site: the DrawRect replaced the whole slot
    }

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend)
    {
        // Normal blit replaces pooled/stale pixels cleanly instead of alpha-compositing over recycled temps.
        _blitPaint.BlendMode = blend == BlendMode.Normal ? SKBlendMode.Src : ToSkBlendMode(blend);
        try
        {
            BlitInto(source, target);
        }
        finally
        {
            _blitPaint.BlendMode = SKBlendMode.SrcOver;
        }
    }

    /// <summary>[Command] Clears a slot to transparent black; the pool recycles slots between frames.</summary>
    public void Clear(GpuTextureRef target)
    {
        ThrowIfDisposed();
        TextureSlot slot = RequireSlot(target, nameof(target));
        ClearSlot(slot, SKColors.Transparent);
    }

    /// <summary>Maximum merge ports (<c>core.merge</c> input count, spec §7.1).</summary>
    public const int MaxMergeInputs = 4;

    /// <summary>
    /// [Command] <c>core.merge</c> (spec §7.4): ports blend in span order. The first bound port replaces the
    /// target, the rest blend into it with <paramref name="blend"/> at <paramref name="opacity"/>. Invalid port
    /// refs are skipped rather than painted black (an unbound port is not a failure). The cached paint is
    /// restored to opaque white, otherwise every later blit in the frame inherits the merge alpha.
    /// </summary>
    public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs)
    {
        ThrowIfDisposed();
        if (inputs.IsEmpty)
            return;

        int count = Math.Min(inputs.Length, MaxMergeInputs);
        byte alpha = (byte)MathF.Round(Math.Clamp(opacity, 0f, 1f) * 255f);
        int bound = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                GpuTextureRef source = inputs[swapInputs ? count - 1 - i : i];
                if (!source.IsValid)
                    continue;

                if (bound == 0)
                {
                    _blitPaint.BlendMode = SKBlendMode.Src; // port 1 is the base, not a blend against stale pixels
                    _blitPaint.Color = SKColors.White;
                }
                else
                {
                    _blitPaint.BlendMode = ToSkBlendMode(blend);
                    _blitPaint.Color = new SKColor(255, 255, 255, alpha);
                }

                BlitInto(source, target);
                bound++;
            }

            // No port produced a texture this frame: a pooled target still holds the previous frame's pixels.
            if (bound == 0)
                ClearSlot(RequireSlot(target, nameof(target)), SKColors.Transparent);
        }
        finally
        {
            _blitPaint.Color = SKColors.White;
            _blitPaint.BlendMode = SKBlendMode.SrcOver;
        }
    }

    /// <summary>Draws one slot into another through the cached blit paint, scaling when sizes differ.</summary>
    private void BlitInto(GpuTextureRef source, GpuTextureRef target)
    {
        TextureSlot sourceSlot = RequireSlot(source, nameof(source));
        TextureSlot targetSlot = RequireSlot(target, nameof(target));
        DrawScaled(sourceSlot.Surface, sourceSlot.Width, sourceSlot.Height, targetSlot.Surface.Canvas, _blitPaint,
            targetSlot.Width, targetSlot.Height);
        MarkWritten(targetSlot); // write site
    }

    /// <summary>
    /// [Command] Publishes one CPU mask (R8, <paramref name="size"/> squared) on the mask bus slot.
    /// Masks arrive at <= 8 Hz, so the pixel upload here is the sanctioned upload, not a frame copy: the
    /// frame path still never copies pixels. The slot's cached sampler is invalidated and rebuilt here, so the
    /// cutout passes read the fresh mask instead of rebuilding a sampler per pass.
    /// </summary>
    public void UploadMask(ReadOnlySpan<byte> r8, int size) => UploadMask(r8, size, size);

    /// <summary>
    /// [Command] Publishes one CPU mask (R8, <paramref name="width"/>x<paramref name="height"/>) on the mask bus slot.
    /// Reuses the current slot at zero allocation when dimensions match, and flushes inside <c>fixed</c> so Ganesh
    /// never reads unpinned client memory. The slot's cached sampler is invalidated and rebuilt once per upload.
    /// </summary>
    public unsafe void UploadMask(ReadOnlySpan<byte> r8, int width, int height)
    {
        ThrowIfDisposed();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Mask width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Mask height must be positive.");

        int required = checked(width * height);
        if (r8.Length < required)
        {
            throw new ArgumentException(
                $"A {width}x{height} R8 mask needs {required} bytes but got {r8.Length}.", nameof(r8));
        }

        EnsureMaskSlot(width, height);

        TextureSlot slot = _slots[_maskTexture.SlotId];
        SKImageInfo info = new(width, height, SKColorType.Alpha8, SKAlphaType.Premul);
        fixed (byte* ptr = r8)
        {
            using SKImage image = SKImage.FromPixels(info, (nint)ptr, width)
                ?? throw new InvalidOperationException($"SKImage.FromPixels refused the {width}x{height} R8 mask upload.");

            _blitPaint.BlendMode = SKBlendMode.Src; // masks may be sparse: replace, never blend over the old mask
            slot.Surface.Canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, _blitPaint);
            _blitPaint.BlendMode = SKBlendMode.SrcOver;
            // Flush synchronously before SKImage dispose and fixed unpin so Ganesh never reads freed memory.
            slot.Surface.Flush();
            _gr.Flush(submit: true, synchronous: true);
        }

        MarkWritten(slot); // write site: the bus content changed, the cached sampler is now stale
        _ = SlotShader(slot); // warm: a null result degrades the cutout to the white stand-in, never to black
    }

    /// <summary>
    /// [Command] Uploads premultiplied RGBA8888 pixels into an existing RGBA8 texture slot.
    /// Flushes strictly inside the <c>fixed</c> pin because <see cref="SKImage.FromPixels(SKPixmap)"/>
    /// wraps client memory by pointer until Skia consumes it during surface flush.
    /// </summary>
    public unsafe void UploadRgba(GpuTextureRef target, ReadOnlySpan<byte> premulRgba, int width, int height)
    {
        ThrowIfDisposed();
        ValidateSize(width, height);
        TextureSlot slot = RequireSlot(target, nameof(target));
        if (target.Format != TexturePixelFormat.Rgba8)
            throw new ArgumentException($"UploadRgba requires Rgba8 target but got {target.Format}.", nameof(target));
        if (slot.Width != width || slot.Height != height)
        {
            throw new ArgumentException(
                $"UploadRgba target dimensions {slot.Width}x{slot.Height} do not match pixel buffer {width}x{height}.",
                nameof(target));
        }

        int rowBytes = checked(width * 4);
        int required = checked(rowBytes * height);
        if (premulRgba.Length < required)
        {
            throw new ArgumentException(
                $"A {width}x{height} RGBA8 upload needs {required} bytes but got {premulRgba.Length}.",
                nameof(premulRgba));
        }

        SKImageInfo info = new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        fixed (byte* ptr = premulRgba)
        {
            using SKImage image = SKImage.FromPixels(info, (nint)ptr, rowBytes)
                ?? throw new InvalidOperationException($"SKImage.FromPixels refused {width}x{height} RGBA upload.");

            _blitPaint.BlendMode = SKBlendMode.Src;
            slot.Surface.Canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, _blitPaint);
            _blitPaint.BlendMode = SKBlendMode.SrcOver;
            // Flush synchronously before SKImage dispose and fixed unpin so Ganesh never reads freed memory.
            slot.Surface.Flush();
            _gr.Flush(submit: true, synchronous: true);
        }

        MarkWritten(slot);
        _ = SlotShader(slot);
    }

    /// <summary>
    /// [Command] Cutout composite (spec §3): destination alpha is multiplied by the mask alpha
    /// (SKBlendMode.DstIn). The destination->mask scale travels as a canvas scale, which keeps the mask
    /// sampler — clamped and bilinear — cached across frames.
    /// </summary>
    public void ApplyMask(GpuTextureRef destination, GpuTextureRef mask)
    {
        ThrowIfDisposed();
        TextureSlot target = RequireSlot(destination, nameof(destination));
        TextureSlot maskSlot = RequireSlot(mask, nameof(mask));

        SKShader? shader = SlotShader(maskSlot);
        if (shader is null)
            return; // no usable sampler: leave the frame untouched instead of failing the frame

        _maskPaint.Shader = shader;
        _maskPaint.BlendMode = SKBlendMode.DstIn;

        SKCanvas canvas = target.Surface.Canvas;
        canvas.Save();
        // Drawn in mask space, so the canvas scale must grow mask pixels to destination pixels:
        // Scale(target/mask) maps the 256x256 rect onto the full destination. Inverting this ratio
        // (mask/target) shrinks coverage to a corner patch - a defect metrics runs cannot see.
        (float scaleX, float scaleY) = MaskScale(maskSlot.Width, maskSlot.Height, target.Width, target.Height);
        canvas.Scale(scaleX, scaleY);
        canvas.DrawRect(0, 0, maskSlot.Width, maskSlot.Height, _maskPaint);
        canvas.Restore();

        _maskPaint.Shader = null; // the slot owns the sampler: never dispose it here
        MarkWritten(target); // write site: DstIn changed the destination's alpha
    }

    /// <summary>
    /// [Command] Spec §6.1 downscale stage: draws the frame into an offscreen <paramref name="size"/> squared
    /// surface and reads those small pixels back as RGB888 (the model's input layout). This is the ONLY
    /// readback in the engine and it runs at the mask rate, never per frame; the frame itself is not copied.
    /// </summary>
    public void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size)
    {
        ThrowIfDisposed();
        if (size <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), size, "Capture size must be positive.");

        int pixels = size * size;
        if (rgb.Length < pixels * 3)
        {
            throw new ArgumentException(
                $"A {size}x{size} RGB888 capture needs {pixels * 3} bytes but got {rgb.Length}.", nameof(rgb));
        }

        TextureSlot sourceSlot = RequireSlot(source, nameof(source));
        SKSurface surface = EnsureCaptureSurface(size);
        MaskContentRect content = MaskLetterbox.ComputeContentRect(sourceSlot.Width, sourceSlot.Height, size);
        surface.Canvas.Clear(new SKColor(0, 0, 0, 255)); // opaque black backdrop: letterbox bars + transparent regions stay clean
        _blitPaint.BlendMode = SKBlendMode.SrcOver;
        DrawLetterboxed(sourceSlot.Surface, sourceSlot.Width, sourceSlot.Height, surface.Canvas, _blitPaint, content);

        byte[] rgba = EnsureCaptureScratch(pixels * 4);
        SKImageInfo info = new(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (!surface.ReadPixels(info, _capturePin.AddrOfPinnedObject(), size * 4, 0, 0))
            throw new InvalidOperationException($"Readback of the {size}x{size} capture surface failed.");

        DropAlpha(rgba, rgb, pixels);
    }

    /// <summary>
    /// [Command] Track 4 node mini-preview: draws <paramref name="source"/> aspect-fitted and centred into a small
    /// offscreen surface and reads it back as unpremultiplied RGBA8888. False means "no thumbnail this time"
    /// (unknown slot, readback failure) — the caller keeps the last thumbnail and the frame keeps running.
    /// </summary>
    public bool TryCaptureRgba(GpuTextureRef source, Span<byte> rgba, int width, int height)
    {
        if (_disposed || width <= 0 || height <= 0 || rgba.Length < width * height * 4)
            return false;
        if (!_slots.TryGetValue(source.SlotId, out TextureSlot? sourceSlot))
            return false;

        SKSurface surface = EnsurePreviewSurface(width, height);
        PreviewRect fit = PreviewFit.Compute(sourceSlot.Width, sourceSlot.Height, width, height);
        surface.Canvas.Clear(new SKColor(0, 0, 0, 255)); // opaque black backdrop: letterbox bars stay clean
        _blitPaint.BlendMode = SKBlendMode.SrcOver;
        surface.Canvas.Save();
        surface.Canvas.Translate(fit.X, fit.Y);
        surface.Canvas.Scale(fit.ScaleX, fit.ScaleY);
        sourceSlot.Surface.Draw(surface.Canvas, 0, 0, _blitPaint);
        surface.Canvas.Restore();

        byte[] scratch = EnsurePreviewScratch(width * height * 4);
        SKImageInfo info = new(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (!surface.ReadPixels(info, _previewPin.AddrOfPinnedObject(), width * 4, 0, 0))
            return false;

        scratch.AsSpan(0, width * height * 4).CopyTo(rgba);
        return true;
    }

    /// <summary>Offscreen thumbnail target for <see cref="TryCaptureRgba"/>, created once per geometry.</summary>
    private SKSurface EnsurePreviewSurface(int width, int height)
    {
        if (_previewSurface is not null && _previewWidth == width && _previewHeight == height)
            return _previewSurface;

        _previewSurface?.Dispose();
        _previewSurface = SKSurface.Create(_gr, budgeted: false,
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"SKSurface.Create failed for the {width}x{height} preview surface.");
        _previewWidth = width;
        _previewHeight = height;
        return _previewSurface;
    }

    /// <summary>Preview readback scratch, pinned once per geometry for the same reason as the mask capture.</summary>
    private byte[] EnsurePreviewScratch(int length)
    {
        if (_previewRgba.Length >= length)
            return _previewRgba;

        if (_previewPin.IsAllocated)
            _previewPin.Free();

        _previewRgba = new byte[length];
        _previewPin = GCHandle.Alloc(_previewRgba, GCHandleType.Pinned);
        return _previewRgba;
    }

    /// <summary>
    /// [Command] TEMPORARY diagnostic: RGBA readback of one slot at <paramref name="size"/> squared, so a black
    /// viewport can be attributed to zero pixels or to zero alpha. Runs at most a few times per session.
    /// </summary>
    public void DebugCaptureRgba(GpuTextureRef source, Span<byte> rgba, int size)
    {
        ThrowIfDisposed();
        TextureSlot sourceSlot = RequireSlot(source, nameof(source));
        SKSurface surface = EnsureCaptureSurface(size);
        surface.Canvas.Clear(SKColors.Transparent);
        _blitPaint.BlendMode = SKBlendMode.Src; // copy pixels as they are, alpha included
        DrawScaled(sourceSlot.Surface, sourceSlot.Width, sourceSlot.Height, surface.Canvas, _blitPaint, size, size);
        _blitPaint.BlendMode = SKBlendMode.SrcOver;

        byte[] scratch = EnsureCaptureScratch(size * size * 4);
        SKImageInfo info = new(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (!surface.ReadPixels(info, _capturePin.AddrOfPinnedObject(), size * 4, 0, 0))
            throw new InvalidOperationException("RGBA readback of the capture surface failed.");

        scratch.AsSpan(0, size * size * 4).CopyTo(rgba);
    }

    /// <summary>
    /// [Command] Runs one SkSL pass: binds <paramref name="source"/> as the shader's srcTex child and draws
    /// the pass over the whole destination. Both children come from the slot caches: one snapshot per write of a
    /// slot, one sampler per snapshot, re-bound by every read (BindChild short-circuits the same wrapper).
    /// </summary>
    public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock)
    {
        ThrowIfDisposed();
        if (shader is not CompiledSkShader compiled)
            throw new ArgumentException("The shader was not compiled by this backend.", nameof(shader));

        TextureSlot sourceSlot = source.IsValid
            ? RequireSlot(source, nameof(source))
            : _slots[_emptyTexture.SlotId];
        TextureSlot targetSlot = RequireSlot(destination, nameof(destination));

        SKShader child = SlotShader(sourceSlot)
            ?? throw new InvalidOperationException("SKShader.CreateImage returned null for a pass source texture.");

        compiled.BindChild(PassSourceChild, child); // the slot owns the wrapper: never dispose it here
        BindMaskChildIfDeclared(compiled);
        using SKShader? pass = compiled.Build(uniformBlock);
        if (pass is null)
            return;

        // Src, not SrcOver: a cutout/key pass writes alpha < 1 and the target is a recycled pool slot, so a
        // source-over draw would composite this frame onto the previous one.
        _shaderPaint.Shader = pass;
        _shaderPaint.BlendMode = SKBlendMode.Src;
        targetSlot.Surface.Canvas.DrawRect(0, 0, targetSlot.Width, targetSlot.Height, _shaderPaint);
        _shaderPaint.Shader = null; // unref before this frame's pass shader is disposed
        _shaderPaint.BlendMode = SKBlendMode.SrcOver;
        MarkWritten(targetSlot); // write site
    }

    /// <summary>
    /// [Command] Multi-input pass: binds <c>srcTex0</c>.. <c>srcTex3</c> to valid input slots or preallocated
    /// 1x1 fallback textures matching each port's <see cref="PortFallbackKind"/>.
    /// </summary>
    public void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
        ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
    {
        ThrowIfDisposed();
        if (shader is not CompiledSkShader compiled)
            throw new ArgumentException("The shader was not compiled by this backend.", nameof(shader));
        if (sources.Length is < 1 or > 4)
            throw new ArgumentException("A multi-input pass supports 1..4 source ports.", nameof(sources));

        TextureSlot targetSlot = RequireSlot(destination, nameof(destination));
        for (int i = 0; i < sources.Length; i++)
        {
            PortFallbackKind fallback = i < fallbacks.Length ? fallbacks[i] : PortFallbackKind.Transparent;
            TextureSlot portSlot = sources[i].IsValid
                ? RequireSlot(sources[i], nameof(sources))
                : FallbackSlot(fallback);
            SKShader child = SlotShader(portSlot)
                ?? throw new InvalidOperationException($"SKShader.CreateImage returned null for multi-input port {i}.");
            compiled.BindChild(MultiSourceChildren[i], child);
        }

        BindMaskChildIfDeclared(compiled);
        using SKShader? pass = compiled.Build(uniformBlock);
        if (pass is null)
            return;

        _shaderPaint.Shader = pass;
        _shaderPaint.BlendMode = SKBlendMode.Src;
        targetSlot.Surface.Canvas.DrawRect(0, 0, targetSlot.Width, targetSlot.Height, _shaderPaint);
        _shaderPaint.Shader = null;
        _shaderPaint.BlendMode = SKBlendMode.SrcOver;
        MarkWritten(targetSlot);
    }

    private TextureSlot FallbackSlot(PortFallbackKind fallback) => fallback switch
    {
        PortFallbackKind.Black => _slots[_fallbackBlack.SlotId],
        PortFallbackKind.White => _slots[_fallbackWhite.SlotId],
        PortFallbackKind.Gray05 => _slots[_fallbackGray05.SlotId],
        _ => _slots[_emptyTexture.SlotId],
    };

    /// <summary>
    /// [Command] Two-child pass for feedback effects (spec §7.4): <c>srcTex</c> is the node input, <c>histTex</c>
    /// is the history frame. An unusable history ref is bound as the source, so a feedback node on its first
    /// frame renders its input instead of failing (degrade, never fail).
    /// </summary>
    public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
    {
        Span<GpuTextureRef> frames = stackalloc GpuTextureRef[1];
        frames[0] = history;
        DrawPassHistory(shader, source, frames, destination, uniformBlock);
    }

    /// <summary>
    /// [Command] Multi-child feedback pass. Span order is newest to oldest: index 0 binds <c>histTex</c>, index 1
    /// binds <c>histTex2</c>, and so on. Missing frames bind the source, preserving first-frame degrade behavior.
    /// </summary>
    public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
        ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
    {
        ThrowIfDisposed();
        if (shader is not CompiledSkShader compiled)
            throw new ArgumentException("The shader was not compiled by this backend.", nameof(shader));
        if (history.Length is < 1 or > 16)
            throw new ArgumentException("A history pass needs 1..16 frames.", nameof(history));

        TextureSlot sourceSlot = source.IsValid
            ? RequireSlot(source, nameof(source))
            : _slots[_emptyTexture.SlotId];
        TextureSlot targetSlot = RequireSlot(destination, nameof(destination));

        SKShader sourceChild = SlotShader(sourceSlot)
            ?? throw new InvalidOperationException("SKShader.CreateImage returned null for a pass source texture.");
        compiled.BindChild(PassSourceChild, sourceChild); // the slots own the wrappers: never dispose them here

        for (int i = 0; i < history.Length; i++)
        {
            TextureSlot historySlot = history[i].IsValid ? RequireSlot(history[i], nameof(history)) : sourceSlot;
            SKShader historyChild = SlotShader(historySlot)
                ?? throw new InvalidOperationException("SKShader.CreateImage returned null for a history texture.");
            compiled.BindChild(HistoryShaderChildren.Name(i + 1), historyChild);
        }

        BindMaskChildIfDeclared(compiled);
        using SKShader? pass = compiled.Build(uniformBlock);
        if (pass is null)
            return;

        _shaderPaint.Shader = pass;
        _shaderPaint.BlendMode = SKBlendMode.Src; // replace, never composite over recycled pixels
        targetSlot.Surface.Canvas.DrawRect(0, 0, targetSlot.Width, targetSlot.Height, _shaderPaint);
        _shaderPaint.Shader = null; // unref before this frame's pass shader is disposed
        _shaderPaint.BlendMode = SKBlendMode.SrcOver;
        MarkWritten(targetSlot); // write site
    }

    /// <summary>
    /// [Command] Blits a wrapped external texture (spec §5 F1 output) into a slot. External wraps live
    /// outside the persistent slot table, so this resolves them through the external cache instead of
    /// RequireSlot. The cached image shader samples 1:1; the engine owns any scaling upstream.
    /// </summary>
    public void BlitExternal(GpuTextureRef source, GpuTextureRef destination)
    {
        ThrowIfDisposed();
        ExternalTexture external = RequireExternal(source, nameof(source));
        TextureSlot target = RequireSlot(destination, nameof(destination));

        _shaderPaint.Shader = external.Shader;
        _shaderPaint.BlendMode = SKBlendMode.Src;
        if (source.Width == target.Width && source.Height == target.Height)
        {
            target.Surface.Canvas.DrawRect(0, 0, target.Width, target.Height, _shaderPaint);
        }
        else
        {
            float srcAspect = (float)source.Width / source.Height;
            float dstAspect = (float)target.Width / target.Height;
            target.Surface.Canvas.Save();
            if (MathF.Abs(srcAspect - dstAspect) > 0.03f)
            {
                // Aspect-fit portrait/ultrawide sources over black instead of stretching across the frame.
                target.Surface.Canvas.Clear(SKColors.Black);
                float scale = MathF.Min((float)target.Width / source.Width, (float)target.Height / source.Height);
                float dx = (target.Width - source.Width * scale) * 0.5f;
                float dy = (target.Height - source.Height * scale) * 0.5f;
                target.Surface.Canvas.Translate(dx, dy);
                target.Surface.Canvas.Scale(scale, scale);
            }
            else
            {
                target.Surface.Canvas.Scale((float)target.Width / source.Width, (float)target.Height / source.Height);
            }
            target.Surface.Canvas.DrawRect(0, 0, source.Width, source.Height, _shaderPaint);
            target.Surface.Canvas.Restore();
        }
        _shaderPaint.Shader = null; // unref before the cached shader wrapper is reused
        _shaderPaint.BlendMode = SKBlendMode.SrcOver;
        MarkWritten(target); // write site: the captured plane overwrote the destination slot
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _backBufferSurface = null;
        _backBufferTarget = null;
        InvalidateBackBuffers();
        _shaderPaint.Dispose();
        _blitPaint.Dispose();
        _maskPaint.Dispose();
        _captureSurface?.Dispose();
        _captureSurface = null;
        if (_capturePin.IsAllocated)
            _capturePin.Free();
        _previewSurface?.Dispose();
        _previewSurface = null;
        if (_previewPin.IsAllocated)
            _previewPin.Free();
        _frameContext = null;

        foreach (TextureSlot slot in _slots.Values)
            slot.Dispose();
        _slots.Clear();
        _tempPools.Clear();
        _frameRented.Clear();

        // External wraps must go before the GRContext: the capture bridge unwraps their resources afterwards.
        foreach (ExternalTexture external in _externalTextures.Values)
            external.Dispose();
        _externalTextures.Clear();
        _externalBySlot.Clear();

        foreach (CompiledSkShader shader in _shaders.Values)
            shader.Dispose();
        _shaders.Clear();
        _declaresMaskChild.Clear();

        _gr.Dispose();
    }

    private GpuTextureRef CreateSlot(int width, int height, TexturePixelFormat format, bool shared, bool temp)
    {
        SKSurface surface = SKSurface.Create(_gr, budgeted: false,
            new SKImageInfo(width, height, ToColorType(format), SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"SKSurface.Create failed for a {width}x{height} {format} texture.");

        int slotId = _nextSlot++;
        _slots.Add(slotId, new TextureSlot(surface, width, height, shared, temp));

        // The ref is a slot id and metadata only: no Skia or native handle enters the plugin contract.
        return new GpuTextureRef(slotId, width, height, format);
    }

    private void ReturnFrameTemps()
    {
        foreach (RentedTemp rented in _frameRented)
        {
            if (!_tempPools.TryGetValue(rented.Key, out List<GpuTextureRef>? pool))
            {
                pool = new List<GpuTextureRef>();
                _tempPools.Add(rented.Key, pool);
            }

            pool.Add(rented.Texture);
        }

        _frameRented.Clear();
    }

    /// <summary>
    /// Resizes the mask bus slot to the uploaded mask size. The 1x1 white stand-in is replaced on the first
    /// upload, so the cutout shader always samples a real mask rather than an upscaled white pixel.
    /// </summary>
    private void EnsureMaskSlot(int width, int height)
    {
        if (_maskTexture.Width == width && _maskTexture.Height == height)
            return;

        if (_slots.Remove(_maskTexture.SlotId, out TextureSlot? previous))
        {
            MarkWritten(previous);
            previous.Dispose();
        }

        _maskTexture = CreateSlot(width, height, TexturePixelFormat.R8, shared: true, temp: false);
    }

    /// <summary>[Query] True when the slot behind a ref is still alive; history reads must never hand out a dead one.</summary>
    private bool IsAlive(GpuTextureRef texture) => texture.IsValid && _slots.ContainsKey(texture.SlotId);

    /// <summary>
    /// Allocates one deck's ring for one geometry, lazily. Ring textures are session-owned (shared), not pooled per
    /// frame: a pooled slot would be handed to the next frame's graph and a history read would alias it.
    /// </summary>
    private void EnsureHistoryTextures(DeckHistory history, int width, int height)
    {
        if (history.Textures.Length == history.Ring.Capacity)
            return;

        GpuTextureRef[] textures = new GpuTextureRef[history.Ring.Capacity];
        for (int i = 0; i < textures.Length; i++)
        {
            textures[i] = CreateSlot(width, height, TexturePixelFormat.Rgba8, shared: true, temp: false);
            // A feedback pass may sample a ring slot before the first commit lands in it; transparent black
            // makes that read "no history", an uninitialised surface would show driver garbage.
            ClearSlot(_slots[textures[i].SlotId], SKColors.Transparent);
        }

        history.Textures = textures;
    }

    /// <summary>Frees every texture of one ring; a second call is a no-op.</summary>
    private void ReleaseHistoryTextures(DeckHistory history)
    {
        for (int i = 0; i < history.Textures.Length; i++)
        {
            int slotId = history.Textures[i].SlotId;
            if (!_slots.Remove(slotId, out TextureSlot? slot))
                continue;

            slot.Dispose();
        }

        history.Textures = Array.Empty<GpuTextureRef>();
    }

    private DeckHistory HistoryOf(Deck deck) => deck == Deck.B ? _historyB : _historyA;

    /// <summary>
    /// [Command] Clears a slot to <paramref name="color"/> and drops its cached image: the ONLY clear seam.
    /// </summary>
    private static void ClearSlot(TextureSlot slot, SKColor color)
    {
        slot.Surface.Canvas.Clear(color);
        MarkWritten(slot);
    }

    /// <summary>
    /// [Query] The slot's content as an immutable image, snapshotted once and cached until the next write. A
    /// snapshot is a GPU copy-on-write: a later write leaves the cached image on the OLD pixels, which is exactly
    /// why every write calls <see cref="MarkWritten"/>.
    /// </summary>
    private static SKImage SlotImage(TextureSlot slot) => slot.Image ??= slot.Surface.Snapshot();

    /// <summary>
    /// [Query] Clamped bilinear sampler over <see cref="SlotImage"/>: one wrapper per write, shared by every pass
    /// that reads the slot. A stable wrapper also lets CompiledSkShader.BindChild skip its native children write.
    /// Null only when Skia refuses the image; the caller owns nothing, the slot owns the wrapper.
    /// </summary>
    private static SKShader? SlotShader(TextureSlot slot)
    {
        if (slot.Shader is not null)
            return slot.Shader;

        slot.Shader = SKShader.CreateImage(SlotImage(slot), SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
            LinearSampling);
        return slot.Shader;
    }

    /// <summary>
    /// [Command] The ONE invalidation seam: every write into a slot's surface goes through it. Disposing here is
    /// safe while child containers still hold the wrappers - they own native references of their own.
    /// </summary>
    private static void MarkWritten(TextureSlot slot)
    {
        slot.Shader?.Dispose();
        slot.Shader = null;
        slot.Image?.Dispose();
        slot.Image = null;
    }

    /// <summary>
    /// Binds the mask bus as the <c>maskTex</c> child for the effects that declare it (fx.cutout,
    /// fx.bg_replace). Effects without that child are untouched, so the ordinary pass path pays nothing.
    /// </summary>
    private void BindMaskChildIfDeclared(CompiledSkShader compiled)
    {
        if (!DeclaresMaskChild(compiled))
            return;

        // The bus sampler, rebuilt only by UploadMask (<= 8 Hz): building one per pass was a per-frame alloc on
        // every cutout draw. The white stand-in keeps the child bound when the bus sampler is unusable - Build
        // returns null for an unbound declared child, and a null paint shader paints black, not "no cutout".
        SKShader? maskChild = SlotShader(_slots[_maskTexture.SlotId])
            ?? SlotShader(_slots[_emptyTexture.SlotId]);
        if (maskChild is null)
            return; // ponytail: no sampler at all; the pass degrades rather than failing the frame

        compiled.BindChild(MaskChild, maskChild); // the slot owns the wrapper: never dispose it here
    }

    /// <summary>
    /// [Query] Memoized <c>DeclaresChild(maskTex)</c>: the native lookup re-marshals the effect's child names on
    /// every call, while the answer cannot change for a compiled effect. One dictionary probe per pass instead.
    /// </summary>
    private bool DeclaresMaskChild(CompiledSkShader compiled)
    {
        if (_declaresMaskChild.TryGetValue(compiled, out bool declared))
            return declared;

        declared = compiled.DeclaresChild(MaskChild);
        _declaresMaskChild.Add(compiled, declared);
        return declared;
    }

    /// <summary>Offscreen downscale target for CaptureRgb256, created once per size.</summary>
    private SKSurface EnsureCaptureSurface(int size)
    {
        if (_captureSurface is not null && _captureSize == size)
            return _captureSurface;

        _captureSurface?.Dispose();
        _captureSurface = SKSurface.Create(_gr, budgeted: false,
            new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"SKSurface.Create failed for the {size}x{size} capture surface.");
        _captureSize = size;
        return _captureSurface;
    }

    /// <summary>
    /// Readback scratch, pinned once per size: SKSurface.ReadPixels wants a native address and pinning per
    /// capture would churn the GC for no reason.
    /// </summary>
    private byte[] EnsureCaptureScratch(int length)
    {
        if (_captureRgba.Length >= length)
            return _captureRgba;

        if (_capturePin.IsAllocated)
            _capturePin.Free();

        _captureRgba = new byte[length];
        _capturePin = GCHandle.Alloc(_captureRgba, GCHandleType.Pinned);
        return _captureRgba;
    }

    /// <summary>RGBA8888 readback -> the RGB888 planar feed MaskTransforms.ToNchw expects.</summary>
    private static void DropAlpha(ReadOnlySpan<byte> rgba, Span<byte> rgb, int pixels)
    {
        int source = 0;
        int target = 0;
        for (int i = 0; i < pixels; i++, source += 4, target += 3)
        {
            rgb[target] = rgba[source];
            rgb[target + 1] = rgba[source + 1];
            rgb[target + 2] = rgba[source + 2];
        }
    }

    private TextureSlot RequireSlot(GpuTextureRef texture, string parameterName)
        => _slots.TryGetValue(texture.SlotId, out TextureSlot? slot)
            ? slot
            : throw new ArgumentException($"Texture slot {texture.SlotId} is not alive.", parameterName);

    private ExternalTexture RequireExternal(GpuTextureRef texture, string parameterName)
        => _externalBySlot.TryGetValue(texture.SlotId, out ExternalTexture? external)
            ? external
            : throw new ArgumentException(
                $"Texture slot {texture.SlotId} is not a wrapped plane; call CreateExternalTexture first.", parameterName);

    // Zero-copy blit: SKSurface.Draw snapshots the source on the GPU inside the native call, so these paths take
    // no managed SKImage and stay out of the slot image cache. Reading them through SlotImage would add a managed
    // wrapper per blit (and change the filter on the scaled path) without saving a byte of GC allocation.
    // Surface dimensions are tracked per slot: SKSurface exposes no verified size accessor on this SkiaSharp line.
    private static void DrawScaled(SKSurface source, int sourceWidth, int sourceHeight, SKCanvas canvas, SKPaint paint,
        int targetWidth, int targetHeight)
    {
        if (sourceWidth == targetWidth && sourceHeight == targetHeight)
        {
            source.Draw(canvas, 0, 0, paint);
            return;
        }

        canvas.Save();
        canvas.Scale((float)targetWidth / sourceWidth, (float)targetHeight / sourceHeight);
        source.Draw(canvas, 0, 0, LinearSampling, paint);
        canvas.Restore();
    }

    private static void DrawLetterboxed(SKSurface source, int sourceWidth, int sourceHeight, SKCanvas canvas,
        SKPaint paint, MaskContentRect content)
    {
        canvas.Save();
        canvas.Translate(content.PadX, content.PadY);
        canvas.Scale((float)content.ContentWidth / sourceWidth, (float)content.ContentHeight / sourceHeight);
        source.Draw(canvas, 0, 0, paint);
        canvas.Restore();
    }

    /// <summary>
    /// [Query] Uniform scale and centering for presenting a program frame in the viewport: the smaller axis ratio,
    /// so a frame whose aspect differs from the window is letterboxed instead of stretched. Pure, so the preview
    /// geometry is pinned by a headless test instead of by a screenshot.
    /// </summary>
    internal static (float Scale, float X, float Y) PresentFit(int sourceWidth, int sourceHeight,
        int targetWidth, int targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceWidth), "Present sizes must be positive.");

        float scale = MathF.Min((float)targetWidth / sourceWidth, (float)targetHeight / sourceHeight);
        return (scale, (targetWidth - sourceWidth * scale) * 0.5f, (targetHeight - sourceHeight * scale) * 0.5f);
    }

    /// <summary>
    /// [Query] Canvas scale that maps a mask-space rect onto the destination: mask pixels are smaller
    /// than destination pixels, so the ratio is destination/mask. Pure, so the coverage math is pinned
    /// by a headless test instead of by a screenshot.
    /// </summary>
    internal static (float X, float Y) MaskScale(int maskWidth, int maskHeight, int targetWidth, int targetHeight)
    {
        if (maskWidth <= 0 || maskHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(maskWidth), "Mask dimensions must be positive.");

        return ((float)targetWidth / maskWidth, (float)targetHeight / maskHeight);
    }

    private static SKColorType ToColorType(TexturePixelFormat format) => format switch
    {
        TexturePixelFormat.Rgba8 => SKColorType.Rgba8888,
        TexturePixelFormat.Bgra8 => SKColorType.Bgra8888,
        TexturePixelFormat.R8 => SKColorType.Alpha8,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unmapped texture pixel format."),
    };


    private static SKBlendMode ToSkBlendMode(BlendMode blend) => blend switch
    {
        BlendMode.Normal => SKBlendMode.SrcOver,
        BlendMode.Add => SKBlendMode.Plus,
        BlendMode.Screen => SKBlendMode.Screen,
        BlendMode.Multiply => SKBlendMode.Multiply,
        BlendMode.Difference => SKBlendMode.Difference,
        BlendMode.Overlay => SKBlendMode.Overlay,
        BlendMode.AlphaOver => SKBlendMode.SrcOver,
        _ => throw new ArgumentOutOfRangeException(nameof(blend), blend, "Unmapped blend mode."),
    };

    private static long ComputeShaderKey(string source, ReadOnlySpan<UniformField> layout)
    {
        // FNV-1a over source + layout: stable per process, allocation-free, one 64-bit cache key.
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        ulong hash = offsetBasis;
        foreach (char c in source)
        {
            hash ^= c;
            hash *= prime;
        }

        foreach (UniformField field in layout)
        {
            foreach (char c in field.Name)
            {
                hash ^= c;
                hash *= prime;
            }

            hash ^= (uint)field.Type;
            hash *= prime;
            hash ^= (uint)field.ByteOffset;
            hash *= prime;
            hash ^= (uint)field.ByteSize;
            hash *= prime;
        }

        return (long)hash;
    }

    private static void ValidateSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), $"Texture size {width}x{height} must be positive.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private readonly record struct TempKey(int Width, int Height, TexturePixelFormat Format);

    private readonly record struct RentedTemp(GpuTextureRef Texture, TempKey Key);

    /// <summary>Identity of a wrapped plane: the resource plus the geometry the wrap was built for.</summary>
    private readonly record struct ExternalKey(nint Resource, int Width, int Height, TexturePixelFormat Format);

    /// <summary>One live plane wrap: backend texture, sampled image and the child shader cached for it.</summary>
    private sealed class ExternalTexture : IDisposable
    {
        private readonly GRBackendTexture _backendTexture;
        private readonly SKImage _image;

        public ExternalTexture(GpuTextureRef reference, ExternalKey key, GRBackendTexture backendTexture,
            SKImage image, SKShader shader)
        {
            Ref = reference;
            Key = key;
            _backendTexture = backendTexture;
            _image = image;
            Shader = shader;
        }

        public GpuTextureRef Ref { get; }

        public ExternalKey Key { get; }

        public SKShader Shader { get; }

        public void Dispose()
        {
            Shader.Dispose();
            _image.Dispose();
            _backendTexture.Dispose();
        }
    }

    /// <summary>One deck's ring index plus the textures it hands out (spec §6.2.4).</summary>
    private sealed class DeckHistory
    {
        public HistoryRing Ring { get; set; } = new();

        public GpuTextureRef[] Textures = Array.Empty<GpuTextureRef>();
    }

    private sealed class TextureSlot : IDisposable
    {
        public TextureSlot(SKSurface surface, int width, int height, bool shared, bool temp)
        {
            Surface = surface;
            Width = width;
            Height = height;
            Shared = shared;
            IsTemp = temp;
        }

        public SKSurface Surface { get; }

        public int Width { get; }

        public int Height { get; }

        /// <summary>Backend-owned (mask texture): never released through the contract.</summary>
        public bool Shared { get; }

        /// <summary>Pooled temp: released by EndFrame, not by ReleaseTexture.</summary>
        public bool IsTemp { get; }

        /// <summary>Cached content snapshot; null means "take one on the next read" (see MarkWritten).</summary>
        public SKImage? Image { get; set; }

        /// <summary>Cached clamped sampler over <see cref="Image"/>; recreated together with it.</summary>
        public SKShader? Shader { get; set; }

        // Shader first: it references the image, and the image references the surface texture.
        public void Dispose()
        {
            Shader?.Dispose();
            Shader = null;
            Image?.Dispose();
            Image = null;
            Surface.Dispose();
        }
    }
}
