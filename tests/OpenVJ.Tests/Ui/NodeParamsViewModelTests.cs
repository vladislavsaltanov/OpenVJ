using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

public sealed class NodeParamsViewModelTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new DeclarationHost());

    [Fact]
    public void Inspector_ExposesAssetPickerOnlyForMediaGenerators_AndMarshalsAndUnsubscribesStatus()
    {
        IEffect imageEffect = Catalog.Single(e => e.Id == AssetPathKey.ImageEffectId);
        IEffect ditherEffect = Catalog.Single(e => e.Id == "fx.dither");

        string rawPath = Path.Combine(Path.GetTempPath(), "poster.png");
        string sourceKey = AssetPathKey.ImageSourceKey(AssetPathKey.Canonicalize(rawPath));

        SceneNode imgNode = new("n_img", NodeKind.Effect, AssetPathKey.ImageEffectId, true, SceneNode.EmptyParams,
            Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = rawPath });
        SceneNode fxNode = new("n_fx", NodeKind.Effect, "fx.dither", true, SceneNode.EmptyParams);

        Action<string, AssetStatus>? subscribed = null;
        int dispatchCount = 0;

        using NodeParamsViewModel ditherVm = new(
            new NodeViewModel(1, fxNode, "Dither", true, _ => { }, _ => { }),
            ditherEffect, _ => { }, () => { });
        Assert.False(ditherVm.HasAssetPicker);

        using NodeParamsViewModel imgVm = new(
            new NodeViewModel(0, imgNode, "Image", true, _ => { }, _ => { }),
            imageEffect, _ => { }, () => { },
            queryAssetStatus: _ => new AssetStatus(AssetLoadState.Loading, "Загрузка..."),
            subscribeAssetStatus: h => subscribed += h,
            unsubscribeAssetStatus: h => subscribed -= h,
            dispatchToUi: action =>
            {
                dispatchCount++;
                action();
            });

        Assert.True(imgVm.HasAssetPicker);
        Assert.True(imgVm.HasAssetSelected);
        Assert.Equal("poster.png", imgVm.AssetFileName);
        Assert.Equal("Загрузка...", imgVm.AssetStatusText);
        Assert.NotNull(subscribed);

        // Unrelated asset key does not wake or mutate this inspector.
        subscribed!.Invoke("asset.img:other", new AssetStatus(AssetLoadState.Ready, "10x10"));
        Assert.Equal(0, dispatchCount);
        Assert.Equal("Загрузка...", imgVm.AssetStatusText);

        // Render-thread notification for matching key marshals via UI dispatcher delegate.
        subscribed.Invoke(sourceKey, new AssetStatus(AssetLoadState.Ready, "640x360"));
        Assert.Equal(1, dispatchCount);
        Assert.Equal("Готово · 640x360", imgVm.AssetStatusText);
        Assert.False(imgVm.IsAssetError);

        subscribed.Invoke(sourceKey, new AssetStatus(AssetLoadState.Error, "bad file"));
        Assert.Equal(2, dispatchCount);
        Assert.True(imgVm.IsAssetError);
        Assert.Equal("Ошибка: bad file", imgVm.AssetStatusText);

        // Dispose detaches status subscription so closing inspector stops callbacks cleanly.
        imgVm.Dispose();
        Assert.Null(subscribed);
    }

    [Fact]
    public void NodeCanvas_SetNodeAsset_PreservesControlEdgesAndKeepsInspectorOpen()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);

        ControlEdge route = ControlEdge.ForParam("n_lfo", "value", "n_vid", "speed");
        SceneGraph initial = SceneGraph.Create(
        [
            new SceneNode("n_lfo", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
            new SceneNode("n_vid", NodeKind.Effect, AssetPathKey.VideoLoopEffectId, true,
                new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["speed"] = 1.25f }),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [new SceneEdge("n_vid", "n_out", 0)],
        [route]);

        canvas.Load(initial);
        canvas.OpenParams(canvas.Nodes.Single(n => n.InstanceId == "n_vid"));
        Assert.NotNull(canvas.Params);

        string clipPath = Path.Combine(Path.GetTempPath(), "loop.mp4");
        SceneGraph? emitted = null;
        canvas.SceneChanged += g => emitted = g;

        bool changed = canvas.SetNodeAsset("n_vid", clipPath);
        Assert.True(changed);
        Assert.NotNull(emitted);
        Assert.Equal(clipPath, emitted!.Nodes.Single(n => n.InstanceId == "n_vid").AssetOf("path"));
        Assert.Equal(1.25f, emitted.Nodes.Single(n => n.InstanceId == "n_vid").Params["speed"].X);
        Assert.Single(emitted.ControlEdges, route);
        Assert.NotNull(canvas.Params);
        Assert.Equal("loop.mp4", canvas.Params!.AssetFileName);

        // Clearing asset returns to empty placeholder cleanly and keeps ControlEdges.
        Assert.True(canvas.SetNodeAsset("n_vid", null));
        Assert.Null(canvas.Graph.Nodes.Single(n => n.InstanceId == "n_vid").AssetOf("path"));
        Assert.Single(canvas.Graph.ControlEdges, route);
        Assert.Equal("Файл не выбран", canvas.Params!.AssetFileName);
    }

    [Fact]
    public void TogglePinInInspector_ExposesPinOnNodeCardWithoutClosingInspector()
    {
        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(SceneRenderer.DefaultScene);

        NodeViewModel dither = canvas.Nodes.Single(n => n.InstanceId == "n_dither");
        canvas.OpenParams(dither);
        Assert.NotNull(canvas.Params);

        ParamViewModel firstParam = canvas.Params!.Params[0];
        Assert.True(firstParam.CanPin);
        Assert.False(firstParam.IsPinned);

        firstParam.TogglePinCommand.Execute(null);
        Assert.True(firstParam.IsPinned);
        Assert.NotNull(canvas.Params);

        NodeViewModel updatedDither = canvas.Nodes.Single(n => n.InstanceId == "n_dither");
        Assert.True(updatedDither.HasExposedPin(firstParam.Id));
        Assert.True(updatedDither.HasExposedPins);
        Assert.True(updatedDither.Height > NodeCanvasViewModel.NodeHeight);

        firstParam.TogglePinCommand.Execute(null);
        Assert.False(firstParam.IsPinned);
        Assert.False(canvas.Nodes.Single(n => n.InstanceId == "n_dither").HasExposedPin(firstParam.Id));
    }
}
