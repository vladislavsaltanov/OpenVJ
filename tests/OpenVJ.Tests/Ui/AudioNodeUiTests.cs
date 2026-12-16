using OpenVJ.Audio;
using OpenVJ.Control.Commands;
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

        // Output exposes its labelled spectrum audio input pin and rejects scalar control modulation.
        Assert.Single(outVm.ControlInputs);
        Assert.Equal("spectrum", outVm.ControlInputs[0].PortId);
        Assert.Equal("Аудио", outVm.ControlInputs[0].Title);
        Assert.True(outVm.ControlInputs[0].ShowLabel);
        Assert.False(extVm.ControlInputs[0].ShowLabel);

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

    [Fact]
    public void Inspector_WiredSpectrum_ForcesInputModeAndLocksSourceSelector()
    {
        var catalog = new FakeCatalog();
        SceneNode reactNode = new("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
            new Dictionary<string, ParamValue> { ["sourceMode"] = ParamValue.Of(1f) },
            Assets: new Dictionary<string, string> { [AudioStreamKey.TargetAssetKey] = "spk-1" });
        ControlEdge[] incoming = [ControlEdge.ForPort("s_file", "spectrum", "c_react", "spectrum")];
        Dictionary<string, ControlSourceInfo> sources = new(StringComparer.Ordinal)
        {
            ["s_file"] = new("s_file", "src.file:C:\\media\\clip.mp4", SceneNode.EmptyParams),
        };

        using var wiredVm = new NodeParamsViewModel(
            new NodeViewModel(0, reactNode, "Аудио реакция", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            incomingControlEdges: incoming,
            sources: sources,
            dispatchToUi: action => action(),
            audioCatalog: catalog,
            queryAudioStatus: _ => string.Empty,
            setAudioTarget: _ => { });

        ParamViewModel wiredMode = wiredVm.Params.Single(p => p.Id == "sourceMode");
        Assert.Equal(0, wiredMode.SelectedIndex); // cable wins even though stored mode was Loopback
        Assert.False(wiredMode.CanEdit);
        Assert.False(wiredVm.ShowAudioTargetSelector);
        Assert.Contains("clip.mp4", wiredVm.AudioStreamStatusText);

        using var freeVm = new NodeParamsViewModel(
            new NodeViewModel(0, reactNode, "Аудио реакция", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            dispatchToUi: action => action(),
            audioCatalog: catalog,
            queryAudioStatus: _ => string.Empty,
            setAudioTarget: _ => { });
        ParamViewModel freeMode = freeVm.Params.Single(p => p.Id == "sourceMode");
        Assert.Equal(1, freeMode.SelectedIndex); // no cable: stored Loopback remains selected and editable
        Assert.True(freeMode.CanEdit);
        Assert.True(freeVm.ShowAudioTargetSelector);

        SceneNode beatNode = new("c_beat", NodeKind.ControlProcessor, ControlNodeCatalog.BeatReactId, true,
            new Dictionary<string, ParamValue> { ["sourceMode"] = ParamValue.Of(1f) });
        using var beatVm = new NodeParamsViewModel(
            new NodeViewModel(0, beatNode, "Бит-детект", true, _ => { }, _ => { }),
            effect: null,
            send: _ => { },
            close: () => { },
            incomingControlEdges: [ControlEdge.ForPort("s_file", "spectrum", "c_beat", "spectrum")],
            sources: sources,
            dispatchToUi: action => action(),
            audioCatalog: catalog,
            queryAudioStatus: _ => string.Empty,
            setAudioTarget: _ => { });

        ParamViewModel beatMode = beatVm.Params.Single(p => p.Id == "sourceMode");
        Assert.Equal(4, beatMode.SelectedIndex); // index 4 is the input-only mode
        Assert.Equal("Из входа", beatMode.Options[4]);
        Assert.False(beatMode.CanEdit);
        Assert.False(beatVm.ShowAudioTargetSelector);
    }

    [Fact]
    public void Inspector_AudioReact_SpectrumRangeReadsLiveBandsAndWritesFrequencyParams()
    {
        SceneNode reactNode = new("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, SceneNode.EmptyParams);
        List<FrameCommand> commands = [];
        Dictionary<string, float> changed = new(StringComparer.Ordinal);
        string? observedKey = null;

        using var vm = new NodeParamsViewModel(
            new NodeViewModel(0, reactNode, "Аудио реакция", true, _ => { }, _ => { }),
            effect: null,
            send: command => commands.Add(command),
            close: () => { },
            onParamChanged: (paramId, value) => changed[paramId] = value.X,
            incomingControlEdges: [ControlEdge.ForPort("s_file", "spectrum", "c_react", "spectrum")],
            dispatchToUi: action => action(),
            resolveAudioStreamKey: nodeId => nodeId == "s_file" ? "src.file:clip.mp4" : null,
            readSpectrumBands: (key, destination) =>
            {
                observedKey = key;
                Array.Clear(destination);
                destination[3] = 0.75f;
                return true;
            });

        Assert.True(vm.HasSpectrumRange);
        Assert.DoesNotContain(vm.Params, p => p.Id is "band" or "rangeMode" or "freqLow" or "freqHigh");
        Assert.InRange(vm.SpectrumLow, 2d / BandLayout.BandCount, 2d / BandLayout.BandCount + 1e-4);
        Assert.InRange(vm.SpectrumHigh, 5d / BandLayout.BandCount - 1e-4, 5d / BandLayout.BandCount);
        Assert.Contains("Гц", vm.SpectrumRangeText);
        string initialRangeText = vm.SpectrumRangeText;

        vm.Tick(0.5, 120);
        Assert.Equal("src.file:clip.mp4", observedKey);
        Assert.NotNull(vm.SpectrumBands);
        Assert.Equal(0.75f, vm.SpectrumBands![3], 4);

        vm.SpectrumHigh = 8d / 12d;
        vm.SpectrumLow = 4d / 12d;
        Assert.Equal(1f, changed["rangeMode"], 4);
        Assert.Equal((float)(4d / 12d), changed["freqLow"], 4);
        Assert.Equal((float)(8d / 12d), changed["freqHigh"], 4);
        Assert.Contains(commands, c => c.Kind == CommandKind.SetParam && c.ParamIndex == 6 && c.Value >= 0.5f);
        Assert.Contains(commands, c => c.Kind == CommandKind.SetParam && c.ParamIndex == 7 && Math.Abs(c.Value - (float)(4d / 12d)) < 1e-4f);
        Assert.Contains(commands, c => c.Kind == CommandKind.SetParam && c.ParamIndex == 8 && Math.Abs(c.Value - (float)(8d / 12d)) < 1e-4f);
        Assert.NotEqual(initialRangeText, vm.SpectrumRangeText);
    }

    [Fact]
    public void Canvas_AudioReactInspector_QueriesResolvedWiredBandsAndForcesInput()
    {
        string clipPath = @"C:\media\clip.mp4";
        var graph = SceneGraph.Create(
            [
                new SceneNode("n_file", NodeKind.Source, SceneRenderer.FileSourceId(clipPath), true, SceneNode.EmptyParams),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = ParamValue.Of(1f) },
                    Assets: new Dictionary<string, string> { [AudioStreamKey.TargetAssetKey] = "spk-1" }),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_file", "n_out", 0)],
            [ControlEdge.ForPort("n_file", "spectrum", "c_react", "spectrum")]);

        NodeCanvasViewModel canvas = new(_ => { });
        canvas.SetCatalog(Catalog);
        canvas.Load(graph);
        string? capturedKey = null;
        canvas.QueryAudioBands = (key, destination) =>
        {
            capturedKey = key;
            Array.Clear(destination);
            destination[0] = 0.5f;
            return true;
        };

        canvas.OpenParams(canvas.Nodes.Single(n => n.InstanceId == "c_react"));
        Assert.NotNull(canvas.Params);
        canvas.Params!.Tick(0.1, 120);
        Assert.Equal(AudioStreamKey.ForVideoFile(clipPath), capturedKey);
        Assert.NotNull(canvas.Params.SpectrumBands);
        Assert.Equal(0.5f, canvas.Params.SpectrumBands![0], 4);

        ParamViewModel sourceMode = canvas.Params.Params.Single(p => p.Id == "sourceMode");
        Assert.Equal(0, sourceMode.SelectedIndex);
        Assert.False(sourceMode.CanEdit);
        canvas.CloseParams();
    }

    [Fact]
    public void AudioFileInspector_ShowsTimelineAndPauseResumeAndSeeksThroughStartSeconds()
    {
        var graph = SceneGraph.Create(
            [
                new SceneNode("n_cam", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                new SceneNode("c_file", NodeKind.ControlSource, ControlNodeCatalog.AudioFileId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["play"] = ParamValue.Of(1f),
                        ["loop"] = ParamValue.Of(1f),
                        ["volume"] = ParamValue.Of(1f),
                        ["startSec"] = ParamValue.Of(0f),
                    },
                    Assets: new Dictionary<string, string> { [AssetPathKey.PathParamId] = @"C:\music\track.mp3" }),
                new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("n_cam", "n_out", 0)],
            []);
        List<FrameCommand> commands = [];
        NodeCanvasViewModel canvas = new(c => commands.Add(c));
        canvas.SetCatalog(Catalog);
        canvas.Load(graph);

        string? queriedKey = null;
        AudioFileState state = new(PositionSeconds: 12d, DurationSeconds: 120d, IsPlaying: true);
        canvas.QueryAudioFileState = key =>
        {
            queriedKey = key;
            return state;
        };

        canvas.OpenParams(canvas.Nodes.Single(n => n.InstanceId == "c_file"));
        NodeParamsViewModel vm = Assert.IsType<NodeParamsViewModel>(canvas.Params);
        Assert.True(vm.ShowAudioTransport);

        vm.Tick(1.0, 120);
        Assert.Contains("c_file", queriedKey);
        Assert.Equal(120d, vm.AudioTimelineMaximum, 3);
        Assert.Equal(12d, vm.AudioTimelineValue, 3);
        Assert.Equal("0:12 / 2:00", vm.AudioTimeText);
        Assert.Equal("Пауза", vm.AudioPlayPauseText);

        ParamViewModel play = vm.Params.Single(p => p.Id == "play");
        Assert.True(play.IsChecked);
        vm.ToggleAudioPlayCommand.Execute(null);
        Assert.False(play.IsChecked);

        state = new AudioFileState(PositionSeconds: 45d, DurationSeconds: 120d, IsPlaying: false);
        vm.Tick(2.0, 120);
        Assert.Equal("Продолжить", vm.AudioPlayPauseText);
        Assert.Equal("0:45 / 2:00", vm.AudioTimeText);

        commands.Clear();
        vm.AudioTimelineValue = 30d;
        Assert.Contains(commands, c => c.Kind == CommandKind.SetParam && Math.Abs(c.Value - 30f) < 0.01f);
        ParamViewModel startSec = vm.Params.Single(p => p.Id == "startSec");
        Assert.Equal(30d, startSec.Value, 3);

        canvas.CloseParams();
    }

    [Fact]
    public void SpectrumRangeControl_MapsPointerXAndClampsEndpoints()
    {
        const double width = 240;
        double x = SpectrumRangeControl.ValueToX(0.25, width);
        Assert.Equal(0.25, SpectrumRangeControl.XToValue(x, width), 6);
        Assert.Equal(0d, SpectrumRangeControl.XToValue(-500, width));
        Assert.Equal(1d, SpectrumRangeControl.XToValue(5000, width));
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
