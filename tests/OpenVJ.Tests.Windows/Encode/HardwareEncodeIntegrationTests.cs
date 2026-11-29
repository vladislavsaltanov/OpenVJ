using OpenVJ.Platform.Win.Encode;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using ID3D12Device = Vortice.Direct3D12.ID3D12Device;
using ID3D12CommandQueue = Vortice.Direct3D12.ID3D12CommandQueue;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// Manual proof for the P1-04 zero-copy path: renders a BGRA source on an 11on12 device, hands it to the hardware
/// H.264 encoder through the keyed-mutex shared surface, and asserts an MP4 lands on disk. Gated by an environment
/// variable because CI runners have no D3D12 GPU/encoder; the recording itself is verified by ffprobe manually.
/// </summary>
public sealed class HardwareEncodeIntegrationTests
{
    [Fact]
    public void HardwareEncoder_WritesMp4()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("OPENVJ_HW_ENCODE_TEST") != "1")
            return;

        const int Width = 1280, Height = 720;
        string path = Path.Combine(Path.GetTempPath(), "openvj-hw-encode-test.mp4");
        if (File.Exists(path))
            File.Delete(path);

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        factory.EnumAdapters1(0, out IDXGIAdapter1 adapter);
        using IDXGIAdapter1 adapterHandle = adapter;
        using ID3D12Device device12 = Vortice.Direct3D12.D3D12.D3D12CreateDevice<ID3D12Device>(
            adapter, FeatureLevel.Level_11_0);
        using ID3D12CommandQueue queue = device12.CreateCommandQueue(
            new Vortice.Direct3D12.CommandQueueDescription(Vortice.Direct3D12.CommandListType.Direct));

        FeatureLevel[] levels = [FeatureLevel.Level_11_0];
        IUnknown[] queues = [queue];
        Result created = Vortice.Direct3D11on12.Apis.D3D11On12CreateDevice(
            device12, DeviceCreationFlags.BgraSupport, levels, queues, 0,
            out ID3D11Device device11, out ID3D11DeviceContext context11, out _);
        Assert.True(created.Success, $"11on12 device: {created}");

        using ID3D11Device sourceDevice = device11;
        using ID3D11DeviceContext sourceContext = context11;

        using ID3D11Texture2D source = sourceDevice.CreateTexture2D(new Texture2DDescription(
            Format.B8G8R8A8_UNorm, Width, Height, 1, 1, BindFlags.RenderTarget,
            ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));

        using ID3D11RenderTargetView rtv = sourceDevice.CreateRenderTargetView(source);
        sourceContext.ClearRenderTargetView(rtv, new Vortice.Mathematics.Color4(0.2f, 0.4f, 0.8f, 1f));

        H264HardwareEncoder? encoder = H264HardwareEncoder.TryCreate(
            adapter.NativePointer, device11.NativePointer, path, Width, Height, 30, 12_000_000, out string? reason);
        Assert.True(encoder is not null, $"hardware encoder unavailable: {reason}");
        try
        {
            for (int frame = 0; frame < 120; frame++)
            {
                if (!encoder.TryAcquireTarget(out int slot, out ID3D11Texture2D target))
                    continue;
                sourceContext.CopyResource(target, source);
                encoder.Submit(slot, frame * 333_333L);
            }
        }
        finally
        {
            encoder.Dispose();
        }

        Assert.Null(encoder.FinalizeFailure);
        Assert.True(File.Exists(path), $"missing {path}");
        Assert.True(new FileInfo(path).Length > 0, $"empty {path}");
        Assert.True(encoder.FramesWritten > 0, $"no frames written ({reason})");
        Console.WriteLine($"[hw-encode] {encoder.FramesWritten} frames, dropped={encoder.FramesDropped} -> {path} ({new FileInfo(path).Length} bytes)");
    }
}
