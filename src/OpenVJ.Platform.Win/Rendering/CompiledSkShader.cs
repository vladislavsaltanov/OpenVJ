using System.Runtime.InteropServices;
using OpenVJ.Plugin.Contract;
using SkiaSharp;

namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Uniform-blob cache for one compiled SkSL shader. Field bytes live in a single byte[]; a frame only
/// rewrites the fields whose bytes actually changed and pushes exactly one ToShader per frame.
/// Pass shaders additionally bind their source texture as a child shader: the children container is cached
/// per shader exactly like the uniform buffer (trap mono/SkiaSharp#3859: never rebuild it per frame).
/// </summary>
public sealed class CompiledSkShader : ICompiledShader, IDisposable
{
    /// <summary>Initial child capacity (srcTex0..srcTex3); grows dynamically if extra children are bound.</summary>
    private const int ChildCapacity = 4;

    private readonly SKRuntimeEffect _effect;
    private readonly SKRuntimeEffectUniforms _uniforms;
    private readonly UniformField[] _layout;
    private readonly byte[] _blob;
    private readonly bool[] _dirty;

    // ONE SKRuntimeEffectChildren per shader, created on the first bind. _childNames holds names already
    // validated against the effect, _boundChildren the wrapper currently registered for that slot.
    private SKRuntimeEffectChildren? _children;
    private string[] _childNames = new string[ChildCapacity];
    private SKShader?[] _boundChildren = new SKShader?[ChildCapacity];
    private int _childCount;
    private bool _hasBoundChildren;

    /// <summary>Compiles nothing yet: <paramref name="effect"/> is an already-created runtime effect.</summary>
    /// <param name="effect">Runtime effect created from the SkSL source.</param>
    /// <param name="layout">Field layout; the array is owned by this instance after the call.</param>
    public CompiledSkShader(SKRuntimeEffect effect, UniformField[] layout)
    {
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(layout);

        _effect = effect;
        _layout = layout;
        _uniforms = new SKRuntimeEffectUniforms(effect);
        _blob = new byte[BlobSize(layout)];
        _dirty = new bool[layout.Length];
        // The uniform buffer starts uninitialized, so the first Build must push every field.
        Array.Fill(_dirty, true);
    }

    /// <summary>Current uniform bytes; exposed for allocation/blob assertions in tests.</summary>
    public ReadOnlySpan<byte> Blob => _blob;

    /// <summary>True when the field holds bytes that were not pushed into the uniform buffer yet.</summary>
    public bool IsFieldDirty(string name)
    {
        int index = IndexOf(name);
        return index >= 0 && _dirty[index];
    }

    /// <summary>
    /// Writes one field. Bytes that did not change are a no-op (memcmp first), so steady-state frames
    /// never touch the blob. Only a real change marks the field dirty for the next <see cref="Build"/>.
    /// </summary>
    public void WriteField(string name, ReadOnlySpan<byte> value)
    {
        int index = IndexOf(name);
        if (index < 0)
            throw new ArgumentException($"Shader has no uniform field named '{name}'.", nameof(name));

        UniformField field = _layout[index];
        if (value.Length != field.ByteSize)
        {
            throw new ArgumentException(
                $"Field '{name}' expects {field.ByteSize} bytes but got {value.Length}.", nameof(value));
        }

        if (value.SequenceEqual(_blob.AsSpan(field.ByteOffset, field.ByteSize)))
            return;

        value.CopyTo(_blob.AsSpan(field.ByteOffset, field.ByteSize));
        _dirty[index] = true;
    }

    /// <summary>
    /// [Command] Binds one child shader (a pass's source texture). The slot name is validated against the
    /// effect exactly once; re-binding the wrapper that is already registered is a no-op, so a caller can
    /// bind every frame without touching the native container.
    /// </summary>
    public void BindChild(string name, SKShader shader)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(shader);

        int slot = IndexOfChild(name);
        if (slot < 0)
            slot = AddChildSlot(name);
        else if (ReferenceEquals(_boundChildren[slot], shader))
            return;

        _children![name] = shader;
        _boundChildren[slot] = shader;
        _hasBoundChildren = true;
    }

    /// <summary>
    /// [Query] True when the SkSL source declares a child shader with this name. The backend uses it to bind
    /// optional children (mask, history) only for the effects that actually read them.
    /// </summary>
    public bool DeclaresChild(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        SKRuntimeEffectChildren children = _children ??= new SKRuntimeEffectChildren(_effect);
        return children.Contains(name);
    }

    /// <summary>
    /// [Command] Drops every child registration (the validated names stay, so a re-bind never re-validates).
    /// Must run before the bound wrappers are disposed, otherwise the container keeps them alive.
    /// </summary>
    public void UnbindChildren()
    {
        _children?.Reset();
        Array.Clear(_boundChildren);
        _hasBoundChildren = false;
    }

    /// <summary>
    /// [Query] True when a Build would hand the children container to Skia.
    /// </summary>
    public bool HasBoundChildren => _hasBoundChildren;

    /// <summary>
    /// Copies the caller's uniform block into the cached fields, pushes only the changed fields into the
    /// cached uniforms instance and returns ONE shader for this frame. ToData() is never called here
    /// (trap mono/SkiaSharp#3859: it allocates per call).
    /// </summary>
    public SKShader Build(ReadOnlySpan<byte> uniformBlock)
    {
        for (int i = 0; i < _layout.Length; i++)
        {
            UniformField field = _layout[i];
            WriteField(field.Name, uniformBlock.Slice(field.ByteOffset, field.ByteSize));
        }

        for (int i = 0; i < _layout.Length; i++)
        {
            if (!_dirty[i])
                continue;

            UniformField field = _layout[i];
            ReadOnlySpan<byte> source = _blob.AsSpan(field.ByteOffset, field.ByteSize);

            // Scalar/vec2/vec3 uniforms need their dedicated implicit conversions: span-based values
            // register as arrays and Skia rejects the type mismatch.
            switch (field.ByteSize)
            {
                case sizeof(float):
                    _uniforms[field.Name] = MemoryMarshal.Read<float>(source);
                    break;
                case 2 * sizeof(float):
                    _uniforms[field.Name] = new SKPoint(
                        MemoryMarshal.Read<float>(source),
                        MemoryMarshal.Read<float>(source[sizeof(float)..]));
                    break;
                case 3 * sizeof(float):
                    _uniforms[field.Name] = new SKPoint3(
                        MemoryMarshal.Read<float>(source),
                        MemoryMarshal.Read<float>(source[sizeof(float)..]),
                        MemoryMarshal.Read<float>(source[(2 * sizeof(float))..]));
                    break;
                case 4 * sizeof(float):
                    _uniforms[field.Name] = new SKColorF(
                        MemoryMarshal.Read<float>(source),
                        MemoryMarshal.Read<float>(source[sizeof(float)..]),
                        MemoryMarshal.Read<float>(source[(2 * sizeof(float))..]),
                        MemoryMarshal.Read<float>(source[(3 * sizeof(float))..]));
                    break;
                default:
                    if (field.ByteSize > 4 * sizeof(float) && field.ByteSize % sizeof(float) == 0)
                    {
                        _uniforms[field.Name] = MemoryMarshal.Cast<byte, float>(source);
                        break;
                    }
                    throw new NotSupportedException(
                        $"Field '{field.Name}' has {field.ByteSize} bytes; only float/vector/array uniforms aligned to 4 bytes are supported.");
            }

            _dirty[i] = false;
        }

        // Children overload only when a pass bound its source texture: the generator path never sees it.
        return _hasBoundChildren
            ? _effect.ToShader(_uniforms, _children!)
            : _effect.ToShader(_uniforms);
    }

    public void Dispose()
    {
        _children?.Dispose();
        _uniforms.Dispose();
        _effect.Dispose();
    }

    private int IndexOf(string name)
    {
        for (int i = 0; i < _layout.Length; i++)
        {
            if (string.Equals(_layout[i].Name, name, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private int IndexOfChild(string name)
    {
        for (int i = 0; i < _childCount; i++)
        {
            if (string.Equals(_childNames[i], name, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Reserves a child slot and proves the name exists in the SkSL source (SKRuntimeEffectChildren.Contains
    /// reads the effect's declared children). One native lookup per shader lifetime, never per frame.
    /// </summary>
    private int AddChildSlot(string name)
    {
        SKRuntimeEffectChildren children = _children ??= new SKRuntimeEffectChildren(_effect);
        if (!children.Contains(name))
            throw new ArgumentException($"Shader has no child shader named '{name}'.", nameof(name));

        if (_childCount == _childNames.Length)
        {
            Array.Resize(ref _childNames, _childCount * 2);
            Array.Resize(ref _boundChildren, _childCount * 2);
        }

        _childNames[_childCount] = name;
        return _childCount++;
    }

    private static int BlobSize(UniformField[] layout)
    {
        int size = 0;
        foreach (UniformField field in layout)
        {
            if (field.ByteOffset < 0 || field.ByteSize <= 0)
                throw new ArgumentException($"Field '{field.Name}' has an invalid offset/size.", nameof(layout));

            size = Math.Max(size, field.ByteOffset + field.ByteSize);
        }

        return size;
    }

}
