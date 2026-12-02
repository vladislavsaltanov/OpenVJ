using System.Windows.Input;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One palette category chip: a display filter over the catalog, never an engine concept. The browser owns the
/// active state and flips it through the shared select callback.
/// </summary>
public sealed class EffectCategoryChipViewModel : ObservableObject
{
    private bool _isActive;

    public EffectCategoryChipViewModel(string title, EffectCategory? category,
        Action<EffectCategoryChipViewModel> select)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(select);

        Title = title;
        Category = category;
        SelectCommand = new RelayCommand(() => select(this));
    }

    public string Title { get; }

    /// <summary>Null is the "all categories" chip.</summary>
    public EffectCategory? Category { get; }

    public bool IsActive
    {
        get => _isActive;
        internal set => SetProperty(ref _isActive, value);
    }

    public ICommand SelectCommand { get; }
}
