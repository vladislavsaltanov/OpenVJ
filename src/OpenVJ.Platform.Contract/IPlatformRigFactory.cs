namespace OpenVJ.Platform.Contract;

/// <summary>
/// Composition-root factory the host calls once per viewport, after the native child window exists and has a size.
/// </summary>
public interface IPlatformRigFactory
{
    /// <summary>Creates the rig over <paramref name="childHandle"/>; throws when the GPU stack cannot start.</summary>
    IPlatformRig Create(nint childHandle, int width, int height);
}
