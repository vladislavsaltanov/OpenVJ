using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>Catalog option shown in the <c>+ Операция</c> picker of <see cref="CombineRackViewModel"/>.</summary>
public sealed record CombineStepOption(CombineStepOp Op, string Title, string Symbol);

/// <summary>
/// Dynamic operation stack view-model for <c>ctrl.combine</c> («Комбайн сигналов»): replaces a wall of static
/// sliders with an ordered <c>+ Операция</c> pipeline and real-time input, per-step, and output readouts.
/// </summary>
public sealed class CombineRackViewModel : ObservableObject
{
    public const int MaxSteps = 6;
    private const int OpSlot = 0;
    private const int StepCountSlot = 1;
    private const int FirstStepSlot = 2;

    private readonly int _nodeSlot;
    private readonly string _nodeInstanceId;
    private readonly Action<FrameCommand> _send;
    private readonly Action<string, ParamValue>? _onParamChanged;
    private readonly ControlEdge?[] _wiredInputs = new ControlEdge?[4];

    private int _combineModeIndex;
    private string _inputSummaryText = "Входы: нет подключений";
    private string _outputValueText = "—";
    private string _gateText = "Gate: —";

    public CombineRackViewModel(
        NodeViewModel node,
        Action<FrameCommand> send,
        Action<string, ParamValue>? onParamChanged = null,
        IReadOnlyList<ControlEdge>? incomingEdges = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(send);

        _nodeSlot = node.Slot;
        _nodeInstanceId = node.InstanceId;
        _send = send;
        _onParamChanged = onParamChanged;

        if (incomingEdges is not null)
        {
            for (int i = 0; i < incomingEdges.Count; i++)
            {
                ControlEdge edge = incomingEdges[i];
                if (edge.Bypass)
                    continue;
                int portIndex = edge.ToTargetId switch
                {
                    "in0" => 0,
                    "in1" => 1,
                    "in2" => 2,
                    "in3" => 3,
                    _ => -1,
                };
                if (portIndex >= 0)
                    _wiredInputs[portIndex] = edge;
            }
        }

        CombineModeOptions = ["Sum", "Average", "Multiply", "Min", "Max", "Subtract (1-2)"];
        StepOptions =
        [
            new(CombineStepOp.Multiply, "Умножить (×)", "×"),
            new(CombineStepOp.Add, "Сложить (+)", "+"),
            new(CombineStepOp.Subtract, "Вычесть (−)", "−"),
            new(CombineStepOp.Divide, "Делить (÷)", "÷"),
            new(CombineStepOp.Smooth, "Сглаживание (мс)", "~"),
            new(CombineStepOp.Clamp, "Ограничить (Мин..Макс)", "[]"),
            new(CombineStepOp.Invert, "Инверсия (1 − x)", "!"),
            new(CombineStepOp.Gate, "Порог (Gate)", "≥"),
        ];

        _combineModeIndex = node.Params.TryGetValue("op", out ParamValue opVal)
            ? Math.Clamp((int)MathF.Round(opVal.X), 0, CombineModeOptions.Count - 1)
            : 0;

        int stepCount = node.Params.TryGetValue("stepCount", out ParamValue countVal)
            ? Math.Clamp((int)MathF.Round(countVal.X), 0, MaxSteps)
            : 0;

        for (int i = 0; i < stepCount; i++)
        {
            ParamValue cfg = node.Params.TryGetValue($"step{i}", out ParamValue stored)
                ? stored
                : new ParamValue(0f, 1f, 1f, 1f);
            Steps.Add(CreateStepVm(i, cfg));
        }

        AddStepCommand = new RelayCommand<CombineStepOption>(opt =>
        {
            if (opt is not null)
                AddStep(opt.Op);
        });
    }

    public IReadOnlyList<string> CombineModeOptions { get; }

    public IReadOnlyList<CombineStepOption> StepOptions { get; }

    public ObservableCollection<CombineStepViewModel> Steps { get; } = new();

    public ICommand AddStepCommand { get; }

    public bool CanAddStep => Steps.Count < MaxSteps;

    public bool HasSteps => Steps.Count > 0;

    public bool HasNoSteps => Steps.Count == 0;

    public int CombineModeIndex
    {
        get => _combineModeIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, CombineModeOptions.Count - 1);
            if (!SetProperty(ref _combineModeIndex, clamped))
                return;

            _onParamChanged?.Invoke("op", ParamValue.Of(clamped));
            _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, OpSlot, clamped, float.NaN));
            Tick(null);
        }
    }

    public string InputSummaryText
    {
        get => _inputSummaryText;
        private set => SetProperty(ref _inputSummaryText, value);
    }

    public string OutputValueText
    {
        get => _outputValueText;
        private set => SetProperty(ref _outputValueText, value);
    }

    public string GateText
    {
        get => _gateText;
        private set => SetProperty(ref _gateText, value);
    }

    /// <summary>[Command] Appends one operation with clean defaults to the stack.</summary>
    public CombineStepViewModel? AddStep(CombineStepOp op)
    {
        if (Steps.Count >= MaxSteps)
            return null;

        ParamValue defaults = DefaultConfigFor(op);
        CombineStepViewModel step = CreateStepVm(Steps.Count, defaults);
        Steps.Add(step);
        SyncAllStepsToEngine();
        NotifyStackShape();
        return step;
    }

    /// <summary>[Command] Removes one operation from the stack and shifts remaining slots.</summary>
    public void RemoveStep(CombineStepViewModel step)
    {
        if (!Steps.Remove(step))
            return;

        ReindexSteps();
        SyncAllStepsToEngine();
        NotifyStackShape();
    }

    /// <summary>[Command] Reorders a step up (-1) or down (+1) in the pipeline.</summary>
    public void MoveStep(CombineStepViewModel step, int delta)
    {
        int index = Steps.IndexOf(step);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= Steps.Count)
            return;

        Steps.Move(index, target);
        ReindexSteps();
        SyncAllStepsToEngine();
    }

    /// <summary>[Command] Refreshes live incoming values, per-step preview values, and final output telemetry.</summary>
    public void Tick(IReadOnlyDictionary<string, float>? portLevels)
    {
        bool hasAnyInput = TryComputeCombinedBase(portLevels, out float current, out string inputSummary);
        InputSummaryText = inputSummary;

        for (int i = 0; i < Steps.Count; i++)
        {
            CombineStepViewModel step = Steps[i];
            if (!hasAnyInput)
            {
                step.LiveResultText = "→ —";
                continue;
            }

            if (step.Enabled)
            {
                current = step.EvaluatePreview(current);
                step.LiveResultText = "→ " + FormatScalar(current);
            }
            else
            {
                step.LiveResultText = "→ " + FormatScalar(current) + " (bypass)";
            }
        }

        if (portLevels is not null
            && portLevels.TryGetValue(_nodeInstanceId + "/out", out float engineOut)
            && float.IsFinite(engineOut))
        {
            OutputValueText = FormatScalar(engineOut);
        }
        else
        {
            OutputValueText = hasAnyInput ? FormatScalar(current) : "—";
        }

        if (portLevels is not null
            && portLevels.TryGetValue(_nodeInstanceId + "/gate", out float engineGate)
            && float.IsFinite(engineGate))
        {
            GateText = engineGate >= 0.5f ? "Gate: 1" : "Gate: 0";
        }
        else
        {
            GateText = hasAnyInput ? (current >= 0.5f ? "Gate: 1" : "Gate: 0") : "Gate: —";
        }
    }

    private CombineStepViewModel CreateStepVm(int index, ParamValue cfg)
        => new(
            index,
            cfg,
            onChanged: step => PushStep(step),
            onMoveUp: step => MoveStep(step, -1),
            onMoveDown: step => MoveStep(step, 1),
            onRemove: RemoveStep);

    private void ReindexSteps()
    {
        for (int i = 0; i < Steps.Count; i++)
            Steps[i].Index = i;
    }

    private void NotifyStackShape()
    {
        OnPropertyChanged(nameof(CanAddStep));
        OnPropertyChanged(nameof(HasSteps));
        OnPropertyChanged(nameof(HasNoSteps));
    }

    private void SyncAllStepsToEngine()
    {
        int count = Steps.Count;
        _onParamChanged?.Invoke("stepCount", ParamValue.Of(count));
        _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, StepCountSlot, count, float.NaN));

        for (int i = 0; i < count; i++)
            PushStep(Steps[i]);
    }

    private void PushStep(CombineStepViewModel step)
    {
        if ((uint)step.Index >= MaxSteps)
            return;

        ParamValue packed = step.ToParamValue();
        _onParamChanged?.Invoke($"step{step.Index}", packed);

        int slotBase = FirstStepSlot + step.Index * 4;
        _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, slotBase, packed.X, packed.Y));
        _send(new FrameCommand(CommandKind.SetParam, _nodeSlot, slotBase + 2, packed.Z, packed.W));
    }

    private bool TryComputeCombinedBase(IReadOnlyDictionary<string, float>? portLevels, out float combined, out string summary)
    {
        float sum = 0f;
        float product = 1f;
        float minVal = float.MaxValue;
        float maxVal = float.MinValue;
        float sub = 0f;
        int wiredCount = 0;
        int liveCount = 0;
        List<string> parts = new(4);

        for (int i = 0; i < 4; i++)
        {
            if (_wiredInputs[i] is not { } edge)
                continue;

            wiredCount++;
            if (portLevels is null
                || !portLevels.TryGetValue(edge.FromInstanceId + "/" + edge.FromPortId, out float raw)
                || !float.IsFinite(raw))
            {
                parts.Add($"In {i + 1}: —");
                continue;
            }

            float windowed = ModMap.Window(raw, edge.RangeMin, edge.RangeMax);
            float val = ModMap.Signed(ModMap.Apply(edge.Curve, windowed), edge.Bipolar) * edge.Amount + edge.Offset;
            parts.Add($"In {i + 1}: {FormatScalar(val)}");

            sum += val;
            product *= val;
            if (val < minVal)
                minVal = val;
            if (val > maxVal)
                maxVal = val;
            sub = liveCount == 0 ? val : sub - val;
            liveCount++;
        }

        if (wiredCount == 0)
        {
            combined = 0f;
            summary = "Входы: нет подключений";
            return false;
        }

        if (liveCount == 0)
        {
            combined = 0f;
            summary = string.Join(" · ", parts);
            return false;
        }

        combined = _combineModeIndex switch
        {
            1 => sum / liveCount,
            2 => product,
            3 => minVal,
            4 => maxVal,
            5 => sub,
            _ => sum,
        };
        if (!float.IsFinite(combined))
            combined = 0f;

        summary = liveCount > 1
            ? $"{string.Join(" · ", parts)} = {FormatScalar(combined)}"
            : string.Join(" · ", parts);
        return true;
    }

    internal static ParamValue DefaultConfigFor(CombineStepOp op) => op switch
    {
        CombineStepOp.Multiply => new ParamValue((float)op, 2f, 0f, 1f),
        CombineStepOp.Add => new ParamValue((float)op, 0.25f, 0f, 1f),
        CombineStepOp.Subtract => new ParamValue((float)op, 0.25f, 0f, 1f),
        CombineStepOp.Divide => new ParamValue((float)op, 2f, 0f, 1f),
        CombineStepOp.Smooth => new ParamValue((float)op, 80f, 0f, 1f),
        CombineStepOp.Clamp => new ParamValue((float)op, 0f, 1f, 1f),
        CombineStepOp.Invert => new ParamValue((float)op, 0f, 0f, 1f),
        CombineStepOp.Gate => new ParamValue((float)op, 0.5f, 0f, 1f),
        _ => new ParamValue(0f, 1f, 0f, 1f),
    };

    private static string FormatScalar(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
}

/// <summary>One editable operation step inside <see cref="CombineRackViewModel"/>.</summary>
public sealed class CombineStepViewModel : ObservableObject
{
    private readonly Action<CombineStepViewModel> _onChanged;
    private int _index;
    private CombineStepOp _op;
    private double _arg1;
    private double _arg2;
    private bool _enabled;
    private string _liveResultText = "→ —";

    internal CombineStepViewModel(
        int index,
        ParamValue config,
        Action<CombineStepViewModel> onChanged,
        Action<CombineStepViewModel> onMoveUp,
        Action<CombineStepViewModel> onMoveDown,
        Action<CombineStepViewModel> onRemove)
    {
        _index = index;
        _onChanged = onChanged;
        _op = (CombineStepOp)Math.Clamp((int)MathF.Round(config.X), 0, (int)CombineStepOp.Gate);
        _arg1 = float.IsFinite(config.Y) ? config.Y : 0f;
        _arg2 = float.IsFinite(config.Z) ? config.Z : 1f;
        _enabled = config.W >= 0.5f;

        MoveUpCommand = new RelayCommand(() => onMoveUp(this));
        MoveDownCommand = new RelayCommand(() => onMoveDown(this));
        RemoveCommand = new RelayCommand(() => onRemove(this));
    }

    public int Index
    {
        get => _index;
        internal set
        {
            if (SetProperty(ref _index, value))
                OnPropertyChanged(nameof(Header));
        }
    }

    public CombineStepOp Op => _op;

    public string Header => $"{_index + 1}. {TitleOf(_op)}";

    public bool ShowArg1 => _op != CombineStepOp.Invert;

    public bool ShowArg2 => _op == CombineStepOp.Clamp;

    public string Arg1Label => _op switch
    {
        CombineStepOp.Multiply => "Множитель",
        CombineStepOp.Add => "Прибавить",
        CombineStepOp.Subtract => "Вычесть",
        CombineStepOp.Divide => "Делитель",
        CombineStepOp.Smooth => "Время (мс)",
        CombineStepOp.Clamp => "Мин",
        CombineStepOp.Gate => "Порог",
        _ => string.Empty,
    };

    public string Arg2Label => "Макс";

    public double Arg1Min => _op switch
    {
        CombineStepOp.Smooth => 0,
        CombineStepOp.Gate => 0,
        _ => -4,
    };

    public double Arg1Max => _op switch
    {
        CombineStepOp.Smooth => 2000,
        CombineStepOp.Gate => 1,
        _ => 4,
    };

    public double Arg1Step => _op == CombineStepOp.Smooth ? 5 : 0.05;

    public double Arg2Min => -4;

    public double Arg2Max => 4;

    public double Arg2Step => 0.05;

    public double Arg1
    {
        get => _arg1;
        set
        {
            double clamped = Math.Clamp(value, Arg1Min, Arg1Max);
            if (!SetProperty(ref _arg1, clamped))
                return;

            OnPropertyChanged(nameof(Arg1Text));
            _onChanged(this);
        }
    }

    public double Arg2
    {
        get => _arg2;
        set
        {
            double clamped = Math.Clamp(value, Arg2Min, Arg2Max);
            if (!SetProperty(ref _arg2, clamped))
                return;

            OnPropertyChanged(nameof(Arg2Text));
            _onChanged(this);
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (SetProperty(ref _enabled, value))
                _onChanged(this);
        }
    }

    public string Arg1Text => _op == CombineStepOp.Smooth
        ? Math.Round(_arg1).ToString("0", CultureInfo.InvariantCulture)
        : _arg1.ToString("0.00", CultureInfo.InvariantCulture);

    public string Arg2Text => _arg2.ToString("0.00", CultureInfo.InvariantCulture);

    public string LiveResultText
    {
        get => _liveResultText;
        internal set => SetProperty(ref _liveResultText, value);
    }

    public ICommand MoveUpCommand { get; }

    public ICommand MoveDownCommand { get; }

    public ICommand RemoveCommand { get; }

    public ParamValue ToParamValue() => new((float)_op, (float)_arg1, (float)_arg2, _enabled ? 1f : 0f);

    /// <summary>[Query] Evaluates this step analytically for per-step live preview in the inspector.</summary>
    public float EvaluatePreview(float input)
    {
        float a1 = (float)_arg1;
        float a2 = (float)_arg2;
        float result = _op switch
        {
            CombineStepOp.Multiply => input * a1,
            CombineStepOp.Add => input + a1,
            CombineStepOp.Subtract => input - a1,
            CombineStepOp.Divide => MathF.Abs(a1) < 1e-6f ? 0f : input / a1,
            CombineStepOp.Smooth => input,
            CombineStepOp.Clamp => Math.Clamp(input, MathF.Min(a1, a2), MathF.Max(a1, a2)),
            CombineStepOp.Invert => 1f - input,
            CombineStepOp.Gate => input >= a1 ? 1f : 0f,
            _ => input,
        };
        return float.IsFinite(result) ? result : 0f;
    }

    private static string TitleOf(CombineStepOp op) => op switch
    {
        CombineStepOp.Multiply => "Умножить (×)",
        CombineStepOp.Add => "Сложить (+)",
        CombineStepOp.Subtract => "Вычесть (−)",
        CombineStepOp.Divide => "Делить (÷)",
        CombineStepOp.Smooth => "Сглаживание",
        CombineStepOp.Clamp => "Ограничить",
        CombineStepOp.Invert => "Инверсия (1 − x)",
        CombineStepOp.Gate => "Порог (Gate)",
        _ => op.ToString(),
    };
}
