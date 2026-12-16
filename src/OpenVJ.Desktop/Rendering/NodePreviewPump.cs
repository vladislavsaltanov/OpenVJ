using System.Diagnostics;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Render-thread half of the hover node mini-previews. The scheduler hook calls
/// <see cref="CaptureStep"/> right after a step writes its output slot — the only moment that texture is
/// guaranteed to still hold this node's own pixels (slots are reused within the frame). Only the hovered node
/// is requested, captured at roughly 30 Hz (every fifth executed frame at 144 fps): live, without paying a
/// readback on every frame. Every failure degrades to "no thumbnail": the frame keeps rendering (invariant 8).
/// </summary>
internal sealed class NodePreviewPump
{
    /// <summary>Executed frames to skip between captures of the hovered node (~30 Hz at 144 fps).</summary>
    private const int CaptureSkipFrames = 4;

    private readonly IEngineRenderBackend _backend;
    private readonly NodePreviewStore _store;
    private readonly byte[] _scratch = new byte[NodePreviewStore.ByteCount];
    private int _cooldown;
    private bool _loggedFailure;

    public NodePreviewPump(IEngineRenderBackend backend, NodePreviewStore store)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>[Query] Thumbnails published by the last <see cref="CaptureStep"/>; the tests pin the gating on this.</summary>
    public int LastPublished { get; private set; }

    /// <summary>
    /// [Command] Render thread, from the scheduler's step hook: captures <paramref name="texture"/> into the
    /// store when its node is the requested (hovered) one and the ~30 Hz throttle allows. True when published.
    /// </summary>
    public bool CaptureStep(string instanceId, GpuTextureRef texture)
    {
        LastPublished = 0;
        if (_store.SlotCount == 0 || !_store.IsRequested(instanceId))
            return false;

        if (_cooldown > 0)
        {
            _cooldown--;
            return false;
        }

        _cooldown = CaptureSkipFrames;
        if (!TryCapture(texture) || !_store.Publish(instanceId, _scratch))
            return false;

        LastPublished = 1;
        return true;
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
