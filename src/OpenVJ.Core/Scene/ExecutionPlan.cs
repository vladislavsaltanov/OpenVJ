namespace OpenVJ.Core.Scene;

/// <summary>
/// One scheduled node. <see cref="InputSteps"/> is indexed by graph port: a value of <c>-1</c> means the port
/// is not wired, and merge port <c>k</c> (0..3) is contract merge port <c>k + 1</c>.
/// </summary>
public readonly record struct PlanStep(
    int NodeIndex,
    NodeKind Kind,
    string InstanceId,
    string EffectId,
    bool Enabled,
    int[] InputSteps,
    int OutputSlot,
    bool RequiresPersonMask,
    int HistoryFramesRequired);

/// <summary>
/// Immutable result of compiling a graph: the execution order, one slot per live intermediate texture and the
/// requirements the shell has to satisfy before the frame starts (mask pass, history ring depth).
/// </summary>
public sealed class ExecutionPlan
{
    private readonly PlanStep[] _steps;

    internal ExecutionPlan(PlanStep[] steps, int terminalSlot, int slotCount, int graphNodeCount = -1)
    {
        _steps = steps;
        TerminalSlot = terminalSlot;
        SlotCount = slotCount;
        GraphNodeCount = graphNodeCount >= 0 ? graphNodeCount : steps.Length;
    }

    /// <summary>Plan of a scheduler that has no scene applied yet — nothing to draw, nothing to rent.</summary>
    public static ExecutionPlan Empty { get; } = new(Array.Empty<PlanStep>(), -1, 0, 0);

    public IReadOnlyList<PlanStep> Steps => _steps;

    /// <summary>Slot holding the graph output, or <c>-1</c> when the scene has no wired output node.</summary>
    public int TerminalSlot { get; }

    /// <summary>Maximum number of simultaneously live intermediate textures (computed, not a step count).</summary>
    public int SlotCount { get; }

    /// <summary>Total node count in the source <see cref="SceneGraph"/> including compile-time collapsed reroutes.</summary>
    internal int GraphNodeCount { get; }

    public bool RequiresPersonMask { get; private set; }

    public int HistoryFramesRequired { get; private set; }

    /// <summary>
    /// [Command] Engine-internal. Only live instances know their mask and history requirements (they may depend
    /// on parameters), so the scheduler binds them right after it rebuilds instances; compile leaves them zero
    /// and this method keeps the plan the single source of truth for the shell.
    /// </summary>
    internal void BindRequirements(bool requiresPersonMask, int historyFramesRequired)
    {
        RequiresPersonMask = requiresPersonMask;
        HistoryFramesRequired = historyFramesRequired;
    }

    /// <summary>[Command] Engine-internal: records what one step's instance needs if that step runs.</summary>
    internal void BindStepRequirements(int step, bool requiresPersonMask, int historyFramesRequired)
        => _steps[step] = _steps[step] with
        {
            RequiresPersonMask = requiresPersonMask,
            HistoryFramesRequired = historyFramesRequired,
        };

    internal void SetStepEnabled(int step, bool enabled)
        => _steps[step] = _steps[step] with { Enabled = enabled };
}
