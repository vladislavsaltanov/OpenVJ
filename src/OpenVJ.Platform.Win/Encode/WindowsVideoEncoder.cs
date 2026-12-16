using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Windows record path for one take. The composite is drawn a second time into an encoder-owned texture (a flip-model
/// back buffer cannot be wrapped by 11on12); the zero-copy path copies that texture into a keyed-mutex shared surface
/// a hardware H.264 MFT reads, and when this machine has no usable hardware encoder the pinned-readback writer
/// records instead (invariant 2 degrade).
/// <para>
/// Thread affinity: <see cref="Start"/> creates only D3D11/MFT resources; <see cref="Encode"/> lazily creates and
/// draws into the Skia drawable target strictly on the render thread; <see cref="Stop"/> finalizes the MP4 and drops
/// encoder-side D3D11/COM objects off the UI thread; and <see cref="TakeRenderCleanup"/> hands the render-thread
/// cleanup (<c>FlushSynchronous</c>, <c>ReleaseTexture</c>, encoder surface and 11on12 shared slot views) back to
/// the render loop.
/// </para>
/// </summary>
public sealed class WindowsVideoEncoder : IVideoEncoder
{
    private const int DefaultBitrate = 12_000_000;

    private readonly D3D11On12Bridge _bridge;
    private readonly IEngineRenderBackend _backend;
    private readonly nint _adapter;
    private readonly bool _preferHardware;
    private readonly int _bitrate;
    private MfH264SinkWriter? _writer;
    private H264HardwareEncoder? _hardware;
    private D3D11On12Bridge.EncoderSurface _surface;
    private GpuTextureRef _target;
    private int _width;
    private int _height;
    private byte[]? _cpuFrame;
    private GCHandle _cpuFrameHandle;
    private int _cpuFrameStride;
    private int _cpuFrameLength;
    private Action? _pendingRenderCleanup;
    private long _finalWritten;
    private long _finalAudioWritten;
    private long _finalWriteFailures;
    private string? _finalFailure;
    private bool _disposed;

    /// <param name="bridge">The rig's 11on12 bridge; its device creates the encoder surface and the readback pair.</param>
    /// <param name="backend">Draws the second pass into the encoder surface on the render thread.</param>
    /// <param name="adapter">Render adapter the hardware MFT is enumerated on.</param>
    /// <param name="preferHardware">False for an offline pass: the async hardware MFT can reorder or buffered-drop the
    /// head of a paced pass, so the frame-exact CPU writer records instead.</param>
    /// <param name="bitrateKbps">Video bitrate in kbps; 0 keeps the 12 Mbps default.</param>
    public WindowsVideoEncoder(D3D11On12Bridge bridge, IEngineRenderBackend backend, nint adapter,
        bool preferHardware = true, int bitrateKbps = 0)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(backend);
        _bridge = bridge;
        _backend = backend;
        _adapter = adapter;
        _preferHardware = preferHardware;
        _bitrate = bitrateKbps > 0 ? Math.Clamp(bitrateKbps, 500, 200_000) * 1000 : DefaultBitrate;
    }

    public bool IsRecording => _writer is not null || _hardware is not null;

    public long FramesWritten => _hardware?.FramesWritten ?? _writer?.FramesWritten ?? _finalWritten;

    // Both paths can own the AAC track; like FramesWritten the last take's count stays readable after Stop.
    public long AudioSamplesWritten => Math.Max(
        _hardware?.AudioSamplesWritten ?? 0,
        Math.Max(_writer?.AudioSamplesWritten ?? 0, _finalAudioWritten));

    public long FramesDropped => _hardware?.FramesDropped ?? 0;

    public long WriteFailures => _hardware?.WriteFailures ?? _writer?.WriteFailures ?? _finalWriteFailures;

    // After Stop both encoder objects are gone; the finalized failure keeps the take's result readable.
    public string? FirstFailure => _hardware?.FirstFailure ?? _writer?.FirstFailure ?? _finalFailure;

    public string? FinalizeFailure => _hardware?.FinalizeFailure ?? _writer?.FinalizeFailure ?? _finalFailure;

    public string? EncoderName => _hardware?.EncoderName
        ?? (_writer is null ? null : $"CPU readback ({_writer.EffectiveVideo})");

    public string? CodecConfiguration => _hardware?.CodecConfiguration;

    public void Start(string path, int width, int height, int fps, AudioTrackOptions? audio = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (IsRecording)
            throw new InvalidOperationException("A take is already open.");

        // Second-pass destination: a D3D12 resource Skia draws into plus the 11on12 view the encoder reads.
        // The Skia drawable wrapper is created lazily on the render thread inside Encode() so Start() never touches GRContext.
        D3D11On12Bridge.EncoderSurface surface = _bridge.CreateEncoderSurface(width, height);

        // Prefer the zero-copy hardware MFT; the pinned-readback writer is the documented fallback.
        H264HardwareEncoder? hardware = null;
        if (_preferHardware)
        {
            hardware = H264HardwareEncoder.TryCreate(
                _adapter, _bridge.Device11Pointer, path, width, height, fps, _bitrate, audio, out string? reason);
            if (hardware is null)
            {
                Trace.WriteLine($"[record] zero-copy hardware encode unavailable, recording via CPU readback: {reason}");
                Console.WriteLine($"[record] zero-copy hardware encode unavailable, recording via CPU readback: {reason}");
            }
        }
        else
        {
            Trace.WriteLine("[record] offline pass: frame-exact CPU writer");
        }

        MfH264SinkWriter? writer = null;
        if (hardware is null)
        {
            writer = new MfH264SinkWriter(path, width, height, fps, _bitrate, audio);
            try
            {
                writer.Start();
            }
            catch
            {
                surface.Dispose();
                writer.Dispose();
                throw;
            }
        }

        _surface = surface;
        _target = default;
        _width = width;
        _height = height;

        if (writer is not null)
        {
            // One pinned frame buffer per take: the readback writes into it and the writer copies out of it, so the
            // fallback never allocates on the frame thread. It is released with the take, not per frame.
            int stride = width * 4;
            _cpuFrame = GC.AllocateUninitializedArray<byte>(stride * height, pinned: true);
            _cpuFrameHandle = GCHandle.Alloc(_cpuFrame, GCHandleType.Pinned);
            _cpuFrameStride = stride;
            _cpuFrameLength = stride * height;
        }

        _writer = writer;
        _hardware = hardware;
        _pendingRenderCleanup = null;
        _finalWritten = 0;
        _finalAudioWritten = 0;
        _finalWriteFailures = 0;
        _finalFailure = null;
    }

    public void Encode(GpuTextureRef composite, long timestampHns)
    {
        // A sink call already in flight can reach here after Stop disarmed; nothing to draw into then.
        if (!IsRecording)
            return;

        // Lazily wrap the encoder's D3D12 resource on the render thread so GRContext stays single-threaded.
        if (!_target.IsValid)
            _target = _backend.CreateDrawableTarget(_surface.Resource12, _width, _height, TexturePixelFormat.Bgra8);

        // Second pass into the encoder surface: the hardware MFT reads it through a shared texture, the fallback
        // reads it back to the pinned buffer.
        _backend.Blit(composite, _target, BlendMode.Normal);
        _backend.Submit();

        if (_hardware is { } hardware)
        {
            if (!hardware.TryAcquireTarget(out int slot, out var sharedTarget))
                return; // the encoder is behind; newest wins
            try
            {
                _bridge.CopyEncoderSurfaceToShared(_surface, sharedTarget);
            }
            catch (Exception failure)
            {
                hardware.AbortTarget(slot);
                Trace.WriteLine($"[record] shared encoder copy failed: {failure.Message}");
                return;
            }
            hardware.Submit(slot, timestampHns);
            return;
        }

        MfH264SinkWriter? active = _writer;
        if (active is null)
            return;
        _bridge.ReadbackEncoderSurface(_surface, _cpuFrameHandle.AddrOfPinnedObject(), _cpuFrameStride);
        active.WriteFrame(_cpuFrame.AsSpan(0, _cpuFrameLength), _cpuFrameStride, timestampHns);
    }

    // The active take owns one AAC path: the hardware muxer's queue or the CPU writer's stream.
    public void EncodeAudio(ReadOnlySpan<byte> pcm, long timestampHns)
    {
        if (_hardware is { } hardware)
            hardware.SubmitAudio(pcm, timestampHns);
        else if (_writer is { } writer)
            writer.WriteAudio(pcm, timestampHns);
    }

    public void Stop()
    {
        if (!IsRecording)
            return;

        long written = 0;
        long audioWritten = 0;
        long writeFailures = 0;
        string? failure = null;
        H264HardwareEncoder? hardwareToCleanup = null;

        if (_hardware is { } hardware)
        {
            written = hardware.FramesWritten;
            audioWritten = hardware.AudioSamplesWritten;
            writeFailures = hardware.WriteFailures;
            try
            {
                hardware.Stop();
                failure = hardware.FinalizeFailure ?? hardware.FirstFailure;
            }
            catch (Exception stopFailure)
            {
                failure = $"{stopFailure.GetType().Name} (0x{stopFailure.HResult:X8}): {stopFailure.Message}";
                Trace.WriteLine($"[record] hardware stop failed: {failure}");
            }
            written = Math.Max(written, hardware.FramesWritten);
            audioWritten = Math.Max(audioWritten, hardware.AudioSamplesWritten);
            writeFailures = Math.Max(writeFailures, hardware.WriteFailures);
            _hardware = null;
            hardwareToCleanup = hardware;
        }
        else if (_writer is { } writer)
        {
            written = writer.FramesWritten;
            audioWritten = writer.AudioSamplesWritten;
            writeFailures = writer.WriteFailures;
            failure = writer.FinalizeFailure ?? writer.FirstFailure;
            writer.Stop();
            failure ??= writer.FinalizeFailure ?? writer.FirstFailure;
            written = Math.Max(written, writer.FramesWritten);
            audioWritten = Math.Max(audioWritten, writer.AudioSamplesWritten);
            writeFailures = Math.Max(writeFailures, writer.WriteFailures);
            writer.Dispose();
            _writer = null;
        }

        // The pinned buffer belongs to the take, not to the encoder: a new one is allocated on the next Start and a
        // pinned handle must never be leaked per take.
        if (_cpuFrameHandle.IsAllocated)
            _cpuFrameHandle.Free();
        _cpuFrame = null;

        GpuTextureRef targetToRelease = _target;
        D3D11On12Bridge.EncoderSurface surfaceToDispose = _surface;
        _target = default;
        _surface = default;

        _pendingRenderCleanup = () =>
        {
            // Order: drain Skia/D3D12 work referencing the encoder target before releasing its views/resource/11on12 slots.
            _backend.FlushSynchronous();
            _backend.ReleaseTexture(targetToRelease);
            surfaceToDispose.Dispose();
            hardwareToCleanup?.ReleaseRenderResources();
        };

        _finalWritten = written;
        _finalAudioWritten = audioWritten;
        _finalWriteFailures = writeFailures;
        _finalFailure = failure;
    }

    public Action? TakeRenderCleanup() => Interlocked.Exchange(ref _pendingRenderCleanup, null);

    public void Dispose()
    {
        if (_disposed)
            return;
        Stop();
        TakeRenderCleanup()?.Invoke();
        _disposed = true;
    }
}
