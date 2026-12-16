using System.Collections.ObjectModel;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>Target action kind for an item in the canvas add-node menu or Tab quick-search picker.</summary>
public enum NodePaletteKind
{
    Source,
    PickVideo,
    Merge,
    Output,
    Reroute,
    Effect,
    Control,
}

/// <summary>Subgroup inside the control-node menu so sources, processors, and math stay organized.</summary>
public enum ControlMenuGroup
{
    Featured,
    Sources,
    Processors,
    Math,
    MathLegacy,
}

/// <summary>One node entry shared by the hierarchical context menu and the quick-search picker.</summary>
public sealed record NodePaletteEntry(
    string Id,
    string Title,
    string GroupLabel,
    NodePaletteKind Kind,
    EffectCategory? EffectCategory = null,
    ControlMenuGroup? ControlGroup = null,
    string Keywords = "");

/// <summary>
/// Pure view-model for the canvas <c>Tab</c> quick-search palette and organized context menu groups.
/// Keeps filtering, match ranking, and keyboard selection testable headless in <c>OpenVJ.Tests</c>.
/// </summary>
public sealed class NodeQuickSearchViewModel : ObservableObject
{
    private readonly List<NodePaletteEntry> _all = new();
    private readonly ObservableCollection<NodePaletteEntry> _results = new();
    private string _query = string.Empty;
    private int _selectedIndex = -1;
    private bool _isOpen;
    private PortKind? _filterInputKind;

    public ObservableCollection<NodePaletteEntry> Results => _results;

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    /// <summary>When set, the picker is restricted to nodes that accept this outgoing cable domain as an input.</summary>
    public PortKind? FilterInputKind
    {
        get => _filterInputKind;
        private set
        {
            if (SetProperty(ref _filterInputKind, value))
                OnPropertyChanged(nameof(SearchPlaceholder));
        }
    }

    public string SearchPlaceholder => _filterInputKind switch
    {
        PortKind.Video => "Подключить к видео-входу (blur, merge, output)...",
        PortKind.Spectrum => "Подключить спектр (аудио реакция, output)...",
        PortKind.Scalar or PortKind.Trigger => "Подключить сигнал (smooth, math, эффект)...",
        _ => "Поиск узла (blur, комбайн, lfo)...",
    };

    public string Query
    {
        get => _query;
        set
        {
            if (SetProperty(ref _query, value ?? string.Empty))
                Refresh();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set => SetProperty(ref _selectedIndex, value);
    }

    public bool IsEmpty => _results.Count == 0;

    public double TargetSceneX { get; private set; }

    public double TargetSceneY { get; private set; }

    public NodePaletteEntry? SelectedEntry
        => (uint)_selectedIndex < (uint)_results.Count ? _results[_selectedIndex] : null;

    /// <summary>[Query] Builds the complete organized node catalog for both context menu and quick search.</summary>
    public static IReadOnlyList<NodePaletteEntry> BuildEntries(IReadOnlyList<IEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);

        List<NodePaletteEntry> entries =
        [
            new("src.camera.1", "Камера 1", "Медиа", NodePaletteKind.Source, Keywords: "camera cam1 video input"),
            new("src.camera.bg", "Камера 2 (фон)", "Медиа", NodePaletteKind.Source, Keywords: "camera cam2 background"),
            new("src.file", "Видеофайл...", "Медиа", NodePaletteKind.PickVideo, Keywords: "video file mp4 mov import"),
            new("core.merge", "Объединение (Merge)", "Композитинг", NodePaletteKind.Merge, Keywords: "merge blend composite"),
            new("core.output", "Выход (Output)", "Выход", NodePaletteKind.Output, Keywords: "output out resolution fps"),
            new(SceneGraph.RerouteEffectId, "Точка перегиба (Reroute)", "Коммутация", NodePaletteKind.Reroute, Keywords: "reroute waypoint dot точка перегиб перелом"),
        ];

        // Put the universal combiner first among signals so it is easy to discover and quick-pick.
        if (ControlNodeCatalog.TryGet(ControlNodeCatalog.CombineId, out ControlNodeDescriptor combine))
        {
            entries.Add(new NodePaletteEntry(
                combine.Id,
                combine.Title,
                "Сигнал",
                NodePaletteKind.Control,
                ControlGroup: ControlMenuGroup.Featured,
                Keywords: "combine combiner mix smooth gate clamp math universal комбайн"));
        }

        for (int i = 0; i < ControlNodeCatalog.All.Count; i++)
        {
            ControlNodeDescriptor descriptor = ControlNodeCatalog.All[i];
            // Legacy ctrl.audio_extract stays supported for scene/3 presets, hidden from + Узел / quick search.
            if (descriptor.Id is ControlNodeCatalog.CombineId or ControlNodeCatalog.AudioExtractId)
                continue;

            ControlMenuGroup group = ClassifyControlGroup(descriptor);
            string groupLabel = group switch
            {
                ControlMenuGroup.Sources => "Сигнал · Источник",
                ControlMenuGroup.Processors => "Сигнал · Обработка",
                _ => "Сигнал · Математика",
            };
            string keywords = descriptor.Id switch
            {
                ControlNodeCatalog.AudioExtractId => "ctrl audio extract video camera process mic loopback sound извлечь аудио звук видео камера процесс микрофон",
                ControlNodeCatalog.AudioInId => "ctrl audio in os system loopback process mic звук система вход процесс микрофон",
                ControlNodeCatalog.AudioFileId => "ctrl audio file import music track mp3 wav m4a flac аудиофайл музыка трек импорт плеер",
                ControlNodeCatalog.AudioReactId => "ctrl audio react spectrum band реактор спектр звук",
                ControlNodeCatalog.BeatReactId => "ctrl beat react tempo bpm pulse phase detector бит детект темп пульс",
                _ => descriptor.Id.Replace('.', ' '),
            };
            entries.Add(new NodePaletteEntry(
                descriptor.Id,
                descriptor.Title,
                groupLabel,
                NodePaletteKind.Control,
                ControlGroup: group,
                Keywords: keywords));
        }

        for (int i = 0; i < effects.Count; i++)
        {
            IEffect effect = effects[i];
            if (!effect.IsVisible || string.Equals(effect.Id, "core.merge", StringComparison.Ordinal))
                continue;

            entries.Add(new NodePaletteEntry(
                effect.Id,
                effect.Title,
                CategoryLabel(effect.Category),
                NodePaletteKind.Effect,
                EffectCategory: effect.Category,
                Keywords: KeywordsFor(effect)));
        }

        return entries;
    }

    /// <summary>[Query] Search keywords (id tokens + bilingual aliases) shared by quick search and effect browser.</summary>
    public static string KeywordsFor(IEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);

        string baseTokens = effect.Id.Replace('.', ' ').Replace('_', ' ');
        string categoryTokens = effect.Category == EffectCategory.Generator
            ? "generator генератор источник source "
            : string.Empty;
        string alias = effect.Id switch
        {
            "gen.solid" => " solid color fill заливка цвет фон черный чёрный black bg background",
            "gen.checker" => " checker checkerboard шахматка",
            "gen.grid" => " grid сетка линии",
            "gen.gradient" => " gradient градиент",
            "gen.noise" => " noise шум",
            "gen.plasma" => " plasma плазма",
            "gen.image" => " image картинка фото png jpg",
            "gen.video_loop" => " video loop видео луп mp4",
            "fx.math_add" => " math add plus sum сложение плюс математика",
            "fx.math_subtract" => " math subtract minus difference вычитание минус математика",
            "fx.math_multiply" => " math multiply times product умножение математика",
            "fx.math_divide" => " math divide division деление математика",
            "fx.math_min" => " math min minimum минимум математика",
            "fx.math_max" => " math max maximum максимум математика",
            "fx.math_absdiff" => " math absdiff abs difference разность модуль математика",
            "fx.math_power" => " math power pow степень математика",
            "fx.math_step" => " math step threshold порог ступень математика",
            "fx.math_modulo" => " math modulo mod остаток математика",
            "fx.math_smoothstep" => " math smoothstep smooth переход математика",
            "fx.image_remap" => " remap smoothstep step invert gamma posterize sin cos кривая",
            "fx.masked_blend" => " masked blend lerp маска смешивание микс",
            "fx.displace" => " displace warp uv displacement смещение искажение",
            "fx.channel_extract" => " channel extract r g b a luma канал чб",
            "fx.channel_combine" => " channel combine rgba merge каналы сборка",
            "fx.channel_swizzle" => " channel swizzle swap invert каналы перестановка",
            "fx.color_mask" => " color mask range chroma цветовой ключ маска",
            "fx.glitch_invert_sort" => " glitch invert sort pixel sort step инверсия глитч сортировка шаг",
            "fx.grain" => " grain film зерно шум плёнка пленка кинематографичный",
            "fx.bloom" => " bloom glow свечение блик сияние яркость",
            "fx.black_as_alpha" => " black as alpha key luma черный чёрный альфа прозрачность ключ яркость",
            "fx.replace_color" => " replace color swap hue замена цвета",
            "fx.gradient_map" => " gradient map colorize palette lut градиент покраска палитра",
            "fx.polar_coords" => " polar coordinates tunnel rays полярные координаты туннель",
            "fx.tile_offset" => " tile offset repeat mirror grid тайл повтор сдвиг",
            "fx.twirl" => " twirl swirl vortex twist вихрь закрутка",
            "fx.spherize" => " spherize bulge pinch lens сфера линза",
            "fx.radial_shear" => " radial shear warp skew сдвиг деформация",
            "gen.fbm_noise" => " fbm perlin noise fractal шум перлин фрактал",
            "gen.simple_noise" => " simple value noise шум",
            "gen.voronoi" => " voronoi cells crystal edges вороной ячейки",
            "gen.sdf_shape" => " sdf shape circle ring rect polygon star фигура круг звезда",
            _ => string.Empty,
        };
        return string.Concat(categoryTokens, baseTokens, alias);
    }

    /// <summary>[Query] Display label for an <see cref="EffectCategory"/> submenu.</summary>
    public static string CategoryLabel(EffectCategory category) => category switch
    {
        EffectCategory.Generator => "Генераторы",
        EffectCategory.Glitch => "Глитч",
        EffectCategory.Feedback => "Feedback",
        EffectCategory.Stylize => "Стилизация",
        EffectCategory.MaskKey => "Маска",
        EffectCategory.Math => "Математика",
        EffectCategory.Composite => "Сборка",
        _ => category.ToString(),
    };

    /// <summary>[Query] Filters the node catalog to entries that can legally consume an incoming cable of <paramref name="inputKind"/>.</summary>
    public static IReadOnlyList<NodePaletteEntry> BuildEntriesForInput(IReadOnlyList<IEffect> effects, PortKind inputKind)
    {
        IReadOnlyList<NodePaletteEntry> all = BuildEntries(effects);
        Dictionary<string, IEffect> effectsById = new(effects.Count, StringComparer.Ordinal);
        for (int i = 0; i < effects.Count; i++)
            effectsById[effects[i].Id] = effects[i];

        List<NodePaletteEntry> filtered = new();
        for (int i = 0; i < all.Count; i++)
        {
            NodePaletteEntry entry = all[i];
            if (AcceptsInput(entry, effectsById, inputKind))
                filtered.Add(entry);
        }

        // For Scalar/Trigger cables, place compatible control processors ahead of Merge and Effects
        // so signal nodes (Smooth, Math, Gate) are immediately visible above 40+ visual effects.
        if (inputKind is PortKind.Scalar or PortKind.Trigger)
        {
            List<(NodePaletteEntry Entry, int Bucket, int Order)> ordered = new(filtered.Count);
            for (int i = 0; i < filtered.Count; i++)
                ordered.Add((filtered[i], InputSortBucket(filtered[i]), i));
            ordered.Sort(static (a, b) =>
            {
                int cmp = a.Bucket.CompareTo(b.Bucket);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });
            for (int i = 0; i < ordered.Count; i++)
                filtered[i] = ordered[i].Entry;
        }

        return filtered;
    }

    /// <summary>[Command] Populates entries (optionally filtered for a dragged cable input), records insertion coordinates, and opens the picker.</summary>
    public void Open(IReadOnlyList<IEffect> effects, double sceneX, double sceneY, PortKind? filterInputKind = null)
    {
        TargetSceneX = sceneX;
        TargetSceneY = sceneY;
        FilterInputKind = filterInputKind;
        _all.Clear();
        _all.AddRange(filterInputKind is { } kind
            ? BuildEntriesForInput(effects, kind)
            : BuildEntries(effects));
        _query = string.Empty;
        OnPropertyChanged(nameof(Query));
        Refresh();
        IsOpen = true;
    }

    private static int InputSortBucket(NodePaletteEntry entry) => entry.Kind switch
    {
        NodePaletteKind.Control when entry.ControlGroup != ControlMenuGroup.MathLegacy => 0,
        NodePaletteKind.Merge => 1,
        NodePaletteKind.Effect => 2,
        NodePaletteKind.Control => 3,
        _ => 4,
    };

    private static bool AcceptsInput(
        NodePaletteEntry entry,
        Dictionary<string, IEffect> effectsById,
        PortKind inputKind)
    {
        if (entry.Kind == NodePaletteKind.Reroute)
            return true;

        if (inputKind == PortKind.Video)
        {
            return entry.Kind switch
            {
                NodePaletteKind.Merge or NodePaletteKind.Output => true,
                NodePaletteKind.Effect => entry.EffectCategory != EffectCategory.Generator,
                _ => false,
            };
        }

        if (inputKind == PortKind.Spectrum)
        {
            if (entry.Kind == NodePaletteKind.Output)
                return true;
            if (entry.Kind != NodePaletteKind.Control)
                return false;

            return ControlNodeCatalog.TryGet(entry.Id, out ControlNodeDescriptor? desc)
                && HasCompatibleControlInput(desc, PortKind.Spectrum);
        }

        // Scalar and Trigger can feed control signal inputs or modulate non-auto-driven node parameters.
        return entry.Kind switch
        {
            NodePaletteKind.Control => ControlNodeCatalog.TryGet(entry.Id, out ControlNodeDescriptor? desc)
                && HasCompatibleControlInput(desc, inputKind),
            NodePaletteKind.Merge => true,
            NodePaletteKind.Effect => effectsById.TryGetValue(entry.Id, out IEffect? effect)
                && HasModulatableParams(effect.Params),
            _ => false,
        };
    }

    private static bool HasCompatibleControlInput(ControlNodeDescriptor descriptor, PortKind inputKind)
    {
        for (int i = 0; i < descriptor.Inputs.Count; i++)
        {
            if (ControlNodeCatalog.ArePortsCompatible(inputKind, descriptor.Inputs[i].Kind))
                return true;
        }

        return false;
    }

    private static bool HasModulatableParams(IReadOnlyList<EffectParam> parameters)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            EffectParam p = parameters[i];
            if (!p.AutoDriven && ParamValue.SlotCountOf(p.Type) > 0)
                return true;
        }

        return false;
    }

    /// <summary>[Command] Closes the picker without adding a node and resets any cable-input filter.</summary>
    public void Close()
    {
        IsOpen = false;
        FilterInputKind = null;
    }

    /// <summary>[Command] Moves keyboard highlight across visible search results.</summary>
    public void MoveSelection(int delta)
    {
        if (_results.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        int current = _selectedIndex < 0 ? 0 : _selectedIndex;
        int next = (current + delta) % _results.Count;
        if (next < 0)
            next += _results.Count;
        SelectedIndex = next;
    }

    private void Refresh()
    {
        _results.Clear();
        string trimmed = _query.Trim();
        if (trimmed.Length == 0)
        {
            for (int i = 0; i < _all.Count; i++)
                _results.Add(_all[i]);
        }
        else
        {
            string[] tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            List<(NodePaletteEntry Entry, int Rank, int Order)> matches = new();
            for (int i = 0; i < _all.Count; i++)
            {
                int rank = MatchRank(_all[i], tokens);
                if (rank > 0)
                    matches.Add((_all[i], rank, i));
            }

            matches.Sort(static (a, b) =>
            {
                int cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });
            for (int i = 0; i < matches.Count; i++)
                _results.Add(matches[i].Entry);
        }

        SelectedIndex = _results.Count > 0 ? 0 : -1;
        OnPropertyChanged(nameof(IsEmpty));
    }

    // Lower rank is better: 1 = title prefix, 2 = title/id substring, 3 = group/keywords match.
    private static int MatchRank(NodePaletteEntry entry, string[] tokens)
    {
        int worst = 1;
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            int tokenRank;
            if (entry.Title.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                tokenRank = 1;
            else if (entry.Title.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.Id.Contains(token, StringComparison.OrdinalIgnoreCase))
                tokenRank = 2;
            else if (entry.GroupLabel.Contains(token, StringComparison.OrdinalIgnoreCase)
                || entry.Keywords.Contains(token, StringComparison.OrdinalIgnoreCase))
                tokenRank = 3;
            else
                return 0;

            if (tokenRank > worst)
                worst = tokenRank;
        }

        return worst;
    }

    private static ControlMenuGroup ClassifyControlGroup(ControlNodeDescriptor descriptor)
    {
        if (descriptor.Id is ControlNodeCatalog.MathAddId or ControlNodeCatalog.MathSubId
            or ControlNodeCatalog.MathMulId or ControlNodeCatalog.MathDivId)
            return ControlMenuGroup.MathLegacy;
        if (descriptor.Id == ControlNodeCatalog.MathId)
            return ControlMenuGroup.Math;
        if (descriptor.Kind == NodeKind.ControlSource)
            return ControlMenuGroup.Sources;
        return ControlMenuGroup.Processors;
    }
}
