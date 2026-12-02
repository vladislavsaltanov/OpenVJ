namespace OpenVJ.Plugin.Contract;

/// <summary>Opaque GPU texture handle with an O(1) slot index for the backend cache. No native pointer may reach a plugin.</summary>
public readonly record struct GpuTextureRef(
    int SlotId,
    int Width,
    int Height,
    TexturePixelFormat Format)
{
    public bool IsValid => SlotId > 0;
}
