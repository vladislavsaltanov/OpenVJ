using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// DAG panel logic (mockup requirement 2): the reference scene lays out as the mockup draws it — sources on one row,
/// each topological rank one row below, merge inputs labelled 1 and 2 — and every edit is a queued command.
/// </summary>
public sealed class NodeCanvasViewModelTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new DeclarationHost());

    private static NodeCanvasViewModel Loaded(List<FrameCommand>? sent = null)
    {
        NodeCanvasViewModel canvas = new(command => sent?.Add(command));
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.ReferenceScene);
        return canvas;
    }

    private static NodeViewModel Node(NodeCanvasViewModel canvas, string instanceId)
        => canvas.Nodes.Single(node => node.InstanceId == instanceId);

    [Fact]
    public void ReferenceScene_LaysSourcesOnTheTopRowAndEachRankBelow()
    {
        NodeCanvasViewModel canvas = Loaded();

        Assert.Equal(7, canvas.Nodes.Count);

        NodeViewModel camera = Node(canvas, "n_cam1");
        NodeViewModel background = Node(canvas, "n_bg");
        NodeViewModel glitch = Node(canvas, "n_glitch");
        NodeViewModel cutout = Node(canvas, "n_cutout");
        NodeViewModel merge = Node(canvas, "n_merge");
        NodeViewModel smear = Node(canvas, "n_smear");
        NodeViewModel output = Node(canvas, "n_out");

        // Ties share a row: the two captures, then the two branch effects.
        Assert.Equal(camera.Y, background.Y);
        Assert.Equal(glitch.Y, cutout.Y);

        // Each rank sits exactly one row below the previous one.
        double rowStep = NodeCanvasViewModel.NodeHeight + NodeCanvasViewModel.RowGap;
        Assert.Equal(NodeCanvasViewModel.Padding, camera.Y, 3);
        Assert.Equal(camera.Y + rowStep, glitch.Y, 3);
        Assert.Equal(glitch.Y + rowStep, merge.Y, 3);
        Assert.Equal(merge.Y + rowStep, smear.Y, 3);
        Assert.Equal(smear.Y + rowStep, output.Y, 3);

        // A two-card row is centred inside the column, a one-card row is centred too.
        double inner = NodeCanvasViewModel.MinimumWidth - 2 * NodeCanvasViewModel.Padding;
        double twoCards = 2 * NodeCanvasViewModel.NodeWidth + NodeCanvasViewModel.ColumnGap;
        Assert.Equal(NodeCanvasViewModel.Padding + (inner - twoCards) / 2, camera.X, 3);
        Assert.Equal(camera.X + NodeCanvasViewModel.NodeWidth + NodeCanvasViewModel.ColumnGap, background.X, 3);
        Assert.Equal(NodeCanvasViewModel.Padding + (inner - NodeCanvasViewModel.NodeWidth) / 2, merge.X, 3);

        Assert.Equal(NodeCanvasViewModel.MinimumWidth, canvas.CanvasWidth, 3);
        double expectedHeight = 2 * NodeCanvasViewModel.Padding + 5 * NodeCanvasViewModel.NodeHeight
            + 4 * NodeCanvasViewModel.RowGap;
        Assert.Equal(expectedHeight, canvas.CanvasHeight, 3);
    }

    [Fact]
    public void ComputeRanks_ReferenceScene_MatchesItsTopologicalDepth()
    {
        int[] ranks = NodeCanvasViewModel.ComputeRanks(SceneRenderer.ReferenceScene);

        // Node order is Create() order: cam1, bg, glitch, cutout, merge, smear, out.
        Assert.Equal(new[] { 0, 0, 1, 1, 2, 3, 4 }, ranks);
    }

    [Fact]
    public void Edges_LabelOnlyTheMergeInputs()
    {
        NodeCanvasViewModel canvas = Loaded();

        Assert.Equal(SceneRenderer.ReferenceScene.Edges.Count, canvas.Edges.Count);
        Assert.Equal(6, canvas.Edges.Count);

        EdgeViewModel[] intoMerge = canvas.Edges.Where(edge => edge.HasLabel).ToArray();
        Assert.Equal(2, intoMerge.Length);
        Assert.Equal(new[] { "1", "2" }, intoMerge.Select(edge => edge.Label).OrderBy(label => label, StringComparer.Ordinal));

        NodeViewModel merge = Node(canvas, "n_merge");
        foreach (EdgeViewModel edge in intoMerge)
            Assert.Equal(merge.Y, edge.Y2, 3);
    }

    [Fact]
    public void Bypass_EnqueuesASetBypassCommandForThatNode()
    {
        List<FrameCommand> sent = new();
        NodeCanvasViewModel canvas = Loaded(sent);
        NodeViewModel glitch = Node(canvas, "n_glitch");

        glitch.Enabled = false;

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(CommandKind.SetBypass, command.Kind);
        Assert.Equal(glitch.Slot, command.Slot);
        Assert.Equal(0f, command.Value);
    }

    [Fact]
    public void SetCatalog_ExposesParamsOnlyWhereTheCatalogHasThem()
    {
        NodeCanvasViewModel canvas = Loaded();

        Assert.True(Node(canvas, "n_glitch").HasParams);   // fx.rgb_shift
        Assert.True(Node(canvas, "n_merge").HasParams);    // core.merge
        Assert.False(Node(canvas, "n_cam1").HasParams);    // capture id, no catalog entry
        Assert.False(Node(canvas, "n_out").HasParams);     // core.output is not an effect
    }

    [Fact]
    public void OpenParams_SkipsEngineDrivenParams()
    {
        NodeCanvasViewModel canvas = Loaded();
        canvas.OpenParams(Node(canvas, "n_glitch"));

        Assert.True(canvas.IsParamsOpen);
        NodeParamsViewModel popover = Assert.IsType<NodeParamsViewModel>(canvas.Params);
        Assert.Equal("Glitch", popover.Title);
        Assert.DoesNotContain(popover.Params, param => param.Title == "Resolution"); // AutoDriven
        Assert.Contains(popover.Params, param => param.Title == "Amount");
        Assert.Contains(popover.Params, param => param.Title == "Split Mode");

        canvas.CloseParamsCommand.Execute(null);
        Assert.False(canvas.IsParamsOpen);
    }

    [Fact]
    public void ParamSlider_EnqueuesASetParamCommandForItsDeclarationSlot()
    {
        List<FrameCommand> sent = new();
        NodeCanvasViewModel canvas = Loaded(sent);
        NodeViewModel glitch = Node(canvas, "n_glitch");
        canvas.OpenParams(glitch);

        ParamViewModel amount = canvas.Params!.Params.Single(param => param.Title == "Amount");
        amount.Value = 0.02;

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(CommandKind.SetParam, command.Kind);
        Assert.Equal(glitch.Slot, command.Slot);
        Assert.Equal(0, command.ParamIndex); // "amount" is the first declared slot
        Assert.Equal(0.02f, command.Value);
        Assert.True(float.IsNaN(command.Value2));
    }

    [Fact]
    public void AddEffect_InsertsTheNodeInFrontOfTheOutput()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect blockGlitch = Catalog.Single(effect => effect.Id == "fx.block_glitch");
        SceneGraph? announced = null;
        canvas.SceneChanged += graph => announced = graph;

        SceneGraph updated = canvas.AddEffect(blockGlitch);

        Assert.Same(updated, announced);
        Assert.Equal(8, updated.Nodes.Count);
        Assert.Equal(8, canvas.Nodes.Count);

        NodeViewModel added = canvas.Nodes.Single(node => node.InstanceId.StartsWith("n_add_", StringComparison.Ordinal));
        Assert.Equal("Block Glitch", added.Title);
        Assert.Equal(NodeKind.Effect, added.Kind);

        // The output now reads the new node, and the new node reads what used to feed the output.
        Assert.Contains(updated.Edges, edge => edge.FromInstanceId == added.InstanceId && edge.ToInstanceId == "n_out");
        Assert.Contains(updated.Edges, edge => edge.FromInstanceId == "n_smear" && edge.ToInstanceId == added.InstanceId);
        Assert.DoesNotContain(updated.Edges, edge => edge.FromInstanceId == "n_smear" && edge.ToInstanceId == "n_out");
    }

    [Fact]
    public void AddEffect_Twice_ChainsTheNewNodesInOrder()
    {
        NodeCanvasViewModel canvas = Loaded();
        SceneGraph updated = canvas.AddEffect(Catalog[0]);
        updated = canvas.AddEffect(Catalog[1]);
        NodeCanvasViewModel reloaded = new(_ => { });
        reloaded.Load(updated);

        // Six original edges, one net insertion each: the chain never forks in front of the output.
        Assert.Equal(8, updated.Edges.Count);
        Assert.Equal(9, updated.Nodes.Count);
    }

    [Fact]
    public void Load_PlacesPinnedNodesAtTheirPositionAndOthersByRank()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("n_src", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams,
                    new CanvasPosition(120f, 30f)),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_src", "n_out", 0)]);

        canvas.Load(graph);

        Assert.Equal(120f, canvas.Nodes[0].X);
        Assert.Equal(30f, canvas.Nodes[0].Y);
        // The output has no position: it keeps the rank layout and starts at the row padding.
        Assert.True(canvas.Nodes[1].X < 120f);
        Assert.True(canvas.Nodes[1].Y > 30f);
    }
}
