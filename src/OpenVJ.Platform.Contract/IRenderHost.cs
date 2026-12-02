namespace OpenVJ.Platform.Contract;

/// <summary>
/// Presentation surface the render loop drives: size, visibility and resize, with no swapchain type.
/// A platform host (the Windows DXGI swapchain today, an MTKView-sized surface later) implements it.
/// </summary>
public interface IRenderHost
{
    int Width { get; }

    int Height { get; }

    bool IsOccluded { get; }

    bool CheckOccluded();

    void Resize(int width, int height);
}
