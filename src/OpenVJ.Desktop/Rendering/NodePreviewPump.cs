using System.Diagnostics;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Render-thread half of the node mini-previews (Track 4). After the scene has drawn and before the frame ends —
/// the only window in which a step's output texture is still alive — it walks the edit deck's steps round-robin
/// and captures at most <see cref="MaxCapturesPerFrame"/> thumbnails per frame.
/// <para>
/// The budget is what keeps a 30-node graph cheap: every node refreshes in ~15 frames (~10 Hz at 144 fps) and a
/// single readback never costs more than a fraction of a millisecond. Every failure mode degrades to "no
/// thumbnail": the frame keeps rendering and the card keeps the picture it already had (invariant 8).
/// </para>
/// </summary>
internal sealed class NodePreviewPump
{
    /// <summary>Thumbnails captured per frame; a future setting can drop it to 1 or 0.</summary>
    public const int MaxCapturesPerFrame = 2;

    private readonly IEngineRenderBackend _backend;
    private readonly NodePreviewStore _store;
    private readonly byte[] _scratch = new byte[NodePreviewStore.ByteCount];
    private int _cursor;
    private bool _loggedFailure;

    public NodePreviewPump(IEngineRenderBackend backend, NodePreviewStore store)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>[Query] Thumbnails published by the last <see cref="Run"/>; the tests pin the round-robin on this.</summary>
    public int LastPublished { get; private set; }

    /// <summary>
    /// [Command] Render thread, inside the frame: captures up to <see cref="MaxCapturesPerFrame"/> requested
    /// node outputs from the edit deck and publishes them into the store. Returns how many were published.
    /// </summary>
    public int Run(SceneRenderer scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        LastPublished = 0;
        int stepCount = scene.NodeStepCount;
        if (stepCount <= 0 || _store.SlotCount == 0)
            return 0;

        int published = 0;
        int visited = 0;
        while (published < MaxCapturesPerFrame && visited < stepCount)
        {
            int step = _cursor;
            _cursor = _cursor + 1 == stepCount ? 0 : _cursor + 1;
            visited++;

            if (!scene.TryGetNodeOutput(step, out string instanceId, out GpuTextureRef texture))
                continue;
            if (!_store.IsRequested(instanceId))
                continue;

            if (!TryCapture(texture))
                continue;

            if (_store.Publish(instanceId, _scratch))
                published++;
        }

        LastPublished = published;
        return published;
    }

    private bool TryCapture(GpuTextureRef texture)
    {
        try
        {
            return _backend.TryCaptureRgba(texture, _scratch, NodePreviewStore.Width, NodePreviewStore.Height);
        }
        catch (Exception exception)
        {
            if (!_loggedFailure)
            {
                _loggedFailure = true;
                Trace.WriteLine($"[preview] thumbnail readback failed, previews stay off: {exception.Message}");
            }

            return false;
        }
    }
}
