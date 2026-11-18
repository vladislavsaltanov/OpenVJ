namespace OpenVJ.Plugin.Contract;

/// <summary>Opaque GPU texture handle with an O(1) slot index for the backend cache.</summary>
public readonly record struct GpuTextureRef(
    int SlotId,
    nint NativeHandle,
    int Width,
    int Height,
    TexturePixelFormat Format)
{
    public bool IsValid => SlotId > 0 && NativeHandle != 0;
}
