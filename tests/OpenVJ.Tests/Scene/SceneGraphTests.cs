using OpenVJ.Core.Scene;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Graph validation (plan task 1 / spec §7.1): a scene the UI can build by hand must either compile into a
/// plan or be rejected with a message the UI can show — never hang, never overflow the stack on a cycle.
/// </summary>
public sealed class SceneGraphTests
{
    [Fact]
    public void Empty_HasNoNodesAndEdges()
    {
        Assert.Empty(SceneGraph.Empty.Nodes);
        Assert.Empty(SceneGraph.Empty.Edges);
    }

    [Fact]
    public void Cycle_IsRejectedWithThePath()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("a", "src.camera.1"),
                    SceneFixtures.Effect("b", "fx.glitch"),
                    SceneFixtures.Effect("c", "fx.glitch"),
                ],
                [
                    SceneFixtures.Edge("a", "b"),
                    SceneFixtures.Edge("b", "c"),
                    SceneFixtures.Edge("c", "a"),
                ]);
        });

        Assert.Equal(new[] { "a", "b", "c" }, error.CyclePath);
        Assert.Contains("a", error.Message);
        Assert.Contains("b", error.Message);
        Assert.Contains("c", error.Message);
    }

    [Fact]
    public void SelfLoop_IsRejectedAsACycle()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [SceneFixtures.Effect("a", "fx.glitch")],
                [SceneFixtures.Edge("a", "a")]);
        });

        Assert.Equal(new[] { "a" }, error.CyclePath);
    }

    [Fact]
    public void DuplicateInstanceId_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("dup", "src.camera.1"),
                    SceneFixtures.Effect("dup", "fx.glitch"),
                ],
                Array.Empty<SceneEdge>());
        });

        Assert.Contains("dup", error.Message);
        Assert.Empty(error.CyclePath);
    }

    [Fact]
    public void EdgeToUnknownNode_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [SceneFixtures.Source("a", "src.camera.1")],
                [SceneFixtures.Edge("a", "ghost")]);
        });

        Assert.Contains("ghost", error.Message);
        Assert.Empty(error.CyclePath);
    }

    [Fact]
    public void MergePortThree_IsLegal()
    {
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Merge("m"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "m", 3), SceneFixtures.Edge("m", "out")]);

        Assert.Equal(2, graph.Edges.Count);
    }

    [Fact]
    public void MergePortFour_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("s", "src.camera.1"),
                    SceneFixtures.Merge("m"),
                    SceneFixtures.Output("out"),
                ],
                [SceneFixtures.Edge("s", "m", 4), SceneFixtures.Edge("m", "out")]);
        });

        Assert.Contains("port", error.Message);
    }

    [Fact]
    public void PortOnSinglePortNodeOtherThanZero_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("s", "src.camera.1"),
                    SceneFixtures.Output("out"),
                ],
                [SceneFixtures.Edge("s", "out", 1)]);
        });

        Assert.Contains("port", error.Message);
    }

    [Fact]
    public void PortOutOfMaxRangeOnEffect_IsRejected_WhilePorts1To3AreAllowedInGraph()
    {
        SceneGraph multiPort = SceneGraph.Create(
            [
                SceneFixtures.Source("s1", "src.camera.1"),
                SceneFixtures.Source("s2", "src.camera.2"),
                SceneFixtures.Effect("e", "fx.image_math"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s1", "e", 0),
                SceneFixtures.Edge("s2", "e", 3),
                SceneFixtures.Edge("e", "out"),
            ]);
        Assert.Equal(3, multiPort.Edges.Count);

        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("s", "src.camera.1"),
                    SceneFixtures.Effect("e", "fx.image_math"),
                ],
                [SceneFixtures.Edge("s", "e", 4)]);
        });

        Assert.Contains("port", error.Message);
    }

    [Fact]
    public void PortWiredTwice_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("a", "src.camera.1"),
                    SceneFixtures.Source("b", "src.camera.bg"),
                    SceneFixtures.Merge("m"),
                ],
                [SceneFixtures.Edge("a", "m", 0), SceneFixtures.Edge("b", "m", 0)]);
        });

        Assert.Contains("already wired", error.Message);
    }

    [Fact]
    public void OutputAsProducerAndSourceAsConsumer_AreRejected()
    {
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                SceneFixtures.Output("out"),
                SceneFixtures.Effect("e", "fx.glitch"),
            ],
            [SceneFixtures.Edge("out", "e")]));

        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Source("s", "src.camera.1"),
            ],
            [SceneFixtures.Edge("e", "s")]));
    }

    [Fact]
    public void CycleWithDeadEndDescendant_ReportsActualCycleNeverSelfLoop()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                SceneFixtures.Effect("a", "fx.glitch"),
                SceneFixtures.Effect("b", "fx.glitch"),
                SceneFixtures.Effect("dead", "fx.glitch"),
                SceneFixtures.Merge("m"),
            ],
            [
                SceneFixtures.Edge("a", "m", 0),
                SceneFixtures.Edge("m", "dead"),
                SceneFixtures.Edge("m", "b"),
                SceneFixtures.Edge("b", "a"),
            ]));

        Assert.NotNull(error.CyclePath);
        Assert.DoesNotContain("dead", error.CyclePath);
        Assert.True(error.CyclePath.Count >= 2);
    }

    [Fact]
    public void MidiInCatalog_RangesMatchEvaluatorClamps()
    {
        Assert.True(ControlNodeCatalog.TryGet(ControlNodeCatalog.MidiInId, out ControlNodeDescriptor descriptor));
        Assert.Equal(15f, descriptor.Params.Single(parameter => parameter.Id == "channel").Max);
        Assert.Equal(127f, descriptor.Params.Single(parameter => parameter.Id == "controller").Max);
    }

    [Fact]
    public void ControlEdgeFactories_UseTargetSpecificDefaults()
    {
        ControlEdge port = ControlEdge.ForPort("c_in", "level", "c_math", "a");
        ControlEdge param = ControlEdge.ForParam("c_math", "out", "e", "amount", 2);

        Assert.Equal(1f, port.Amount);
        Assert.False(port.Bipolar);
        Assert.Equal(0, port.TargetComponent);
        Assert.Equal(0.5f, param.Amount);
        Assert.True(param.Bipolar);
        Assert.Equal(2, param.TargetComponent);
    }

    [Fact]
    public void ControlNodesAndEdges_ValidateDomainsPortsAndCycles()
    {
        SceneGraph valid = SceneGraph.Create(
            [
                new SceneNode("c_in", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true, SceneNode.EmptyParams),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, SceneNode.EmptyParams),
                new SceneNode("c_lfo", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_in", "spectrum", "c_react", "spectrum", Amount: 1f, Bipolar: false),
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 0.4f),
                new ControlEdge("c_lfo", "value", "e", "amount", Amount: 0.2f), // multi-route fan-in on same param is valid
            ]);
        Assert.Equal(3, valid.ControlEdges.Count);

        // Incompatible port domains: Scalar cannot feed Spectrum; Spectrum cannot feed an effect parameter.
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            valid.Nodes,
            valid.Edges,
            [new ControlEdge("c_lfo", "value", "c_react", "spectrum")]));

        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            valid.Nodes,
            valid.Edges,
            [new ControlEdge("c_in", "spectrum", "e", "amount")]));

        // Control cycle must fail with CyclePath.
        SceneValidationException cycleErr = Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                new SceneNode("m1", NodeKind.ControlProcessor, ControlNodeCatalog.MathId, true, SceneNode.EmptyParams),
                new SceneNode("m2", NodeKind.ControlProcessor, ControlNodeCatalog.MathId, true, SceneNode.EmptyParams),
            ],
            Array.Empty<SceneEdge>(),
            [
                new ControlEdge("m1", "out", "m2", "a"),
                new ControlEdge("m2", "out", "m1", "a"),
            ]));
        Assert.Equal(2, cycleErr.CyclePath.Count);

        // Video edge into/from a control node is rejected.
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                new SceneNode("c_lfo", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("c_lfo", "out")]));
    }

    [Fact]
    public void ControlEdges_FromSourceAudioOutputs_ValidatePortDomains()
    {
        SceneNode src = SceneFixtures.Source("s", "src.file:clip.mp4");
        SceneNode react = new("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, SceneNode.EmptyParams);
        SceneNode fx = SceneFixtures.Effect("e", "fx.a");
        SceneNode output = SceneFixtures.Output("out");

        SceneGraph valid = SceneGraph.Create(
            [src, react, fx, output],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("s", "spectrum", "c_react", "spectrum"),
                new ControlEdge("s", "level", "e", "amount"),
            ]);
        Assert.Equal(2, valid.ControlEdges.Count);

        // Source.spectrum cannot modulate a scalar effect parameter directly.
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [src, fx, output],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [new ControlEdge("s", "spectrum", "e", "amount")]));

        // Source cannot accept incoming control edges.
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [src, react, output],
            [SceneFixtures.Edge("s", "out")],
            [new ControlEdge("c_react", "envelope", "s", "level")]));

        // gen.video_loop can feed ctrl.audio_extract.spectrum -> ctrl.audio_react.spectrum.
        SceneNode loop = new("v_loop", NodeKind.Effect, AssetPathKey.VideoLoopEffectId, true, SceneNode.EmptyParams,
            Assets: new Dictionary<string, string> { [AssetPathKey.PathParamId] = "loop.mp4" });
        SceneNode extract = new("c_ext", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams);
        SceneGraph loopValid = SceneGraph.Create(
            [loop, extract, react, output],
            [SceneFixtures.Edge("v_loop", "out")],
            [
                ControlEdge.ForPort("v_loop", "spectrum", "c_ext", "spectrum"),
                ControlEdge.ForPort("c_ext", "spectrum", "c_react", "spectrum"),
            ]);
        Assert.Equal(2, loopValid.ControlEdges.Count);
    }

    [Fact]
    public void GraphAndNodeCollections_AreDeeplyImmutable()
    {
        Dictionary<string, OpenVJ.Plugin.Contract.ParamValue> nodeParams = new()
        {
            ["amount"] = OpenVJ.Plugin.Contract.ParamValue.Of(0.5f),
        };
        Dictionary<string, string> nodeAssets = new()
        {
            [AssetPathKey.PathParamId] = "clip.mp4",
        };
        List<SceneNode> inputNodes =
        [
            SceneFixtures.Source("s", "src.camera.1"),
            new SceneNode("e", NodeKind.Effect, "fx.glitch", true, nodeParams, Assets: nodeAssets),
            new SceneNode("c", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
            SceneFixtures.Output("out"),
        ];
        List<SceneEdge> inputEdges = [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")];
        List<ControlEdge> inputControlEdges = [ControlEdge.ForParam("c", "value", "e", "amount")];

        SceneGraph graph = SceneGraph.Create(inputNodes, inputEdges, inputControlEdges);

        // Mutating caller collections or dictionaries after Create must not leak into the validated graph.
        inputNodes.Clear();
        inputEdges.Clear();
        inputControlEdges.Clear();
        nodeParams["amount"] = OpenVJ.Plugin.Contract.ParamValue.Of(99f);
        nodeParams["extra"] = OpenVJ.Plugin.Contract.ParamValue.Of(1f);
        nodeAssets[AssetPathKey.PathParamId] = "hijacked.mp4";

        Assert.Equal(4, graph.Nodes.Count);
        Assert.Equal(2, graph.Edges.Count);
        Assert.Single(graph.ControlEdges);
        Assert.Equal(0.5f, graph.Nodes[1].Params["amount"].X);
        Assert.False(graph.Nodes[1].Params.ContainsKey("extra"));
        Assert.Equal("clip.mp4", graph.Nodes[1].AssetOf(AssetPathKey.PathParamId));

        // Backing collections must not be exposed as mutable arrays or mutable lists/dictionaries.
        Assert.False(graph.Nodes is SceneNode[]);
        Assert.False(graph.Edges is SceneEdge[]);
        Assert.False(graph.ControlEdges is ControlEdge[]);
        Assert.Throws<NotSupportedException>(() => ((IList<SceneNode>)graph.Nodes)[0] = SceneFixtures.Output("x"));
        Assert.Throws<NotSupportedException>(() => ((IList<SceneEdge>)graph.Edges)[0] = SceneFixtures.Edge("a", "b"));
        Assert.Throws<NotSupportedException>(() => ((IList<ControlEdge>)graph.ControlEdges)[0] = ControlEdge.ForParam("c", "value", "e", "amount"));
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, OpenVJ.Plugin.Contract.ParamValue>)graph.Nodes[1].Params)["amount"] = default);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)graph.Nodes[1].Assets!)[AssetPathKey.PathParamId] = "x");
    }

    [Fact]
    public void Reroute_ValidatesVideoAndControlChainsAndRejectsDomainMixing()
    {
        SceneNode cam = SceneFixtures.Source("s", "src.camera.1");
        SceneNode rVideo = new("rv", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);
        SceneNode fx = SceneFixtures.Effect("e", "fx.glitch");
        SceneNode outNode = SceneFixtures.Output("out");
        SceneNode lfo = new("c_lfo", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        SceneNode rCtrl1 = new("rc1", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);
        SceneNode rCtrl2 = new("rc2", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);
        SceneNode rStandalone = new("r_free", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);

        SceneGraph valid = SceneGraph.Create(
            [cam, rVideo, fx, outNode, lfo, rCtrl1, rCtrl2, rStandalone],
            [SceneFixtures.Edge("s", "rv"), SceneFixtures.Edge("rv", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("c_lfo", "value", "rc1", SceneGraph.RerouteInputPortId),
                ControlEdge.ForPort("rc1", SceneGraph.RerouteOutputPortId, "rc2", SceneGraph.RerouteInputPortId),
                ControlEdge.ForParam("rc2", SceneGraph.RerouteOutputPortId, "e", "amount") with { Invert = true },
            ]);

        Assert.Equal(8, valid.Nodes.Count);
        Assert.True(valid.ControlEdges[2].Invert);

        // Domain mix: sending a control edge into a video reroute must be rejected.
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [cam, rVideo, fx, outNode, lfo],
            [SceneFixtures.Edge("s", "rv"), SceneFixtures.Edge("rv", "e"), SceneFixtures.Edge("e", "out")],
            [ControlEdge.ForPort("c_lfo", "value", "rv", SceneGraph.RerouteInputPortId)]));

        // Unwired reroute cannot emit a video or control cable.
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [rVideo, outNode],
            [SceneFixtures.Edge("rv", "out")]));
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [rCtrl1, fx, outNode],
            Array.Empty<SceneEdge>(),
            [ControlEdge.ForParam("rc1", SceneGraph.RerouteOutputPortId, "e", "amount")]));

        // Transitive Spectrum -> Reroute -> scalar parameter is still rejected.
        SceneNode audioIn = new("aud", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true, SceneNode.EmptyParams);
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [audioIn, rCtrl1, fx],
            Array.Empty<SceneEdge>(),
            [
                ControlEdge.ForPort("aud", "spectrum", "rc1", SceneGraph.RerouteInputPortId),
                ControlEdge.ForParam("rc1", SceneGraph.RerouteOutputPortId, "e", "amount"),
            ]));

        // Control cycle through Reroute is rejected.
        SceneNode math = new("c_math", NodeKind.ControlProcessor, ControlNodeCatalog.MathAddId, true, SceneNode.EmptyParams);
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [math, rCtrl1],
            Array.Empty<SceneEdge>(),
            [
                ControlEdge.ForPort("c_math", "out", "rc1", SceneGraph.RerouteInputPortId),
                ControlEdge.ForPort("rc1", SceneGraph.RerouteOutputPortId, "c_math", "a"),
            ]));
    }

    [Fact]
    public void ExposedParams_AreFrozenAndDeduplicated()
    {
        List<string> mutable = ["offset", "strength", "offset", " "];
        SceneNode node = new("e", NodeKind.Effect, "fx.glitch", true, SceneNode.EmptyParams, ExposedParams: mutable);
        SceneGraph graph = SceneGraph.Create([node], Array.Empty<SceneEdge>());
        mutable.Add("extra");

        Assert.Equal(["offset", "strength"], graph.Nodes[0].ExposedParams);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)graph.Nodes[0].ExposedParams!)[0] = "x");
    }
}
