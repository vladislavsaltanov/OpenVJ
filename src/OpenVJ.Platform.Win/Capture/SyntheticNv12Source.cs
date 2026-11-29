using OpenVJ.Core.Capture;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// The graded capture path on a camera-less machine (step-3 §4): identical Core pool, identical 11On12 bridge
/// and identical GPU plane copy as the camera path, but the NV12 staging texture is filled from code. Frames
/// are produced inside <see cref="TryAcquireLatestFrame"/> — the pull half of the IVideoSource contract — so
/// no capture thread is needed and the pattern advances once per render frame.
/// The content is a calm, low-contrast diagonal band that drifts a few pixels per second: the input node shows a
/// generated background, not a strobing test card (a fast ramp wrap flashes the whole frame at 0↔255).
/// The Map/Unmap pair below is the ONE documented CPU touch in the capture tree (step-3 §7): it prepares the
/// source data upstream of the GPU path instead of copying frames between GPU resources.
/// </summary>
public sealed class SyntheticNv12Source : IVideoSource
{
    private const int MarkerSize = 48;
    private const byte MarkerWhite = 235;
    private const byte MarkerBlack = 16;
    private const byte MarkerMidGray = 128;

    /// <summary>Period of the soft band table: one broad sine across the diagonal, power-of-two for masking.</summary>
    private const int PatternLength = 2048;

    /// <summary>Low-contrast sine ramp in limited-range luma units, built once at type init.</summary>
    private static readonly byte[] SoftRamp = BuildSoftRamp();

    private readonly nint _adapter;
    private readonly nint _device12;
    private readonly nint _queue12;
    private readonly TimeProvider _time;

    private D3D11On12Bridge? _bridge;
    private readonly bool _ownsBridge = true;
    private bool _started;
    private byte[]? _lumaPattern;
    private byte[]? _chromaPattern;
    private SourceInfo _info = new("SYN", 0, 0, 0);
    private long _startedAt;
    private long _frameIndex;
    private bool _disposed;

    public SyntheticNv12Source(nint adapter, nint device12, nint queue12, TimeProvider? timeProvider = null)
    {
        _adapter = adapter;
        _device12 = device12;
        _queue12 = queue12;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Session-owned bridge (the ViewportSession model): the pool geometry is fixed, so the pattern
    /// conforms to the bridge instead of the requested mode.
    /// </summary>
    public SyntheticNv12Source(D3D11On12Bridge bridge, TimeProvider? timeProvider = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _ownsBridge = false;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>[Query] Pattern geometry; zero before <see cref="StartAsync"/> negotiated the mode.</summary>
    public SourceInfo Info => _info;

    /// <summary>[Query] One-line state for harnesses and the status row.</summary>
    public string Describe() => Info.Label;

    /// <summary>[Command] No-op: a live source is never driven by the headless render (spec 10.3).</summary>
    public void SetOffline(bool offline)
    {
    }

    /// <summary>[Query] Always false: a live source has no end of file.</summary>
    public bool OfflineCompleted => false;

    /// <summary>[Command] No-op: there is no offline handshake to answer.</summary>
    public void NotifyFrameConsumed()
    {
    }

    /// <summary>[Query] Frames the pattern overwrote before the renderer acquired them.</summary>
    public long DroppedFrames => _bridge?.DroppedFrames ?? 0;

    public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
            throw new InvalidOperationException("The synthetic source is already started.");
        _started = true;

        SourceSettings mode = Normalize(settings);
        if (_ownsBridge)
        {
            _bridge = new D3D11On12Bridge(_adapter, _device12, _queue12, mode.Width, mode.Height);
        }
        else if (_bridge is not null)
        {
            // The session-owned pool fixes the geometry: the pattern conforms to it.
            mode = new SourceSettings(_bridge.Width, _bridge.Height, mode.Fps);
        }
        _lumaPattern = new byte[mode.Width * mode.Height];
        _chromaPattern = new byte[mode.Width * mode.Height / 2];
        _chromaPattern.AsSpan().Fill(MarkerMidGray);
        _info = new SourceInfo("SYN", mode.Width, mode.Height, mode.Fps);
        _startedAt = _time.GetTimestamp();
        _frameIndex = 0;
        return Task.CompletedTask;
    }

    public bool TryAcquireLatestFrame(out VideoFrame frame)
    {
        frame = default;

        D3D11On12Bridge? bridge = _bridge;
        if (bridge is null || _lumaPattern is null || _chromaPattern is null)
            return false; // StartAsync always runs first; a torn-down source publishes nothing.

        int entry = bridge.PublishEntry();
        if (entry == FramePool.NoEntry)
            return false; // the renderer still holds every entry: skip this frame instead of stalling

        try
        {
            bridge.BeginD3D11(entry);
            WritePattern(bridge, entry, _frameIndex, _lumaPattern, _chromaPattern);
            bridge.ConvertToRgba(entry);
            bridge.EndD3D11(entry);
        }
        catch
        {
            bridge.AbandonEntry(entry);
            throw;
        }

        if (!bridge.TryAcquireEntry(out int published))
            return false;

        frame = bridge.CreateFrame(published, _frameIndex, _time.GetElapsedTime(_startedAt).TotalSeconds, ColorMatrix.Bt601, ColorRange.Limited);
        _frameIndex++;
        return true;
    }

    public void ReleaseFrame(in VideoFrame frame) => _bridge?.ReleaseFrame(frame);

    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;

        _disposed = true;
        if (_ownsBridge)
            _bridge?.Dispose();
        _bridge = null;
        return ValueTask.CompletedTask;
    }

    // [Query] NV12 needs even dimensions; unset fields fall back to the phase-0 720p default.
    private static SourceSettings Normalize(SourceSettings settings)
    {
        SourceSettings fallback = SourceSettings.Default720p;
        int width = (settings.Width > 0 ? settings.Width : fallback.Width) & ~1;
        int height = (settings.Height > 0 ? settings.Height : fallback.Height) & ~1;
        double fps = settings.Fps > 0 ? settings.Fps : fallback.Fps;

        return new SourceSettings(width, height, fps);
    }

    private static void WritePattern(D3D11On12Bridge bridge, int entry, long frameIndex, byte[] luma, byte[] chroma)
    {
        int width = bridge.Width;
        int height = bridge.Height;

        // Quarter-speed drift: at 144 fps the band slides ~36 px/s, a full period every ~57 s. No wrap edge is
        // visible because the table itself is a sine, not a sawtooth.
        int phase = (int)(frameIndex / 4 % PatternLength);
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = luma.AsSpan(y * width, width);
            int baseIndex = y + phase;
            for (int x = 0; x < width; x++)
                row[x] = SoftRamp[(baseIndex + x) & (PatternLength - 1)];
        }

        DrawMarker(luma, width, height, 0, 0, MarkerWhite);
        DrawMarker(luma, width, height, width - MarkerSize, 0, MarkerMidGray);
        DrawMarker(luma, width, height, 0, height - MarkerSize, MarkerMidGray);
        DrawMarker(luma, width, height, width - MarkerSize, height - MarkerSize, MarkerBlack);

        // Tight staging rows match the pattern rows exactly, so the pitch is the width.
        bridge.UploadNv12Plane(entry, Nv12Plane.Luma, luma.AsSpan(0, width * height), width);
        bridge.UploadNv12Plane(entry, Nv12Plane.Chroma, chroma.AsSpan(0, width * height / 2), width);
    }

    private static byte[] BuildSoftRamp()
    {
        byte[] table = new byte[PatternLength];
        for (int i = 0; i < table.Length; i++)
            table[i] = (byte)Math.Round(112 + 26 * Math.Sin(i * 2 * Math.PI / PatternLength));
        return table;
    }

    private static void DrawMarker(byte[] plane, int width, int height, int left, int top, byte value)
    {
        int right = Math.Min(left + MarkerSize, width);
        int bottom = Math.Min(top + MarkerSize, height);

        for (int y = Math.Max(top, 0); y < bottom; y++)
        {
            Span<byte> row = plane.AsSpan(y * width, width);
            for (int x = Math.Max(left, 0); x < right; x++)
                row[x] = value;
        }
    }
}
