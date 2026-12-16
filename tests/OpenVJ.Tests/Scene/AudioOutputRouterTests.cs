using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

public sealed class AudioOutputRouterTests
{
    [Fact]
    public void Resolve_MultiOutputAndCrossfader_DeduplicatesByMaxWeightWithoutAdding()
    {
        var router = new AudioOutputRouter();
        var routes = new List<AudioOutputRoute>();
        string clipA = @"C:\media\clipA.mp4";
        string clipB = @"C:\media\clipB.mp4";

        // Deck A has TWO output nodes (Main + Monitor 2) both fed by the same clipA, PLUS explicit wire from clipA.
        var deckA = SceneGraph.Create(
            [
                new SceneNode("srcA", NodeKind.Source, "src.file:" + clipA, true, SceneNode.EmptyParams),
                new SceneNode("out1", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
                new SceneNode("out2", NodeKind.Output, OutputNodeCatalog.EffectId, true,
                    new Dictionary<string, ParamValue>(StringComparer.Ordinal)
                    {
                        [OutputNodeCatalog.MonitorParamId] = ParamValue.Of(1f),
                        [OutputNodeCatalog.AudioParamId] = ParamValue.Of(1f),
                    }),
            ],
            [
                new SceneEdge("srcA", "out1", 0),
                new SceneEdge("srcA", "out2", 0),
            ],
            [
                ControlEdge.ForPort("srcA", "spectrum", "out1", "spectrum"),
            ]);

        var deckB = SceneGraph.Create(
            [
                new SceneNode("srcB", NodeKind.Source, "src.file:" + clipB, true, SceneNode.EmptyParams),
                new SceneNode("outB", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("srcB", "outB", 0)],
            []);

        router.Resolve((deckA, deckB), crossfader: 0.25f, routes);

        Assert.Equal(2, routes.Count);
        AudioOutputRoute routeA = Assert.Single(routes, r => r.StreamKey == AudioStreamKey.ForVideoFile(clipA));
        AudioOutputRoute routeB = Assert.Single(routes, r => r.StreamKey == AudioStreamKey.ForVideoFile(clipB));

        // Dedup across out1 + out2 + explicit cable must stay 0.75 (never 1.50).
        Assert.Equal(0.75f, routeA.OutputGain, 4);
        Assert.Equal(0.75f, routeA.ViewportGain, 4);
        Assert.Equal(0.25f, routeB.OutputGain, 4);
        Assert.Equal(0.25f, routeB.ViewportGain, 4);
    }

    [Fact]
    public void Resolve_ViewportMuteSilencesSpeakersWhileKeepingOutputGain_UnlessOutputAudioDisabled()
    {
        var router = new AudioOutputRouter();
        var routes = new List<AudioOutputRoute>();
        string mutedClip = @"C:\media\muted_local.mp4";
        string silencedOutClip = @"C:\media\off_output.mp4";

        var deckA = SceneGraph.Create(
            [
                new SceneNode("src1", NodeKind.Source, "src.file:" + mutedClip, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AudioStreamKey.ViewportMuteAssetKey] = "1" }),
                new SceneNode("src2", NodeKind.Source, "src.file:" + silencedOutClip, true, SceneNode.EmptyParams),
                new SceneNode("out1", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
                new SceneNode("out2", NodeKind.Output, OutputNodeCatalog.EffectId, true,
                    new Dictionary<string, ParamValue>(StringComparer.Ordinal) { [OutputNodeCatalog.AudioParamId] = ParamValue.Of(0f) }),
            ],
            [
                new SceneEdge("src1", "out1", 0),
                new SceneEdge("src2", "out2", 0),
            ],
            []);

        router.Resolve((deckA, null), crossfader: 0f, routes);

        // out2 has audio disabled, so src2 does not produce output audio at all; src1 stays alive on Output with ViewportGain=0.
        AudioOutputRoute route1 = Assert.Single(routes);
        Assert.Equal(AudioStreamKey.ForVideoFile(mutedClip), route1.StreamKey);
        Assert.Equal(1f, route1.OutputGain, 4);
        Assert.Equal(0f, route1.ViewportGain, 4);
    }

    [Fact]
    public void Resolve_LoopbackAndProcessModesKeepViewportGainZeroToAvoidEcho()
    {
        var router = new AudioOutputRouter();
        var routes = new List<AudioOutputRoute>();

        var graph = SceneGraph.Create(
            [
                new SceneNode("c_proc", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                    new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["sourceMode"] = ParamValue.Of(1f) },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AudioStreamKey.TargetAssetKey] = "chrome.exe" }),
                new SceneNode("c_mic", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                    new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["sourceMode"] = ParamValue.Of(2f) },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AudioStreamKey.TargetAssetKey] = "mic-1" }),
                new SceneNode("out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [],
            [
                ControlEdge.ForPort("c_proc", "spectrum", "out", "spectrum"),
                ControlEdge.ForPort("c_mic", "spectrum", "out", "spectrum"),
            ]);

        router.Resolve((graph, null), crossfader: 0f, routes);

        AudioOutputRoute proc = Assert.Single(routes, r => r.SourceKind == AudioRouteSourceKind.ProcessLoopback);
        AudioOutputRoute mic = Assert.Single(routes, r => r.SourceKind == AudioRouteSourceKind.CaptureDevice);

        Assert.Equal(1f, proc.OutputGain);
        Assert.Equal(0f, proc.ViewportGain); // app audio already plays to OS speakers; avoid comb-filter echo
        Assert.Equal(1f, mic.OutputGain);
        Assert.Equal(1f, mic.ViewportGain);
    }

    [Fact]
    public void Resolve_AudioFileNodeWiredToOutput_ProducesAudioFileRouteWithViewportMute()
    {
        var router = new AudioOutputRouter();
        var routes = new List<AudioOutputRoute>();
        const string path = @"C:\media\music.mp3";

        var graph = SceneGraph.Create(
            [
                new SceneNode("c_file", NodeKind.ControlSource, ControlNodeCatalog.AudioFileId, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AssetPathKey.PathParamId] = path }),
                new SceneNode("c_muted", NodeKind.ControlSource, ControlNodeCatalog.AudioFileId, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [AssetPathKey.PathParamId] = @"C:\media\muted.mp3",
                        [AudioStreamKey.ViewportMuteAssetKey] = "1",
                    }),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [],
            [
                ControlEdge.ForPort("c_file", "spectrum", "n_out", "spectrum"),
                ControlEdge.ForPort("c_muted", "spectrum", "n_out", "spectrum"),
            ]);

        router.Resolve((graph, null), crossfader: 0f, routes);

        string canonical = AssetPathKey.Canonicalize(path);
        AudioOutputRoute route = Assert.Single(routes, r => r.StreamKey == AudioStreamKey.ForAudioFile("A", "c_file", canonical));
        Assert.Equal(AudioRouteSourceKind.AudioFile, route.SourceKind);
        Assert.Equal(canonical, route.Target);
        Assert.Equal(1f, route.OutputGain, 4);
        Assert.Equal(1f, route.ViewportGain, 4);

        AudioOutputRoute muted = Assert.Single(routes, r => r.SourceKind == AudioRouteSourceKind.AudioFile && r.StreamKey.Contains("c_muted"));
        Assert.Equal(1f, muted.OutputGain, 4);
        Assert.Equal(0f, muted.ViewportGain, 4);
    }

    [Fact]
    public void Resolve_AudioInOsLoopbackWiredToOutput_RoutesSystemAudioOnlyWhenConnected()
    {
        var router = new AudioOutputRouter();
        var routes = new List<AudioOutputRoute>();

        SceneNode audioIn = new("c_in", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true, SceneNode.EmptyParams);
        SceneNode output = new("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams);

        // An unconnected Audio In (OS) node analyses sound for control cables but does not feed the recording.
        SceneGraph bare = SceneGraph.Create([audioIn, output], [], []);
        router.Resolve((bare, null), crossfader: 0f, routes);
        Assert.Empty(routes);

        SceneGraph wired = SceneGraph.Create(
            [audioIn, output], [],
            [ControlEdge.ForPort("c_in", "spectrum", "n_out", "spectrum")]);
        router.Resolve((wired, null), crossfader: 0f, routes);

        AudioOutputRoute route = Assert.Single(routes);
        Assert.Equal(AudioStreamKey.DefaultLoopback, route.StreamKey);
        Assert.Equal(AudioRouteSourceKind.SystemLoopback, route.SourceKind);
        Assert.Equal(1f, route.OutputGain, 4);
        Assert.Equal(0f, route.ViewportGain, 4); // OS loopback already reaches speakers; avoid echo
    }

    [Fact]
    public void OutputNodeCatalog_LegacyPresetWithoutAudioParam_DefaultsAudioEnabledToTrue()
    {
        SceneNode legacyOutput = new("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams);
        Assert.True(OutputNodeCatalog.IsAudioEnabled(legacyOutput));

        SceneNode disabledOutput = new("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true,
            new Dictionary<string, ParamValue>(StringComparer.Ordinal) { [OutputNodeCatalog.AudioParamId] = ParamValue.Of(0f) });
        Assert.False(OutputNodeCatalog.IsAudioEnabled(disabledOutput));
    }
}
