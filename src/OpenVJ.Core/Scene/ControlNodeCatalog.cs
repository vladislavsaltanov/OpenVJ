using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>Port declaration on a control-domain node.</summary>
public sealed record ControlPortDescriptor(string Id, string Title, PortKind Kind);

/// <summary>Per-step signal processing operation inside <c>ctrl.combine</c>.</summary>
public enum CombineStepOp
{
    Multiply = 0,
    Add = 1,
    Subtract = 2,
    Divide = 3,
    Smooth = 4,
    Clamp = 5,
    Invert = 6,
    Gate = 7,
}

/// <summary>Authoritative metadata descriptor for one modular control node type (TZ §4).</summary>
public sealed class ControlNodeDescriptor
{
    internal ControlNodeDescriptor(
        string id,
        string title,
        NodeKind kind,
        ControlPortDescriptor[] inputs,
        ControlPortDescriptor[] outputs,
        EffectParam[] parameters,
        IReadOnlyDictionary<string, string[]> enumLabels)
    {
        Id = id;
        Title = title;
        Kind = kind;
        Inputs = inputs;
        Outputs = outputs;
        Params = parameters;
        EnumLabels = enumLabels;
    }

    public string Id { get; }

    public string Title { get; }

    public NodeKind Kind { get; }

    public IReadOnlyList<ControlPortDescriptor> Inputs { get; }

    public IReadOnlyList<ControlPortDescriptor> Outputs { get; }

    public IReadOnlyList<EffectParam> Params { get; }

    public IReadOnlyDictionary<string, string[]> EnumLabels { get; }

    /// <summary>[Query] Input port matching <paramref name="portId"/>, or null when the id names a parameter or nothing.</summary>
    public ControlPortDescriptor? FindInput(string portId)
    {
        for (int i = 0; i < Inputs.Count; i++)
        {
            if (string.Equals(Inputs[i].Id, portId, StringComparison.Ordinal))
                return Inputs[i];
        }

        return null;
    }

    /// <summary>[Query] Output port matching <paramref name="portId"/>, or null when unknown.</summary>
    public ControlPortDescriptor? FindOutput(string portId)
    {
        for (int i = 0; i < Outputs.Count; i++)
        {
            if (string.Equals(Outputs[i].Id, portId, StringComparison.Ordinal))
                return Outputs[i];
        }

        return null;
    }
}

/// <summary>
/// Single source of truth for the built-in modular control nodes (TZ §4). Shared by <see cref="SceneGraph"/>
/// validation, the zero-alloc evaluator in <c>OpenVJ.Control</c>, preset migration, and the UI inspector.
/// </summary>
public static class ControlNodeCatalog
{
    public const string AudioInId = "ctrl.audio_in";
    public const string AudioExtractId = "ctrl.audio_extract";
    public const string AudioReactId = "ctrl.audio_react";
    public const string SineId = "ctrl.sine";
    public const string RandomId = "ctrl.random";
    public const string MidiInId = "ctrl.midi_in";
    public const string ValueId = "ctrl.value";
    public const string BeatId = "ctrl.beat";
    public const string MathAddId = "ctrl.math.add";
    public const string MathSubId = "ctrl.math.sub";
    public const string MathMulId = "ctrl.math.mul";
    public const string MathDivId = "ctrl.math.div";
    public const string MathId = "ctrl.math";
    public const string MixId = "ctrl.mix";
    public const string SmoothId = "ctrl.smooth";
    public const string GateId = "ctrl.gate";
    public const string SwitchId = "ctrl.switch";
    public const string CombineId = "ctrl.combine";

    private static readonly ControlNodeDescriptor[] AllDescriptors = BuildCatalog();
    private static readonly Dictionary<string, ControlNodeDescriptor> ById = BuildLookup(AllDescriptors);

    /// <summary>Audio control outputs exposed on video <see cref="NodeKind.Source"/> nodes.</summary>
    public static IReadOnlyList<ControlPortDescriptor> SourceAudioOutputs { get; } =
    [
        new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum),
        new ControlPortDescriptor("level", "Уровень", PortKind.Scalar),
    ];

    /// <summary>Virtual control descriptor backing <see cref="NodeKind.Source"/> audio outputs.</summary>
    public static ControlNodeDescriptor SourceAudioDescriptor { get; } = new(
        "__source_audio__",
        "Аудио источника",
        NodeKind.Source,
        inputs: [],
        outputs: [.. SourceAudioOutputs],
        parameters: [],
        enumLabels: new Dictionary<string, string[]>(0));

    /// <summary>Audio input pin exposed on <see cref="NodeKind.Output"/> nodes.</summary>
    public static IReadOnlyList<ControlPortDescriptor> OutputAudioInputs { get; } =
    [
        new ControlPortDescriptor("spectrum", "Аудио", PortKind.Spectrum),
    ];

    /// <summary>Virtual descriptor exposing the audio input port on <see cref="NodeKind.Output"/> nodes.</summary>
    public static ControlNodeDescriptor OutputAudioDescriptor { get; } = new(
        "__output_audio__",
        "Выход (аудио)",
        NodeKind.Output,
        inputs: [.. OutputAudioInputs],
        outputs: [],
        parameters: [],
        enumLabels: new Dictionary<string, string[]>(0));

    /// <summary>[Query] All built-in modular control nodes in menu order.</summary>
    public static IReadOnlyList<ControlNodeDescriptor> All => AllDescriptors;

    /// <summary>[Query] True for video nodes that expose audio control outputs (<c>NodeKind.Source</c> and <c>gen.video_loop</c>).</summary>
    public static bool IsVideoAudioProducer(SceneNode node)
        => node.Kind == NodeKind.Source
            || (node.Kind == NodeKind.Effect && string.Equals(node.EffectId, AssetPathKey.VideoLoopEffectId, StringComparison.Ordinal));

    /// <summary>[Query] Resolves a control descriptor for a control node, a video/source audio producer, or an Output audio consumer.</summary>
    public static bool TryGetForNode(SceneNode node, out ControlNodeDescriptor descriptor)
    {
        if (IsVideoAudioProducer(node))
        {
            descriptor = SourceAudioDescriptor;
            return true;
        }

        if (node.Kind == NodeKind.Output)
        {
            descriptor = OutputAudioDescriptor;
            return true;
        }

        if (node.Kind.IsControl())
            return TryGet(node.EffectId, out descriptor);

        descriptor = null!;
        return false;
    }

    /// <summary>[Query] Resolves a control node descriptor by <c>EffectId</c>.</summary>
    public static bool TryGet(string effectId, out ControlNodeDescriptor descriptor)
    {
        if (string.IsNullOrEmpty(effectId))
        {
            descriptor = null!;
            return false;
        }

        return ById.TryGetValue(effectId, out descriptor!);
    }

    /// <summary>[Query] Default parameter overrides map for a newly created control node.</summary>
    public static IReadOnlyDictionary<string, ParamValue> DefaultParamsFor(string effectId)
    {
        if (!TryGet(effectId, out ControlNodeDescriptor descriptor) || descriptor.Params.Count == 0)
            return SceneNode.EmptyParams;

        Dictionary<string, ParamValue> defaults = new(descriptor.Params.Count, StringComparer.Ordinal);
        for (int i = 0; i < descriptor.Params.Count; i++)
        {
            EffectParam param = descriptor.Params[i];
            defaults[param.Id] = ParamLayout.ToParamValue(param.Default);
        }

        return defaults;
    }

    /// <summary>[Query] True when <paramref name="fromKind"/> can legally feed <paramref name="toKind"/>.</summary>
    public static bool ArePortsCompatible(PortKind fromKind, PortKind toKind)
    {
        if (fromKind == PortKind.Video || toKind == PortKind.Video)
            return fromKind == PortKind.Video && toKind == PortKind.Video;
        if (fromKind == PortKind.Spectrum || toKind == PortKind.Spectrum)
            return fromKind == PortKind.Spectrum && toKind == PortKind.Spectrum;

        // Scalar and Trigger share the numeric signal bus (Trigger is 0/1; Scalar thresholds cleanly).
        return true;
    }

    private static Dictionary<string, ControlNodeDescriptor> BuildLookup(ControlNodeDescriptor[] items)
    {
        Dictionary<string, ControlNodeDescriptor> map = new(items.Length, StringComparer.Ordinal);
        for (int i = 0; i < items.Length; i++)
            map[items[i].Id] = items[i];
        return map;
    }

    private static ControlNodeDescriptor[] BuildCatalog()
    {
        return
        [
            new ControlNodeDescriptor(
                AudioInId,
                "Аудио вход (ОС)",
                NodeKind.ControlSource,
                inputs: [],
                outputs:
                [
                    new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum),
                    new ControlPortDescriptor("level", "Уровень", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("sourceMode", ParamType.Enum, "Источник", 0, 0f, 2f, 1f),
                    new EffectParam("gain", ParamType.Float, "Усиление", 1f, 0f, 4f, 0.05f),
                    new EffectParam("smooth", ParamType.Float, "Сглаживание", 0.25f, 0f, 0.95f, 0.01f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["sourceMode"] = ["Loopback (ОС)", "Процесс", "Микрофон / вход"],
                }),

            new ControlNodeDescriptor(
                AudioExtractId,
                "Извлечь аудио",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("spectrum", "Источник / Спектр", PortKind.Spectrum),
                ],
                outputs:
                [
                    new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum),
                    new ControlPortDescriptor("level", "Уровень", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("sourceMode", ParamType.Enum, "Источник", 0, 0f, 3f, 1f),
                    new EffectParam("gain", ParamType.Float, "Усиление", 1f, 0f, 4f, 0.05f),
                    new EffectParam("smooth", ParamType.Float, "Сглаживание", 0.25f, 0f, 0.95f, 0.01f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["sourceMode"] = ["Из ноды", "Loopback (ОС)", "Процесс", "Микрофон / камера"],
                }),

            new ControlNodeDescriptor(
                AudioReactId,
                "Аудио реакция",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum),
                ],
                outputs:
                [
                    new ControlPortDescriptor("envelope", "Огибающая", PortKind.Scalar),
                    new ControlPortDescriptor("trigger", "Бит", PortKind.Trigger),
                ],
                parameters:
                [
                    new EffectParam("band", ParamType.Enum, "Полоса", 2, 0f, 4f, 1f),
                    new EffectParam("threshold", ParamType.Float, "Порог", 0.15f, 0f, 0.95f, 0.01f),
                    new EffectParam("attackMs", ParamType.Float, "Атака (мс)", 10f, 1f, 100f, 1f),
                    new EffectParam("releaseMs", ParamType.Float, "Спад (мс)", 180f, 20f, 1000f, 5f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["band"] = ["All", "Sub", "Bass", "Mid", "High"],
                }),

            new ControlNodeDescriptor(
                SineId,
                "Синус / LFO",
                NodeKind.ControlSource,
                inputs:
                [
                    new ControlPortDescriptor("rateMod", "Частота", PortKind.Scalar),
                    new ControlPortDescriptor("reset", "Сброс", PortKind.Trigger),
                ],
                outputs:
                [
                    new ControlPortDescriptor("value", "Значение", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("shape", ParamType.Enum, "Форма", 0, 0f, 4f, 1f),
                    new EffectParam("rateHz", ParamType.Float, "Частота", 0.5f, 0.05f, 16f, 0.05f),
                    new EffectParam("tempoSynced", ParamType.Toggle, "Sync BPM", true),
                    new EffectParam("phase", ParamType.Float, "Фаза", 0f, 0f, 1f, 0.01f),
                    new EffectParam("bipolar", ParamType.Toggle, "Bipolar (-1..1)", false),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["shape"] = ["Sine", "Triangle", "Saw", "Square", "Noise"],
                }),

            new ControlNodeDescriptor(
                RandomId,
                "Шум / Random",
                NodeKind.ControlSource,
                inputs:
                [
                    new ControlPortDescriptor("clock", "Клок", PortKind.Trigger),
                ],
                outputs:
                [
                    new ControlPortDescriptor("value", "Значение", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 2f, 1f),
                    new EffectParam("rateHz", ParamType.Float, "Частота", 1f, 0.05f, 16f, 0.05f),
                    new EffectParam("tempoSynced", ParamType.Toggle, "Sync BPM", false),
                    new EffectParam("seed", ParamType.Float, "Seed", 1f, 0f, 999f, 1f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Hold", "Smooth", "Trigger"],
                }),

            new ControlNodeDescriptor(
                MidiInId,
                "MIDI вход",
                NodeKind.ControlSource,
                inputs: [],
                outputs:
                [
                    new ControlPortDescriptor("value", "Значение", PortKind.Scalar),
                    new ControlPortDescriptor("gate", "Gate", PortKind.Trigger),
                ],
                parameters:
                [
                    new EffectParam("channel", ParamType.Float, "Канал (0=Все)", 0f, 0f, 15f, 1f),
                    new EffectParam("controller", ParamType.Float, "CC / Нота", 74f, 0f, 127f, 1f),
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 4f, 1f),
                    new EffectParam("softTakeover", ParamType.Toggle, "Soft-Takeover", true),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Continuous", "NoteGate", "NoteVelocity", "Toggle", "Trigger"],
                }),

            new ControlNodeDescriptor(
                ValueId,
                "Константа / Value",
                NodeKind.ControlSource,
                inputs: [],
                outputs:
                [
                    new ControlPortDescriptor("out", "Значение", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("value", ParamType.Float, "Значение", 0.5f, -4f, 4f, 0.01f),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                BeatId,
                "Бит-клок / Beat",
                NodeKind.ControlSource,
                inputs: [],
                outputs:
                [
                    new ControlPortDescriptor("beat", "Бит", PortKind.Trigger),
                    new ControlPortDescriptor("beatPhase", "Фаза бита", PortKind.Scalar),
                    new ControlPortDescriptor("barPhase", "Фаза такта", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("divider", ParamType.Enum, "Делитель", 2, 0f, 6f, 1f),
                    new EffectParam("offset", ParamType.Float, "Сдвиг", 0f, -1f, 1f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["divider"] = ["1/4", "1/2", "1", "2", "4", "8", "16"],
                }),

            new ControlNodeDescriptor(
                MathAddId,
                "Математика: Сложение",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("a", "A", PortKind.Scalar),
                    new ControlPortDescriptor("b", "B", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 0f, -4f, 4f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                MathSubId,
                "Математика: Вычитание",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("a", "A", PortKind.Scalar),
                    new ControlPortDescriptor("b", "B", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 0f, -4f, 4f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                MathMulId,
                "Математика: Умножение",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("a", "A", PortKind.Scalar),
                    new ControlPortDescriptor("b", "B", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 1f, -4f, 4f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                MathDivId,
                "Математика: Деление",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("a", "A", PortKind.Scalar),
                    new ControlPortDescriptor("b", "B", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 1f, -4f, 4f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                MathId,
                "Математика",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("a", "A", PortKind.Scalar),
                    new ControlPortDescriptor("b", "B", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("op", ParamType.Enum, "Операция", 0, 0f, 7f, 1f),
                    new EffectParam("inMin", ParamType.Float, "In Min", 0f, -4f, 4f, 0.05f),
                    new EffectParam("inMax", ParamType.Float, "In Max", 1f, -4f, 4f, 0.05f),
                    new EffectParam("outMin", ParamType.Float, "Out Min", 0f, -4f, 4f, 0.05f),
                    new EffectParam("outMax", ParamType.Float, "Out Max", 1f, -4f, 4f, 0.05f),
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 1f, -4f, 4f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["op"] = ["Multiply", "Add", "Subtract", "Min", "Max", "Remap", "Invert", "Clamp"],
                }),

            new ControlNodeDescriptor(
                MixId,
                "Смеситель сигналов",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in0", "In 1", PortKind.Scalar),
                    new ControlPortDescriptor("in1", "In 2", PortKind.Scalar),
                    new ControlPortDescriptor("in2", "In 3", PortKind.Scalar),
                    new ControlPortDescriptor("in3", "In 4", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 3f, 1f),
                    new EffectParam("weight0", ParamType.Float, "Вес 1", 1f, -2f, 2f, 0.05f),
                    new EffectParam("weight1", ParamType.Float, "Вес 2", 1f, -2f, 2f, 0.05f),
                    new EffectParam("weight2", ParamType.Float, "Вес 3", 1f, -2f, 2f, 0.05f),
                    new EffectParam("weight3", ParamType.Float, "Вес 4", 1f, -2f, 2f, 0.05f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Sum", "Average", "Multiply", "Select"],
                }),

            new ControlNodeDescriptor(
                SmoothId,
                "Сглаживание / Smooth",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in", "Вход", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("attackMs", ParamType.Float, "Атака (мс)", 40f, 0f, 2000f, 5f),
                    new EffectParam("releaseMs", ParamType.Float, "Спад (мс)", 180f, 0f, 2000f, 5f),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                GateId,
                "Компаратор / Gate",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in", "Вход", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("gate", "Gate", PortKind.Trigger),
                    new ControlPortDescriptor("trigger", "Триггер", PortKind.Trigger),
                ],
                parameters:
                [
                    new EffectParam("threshold", ParamType.Float, "Порог", 0.5f, 0f, 1f, 0.01f),
                    new EffectParam("hysteresis", ParamType.Float, "Гистерезис", 0.05f, 0f, 0.4f, 0.01f),
                    new EffectParam("invert", ParamType.Toggle, "Инверсия", false),
                ],
                enumLabels: new Dictionary<string, string[]>(0)),

            new ControlNodeDescriptor(
                SwitchId,
                "Переключатель / Switch",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("a", "A", PortKind.Scalar),
                    new ControlPortDescriptor("b", "B", PortKind.Scalar),
                    new ControlPortDescriptor("select", "Выбор", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 1f, 1f),
                    new EffectParam("state", ParamType.Toggle, "Выбрать B", false),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Gate (>=0.5 -> B)", "Toggle (триггер)"],
                }),

            new ControlNodeDescriptor(
                CombineId,
                "Комбайн сигналов",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in0", "Вход 1", PortKind.Scalar),
                    new ControlPortDescriptor("in1", "Вход 2", PortKind.Scalar),
                    new ControlPortDescriptor("in2", "Вход 3", PortKind.Scalar),
                    new ControlPortDescriptor("in3", "Вход 4", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                    new ControlPortDescriptor("gate", "Gate", PortKind.Trigger),
                ],
                parameters:
                [
                    new EffectParam("op", ParamType.Enum, "Режим входов", 0, 0f, 5f, 1f),
                    new EffectParam("stepCount", ParamType.Float, "Шаги", 0f, 0f, 6f, 1f),
                    new EffectParam("step0", ParamType.Color, "Шаг 1", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f),
                    new EffectParam("step1", ParamType.Color, "Шаг 2", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f),
                    new EffectParam("step2", ParamType.Color, "Шаг 3", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f),
                    new EffectParam("step3", ParamType.Color, "Шаг 4", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f),
                    new EffectParam("step4", ParamType.Color, "Шаг 5", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f),
                    new EffectParam("step5", ParamType.Color, "Шаг 6", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["op"] = ["Sum", "Average", "Multiply", "Min", "Max", "Subtract (1-2)"],
                }),
        ];
    }
}
