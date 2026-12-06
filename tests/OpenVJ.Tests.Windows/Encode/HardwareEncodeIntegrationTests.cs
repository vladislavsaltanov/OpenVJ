using System.Buffers.Binary;
using OpenVJ.Platform.Contract;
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
/// variable because CI runners have no D3D12 GPU/encoder. The second proof feeds 4 s of PCM through the same take
/// and reads the AAC track back with the MP4 probe.
/// </summary>
[Collection("HardwareGpu")]
public sealed class HardwareEncodeIntegrationTests
{
    private const int Width = 1280, Height = 720;
    private const int Fps = 30;
    private const int Frames = 120;
    private const int SampleRate = 48_000;

    // 20 ms of stereo 16-bit PCM at 48 kHz: 960 frames * 4 bytes = 3840 bytes; 200 chunks = 4 s.
    private const int AudioChunkBytes = SampleRate / 50 * 4;
    private const int AudioChunks = 200;
    private const long AudioChunkHns = 200_000;

    [Fact]
    public void HardwareEncoder_WritesMp4()
    {
        if (!Enabled())
            return;

        string path = Path.Combine(Path.GetTempPath(), "openvj-hw-encode-test.mp4");
        H264HardwareEncoder encoder = RunTake(path, audio: null);

        Assert.Null(encoder.FinalizeFailure);
        Assert.True(File.Exists(path), $"missing {path}");
        Assert.True(new FileInfo(path).Length > 0, $"empty {path}");
        Assert.True(encoder.FramesWritten > 0, "no frames written");
        Console.WriteLine($"[hw-encode] {encoder.FramesWritten} frames, dropped={encoder.FramesDropped} -> {path} ({new FileInfo(path).Length} bytes)");
    }

    [Fact]
    public void HardwareEncoder_WithAudio_WritesAacTrack()
    {
        if (!Enabled())
            return;

        string path = Path.Combine(Path.GetTempPath(), "openvj-hw-encode-audio-test.mp4");
        H264HardwareEncoder encoder = RunTake(path, AudioTrackOptions.Default);

        Assert.Null(encoder.FinalizeFailure);
        Assert.True(encoder.FramesWritten > 0, "no frames written");
        Assert.True(encoder.AudioSamplesWritten > 0,
            $"the hardware muxer accepted no PCM; audio configuration: {encoder.AudioConfigurationFailure ?? "none"}"
            + $", chunks lost: {encoder.AudioChunksLost}");

        (bool HasVideo, bool HasAudio, double VideoSeconds, double AudioSeconds) probe = MfMp4Probe.Probe(path);
        Console.WriteLine(
            $"[hw-encode] audio take: {encoder.FramesWritten} frames, dropped={encoder.FramesDropped}, "
            + $"audio={encoder.AudioSamplesWritten} chunks -> {path} ({new FileInfo(path).Length} bytes)");
        Console.WriteLine(
            $"[hw-encode] probe: video={probe.HasVideo} {probe.VideoSeconds:F4}s, audio={probe.HasAudio} {probe.AudioSeconds:F4}s");

        Assert.True(probe.HasVideo, "the MP4 carries no video stream");
        Assert.True(probe.HasAudio,
            $"the MP4 carries no audio stream; audio configuration: {encoder.AudioConfigurationFailure ?? "none"}");
        Assert.InRange(probe.AudioSeconds, 4d - 1d / Fps, 4d + 1d / Fps);
    }

    [Fact]
    public void HardwareEncoder_SlotExhaustionAndAbort_ProduceZeroMutexErrors()
    {
        if (!Enabled())
            return;

        string path = Path.Combine(Path.GetTempPath(), "openvj-hw-encode-mutex-test.mp4");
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

        H264HardwareEncoder? encoder = H264HardwareEncoder.TryCreate(
            adapter.NativePointer, device11.NativePointer, path, Width, Height, Fps, 12_000_000, null, out string? reason);
        Assert.True(encoder is not null, $"hardware encoder unavailable: {reason}");

        try
        {
            List<int> acquired = [];
            for (int i = 0; i < 8; i++)
            {
                Assert.True(encoder!.TryAcquireTarget(out int slot, out ID3D11Texture2D target));
                sourceContext.CopyResource(target, source);
                acquired.Add(slot);
            }

            // 9th acquire while all 8 slots are held must return false cleanly without touching ReleaseSync.
            Assert.False(encoder!.TryAcquireTarget(out _, out _));

            // Abort first 4, double-abort one (must be a no-op), submit the remaining 4, and submit an unowned slot.
            for (int i = 0; i < 4; i++)
                encoder.AbortTarget(acquired[i]);
            encoder.AbortTarget(acquired[0]);
            encoder.Submit(acquired[0], 0); // unowned slot: must not throw DXGI_ERROR_INVALID_CALL

            for (int i = 4; i < 8; i++)
                encoder.Submit(acquired[i], (i - 4) * 333_333L);

            encoder.Stop();
            Assert.Null(encoder.FirstFailure);
            Assert.Null(encoder.FinalizeFailure);
            Assert.Equal(0, encoder.WriteFailures);
        }
        finally
        {
            encoder!.Dispose();
        }
    }

    private static bool Enabled()
        => OperatingSystem.IsWindows()
            && (Environment.GetEnvironmentVariable("OPENVJ_HW_ENCODE_TEST") == "1"
                || Environment.GetEnvironmentVariable("OPENVJ_REQUIRE_HW_GPU") == "1");

    // Runs one take on the 11on12 render stack and stops the encoder before the devices it reads from go away.
    private static H264HardwareEncoder RunTake(string path, AudioTrackOptions? audio)
    {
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

        H264HardwareEncoder? createdEncoder = H264HardwareEncoder.TryCreate(
            adapter.NativePointer, device11.NativePointer, path, Width, Height, Fps, 12_000_000, audio, out string? reason);
        Assert.True(createdEncoder is not null, $"hardware encoder unavailable: {reason}");
        H264HardwareEncoder encoder = createdEncoder!;
        try
        {
            Feed(encoder, sourceContext, source, audio);
        }
        finally
        {
            encoder.Dispose(); // Stop must run while the 11on12 devices it reads still exist.
        }

        return encoder;
    }

    private static void Feed(H264HardwareEncoder encoder, ID3D11DeviceContext context,
        ID3D11Texture2D source, AudioTrackOptions? audio)
    {
        byte[]? pcm = audio is null ? null : CreatePcm(audio.Value);
        int audioChunk = 0;
        for (int frame = 0; frame < Frames; frame++)
        {
            long timestampHns = frame * 333_333L;

            // The live record sink feeds audio up to the frame's presentation time before submitting the frame.
            while (pcm is not null && audioChunk < AudioChunks && audioChunk * AudioChunkHns <= timestampHns)
            {
                encoder.SubmitAudio(pcm.AsSpan(audioChunk * AudioChunkBytes, AudioChunkBytes), audioChunk * AudioChunkHns);
                audioChunk++;
            }

            if (!encoder.TryAcquireTarget(out int slot, out ID3D11Texture2D target))
                continue;
            context.CopyResource(target, source);
            context.Flush();
            encoder.Submit(slot, timestampHns);
        }

        // The tail of the PCM is queued after the last frame; Stop must still flush it into the muxer.
        while (pcm is not null && audioChunk < AudioChunks)
        {
            encoder.SubmitAudio(pcm.AsSpan(audioChunk * AudioChunkBytes, AudioChunkBytes), audioChunk * AudioChunkHns);
            audioChunk++;
        }
    }

    private static byte[] CreatePcm(AudioTrackOptions audio)
    {
        byte[] pcm = new byte[AudioChunks * AudioChunkBytes];
        for (int frame = 0; frame < pcm.Length / audio.BlockAlign; frame++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * 440 * frame / audio.SampleRate) * 8_192);
            for (int channel = 0; channel < audio.Channels; channel++)
                BinaryPrimitives.WriteInt16LittleEndian(
                    pcm.AsSpan(frame * audio.BlockAlign + channel * 2), value);
        }

        return pcm;
    }
}
