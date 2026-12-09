using System.Windows.Input;
using Avalonia.Media.Imaging;
using OpenVJ.Desktop.Rendering;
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
    private bool _isHovered;
    private WriteableBitmap? _preview;
    private byte[]? _previewScratch;
    private long _previewVersion;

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

    /// <summary>[Query] Row tooltip text, suppressed while the hover preview is up so the popup cannot cover it.</summary>
    public string? CardToolTip => ShowPreview ? null : ToolTip;

    /// <summary>[Command] Browser hover state: the live effect thumbnail is captured and shown only while hovered.</summary>
    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (!SetProperty(ref _isHovered, value))
                return;

            OnPropertyChanged(nameof(ShowPreview));
            OnPropertyChanged(nameof(PreviewOpacity));
            OnPropertyChanged(nameof(PreviewZIndex));
            OnPropertyChanged(nameof(CardToolTip));
        }
    }

    /// <summary>[Query] Lazily created 128x72 live thumbnail of this effect over the current input frame.</summary>
    public WriteableBitmap? Preview => _preview;

    /// <summary>[Query] True when the floating hover thumbnail should be on screen: hovered and captured.</summary>
    public bool ShowPreview => _isHovered && _preview is not null;

    /// <summary>[Query] Opacity of the floating thumbnail: fades in on hover (once captured), out on leave.</summary>
    public double PreviewOpacity => ShowPreview ? 1d : 0d;

    /// <summary>[Query] Row z-order lift for the hovered row's container, so its thumbnail floats above rows below.</summary>
    public int PreviewZIndex => _isHovered ? 100 : 0;

    /// <summary>
    /// [Command] UI thread: copies a newer thumbnail out of <paramref name="store"/> into this row's bitmap.
    /// True only when something was copied.
    /// </summary>
    internal bool UpdatePreview(NodePreviewStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!_isHovered)
            return false;

        if (!PreviewBitmap.TryCopy(store, Id, ref _preview, ref _previewScratch, ref _previewVersion))
            return false;

        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(ShowPreview));
        OnPropertyChanged(nameof(PreviewOpacity));
        OnPropertyChanged(nameof(CardToolTip));
        return true;
    }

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
