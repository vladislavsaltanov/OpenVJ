namespace OpenVJ.Core.Capture;

/// <summary>NV12 plane index inside one frame; the value is the D3D11/D3D12 subresource index.</summary>
public enum Nv12Plane
{
    Luma = 0,
    Chroma = 1,
}

/// <summary>Copy box in plane texels: left/top inclusive, right/bottom exclusive.</summary>
public readonly record struct PlaneBox(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// NV12 plane geometry and copy boxes (step-3 §3). GPUs pad rows (RowPitch &gt; width) and cameras deliver
/// buffers larger than the negotiated frame, so every plane copy is box-limited to the tight plane and
/// padding never reaches the sampled texture. Pure: no GPU types, no allocation, unit-tested headlessly.
/// </summary>
public static class StrideMath
{
    public const int LumaSubresource = (int)Nv12Plane.Luma;

    public const int ChromaSubresource = (int)Nv12Plane.Chroma;

    /// <summary>[Query] Subresource index of a plane inside an NV12 texture.</summary>
    public static int Subresource(Nv12Plane plane) => (int)plane;

    /// <summary>[Query] Plane size in plane texels; chroma is half-rate on both axes.</summary>
    public static (int Width, int Height) PlaneExtent(int frameWidth, int frameHeight, Nv12Plane plane)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
            return (0, 0);

        return plane == Nv12Plane.Luma ? (frameWidth, frameHeight) : (frameWidth / 2, frameHeight / 2);
    }

    /// <summary>
    /// [Query] Box that copies the overlapping part of a source plane into a target plane, both already in
    /// plane texels. Absorbs <c>stride != width</c>: anything past the tight target stays out of the copy.
    /// </summary>
    public static PlaneBox IntersectBox(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        int right = Math.Min(Math.Max(sourceWidth, 0), Math.Max(targetWidth, 0));
        int bottom = Math.Min(Math.Max(sourceHeight, 0), Math.Max(targetHeight, 0));

        return right <= 0 || bottom <= 0 ? new PlaneBox(0, 0, 0, 0) : new PlaneBox(0, 0, right, bottom);
    }

    /// <summary>[Query] Bytes one unpadded row of a plane occupies.</summary>
    public static int TightRowPitch(int planeWidthTexels, int bytesPerTexel)
        => Math.Max(planeWidthTexels, 0) * Math.Max(bytesPerTexel, 1);

    /// <summary>[Query] True when a mapped surface pads its rows, i.e. rows must be copied individually.</summary>
    public static bool HasRowPadding(int planeWidthTexels, int bytesPerTexel, long mappedRowPitch)
        => mappedRowPitch > TightRowPitch(planeWidthTexels, bytesPerTexel);
}
