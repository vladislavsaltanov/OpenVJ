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
    public void QuickSearch_FindsAudioExtractAndAudioInByRussianAndEnglishKeywords()
    {
        var search = new NodeQuickSearchViewModel();
        search.Open(Catalog, 100, 100);

        search.Query = "извлечь";
        Assert.Contains(search.Results, r => r.Id == ControlNodeCatalog.AudioExtractId && r.Title == "Извлечь аудио");

        search.Query = "extract";
        Assert.Contains(search.Results, r => r.Id == ControlNodeCatalog.AudioExtractId);

        search.Query = "аудио вход";
        Assert.Contains(search.Results, r => r.Id == ControlNodeCatalog.AudioInId && r.Title == "Аудио вход (ОС)");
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
