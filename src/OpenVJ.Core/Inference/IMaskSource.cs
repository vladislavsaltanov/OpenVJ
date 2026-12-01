namespace OpenVJ.Core.Inference;

/// <summary>
/// [Query] One published person mask: single-channel coverage at the model input size, plus the frame it was
/// inferred from so the consumer can tell a fresh mask from a repeated one. The byte array is handed over
/// immutably — the producer never writes into it again.
/// </summary>
public readonly record struct PersonMask(byte[] R8, int Width, int Height, long FrameIndex, double TimestampSeconds);

/// <summary>
/// [Query] Which execution provider serves the mask and what it measures on this machine (HUD: "mask provider
/// NNN Hz"). <paramref name="Note"/> carries the benchmark verdict for the DoD evidence, never user copy.
/// </summary>
public readonly record struct MaskBackendInfo(string Provider, double MillisecondsPerFrame, double Hertz, string Note);

/// <summary>
/// Person-mask bus (step-4 §1): the render loop submits a downscaled RGB frame and pulls the newest mask.
/// Nothing here blocks the frame path — a submit that cannot be served is refused, and superseded frames are
/// counted, not queued (spec §6.1 pull model).
/// </summary>
public interface IMaskSource : IAsyncDisposable
{
    /// <summary>[Query] Resolved provider and measured cost; a placeholder until StartAsync returns.</summary>
    MaskBackendInfo Backend { get; }

    /// <summary>
    /// [Command] False makes <see cref="TrySubmit"/> refuse before it copies anything, so a disabled cutout
    /// costs no downscale and no inference (spec §6.2: no consumers, no cost).
    /// </summary>
    bool Enabled { get; set; }

    /// <summary>
    /// [Command] Offers the newest RGB frame for inference; false when disabled, not started, or the frame is not
    /// the model's input geometry. Never waits for the worker.
    /// </summary>
    bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds);

    /// <summary>
    /// [Command] Offers the newest letterboxed RGB frame together with the source dimensions so post-processing
    /// strips padding bars cleanly before upload. Defaults to <see cref="TrySubmit(ReadOnlySpan{byte}, int, long, double)"/>.
    /// </summary>
    bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds,
        int sourceWidth, int sourceHeight)
        => TrySubmit(rgb, size, frameIndex, timestampSeconds);

    /// <summary>
    /// [Command] Signals the worker to clear temporal state (e.g. RVM <c>r1..r4</c>) before the next frame on source,
    /// resolution, or offline-pass transitions. Must remain non-blocking for callers.
    /// </summary>
    void ResetState() { }

    /// <summary>[Query] Newest published mask, or false when the worker has published nothing since the last take.</summary>
    bool TryAcquireLatestMask(out PersonMask mask);

    /// <summary>[Query] Frames dropped at either slot: never inferred, or never acquired.</summary>
    long DroppedFrames { get; }
}
