using System.Windows.Input;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One row of the effect browser: title, favourite star and the add button. The star is presentation state only, so
/// it lives in memory for this slice (a persisted palette arrives with the preset store).
/// </summary>
public sealed class EffectItemViewModel : ObservableObject
{
    private readonly Action<EffectItemViewModel> _add;
    private bool _isFavourite;

    public EffectItemViewModel(IEffect effect, Action<EffectItemViewModel> add)
    {
        Effect = effect ?? throw new ArgumentNullException(nameof(effect));
        _add = add ?? throw new ArgumentNullException(nameof(add));
        Keywords = NodeQuickSearchViewModel.KeywordsFor(effect);

        ToggleFavouriteCommand = new RelayCommand(() => IsFavourite = !IsFavourite);
        AddCommand = new RelayCommand(() => _add(this));
    }

    /// <summary>Catalog declaration this row stands for; the browser never asks the row to render anything.</summary>
    public IEffect Effect { get; }

    public string Id => Effect.Id;

    public string Title => Effect.Title;

    /// <summary>One-line explanation declared by the catalog; empty when the effect ships no text.</summary>
    public string Description => Effect.Description;

    public bool HasDescription => Description.Length > 0;

    /// <summary>[Query] Row tooltip: what the effect does, plus how the row is used.</summary>
    public string ToolTip => HasDescription
        ? $"{Description}\n\nПеретащите в канвас: на кабель — врезка в цепь"
        : "Перетащите в канвас: на кабель — врезка в цепь";

    /// <summary>[Query] Bilingual search keywords/aliases including normalized effect ID.</summary>
    public string Keywords { get; }

    /// <summary>Declaring pack, so the palette can filter without re-reading the effect.</summary>
    public EffectCategory Category => Effect.Category;

    public bool IsFavourite
    {
        get => _isFavourite;
        set
        {
            if (!SetProperty(ref _isFavourite, value))
                return;

            OnPropertyChanged(nameof(StarGlyph));
            FavouriteChanged?.Invoke(this);
        }
    }

    public string StarGlyph => _isFavourite ? "\u2605" : "\u2606";

    public ICommand ToggleFavouriteCommand { get; }

    public ICommand AddCommand { get; }

    /// <summary>Raised after a star toggle so the browser can re-apply the "Избранное" filter.</summary>
    public event Action<EffectItemViewModel>? FavouriteChanged;
}
