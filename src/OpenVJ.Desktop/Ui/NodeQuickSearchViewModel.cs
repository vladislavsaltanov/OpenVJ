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

    public ObservableCollection<NodePaletteEntry> Results => _results;

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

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
                ControlNodeCatalog.AudioReactId => "ctrl audio react spectrum band реактор спектр звук",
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
            if (!effect.IsVisible || effect.Category == EffectCategory.Composite)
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
        EffectCategory.Composite => "Сборка",
        _ => category.ToString(),
    };

    /// <summary>[Command] Populates entries, records insertion coordinates, and opens the picker.</summary>
    public void Open(IReadOnlyList<IEffect> effects, double sceneX, double sceneY)
    {
        TargetSceneX = sceneX;
        TargetSceneY = sceneY;
        _all.Clear();
        _all.AddRange(BuildEntries(effects));
        _query = string.Empty;
        OnPropertyChanged(nameof(Query));
        Refresh();
        IsOpen = true;
    }

    /// <summary>[Command] Closes the picker without adding a node.</summary>
    public void Close() => IsOpen = false;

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
