namespace OpenVJ.Core.Capture;

/// <summary>
/// Live video source that publishes NV12 planes into one GPU pool (step-3 §2). Pull model: the render
/// loop asks for the newest ready frame once per frame and releases it after Present, so a slow
/// renderer only drops frames and never blocks capture (spec §6.1).
/// Every acquired frame is released exactly once; unknown or already released frames are silent no-ops.
/// </summary>
public interface IVideoSource : IAsyncDisposable
{
    /// <summary>[Query] Negotiated geometry; stable for the lifetime of the source.</summary>
    SourceInfo Info { get; }

    /// <summary>[Query] Frames the capture side overwrote before the renderer acquired them (HUD counter).</summary>
    long DroppedFrames { get; }

    /// <summary>[Command] Opens the device and starts producing frames; throws when the device is absent.</summary>
    Task StartAsync(SourceSettings settings, CancellationToken cancellationToken);

    /// <summary>[Query] Newest ready frame, or false when none is available this frame.</summary>
    bool TryAcquireLatestFrame(out VideoFrame frame);

    /// <summary>[Command] Returns an acquired frame to the pool; safe to call twice.</summary>
    void ReleaseFrame(in VideoFrame frame);
}
