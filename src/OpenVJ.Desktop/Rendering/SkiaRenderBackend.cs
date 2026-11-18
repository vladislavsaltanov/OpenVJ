using OpenVJ.Plugin.Contract;
using SkiaSharp;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Skia render backend over the D3D12 device/queue owned by <see cref="D3D12Swapchain"/>.
/// Public surface is the plugin contract only: textures are opaque slot indices, nothing Skia-typed
/// crosses it. Every frame wraps the current back buffer once, then drops the wrapper in EndFrame.
/// </summary>
internal sealed class SkiaRenderBackend : IRenderBackend
{
    /// <summary>D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE: the state the 12-side hands a sampled plane back in.</summary>
    private const uint PlaneResourceState = 0x80;

    /// <summary>DXGI_FORMAT_R8G8B8A8_UNORM: the only external format (spec §5 F1 output).</summary>
    private const uint DxgiRgba8Unorm = 28;

    private readonly D3D12Swapchain _swapchain;
    private readonly GRContext _gr;
    private readonly Dictionary<int, TextureSlot> _slots = new();
    private readonly Stack<int> _freeSlots = new();
    private readonly Dictionary<long, CompiledSkShader> _shaders = new();
    private readonly Dictionary<TempKey, List<GpuTextureRef>> _tempPools = new();
    private readonly List<RentedTemp> _frameRented = new();
    private readonly GpuTextureRef _maskTexture;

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
    private readonly SKPaint _shaderPaint = new() { IsAntialias = false };
    private readonly SKPaint _blitPaint = new();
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
        _slots[_maskTexture.SlotId].Surface.Canvas.Clear(SKColors.White);
    }

    /// <summary>Shared white 1x1 stand-in for the mask bus (inactive mask).</summary>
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
        _freeSlots.Push(texture.SlotId);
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
            using GRD3DTextureResourceInfo info = new()
            {
                Resource = backBuffer,
                // 0 == D3D12_RESOURCE_STATE_PRESENT: Skia transitions to render-target per flush and back afterwards.
                ResourceState = 0,
                Format = D3D12Swapchain.BackBufferFormat,
                SampleCount = 1,
                LevelCount = 1,
            };

            _bufferTargets[index] = new GRBackendRenderTarget(_swapchain.Width, _swapchain.Height, info);
            _bufferSurfaces[index] = SKSurface.Create(_gr, _bufferTargets[index]!, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888)
                ?? throw new InvalidOperationException("SKSurface.Create over the swapchain back buffer returned null: the D3D12 wrap failed.");
        }

        _backBufferTarget = _bufferTargets[index];
        _backBufferSurface = _bufferSurfaces[index];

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
    }

    /// <summary>
    /// Drops the cached back-buffer wraps. MUST run before D3D12Swapchain.Resize: the wraps hold COM
    /// references to the current ID3D12Resources and ResizeBuffers fails while those are alive.
    /// </summary>
    internal void InvalidateBackBuffers()
    {
        foreach (SKSurface? surface in _bufferSurfaces)
            surface?.Dispose();
        foreach (GRBackendRenderTarget? target in _bufferTargets)
            target?.Dispose();
        Array.Clear(_bufferSurfaces);
        Array.Clear(_bufferTargets);
        _backBufferSurface = null;
        _backBufferTarget = null;
    }

    /// <summary>
    /// Copies the finished frame onto the back buffer, submits the queue and flips. Submit has to happen
    /// here (not in EndFrame): DXGI presents whatever the queue has already executed.
    /// STEP 2 honours Preview only; Record/Vcam arrive with the capture rig.
    /// </summary>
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

        if (frame.IsValid && _slots.TryGetValue(frame.SlotId, out TextureSlot? slot))
        {
            _blitPaint.BlendMode = SKBlendMode.SrcOver;
            DrawScaled(slot.Surface, slot.Width, slot.Height, _backBufferSurface.Canvas, _blitPaint,
                _swapchain.Width, _swapchain.Height);
        }

        _gr.Flush(submit: true, synchronous: false);
        _swapchain.Present();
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

        GpuTextureRef created = CreateSlot(width, height, format, shared: false, temp: true);
        _frameRented.Add(new RentedTemp(created, key));
        return created;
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
        GpuTextureRef reference = new(slotId, slotId, width, height, format);
        ExternalTexture external = new(reference, key, backendTexture, image,
            image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.Identity));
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

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
    {
        if (shader is not CompiledSkShader compiled)
            throw new ArgumentException("The shader was not compiled by this backend.", nameof(shader));

        TextureSlot slot = RequireSlot(target, nameof(target));
        using SKShader skShader = compiled.Build(uniformBlock);
        // Cached paint: the per-frame allocation budget (spec §17.1) does not cover a new SKPaint per draw.
        _shaderPaint.Shader = skShader;
        slot.Surface.Canvas.DrawRect(0, 0, slot.Width, slot.Height, _shaderPaint);
        _shaderPaint.Shader = null; // unref before the frame shader wrapper is disposed
    }

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend)
    {
        TextureSlot sourceSlot = RequireSlot(source, nameof(source));
        TextureSlot targetSlot = RequireSlot(target, nameof(target));

        _blitPaint.BlendMode = ToSkBlendMode(blend);
        DrawScaled(sourceSlot.Surface, sourceSlot.Width, sourceSlot.Height, targetSlot.Surface.Canvas, _blitPaint,
            targetSlot.Width, targetSlot.Height);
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
        target.Surface.Canvas.DrawRect(0, 0, target.Width, target.Height, _shaderPaint);
        _shaderPaint.Shader = null; // unref before the cached shader wrapper is reused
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

        _gr.Dispose();
    }

    private GpuTextureRef CreateSlot(int width, int height, TexturePixelFormat format, bool shared, bool temp)
    {
        SKSurface surface = SKSurface.Create(_gr, budgeted: false,
            new SKImageInfo(width, height, ToColorType(format), SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"SKSurface.Create failed for a {width}x{height} {format} texture.");

        int slotId = _freeSlots.Count > 0 ? _freeSlots.Pop() : _nextSlot++;
        _slots.Add(slotId, new TextureSlot(surface, width, height, shared, temp));

        // NativeHandle only echoes the slot id: no Skia handle ever enters the plugin contract.
        return new GpuTextureRef(slotId, slotId, width, height, format);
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

    private TextureSlot RequireSlot(GpuTextureRef texture, string parameterName)
        => _slots.TryGetValue(texture.SlotId, out TextureSlot? slot)
            ? slot
            : throw new ArgumentException($"Texture slot {texture.SlotId} is not alive.", parameterName);

    private ExternalTexture RequireExternal(GpuTextureRef texture, string parameterName)
        => _externalBySlot.TryGetValue(texture.SlotId, out ExternalTexture? external)
            ? external
            : throw new ArgumentException(
                $"Texture slot {texture.SlotId} is not a wrapped plane; call CreateExternalTexture first.", parameterName);

    // Zero-copy blit: SKSurface.Draw snapshots the source texture on the GPU, so no SKImage and no CPU pixels.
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
        source.Draw(canvas, 0, 0, paint);
        canvas.Restore();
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

        public void Dispose() => Surface.Dispose();
    }
}
