namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// The camera's negotiated native NV12 mode differs from the capture bridge geometry (probe and real reader
/// disagreed). The rig rebuilds the bridge once for this size instead of silently cropping or dropping the camera.
/// </summary>
internal sealed class CameraModeMismatchException : Exception
{
    public CameraModeMismatchException(int width, int height)
        : base($"Camera negotiated NV12 mode {width}x{height} does not match the capture pool.")
    {
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }
}
