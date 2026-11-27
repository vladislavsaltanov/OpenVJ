namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Bottom strip of the right column: the project caption from the mockup, the live HUD line from the metrics
/// callback and a one-line hint for status/errors.
/// </summary>
public sealed class StatusViewModel : ObservableObject
{
    private string _projectText = "Несохранённый проект...";
    private string _hudText = "starting...";
    private string _hint = string.Empty;

    /// <summary>Current preset title or unsaved-project caption; updated when a show is saved or loaded.</summary>
    public string ProjectText
    {
        get => _projectText;
        set => SetProperty(ref _projectText, string.IsNullOrWhiteSpace(value) ? "Несохранённый проект..." : value);
    }

    /// <summary>Formatted frame metrics; the render loop is the only writer, marshalled through the UI thread.</summary>
    public string HudText
    {
        get => _hudText;
        set => SetProperty(ref _hudText, value ?? string.Empty);
    }

    public string Hint
    {
        get => _hint;
        set
        {
            if (SetProperty(ref _hint, value ?? string.Empty))
                OnPropertyChanged(nameof(HasHint));
        }
    }

    public bool HasHint => _hint.Length > 0;
}
