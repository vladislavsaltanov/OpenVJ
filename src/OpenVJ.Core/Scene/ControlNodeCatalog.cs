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
        IReadOnlyDictionary<string, string[]> enumLabels,
        string description = "",
        CustomNodeData? custom = null)
    {
        Id = id;
        Title = title;
        Kind = kind;
        Inputs = inputs;
        Outputs = outputs;
        Params = parameters;
        EnumLabels = enumLabels;
        Description = description;
        Custom = custom;
    }

    public string Id { get; }

    public string Title { get; }

    /// <summary>One-line explanation the palette and the node card tooltip show; empty means "not declared".</summary>
    public string Description { get; }

    /// <summary>Per-instance author data for <c>ctrl.custom</c>; null for built-in nodes.</summary>
    public CustomNodeData? Custom { get; }

    internal ControlNodeDescriptor WithCustom(CustomNodeData? custom)
        => new(Id, Title, Kind, [.. Inputs], [.. Outputs], [.. Params], EnumLabels, Description, custom);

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
    public const string AudioFileId = "ctrl.audio_file";
    public const string AudioReactId = "ctrl.audio_react";
    public const string BeatReactId = "ctrl.beat_react";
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
    public const string CustomId = "ctrl.custom";
    public const string CompareId = "ctrl.compare";
    public const string AndId = "ctrl.and";
    public const string OrId = "ctrl.or";
    public const string NotId = "ctrl.not";
    public const string BranchId = "ctrl.branch";
    public const string IsNaNId = "ctrl.is_nan";
    public const string IsInfiniteId = "ctrl.is_infinite";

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
        {
            if (string.Equals(node.EffectId, CustomId, StringComparison.Ordinal)
                && node.Custom is { } custom
                && TryGet(effectId: node.EffectId, out ControlNodeDescriptor baseDescriptor))
            {
                descriptor = baseDescriptor.WithCustom(custom);
                return true;
            }

            return TryGet(node.EffectId, out descriptor);
        }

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
                    new EffectParam("sourceMode", ParamType.Enum, "Источник", 0, 0f, 2f, 1f,
                        Description: "Откуда брать звук: Loopback (ОС), Процесс, Микрофон / вход."),
                    new EffectParam("gain", ParamType.Float, "Усиление", 1f, 0f, 4f, 0.05f,
                        Description: "Усиление входного сигнала."),
                    new EffectParam("smooth", ParamType.Float, "Сглаживание", 0.25f, 0f, 0.95f, 0.01f,
                        Description: "Сглаживание уровня: 0 — мгновенный отклик."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["sourceMode"] = ["Loopback (ОС)", "Процесс", "Микрофон / вход"],
                },
                description: "Захватывает звук системы или устройства и отдаёт спектр и уровень; подключите «Спектр» к входу «Аудио» у «Выхода», чтобы звук шёл в запись и на выход."),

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
                    new EffectParam("sourceMode", ParamType.Enum, "Источник", 0, 0f, 3f, 1f,
                        Description: "Источник звука: из ноды, Loopback (ОС), Процесс, Микрофон / камера."),
                    new EffectParam("gain", ParamType.Float, "Усиление", 1f, 0f, 4f, 0.05f,
                        Description: "Усиление входного сигнала."),
                    new EffectParam("smooth", ParamType.Float, "Сглаживание", 0.25f, 0f, 0.95f, 0.01f,
                        Description: "Сглаживание уровня: 0 — мгновенный отклик."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["sourceMode"] = ["Из ноды", "Loopback (ОС)", "Процесс", "Микрофон / камера"],
                },
                description: "Берёт звук из подключённой ноды или напрямую из системы."),

            new ControlNodeDescriptor(
                AudioFileId,
                "Аудиофайл",
                NodeKind.ControlSource,
                inputs: [],
                outputs:
                [
                    new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum),
                    new ControlPortDescriptor("level", "Уровень", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("play", ParamType.Toggle, "Воспроизведение", true,
                        Description: "Проигрывать файл; выкл — пауза."),
                    new EffectParam("loop", ParamType.Toggle, "Повтор", true,
                        Description: "Повторять файл с начала после конца."),
                    new EffectParam("volume", ParamType.Float, "Громкость", 1f, 0f, 2f, 0.05f,
                        Description: "Громкость файла для выхода и анализа (0 — тишина)."),
                    new EffectParam("startSec", ParamType.Float, "Смещение (с)", 0f, 0f, 3600f, 0.1f,
                        Description: "С какой секунды начинать и куда возвращаться при повторе."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Импортирует аудиофайл (mp3/wav/m4a/flac), проигрывает его с повтором, громкостью и смещением и отдаёт спектр и уровень; в инспекторе есть таймлайн с перемоткой и пауза/продолжить. Подключите спектр к Output для звука на выход."),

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
                    new ControlPortDescriptor("level", "Уровень", PortKind.Scalar),
                    new ControlPortDescriptor("gate", "Гейт", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("band", ParamType.Enum, "Полоса", 2, 0f, 4f, 1f,
                        Description: "Полоса спектра: All, Sub, Bass, Mid, High."),
                    new EffectParam("threshold", ParamType.Float, "Порог", 0.15f, 0f, 0.95f, 0.01f,
                        Description: "Порог срабатывания по абсолютному уровню 0..1: 0 — −48 дБ, 1 — 0 dBFS."),
                    new EffectParam("attackMs", ParamType.Float, "Атака (мс)", 10f, 1f, 100f, 1f,
                        Description: "Как быстро растёт огибающая (мс)."),
                    new EffectParam("releaseMs", ParamType.Float, "Спад (мс)", 180f, 20f, 1000f, 5f,
                        Description: "Как быстро спадает огибающая (мс)."),
                    new EffectParam("sourceMode", ParamType.Enum, "Источник", 0, 0f, 3f, 1f,
                        Description: "Откуда брать звук: из входа (кабель), Loopback (ОС), Процесс, Микрофон / вход."),
                    new EffectParam("gain", ParamType.Float, "Усиление", 1f, 0f, 4f, 0.05f,
                        Description: "Дополнительное усиление уровня перед порогом (умножает уровень 0..1 на 0..4)."),
                    new EffectParam("rangeMode", ParamType.Toggle, "Диапазон частот", false,
                        Description: "Использовать выбранный на спектре диапазон частот вместо полосы."),
                    new EffectParam("freqLow", ParamType.Float, "Нижняя частота", 0f, 0f, 1f, 0.005f,
                        Description: "Нижняя граница диапазона на лог-шкале 20 Гц – 16 кГц (0..1)."),
                    new EffectParam("freqHigh", ParamType.Float, "Верхняя частота", 1f, 0f, 1f, 0.005f,
                        Description: "Верхняя граница диапазона на лог-шкале 20 Гц – 16 кГц (0..1)."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["band"] = ["All", "Sub", "Bass", "Mid", "High"],
                    ["sourceMode"] = ["Из входа", "Loopback (ОС)", "Процесс", "Микрофон / вход"],
                },
                description: "Превращает звук в огибающую, импульс, уровень, гейт и триггер; при подключённом кабеле всегда берёт звук из входа, а диапазон частот выбирается на спектре."),

            new ControlNodeDescriptor(
                BeatReactId,
                "Бит-детект",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("spectrum", "Спектр", PortKind.Spectrum),
                ],
                outputs:
                [
                    new ControlPortDescriptor("beat", "Бит", PortKind.Trigger),
                    new ControlPortDescriptor("pulse", "Импульс", PortKind.Scalar),
                    new ControlPortDescriptor("phase", "Фаза бита", PortKind.Scalar),
                    new ControlPortDescriptor("tempo", "Темп (0..1)", PortKind.Scalar),
                    new ControlPortDescriptor("confidence", "Уверенность", PortKind.Scalar),
                ],
                parameters:
                [
                    new EffectParam("sourceMode", ParamType.Enum, "Источник", 0, 0f, 4f, 1f,
                        Description: "Откуда брать звук: авто (вход или системный звук), Loopback, Процесс, Микрофон / вход, только вход."),
                    new EffectParam("sensitivity", ParamType.Float, "Чувствительность", 0.6f, 0f, 1f, 0.01f,
                        Description: "Порог силы удара: ниже — реагирует на более слабые биты."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["sourceMode"] = ["Авто (вход / ОС)", "Loopback (ОС)", "Процесс", "Микрофон / вход", "Из входа"],
                },
                description: "Находит бит в звуке по спектральному потоку: триггер на каждый бит, затухающий импульс, фазу, нормализованный темп (60..200 BPM → 0..1) и уверенность; при подключённом кабеле всегда берёт звук из входа."),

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
                    new EffectParam("shape", ParamType.Enum, "Форма", 0, 0f, 4f, 1f,
                        Description: "Форма волны."),
                    new EffectParam("rateHz", ParamType.Float, "Частота", 0.5f, 0.05f, 16f, 0.05f,
                        Description: "Частота в герцах, когда Sync BPM выключен."),
                    new EffectParam("tempoSynced", ParamType.Toggle, "Sync BPM", true,
                        Description: "Синхронизировать частоту с BPM транспорта."),
                    new EffectParam("phase", ParamType.Float, "Фаза", 0f, 0f, 1f, 0.01f,
                        Description: "Сдвиг фазы."),
                    new EffectParam("bipolar", ParamType.Toggle, "Bipolar (-1..1)", false,
                        Description: "Выкл — значения 0..1; вкл — −1..1."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["shape"] = ["Sine", "Triangle", "Saw", "Square", "Noise"],
                },
                description: "Генератор периодического сигнала: LFO для модуляции параметров."),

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
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 2f, 1f,
                        Description: "Hold — новое значение по клоку; Smooth — плавный переход; Trigger — импульс."),
                    new EffectParam("rateHz", ParamType.Float, "Частота", 1f, 0.05f, 16f, 0.05f,
                        Description: "Частота обновления."),
                    new EffectParam("tempoSynced", ParamType.Toggle, "Sync BPM", false,
                        Description: "Синхронизировать частоту с BPM транспорта."),
                    new EffectParam("seed", ParamType.Float, "Seed", 1f, 0f, 999f, 1f,
                        Description: "Зерно: другое число — другая последовательность."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Hold", "Smooth", "Trigger"],
                },
                description: "Случайные значения: ступеньки, плавный шум или импульсы."),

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
                    new EffectParam("channel", ParamType.Float, "Канал (0=Все)", 0f, 0f, 15f, 1f,
                        Description: "Канал MIDI: 0 — слушать все каналы."),
                    new EffectParam("controller", ParamType.Float, "CC / Нота", 74f, 0f, 127f, 1f,
                        Description: "Номер CC или ноты."),
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 4f, 1f,
                        Description: "Continuous, NoteGate, NoteVelocity, Toggle, Trigger."),
                    new EffectParam("softTakeover", ParamType.Toggle, "Soft-Takeover", true,
                        Description: "Плавный перехват: значение догоняет контроллер без скачка."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Continuous", "NoteGate", "NoteVelocity", "Toggle", "Trigger"],
                },
                description: "Принимает MIDI-сообщения и отдаёт значение и gate."),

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
                    new EffectParam("value", ParamType.Float, "Значение", 0.5f, -4f, 4f, 0.01f,
                        Description: "Значение на выходе."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Постоянное значение: ручной ползунок, который можно модулировать."),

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
                    new EffectParam("divider", ParamType.Enum, "Делитель", 2, 0f, 6f, 1f,
                        Description: "Делитель темпа: 1/4, 1/2, 1, 2, 4, 8, 16."),
                    new EffectParam("offset", ParamType.Float, "Сдвиг", 0f, -1f, 1f, 0.05f,
                        Description: "Сдвиг фазы относительно транспорта."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["divider"] = ["1/4", "1/2", "1", "2", "4", "8", "16"],
                },
                description: "Тактовый генератор транспорта: бит, фаза бита и фаза такта."),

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
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 0f, -4f, 4f, 0.05f,
                        Description: "Значение B, когда вход B не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Складывает сигналы A и B."),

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
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 0f, -4f, 4f, 0.05f,
                        Description: "Значение B, когда вход B не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Вычитает B из A."),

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
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 1f, -4f, 4f, 0.05f,
                        Description: "Значение B, когда вход B не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Умножает A на B."),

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
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 1f, -4f, 4f, 0.05f,
                        Description: "Значение B, когда вход B не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Делит A на B; деление на ноль даёт 0."),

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
                    new EffectParam("op", ParamType.Enum, "Операция", 0, 0f, 7f, 1f,
                        Description: "Операция: Multiply, Add, Subtract, Min, Max, Remap, Invert, Clamp."),
                    new EffectParam("inMin", ParamType.Float, "In Min", 0f, -4f, 4f, 0.05f,
                        Description: "Нижняя граница входа для Remap."),
                    new EffectParam("inMax", ParamType.Float, "In Max", 1f, -4f, 4f, 0.05f,
                        Description: "Верхняя граница входа для Remap."),
                    new EffectParam("outMin", ParamType.Float, "Out Min", 0f, -4f, 4f, 0.05f,
                        Description: "Значение на выходе при In Min."),
                    new EffectParam("outMax", ParamType.Float, "Out Max", 1f, -4f, 4f, 0.05f,
                        Description: "Значение на выходе при In Max."),
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 1f, -4f, 4f, 0.05f,
                        Description: "Значение B, когда вход B не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["op"] = ["Multiply", "Add", "Subtract", "Min", "Max", "Remap", "Invert", "Clamp"],
                },
                description: "Универсальная математика над сигналами A и B: арифметика, min/max, remap, инверсия, clamp."),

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
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 3f, 1f,
                        Description: "Sum, Average, Multiply или Select (выход = вход с наибольшим по модулю весом)."),
                    new EffectParam("weight0", ParamType.Float, "Вес 1", 1f, -2f, 2f, 0.05f,
                        Description: "Вес первого входа."),
                    new EffectParam("weight1", ParamType.Float, "Вес 2", 1f, -2f, 2f, 0.05f,
                        Description: "Вес второго входа."),
                    new EffectParam("weight2", ParamType.Float, "Вес 3", 1f, -2f, 2f, 0.05f,
                        Description: "Вес третьего входа."),
                    new EffectParam("weight3", ParamType.Float, "Вес 4", 1f, -2f, 2f, 0.05f,
                        Description: "Вес четвёртого входа."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Sum", "Average", "Multiply", "Select"],
                },
                description: "Смешивает до четырёх сигналов с весами."),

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
                    new EffectParam("attackMs", ParamType.Float, "Атака (мс)", 40f, 0f, 2000f, 5f,
                        Description: "Как быстро выход догоняет растущий вход (мс)."),
                    new EffectParam("releaseMs", ParamType.Float, "Спад (мс)", 180f, 0f, 2000f, 5f,
                        Description: "Как быстро выход догоняет падающий вход (мс)."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Сглаживает сигнал: отдельные времена атаки и спада."),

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
                    new EffectParam("threshold", ParamType.Float, "Порог", 0.5f, 0f, 1f, 0.01f,
                        Description: "Уровень, выше которого вход считается открытым."),
                    new EffectParam("hysteresis", ParamType.Float, "Гистерезис", 0.05f, 0f, 0.4f, 0.01f,
                        Description: "Запас вокруг порога, чтобы сигнал на границе не дрожал."),
                    new EffectParam("invert", ParamType.Toggle, "Инверсия", false,
                        Description: "Инвертировать: Gate открыт, пока вход ниже порога."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Сравнивает сигнал с порогом: Gate (0/1) и триггер на фронте."),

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
                    new EffectParam("mode", ParamType.Enum, "Режим", 0, 0f, 1f, 1f,
                        Description: "Gate — B, пока «Выбор» ≥ 0.5; Toggle — переключение по каждому фронту."),
                    new EffectParam("state", ParamType.Toggle, "Выбрать B", false,
                        Description: "Ручной выбор B, когда вход «Выбор» не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["mode"] = ["Gate (>=0.5 -> B)", "Toggle (триггер)"],
                },
                description: "Пропускает на выход вход A или B по сигналу «Выбор»."),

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
                    new EffectParam("op", ParamType.Enum, "Режим входов", 0, 0f, 5f, 1f,
                        Description: "Как смешать входы: Sum, Average, Multiply, Min, Max, Subtract (1−2)."),
                    new EffectParam("stepCount", ParamType.Float, "Шаги", 0f, 0f, 6f, 1f,
                        Description: "Сколько шагов обработки применяется после смешивания (0 — ни одного)."),
                    new EffectParam("step0", ParamType.Color, "Шаг 1", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f,
                        Description: "Шаг обработки: операция, значение и (для Clamp) вторая граница; альфа — включён."),
                    new EffectParam("step1", ParamType.Color, "Шаг 2", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f,
                        Description: "Шаг обработки: операция, значение и (для Clamp) вторая граница; альфа — включён."),
                    new EffectParam("step2", ParamType.Color, "Шаг 3", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f,
                        Description: "Шаг обработки: операция, значение и (для Clamp) вторая граница; альфа — включён."),
                    new EffectParam("step3", ParamType.Color, "Шаг 4", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f,
                        Description: "Шаг обработки: операция, значение и (для Clamp) вторая граница; альфа — включён."),
                    new EffectParam("step4", ParamType.Color, "Шаг 5", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f,
                        Description: "Шаг обработки: операция, значение и (для Clamp) вторая граница; альфа — включён."),
                    new EffectParam("step5", ParamType.Color, "Шаг 6", new ParamValue(0f, 1f, 1f, 1f), -10f, 2000f, 0.01f,
                        Description: "Шаг обработки: операция, значение и (для Clamp) вторая граница; альфа — включён."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["op"] = ["Sum", "Average", "Multiply", "Min", "Max", "Subtract (1-2)"],
                },
                description: "Смешивает до четырёх сигналов и прогоняет результат через цепочку шагов."),

            new ControlNodeDescriptor(
                CustomId,
                "Своя функция",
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
                    new EffectParam("arg0", ParamType.Float, "Arg 1", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 1 (слот arg0)."),
                    new EffectParam("arg1", ParamType.Float, "Arg 2", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 2 (слот arg1)."),
                    new EffectParam("arg2", ParamType.Float, "Arg 3", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 3 (слот arg2)."),
                    new EffectParam("arg3", ParamType.Float, "Arg 4", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 4 (слот arg3)."),
                    new EffectParam("arg4", ParamType.Float, "Arg 5", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 5 (слот arg4)."),
                    new EffectParam("arg5", ParamType.Float, "Arg 6", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 6 (слот arg5)."),
                    new EffectParam("arg6", ParamType.Float, "Arg 7", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 7 (слот arg6)."),
                    new EffectParam("arg7", ParamType.Float, "Arg 8", 0f, -4f, 4f, 0.01f,
                        Description: "Скалярный аргумент 8 (слот arg7)."),
                ],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Пользовательская формула от входа и скалярных аргументов."),

            new ControlNodeDescriptor(
                CompareId,
                "Сравнение / Compare",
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
                    new EffectParam("condition", ParamType.Enum, "Условие", 0, 0f, 5f, 1f,
                        Description: "Условие сравнения A и B: Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual."),
                    new EffectParam("constB", ParamType.Float, "B (фикс.)", 0f, -4f, 4f, 0.05f,
                        Description: "Значение B, когда вход B не подключён."),
                ],
                enumLabels: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["condition"] = ["Equal", "NotEqual", "Less", "LessOrEqual", "Greater", "GreaterOrEqual"],
                },
                description: "Сравнивает A и B (Boolean как 1/0), как Comparison в Unity Shader Graph."),

            new ControlNodeDescriptor(
                AndId,
                "Логика: И / And",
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
                parameters: [],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Логическое И (Boolean: 1, когда оба входа ненулевые), как And в Unity Shader Graph."),

            new ControlNodeDescriptor(
                OrId,
                "Логика: ИЛИ / Or",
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
                parameters: [],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Логическое ИЛИ (Boolean: 1, когда хотя бы один вход ненулевой), как Or в Unity Shader Graph."),

            new ControlNodeDescriptor(
                NotId,
                "Логика: НЕ / Not",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in", "Вход", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters: [],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Логическое НЕ (Boolean: 1, когда вход равен нулю), как Not в Unity Shader Graph."),

            new ControlNodeDescriptor(
                BranchId,
                "Ветвление / Branch",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("predicate", "Предикат", PortKind.Scalar),
                    new ControlPortDescriptor("true", "Истина", PortKind.Scalar),
                    new ControlPortDescriptor("false", "Ложь", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters: [],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Выбирает True или False по предикату (истина — любое ненулевое значение), как Branch в Unity Shader Graph."),

            new ControlNodeDescriptor(
                IsNaNId,
                "Is NaN",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in", "Вход", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters: [],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Boolean: 1, если вход — NaN (не число), иначе 0, как Is NaN в Unity Shader Graph."),

            new ControlNodeDescriptor(
                IsInfiniteId,
                "Is Infinite",
                NodeKind.ControlProcessor,
                inputs:
                [
                    new ControlPortDescriptor("in", "Вход", PortKind.Scalar),
                ],
                outputs:
                [
                    new ControlPortDescriptor("out", "Выход", PortKind.Scalar),
                ],
                parameters: [],
                enumLabels: new Dictionary<string, string[]>(0),
                description: "Boolean: 1, если вход — ±бесконечность, иначе 0, как Is Infinite в Unity Shader Graph."),
        ];
    }
}
