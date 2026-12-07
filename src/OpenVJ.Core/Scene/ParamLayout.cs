using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Frame-path view of one effect's declarations. Defaults are converted, ranges normalised and auto-driven
/// params classified once, when the scene is applied, so <see cref="Resolve"/> is a straight loop with no
/// boxing, no type switch and no allocation — the scheduler calls it once per node per frame.
/// </summary>
public sealed class ParamLayout
{
    private enum AutoDrive : byte
    {
        None,
        Time,
        Frame,
    }

    private readonly ParamValue[] _defaults;
    private readonly ParamType[] _types;
    private readonly float[] _min;
    private readonly float[] _max;
    private readonly string[] _ids;
    private readonly AutoDrive[] _auto;
    private readonly int[] _slotBase;

    public ParamLayout(IReadOnlyList<EffectParam> declarations)
    {
        ArgumentNullException.ThrowIfNull(declarations);

        int count = declarations.Count;
        _defaults = new ParamValue[count];
        _types = new ParamType[count];
        _min = new float[count];
        _max = new float[count];
        _ids = new string[count];
        _auto = new AutoDrive[count];
        _slotBase = new int[count];
        int slot = 0;

        for (int i = 0; i < count; i++)
        {
            EffectParam declaration = declarations[i];
            _ids[i] = declaration.Id ?? string.Empty;
            _types[i] = declaration.Type;
            _slotBase[i] = slot;
            slot += ParamValue.SlotCountOf(declaration.Type);
            _defaults[i] = ToParamValue(declaration.Default);
            // A misdeclared range would make Math.Clamp throw on the frame path, so normalise it here.
            _min[i] = MathF.Min(declaration.Min, declaration.Max);
            _max[i] = MathF.Max(declaration.Min, declaration.Max);
            _auto[i] = declaration.AutoDriven ? AutoDriveOf(_ids[i]) : AutoDrive.None;
        }
    }

    /// <summary>Number of values the instance receives, i.e. the declaration count.</summary>
    public int Count => _defaults.Length;

    /// <summary>[Query] Per-node buffer for <see cref="Resolve"/>: allocated once per scene change, reused every frame.</summary>
    public ParamValue[] CreateBuffer() => new ParamValue[Count];

    /// <summary>
    /// [Query] Fills <paramref name="destination"/> in declaration order: declared default, then the node's own
    /// value, then the clamp, then the engine-written auto-driven slots. Texture and Curve declarations carry no
    /// uniform slot and resolve to zero.
    /// </summary>
    public void Resolve(IReadOnlyDictionary<string, ParamValue>? overrides, in FrameContext ctx,
        Span<ParamValue> destination)
    {
        if (destination.Length < Count)
            throw new ArgumentException("the destination buffer is shorter than the declaration list",
                nameof(destination));

        for (int i = 0; i < Count; i++)
        {
            ParamValue value = _defaults[i];
            if (overrides is not null && overrides.TryGetValue(_ids[i], out ParamValue stored))
                value = stored;

            value = Clamp(value, _types[i], _min[i], _max[i]);

            switch (_auto[i])
            {
                case AutoDrive.Time:
                    value = ParamValue.Of((float)ctx.TimeSeconds);
                    break;
                case AutoDrive.Frame:
                    value = ParamValue.Of((float)ctx.FrameIndex);
                    break;
            }

            destination[i] = value;
        }
    }

    /// <summary>
    /// [Query] Everything a modulator or a preset editor needs about one declaration: its uniform slot base, its
    /// width and its declared range. Index-addressed; callers resolve ids through <see cref="IndexOf"/> once, when
    /// a bank loads, not on the frame path. Throws on an out-of-range index: only editor and preset code calls it.
    /// </summary>
    public ParamDescriptor Describe(int index)
    {
        if ((uint)index >= (uint)_defaults.Length)
            throw new ArgumentOutOfRangeException(nameof(index));

        return new ParamDescriptor(index, _ids[index], _types[index], _slotBase[index],
            ParamValue.SlotCountOf(_types[index]), _min[index], _max[index]);
    }

    /// <summary>[Query] Declaration index of <paramref name="paramId"/>, or -1 when the effect declares none.</summary>
    public int IndexOf(string paramId)
    {
        if (string.IsNullOrEmpty(paramId))
            return -1;

        for (int i = 0; i < _ids.Length; i++)
        {
            if (string.Equals(_ids[i], paramId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>[Query] Clamps every component of a value to the declaration's range, the same rule <see cref="Resolve"/> applies.</summary>
    public ParamValue ClampTo(int index, ParamValue value)
    {
        if ((uint)index >= (uint)_defaults.Length)
            throw new ArgumentOutOfRangeException(nameof(index));

        return Clamp(value, _types[index], _min[index], _max[index]);
    }

    /// <summary>[Query] Converts a declaration default (scalar or float array) into packed slots.</summary>
    public static ParamValue ToParamValue(object? defaultValue) => defaultValue switch
    {
        null => default,
        ParamValue packed => packed,
        float scalar => ParamValue.Of(scalar),
        double scalar => ParamValue.Of((float)scalar),
        int scalar => ParamValue.Of(scalar),
        bool toggle => ParamValue.Of(toggle ? 1f : 0f),
        float[] array => FromArray(array),
        IReadOnlyList<float> array => FromArray(array),
        _ => default,
    };

    private static AutoDrive AutoDriveOf(string id) => id switch
    {
        "uTime" => AutoDrive.Time,
        "uFrame" => AutoDrive.Frame,
        // Any other id stays at its declared value: the engine only knows these two clocks.
        _ => AutoDrive.None,
    };

    private static ParamValue FromArray(IReadOnlyList<float> values) => values.Count switch
    {
        0 => default,
        1 => ParamValue.Of(values[0]),
        2 => new ParamValue(values[0], values[1]),
        3 => new ParamValue(values[0], values[1], values[2]),
        _ => new ParamValue(values[0], values[1], values[2], values[3]),
    };

    private static ParamValue Clamp(ParamValue value, ParamType type, float min, float max) => type switch
    {
        ParamType.Vec2 => new ParamValue(ClampFinite(value.X, min, max), ClampFinite(value.Y, min, max)),
        ParamType.Vec3 => new ParamValue(
            ClampFinite(value.X, min, max), ClampFinite(value.Y, min, max), ClampFinite(value.Z, min, max)),
        ParamType.Color => new ParamValue(
            ClampFinite(value.X, min, max), ClampFinite(value.Y, min, max),
            ClampFinite(value.Z, min, max), ClampFinite(value.W, min, max)),
        ParamType.Texture or ParamType.Curve or ParamType.Gradient => default,
        _ => ParamValue.Of(ClampFinite(value.X, min, max)),
    };

    private static float ClampFinite(float value, float min, float max)
        => float.IsFinite(value) ? Math.Clamp(value, min, max) : min;
}
