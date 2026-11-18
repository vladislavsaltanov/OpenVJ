using System.Runtime.InteropServices;
using OpenVJ.Plugin.Contract;
using SkiaSharp;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Uniform-blob cache for one compiled SkSL shader. Field bytes live in a single byte[]; a frame only
/// rewrites the fields whose bytes actually changed and pushes exactly one ToShader per frame.
/// </summary>
public sealed class CompiledSkShader : ICompiledShader, IDisposable
{
    private readonly SKRuntimeEffect _effect;
    private readonly SKRuntimeEffectUniforms _uniforms;
    private readonly UniformField[] _layout;
    private readonly byte[] _blob;
    private readonly bool[] _dirty;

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
                default:
                    throw new NotSupportedException(
                        $"Field '{field.Name}' has {field.ByteSize} bytes; Phase-0 supports only Float, Vec2 and Vec3 uniforms.");
            }

            _dirty[i] = false;
        }

        return _effect.ToShader(_uniforms);
    }

    public void Dispose()
    {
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
