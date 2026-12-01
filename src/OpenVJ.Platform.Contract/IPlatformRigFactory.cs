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
}
