using OpenVJ.Audio;
using OpenVJ.Core.Capture;

namespace OpenVJ.Platform.Contract;

/// <summary>
/// Capture seam: owns the platform frame pool for the live source and for file decoders, so the session names no
/// Media Foundation or 11on12 type.
/// </summary>
public interface ICaptureRig : IAsyncDisposable
{
    IVideoSource Source { get; }

    /// <summary>Creates and starts a decoder for <paramref name="path"/>; throws when the file cannot be opened.</summary>
    IVideoSource CreateFileSource(string path, bool offline, bool startPaused);

    /// <summary>Disposes a decoder the caller created but never handed to the render loop.</summary>
    void ReleaseFileSource(IVideoSource source);

    /// <summary>Probes the native frame size of a file; false for a missing or unreadable path, never throws.</summary>
    bool TryProbeFileSize(string path, out int width, out int height);

    /// <summary>
    /// Creates an encoder that draws its second pass through <paramref name="backend"/>. The rig supplies the same
    /// 11on12 device its frame pool uses, so the encoder surface stays in the one GPU universe (spec §5.2).
    /// </summary>
    IVideoEncoder CreateVideoEncoder(IEngineRenderBackend backend);

    /// <summary>Creates the loopback capture that feeds <paramref name="analyzer"/>; start it separately.</summary>
    IAudioCapture CreateAudioCapture(SpectrumAnalyzer analyzer);

    /// <summary>Creates the platform MIDI input; it opens on construction and degrades to a silent input.</summary>
    IMidiAdapter CreateMidiAdapter();
}
