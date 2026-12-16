namespace OpenVJ.Platform.Contract;

/// <summary>
/// Composition-root factory the host calls once per viewport, after the native child window exists and has a size.
/// </summary>
public interface IPlatformRigFactory
{
    /// <summary>Creates a native child viewport surface parented to <paramref name="parentHandle"/>.</summary>
    IViewportSurface CreateViewportSurface(nint parentHandle, int x, int y, int width, int height);

    /// <summary>Creates the rig over <paramref name="childHandle"/>; throws when the GPU stack cannot start.</summary>
    IPlatformRig Create(nint childHandle, int width, int height);

    /// <summary>
    /// Creates the rig rendering on <paramref name="preferred"/> when that adapter exists and its device
    /// can be created; otherwise falls back to Auto (see <see cref="IPlatformRig.AdapterFallbackWarning"/>).
    /// The default implementation ignores the preference (fakes and platforms without adapter choice).
    /// </summary>
    IPlatformRig Create(nint childHandle, int width, int height, RenderAdapterIdentity? preferred)
        => Create(childHandle, width, height, preferred, allowTearing: false);

    /// <summary>As <see cref="Create(nint,int,int,RenderAdapterIdentity?)"/> with optional vsync-free presenting.</summary>
    IPlatformRig Create(nint childHandle, int width, int height, RenderAdapterIdentity? preferred, bool allowTearing)
        => Create(childHandle, width, height, preferred);

    /// <summary>
    /// As <see cref="Create(nint,int,int,RenderAdapterIdentity?,bool)"/> with the target live-capture size from the
    /// saved record resolution (0 = platform default 1080p). Rigs without a fixed capture pool ignore it.
    /// </summary>
    IPlatformRig Create(nint childHandle, int width, int height, RenderAdapterIdentity? preferred, bool allowTearing,
        int captureWidth, int captureHeight)
        => Create(childHandle, width, height, preferred, allowTearing);

    /// <summary>Enumerates hardware render adapters without creating a device; empty on fakes.</summary>
    IReadOnlyList<RenderAdapterInfo> EnumerateRenderAdapters() => [];
}
