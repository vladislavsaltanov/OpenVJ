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

    /// <summary>[Query] One-line state for harnesses and the status row.</summary>
    string Describe();

    /// <summary>
    /// [Command] Switches the source between the live pull (wall-clock paced, drops allowed, loops at end of stream)
    /// and the deterministic offline pull the headless render drives (spec §10.3): every sample is published, one
    /// frame is in flight at a time, and end of stream ends the pass. A live-only source is a no-op.
    /// </summary>
    void SetOffline(bool offline);

    /// <summary>[Query] True once an offline pass reached the end of the source; always false for a live source.</summary>
    bool OfflineCompleted { get; }

    /// <summary>
    /// [Command] Offline counterpart of <see cref="ReleaseFrame"/>: the renderer consumed the frame, so the producer may
    /// decode the next one. A live-only source is a no-op.
    /// </summary>
    void NotifyFrameConsumed();
}
