namespace OpenVJ.Control.Transport;

/// <summary>Auto-degradation ladder (spec §15.2): steps are only entered downwards on sustained overload.</summary>
public enum DegradeLevel : byte
{
    Full = 0,
    HalfRes = 1,
    HalfResMaskQuarter = 2,
    HalfRate = 3,
}

/// <summary>
/// Rolling p95 frame-budget watchdog (spec §15.2): steps down after 3 consecutive over-budget windows and only
/// steps back up after 5 seconds of sustained headroom, so the render never flickers between resolutions.
/// All timing flows through <see cref="TimeProvider"/> for deterministic unit tests.
/// </summary>
public sealed class AutoDegradeController
{
    private const int TriggerWindows = 3;
    private const double RecoveryWindowSeconds = 5.0;
    private const double RecoveryHeadroomRatio = 0.85;

    private readonly TimeProvider _time;
    private double _budgetMs;
    private readonly object _gate = new();

    private bool _enabled = true;
    private DegradeLevel _level = DegradeLevel.Full;
    private int _overBudgetStreak;
    private long _healthySinceTimestamp;
    private bool _trackingHealthy;

    public AutoDegradeController(TimeProvider time, double budgetMs = 16.67)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        if (!double.IsFinite(budgetMs) || budgetMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(budgetMs), "Frame budget must be positive and finite.");

        _budgetMs = budgetMs;
    }

    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            lock (_gate)
            {
                _enabled = value;
                if (!value)
                    ResetLocked();
            }
        }
    }

    /// <summary>[Query] Active frame budget in ms (follows the Output pacing rate; see RenderLoop).</summary>
    public double BudgetMs { get { lock (_gate) return _budgetMs; } }

    /// <summary>[Command] Retunes the frame budget when the Output pacing rate changes, so a 30 fps target
    /// tolerates 20 ms frames instead of degrading against a hard-coded 60 fps budget.</summary>
    public void SetBudgetMs(double budgetMs)
    {
        if (!double.IsFinite(budgetMs) || budgetMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(budgetMs), "Frame budget must be positive and finite.");

        lock (_gate)
            _budgetMs = budgetMs;
    }

    public DegradeLevel Level { get { lock (_gate) return _level; } }

    public float ResolutionScale { get { lock (_gate) return _level == DegradeLevel.Full ? 1f : 0.5f; } }

    public int MaskInterval
    {
        get
        {
            lock (_gate)
            {
                return _level switch
                {
                    DegradeLevel.HalfResMaskQuarter => 4,
                    DegradeLevel.HalfRate => 8,
                    _ => 2,
                };
            }
        }
    }

    public int FrameDivisor { get { lock (_gate) return _level == DegradeLevel.HalfRate ? 2 : 1; } }

    public string Label
    {
        get
        {
            lock (_gate)
            {
                return _level switch
                {
                    DegradeLevel.HalfRes => "AUTO 1/2-res",
                    DegradeLevel.HalfResMaskQuarter => "AUTO 1/2-res · mask/4",
                    DegradeLevel.HalfRate => "AUTO 1/2-rate",
                    _ => string.Empty,
                };
            }
        }
    }

    /// <summary>[Command] Evaluates one rolling p95 sample and updates the active degradation tier.</summary>
    public DegradeLevel Observe(double p95Ms)
    {
        lock (_gate)
        {
            if (!_enabled || !double.IsFinite(p95Ms) || p95Ms <= 0)
                return _level;

            if (p95Ms > _budgetMs)
            {
                _trackingHealthy = false;
                _overBudgetStreak++;
                if (_overBudgetStreak >= TriggerWindows && _level < DegradeLevel.HalfRate)
                {
                    _level++;
                    _overBudgetStreak = 0;
                }

                return _level;
            }

            _overBudgetStreak = 0;
            if (_level == DegradeLevel.Full || p95Ms > _budgetMs * RecoveryHeadroomRatio)
            {
                _trackingHealthy = false;
                return _level;
            }

            long now = _time.GetTimestamp();
            if (!_trackingHealthy)
            {
                _trackingHealthy = true;
                _healthySinceTimestamp = now;
                return _level;
            }

            if (_time.GetElapsedTime(_healthySinceTimestamp, now).TotalSeconds >= RecoveryWindowSeconds)
            {
                _level--;
                _healthySinceTimestamp = now;
            }

            return _level;
        }
    }

    public void Reset()
    {
        lock (_gate)
            ResetLocked();
    }

    private void ResetLocked()
    {
        _level = DegradeLevel.Full;
        _overBudgetStreak = 0;
        _trackingHealthy = false;
    }
}
