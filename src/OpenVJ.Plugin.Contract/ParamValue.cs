namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
/// <summary>
/// One parameter value in declaration order of <see cref="IEffect.Params"/>. The slot mapping is fixed by
/// <see cref="ParamType"/>: Float/Toggle/Enum use <see cref="X"/>; Vec2 adds Y; Vec3 adds Z; Color adds W;
/// Texture and Curve carry no uniform. One struct keeps the frame path allocation-free (no boxing per param).
/// </summary>
public readonly record struct ParamValue(float X, float Y = 0f, float Z = 0f, float W = 0f)
{
    /// <summary>Scalar form: the slots a Float/Toggle/Enum declaration consumes.</summary>
    public static ParamValue Of(float x) => new(x);

    public static implicit operator ParamValue(float x) => new(x);

    /// <summary>[Query] Number of float slots a declaration type occupies in the packed uniform block.</summary>
    public static int SlotCountOf(ParamType type) => type switch
    {
        ParamType.Vec2 => 2,
        ParamType.Vec3 => 3,
        ParamType.Color => 4,
        ParamType.Texture or ParamType.Curve or ParamType.Gradient => 0,
        _ => 1,
    };
}
