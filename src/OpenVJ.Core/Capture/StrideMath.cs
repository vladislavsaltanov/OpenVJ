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

    /// <summary>[Query] Rounds a dimension up to the next 16-pixel macroblock boundary.</summary>
    public static int AlignUp16(int value) => value <= 0 ? 0 : (value + 15) & ~15;

    /// <summary>
    /// [Query] Infers actual NV12 buffer pitch and luma row stride from contiguous buffer size.
    /// Hardware decoders align non-16 frames (e.g. 540x674 -> 544x688) even when MF_MT_DEFAULT_STRIDE reports nominal width.
    /// </summary>
    public static void ResolveNv12Layout(int width, int height, int stride, uint currentLength,
        out int pitch, out int lumaRows)
    {
        pitch = stride;
        lumaRows = height;

        ulong tightBytes = (ulong)stride * (uint)(height + height / 2);
        if (currentLength <= tightBytes)
            return;

        if (stride >= width && currentLength % (uint)stride == 0)
        {
            int totalRows = (int)(currentLength / (uint)stride);
            int candidateLuma = (totalRows * 2) / 3;
            if (candidateLuma >= height && (ulong)stride * (uint)(candidateLuma + candidateLuma / 2) == currentLength)
            {
                lumaRows = candidateLuma;
                return;
            }
        }

        int alignedW = AlignUp16(width);
        int alignedH = AlignUp16(height);
        if ((ulong)alignedW * (uint)(alignedH + alignedH / 2) == currentLength)
        {
            pitch = alignedW;
            lumaRows = alignedH;
        }
    }
}
