using OpenVJ.Core.Scene;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Graph → plan compilation (plan task 1 / spec §6.2.3): a stable order, one slot per live intermediate and a
/// computed (not counted) slot budget, so the frame path never rents a texture it does not need.
/// </summary>
public sealed class SceneCompilerTests
{
    [Fact]
    public void Diamond_CompilesToKahnOrder_EachNodeOnce()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("a", "src.camera.1"),
                SceneFixtures.Effect("b", "fx.glitch"),
                SceneFixtures.Effect("c", "fx.glitch"),
                SceneFixtures.Merge("d"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("a", "b"),
                SceneFixtures.Edge("a", "c"),
                SceneFixtures.Edge("b", "d", 0),
                SceneFixtures.Edge("c", "d", 1),
                SceneFixtures.Edge("d", "out"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.Equal(new[] { "a", "b", "c", "d", "out" }, plan.Steps.Select(step => step.InstanceId).ToArray());
        for (int step = 0; step < plan.Steps.Count; step++)
        {
            foreach (int input in plan.Steps[step].InputSteps)
            {
                if (input < 0)
                    continue;
                Assert.True(input < step, $"'{plan.Steps[step].InstanceId}' runs before its own input");
            }
        }
    }

    [Fact]
    public void Diamond_OrdersMergePortsInGraphOrder()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("a", "src.camera.1"),
                SceneFixtures.Effect("b", "fx.glitch"),
                SceneFixtures.Effect("c", "fx.glitch"),
                SceneFixtures.Merge("d"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("a", "b"),
                SceneFixtures.Edge("a", "c"),
                SceneFixtures.Edge("b", "d", 0),
                SceneFixtures.Edge("c", "d", 1),
                SceneFixtures.Edge("d", "out"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.Equal(5, plan.Steps.Count);
        Assert.Equal("core.merge", plan.Steps[3].EffectId);
        Assert.Equal(1, plan.Steps[3].InputSteps[0]);
        Assert.Equal(2, plan.Steps[3].InputSteps[1]);
        Assert.Equal(-1, plan.Steps[3].InputSteps[2]);
        Assert.Equal(-1, plan.Steps[3].InputSteps[3]);
        Assert.Equal(plan.Steps[3].OutputSlot, plan.TerminalSlot);
    }

    [Fact]
    public void ChainOfFiveEffects_ReusesTwoIntermediates()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Effect("a", "fx.glitch"),
                SceneFixtures.Effect("b", "fx.glitch"),
                SceneFixtures.Effect("c", "fx.glitch"),
                SceneFixtures.Effect("d", "fx.glitch"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("a", "b"),
                SceneFixtures.Edge("b", "c"),
                SceneFixtures.Edge("c", "d"),
                SceneFixtures.Edge("d", "e"),
                SceneFixtures.Edge("e", "out"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.Equal(2, plan.SlotCount); // ping-pong: a slot is free as soon as its last consumer ran
        Assert.Equal(plan.Steps[4].OutputSlot, plan.TerminalSlot);
    }

    [Fact]
    public void GraphWithoutOutput_IsRejected()
    {
        SceneCompiler compiler = SceneFixtures.Compiler();
        SceneGraph graph = SceneGraph.Create(
            [SceneFixtures.Source("a", "src.camera.1")], Array.Empty<SceneEdge>());

        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            compiler.Compile(graph);
        });

        Assert.Contains("output", error.Message);
    }

    [Fact]
    public void SecondOutputNode_IsWiredButIgnored()
    {
        SceneCompiler compiler = SceneFixtures.Compiler();
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("a", "src.camera.1"),
                SceneFixtures.Source("b", "src.camera.bg"),
                SceneFixtures.Output("out1"),
                SceneFixtures.Output("out2"),
            ],
            [
                SceneFixtures.Edge("a", "out1"),
                SceneFixtures.Edge("b", "out2"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        // The first output node in node order wins: out1 (step 2) takes its input from 'a' (step 0).
        Assert.Equal("out1", plan.Steps[2].InstanceId);
        Assert.Equal(0, plan.Steps[2].InputSteps[0]);
        Assert.Equal(plan.Steps[0].OutputSlot, plan.TerminalSlot);
    }

    [Fact]
    public void UnknownEffectId_IsRejected()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.known"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.missing"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);

        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            compiler.Compile(graph);
        });

        Assert.Contains("fx.missing", error.Message);
    }

    [Fact]
    public void TerminalProducerSlot_IsPinnedAgainstLaterDisconnectedEffectStep()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("main_fx", "fx.glitch"),
                SceneFixtures.Output("out"),
                SceneFixtures.Effect("late_disconnected", "fx.glitch"),
            ],
            [
                SceneFixtures.Edge("s", "main_fx"),
                SceneFixtures.Edge("main_fx", "out"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        int mainSlot = plan.Steps.Single(s => s.InstanceId == "main_fx").OutputSlot;
        int lateSlot = plan.Steps.Single(s => s.InstanceId == "late_disconnected").OutputSlot;
        Assert.Equal(mainSlot, plan.TerminalSlot);
        Assert.NotEqual(mainSlot, lateSlot);
    }

    [Fact]
    public void UnboundEffectInput_CompilesToMinusOne()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [SceneFixtures.Effect("e", "fx.glitch"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("e", "out")]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.Equal(-1, plan.Steps[0].InputSteps[0]);
        Assert.Equal(plan.Steps[0].OutputSlot, plan.TerminalSlot);
    }

    [Fact]
    public void SourceSlot_IsNeverReusedByALaterWriter()
    {
        // A source slot aliases the capture texture instead of owning a rented one, so no later step may
        // treat it as a render target.
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.NotEqual(plan.Steps[0].OutputSlot, plan.Steps[1].OutputSlot);
    }

    [Fact]
    public void ControlNodes_OccupyNoTextureSlots()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_lfo", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
                new SceneNode("c_math", NodeKind.ControlProcessor, ControlNodeCatalog.MathId, true, SceneNode.EmptyParams),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_lfo", "value", "c_math", "a"),
                new ControlEdge("c_math", "out", "e", "amount"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.Equal(-1, plan.Steps.Single(s => s.InstanceId == "c_lfo").OutputSlot);
        Assert.Equal(-1, plan.Steps.Single(s => s.InstanceId == "c_math").OutputSlot);
        Assert.Equal(2, plan.SlotCount);
    }

    [Fact]
    public void VideoReroutes_AreCollapsedWithZeroRuntimeStepsOrSlots()
    {
        SceneCompiler compiler = SceneFixtures.Compiler(new FakeEffect("fx.glitch"));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                new SceneNode("r1", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams),
                new SceneNode("r2", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "r1"),
                SceneFixtures.Edge("r1", "r2"),
                SceneFixtures.Edge("r2", "e"),
                SceneFixtures.Edge("e", "out"),
            ]);

        ExecutionPlan plan = compiler.Compile(graph);

        Assert.Equal(3, plan.Steps.Count);
        Assert.DoesNotContain(plan.Steps, s => s.Kind == NodeKind.Reroute);
        int sourceStep = Enumerable.Range(0, plan.Steps.Count).Single(i => plan.Steps[i].InstanceId == "s");
        int fxStep = Enumerable.Range(0, plan.Steps.Count).Single(i => plan.Steps[i].InstanceId == "e");
        int outStep = Enumerable.Range(0, plan.Steps.Count).Single(i => plan.Steps[i].InstanceId == "out");
        Assert.Equal(sourceStep, plan.Steps[fxStep].InputSteps[0]);
        Assert.Equal(fxStep, plan.Steps[outStep].InputSteps[0]);
        Assert.Equal(plan.Steps[fxStep].OutputSlot, plan.TerminalSlot);
        Assert.Equal(2, plan.SlotCount);
    }
}
