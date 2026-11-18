namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Bottom strip of the right column: the project caption from the mockup, the live HUD line from the metrics
/// callback and a one-line hint for actions this slice does not implement.
/// </summary>
public sealed class StatusViewModel : ObservableObject
{
    private string _hudText = "starting...";
    private string _hint = string.Empty;

    /// <summary>Unsaved-project caption; the persistence slice makes it state-driven instead of constant.</summary>
    public string ProjectText => "Несохранённый проект...";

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
