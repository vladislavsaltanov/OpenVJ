using System.Collections.ObjectModel;
using System.Windows.Input;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The effect palette: the shipped catalog, a substring search and the Все / Избранное tabs. All of it is a display
/// filter over declarations the engine already compiled — the browser never touches a shader.
/// </summary>
public sealed class EffectBrowserViewModel : ObservableObject
{
    private readonly List<EffectItemViewModel> _all = new();
    private readonly ObservableCollection<EffectItemViewModel> _visible = new();
    private string _searchText = string.Empty;
    private bool _favouritesOnly;

    public EffectBrowserViewModel()
    {
        ShowAllCommand = new RelayCommand(() => FavouritesOnly = false);
        ShowFavouritesCommand = new RelayCommand(() => FavouritesOnly = true);
    }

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

    /// <summary>[Command] Replaces the catalog (once, when the session has built its registry).</summary>
    public void Load(IReadOnlyList<IEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);

        _all.Clear();
        for (int i = 0; i < effects.Count; i++)
        {
            EffectItemViewModel item = new(effects[i], OnAdd);
            item.FavouriteChanged += _ => Refresh();
            _all.Add(item);
        }

        Refresh();
    }

    private void OnAdd(EffectItemViewModel item) => AddRequested?.Invoke(item.Effect);

    // [Query] One linear pass per filter change: a 26-row palette does not need an index.
    private void Refresh()
    {
        _visible.Clear();
        for (int i = 0; i < _all.Count; i++)
        {
            EffectItemViewModel item = _all[i];
            if (_favouritesOnly && !item.IsFavourite)
                continue;
            if (_searchText.Length > 0 && item.Title.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            _visible.Add(item);
        }

        OnPropertyChanged(nameof(IsEmpty));
    }
}
