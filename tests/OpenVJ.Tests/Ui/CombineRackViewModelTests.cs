using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Tests for <see cref="CombineRackViewModel"/>: clean default state, adding/editing/reordering/removing
/// operations, command/param syncing, live per-step &amp; output readouts, and <see cref="NodeViewModel.LiveSignalText"/>.
/// </summary>
public sealed class CombineRackViewModelTests
{
    [Fact]
    public void AddEditMoveRemoveSteps_SyncsCommandsAndParams()
    {
        SceneNode combine = new("c_comb", NodeKind.ControlProcessor, ControlNodeCatalog.CombineId, true,
            ControlNodeCatalog.DefaultParamsFor(ControlNodeCatalog.CombineId));
        NodeViewModel nodeVm = new(4, combine, "Комбайн сигналов", hasParams: true, _ => { }, _ => { });

        List<FrameCommand> commands = new();
        Dictionary<string, ParamValue> savedParams = new();
        CombineRackViewModel rack = new(
            nodeVm,
            cmd => commands.Add(cmd),
            (id, val) => savedParams[id] = val);

        // Clean initial state: 0 steps, + button available.
        Assert.Empty(rack.Steps);
        Assert.True(rack.CanAddStep);
        Assert.True(rack.HasNoSteps);

        // Add Multiply x2 and Add +0.5.
        CombineStepViewModel? mul = rack.AddStep(CombineStepOp.Multiply);
        CombineStepViewModel? add = rack.AddStep(CombineStepOp.Add);
        Assert.NotNull(mul);
        Assert.NotNull(add);
        Assert.Equal(2, rack.Steps.Count);
        Assert.Equal(2f, savedParams["stepCount"].X);
        Assert.Equal((float)CombineStepOp.Multiply, savedParams["step0"].X);
        Assert.Equal(2f, savedParams["step0"].Y);

        // Edit multiplier -> 3.5.
        mul!.Arg1 = 3.5;
        Assert.Equal(3.5f, savedParams["step0"].Y);
        Assert.Contains(commands, c => c.Kind == CommandKind.SetParam && c.Slot == 4 && c.ParamIndex == 2 && c.Value2 == 3.5f);

        // Reorder Add above Multiply.
        rack.MoveStep(add!, -1);
        Assert.Equal(CombineStepOp.Add, rack.Steps[0].Op);
        Assert.Equal(CombineStepOp.Multiply, rack.Steps[1].Op);
        Assert.Equal((float)CombineStepOp.Add, savedParams["step0"].X);
        Assert.Equal((float)CombineStepOp.Multiply, savedParams["step1"].X);

        // Remove first step -> count drops to 1 and step0 becomes Multiply.
        rack.RemoveStep(add!);
        Assert.Single(rack.Steps);
        Assert.Equal(1f, savedParams["stepCount"].X);
        Assert.Equal((float)CombineStepOp.Multiply, savedParams["step0"].X);
    }

    [Fact]
    public void Tick_ComputesLiveInputPerStepAndOutputReadouts()
    {
        SceneNode combine = new("c_comb", NodeKind.ControlProcessor, ControlNodeCatalog.CombineId, true,
            new Dictionary<string, ParamValue>
            {
                ["op"] = 0f,
                ["stepCount"] = 2f,
                ["step0"] = new ParamValue((float)CombineStepOp.Multiply, 2f, 0f, 1f),
                ["step1"] = new ParamValue((float)CombineStepOp.Add, 0.25f, 0f, 1f),
            });
        NodeViewModel nodeVm = new(0, combine, "Комбайн сигналов", hasParams: true, _ => { }, _ => { });
        ControlEdge[] edges =
        [
            new("c_lfo", "value", "c_comb", "in0", Amount: 1f, Bipolar: false),
        ];

        CombineRackViewModel rack = new(nodeVm, _ => { }, incomingEdges: edges);
        Dictionary<string, float> levels = new()
        {
            ["c_lfo/value"] = 0.40f,
            ["c_comb/out"] = 1.05f,
            ["c_comb/gate"] = 1f,
        };

        rack.Tick(levels);

        Assert.Equal("In 1: 0.40", rack.InputSummaryText);
        Assert.Equal("→ 0.80", rack.Steps[0].LiveResultText);
        Assert.Equal("→ 1.05", rack.Steps[1].LiveResultText);
        Assert.Equal("1.05", rack.OutputValueText);
        Assert.Equal("Gate: 1", rack.GateText);

        // NodeViewModel keeps unclamped numeric text while bar width clamps to 0..1.
        nodeVm.LiveSignal = 1.42;
        Assert.Equal("1.42", nodeVm.LiveSignalText);
        Assert.Equal(1.0, nodeVm.LiveSignal);
    }
}
