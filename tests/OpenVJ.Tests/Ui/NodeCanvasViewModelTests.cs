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

        // Each rank sits exactly one row below the previous one (card + preview band + cable gap).
        double rowStep = NodeCanvasViewModel.RowPitch;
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
        double expectedHeight = 2 * NodeCanvasViewModel.Padding
            + 5 * NodeCanvasViewModel.NodeHeight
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
    public void OutputNode_ExposesResolutionAndFpsWithTheirLabels()
    {
        List<FrameCommand> sent = new();
        NodeCanvasViewModel canvas = Loaded(sent);
        NodeViewModel output = Node(canvas, "n_out");

        Assert.True(output.HasParams);
        canvas.OpenParams(output);

        ParamViewModel resolution = canvas.Params!.Params.Single(param => param.Title == "Resolution");
        ParamViewModel fps = canvas.Params!.Params.Single(param => param.Title == "Frame Rate");
        Assert.Equal(["Auto", "720p", "1080p", "1440p", "2160p"], resolution.Options);
        Assert.Equal(["Auto", "30", "60", "120"], fps.Options);

        resolution.SelectedIndex = 2;

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(CommandKind.SetParam, command.Kind);
        Assert.Equal(output.Slot, command.Slot);
        Assert.Equal(0, command.ParamIndex);
        Assert.Equal(2f, command.Value);
    }

    [Fact]
    public void MonitorLabelsProvider_LabelsTheOutputMonitorChoices()
    {
        NodeCanvasViewModel canvas = Loaded();
        IReadOnlyList<string> labels =
        [
            "Выключен",
            "Дисплей A",
            "Дисплей B",
            "Дисплей C",
            "Дисплей D",
            "Дисплей E",
            "Дисплей F",
            "Дисплей G",
            "Дисплей H",
        ];
        canvas.MonitorLabelsProvider = () => labels;

        canvas.OpenParams(Node(canvas, "n_out"));

        ParamViewModel monitor = canvas.Params!.Params.Single(param => param.Title == "Monitor");
        Assert.Equal(labels, monitor.Options);
        Assert.Equal("Дисплей A", monitor.Options[1]);
        Assert.Equal("Дисплей B", monitor.Options[2]);

        // The override is a copy: the catalog's own labels stay untouched.
        Assert.Equal(["Off", "1", "2", "3", "4", "5", "6", "7", "8"], OutputNodeCatalog.MonitorLabels);
    }

    [Fact]
    public void SetCatalog_ExposesParamsOnlyWhereTheCatalogHasThem()
    {
        NodeCanvasViewModel canvas = Loaded();

        Assert.True(Node(canvas, "n_glitch").HasParams);   // fx.rgb_shift
        Assert.True(Node(canvas, "n_merge").HasParams);    // core.merge
        Assert.False(Node(canvas, "n_cam1").HasParams);    // capture id, no catalog entry
        Assert.True(Node(canvas, "n_out").HasParams);      // the Output node owns the output settings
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
        Assert.Null(updated.Nodes.Single(node => node.InstanceId == added.InstanceId).Position); // clicks carry no coordinates, so nothing is pinned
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

    [Fact]
    public void DragWithoutBegin_OrAfterLoad_DoesNotMoveAnyNode()
    {
        NodeCanvasViewModel canvas = Loaded();
        NodeViewModel glitch = Node(canvas, "n_glitch");
        double startX = glitch.X;
        double startY = glitch.Y;

        // Hover movement before BeginDrag must be a strict no-op.
        canvas.DragTo(startX + 140, startY + 90);
        Assert.Equal(startX, glitch.X);
        Assert.Equal(startY, glitch.Y);

        // Reloading a scene mid-drag clears _dragging so subsequent moves cannot stick.
        canvas.BeginDrag(glitch, startX + 10, startY + 10);
        canvas.Load(SceneRenderer.ReferenceScene);
        NodeViewModel reloadedGlitch = Node(canvas, "n_glitch");
        canvas.DragTo(reloadedGlitch.X + 200, reloadedGlitch.Y + 200);
        Assert.Equal(startX, reloadedGlitch.X);
        Assert.Equal(startY, reloadedGlitch.Y);
    }

    [Fact]
    public void EndDrag_MovePreservesNodeInstancesAndUpdatesPinnedPosition()
    {
        NodeCanvasViewModel canvas = Loaded();
        NodeViewModel glitch = Node(canvas, "n_glitch");
        canvas.OpenParams(glitch);

        canvas.BeginDrag(glitch, glitch.X + 10, glitch.Y + 10);
        canvas.DragTo(glitch.X + 80, glitch.Y + 60);
        canvas.EndDrag(9999, 9999);

        Assert.Same(glitch, Node(canvas, "n_glitch"));
        Assert.True(canvas.IsParamsOpen);
        Assert.Equal(glitch.X, canvas.Graph.Nodes[glitch.Slot].Position!.Value.X, 3);
        Assert.Equal(glitch.Y, canvas.Graph.Nodes[glitch.Slot].Position!.Value.Y, 3);
    }

    [Fact]
    public void DragTo_KeepsNegativeSceneSpaceInsteadOfClampingAtTheOrigin()
    {
        NodeCanvasViewModel canvas = Loaded();
        NodeViewModel camera = Node(canvas, "n_cam1");
        double targetX = camera.X - 400;
        double targetY = camera.Y - 300;

        canvas.BeginDrag(camera, camera.X + 5, camera.Y + 5);
        canvas.DragTo(targetX, targetY);
        canvas.EndDrag(targetX, targetY);

        Assert.Equal(targetX - 5, camera.X, 3);
        Assert.Equal(targetY - 5, camera.Y, 3);
        CanvasPosition pinned = canvas.Graph.Nodes[camera.Slot].Position!.Value;
        Assert.True(pinned.X < 0);
        Assert.True(pinned.Y < 0);
    }

    [Fact]
    public void EditsRefitTheAutoViewport_MovingACardOrPanningChangesWhoOwnsTheCamera()
    {
        NodeCanvasViewModel canvas = Loaded();
        int fits = 0;
        canvas.ViewFitRequested += () => fits++;

        // Moving a card is not a camera gesture: the auto viewport stays active.
        NodeViewModel camera = Node(canvas, "n_cam1");
        canvas.BeginDrag(camera, camera.X + 5, camera.Y + 5);
        canvas.DragTo(camera.X + 40, camera.Y + 20);
        canvas.EndDrag(camera.X + 40, camera.Y + 20);
        Assert.False(canvas.HasCustomViewport);

        // A structural edit re-frames the graph while the camera is still automatic.
        canvas.AddEffect(Catalog[0]);
        Assert.Equal(1, fits);

        // A real pan hands the camera to the user; later edits keep that framing.
        canvas.PanBy(40, 12);
        Assert.True(canvas.HasCustomViewport);
        canvas.AddEffect(Catalog[1]);
        Assert.Equal(1, fits);
    }

    [Fact]
    public void ZoomAt_KeepsPivotPointInvariantInSceneSpaceAndPanByMovesViewport()
    {
        NodeCanvasViewModel canvas = Loaded();
        canvas.PanBy(35, -18);
        (double beforeX, double beforeY) = canvas.ScreenToScene(160, 120);

        canvas.ZoomAt(1.6, 160, 120);
        (double afterX, double afterY) = canvas.ScreenToScene(160, 120);

        Assert.Equal(1.6, canvas.Zoom, 4);
        Assert.Equal(beforeX, afterX, 4);
        Assert.Equal(beforeY, afterY, 4);
    }

    [Fact]
    public void FitToView_AndResetLayout_FrameAndUnpinNodes()
    {
        NodeCanvasViewModel canvas = Loaded();
        NodeViewModel glitch = Node(canvas, "n_glitch");
        canvas.BeginDrag(glitch, glitch.X + 5, glitch.Y + 5);
        canvas.DragTo(900, 700);
        canvas.EndDrag(9000, 9000);

        canvas.FitToView(400, 300);
        double minScreenX = canvas.Nodes.Min(n => n.X * canvas.Zoom + canvas.PanX);
        double maxScreenX = canvas.Nodes.Max(n => (n.X + n.Width) * canvas.Zoom + canvas.PanX);
        Assert.True(minScreenX >= 0 && maxScreenX <= 400.1);

        canvas.ResetLayout();
        Assert.All(canvas.Graph.Nodes, n => Assert.Null(n.Position));
    }

    [Fact]
    public void SelectEdge_AndDeleteSelected_DisconnectsTheSelectedCable()
    {
        NodeCanvasViewModel canvas = Loaded();
        EdgeViewModel firstCable = Assert.IsType<EdgeViewModel>(canvas.Edges[0]);

        canvas.SelectEdge(firstCable);
        Assert.Same(firstCable, canvas.SelectedEdge);
        Assert.Null(canvas.Selected);

        bool deleted = canvas.DeleteSelected();
        Assert.True(deleted);
        Assert.Equal(5, canvas.Edges.Count);
        Assert.Null(canvas.SelectedEdge);
    }

    [Fact]
    public void MergeInputs_SpreadAnchorsAcrossDistinctPortsAndAddEffectPinsCursorPosition()
    {
        NodeCanvasViewModel canvas = Loaded();
        EdgeViewModel[] mergeEdges = canvas.Edges.Where(e => e.ToId == "n_merge").OrderBy(e => e.ToPort).ToArray();
        Assert.Equal(2, mergeEdges.Length);
        Assert.True(mergeEdges[0].X2 < mergeEdges[1].X2);

        IEffect blockGlitch = Catalog.Single(effect => effect.Id == "fx.block_glitch");
        SceneGraph updated = canvas.AddEffectStandalone(blockGlitch, 300, 220);
        SceneNode added = updated.Nodes.Single(n => n.InstanceId.StartsWith("n_add_", StringComparison.Ordinal));
        Assert.NotNull(added.Position);
        Assert.Equal(300 - NodeCanvasViewModel.NodeWidth / 2d, added.Position!.Value.X, 2);
        Assert.Equal(220 - NodeCanvasViewModel.NodeHeight / 2d, added.Position!.Value.Y, 2);
    }

    [Fact]
    public void DefaultScene_IsMediaInputToDitherToOutput()
    {
        SceneGraph scene = SceneRenderer.DefaultScene;

        Assert.Equal(3, scene.Nodes.Count);
        Assert.Equal(["src.camera.1", "fx.dither", "core.output"], scene.Nodes.Select(n => n.EffectId));
        Assert.Equal(2, scene.Edges.Count);
    }

    [Fact]
    public void StructuralEdits_PreserveSiblingPositionsWithoutReflowJump()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        double camX = Node(canvas, "n_cam1").X;
        double camY = Node(canvas, "n_cam1").Y;
        double outX = Node(canvas, "n_out").X;
        double outY = Node(canvas, "n_out").Y;

        IEffect blockGlitch = Catalog.Single(effect => effect.Id == "fx.block_glitch");
        canvas.AddEffectStandalone(blockGlitch, 280, 140);

        Assert.Equal(camX, Node(canvas, "n_cam1").X, 2);
        Assert.Equal(camY, Node(canvas, "n_cam1").Y, 2);
        Assert.Equal(outX, Node(canvas, "n_out").X, 2);
        Assert.Equal(outY, Node(canvas, "n_out").Y, 2);
    }

    [Fact]
    public void SourceNode_SupportsCreateChangeAndDeleteAndAllowsInspection()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        Assert.True(Node(canvas, "n_cam1").CanInspect);
        Assert.False(Node(canvas, "n_cam1").HasParams);

        SceneGraph withSecond = canvas.AddSourceNode("src.camera.bg", 420, 100);
        Assert.Equal(4, withSecond.Nodes.Count);
        string addedId = withSecond.Nodes[^1].InstanceId;
        Assert.Equal("src.camera.bg", withSecond.Nodes[^1].EffectId);

        bool changed = canvas.ChangeSourceNode(addedId, "src.file:C:/clip.mp4");
        Assert.True(changed);
        Assert.Equal("src.file:C:/clip.mp4", canvas.Graph.Nodes.Single(n => n.InstanceId == addedId).EffectId);

        bool removed = canvas.RemoveNodeById(addedId);
        Assert.True(removed);
        Assert.Equal(3, canvas.Graph.Nodes.Count);
    }

    [Fact]
    public void FileSourceNode_UsesShortVideoTitleAndCloseParamsOnRemove()
    {
        Assert.Equal("Видео", NodeLabels.For(
            new SceneNode("n_any", NodeKind.Source, @"src.file:C:\clips\demo.mp4", true, SceneNode.EmptyParams),
            _ => "ignored"));

        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        NodeViewModel source = Node(canvas, "n_cam1");
        canvas.OpenParams(source);
        Assert.True(canvas.IsParamsOpen);

        Assert.True(canvas.ChangeSourceNode("n_cam1", @"src.file:C:\clips\demo.mp4"));
        Assert.Equal("Видео", Node(canvas, "n_cam1").Title);

        Assert.True(canvas.RemoveNodeById("n_cam1"));
        Assert.False(canvas.IsParamsOpen);
        Assert.DoesNotContain(canvas.Graph.Nodes, n => n.InstanceId == "n_cam1");
    }

    [Fact]
    public void ShellVideoTimeline_RespectsScrubbingAndForwardsControls()
    {
        ShellViewModel shell = new();
        double? lastSeek = null;
        int pauseToggles = 0;
        int restarts = 0;
        shell.SeekVideoRequested = s => lastSeek = s;
        shell.ToggleVideoPlayPauseRequested = () => pauseToggles++;
        shell.RestartVideoRequested = () => restarts++;

        shell.UpdateVideoTimeline(true, false, 12.4, 65.0);
        Assert.True(shell.HasVideo);
        Assert.False(shell.VideoPaused);
        Assert.Equal("Пауза", shell.VideoPlayPauseLabel);
        Assert.Equal("00:12 / 01:05", shell.VideoTimeText);
        Assert.Null(lastSeek);

        shell.BeginVideoScrub();
        shell.UpdateVideoTimeline(true, false, 13.8, 65.0);
        Assert.Equal(12.4, shell.VideoPositionSeconds, 3);

        shell.VideoPositionSeconds = 30.0;
        Assert.Equal(30.0, lastSeek);
        shell.EndVideoScrub();

        shell.ToggleVideoPlayPauseCommand.Execute(null);
        Assert.True(shell.VideoPaused);
        Assert.Equal("Старт", shell.VideoPlayPauseLabel);
        Assert.Equal(1, pauseToggles);

        shell.RestartVideoCommand.Execute(null);
        Assert.False(shell.VideoPaused);
        Assert.Equal(0d, shell.VideoPositionSeconds, 3);
        Assert.Equal(1, restarts);

        shell.UpdateVideoTimeline(false, false, 0d, 0d);
        Assert.False(shell.HasVideo);
    }

    [Fact]
    public void FitToView_DefaultScene_CentersHorizontallyAndClearsTopHud()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        canvas.FitToView(380, 500);

        double minX = canvas.Nodes.Min(n => n.X * canvas.Zoom + canvas.PanX);
        double maxX = canvas.Nodes.Max(n => (n.X + n.Width) * canvas.Zoom + canvas.PanX);
        double minY = canvas.Nodes.Min(n => n.Y * canvas.Zoom + canvas.PanY);
        double maxY = canvas.Nodes.Max(n => (n.Y + n.Height) * canvas.Zoom + canvas.PanY);

        double centerX = (minX + maxX) / 2.0;
        Assert.Equal(190.0, centerX, 1);
        Assert.True(minY >= 38.0);
        Assert.True(maxY <= 480.0);
    }

    [Fact]
    public void ParamAndBypassEdits_SurviveNodeDragReopenAndSiblingEdits()
    {
        NodeCanvasViewModel canvas = Loaded();
        SceneGraph? announced = null;
        canvas.SceneChanged += graph => announced = graph;

        NodeViewModel glitch = Node(canvas, "n_glitch");
        glitch.Enabled = false;

        canvas.OpenParams(glitch);
        ParamViewModel amount = canvas.Params!.Params.Single(param => param.Title == "Amount");
        amount.Value = 0.042;
        ParamViewModel splitMode = canvas.Params!.Params.Single(param => param.Title == "Split Mode");
        splitMode.SelectedIndex = 1;
        canvas.CloseParams();

        // Dragging the node must emit a graph that still carries the edited params and bypass flag.
        canvas.BeginDrag(glitch, glitch.X + 10, glitch.Y + 10);
        canvas.DragTo(glitch.X + 70, glitch.Y + 50);
        canvas.EndDrag(9999, 9999);

        Assert.NotNull(announced);
        SceneNode moved = announced!.Nodes.Single(n => n.InstanceId == "n_glitch");
        Assert.False(moved.Enabled);
        Assert.Equal(0.042f, moved.Params["amount"].X, 4);
        Assert.Equal(1f, moved.Params["splitMode"].X, 4);

        // Reopening the parameter sheet must reflect the saved values rather than resetting to defaults.
        canvas.OpenParams(glitch);
        Assert.Equal(0.042, canvas.Params!.Params.Single(param => param.Title == "Amount").Value, 4);
        Assert.Equal(1, canvas.Params!.Params.Single(param => param.Title == "Split Mode").SelectedIndex);

        // Structural edits on sibling nodes must also preserve existing node overrides.
        IEffect blockGlitch = Catalog.Single(effect => effect.Id == "fx.block_glitch");
        SceneGraph afterAdd = canvas.AddEffect(blockGlitch);
        SceneNode preserved = afterAdd.Nodes.Single(n => n.InstanceId == "n_glitch");
        Assert.False(preserved.Enabled);
        Assert.Equal(0.042f, preserved.Params["amount"].X, 4);
    }

    [Fact]
    public void PaletteDrop_OnCable_SplicesEffect()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");
        int edgesBefore = canvas.Edges.Count;
        string fromId = canvas.Edges[0].FromId;
        string toId = canvas.Edges[0].ToId;
        int toPort = canvas.Edges[0].ToPort;
        SceneGraph? announced = null;
        canvas.SceneChanged += graph => announced = graph;

        (double x, double y) = canvas.Edges[0].PointAt(0.5);
        Assert.True(canvas.DropEffectOnEdge(effect, x, y));

        // Split one cable in two: +1 node, +1 edge net, old cable replaced by producer->new->consumer.
        Assert.Equal(8, canvas.Graph.Nodes.Count);
        Assert.Equal(edgesBefore + 1, canvas.Graph.Edges.Count);
        Assert.NotNull(announced);
        Assert.Equal(8, announced!.Nodes.Count);
        Assert.Equal(edgesBefore + 1, announced.Edges.Count);
        SceneNode added = canvas.Graph.Nodes.Single(n => n.InstanceId.StartsWith("n_add_", StringComparison.Ordinal));
        Assert.Equal(effect.Id, added.EffectId);
        Assert.Contains(canvas.Graph.Edges, edge =>
            edge.FromInstanceId == fromId && edge.ToInstanceId == added.InstanceId && edge.ToPort == 0);
        Assert.Contains(canvas.Graph.Edges, edge =>
            edge.FromInstanceId == added.InstanceId && edge.ToInstanceId == toId && edge.ToPort == toPort);
    }

    [Fact]
    public void PaletteDrop_OnEmptyCanvas_CreatesStandaloneAtDropPoint()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");

        // 500 px away from every cable: nothing to splice.
        const double x = 5000d;
        const double y = 5000d;
        foreach (EdgeViewModel edge in canvas.Edges)
            Assert.True(edge.DistanceTo(x, y) > NodeCanvasViewModel.PaletteSnapDistance);
        Assert.False(canvas.DropEffectOnEdge(effect, x, y));

        // The standalone path leaves every cable drawn, wires nothing to the new card,
        // and keeps the siblings where the canvas laid them out.
        int edgesBefore = canvas.Edges.Count;
        Dictionary<string, (double X, double Y)> layoutBefore = canvas.Nodes.ToDictionary(
            node => node.InstanceId, node => (node.X, node.Y), StringComparer.Ordinal);
        IReadOnlyList<ControlEdge> controlBefore = canvas.Graph.ControlEdges;
        SceneGraph? announced = null;
        canvas.SceneChanged += graph => announced = graph;
        SceneGraph updated = canvas.AddEffectStandalone(effect, x, y);

        Assert.Same(updated, announced);
        SceneNode added = updated.Nodes.Single(n => n.InstanceId.StartsWith("n_add_", StringComparison.Ordinal));
        Assert.Equal(effect.Id, added.EffectId);
        Assert.NotNull(added.Position);
        Assert.Equal(x - NodeCanvasViewModel.NodeWidth / 2d, added.Position!.Value.X, 2);
        Assert.Equal(y - NodeCanvasViewModel.NodeHeight / 2d, added.Position!.Value.Y, 2);
        Assert.Equal(edgesBefore, updated.Edges.Count);
        Assert.DoesNotContain(updated.Edges, edge =>
            edge.FromInstanceId == added.InstanceId || edge.ToInstanceId == added.InstanceId);
        Assert.Equal(controlBefore, updated.ControlEdges);
        foreach (NodeViewModel sibling in canvas.Nodes.Where(n => n.InstanceId != added.InstanceId))
        {
            Assert.Equal(layoutBefore[sibling.InstanceId].X, sibling.X, 2);
            Assert.Equal(layoutBefore[sibling.InstanceId].Y, sibling.Y, 2);
        }
    }

    [Fact]
    public void Preview_HoverTracksDropPredicate()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");
        (double x, double y) = canvas.Edges[0].PointAt(0.5);

        EdgeViewModel? hovered = canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true);

        Assert.NotNull(hovered);
        Assert.True(hovered!.SameConnection(canvas.Edges[0]));
        // The preview must agree with the drop: highlighted means the drop would splice.
        Assert.True(canvas.DropEffectOnEdge(effect, x, y));
    }

    [Fact]
    public void Preview_HoverFarFromCable_StaysClear()
    {
        NodeCanvasViewModel canvas = Loaded();

        const double x = 5000d;
        const double y = 5000d;
        foreach (EdgeViewModel edge in canvas.Edges)
            Assert.True(edge.DistanceTo(x, y) > NodeCanvasViewModel.PaletteSnapDistance);

        Assert.Null(canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true));
        Assert.Null(canvas.HoveredEdge);
    }

    [Fact]
    public void Preview_ClearOnNaN()
    {
        NodeCanvasViewModel canvas = Loaded();
        (double x, double y) = canvas.Edges[0].PointAt(0.5);

        Assert.NotNull(canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true));
        Assert.NotNull(canvas.HoveredEdge);

        // The exact clear path OnDrop/OnDragLeave call: NaN hits nothing, so the highlight drops.
        Assert.Null(canvas.UpdateHoverEdge(double.NaN, double.NaN));
        Assert.Null(canvas.HoveredEdge);
    }

    [Fact]
    public void Preview_SameConnectionNoOp()
    {
        NodeCanvasViewModel canvas = Loaded();
        (double x, double y) = canvas.Edges[0].PointAt(0.5);

        EdgeViewModel? first = canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true);
        EdgeViewModel? second = canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.True(first!.SameConnection(canvas.Edges[0]));
        Assert.True(second!.SameConnection(canvas.Edges[0]));
        Assert.Same(canvas.HoveredEdge, second);
    }

    [Fact]
    public void Preview_VideoOnly_SkipsControlCableTheDropWouldReject()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");
        canvas.Load(SceneRenderer.DefaultScene);
        _ = canvas.AddControlNode(ControlNodeCatalog.AudioReactId, 40, 40);
        NodeViewModel audioReact = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.AudioReactId);
        NodeViewModel dither = canvas.Nodes.Single(n => n.InstanceId == "n_dither");

        // Scalar envelope onto a video parameter: the only way a control cable lands on a video card.
        canvas.BeginControlCable(audioReact, "envelope", PortKind.Scalar);
        Assert.False(canvas.TryCompleteControlCable(dither, null, out EdgeViewModel? pending, out IReadOnlyList<ControlTargetCandidate> candidates));
        Assert.True(canvas.CompleteControlCableToTarget(pending!, dither, candidates[0]));
        SceneGraph wired = canvas.Graph;
        EdgeViewModel controlCable = Assert.Single(canvas.Edges, e => e.IsControl);

        // Probe the dashed cable for a point no video cable comes near, so the drop has nothing else to hit.
        (double x, double y) = (double.NaN, double.NaN);
        for (int s = 0; s <= 100; s++)
        {
            (double px, double py) = controlCable.PointAt(s / 100d);
            bool videoNear = false;
            foreach (EdgeViewModel edge in canvas.Edges)
            {
                if (!edge.IsControl && edge.DistanceTo(px, py) <= 22d)
                {
                    videoNear = true;
                    break;
                }
            }

            if (!videoNear && controlCable.DistanceTo(px, py) < 10d)
            {
                (x, y) = (px, py);
                break;
            }
        }

        Assert.True(double.IsFinite(x), "expected a control-cable point clear of every video cable");
        Assert.True(controlCable.DistanceTo(x, y) < NodeCanvasViewModel.PaletteSnapDistance);

        // The full-radius default hover still sees the dashed cable (parity with pointer hover and right-click cut).
        Assert.NotNull(canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance));
        Assert.True(canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance)!.SameConnection(controlCable));

        // The palette preview skips it exactly as the drop does: no highlighted-but-wont-splice.
        Assert.Null(canvas.UpdateHoverEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true));
        Assert.False(canvas.DropEffectOnEdge(effect, x, y));
        Assert.Same(wired, canvas.Graph);
    }

    [Fact]
    public void Splice_AnnouncesThePinnedGraphTheCanvasShows()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");
        SceneGraph? announced = null;
        canvas.SceneChanged += graph => announced = graph;

        (double x, double y) = canvas.Edges[0].PointAt(0.5);
        Assert.True(canvas.DropEffectOnEdge(effect, x, y));

        // The announced graph is the one the canvas drew: siblings carry the layout the painter kept.
        Assert.NotNull(announced);
        Assert.Same(canvas.Graph, announced);
        foreach (NodeViewModel node in canvas.Nodes)
        {
            SceneNode drawn = announced!.Nodes.Single(n => n.InstanceId == node.InstanceId);
            Assert.NotNull(drawn.Position);
            Assert.Equal(node.X, drawn.Position!.Value.X, 2);
            Assert.Equal(node.Y, drawn.Position!.Value.Y, 2);
        }
    }

    [Fact]
    public void NodeAt_ReturnsCoveringCardAndNullElsewhere()
    {
        NodeCanvasViewModel canvas = Loaded();
        NodeViewModel glitch = Node(canvas, "n_glitch");

        NodeViewModel? hit = canvas.NodeAt(glitch.X + glitch.Width / 2d, glitch.Y + glitch.Height / 2d);
        Assert.NotNull(hit);
        Assert.Equal(glitch.InstanceId, hit.InstanceId);

        Assert.Null(canvas.NodeAt(5000d, 5000d));
        Assert.Null(canvas.NodeAt(double.NaN, double.NaN));
    }

    [Fact]
    public void OverCard_DropPoint_GoesStandaloneEvenWithCableUnderneath()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");
        NodeViewModel glitch = Node(canvas, "n_glitch");

        // Just inside the producer's bottom edge: covered by the card, ~1 px from its output cable.
        double x = glitch.X + glitch.Width / 2d;
        double y = glitch.Y + glitch.Height - 1d;

        // The VM halves: the point is covered by a card AND a video cable is inside the splice radius.
        NodeViewModel? covering = canvas.NodeAt(x, y);
        Assert.NotNull(covering);
        Assert.Equal(glitch.InstanceId, covering.InstanceId);
        Assert.NotNull(canvas.HitTestEdge(x, y, NodeCanvasViewModel.PaletteSnapDistance, videoOnly: true));

        // The splice predicate alone would split that cable: prove it on a twin canvas.
        NodeCanvasViewModel unguarded = Loaded();
        Assert.True(unguarded.DropEffectOnEdge(effect, x, y));

        // The composed preview clears over the card instead of promising that splice.
        canvas.UpdatePaletteDrag(x, y, overCard: false);
        Assert.True(canvas.IsPaletteDragOver);
        Assert.Null(canvas.HoveredEdge);

        // The composed drop goes standalone: no cable is split and the new card has no edges.
        int edgesBefore = canvas.Graph.Edges.Count;
        canvas.DropPaletteEffect(effect, x, y, overCard: false);
        Assert.Equal(edgesBefore, canvas.Graph.Edges.Count);
        SceneNode added = canvas.Graph.Nodes.Single(n => n.InstanceId.StartsWith("n_add_", StringComparison.Ordinal));
        Assert.DoesNotContain(canvas.Graph.Edges, edge =>
            edge.FromInstanceId == added.InstanceId || edge.ToInstanceId == added.InstanceId);

        canvas.EndPaletteDrag();
        Assert.False(canvas.IsPaletteDragOver);
        Assert.Null(canvas.HoveredEdge);
    }

    [Fact]
    public void PaletteDrag_OverCable_SetsPreviewAndTheDropSplices()
    {
        NodeCanvasViewModel canvas = Loaded();
        IEffect effect = Catalog.Single(e => e.Id == "fx.block_glitch");
        (double x, double y) = canvas.Edges[0].PointAt(0.5);

        canvas.UpdatePaletteDrag(x, y, overCard: false);
        Assert.True(canvas.IsPaletteDragOver);
        Assert.NotNull(canvas.HoveredEdge);

        int edgesBefore = canvas.Graph.Edges.Count;
        canvas.DropPaletteEffect(effect, x, y, overCard: false);
        Assert.Equal(edgesBefore + 1, canvas.Graph.Edges.Count);

        canvas.EndPaletteDrag();
        Assert.False(canvas.IsPaletteDragOver);
        Assert.Null(canvas.HoveredEdge);
    }

    [Fact]
    public void ModularControlNodes_SupportAddCablePickerLiveMeterAndDisconnect()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        SceneGraph withAudioIn = canvas.AddControlNode(ControlNodeCatalog.AudioInId, 40, 40);
        SceneGraph withReact = canvas.AddControlNode(ControlNodeCatalog.AudioReactId, 200, 40);
        Assert.Equal(5, withReact.Nodes.Count);

        NodeViewModel audioIn = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.AudioInId);
        NodeViewModel audioReact = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.AudioReactId);
        NodeViewModel dither = Node(canvas, "n_dither");

        // Spectrum cannot connect to a video effect; DragCable marks it invalid.
        canvas.BeginControlCable(audioIn, "spectrum", PortKind.Spectrum);
        canvas.DragCable(dither.X, dither.Y, dither);
        Assert.True(canvas.PendingEdgeInvalid);

        // Spectrum connects cleanly to AudioReact's spectrum input port.
        canvas.DragCable(audioReact.X, audioReact.Y, audioReact, audioReact.ControlInputs[0]);
        Assert.False(canvas.PendingEdgeInvalid);
        Assert.True(canvas.TryCompleteControlCable(audioReact, audioReact.ControlInputs[0], out _, out _));
        ControlEdge portEdge = Assert.Single(canvas.Graph.ControlEdges);
        Assert.Equal(1f, portEdge.Amount);
        Assert.False(portEdge.Bipolar);

        // Envelope from AudioReact dropped on Dither yields target param candidates and wires on pick.
        canvas.BeginControlCable(audioReact, "envelope", PortKind.Scalar);
        Assert.False(canvas.TryCompleteControlCable(dither, null, out EdgeViewModel? pending, out IReadOnlyList<ControlTargetCandidate> candidates));
        Assert.NotNull(pending);
        Assert.NotEmpty(candidates);
        Assert.True(canvas.CompleteControlCableToTarget(pending!, dither, candidates[0]));
        Assert.Equal(2, canvas.Graph.ControlEdges.Count);
        ControlEdge paramEdge = canvas.Graph.ControlEdges[1];
        Assert.Equal(0.5f, paramEdge.Amount);
        Assert.True(paramEdge.Bipolar);
        Assert.Equal(2, canvas.Edges.Count(e => e.IsControl));

        // Live signal level updates control-card meter width.
        NodeViewModel liveAudioReact = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.AudioReactId);
        canvas.UpdateControlLevels(new Dictionary<string, float> { [liveAudioReact.InstanceId] = 0.75f });
        Assert.Equal(0.75, liveAudioReact.LiveSignal, 3);
        Assert.True(liveAudioReact.LiveMeterWidth > 0);

        // Disconnecting a control cable leaves video edges intact.
        EdgeViewModel controlCable = canvas.Edges.First(e => e.IsControl && e.ToId == "n_dither");
        Assert.True(canvas.DisconnectEdge(controlCable));
        Assert.Single(canvas.Graph.ControlEdges);
        Assert.Equal(2, canvas.Graph.Edges.Count);
    }

    [Fact]
    public void ControlPins_PlaceLeftAndRightSocketsCleanlyAndSnapNearbyDrops()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.Load(SceneRenderer.DefaultScene);

        canvas.AddControlNode(ControlNodeCatalog.RandomId, 100, 100);
        canvas.AddControlNode(ControlNodeCatalog.CombineId, 320, 100);

        NodeViewModel random = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.RandomId);
        NodeViewModel combine = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.CombineId);
        NodeViewModel dither = Node(canvas, "n_dither");

        // Left-edge pins center at x=0 (-11 socket), right-edge output pins center at x=Width (Width-11 socket).
        Assert.Equal(-ControlPortPin.HitRadius, combine.ControlInputs[0].CanvasLeft);
        Assert.Equal(combine.Width - ControlPortPin.HitRadius, combine.ControlOutputs[0].CanvasLeft);

        // 4-input combine card grows taller than default NodeHeight so adjacent pins do not overlap.
        Assert.True(combine.Height > NodeCanvasViewModel.NodeHeight);
        Assert.True(combine.ControlInputs[1].CenterY - combine.ControlInputs[0].CenterY >= 14d);

        // Dropping near Combine's in1 pin (14 px outside the left card edge) snaps magnetically and wires directly.
        double nearX = combine.X - 14;
        double nearY = combine.Y + combine.ControlInputs[1].CenterY + 3;
        canvas.BeginControlCable(random, "value", PortKind.Scalar);
        canvas.DragCable(nearX, nearY, hover: null);
        Assert.False(canvas.PendingEdgeInvalid);
        Assert.Equal(combine.X, canvas.PendingEdge!.X2, 2);
        Assert.Equal(combine.Y + combine.ControlInputs[1].CenterY, canvas.PendingEdge.Y2, 2);

        NodeViewModel? snapped = canvas.FindNearestControlDropTarget(
            nearX, nearY, PortKind.Scalar, random.InstanceId, out ControlPortPin? snappedPin);
        Assert.Same(combine, snapped);
        Assert.Equal("in1", snappedPin?.PortId);
        Assert.True(canvas.TryCompleteControlCable(snapped!, snappedPin, out _, out _));
        Assert.Contains(canvas.Graph.ControlEdges,
            e => e.FromInstanceId == random.InstanceId && e.ToInstanceId == combine.InstanceId && e.ToTargetId == "in1");

        // Video port snap within 20 px above Dither's top edge connects without hovering directly inside the card.
        NodeViewModel cam = Node(canvas, "n_cam1");
        NodeViewModel ditherLatest = Node(canvas, "n_dither");
        canvas.BeginCable(cam);
        NodeViewModel? snappedVideo = canvas.FindNearestVideoDropTarget(
            ditherLatest.X + ditherLatest.Width / 2d + 5, ditherLatest.Y - 12, cam.InstanceId, out int snappedPort);
        Assert.Same(ditherLatest, snappedVideo);
        Assert.Equal(0, snappedPort);
    }

    [Fact]
    public void SourceNode_ExposesAudioControlPinsAndWiresToAudioReactAndParams()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        NodeViewModel cam = Node(canvas, "n_cam1");
        Assert.Equal(2, cam.ControlOutputs.Count);
        Assert.Equal("spectrum", cam.ControlOutputs[0].PortId);
        Assert.Equal(PortKind.Spectrum, cam.ControlOutputs[0].Kind);
        Assert.Equal("level", cam.ControlOutputs[1].PortId);
        Assert.Equal(PortKind.Scalar, cam.ControlOutputs[1].Kind);

        canvas.AddControlNode(ControlNodeCatalog.AudioReactId, 320, 120);
        NodeViewModel audioReact = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.AudioReactId);
        NodeViewModel dither = Node(canvas, "n_dither");

        // Source.spectrum cannot drop onto effect scalar param, but snaps/wires to ctrl.audio_react.spectrum.
        canvas.BeginControlCable(cam, "spectrum", PortKind.Spectrum);
        canvas.DragCable(dither.X, dither.Y, dither);
        Assert.True(canvas.PendingEdgeInvalid);
        Assert.True(canvas.TryCompleteControlCable(audioReact, audioReact.ControlInputs[0], out _, out _));

        // Source.level wires directly to an effect parameter.
        canvas.BeginControlCable(cam, "level", PortKind.Scalar);
        Assert.False(canvas.TryCompleteControlCable(dither, null, out EdgeViewModel? pending, out IReadOnlyList<ControlTargetCandidate> candidates));
        Assert.True(canvas.CompleteControlCableToTarget(pending!, dither, candidates[0]));

        Assert.Equal(2, canvas.Graph.ControlEdges.Count);
        EdgeViewModel spectrumEdge = canvas.Edges.Single(e => e.IsControl && e.FromId == cam.InstanceId && e.FromPortId == "spectrum");
        Assert.Equal(PortKind.Spectrum, spectrumEdge.SignalKind);
    }

    [Fact]
    public void MultiModulatorsIntoOneNode_SetBadgeFanEndpointsStaggerLabelsAndAnnotatePicker()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        canvas.AddControlNode(ControlNodeCatalog.SineId, 40, 80);
        canvas.AddControlNode(ControlNodeCatalog.RandomId, 40, 160);

        NodeViewModel sine = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.SineId);
        NodeViewModel random = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.RandomId);
        NodeViewModel dither = Node(canvas, "n_dither");

        canvas.BeginControlCable(sine, "value", PortKind.Scalar);
        Assert.False(canvas.TryCompleteControlCable(dither, null, out EdgeViewModel? p1, out IReadOnlyList<ControlTargetCandidate> c1));
        Assert.True(canvas.CompleteControlCableToTarget(p1!, dither, c1[0]));

        // Picker annotates the already-modulated target parameter when wiring a second modulator.
        NodeViewModel ditherRefreshed = Node(canvas, "n_dither");
        NodeViewModel randomRefreshed = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.RandomId);
        canvas.BeginControlCable(randomRefreshed, "value", PortKind.Scalar);
        Assert.False(canvas.TryCompleteControlCable(ditherRefreshed, null, out EdgeViewModel? p2, out IReadOnlyList<ControlTargetCandidate> c2));
        Assert.Contains("(● 1)", c2[0].Label, StringComparison.Ordinal);
        Assert.True(canvas.CompleteControlCableToTarget(p2!, ditherRefreshed, c2[0]));

        NodeViewModel ditherFinal = Node(canvas, "n_dither");
        Assert.Equal(2, ditherFinal.IncomingControlCount);
        Assert.True(ditherFinal.HasMultiControlBadge);
        Assert.Equal("2", ditherFinal.MultiControlBadgeText);

        EdgeViewModel[] controlEdges = canvas.Edges.Where(e => e.IsControl && e.ToId == ditherFinal.InstanceId).ToArray();
        Assert.Equal(2, controlEdges.Length);
        Assert.NotEqual(controlEdges[0].Y2, controlEdges[1].Y2);
        Assert.True(Math.Abs(controlEdges[0].LabelY - controlEdges[1].LabelY) >= 12.0);

        // Hovered node takes focus priority over Selected for cable highlighting.
        canvas.Select(ditherFinal);
        Assert.Equal(ditherFinal.InstanceId, canvas.ActiveNodeId);
        NodeViewModel sineFinal = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.SineId);
        canvas.SetHoveredNode(sineFinal);
        Assert.Equal(sineFinal.InstanceId, canvas.ActiveNodeId);
        canvas.SetHoveredNode(null);
        Assert.Equal(ditherFinal.InstanceId, canvas.ActiveNodeId);
    }

    [Fact]
    public void TryCreateAndConnectFromPendingCable_Video_CreatesNodeAtPortAndPreservesControlEdges()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        // Add an existing control edge to verify it survives node creation + video wiring.
        canvas.AddControlNode(ControlNodeCatalog.SineId, 40, 80);
        NodeViewModel sine = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.SineId);
        NodeViewModel dither = Node(canvas, "n_dither");
        canvas.BeginControlCable(sine, "value", PortKind.Scalar);
        Assert.False(canvas.TryCompleteControlCable(dither, null, out EdgeViewModel? pCtrl, out IReadOnlyList<ControlTargetCandidate> cCtrl));
        Assert.True(canvas.CompleteControlCableToTarget(pCtrl!, dither, cCtrl[0]));
        int controlCountBefore = canvas.Graph.ControlEdges.Count;

        NodeViewModel cam = Node(canvas, "n_cam1");
        canvas.BeginCable(cam);

        NodePaletteEntry blurEntry = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Video)
            .Single(e => e.Id == "fx.blur");

        bool wired = canvas.TryCreateAndConnectFromPendingCable(
            blurEntry, 420, 260,
            out NodeViewModel? created, out _, out IReadOnlyList<ControlTargetCandidate> candidates);

        Assert.True(wired);
        Assert.NotNull(created);
        Assert.Empty(candidates);
        Assert.Null(canvas.PendingEdge);
        Assert.Equal(420 - NodeCanvasViewModel.NodeWidth / 2d, created!.X, 1);
        Assert.Equal(260, created.Y, 1);
        Assert.Contains(canvas.Graph.Edges,
            e => e.FromInstanceId == cam.InstanceId && e.ToInstanceId == created.InstanceId && e.ToPort == 0);
        Assert.Equal(controlCountBefore, canvas.Graph.ControlEdges.Count);
    }

    [Fact]
    public void TryCreateAndConnectFromPendingCable_Spectrum_WiresDirectlyToAudioReactOrOutput()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        NodeViewModel cam = Node(canvas, "n_cam1");
        canvas.BeginControlCable(cam, "spectrum", PortKind.Spectrum);

        NodePaletteEntry reactEntry = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Spectrum)
            .Single(e => e.Id == ControlNodeCatalog.AudioReactId);

        bool wired = canvas.TryCreateAndConnectFromPendingCable(
            reactEntry, 380, 180,
            out NodeViewModel? created, out _, out IReadOnlyList<ControlTargetCandidate> candidates);

        Assert.True(wired);
        Assert.NotNull(created);
        Assert.Empty(candidates);
        Assert.Null(canvas.PendingEdge);
        Assert.Equal(380, created!.X, 1);
        Assert.Equal(180 - NodeCanvasViewModel.NodeHeight / 2d, created.Y, 1);
        Assert.Contains(canvas.Graph.ControlEdges,
            e => e.FromInstanceId == cam.InstanceId
                 && e.FromPortId == "spectrum"
                 && e.ToInstanceId == created.InstanceId
                 && e.ToTargetId == "spectrum");
    }

    [Fact]
    public void TryCreateAndConnectFromPendingCable_ScalarAndTrigger_WiresControlPortOrReturnsEffectCandidates()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        canvas.AddControlNode(ControlNodeCatalog.BeatId, 40, 80);
        NodeViewModel beat = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.BeatId);

        // Trigger -> ctrl.sine prefers exact Trigger port ("reset") over Scalar ("rateMod").
        canvas.BeginControlCable(beat, "beat", PortKind.Trigger);
        NodePaletteEntry sineEntry = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Trigger)
            .Single(e => e.Id == ControlNodeCatalog.SineId);

        bool wiredSine = canvas.TryCreateAndConnectFromPendingCable(
            sineEntry, 240, 100,
            out NodeViewModel? createdSine, out _, out _);

        Assert.True(wiredSine);
        Assert.NotNull(createdSine);
        Assert.Contains(canvas.Graph.ControlEdges,
            e => e.FromInstanceId == beat.InstanceId && e.ToInstanceId == createdSine!.InstanceId && e.ToTargetId == "reset");

        // Scalar -> single-param generator (gen.plasma: speed) wires automatically in one step.
        NodeViewModel sineLatest = Node(canvas, createdSine!.InstanceId);
        canvas.BeginControlCable(sineLatest, "value", PortKind.Scalar);
        NodePaletteEntry plasmaEntry = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Scalar)
            .Single(e => e.Id == "gen.plasma");

        bool wiredPlasma = canvas.TryCreateAndConnectFromPendingCable(
            plasmaEntry, 440, 120,
            out NodeViewModel? createdPlasma, out _, out IReadOnlyList<ControlTargetCandidate> plasmaCandidates);

        Assert.True(wiredPlasma);
        Assert.NotNull(createdPlasma);
        Assert.Empty(plasmaCandidates);
        Assert.Contains(canvas.Graph.ControlEdges,
            e => e.FromInstanceId == sineLatest.InstanceId && e.ToInstanceId == createdPlasma!.InstanceId && e.ToTargetId == "speed");

        // Scalar -> multi-param effect (fx.blur) creates node and returns candidates for picker, preserving PendingEdge until picked/cancelled.
        NodeViewModel sineForBlur = Node(canvas, createdSine.InstanceId);
        canvas.BeginControlCable(sineForBlur, "value", PortKind.Scalar);
        NodePaletteEntry blurEntry = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Scalar)
            .Single(e => e.Id == "fx.blur");

        bool wiredBlur = canvas.TryCreateAndConnectFromPendingCable(
            blurEntry, 440, 260,
            out NodeViewModel? createdBlur, out EdgeViewModel? pendingForPicker, out IReadOnlyList<ControlTargetCandidate> blurCandidates);

        Assert.False(wiredBlur);
        Assert.NotNull(createdBlur);
        Assert.NotNull(pendingForPicker);
        Assert.NotNull(canvas.PendingEdge);
        Assert.True(blurCandidates.Count > 1);
        Assert.True(canvas.CompleteControlCableToTarget(pendingForPicker!, createdBlur!, blurCandidates[0]));
        Assert.Null(canvas.PendingEdge);
        Assert.Contains(canvas.Graph.ControlEdges,
            e => e.FromInstanceId == sineForBlur.InstanceId
                 && e.ToInstanceId == createdBlur!.InstanceId
                 && e.ToTargetId == blurCandidates[0].TargetId);
    }

    [Fact]
    public void InsertAndDeleteReroute_PreservesControlModulationAndVideoChain()
    {
        NodeCanvasViewModel canvas = Loaded();
        EdgeViewModel videoEdge = canvas.Edges.First(e => !e.IsControl);
        (double vx, double vy) = videoEdge.PointAt(0.5);

        Assert.True(canvas.InsertRerouteOnEdge(videoEdge, vx, vy));
        NodeViewModel reroute = canvas.Nodes.Single(n => n.IsReroute);
        Assert.Equal(NodeCanvasViewModel.RerouteSize, reroute.Width);
        Assert.Equal(PortKind.Video, reroute.RerouteDomain);

        canvas.Select(reroute);
        Assert.True(canvas.DeleteSelected());
        Assert.DoesNotContain(canvas.Nodes, n => n.IsReroute);
        Assert.Contains(canvas.Graph.Edges, e => e.FromInstanceId == videoEdge.FromId && e.ToInstanceId == videoEdge.ToId);
    }

    [Fact]
    public void DropControlCableOnExposedParamPin_WiresDirectlyWithoutTargetPicker()
    {
        NodeCanvasViewModel canvas = Loaded();
        canvas.AddControlNode(ControlNodeCatalog.SineId, 20, 120);
        NodeViewModel sine = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.SineId);

        Assert.True(canvas.ToggleExposedParam("n_glitch", "amount", true));
        NodeViewModel glitch = canvas.Nodes.Single(n => n.InstanceId == "n_glitch");
        ControlPortPin exposedPin = glitch.ExposedPins.Single(p => p.PortId == "amount");

        canvas.BeginControlCable(sine, "value", PortKind.Scalar);
        bool wired = canvas.TryCompleteControlCable(glitch, exposedPin, out _, out IReadOnlyList<ControlTargetCandidate> candidates);

        Assert.True(wired);
        Assert.Empty(candidates);
        Assert.Contains(canvas.Graph.ControlEdges, e =>
            e.FromInstanceId == sine.InstanceId && e.ToInstanceId == "n_glitch" && e.ToTargetId == "amount");
    }

    [Fact]
    public void MultiInputEffectCard_ExposesNamedVideoPinsAndSmartFreePortOrder()
    {
        NodeCanvasViewModel canvas = Loaded();
        canvas.AddEffectStandalone(Catalog.Single(e => e.Id == "fx.masked_blend"), 160, 220);
        NodeViewModel blend = canvas.Nodes.Single(n => n.EffectId == "fx.masked_blend");

        Assert.True(blend.HasMultiEffectInputPorts);
        Assert.False(blend.HasSingleInputPort);
        Assert.Equal(3, blend.VideoInputPortCount);
        Assert.Equal(["A", "B", "Mask"], blend.VideoInputPins.Select(p => p.Title).ToArray());

        Assert.Equal(0, canvas.NextFreePort(blend));
        canvas.BeginCable(Node(canvas, "n_cam1"));
        Assert.True(canvas.CompleteCable(blend, 0));

        Assert.Equal(1, canvas.NextFreePort(blend));
        canvas.BeginCable(canvas.Nodes.Single(n => n.InstanceId == "n_glitch"));
        Assert.True(canvas.CompleteCable(blend, 2));

        Assert.Equal(1, canvas.NextFreePort(blend));
        Assert.Equal("A", canvas.Edges.Single(e => !e.IsControl && e.ToId == blend.InstanceId && e.ToPort == 0).Label);
        Assert.Equal("Mask", canvas.Edges.Single(e => !e.IsControl && e.ToId == blend.InstanceId && e.ToPort == 2).Label);
    }

    [Fact]
    public void SyncNodeGradient_PersistsInGraphAndEmitsSceneChangedWhileKeepingInspectorOpen()
    {
        NodeCanvasViewModel canvas = Loaded();
        canvas.AddEffectStandalone(Catalog.Single(e => e.Id == "fx.gradient_map"), 160, 220);
        NodeViewModel node = canvas.Nodes.Single(n => n.EffectId == "fx.gradient_map");
        canvas.OpenParams(node);
        SceneGraph? emitted = null;
        canvas.SceneChanged += g => emitted = g;

        canvas.SyncNodeGradient(node.InstanceId, "gradient", GradientPresets.Plasma);

        Assert.NotNull(emitted);
        Assert.NotNull(canvas.Params);
        Assert.Equal(GradientPresets.Plasma, emitted!.Nodes.Single(n => n.InstanceId == node.InstanceId).Gradients?["gradient"]);
        Assert.Equal(GradientPresets.Plasma, canvas.Nodes.Single(n => n.InstanceId == node.InstanceId).Gradients?["gradient"]);
    }

    [Fact]
    public void CableAndNodeDragAtViewportEdge_AutoPanAndKeepPointerPinned()
    {
        const double width = 800d;
        const double height = 600d;
        NodeCanvasViewModel canvas = Loaded();
        NodeViewModel bare = canvas.Nodes[0];

        // No drag in flight: edge calls are no-ops.
        Assert.False(canvas.PanCableAtEdge(width - 1, height / 2, width, height));
        Assert.False(canvas.PanNodeAtEdge(width - 1, height / 2, width, height));

        canvas.AddControlNode(ControlNodeCatalog.SineId, 40, 40);
        NodeViewModel sine = canvas.Nodes.Single(n => n.EffectId == ControlNodeCatalog.SineId);
        canvas.BeginControlCable(sine, "value", PortKind.Scalar);

        // Interior pointer leaves the view and the cable head where the caller dragged it.
        canvas.DragCable(400, 300, null);
        double panX = canvas.PanX;
        double panY = canvas.PanY;
        Assert.False(canvas.PanCableAtEdge(width / 2, height / 2, width, height));
        Assert.Equal(panX, canvas.PanX);
        Assert.Equal(panY, canvas.PanY);

        // Right edge pans content left; the head follows the same screen point in the moved scene.
        Assert.True(canvas.PanCableAtEdge(width - 2, height / 2, width, height));
        Assert.True(canvas.PanX < panX);
        (double sceneX, double sceneY) = canvas.ScreenToScene(width - 2, height / 2);
        Assert.Equal(sceneX, canvas.PendingEdge!.X2, 4);
        Assert.Equal(sceneY, canvas.PendingEdge.Y2, 4);

        // Left edge pans the other way; top edge does the same vertically.
        panX = canvas.PanX;
        panY = canvas.PanY;
        Assert.True(canvas.PanCableAtEdge(2, 2, width, height));
        Assert.True(canvas.PanX > panX);
        Assert.True(canvas.PanY > panY);

        // Bottom edge pans down (content up) and clamps the pointer scene coords.
        panX = canvas.PanX;
        panY = canvas.PanY;
        Assert.True(canvas.PanCableAtEdge(width / 2, height - 1, width, height));
        Assert.Equal(panX, canvas.PanX);
        Assert.True(canvas.PanY < panY);
        canvas.CancelCable();
        Assert.False(canvas.PanCableAtEdge(width - 1, height / 2, width, height));

        // Dragging a card near the edge pans too and keeps the card under the same offset.
        canvas.BeginDrag(bare, bare.X + 8, bare.Y + 8);
        Assert.True(canvas.IsDraggingNode);
        double nodeX = bare.X;
        panX = canvas.PanX;
        Assert.True(canvas.PanNodeAtEdge(1, height / 2, width, height));
        Assert.True(canvas.PanX > panX);
        Assert.True(bare.X < nodeX);
        canvas.CancelDrag();
        Assert.False(canvas.IsDraggingNode);
    }
}
