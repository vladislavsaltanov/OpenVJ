using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>Headless tests for display-suspend frame gating and control telemetry detection.</summary>
public sealed class RenderSuspensionTests
{
    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(true, true, false, false, true)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, true, false, true, false)]
    public void ShouldSuspendFrame_RespectsDisplayAndRecordingOverrides(
        bool displaySuspended, bool isOccluded, bool isRecording, bool hasOfflinePass, bool expected)
    {
        Assert.Equal(expected, RenderLoop.ShouldSuspendFrame(displaySuspended, isOccluded, isRecording, hasOfflinePass));
    }

    [Fact]
    public void ContainsControlNodes_ReturnsFalseForVideoOnlyDefaultScene()
    {
        Assert.False(SceneRenderer.ContainsControlNodes(SceneRenderer.DefaultScene));
        Assert.False(SceneRenderer.ContainsControlNodes(SceneRenderer.ReferenceScene));
    }

    [Fact]
    public void ContainsControlNodes_ReturnsTrueWhenControlNodePresent()
    {
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("n_src", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                new SceneNode("n_lfo", NodeKind.ControlSource, "ctrl.sine", true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_src", "n_out", 0)]);

        Assert.True(SceneRenderer.ContainsControlNodes(graph));
    }
}
