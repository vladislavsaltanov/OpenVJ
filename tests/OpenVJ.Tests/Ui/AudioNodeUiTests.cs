using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Effects;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

public sealed class AudioNodeUiTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new DeclarationHost());

    [Fact]
    public void QuickSearch_ExcludesLegacyAudioExtractAndFindsAudioInAndAudioReact()
    {
        var search = new NodeQuickSearchViewModel();
        search.Open(Catalog, 100, 100);

        search.Query = "извлечь";
        Assert.DoesNotContain(search.Results, r => r.Id == ControlNodeCatalog.AudioExtractId);

        search.Query = "аудио вход";
        Assert.Contains(search.Results, r => r.Id == ControlNodeCatalog.AudioInId && r.Title == "Аудио вход (ОС)");

        search.Query = "аудио реакция";
        Assert.Contains(search.Results, r => r.Id == ControlNodeCatalog.AudioReactId);
    }

    [Fact]
    public void Canvas_DraggingVideoOutputOntoAudioExtract_CreatesSpectrumControlEdgeCleanly()
    {
        string clipPath = @"C:\media\clip.mp4";
        var graph = SceneGraph.Create(
            [
                new SceneNode("n_file", NodeKind.Source, SceneRenderer.FileSourceId(clipPath), true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                new SceneNode("c_ext", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_file", "n_out", 0)],
            []);

        var canvas = new NodeCanvasViewModel(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(graph);

        NodeViewModel fileVm = canvas.Nodes.Single(n => n.InstanceId == "n_file");
        NodeViewModel extractVm = canvas.Nodes.Single(n => n.InstanceId == "c_ext");

        canvas.BeginCable(fileVm);
        canvas.DragCable(extractVm.X + 4, extractVm.Y + 4, hover: extractVm);
        Assert.False(canvas.PendingEdgeInvalid);
        Assert.Equal(0, canvas.NextFreePort(extractVm));

        bool connected = canvas.CompleteCable(extractVm, port: 0);
        Assert.True(connected);
        Assert.Single(canvas.Graph.ControlEdges);
        ControlEdge wire = canvas.Graph.ControlEdges[0];
        Assert.Equal("n_file", wire.FromInstanceId);
        Assert.Equal("spectrum", wire.FromPortId);
        Assert.Equal("c_ext", wire.ToInstanceId);
        Assert.Equal("spectrum", wire.ToTargetId);
        Assert.Single(canvas.Graph.Edges); // video graph stayed untouched
    }

    [Fact]
    public void Canvas_SpectrumWireOntoAudioExtract_AutoConnectsAndSetAudioTargetPreservesTopology()
    {
        var graph = SceneGraph.Create(
            [
                new SceneNode("n_cam", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
                new SceneNode("c_ext", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_cam", "n_out", 0)],
            []);

        var canvas = new NodeCanvasViewModel(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(graph);

        NodeViewModel camVm = canvas.Nodes.Single(n => n.InstanceId == "n_cam");
        NodeViewModel extractVm = canvas.Nodes.Single(n => n.InstanceId == "c_ext");

        canvas.BeginControlCable(camVm, "spectrum", PortKind.Spectrum);
        bool autoWired = canvas.TryCompleteControlCable(extractVm, explicitControlPin: null,
            out _, out IReadOnlyList<ControlTargetCandidate> candidates);
        Assert.True(autoWired);
        Assert.Empty(candidates);
        Assert.Single(canvas.Graph.ControlEdges);

        bool targetUpdated = canvas.SetAudioTargetAsset("c_ext", "vlc.exe");
        Assert.True(targetUpdated);
        Assert.Equal("vlc.exe", canvas.Graph.Nodes.Single(n => n.InstanceId == "c_ext").AssetOf(AudioStreamKey.TargetAssetKey));
        Assert.Single(canvas.Graph.ControlEdges); // control wires preserved
    }

    [Fact]
    public void Inspector_AudioExtractAndAudioIn_ReactToSourceModeAndSelectTargetsCleanly()
    {
        var catalog = new FakeCatalog();
        string? savedTarget = null;
        string currentStatus = "Ожидание процесса chrome.exe...";

        SceneNode extractNode = new("c_ext", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams);
        using var vm = new NodeParamsViewModel(
            new NodeViewModel(0, extractNode, "Извлечь аудио", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            dispatchToUi: action => action(),
            audioCatalog: catalog,
            queryAudioStatus: _ => currentStatus,
            setAudioTarget: target => savedTarget = target);

        // Default sourceMode=0 ("Из ноды") hides OS picker and explains unwired silence.
        Assert.True(vm.HasAudioTargetPicker);
        Assert.False(vm.ShowAudioTargetSelector);
        Assert.Contains("не подключён", vm.AudioStreamStatusText);

        // Switch sourceMode to Process (index 2 on ctrl.audio_extract).
        ParamViewModel sourceMode = vm.Params.First();
        sourceMode.SelectedIndex = 2;

        Assert.True(vm.ShowAudioTargetSelector);
        Assert.True(vm.ShowCustomProcessInput);
        Assert.Contains(vm.AudioTargetOptions, o => o.TargetId == "chrome.exe");

        vm.CustomProcessText = "spotify";
        vm.ApplyCustomProcessCommand.Execute(null);
        Assert.Equal("spotify.exe", savedTarget);
        Assert.Contains(vm.AudioTargetOptions, o => o.TargetId == "spotify.exe" && o.Label.Contains("не запущен"));

        // Switch sourceMode to Capture (index 3 on ctrl.audio_extract).
        sourceMode.SelectedIndex = 3;
        Assert.True(vm.ShowAudioTargetSelector);
        Assert.False(vm.ShowCustomProcessInput);
        Assert.Contains(vm.AudioTargetOptions, o => o.TargetId == "mic-1");
    }

    [Fact]
    public void Canvas_SpectrumWireOntoOutputAndViewportMuteAndVuTelemetry_WorkCleanly()
    {
        var graph = SceneGraph.Create(
            [
                new SceneNode("n_file", NodeKind.Source, SceneRenderer.FileSourceId(@"C:\media\clip.mp4"), true, SceneNode.EmptyParams),
                new SceneNode("c_ext", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true, SceneNode.EmptyParams),
                new SceneNode("c_sine", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [],
            []);

        var canvas = new NodeCanvasViewModel(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(graph);

        NodeViewModel extVm = canvas.Nodes.Single(n => n.InstanceId == "c_ext");
        NodeViewModel sineVm = canvas.Nodes.Single(n => n.InstanceId == "c_sine");
        NodeViewModel outVm = canvas.Nodes.Single(n => n.InstanceId == "n_out");

        // Output exposes its spectrum audio input pin and rejects scalar control modulation.
        Assert.Single(outVm.ControlInputs);
        Assert.Equal("spectrum", outVm.ControlInputs[0].PortId);

        canvas.BeginControlCable(sineVm, sineVm.ControlOutputs[0].PortId, PortKind.Scalar);
        NodeViewModel? scalarTarget = canvas.FindNearestControlDropTarget(
            outVm.X, outVm.Y + outVm.ControlInputs[0].CenterY, PortKind.Scalar, "c_sine", out _);
        Assert.Null(scalarTarget);
        Assert.False(canvas.TryCompleteControlCable(outVm, explicitControlPin: null, out _, out _));

        canvas.BeginControlCable(extVm, "spectrum", PortKind.Spectrum);
        NodeViewModel? spectrumTarget = canvas.FindNearestControlDropTarget(
            outVm.X, outVm.Y + outVm.ControlInputs[0].CenterY, PortKind.Spectrum, "c_ext", out ControlPortPin? bestPin);
        Assert.Same(outVm, spectrumTarget);
        Assert.NotNull(bestPin);
        Assert.Equal("spectrum", bestPin!.PortId);

        Assert.True(canvas.TryCompleteControlCable(outVm, explicitControlPin: null, out _, out _));
        Assert.Single(canvas.Graph.ControlEdges);
        Assert.Equal("n_out", canvas.Graph.ControlEdges[0].ToInstanceId);
        Assert.Equal("spectrum", canvas.Graph.ControlEdges[0].ToTargetId);

        // Per-node viewport mute persists into SceneNode.Assets without disturbing control wires.
        NodeViewModel fileVm = canvas.Nodes.Single(n => n.InstanceId == "n_file");
        Assert.True(fileVm.CanViewportMute);
        fileVm.ToggleViewportMuteCommand.Execute(null);
        Assert.Equal("1", canvas.Graph.Nodes.Single(n => n.InstanceId == "n_file").AssetOf(AudioStreamKey.ViewportMuteAssetKey));
        Assert.True(canvas.Nodes.Single(n => n.InstanceId == "n_file").IsViewportMuted);
        Assert.Single(canvas.Graph.ControlEdges);

        // Live Output VU readout shows dB while enabled, and "выкл" when audio param = 0.
        outVm = canvas.Nodes.Single(n => n.InstanceId == "n_out");
        Assert.True(outVm.ShowAudioBar);
        canvas.UpdateOutputAudioLevel(0.75f, -6f);
        Assert.Equal(0.75d, outVm.LiveSignal, precision: 3);
        Assert.Equal("-6 dB", outVm.CardTelemetryText);

        outVm.UpdateParams(new Dictionary<string, ParamValue> { [OutputNodeCatalog.AudioParamId] = ParamValue.Of(0f) });
        canvas.UpdateOutputAudioLevel(0.75f, -6f);
        Assert.Equal(0d, outVm.LiveSignal, precision: 3);
        Assert.Equal("выкл", outVm.CardTelemetryText);
    }

    [Fact]
    public void ControlCard_LiveSignal_UpdatesCardTelemetryTextAndRaisesPropertyChanged()
    {
        var reactNode = new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, SceneNode.EmptyParams);
        var vm = new NodeViewModel(0, reactNode, "Аудио реакция", true, _ => { }, _ => { });
        List<string?> changed = [];
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.Equal("—", vm.CardTelemetryText);

        vm.LiveSignal = 0.42;

        Assert.Equal("0.42", vm.CardTelemetryText);
        Assert.Contains(nameof(NodeViewModel.CardTelemetryText), changed);
        Assert.Contains(nameof(NodeViewModel.LiveMeterWidth), changed);
    }

    [Fact]
    public void Inspector_AudioReactAndBeatReact_ExposeSourceModeAndTargetSelectorCleanly()
    {
        var catalog = new FakeCatalog();
        string? savedTarget = null;

        SceneNode reactNode = new("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, SceneNode.EmptyParams);
        using var reactVm = new NodeParamsViewModel(
            new NodeViewModel(0, reactNode, "Аудио реакция", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            dispatchToUi: action => action(),
            audioCatalog: catalog,
            queryAudioStatus: _ => string.Empty,
            setAudioTarget: target => savedTarget = target);

        Assert.True(reactVm.HasAudioTargetPicker);
        Assert.False(reactVm.ShowAudioTargetSelector); // default FromNode waits for a cable
        Assert.Contains(reactVm.Params, p => p.Id == "sourceMode");
        Assert.Contains(reactVm.Params, p => p.Id == "gain");
        Assert.Contains("не подключён", reactVm.AudioStreamStatusText);

        ParamViewModel reactMode = reactVm.Params.Single(p => p.Id == "sourceMode");
        reactMode.SelectedIndex = 1; // Loopback
        Assert.True(reactVm.ShowAudioTargetSelector);
        Assert.Contains(reactVm.AudioTargetOptions, o => o.TargetId == "spk-1");

        reactVm.SelectedAudioTargetIndex = reactVm.AudioTargetOptions.ToList().FindIndex(o => o.TargetId == "spk-1");
        Assert.Equal("spk-1", savedTarget);

        SceneNode beatNode = new("c_beat", NodeKind.ControlProcessor, ControlNodeCatalog.BeatReactId, true, SceneNode.EmptyParams);
        using var beatVm = new NodeParamsViewModel(
            new NodeViewModel(0, beatNode, "Бит-детект", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            dispatchToUi: action => action(),
            audioCatalog: catalog,
            queryAudioStatus: _ => string.Empty,
            setAudioTarget: target => savedTarget = target);

        Assert.True(beatVm.HasAudioTargetPicker);
        Assert.False(beatVm.ShowAudioTargetSelector); // Auto hides the device picker
        Assert.Contains("Авто", beatVm.AudioStreamStatusText);
        ParamViewModel sourceMode = beatVm.Params.Single(p => p.Id == "sourceMode");
        Assert.Equal(5, sourceMode.Options.Count);
        Assert.Contains(beatVm.Params, p => p.Id == "sensitivity");

        sourceMode.SelectedIndex = 1; // Loopback
        Assert.True(beatVm.ShowAudioTargetSelector);
        Assert.Contains(beatVm.AudioTargetOptions, o => o.TargetId == "spk-1");
    }

    [Fact]
    public async Task Inspector_AudioFileNode_UsesAudioAssetPickerAndShowsPlaybackSettings()
    {
        SceneNode fileNode = new("c_file", NodeKind.ControlSource, ControlNodeCatalog.AudioFileId, true, SceneNode.EmptyParams);
        string? pickedEffectId = null;
        string? savedPath = null;
        TaskCompletionSource<bool> picked = new();

        using var vm = new NodeParamsViewModel(
            new NodeViewModel(0, fileNode, "Аудиофайл", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            dispatchToUi: action => action(),
            pickAsset: effectId =>
            {
                pickedEffectId = effectId;
                return Task.FromResult<string?>(@"C:\media\song.mp3");
            },
            setNodeAsset: path =>
            {
                savedPath = path;
                picked.TrySetResult(true);
            });

        Assert.True(vm.HasAssetPicker);
        Assert.True(vm.IsAudioAsset);
        Assert.Contains(vm.Params, p => p.Id == "play");
        Assert.Contains(vm.Params, p => p.Id == "loop");
        Assert.Contains(vm.Params, p => p.Id == "volume");
        Assert.Contains(vm.Params, p => p.Id == "startSec");

        vm.PickAssetCommand.Execute(null);
        await picked.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ControlNodeCatalog.AudioFileId, pickedEffectId);
        Assert.Equal(@"C:\media\song.mp3", savedPath);
    }

    private sealed class FakeCatalog : IAudioCaptureCatalog
    {
        public IReadOnlyList<AudioEndpointInfo> EnumerateEndpoints(bool capture)
            => capture
                ? [new AudioEndpointInfo("mic-1", "Webcam Mic", IsCapture: true, IsDefault: true)]
                : [new AudioEndpointInfo("spk-1", "Main Speakers", IsCapture: false, IsDefault: true)];

        public IReadOnlyList<AudioProcessInfo> EnumerateProcesses()
            => [new AudioProcessInfo("chrome.exe", "chrome.exe — YouTube", 1234)];
    }
}
