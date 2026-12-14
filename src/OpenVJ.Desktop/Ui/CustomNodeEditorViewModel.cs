using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>One declared argument row inside <see cref="CustomNodeEditorViewModel"/>.</summary>
public sealed class CustomArgViewModel : ObservableObject
{
    private readonly Action _changed;
    private string _name;
    private string _defaultText;

    public CustomArgViewModel(string name, float defaultValue, Action changed, Action<CustomArgViewModel> remove)
    {
        _name = name;
        _defaultText = FormatDefault(defaultValue);
        _changed = changed;
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
                _changed();
        }
    }

    public string DefaultText
    {
        get => _defaultText;
        set
        {
            if (SetProperty(ref _defaultText, value ?? string.Empty))
                _changed();
        }
    }

    public ICommand RemoveCommand { get; }

    public bool TryGetDefault(out float value)
        => float.TryParse(DefaultText.Trim().Replace(',', '.'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    internal static string FormatDefault(float value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// Inspector editor for custom function nodes (<c>fx.custom</c> / <c>ctrl.custom</c>): code body, input name,
/// scalar argument list (max 8), live validation, and an explicit Apply that publishes the new
/// <see cref="CustomNodeData"/> to the scene graph (which pushes it to the running engine).
/// </summary>
public sealed class CustomNodeEditorViewModel : ObservableObject
{
    private readonly CustomNodeDomain _domain;
    private readonly Action<CustomNodeData>? _onApply;
    private string _code;
    private string _inputName;
    private string _errorText = string.Empty;
    private string _statusText = string.Empty;

    public CustomNodeEditorViewModel(
        NodeViewModel node,
        CustomNodeDomain domain,
        Action<CustomNodeData>? onApply)
    {
        ArgumentNullException.ThrowIfNull(node);
        _domain = domain;
        _onApply = onApply;
        CustomNodeData data = node.Custom
            ?? new CustomNodeData(
                domain == CustomNodeDomain.Video ? string.Empty : CustomNodeData.CreateDefault(domain).Code,
                domain == CustomNodeDomain.Video
                    ? CustomNodeRules.DefaultVideoInputName
                    : CustomNodeRules.DefaultControlInputName,
                Array.Empty<CustomArg>());
        _code = data.Code;
        _inputName = data.InputName;
        foreach (CustomArg arg in data.Args)
            Args.Add(new CustomArgViewModel(arg.Name, arg.Default, Revalidate, RemoveArg));
        AddArgCommand = new RelayCommand(AddArg);
        ApplyCommand = new RelayCommand(Apply);
        Revalidate();
    }

    public string Title => _domain == CustomNodeDomain.Video ? "Пользовательская функция" : "Своя формула";

    public string CodeHint => _domain == CustomNodeDomain.Video
        ? "Тело SkSL. Доступны вход In, аргументы, Out (копия входа), p, uResolution, uTime. Пустой код — без изменений."
        : "Выражение от in и аргументов: + - * / % ^, ?:, сравнения, && || !, sin, cos, clamp, lerp, smoothstep и др.";

    public string CodePlaceholder => _domain == CustomNodeDomain.Video
        ? "// Например:\nOut.rgb *= 1.0 + amount;"
        : "in * amount + bias";

    public string InputLabel => _domain == CustomNodeDomain.Video ? "Имя входа" : "Имя переменной входа";

    public string Code
    {
        get => _code;
        set
        {
            if (SetProperty(ref _code, value ?? string.Empty))
            {
                StatusMessage = string.Empty;
                Revalidate();
            }
        }
    }

    public string InputName
    {
        get => _inputName;
        set
        {
            if (SetProperty(ref _inputName, value ?? string.Empty))
            {
                StatusMessage = string.Empty;
                Revalidate();
            }
        }
    }

    public ObservableCollection<CustomArgViewModel> Args { get; } = new();

    public bool CanAddArg => Args.Count < CustomNodeRules.MaxArgs;

    public ICommand AddArgCommand { get; }

    public ICommand ApplyCommand { get; }

    /// <summary>User-facing validation error; empty when the current editor content is valid.</summary>
    public string ErrorMessage
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => ErrorMessage.Length > 0;

    /// <summary>Success/status hint (what Apply will do, or that the current content is valid).</summary>
    public string StatusMessage
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
                OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => StatusMessage.Length > 0;

    public bool IsVideo => _domain == CustomNodeDomain.Video;

    private void AddArg()
    {
        if (!CanAddArg)
            return;
        string name = NextArgName();
        Args.Add(new CustomArgViewModel(name, 0f, Revalidate, RemoveArg));
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(CanAddArg));
        Revalidate();
    }

    private void RemoveArg(CustomArgViewModel arg)
    {
        if (Args.Remove(arg))
        {
            StatusMessage = string.Empty;
            OnPropertyChanged(nameof(CanAddArg));
            Revalidate();
        }
    }

    private string NextArgName()
    {
        for (int i = 1; i <= CustomNodeRules.MaxArgs + 1; i++)
        {
            string candidate = $"a{i}";
            bool taken = false;
            for (int j = 0; j < Args.Count; j++)
            {
                if (string.Equals(Args[j].Name, candidate, StringComparison.Ordinal))
                {
                    taken = true;
                    break;
                }
            }

            if (!taken)
                return candidate;
        }

        return $"a{Args.Count + 1}";
    }

    private bool TryBuild(out CustomNodeData data)
    {
        List<CustomArg> args = new(Args.Count);
        for (int i = 0; i < Args.Count; i++)
        {
            CustomArgViewModel row = Args[i];
            if (!row.TryGetDefault(out float defaultValue))
            {
                data = null!;
                ErrorMessage = $"Аргумент «{row.Name}»: значение по умолчанию должно быть числом.";
                return false;
            }

            args.Add(new CustomArg(row.Name.Trim(), defaultValue));
        }

        data = new CustomNodeData(Code, InputName.Trim(), args);
        string? ruleError = CustomNodeRules.Validate(data, _domain);
        if (ruleError is not null)
        {
            ErrorMessage = ruleError;
            return false;
        }

        if (_domain == CustomNodeDomain.Control
            && !CustomExpression.TryParse(Code, data.InputName, data.ArgNames(), out _, out string? parseError))
        {
            ErrorMessage = parseError ?? "Ошибка выражения.";
            return false;
        }

        ErrorMessage = string.Empty;
        return true;
    }

    private void Revalidate()
    {
        if (Args.Count > CustomNodeRules.MaxArgs)
        {
            ErrorMessage = $"Не больше {CustomNodeRules.MaxArgs} аргументов.";
            StatusMessage = string.Empty;
            return;
        }

        bool valid = TryBuild(out CustomNodeData data);
        if (!valid)
        {
            StatusMessage = string.Empty;
            return;
        }

        StatusMessage = _domain == CustomNodeDomain.Control
            ? "Выражение корректно."
            : string.IsNullOrWhiteSpace(data.Code)
                ? "Пустой код — кадр проходит без изменений."
                : "Имена корректны. Нажмите «Применить», чтобы скомпилировать SkSL (ошибки компиляции попадут в журнал).";
    }

    /// <summary>[Command] Publishes the edited data to the scene graph when validation passes.</summary>
    public void Apply()
    {
        if (!TryBuild(out CustomNodeData data))
        {
            StatusMessage = string.Empty;
            return;
        }

        _onApply?.Invoke(data);
        StatusMessage = "Применено.";
    }
}
