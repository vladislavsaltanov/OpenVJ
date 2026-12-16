using OpenVJ.Audio;
using OpenVJ.Core.Inference;

namespace OpenVJ.Platform.Contract;

/// <summary>
/// Platform composition root for one native viewport: owns the render host, the engine backend and the capture rig
/// over a single GPU, and creates the per-take and per-device services the shell asks for. The desktop shell names
/// this interface only, so a macOS host can supply the same seams without the Windows stack.
/// </summary>
public interface IPlatformRig : IDisposable
{
    IRenderHost Host { get; }

    IEngineRenderBackend Backend { get; }

    ICaptureRig Capture { get; }

    /// <summary>Optional off-thread image asset decoder; null on rigs without image decoding support.</summary>
    IAssetDecoder? Assets => null;

    /// <summary>
    /// Creates the record path for one take. An offline/headless pass asks for <paramref name="preferHardware"/> false:
    /// the frame-exact CPU writer is the only path that cannot reorder or drop the head of a paced pass, because the
    /// asynchronous hardware MFT buffers its own output.
    /// </summary>
    IVideoEncoder CreateVideoEncoder(bool preferHardware = true);

    /// <summary>
    /// As <see cref="CreateVideoEncoder"/> with an explicit video bitrate in kbps (0 = platform default). Rigs that
    /// do not support a rate override ignore it.
    /// </summary>
    IVideoEncoder CreateVideoEncoder(bool preferHardware, int bitrateKbps) => CreateVideoEncoder(preferHardware);

    /// <summary>
    /// Creates the ffmpeg-backed record path for <paramref name="options"/>, or null when this rig has no
    /// ffmpeg support (the shell then records through <see cref="CreateVideoEncoder"/>).
    /// </summary>
    IVideoEncoder? CreateFfmpegVideoEncoder(FfmpegVideoOptions options) => null;

    /// <summary>
    /// Muxes a crashed take's intermediate video (+ sidecar WAV audio) into its final file.
    /// False with <paramref name="error"/> set when ffmpeg is unavailable or the mux fails;
    /// the caller keeps the intermediates on failure and deletes them on success.
    /// </summary>
    bool MuxRecoveredRecording(FfmpegVideoOptions options, string tempVideo, string? tempAudioWav, string finalPath, out string? error)
    {
        error = "ffmpeg recovery is not supported on this rig.";
        return false;
    }

    /// <summary>Creates the loopback capture that feeds <paramref name="analyzer"/>; start it separately.</summary>
    IAudioCapture CreateAudioCapture(SpectrumAnalyzer analyzer);

    /// <summary>Optional multi-stream audio host managing per-device, per-process, and video-file analyzers.</summary>
    IAudioStreamHost? CreateAudioStreamHost(AudioStreamRegistry registry) => null;

    /// <summary>Optional multi-stream audio host wired to a live <see cref="AudioOutputMixer"/> for playback and metering.</summary>
    IAudioStreamHost? CreateAudioStreamHost(AudioStreamRegistry registry, AudioOutputMixer? outputMixer)
        => CreateAudioStreamHost(registry);

    /// <summary>Optional OS speaker output draining <paramref name="mixer"/> at 48 kHz stereo float32.</summary>
    IAudioMonitorOutput? CreateAudioMonitorOutput(AudioOutputMixer mixer) => null;

    /// <summary>Creates the platform MIDI input; it opens on construction and degrades to a silent input.</summary>
    IMidiAdapter CreateMidiAdapter();

    /// <summary>
    /// Creates a borderless monitor popup window on the UI thread at the target display's physical bounds.
    /// </summary>
    IMonitorWindow CreateMonitorWindow(int x, int y, int width, int height);

    /// <summary>
    /// Creates the second presentation surface over <paramref name="hwnd"/>, sharing the preview's GPU.
    /// Same degrade contract as the other factories: a throw means "unavailable".
    /// </summary>
    IMonitorOutput CreateMonitorOutput(nint hwnd, int width, int height);

    /// <summary>Creates and starts the mask bus, or null when the model or the inference runtime is unavailable.</summary>
    IMaskSource? CreateMaskSource();

    /// <summary>Frame pacer for the render loop; platforms may offer a higher-resolution timer than the poll fallback.</summary>
    IFramePacer CreateFramePacer() => PollFramePacer.Instance;

    /// <summary>Hardware render adapters visible to this rig (software adapters excluded); empty on fakes.</summary>
    IReadOnlyList<RenderAdapterInfo> RenderAdapters => [];

    /// <summary>The adapter the live device was created on; null on fakes without a GPU.</summary>
    RenderAdapterInfo? SelectedRenderAdapter => null;

    /// <summary>Why a saved adapter preference was not honored at startup (missing adapter, device failure); null when honored or Auto.</summary>
    string? AdapterFallbackWarning => null;
}
