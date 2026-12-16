using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// A generator/file-only bank must not pay for capturing and converting the live camera/synthetic source:
/// the RenderLoop only pulls the live source while an awake deck references a camera source (or the mask needs it).
/// </summary>
public sealed class LiveSourceUsageTests
{
    [Fact]
    public void ContainsLiveCameraNode_OnlyEnabledCameraNodesCount()
    {
        Assert.False(SceneRenderer.ContainsLiveCameraNode(null));
        Assert.False(SceneRenderer.ContainsLiveCameraNode(SceneGraph.Empty));

        SceneGraph camera = SceneGraph.Create(
            [
                new SceneNode("n_cam", NodeKind.Source, SceneRenderer.CameraSourceId, true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_cam", "n_out", 0)]);
        Assert.True(SceneRenderer.ContainsLiveCameraNode(camera));

        SceneGraph background = SceneGraph.Create(
            [
                new SceneNode("n_bg", NodeKind.Source, SceneRenderer.BackgroundCameraSourceId, true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_bg", "n_out", 0)]);
        Assert.True(SceneRenderer.ContainsLiveCameraNode(background));

        SceneGraph disabledCamera = SceneGraph.Create(
            [
                new SceneNode("n_cam", NodeKind.Source, SceneRenderer.CameraSourceId, false, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_cam", "n_out", 0)]);
        Assert.False(SceneRenderer.ContainsLiveCameraNode(disabledCamera));
    }

    [Fact]
    public void ContainsLiveCameraNode_GeneratorOnlySceneDoesNotNeedLiveCapture()
    {
        SceneGraph generator = SceneGraph.Create(
            [
                new SceneNode("n_gen", NodeKind.Effect, "gen.gradient_noise", true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_gen", "n_out", 0)]);
        Assert.False(SceneRenderer.ContainsLiveCameraNode(generator));
    }
}
