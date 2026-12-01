using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Step-1 asset-key contract in Core/Control: malformed preset paths never throw, <c>gen.image</c> shares
/// canonical image keys while <c>gen.video_loop</c> scopes by explicit deck tag and node id, and live
/// parameter/bypass edits preserve <see cref="SceneNode.Assets"/>.
/// </summary>
public sealed class GraphSchedulerAssetTests
{
    private static readonly FrameContext Frame = new(1, 0.5);

    [Fact]
    public void AssetPathKey_CanonicalizesSafelyWithoutThrowingOnInvalidPaths()
    {
        Assert.Equal(string.Empty, AssetPathKey.Canonicalize(null));
        Assert.Equal(string.Empty, AssetPathKey.Canonicalize("   "));

        string malformed = "bad\0path|?<>\"";
        Assert.Equal(malformed, AssetPathKey.Canonicalize("  " + malformed + "  "));

        string rel = Path.Combine(".", "folder", "..", "image.png");
        Assert.Equal(Path.GetFullPath(rel), AssetPathKey.Canonicalize(rel));
    }

    [Fact]
    public void GraphScheduler_PassesResolvedAssetTextureByDeckTagAndFallsBackToInvalid()
    {
        EffectRegistry registry = new();
        FakeEffect imageEffect = new(AssetPathKey.ImageEffectId, parameters:
        [
            new EffectParam("path", ParamType.Texture, "Image", 0f),
            new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f),
        ]);
        FakeEffect videoEffect = new(AssetPathKey.VideoLoopEffectId, parameters:
        [
            new EffectParam("path", ParamType.Texture, "Video", 0f),
            new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f),
        ]);
        registry.Register(imageEffect);
        registry.Register(videoEffect);

        SceneCompiler compiler = new(registry, new FakeEffectHost());
        using GraphScheduler schedulerB = new(compiler, deckTag: "B");

        string imgPath = Path.GetFullPath("pic.png");
        string vidPath = Path.GetFullPath("loop.mp4");
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("n_img", NodeKind.Effect, AssetPathKey.ImageEffectId, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = imgPath }),
                new SceneNode("n_vid", NodeKind.Effect, AssetPathKey.VideoLoopEffectId, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = vidPath }),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("n_img", "out")]);

        schedulerB.Apply(graph);

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources[AssetPathKey.ImageSourceKey(imgPath)] = FakeRenderContext.Texture(11, 800, 600);
        // Video loop uses deckTag="B" + instanceId="n_vid"; deckTag="A" must not match.
        sources.Sources[AssetPathKey.VideoLoopSourceKey("B", "n_vid", vidPath)] = FakeRenderContext.Texture(22, 1280, 720);

        schedulerB.Execute(Frame, render, sources);

        Assert.Equal(11, imageEffect.Instances[0].LastSource.SlotId);
        Assert.Equal(22, videoEffect.Instances[0].LastSource.SlotId);

        // Removing source entry falls back to default (invalid GpuTextureRef) for placeholder rendering.
        sources.Sources.Clear();
        schedulerB.Execute(Frame, render, sources);

        Assert.False(imageEffect.Instances[0].LastSource.IsValid);
        Assert.False(videoEffect.Instances[0].LastSource.IsValid);
    }

    [Fact]
    public void DeckPair_PreservesAssetsOnParamBypassEditsAndDetectsAssetChangeInTopologyCheck()
    {
        EffectRegistry registry = new();
        FakeEffect imageEffect = new(AssetPathKey.ImageEffectId, parameters:
        [
            new EffectParam("path", ParamType.Texture, "Image", 0f),
            new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f),
        ]);
        registry.Register(imageEffect);

        SceneCompiler compiler = new(registry, new FakeEffectHost());
        using DeckPair decks = new(compiler, new TransportClock(TimeProvider.System));

        string firstPath = Path.GetFullPath("a.png");
        SceneNode imageNode = new("n_img", NodeKind.Effect, AssetPathKey.ImageEffectId, true,
            SceneNode.EmptyParams, Assets: new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = firstPath });
        SceneGraph graph = SceneGraph.Create(
            [imageNode, SceneFixtures.Output("out")],
            [SceneFixtures.Edge("n_img", "out")]);

        decks.Load(Deck.A, new SceneBank("b1", "Bank 1", graph));
        decks.ApplyCommand(new FrameCommand(CommandKind.SetParam, Slot: 0, ParamIndex: 0, Value: 2f, Value2: float.NaN));
        decks.ApplyCommand(new FrameCommand(CommandKind.SetBypass, Slot: 0, ParamIndex: 0, Value: 0f, Value2: float.NaN));
        decks.FlushEdits();

        SceneNode edited = decks.GraphOf(Deck.A).Nodes[0];
        Assert.Equal(firstPath, edited.AssetOf("path"));
        Assert.False(edited.Enabled);
        Assert.Equal(2f, edited.Params["fit"].X);

        SceneGraph changedAsset = SceneGraph.Create(
            [imageNode with { Assets = new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = "b.png" } },
                SceneFixtures.Output("out")],
            [SceneFixtures.Edge("n_img", "out")]);

        Assert.False(decks.TryUpdatePositions(Deck.A, changedAsset));
    }
}
