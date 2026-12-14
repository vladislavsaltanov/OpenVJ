using System.Collections.Immutable;

namespace OpenVJ.Core.Scene;

/// <summary>One declared scalar argument of a custom function node.</summary>
public sealed record CustomArg(string Name, float Default);

/// <summary>
/// Author-authored body of a custom function node: video (<c>fx.custom</c>) SkSL body fragment or control
/// (<c>ctrl.custom</c>) expression. Scalar argument values live in <see cref="SceneNode.Params"/> under
/// <c>arg0</c>..<c>arg7</c>; this record only carries code and declared names.
/// </summary>
public sealed record CustomNodeData(string Code, string InputName, IReadOnlyList<CustomArg> Args)
{
    /// <summary>[Query] Argument names in slot order.</summary>
    public string[] ArgNames()
    {
        if (Args.Count == 0)
            return [];

        string[] names = new string[Args.Count];
        for (int i = 0; i < names.Length; i++)
            names[i] = Args[i].Name;
        return names;
    }

    /// <summary>[Query] Fresh default body for a domain (video is identity passthrough; control is <c>in</c>).</summary>
    public static CustomNodeData CreateDefault(CustomNodeDomain domain)
        => domain == CustomNodeDomain.Video
            ? new CustomNodeData(string.Empty, CustomNodeRules.DefaultVideoInputName, Array.Empty<CustomArg>())
            : new CustomNodeData(CustomNodeRules.DefaultControlInputName, CustomNodeRules.DefaultControlInputName,
                Array.Empty<CustomArg>());

    internal CustomNodeData Freeze()
    {
        if (Args is ImmutableArray<CustomArg>)
            return this;

        return Args.Count == 0
            ? this with { Args = ImmutableArray<CustomArg>.Empty }
            : this with { Args = ImmutableArray.CreateRange(Args) };
    }
}

/// <summary>Which language the custom body is written in; drives identifier reservation and validation.</summary>
public enum CustomNodeDomain
{
    Video,
    Control,
}

/// <summary>
/// Identifier and metadata rules for custom function nodes, shared by the inspector validation label and the
/// preset/round-trip tests. Code-level errors (SkSL compile / expression parse) are reported separately.
/// </summary>
public static class CustomNodeRules
{
    /// <summary>Catalog effect id of the video custom node.</summary>
    public const string VideoEffectId = "fx.custom";

    /// <summary>Catalog id of the control custom node.</summary>
    public const string ControlEffectId = "ctrl.custom";

    public const int MaxArgs = 8;
    public const string DefaultVideoInputName = "In";
    public const string DefaultControlInputName = "in";

    private static readonly string[] ControlBuiltins =
    [
        "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "sqrt", "exp", "log", "log2", "log10",
        "abs", "sign", "min", "max", "clamp", "lerp", "smoothstep", "fract", "floor", "ceil", "round",
        "trunc", "pow",
    ];

    private static readonly HashSet<string> VideoReserved = BuildVideoReserved();
    private static readonly HashSet<string> ControlReserved = BuildControlReserved();

    /// <summary>[Query] Null when <paramref name="name"/> is a valid identifier, else a user-facing error.</summary>
    public static string? ValidateIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "Имя не может быть пустым.";
        char first = name[0];
        if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z') || first == '_'))
            return $"«{name}»: имя должно начинаться с латинской буквы или _.";
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                return $"«{name}»: допустимы только латинские буквы, цифры и _.";
        }

        return null;
    }

    /// <summary>[Query] Null when the node metadata is valid for <paramref name="domain"/>, else an error.</summary>
    public static string? Validate(CustomNodeData? data, CustomNodeDomain domain)
    {
        if (data is null)
            return null;

        if (data.Args.Count > MaxArgs)
            return $"Не больше {MaxArgs} аргументов.";

        HashSet<string> reserved = domain == CustomNodeDomain.Video ? VideoReserved : ControlReserved;
        string? inputError = ValidateName(data.InputName, "вход", reserved);
        if (inputError is not null)
            return inputError;

        HashSet<string> seen = new(StringComparer.Ordinal) { data.InputName };
        for (int i = 0; i < data.Args.Count; i++)
        {
            CustomArg arg = data.Args[i];
            string? argError = ValidateName(arg.Name, "аргумент", reserved);
            if (argError is not null)
                return argError;
            if (!seen.Add(arg.Name))
                return $"Имя «{arg.Name}» уже используется.";
            if (!float.IsFinite(arg.Default))
                return $"Аргумент «{arg.Name}»: значение по умолчанию должно быть числом.";
        }

        return null;
    }

    private static string? ValidateName(string? name, string role, HashSet<string> reserved)
    {
        string? identifierError = ValidateIdentifier(name);
        if (identifierError is not null)
            return identifierError;
        if (reserved.Contains(name!))
            return $"«{name}» зарезервировано ({role}) и не может быть именем.";
        return null;
    }

    /// <summary>[Query] Parameter slot id (<c>arg0</c>..<c>arg7</c>) for argument index.</summary>
    public static string SlotIdOf(int index)
        => index is >= 0 and < MaxArgs ? $"arg{index}" : throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>[Query] Argument index for a parameter slot id, -1 when the id is not an argument slot.</summary>
    public static int SlotIndexOf(string? paramId)
    {
        if (paramId is { Length: 4 } && paramId.StartsWith("arg", StringComparison.Ordinal)
            && paramId[3] is >= '0' and <= '7')
        {
            return paramId[3] - '0';
        }

        return -1;
    }

    private static HashSet<string> BuildVideoReserved()
    {
        string[] names =
        [
            "p", "main", "srcTex", "uResolution", "uTime", "Out", "input", "out", "in", "inout",
            "uniform", "shader", "const", "half", "half2", "half3", "half4",
            "float", "float2", "float3", "float4", "int", "int2", "bool",
            "true", "false", "if", "else", "for", "while", "return", "discard", "struct", "break", "continue",
        ];
        HashSet<string> set = new(names, StringComparer.Ordinal);
        for (int i = 0; i < MaxArgs; i++)
            set.Add($"arg{i}");
        return set;
    }

    private static HashSet<string> BuildControlReserved()
    {
        HashSet<string> set = new(ControlBuiltins, StringComparer.Ordinal);
        set.Add("pi");
        set.Add("e");
        set.Add("true");
        set.Add("false");
        return set;
    }
}
