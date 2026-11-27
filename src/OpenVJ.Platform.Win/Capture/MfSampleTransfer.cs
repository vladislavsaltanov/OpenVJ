using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using OpenVJ.Core.Capture;
using Vortice.Direct3D11;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// The Media Foundation sample -> capture pool seam shared by every MF source (camera and file decode):
/// a sample's DXGI media buffer resolves to the D3D11 NV12 texture the GPU already wrote into, and that
/// texture is box-copied into a pool entry on the 11 context. No pixel data crosses the CPU boundary
/// (invariant 2); nothing here allocates and no failure escapes as anything but false or an exception the
/// source decides about.
/// </summary>
internal static class MfSampleTransfer
{
    // IIDs the CsWin32 surface does not carry as symbols: IID_IDXGIBuffer and IID_ID3D11Texture2D
    // (midl-hosted GUIDs, stable since Vista).
    private static readonly Guid DxgiBufferId = new("e7174cfa-1c9e-48b1-898a-6b0cf3e2f3ce");
    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    /// <summary>
    /// [Query] Resolves the sample's DXGI buffer to its D3D11 texture; false when the sample carries no D3D11
    /// buffer at all, which is a dropped frame and never an error. Ownership of the returned wrapper passes to
    /// the caller, which must dispose it.
    /// </summary>
    public static bool TryResolveTexture(IMFSample sample, [NotNullWhen(true)] out ID3D11Texture2D? texture)
    {
        texture = null;

        IMFMediaBuffer buffer;
        try
        {
            // CsWin32 void-returning methods throw on failure: a missing buffer is a dropped frame.
            sample.GetBufferByIndex(0, out buffer);
        }
        catch (COMException)
        {
            return false;
        }

        try
        {
            return TryResolveBuffer(buffer, out texture);
        }
        finally
        {
            ReleaseCom(buffer);
        }
    }

    /// <summary>
    /// [Command] Copies one NV12 texture into a fresh pool entry and converts it to RGBA. Newest-wins: a saturated
    /// pool returns false instead of stalling the producer, and a failed write returns the entry unpublished.
    /// </summary>
    public static bool PublishTexture(D3D11On12Bridge bridge, ID3D11Texture2D texture)
    {
        int entry = bridge.PublishEntry();
        if (entry == FramePool.NoEntry)
            return false; // the renderer holds every entry: newest-wins drop instead of a stall

        try
        {
            bridge.BeginD3D11(entry);
            bridge.CopyPlanesFrom(texture, entry);
            bridge.ConvertToRgba(entry);
            bridge.EndD3D11(entry);
            return true;
        }
        catch
        {
            bridge.AbandonEntry(entry);
            throw;
        }
    }

    /// <summary>
    /// [Query] Publishes one NV12 sample that Media Foundation decoded into system memory: the fallback for a source
    /// reader that delivers no D3D11 buffers (see <see cref="D3D11On12Bridge.UploadEntry"/>). The row pitch comes from
    /// the negotiated media type because a YUV buffer's own Lock does not report one. False keeps the sample a
    /// dropped frame and never an error.
    /// </summary>
    public static unsafe bool TryPublishSystemMemory(D3D11On12Bridge bridge, IMFSample sample, int stride)
    {
        if (stride < bridge.Width || stride > bridge.Width * 2)
            return false; // a pitch this far off means the negotiated geometry is not what the pool expects

        IMFMediaBuffer buffer;
        try
        {
            sample.GetBufferByIndex(0, out buffer);
        }
        catch (COMException)
        {
            return false;
        }

        try
        {
            byte* luma = null;
            uint currentLength = 0;
            buffer.Lock(&luma, null, &currentLength);
            try
            {
                if (luma == null)
                    return false;

                StrideMath.ResolveNv12Layout(bridge.Width, bridge.Height, stride, currentLength, out int pitch, out int lumaRows);
                ulong requiredBytes = (ulong)pitch * (uint)(lumaRows + bridge.Height / 2);
                if (currentLength < requiredBytes)
                    return false;

                return PublishSystemPlanes(bridge, luma, (uint)pitch, luma + (long)pitch * lumaRows);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            ReleaseCom(buffer);
        }
    }

    private static unsafe bool PublishSystemPlanes(D3D11On12Bridge bridge, byte* luma, uint pitch, byte* chroma)
    {
        int entry = bridge.PublishEntry();
        if (entry == FramePool.NoEntry)
            return false; // the renderer holds every entry: newest-wins drop instead of a stall

        try
        {
            // Same order as a camera frame: claim, upload both planes while the entry is acquired, run the
            // hardware NV12 -> RGBA conversion, publish.
            bridge.BeginD3D11(entry);
            bridge.UploadEntry(entry, (nint)luma, pitch, (nint)chroma, pitch);
            bridge.ConvertToRgba(entry);
            bridge.EndD3D11(entry);
            return true;
        }
        catch
        {
            bridge.AbandonEntry(entry);
            throw;
        }
    }

    // [Query] One buffer deep: QueryInterface to IMFDXGIBuffer, then the hand-declared GetResource slot.
    private static bool TryResolveBuffer(IMFMediaBuffer buffer, out ID3D11Texture2D? texture)
    {
        texture = null;

        nint bufferPointer = Marshal.GetIUnknownForObject(buffer);
        try
        {
            Guid dxgiBufferId = DxgiBufferId;
            if (Marshal.QueryInterface(bufferPointer, in dxgiBufferId, out nint dxgiBuffer) != 0 || dxgiBuffer == 0)
                return false;

            try
            {
                return TryResolveResource(dxgiBuffer, out texture);
            }
            finally
            {
                Marshal.Release(dxgiBuffer);
            }
        }
        finally
        {
            Marshal.Release(bufferPointer);
        }
    }

    // [Query] Slot 3 of IMFDXGIBuffer is GetResource in mfobjects.idl order; the returned pointer is the
    // QueryInterface reference itself, so the Vortice wrapper adopts it without an extra AddRef.
    private static bool TryResolveResource(nint dxgiBuffer, out ID3D11Texture2D? texture)
    {
        texture = null;

        nint texturePointer = GetDxgiResource(dxgiBuffer, Texture2DId);
        if (texturePointer == 0)
            return false;

        texture = new ID3D11Texture2D(texturePointer);
        return true;
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }

    // Manual vtable call for the single IMFDXGIBuffer slot the frame path needs. A negative HRESULT surfaces
    // as a zero handle, so the caller keeps its boolean contract instead of catching.
    private static unsafe nint GetDxgiResource(nint buffer, Guid iid)
    {
        nint result = 0;
        nint* vtable = *(nint**)buffer;
        var getResource = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[3];
        return getResource(buffer, &iid, &result) < 0 ? 0 : result;
    }
}
