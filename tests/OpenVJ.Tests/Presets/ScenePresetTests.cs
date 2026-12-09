using System.Text.Json;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Presets;

/// <summary>
/// Preset round-trip (plan task 4, spec §14). The <c>scene/2</c> wire shape is pinned for the UI and for the
/// Phase-2 tools, so these tests assert the bytes of the format — not merely that a graph survives a save.
/// </summary>
public sealed class ScenePresetTests
{
    // The pinned document from the plan: the shape the UI and Phase-2 tools read.
    private const string SampleJson = """
        {
          "schema": "scene/2",
          "schemaVersion": 2,
          "id": "vhs-singer",
          "title": "VHS сингер",
          "nodes": [
            {
              "instanceId": "n_cam1",
              "kind": "source",
              "effectId": "src.camera.1",
              "enabled": true
            },
            {
              "instanceId": "n_glitch",
              "kind": "effect",
              "effectId": "fx.rgb_shift",
              "enabled": true,
              "params": {
                "amount": 0.02,
                "splitMode": 1
              }
            },
            {
              "instanceId": "n_merge",
              "kind": "merge",
              "effectId": "core.merge",
              "enabled": false,
              "params": {
                "blendMode": 0,
                "opacity": 1,
                "offset": [
                  0.5,
                  0.25
                ],
                "tint": [
                  1,
                  0.5,
                  0.25,
                  0.75
                ]
              }
            },
            {
              "instanceId": "n_out",
              "kind": "output",
              "effectId": "core.output",
              "enabled": true
            }
          ],
          "edges": [
            {
              "from": "n_cam1",
              "to": "n_glitch",
              "toPort": 0
            },
            {
              "from": "n_glitch",
              "to": "n_merge",
              "toPort": 0
            },
            {
              "from": "n_merge",
              "to": "n_out",
              "toPort": 0
            }
          ]
        }
        """;

    [Fact]
    public void RoundTrip_PreservesNodesEdgesAndParams()
    {
        ScenePreset preset = Sample();

        ScenePreset loaded = ScenePresetSerializer.Deserialize(ScenePresetSerializer.Serialize(preset));

        Assert.Equal(preset.Id, loaded.Id);
        Assert.Equal(preset.Title, loaded.Title);
        Assert.Equal(ScenePreset.CurrentSchemaVersion, loaded.SchemaVersion);
        AssertGraphEqual(preset.Graph, loaded.Graph);
    }

    [Fact]
    public void Serialize_WritesThePinnedShapeInKeyOrder()
    {
        string json = ScenePresetSerializer.Serialize(Sample());

        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal("schema,schemaVersion,id,title,nodes,edges", JoinNames(document.RootElement));
        Assert.Equal(ScenePreset.SchemaId, document.RootElement.GetProperty("schema").GetString());

        // Indented two-space output with the title left as real UTF-8: a saved preset has to diff by line.
        Assert.StartsWith("{\n  \"schema\": \"scene/3\",\n  \"schemaVersion\": 3,\n", json);
        Assert.Contains("\"title\": \"VHS сингер\"", json);

        JsonElement merge = NodeElement(json, "n_merge");
        Assert.Equal("instanceId,kind,effectId,enabled,params", JoinNames(merge));

        JsonElement edge = document.RootElement.GetProperty("edges")[0];
        Assert.Equal("from,to,toPort", JoinNames(edge));
    }

    [Fact]
    public void Serialize_IsDeterministic()
    {
        ScenePreset preset = Sample();
        Assert.Equal(ScenePresetSerializer.Serialize(preset), ScenePresetSerializer.Serialize(preset));

        // Param maps are written in ordinal key order, so insertion order cannot leak into the file.
        string first = ScenePresetSerializer.Serialize(PresetWithParams(("zz", ParamValue.Of(2f)), ("aa", ParamValue.Of(1f))));
        string second = ScenePresetSerializer.Serialize(PresetWithParams(("aa", ParamValue.Of(1f)), ("zz", ParamValue.Of(2f))));

        Assert.Equal(first, second);
        Assert.True(first.IndexOf("\"aa\"", StringComparison.Ordinal) < first.IndexOf("\"zz\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Serialize_KeepsParamVectorsAsArraysAndScalarsAsNumbers()
    {
        using JsonDocument sample = JsonDocument.Parse(SampleJson);
        using JsonDocument written = JsonDocument.Parse(ScenePresetSerializer.Serialize(Sample()));

        JsonElement expectedGlitch = NodeElement(sample.RootElement, "n_glitch").GetProperty("params");
        JsonElement actualGlitch = NodeElement(written.RootElement, "n_glitch").GetProperty("params");
        Assert.Equal(JsonValueKind.Number, actualGlitch.GetProperty("amount").ValueKind);
        Assert.Equal(expectedGlitch.GetProperty("amount").GetSingle(), actualGlitch.GetProperty("amount").GetSingle());

        JsonElement merge = NodeElement(written.RootElement, "n_merge").GetProperty("params");
        Assert.Equal(JsonValueKind.Number, merge.GetProperty("blendMode").ValueKind);

        JsonElement offset = merge.GetProperty("offset");
        Assert.Equal(2, offset.GetArrayLength());
        Assert.Equal(0.5f, offset[0].GetSingle());
        Assert.Equal(0.25f, offset[1].GetSingle());

        Assert.Equal(4, merge.GetProperty("tint").GetArrayLength());
    }

    [Fact]
    public void Deserialize_AcceptsScalarAndArrayParamForms()
    {
        const string json = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "forms",
              "title": "forms",
              "nodes": [
                {
                  "instanceId": "n_fx",
                  "kind": "effect",
                  "effectId": "fx.rgb_shift",
                  "enabled": true,
                  "params": {
                    "scalarFromArray": [0.5],
                    "vectorFromScalar": 0.25,
                    "vector": [0.5, 0.25, 0.125],
                    "color": [1, 0.5, 0.25, 0.75]
                  }
                }
              ],
              "edges": []
            }
            """;

        SceneNode node = ScenePresetSerializer.Deserialize(json).Graph.Nodes[0];

        Assert.Equal(ParamValue.Of(0.5f), node.Params["scalarFromArray"]);
        Assert.Equal(ParamValue.Of(0.25f), node.Params["vectorFromScalar"]);
        Assert.Equal(new ParamValue(0.5f, 0.25f, 0.125f), node.Params["vector"]);
        Assert.Equal(new ParamValue(1f, 0.5f, 0.25f, 0.75f), node.Params["color"]);
    }

    // Legacy fx.image_math (one node, mathOp enum) was split into per-op fx.math_* nodes;
    // loading an old preset rewrites the node and drops the mathOp parameter.
    [Theory]
    [InlineData(0, "fx.math_add")]
    [InlineData(2, "fx.math_multiply")]
    [InlineData(7, "fx.math_power")]
    [InlineData(9, "fx.math_modulo")]
    public void Deserialize_LegacyImageMath_RewritesToSeparateMathNode(int mathOp, string expectedId)
    {
        string json = """
            {
              "schema": "scene/3",
              "schemaVersion": 3,
              "id": "legacy-math",
              "title": "legacy",
              "nodes": [
                { "instanceId": "cam", "kind": "source", "effectId": "src.camera.1", "enabled": true },
                {
                  "instanceId": "math",
                  "kind": "effect",
                  "effectId": "fx.image_math",
                  "enabled": true,
                  "params": { "mathOp": __OP__, "valueB": [0.25, 0.5, 0.75, 1], "clamp01": 1 }
                },
                { "instanceId": "out", "kind": "output", "effectId": "core.output", "enabled": true }
              ],
              "edges": [
                { "from": "cam", "to": "math", "toPort": 0 },
                { "from": "math", "to": "out", "toPort": 0 }
              ]
            }
            """.Replace("__OP__", mathOp.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        SceneNode node = ScenePresetSerializer.Deserialize(json).Graph.Nodes.Single(candidate => candidate.InstanceId == "math");

        Assert.Equal(expectedId, node.EffectId);
        Assert.False(node.Params.ContainsKey("mathOp"));
        // valueB is a scalar in the per-operation nodes: the old color's red channel becomes the scalar.
        Assert.Equal(ParamValue.Of(0.25f), node.Params["valueB"]);
        Assert.Equal(ParamValue.Of(1f), node.Params["clamp01"]);
    }

    [Fact]
    public void Deserialize_MathNodeColorValueB_ConvertsToScalar()
    {
        const string json = """
            {
              "schema": "scene/3",
              "schemaVersion": 3,
              "id": "math-color-b",
              "title": "math",
              "nodes": [
                { "instanceId": "cam", "kind": "source", "effectId": "src.camera.1", "enabled": true },
                {
                  "instanceId": "step",
                  "kind": "effect",
                  "effectId": "fx.math_step",
                  "enabled": true,
                  "params": { "valueB": [0.64, 0.64, 0.64, 1] }
                },
                { "instanceId": "out", "kind": "output", "effectId": "core.output", "enabled": true }
              ],
              "edges": [
                { "from": "cam", "to": "step", "toPort": 0 },
                { "from": "step", "to": "out", "toPort": 0 }
              ]
            }
            """;

        SceneNode node = ScenePresetSerializer.Deserialize(json).Graph.Nodes.Single(candidate => candidate.InstanceId == "step");

        Assert.Equal("fx.math_step", node.EffectId);
        Assert.Equal(ParamValue.Of(0.64f), node.Params["valueB"]);
    }

    [Fact]
    public void Deserialize_LegacySmoothstep_RemapsEdgePortAndParams()
    {
        const string json = """
            {
              "schema": "scene/3",
              "schemaVersion": 3,
              "id": "legacy-smoothstep",
              "title": "smoothstep",
              "nodes": [
                { "instanceId": "cam1", "kind": "source", "effectId": "src.camera.1", "enabled": true },
                { "instanceId": "cam2", "kind": "source", "effectId": "src.camera.2", "enabled": true },
                {
                  "instanceId": "ss",
                  "kind": "effect",
                  "effectId": "fx.math_smoothstep",
                  "enabled": true,
                  "params": { "edge0": 0.8, "valueB": [0.5, 0.5, 0.5, 1] }
                },
                { "instanceId": "out", "kind": "output", "effectId": "core.output", "enabled": true }
              ],
              "edges": [
                { "from": "cam1", "to": "ss", "toPort": 0 },
                { "from": "cam2", "to": "ss", "toPort": 1 },
                { "from": "ss", "to": "out", "toPort": 0 }
              ]
            }
            """;

        ScenePreset preset = ScenePresetSerializer.Deserialize(json);
        SceneNode node = preset.Graph.Nodes.Single(candidate => candidate.InstanceId == "ss");

        // Legacy edge0 (lower) -> edge1 scalar fallback; legacy color valueB (upper) -> edge2 scalar fallback.
        Assert.Equal(ParamValue.Of(0.8f), node.Params["edge1"]);
        Assert.Equal(ParamValue.Of(0.5f), node.Params["edge2"]);
        Assert.False(node.Params.ContainsKey("edge0"));
        Assert.False(node.Params.ContainsKey("valueB"));
        // The old B texture edge becomes the Edge2 port (port 2), not dropped.
        Assert.Contains(preset.Graph.Edges, edge => edge.FromInstanceId == "cam2" && edge.ToInstanceId == "ss" && edge.ToPort == 2);
        Assert.Contains(preset.Graph.Edges, edge => edge.FromInstanceId == "cam1" && edge.ToInstanceId == "ss" && edge.ToPort == 0);
    }

    [Fact]
    public void Deserialize_RejectsUnsupportedSchemaVersion()
    {
        string json = SampleJson.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 3", StringComparison.Ordinal);
        Assert.NotEqual(SampleJson, json);

        ScenePresetException error = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));

        Assert.Contains("schemaVersion 3", error.Message);
        Assert.Contains("schemaVersion 2", error.Message);
        Assert.Contains(ScenePreset.LegacySchemaId, error.Message);
    }

    [Fact]
    public void Deserialize_RejectsUnknownSchema()
    {
        string json = SampleJson.Replace("\"schema\": \"scene/2\"", "\"schema\": \"scene/9\"", StringComparison.Ordinal);
        Assert.NotEqual(SampleJson, json);

        ScenePresetException error = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));

        Assert.Contains("scene/9", error.Message);
        Assert.Contains(ScenePreset.SchemaId, error.Message);
    }

    [Fact]
    public void Deserialize_RejectsUnknownNodeKind()
    {
        const string json = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "bad-kind",
              "title": "bad-kind",
              "nodes": [
                { "instanceId": "n_warp", "kind": "warp_drive", "effectId": "fx.rgb_shift", "enabled": true }
              ],
              "edges": []
            }
            """;

        ScenePresetException error = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));

        Assert.Contains("warp_drive", error.Message);
        Assert.Contains("n_warp", error.Message);
    }

    [Fact]
    public void Deserialize_RejectsDuplicateInstanceIds()
    {
        const string json = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "dup-ids",
              "title": "dup-ids",
              "nodes": [
                { "instanceId": "dup", "kind": "source", "effectId": "src.camera.1", "enabled": true },
                { "instanceId": "dup", "kind": "effect", "effectId": "fx.rgb_shift", "enabled": true }
              ],
              "edges": []
            }
            """;

        ScenePresetException error = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));

        Assert.Contains("duplicate", error.Message);
        Assert.Contains("dup", error.Message);
        Assert.IsType<SceneValidationException>(error.InnerException);
    }

    [Fact]
    public void Deserialize_RejectsEdgeToMissingNode()
    {
        const string json = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "ghost-edge",
              "title": "ghost-edge",
              "nodes": [
                { "instanceId": "n_cam", "kind": "source", "effectId": "src.camera.1", "enabled": true }
              ],
              "edges": [
                { "from": "n_cam", "to": "ghost", "toPort": 0 }
              ]
            }
            """;

        ScenePresetException error = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));

        Assert.Contains("ghost", error.Message);
        Assert.IsType<SceneValidationException>(error.InnerException);
    }

    [Fact]
    public void Deserialize_RejectsMalformedJson()
    {
        Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize("{"));
        Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(""));
    }

    [Fact]
    public void RoundTrip_PinnedCanvasPositionsArePreservedAndOmittedWhenAbsent()
    {
        ScenePreset preset = new()
        {
            Id = "positioned",
            Title = "Positioned",
            Graph = SceneGraph.Create(
                [
                    new SceneNode("n_src", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams,
                        new CanvasPosition(40f, 12f)),
                    new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                ],
                [new SceneEdge("n_src", "n_out", 0)]),
        };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset restored = ScenePresetSerializer.Deserialize(json);

        Assert.Contains("\"pos\"", json, StringComparison.Ordinal);
        Assert.Equal(new CanvasPosition(40f, 12f), restored.Graph.Nodes[0].Position);
        // The unpositioned node must stay layout-driven: a null position, no "pos" key of its own.
        Assert.Null(restored.Graph.Nodes[1].Position);
        Assert.DoesNotContain("[ 40, 12 ]", json.Replace(" ", string.Empty), StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_MalformedPosition_IsRejected()
    {
        const string json = """
            { "schema": "scene/2", "schemaVersion": 2, "id": "bad", "title": "Bad",
              "nodes": [ { "instanceId": "n", "kind": "source", "effectId": "src.camera.1",
                           "enabled": true, "pos": [1, 2, 3] } ],
              "edges": [] }
            """;

        ScenePresetException error = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(json));
        Assert.Contains("pos", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RoundTrip_EmptyGraph()
    {
        ScenePreset loaded = ScenePresetSerializer.Deserialize(
            ScenePresetSerializer.Serialize(new ScenePreset { Id = "empty", Title = "empty", Graph = SceneGraph.Empty }));

        Assert.Empty(loaded.Graph.Nodes);
        Assert.Empty(loaded.Graph.Edges);
    }

    [Fact]
    public void SaveThenLoad_FromTempFile_IsGraphEqual()
    {
        ScenePreset preset = Sample();
        string path = Path.Combine(Path.GetTempPath(), $"openvj-preset-{Guid.NewGuid():N}.json");
        try
        {
            ScenePresetSerializer.Save(preset, path);

            Assert.Equal(ScenePresetSerializer.Serialize(preset), File.ReadAllText(path));
            ScenePreset loaded = ScenePresetSerializer.Load(path);
            Assert.Equal(preset.Title, loaded.Title);
            AssertGraphEqual(preset.Graph, loaded.Graph);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RoundTrip_PreservesBanksTransportAndLegacyV2ModulationMigratesToV3()
    {
        ModSource[] sources =
        [
            new("sin_1", ModSourceKind.Lfo, "Sine", LfoShape.Saw, RateHz: 1.5, TempoSynced: true),
            new("rnd_1", ModSourceKind.Random, "Random", Random: RandomMode.Smooth, RateHz: 0.8, Seed: 42),
            new("aud_1", ModSourceKind.Audio, "Bass", Band: 1, Threshold: 0.2f, AttackMs: 12f, ReleaseMs: 220f, TriggerOnly: true),
            new("mid_1", ModSourceKind.Midi, "CC74", MidiChannel: 2, MidiController: 74, Midi: MidiMode.NoteVelocity),
        ];
        ModRoute[] routes =
        [
            new("sin_1", "n_glitch/amount", Component: 0, Depth: 0.7f, RangeMin: 0.1f, RangeMax: 0.9f, Curve: ModCurve.SCurve, Bipolar: false),
            new("aud_1", "n_merge/tint", Component: 2, Depth: 0.4f, RangeMin: 0f, RangeMax: 1f, Curve: ModCurve.Exponential, Bipolar: true),
        ];

        // Simulate a legacy scene/2 document on disk and verify automatic migration to scene/3 modular nodes.
        SceneGraph migrated = ScenePresetMigration.MigrateV2ToV3(Sample().Graph, sources, routes);
        ScenePreset preset = new()
        {
            Id = "show-1",
            Title = "Live Show",
            Graph = migrated,
            Transport = new PresetTransport(Bpm: 128.5, BeatsPerBar: 4),
            MappingProfile = "APC40_Default",
            Banks =
            [
                new PresetBank("bank_01", "Основной", migrated),
                new PresetBank("bank_02", "Пустой", SceneGraph.Empty),
            ],
        };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset loaded = ScenePresetSerializer.Deserialize(json);

        Assert.Equal(3, loaded.SchemaVersion);
        Assert.Equal("APC40_Default", loaded.MappingProfile);
        Assert.Equal(new PresetTransport(128.5, 4), loaded.Transport);
        Assert.Equal(2, loaded.Banks.Count);
        Assert.Equal("bank_01", loaded.Banks[0].Id);
        Assert.Equal("Основной", loaded.Banks[0].Title);
        AssertGraphEqual(migrated, loaded.Graph);
        AssertGraphEqual(migrated, loaded.Banks[0].Graph);
        Assert.Equal(2, loaded.Graph.ControlEdges.Count);
        Assert.Equal("ctrl_sin_1", loaded.Graph.ControlEdges[0].FromInstanceId);
        Assert.Equal("amount", loaded.Graph.ControlEdges[0].ToTargetId);
        Assert.Equal("trigger", loaded.Graph.ControlEdges[1].FromPortId);
        Assert.Empty(loaded.Banks[1].Graph.Nodes);

        // Also verify direct scene/2 JSON migration through Deserialize.
        const string legacyV2 = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "legacy",
              "title": "Legacy",
              "nodes": [
                { "instanceId": "n_cam", "kind": "source", "effectId": "src.camera.1", "enabled": true },
                { "instanceId": "n_fx", "kind": "effect", "effectId": "fx.rgb_shift", "enabled": true },
                { "instanceId": "n_out", "kind": "output", "effectId": "core.output", "enabled": true }
              ],
              "edges": [
                { "from": "n_cam", "to": "n_fx", "toPort": 0 },
                { "from": "n_fx", "to": "n_out", "toPort": 0 }
              ],
              "sources": [
                { "id": "s1", "kind": "Lfo", "title": "Sin", "shape": "Sine", "rateHz": 2, "tempoSynced": true }
              ],
              "routes": [
                { "sourceId": "s1", "target": "n_fx/amount", "component": 0, "depth": 0.6, "bipolar": false }
              ]
            }
            """;
        ScenePreset migratedFromDisk = ScenePresetSerializer.Deserialize(legacyV2);
        Assert.Equal(3, migratedFromDisk.SchemaVersion);
        Assert.Empty(migratedFromDisk.Sources);
        Assert.Empty(migratedFromDisk.Routes);
        SceneNode sineNode = Assert.Single(migratedFromDisk.Graph.Nodes, n => n.Kind == NodeKind.ControlSource);
        Assert.Equal(ControlNodeCatalog.SineId, sineNode.EffectId);
        ControlEdge migratedEdge = Assert.Single(migratedFromDisk.Graph.ControlEdges);
        Assert.Equal(sineNode.InstanceId, migratedEdge.FromInstanceId);
        Assert.Equal("n_fx", migratedEdge.ToInstanceId);
        Assert.Equal("amount", migratedEdge.ToTargetId);
        Assert.Equal(0.6f, migratedEdge.Amount);
    }

    [Fact]
    public void Deserialize_BanksOnlyWithoutTopLevelNodes_UsesBankZeroAsPrimaryGraph()
    {
        const string json = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "banks-only",
              "title": "Banks Only",
              "banks": [
                {
                  "id": "b1",
                  "title": "First",
                  "nodes": [
                    { "instanceId": "n_cam", "kind": "source", "effectId": "src.camera.1", "enabled": true },
                    { "instanceId": "n_out", "kind": "output", "effectId": "core.output", "enabled": true }
                  ],
                  "edges": [
                    { "from": "n_cam", "to": "n_out", "toPort": 0 }
                  ]
                }
              ]
            }
            """;

        ScenePreset loaded = ScenePresetSerializer.Deserialize(json);

        Assert.Single(loaded.Banks);
        Assert.Equal(2, loaded.Graph.Nodes.Count);
        Assert.Single(loaded.Graph.Edges);
    }

    [Fact]
    public void Deserialize_RejectsInvalidRouteComponentAndUnknownSourceKind()
    {
        const string badComponent = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "bad",
              "title": "bad",
              "nodes": [],
              "edges": [],
              "routes": [
                { "sourceId": "s1", "target": "n/p", "component": 4 }
              ]
            }
            """;

        ScenePresetException componentError = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(badComponent));
        Assert.Contains("component", componentError.Message);

        const string badKind = """
            {
              "schema": "scene/2",
              "schemaVersion": 2,
              "id": "bad2",
              "title": "bad2",
              "nodes": [],
              "edges": [],
              "sources": [
                { "id": "s1", "kind": "Osc" }
              ]
            }
            """;

        ScenePresetException kindError = Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(badKind));
        Assert.Contains("Osc", kindError.Message);
    }

    [Fact]
    public void RoundTrip_PreservesDedicatedMathNodeWithItsParamsAndCables()
    {
        ScenePreset preset = new()
        {
            Id = "math-div",
            Title = "Math Div",
            Graph = SceneGraph.Create(
                [
                    new SceneNode("n_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true,
                        Params(("rateHz", ParamValue.Of(1f)))),
                    new SceneNode("n_div", NodeKind.ControlProcessor, ControlNodeCatalog.MathDivId, true,
                        Params(("constB", ParamValue.Of(2f)))),
                    new SceneNode("n_fx", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams),
                    new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                ],
                [new SceneEdge("n_fx", "n_out", 0)],
                [
                    new ControlEdge("n_sin", "value", "n_div", "a", Amount: 1f, Bipolar: false),
                    new ControlEdge("n_div", "out", "n_fx", "amount", Amount: 1f, Bipolar: false),
                ]),
        };

        ScenePreset loaded = ScenePresetSerializer.Deserialize(ScenePresetSerializer.Serialize(preset));

        AssertGraphEqual(preset.Graph, loaded.Graph);
        SceneNode div = loaded.Graph.Nodes.Single(node => node.InstanceId == "n_div");
        Assert.Equal(ControlNodeCatalog.MathDivId, div.EffectId);
        Assert.Equal(2f, div.Params["constB"].X);
    }

    [Fact]
    public void PartialControlEdges_UseTargetSpecificDefaults()
    {
        ScenePreset preset = ScenePresetSerializer.Deserialize(EdgeDefaultsJson(string.Empty, string.Empty));

        ControlEdge port = preset.Graph.ControlEdges[0];
        ControlEdge param = preset.Graph.ControlEdges[1];
        Assert.Equal(1f, port.Amount);
        Assert.False(port.Bipolar);
        Assert.Equal(0.5f, param.Amount);
        Assert.True(param.Bipolar);
    }

    [Fact]
    public void PartialControlEdges_KeepExplicitFieldsOverTargetDefaults()
    {
        ScenePreset preset = ScenePresetSerializer.Deserialize(
            EdgeDefaultsJson(",\"amount\": 0.25", ",\"bipolar\": false"));

        ControlEdge port = preset.Graph.ControlEdges[0];
        ControlEdge param = preset.Graph.ControlEdges[1];
        Assert.Equal(0.25f, port.Amount);
        Assert.False(port.Bipolar);
        Assert.Equal(0.5f, param.Amount);
        Assert.False(param.Bipolar);
    }

    [Fact]
    public void RoundTrip_Scene3_PreservesTrack2EffectsAndGenerators()
    {
        ScenePreset preset = new()
        {
            Id = "track2-roundtrip",
            Title = "Track 2 Suite",
            Graph = SceneGraph.Create(
                [
                    new SceneNode("n_src", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                    new SceneNode("n_solid", NodeKind.Effect, "gen.solid", true,
                        Params(("color", new ParamValue(0.25f, 0.5f, 0.75f, 0.5f)))),
                    new SceneNode("n_checker", NodeKind.Effect, "gen.checker", true,
                        Params(("cells", ParamValue.Of(10f)), ("colorA", new ParamValue(1f, 0.9f, 0.8f, 1f)))),
                    new SceneNode("n_grid", NodeKind.Effect, "gen.grid", true,
                        Params(("cells", ParamValue.Of(16f)), ("softness", ParamValue.Of(0f)),
                            ("lineColor", new ParamValue(0f, 1f, 0.5f, 1f)))),
                    new SceneNode("n_disp", NodeKind.Effect, "fx.noise_displace", true,
                        Params(("amount", ParamValue.Of(0.08f)), ("octaves", ParamValue.Of(4f)))),
                    new SceneNode("n_edge", NodeKind.Effect, "fx.edge_detect", true,
                        Params(("strength", ParamValue.Of(2.2f)), ("edgeColor", new ParamValue(1f, 0.2f, 0.4f, 0.75f)),
                            ("overlay", ParamValue.Of(0.5f)))),
                    new SceneNode("n_inv", NodeKind.Effect, "fx.invert_threshold", true,
                        Params(("invert", ParamValue.Of(1f)), ("thresholdMix", ParamValue.Of(0.6f)))),
                    new SceneNode("n_key", NodeKind.Effect, "fx.chroma_key", true,
                        Params(("keyHue", ParamValue.Of(0.333f)), ("spill", ParamValue.Of(0.8f)),
                            ("invert", ParamValue.Of(1f)))),
                    new SceneNode("n_crt", NodeKind.Effect, "fx.crt", true,
                        Params(("curvature", ParamValue.Of(0.4f)), ("scanlines", ParamValue.Of(0.7f)))),
                    new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                ],
                [
                    new SceneEdge("n_src", "n_solid", 0),
                    new SceneEdge("n_solid", "n_checker", 0),
                    new SceneEdge("n_checker", "n_grid", 0),
                    new SceneEdge("n_grid", "n_disp", 0),
                    new SceneEdge("n_disp", "n_edge", 0),
                    new SceneEdge("n_edge", "n_inv", 0),
                    new SceneEdge("n_inv", "n_key", 0),
                    new SceneEdge("n_key", "n_crt", 0),
                    new SceneEdge("n_crt", "n_out", 0),
                ]),
        };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset loaded = ScenePresetSerializer.Deserialize(json);

        AssertGraphEqual(preset.Graph, loaded.Graph);
    }

    [Fact]
    public void RoundTrip_Scene3_PreservesNodeAssetsAndOmitsWhenEmpty()
    {
        Dictionary<string, string> imgAssets = new(StringComparer.Ordinal) { ["path"] = @"C:\media\plate.png" };
        Dictionary<string, string> vidAssets = new(StringComparer.Ordinal) { ["path"] = @"D:\loops\vj.mp4" };

        ScenePreset preset = new()
        {
            Id = "assets-roundtrip",
            Title = "Assets",
            Graph = SceneGraph.Create(
                [
                    new SceneNode("n_img", NodeKind.Effect, "gen.image", true,
                        Params(("fit", ParamValue.Of(1f))), Assets: imgAssets),
                    new SceneNode("n_vid", NodeKind.Effect, "gen.video_loop", true,
                        Params(("speed", ParamValue.Of(1.5f))), Assets: vidAssets),
                    new SceneNode("n_plain", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams),
                    new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                ],
                [
                    new SceneEdge("n_img", "n_plain", 0),
                    new SceneEdge("n_vid", "n_out", 0),
                ]),
        };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset loaded = ScenePresetSerializer.Deserialize(json);

        Assert.Equal(@"C:\media\plate.png", loaded.Graph.Nodes[0].AssetOf("path"));
        Assert.Equal(@"D:\loops\vj.mp4", loaded.Graph.Nodes[1].AssetOf("path"));
        Assert.Empty(loaded.Graph.Nodes[2].Assets ?? SceneNode.EmptyAssets);

        JsonElement plainJson = NodeElement(json, "n_plain");
        Assert.False(plainJson.TryGetProperty("assets", out _));
    }

    private static string EdgeDefaultsJson(string portFields, string paramFields) => $$"""
        {
          "schema": "scene/3",
          "schemaVersion": 3,
          "id": "edge-defaults",
          "title": "Edge Defaults",
          "nodes": [
            { "instanceId": "c_sin", "kind": "controlSource", "effectId": "ctrl.sine", "enabled": true },
            { "instanceId": "c_math", "kind": "controlProcessor", "effectId": "ctrl.math", "enabled": true },
            { "instanceId": "n_fx", "kind": "effect", "effectId": "fx.rgb_shift", "enabled": true }
          ],
          "edges": [],
          "controlEdges": [
            { "from": "c_sin", "fromPort": "value", "to": "c_math", "toTarget": "a"{{portFields}} },
            { "from": "c_math", "fromPort": "out", "to": "n_fx", "toTarget": "amount"{{paramFields}} }
          ]
        }
        """;

    private static ScenePreset Sample() => new()
    {
        Id = "vhs-singer",
        Title = "VHS сингер",
        Graph = SceneGraph.Create(
            [
                new SceneNode("n_cam1", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                new SceneNode("n_glitch", NodeKind.Effect, "fx.rgb_shift", true,
                    Params(("amount", ParamValue.Of(0.02f)), ("splitMode", ParamValue.Of(1f)))),
                new SceneNode("n_merge", NodeKind.Merge, "core.merge", false,
                    Params(
                        ("blendMode", ParamValue.Of(0f)),
                        ("opacity", ParamValue.Of(1f)),
                        ("offset", new ParamValue(0.5f, 0.25f)),
                        ("tint", new ParamValue(1f, 0.5f, 0.25f, 0.75f)))),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [
                new SceneEdge("n_cam1", "n_glitch", 0),
                new SceneEdge("n_glitch", "n_merge", 0),
                new SceneEdge("n_merge", "n_out", 0),
            ]),
    };

    private static ScenePreset PresetWithParams(params (string Id, ParamValue Value)[] entries) => new()
    {
        Id = "order",
        Title = "order",
        Graph = SceneGraph.Create(
            [new SceneNode("n_fx", NodeKind.Effect, "fx.rgb_shift", true, Params(entries))],
            Array.Empty<SceneEdge>()),
    };

    private static IReadOnlyDictionary<string, ParamValue> Params(params (string Id, ParamValue Value)[] entries)
    {
        Dictionary<string, ParamValue> map = new(StringComparer.Ordinal);
        foreach ((string id, ParamValue value) in entries)
            map.Add(id, value);
        return map;
    }

    /// <summary>Field-by-field graph comparison: record equality on the params map is reference-based.</summary>
    private static void AssertGraphEqual(SceneGraph expected, SceneGraph actual)
    {
        Assert.Equal(expected.Nodes.Count, actual.Nodes.Count);
        for (int i = 0; i < expected.Nodes.Count; i++)
        {
            SceneNode expectedNode = expected.Nodes[i];
            SceneNode actualNode = actual.Nodes[i];

            Assert.Equal(expectedNode.InstanceId, actualNode.InstanceId);
            Assert.Equal(expectedNode.Kind, actualNode.Kind);
            Assert.Equal(expectedNode.EffectId, actualNode.EffectId);
            Assert.True(expectedNode.Enabled == actualNode.Enabled, $"node '{expectedNode.InstanceId}' changed 'enabled'");
            Assert.Equal(expectedNode.Params.Count, actualNode.Params.Count);
            foreach ((string id, ParamValue value) in expectedNode.Params)
            {
                Assert.True(actualNode.Params.TryGetValue(id, out ParamValue actualValue), $"param '{id}' is missing");
                Assert.Equal(value, actualValue);
            }
        }

        Assert.Equal(expected.Edges.Count, actual.Edges.Count);
        for (int i = 0; i < expected.Edges.Count; i++)
            Assert.Equal(expected.Edges[i], actual.Edges[i]);

        Assert.Equal(expected.ControlEdges.Count, actual.ControlEdges.Count);
        for (int i = 0; i < expected.ControlEdges.Count; i++)
            Assert.Equal(expected.ControlEdges[i], actual.ControlEdges[i]);
    }

    private static JsonElement NodeElement(string json, string instanceId)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return NodeElement(document.RootElement, instanceId);
    }

    private static JsonElement NodeElement(JsonElement root, string instanceId)
    {
        foreach (JsonElement node in root.GetProperty("nodes").EnumerateArray())
        {
            if (string.Equals(node.GetProperty("instanceId").GetString(), instanceId, StringComparison.Ordinal))
                return node.Clone();
        }

        throw new InvalidOperationException($"node '{instanceId}' is missing from the document");
    }

    private static string JoinNames(JsonElement element)
    {
        List<string> names = new();
        foreach (JsonProperty property in element.EnumerateObject())
            names.Add(property.Name);
        return string.Join(",", names);
    }

    [Fact]
    public void RoundTrip_RerouteExposedParamsAndControlEdgeInvert()
    {
        ScenePreset preset = new()
        {
            Id = "v02-track1",
            Title = "v02-track1",
            Graph = SceneGraph.Create(
                [
                    new SceneNode("s", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                    new SceneNode("r", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams,
                        new CanvasPosition(100f, 50f)),
                    new SceneNode("e", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams,
                        ExposedParams: ["amount", "angle"]),
                    new SceneNode("c", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
                    new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                ],
                [
                    new SceneEdge("s", "r", 0),
                    new SceneEdge("r", "e", 0),
                    new SceneEdge("e", "out", 0),
                ],
                [
                    ControlEdge.ForParam("c", "value", "e", "amount") with { Invert = true },
                ]),
        };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset restored = ScenePresetSerializer.Deserialize(json);

        Assert.Contains("\"kind\": \"reroute\"", json, StringComparison.Ordinal);
        Assert.Contains("\"exposedParams\"", json, StringComparison.Ordinal);
        Assert.Contains("\"invert\": true", json, StringComparison.Ordinal);
        Assert.Equal(NodeKind.Reroute, restored.Graph.Nodes[1].Kind);
        Assert.Equal(["amount", "angle"], restored.Graph.Nodes[2].ExposedParams);
        Assert.Empty(restored.Graph.Nodes[0].ExposedParams!);
        Assert.True(restored.Graph.ControlEdges[0].Invert);
    }

    [Fact]
    public void RoundTrip_NodeGradientsSerializeAndValidateBounds()
    {
        GradientValue custom = GradientValue.Create([
            new(0.0f, 0.1f, 0.2f, 0.3f, 1.0f),
            new(0.5f, 0.8f, 0.4f, 0.1f, 1.0f),
            new(1.0f, 1.0f, 1.0f, 0.9f, 1.0f),
        ], stepInterpolation: true);

        ScenePreset preset = new()
        {
            Id = "v02-track3",
            Title = "v02-track3",
            Graph = SceneGraph.Create(
                [
                    new SceneNode("s", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                    new SceneNode("gm", NodeKind.Effect, "fx.gradient_map", true, SceneNode.EmptyParams,
                        Gradients: new Dictionary<string, GradientValue> { ["gradient"] = custom }),
                    new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                ],
                [
                    new SceneEdge("s", "gm", 0),
                    new SceneEdge("gm", "out", 0),
                ]),
        };

        string json = ScenePresetSerializer.Serialize(preset);
        ScenePreset restored = ScenePresetSerializer.Deserialize(json);

        Assert.Contains("\"gradients\"", json, StringComparison.Ordinal);
        GradientValue? restoredGrad = restored.Graph.Nodes[1].Gradients?["gradient"];
        Assert.NotNull(restoredGrad);
        Assert.Equal(custom, restoredGrad);
        Assert.True(restoredGrad!.StepInterpolation);

        // Fewer than 2 stops violates gradient contract bounds.
        string oneStopOnly = """
            {
              "schema": "scene/3",
              "schemaVersion": 3,
              "nodes": [
                {
                  "instanceId": "gm",
                  "kind": "effect",
                  "effectId": "fx.gradient_map",
                  "enabled": true,
                  "gradients": {
                    "gradient": {
                      "step": false,
                      "stops": [
                        { "pos": 0.0, "color": [1, 0, 0, 1] }
                      ]
                    }
                  }
                }
              ],
              "edges": []
            }
            """;
        Assert.Throws<ScenePresetException>(() => ScenePresetSerializer.Deserialize(oneStopOnly));
    }
}
