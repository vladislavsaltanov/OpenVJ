using System;
using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>Real CPU-Skia state tests for the private frame-hold capture and rising-edge pulse toggle.</summary>
public sealed class FrameHoldEffectTests
{
    [Fact]
    public void FrameHold_StartsLiveAndPassesThrough()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        byte[] pixels = Render(instance, harness, layout, values, time: 0, release: 0, 255, 0, 0);

        AssertPixel(pixels, 255, 0, 0);
    }

    [Fact]
    public void FrameHold_InitialHighBeforeInitializeStillCaptures()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness, initialize: false);
        FrameContext first = new(FrameIndex: 0, TimeSeconds: 0);
        layout.Resolve(null, in first, values);
        values[layout.IndexOf("release")] = ParamValue.Of(1f);
        instance.SetParams(values);
        instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));

        byte[] captured = Render(instance, harness, layout, values, 0, 1, 0, 255, 0);
        byte[] held = Render(instance, harness, layout, values, 1, 1, 0, 0, 255);

        AssertPixel(captured, 0, 255, 0);
        AssertPixel(held, 0, 255, 0);
    }

    [Fact]
    public void FrameHold_RisingEdgeCapturesCurrentFrameAndHoldsIt()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        Render(instance, harness, layout, values, time: 0, release: 0, 255, 0, 0);
        byte[] captured = Render(instance, harness, layout, values, time: 1, release: 1, 0, 255, 0);
        byte[] held = Render(instance, harness, layout, values, time: 2, release: 1, 0, 0, 255);

        AssertPixel(captured, 0, 255, 0);
        AssertPixel(held, 0, 255, 0);
    }

    [Fact]
    public void FrameHold_SecondRisingEdgeCrossfadesBackToLive()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        Render(instance, harness, layout, values, time: 0, release: 0, 255, 255, 255);
        Render(instance, harness, layout, values, time: 1, release: 1, 0, 255, 0);
        byte[] stillHeld = Render(instance, harness, layout, values, time: 2, release: 0, 255, 255, 0);
        byte[] releaseStart = Render(instance, harness, layout, values, time: 3, release: 1, 255, 255, 255);
        byte[] midpoint = Render(instance, harness, layout, values, time: 3.25, release: 1, 255, 255, 255);
        byte[] complete = Render(instance, harness, layout, values, time: 4, release: 1, 255, 255, 255);

        AssertPixel(stillHeld, 0, 255, 0);
        AssertPixel(releaseStart, 0, 255, 0);
        AssertPixel(midpoint, 127, 255, 127);
        AssertPixel(complete, 255, 255, 255);
    }

    [Fact]
    public void FrameHold_PulseDuringReleaseCapturesANewFrame()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        Render(instance, harness, layout, values, 0, 0, 255, 255, 255);
        Render(instance, harness, layout, values, 1, 1, 0, 255, 0);
        Render(instance, harness, layout, values, 2, 0, 0, 255, 0);
        Render(instance, harness, layout, values, 3, 1, 255, 255, 255);
        Render(instance, harness, layout, values, 3.05, 0, 255, 255, 255);
        byte[] recaptured = Render(instance, harness, layout, values, 3.1, 1, 0, 0, 255);
        byte[] held = Render(instance, harness, layout, values, 4, 1, 255, 255, 0);

        AssertPixel(recaptured, 0, 0, 255);
        AssertPixel(held, 0, 0, 255);
    }

    [Fact]
    public void FrameHold_ReleaseSurvivesTimelineReset()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        Render(instance, harness, layout, values, 1000, 0, 255, 255, 255);
        Render(instance, harness, layout, values, 1001, 1, 0, 255, 0);
        Render(instance, harness, layout, values, 1002, 0, 0, 255, 0);
        Render(instance, harness, layout, values, 1003, 1, 255, 255, 255);
        byte[] reset = Render(instance, harness, layout, values, 0, 1, 255, 255, 255);
        byte[] midpoint = Render(instance, harness, layout, values, 0.25, 1, 255, 255, 255);
        byte[] complete = Render(instance, harness, layout, values, 0.5, 1, 255, 255, 255);

        AssertPixel(reset, 0, 255, 0);
        AssertPixel(midpoint, 127, 255, 127);
        AssertPixel(complete, 255, 255, 255);
    }

    [Fact]
    public void FrameHold_RecaptureReplacesTranslucentFrame()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        Render(instance, harness, layout, values, 0, 0, 255, 0, 0, 128);
        Render(instance, harness, layout, values, 1, 1, 255, 0, 0, 128);
        Render(instance, harness, layout, values, 2, 0, 255, 0, 0, 128);
        Render(instance, harness, layout, values, 3, 1, 255, 0, 0, 128);
        Render(instance, harness, layout, values, 4, 1, 255, 0, 0, 128);
        Render(instance, harness, layout, values, 4.5, 0, 255, 0, 0, 128);
        byte[] recaptured = Render(instance, harness, layout, values, 5, 1, 255, 0, 0, 128);

        AssertPixel(recaptured, 128, 0, 0, 128);
    }

    [Fact]
    public void FrameHold_ResizeAndDisposeReleaseCaptureOnce()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, _, _) = CreateInstance(harness, initialize: false);
        int createdBefore = harness.CreatedTextures.Count;

        instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));
        Assert.Equal(createdBefore + 1, harness.CreatedTextures.Count);
        GpuTextureRef first = harness.CreatedTextures[^1];

        instance.Initialize(new FrameInfo(8, 8, 60, ColorMatrix.Bt709, ColorRange.Full));
        Assert.Equal(createdBefore + 2, harness.CreatedTextures.Count);
        Assert.Contains(first, harness.ReleasedTextures);
        GpuTextureRef second = harness.CreatedTextures[^1];

        instance.Dispose();
        Assert.Contains(second, harness.ReleasedTextures);
        int releasedCount = harness.ReleasedTextures.Count;
        instance.Dispose();
        Assert.Equal(releasedCount, harness.ReleasedTextures.Count);
    }

    [Fact]
    public void FrameHold_InvalidInputOnCaptureClearsOutputWithoutBlit()
    {
        CompilingEffectHost host = new();
        IEffect effect = EffectCatalog.CreateAll(host).Single(candidate => candidate.Id == "fx.frame_hold");
        using IEffectInstance instance = effect.Create(host);
        instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(FrameIndex: 0, TimeSeconds: 0);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("release")] = ParamValue.Of(1f);
        instance.SetParams(values);
        RecordingRenderContext render = new() { ThrowOnInvalidBlit = true };
        GpuTextureRef destination = new(2, 4, 4, TexturePixelFormat.Rgba8);

        instance.Process(in ctx, render, default, destination);

        Assert.Equal(0, render.BlitCount);
        Assert.Equal(1, render.ClearCount);
    }

    [Fact]
    public void FrameHold_SteadyStateDoesNotAllocate()
    {
        CompilingEffectHost host = new();
        IEffect effect = EffectCatalog.CreateAll(host).Single(candidate => candidate.Id == "fx.frame_hold");
        using IEffectInstance instance = effect.Create(host);
        instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(FrameIndex: 0, TimeSeconds: 0);
        layout.Resolve(null, in ctx, values);
        instance.SetParams(values);
        CountingRenderContext render = new();
        GpuTextureRef source = new(1, 4, 4, TexturePixelFormat.Rgba8);
        GpuTextureRef destination = new(2, 4, 4, TexturePixelFormat.Rgba8);
        instance.Process(in ctx, render, source, destination); // warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            instance.Process(in ctx, render, source, destination);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 512, $"100 steady frame-hold frames allocated {allocated} bytes.");
    }

    [Fact]
    public void FrameHold_DoesNotRequestDeckHistory()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        (IEffectInstance instance, ParamLayout layout, ParamValue[] values) = CreateInstance(harness);

        Render(instance, harness, layout, values, time: 0, release: 0, 255, 0, 0);

        Assert.Equal(0, harness.HistoryRequestCount);
    }

    private static (IEffectInstance Instance, ParamLayout Layout, ParamValue[] Values) CreateInstance(
        EffectGoldenTests.CpuSkiaRenderHarness harness, bool initialize = true)
    {
        IEffect effect = EffectCatalog.CreateAll(harness).Single(candidate => candidate.Id == "fx.frame_hold");
        IEffectInstance instance = effect.Create(harness);
        if (initialize)
            instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));
        ParamLayout layout = new(effect.Params);
        return (instance, layout, layout.CreateBuffer());
    }

    private static byte[] Render(IEffectInstance instance, EffectGoldenTests.CpuSkiaRenderHarness harness,
        ParamLayout layout, ParamValue[] values, double time, float release, byte r, byte g, byte b, byte a = 255)
    {
        FrameContext ctx = new(FrameIndex: (int)(time * 60), TimeSeconds: time);
        layout.Resolve(null, in ctx, values);
        values[layout.IndexOf("holdSec")] = ParamValue.Of(0.5f);
        values[layout.IndexOf("release")] = ParamValue.Of(release);
        GpuTextureRef source = harness.CreateSolidSlot(r, g, b, a);
        GpuTextureRef destination = harness.CreateTexture(4, 4, TexturePixelFormat.Rgba8);
        instance.SetParams(values);
        instance.Process(in ctx, harness, source, destination);
        return harness.ReadRgba(destination);
    }

    private static void AssertPixel(byte[] pixels, byte r, byte g, byte b, byte a = 255)
    {
        Assert.True(pixels[0] >= Math.Max(0, r - 2) && pixels[0] <= Math.Min(255, r + 2)
                    && pixels[1] >= Math.Max(0, g - 2) && pixels[1] <= Math.Min(255, g + 2)
                    && pixels[2] >= Math.Max(0, b - 2) && pixels[2] <= Math.Min(255, b + 2)
                    && pixels[3] >= Math.Max(0, a - 2) && pixels[3] <= Math.Min(255, a + 2),
            $"pixel was ({pixels[0]},{pixels[1]},{pixels[2]},{pixels[3]}), expected ({r},{g},{b},{a}).");
    }
}
