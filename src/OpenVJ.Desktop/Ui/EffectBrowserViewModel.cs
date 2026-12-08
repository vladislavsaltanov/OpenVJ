using System.Collections.ObjectModel;
using System.Windows.Input;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The effect palette: the shipped catalog, a substring search, the Все / Избранное tabs and a category chip row
/// that separates generators, glitches, stylize, feedback and the rest. All of it is a display filter over
/// declarations the engine already compiled — the browser never touches a shader.
/// </summary>
public sealed class EffectBrowserViewModel : ObservableObject
{
    private readonly List<EffectItemViewModel> _all = new();
    private readonly ObservableCollection<EffectItemViewModel> _visible = new();
    private string _searchText = string.Empty;
    private bool _favouritesOnly;
    private EffectCategory? _category;
    private EffectItemViewModel? _hoveredItem;

    public EffectBrowserViewModel()
    {
        ShowAllCommand = new RelayCommand(() => FavouritesOnly = false);
        ShowFavouritesCommand = new RelayCommand(() => FavouritesOnly = true);
        Categories = BuildCategories();
        Categories[0].IsActive = true;
    }

    /// <summary>Category chips in display order; the first one means "all categories".</summary>
    public IReadOnlyList<EffectCategoryChipViewModel> Categories { get; }

    /// <summary>[Query] Active category chip; null shows every pack.</summary>
    public EffectCategory? Category => _category;

    /// <summary>Rows the view shows, in catalog order.</summary>
    public ObservableCollection<EffectItemViewModel> Visible => _visible;

    public IReadOnlyList<EffectItemViewModel> All => _all;

    /// <summary>[Query] Case-insensitive title substring; empty shows everything the tab allows.</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? string.Empty))
                Refresh();
        }
    }

    public bool FavouritesOnly
    {
        get => _favouritesOnly;
        set
        {
            if (!SetProperty(ref _favouritesOnly, value))
                return;

            OnPropertyChanged(nameof(IsAllTab));
            OnPropertyChanged(nameof(IsFavouritesTab));
            Refresh();
        }
    }

    public bool IsAllTab => !_favouritesOnly;

    public bool IsFavouritesTab => _favouritesOnly;

    /// <summary>True while the current filter leaves nothing to show ("Нет эффектов").</summary>
    public bool IsEmpty => _visible.Count == 0;

    public ICommand ShowAllCommand { get; }

    public ICommand ShowFavouritesCommand { get; }

    /// <summary>Raised by a row's "+"; the shell turns it into a node on the canvas.</summary>
    public event Action<IEffect>? AddRequested;

    /// <summary>[Query] Row currently under the pointer; its live effect thumbnail is the only one captured.</summary>
    public EffectItemViewModel? HoveredItem => _hoveredItem;

    /// <summary>
    /// [Query] Effect ids the preview store must keep a slot for: only the hovered row's effect, or empty.
    /// The window forwards it to the session on every <see cref="PaletteRequestsChanged"/>.
    /// </summary>
    public IReadOnlyList<string> PreviewRequests
        => _hoveredItem is { } hovered ? [hovered.Id] : [];

    /// <summary>Raised when the hovered row changes so the window can republish <see cref="PreviewRequests"/>.</summary>
    public event Action? PaletteRequestsChanged;

    /// <summary>[Command] Updates the hovered palette row (drives its live thumbnail and the single-id request).</summary>
    public void SetHoveredItem(EffectItemViewModel? item)
    {
        if (ReferenceEquals(_hoveredItem, item))
            return;

        EffectItemViewModel? previous = _hoveredItem;
        _hoveredItem = item;
        if (previous is not null)
            previous.IsHovered = false;
        if (item is not null)
            item.IsHovered = true;
        PaletteRequestsChanged?.Invoke();
    }

    /// <summary>[Command] UI tick: copies newer palette thumbnails into the rows. Returns how many changed.</summary>
    internal int RefreshPreviews(NodePreviewStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        int updated = 0;
        for (int i = 0; i < _all.Count; i++)
        {
            if (_all[i].UpdatePreview(store))
                updated++;
        }

        return updated;
    }

    /// <summary>[Command] Replaces the catalog (once, when the session has built its registry).</summary>
    public void Load(IReadOnlyList<IEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);

        _all.Clear();
        for (int i = 0; i < effects.Count; i++)
        {
            if (!effects[i].IsVisible)
                continue;
            EffectItemViewModel item = new(effects[i], OnAdd);
            item.FavouriteChanged += _ => Refresh();
            _all.Add(item);
        }

        Refresh();
    }

    private void OnAdd(EffectItemViewModel item) => AddRequested?.Invoke(item.Effect);

    private EffectCategoryChipViewModel[] BuildCategories()
    {
        (string Title, EffectCategory? Category)[] definitions =
        [
            ("Все", null),
            ("Генераторы", EffectCategory.Generator),
            ("Глитч", EffectCategory.Glitch),
            ("Feedback", EffectCategory.Feedback),
            ("Стилизация", EffectCategory.Stylize),
            ("Маска", EffectCategory.MaskKey),
            ("Математика", EffectCategory.Math),
            ("Сборка", EffectCategory.Composite),
        ];

        EffectCategoryChipViewModel[] chips = new EffectCategoryChipViewModel[definitions.Length];
        for (int i = 0; i < definitions.Length; i++)
            chips[i] = new EffectCategoryChipViewModel(definitions[i].Title, definitions[i].Category, SelectCategory);
        return chips;
    }

    private void SelectCategory(EffectCategoryChipViewModel selected)
    {
        if (_category == selected.Category)
            return;

        _category = selected.Category;
        for (int i = 0; i < Categories.Count; i++)
            Categories[i].IsActive = ReferenceEquals(Categories[i], selected);

        OnPropertyChanged(nameof(Category));
        Refresh();
    }

    // [Query] One linear pass per filter change: a ~30-row palette does not need an index.
    private void Refresh()
    {
        _visible.Clear();
        for (int i = 0; i < _all.Count; i++)
        {
            EffectItemViewModel item = _all[i];
            if (_favouritesOnly && !item.IsFavourite)
                continue;
            if (_category is { } category && item.Category != category)
                continue;
            if (_searchText.Length > 0
                && item.Title.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) < 0
                && item.Id.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) < 0
                && item.Keywords.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            _visible.Add(item);
        }

        OnPropertyChanged(nameof(IsEmpty));
    }
}
