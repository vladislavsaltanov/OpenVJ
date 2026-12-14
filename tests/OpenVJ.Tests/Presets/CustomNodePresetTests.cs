using System.Collections.Generic;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Presets;

/// <summary>
/// Custom function nodes survive preset save/load with their code, input name, and argument metadata; presets
/// without them keep their pinned wire shape unchanged.
/// </summary>
public sealed class CustomNodePresetTests
{
    [Fact]
    public void RoundTrip_PreservesVideoAndControlCustomNodes()
    {
        CustomNodeData video = new(
            "out.rgb *= 1.0 + amount;",
            "In",
            [new CustomArg("amount", 0.25f)]);
        CustomNodeData control = new(
            "in * gain + offset",
            "in",
            [new CustomArg("gain", 2f), new CustomArg("offset", -0.5f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c", NodeKind.ControlProcessor, "ctrl.custom", true,
                    new Dictionary<string, ParamValue>(), Custom: control),
                new SceneNode("f", NodeKind.Effect, "fx.custom", true,
                    new Dictionary<string, ParamValue>(), Custom: video),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("f", "out")]);

        ScenePreset preset = new() { Id = "custom", Title = "Custom", Graph = graph };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset loaded = ScenePresetSerializer.Deserialize(json);

        CustomNodeData? loadedVideo = loaded.Graph.Nodes[1].Custom;
        Assert.NotNull(loadedVideo);
        Assert.Equal(video.Code, loadedVideo!.Code);
        Assert.Equal(video.InputName, loadedVideo.InputName);
        Assert.Single(loadedVideo.Args);
        Assert.Equal(new CustomArg("amount", 0.25f), loadedVideo.Args[0]);

        CustomNodeData? loadedControl = loaded.Graph.Nodes[0].Custom;
        Assert.NotNull(loadedControl);
        Assert.Equal(control.Code, loadedControl!.Code);
        Assert.Equal(2, loadedControl.Args.Count);
        Assert.Equal(new CustomArg("gain", 2f), loadedControl.Args[0]);
        Assert.Equal(new CustomArg("offset", -0.5f), loadedControl.Args[1]);

        Assert.Contains("\"custom\"", json, System.StringComparison.Ordinal);
        Assert.Contains("\"code\"", json, System.StringComparison.Ordinal);
        Assert.Contains("\"input\"", json, System.StringComparison.Ordinal);
    }

    [Fact]
    public void NodesWithoutCustomData_OmitTheField()
    {
        SceneGraph graph = SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]);
        ScenePreset preset = new() { Id = "plain", Title = "Plain", Graph = graph };

        string json = ScenePresetSerializer.Serialize(preset);

        Assert.DoesNotContain("\"custom\"", json, System.StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedCustomObject_ThrowsScenePresetException()
    {
        const string json = """
            {
              "schema": "scene/3",
              "schemaVersion": 3,
              "id": "bad",
              "title": "Bad",
              "nodes": [
                {
                  "instanceId": "f",
                  "kind": "effect",
                  "effectId": "fx.custom",
                  "enabled": true,
                  "custom": {
                    "code": 42,
                    "In": "In",
                    "args": []
                  }
                }
              ],
              "edges": []
            }
            """;

        Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));
    }

    [Fact]
    public void TooManyCustomArgs_ThrowsScenePresetException()
    {
        const string json = """
            {
              "schema": "scene/3",
              "schemaVersion": 3,
              "id": "bad",
              "title": "Bad",
              "nodes": [
                {
                  "instanceId": "f",
                  "kind": "effect",
                  "effectId": "fx.custom",
                  "enabled": true,
                  "custom": {
                    "code": "",
                    "In": "In",
                    "args": [
                      { "name": "a0", "default": 0 },
                      { "name": "a1", "default": 0 },
                      { "name": "a2", "default": 0 },
                      { "name": "a3", "default": 0 },
                      { "name": "a4", "default": 0 },
                      { "name": "a5", "default": 0 },
                      { "name": "a6", "default": 0 },
                      { "name": "a7", "default": 0 },
                      { "name": "a8", "default": 0 }
                    ]
                  }
                }
              ],
              "edges": []
            }
            """;

        Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));
    }
}
