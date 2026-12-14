using System.Collections.Generic;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Custom function inspector editor: validation (identifier rules, control expression parse), argument
/// add/remove/cap, Apply publishing <see cref="CustomNodeData"/>, and scene-graph propagation.
/// </summary>
public sealed class CustomNodeEditorTests
{
    private static NodeViewModel Card(SceneNode node, int slot = 0)
        => new(slot, node, "Custom", true, _ => { }, _ => { });

    private static NodeParamsViewModel Inspector(SceneNode node, System.Action<CustomNodeData>? onCustomChanged)
        => new(Card(node), null, _ => { }, () => { }, onCustomChanged: onCustomChanged);

    private static SceneNode VideoNode(CustomNodeData? custom = null)
        => new("n_custom", NodeKind.Effect, CustomNodeRules.VideoEffectId, true, SceneNode.EmptyParams, Custom: custom);

    private static SceneNode ControlNode(CustomNodeData? custom = null)
        => new("n_ctrl", NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, true,
            SceneNode.EmptyParams, Custom: custom);

    [Fact]
    public void Inspector_VideoNode_ExposesEditorAndNamedArgRows()
    {
        CustomNodeData data = new("Out.rgb *= amount;", "In",
            [new CustomArg("amount", 0.25f), new CustomArg("bias", 1f)]);
        using NodeParamsViewModel vm = Inspector(VideoNode(data), _ => { });

        Assert.True(vm.IsCustomNode);
        Assert.NotNull(vm.CustomEditor);
        Assert.Equal("Out.rgb *= amount;", vm.CustomEditor!.Code);
        Assert.Equal("In", vm.CustomEditor.InputName);
        Assert.Equal(2, vm.Params.Count);
        Assert.Equal("amount", vm.Params[0].Title);
        Assert.Equal("bias", vm.Params[1].Title);
        Assert.Equal(0.25, vm.Params[0].Value, 3);
    }

    [Fact]
    public void Apply_PublishesEditedCodeInputAndArgs()
    {
        CustomNodeData? published = null;
        CustomNodeData data = new("Out.rgb *= amount;", "In", [new CustomArg("amount", 0.25f)]);
        using NodeParamsViewModel vm = Inspector(VideoNode(data), custom => published = custom);

        CustomNodeEditorViewModel editor = vm.CustomEditor!;
        editor.Code = "Out.rgb = In.rgb * gain;";
        editor.InputName = "In";
        editor.Args[0].Name = "gain";
        editor.Args[0].DefaultText = "2";
        editor.AddArgCommand.Execute(null);
        editor.Args[1].Name = "bias";
        editor.Args[1].DefaultText = "0.5";
        editor.ApplyCommand.Execute(null);

        Assert.NotNull(published);
        Assert.Equal("Out.rgb = In.rgb * gain;", published!.Code);
        Assert.Equal(2, published.Args.Count);
        Assert.Equal(new CustomArg("gain", 2f), published.Args[0]);
        Assert.Equal(new CustomArg("bias", 0.5f), published.Args[1]);
        Assert.False(editor.HasError);
    }

    [Fact]
    public void InvalidIdentifier_ShowsErrorAndBlocksApply()
    {
        bool applied = false;
        using NodeParamsViewModel vm = Inspector(
            VideoNode(new CustomNodeData("", "In", [new CustomArg("amount", 0f)])),
            _ => applied = true);
        CustomNodeEditorViewModel editor = vm.CustomEditor!;

        editor.Args[0].Name = "1bad";
        Assert.True(editor.HasError);
        Assert.Contains("1bad", editor.ErrorMessage, System.StringComparison.Ordinal);

        editor.ApplyCommand.Execute(null);

        Assert.False(applied);
    }

    [Fact]
    public void ControlEditor_ReportsExpressionParseErrorLive()
    {
        CustomNodeData data = new("in * 2", "in", []);
        using NodeParamsViewModel vm = Inspector(ControlNode(data), _ => { });
        CustomNodeEditorViewModel editor = vm.CustomEditor!;

        Assert.False(editor.HasError);

        editor.Code = "in + bogus";

        Assert.True(editor.HasError);
        Assert.Contains("bogus", editor.ErrorMessage, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddArg_StopsAtEight()
    {
        using NodeParamsViewModel vm = Inspector(
            VideoNode(new CustomNodeData("", "In", [])), _ => { });
        CustomNodeEditorViewModel editor = vm.CustomEditor!;

        for (int i = 0; i < 10; i++)
            editor.AddArgCommand.Execute(null);

        Assert.Equal(CustomNodeRules.MaxArgs, editor.Args.Count);
        Assert.False(editor.CanAddArg);
    }

    [Fact]
    public void SyncNodeCustom_UpdatesGraphAndCardAndRaisesSceneChanged()
    {
        IEffect[] catalog = [];
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(catalog);
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                new SceneNode("n_custom", NodeKind.Effect, CustomNodeRules.VideoEffectId, true,
                    SceneNode.EmptyParams, Custom: new CustomNodeData("Out.rgb *= 2.0;", "In", [])),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "n_custom"), SceneFixtures.Edge("n_custom", "out")]);
        canvas.Load(graph);
        int changes = 0;
        canvas.SceneChanged += _ => changes++;

        CustomNodeData updated = new("Out.rgb *= 3.0;", "In", [new CustomArg("amount", 1f)]);
        canvas.SyncNodeCustom("n_custom", updated);

        Assert.Equal(1, changes);
        CustomNodeData? graphCustom = canvas.Graph.Nodes[1].Custom;
        Assert.NotNull(graphCustom);
        Assert.Equal(updated.Code, graphCustom!.Code);
        Assert.Equal(updated.Args[0], graphCustom.Args[0]);
        Assert.Equal(updated.Code, canvas.Nodes.Single(n => n.InstanceId == "n_custom").Custom!.Code);
    }
}
