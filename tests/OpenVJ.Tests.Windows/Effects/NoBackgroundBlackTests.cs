using System.Linq;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// No-background rule (zero-depth fix): an effect chain with no source/generator feeding it must render
/// transparent black, never let effects invent artifacts from an empty input. Generators still render on their own,
/// and a bypassed generator does not count as a picture.
/// </summary>
public sealed class NoBackgroundBlackTests
{
    private const int Width = 64;
    private const int Height = 64;

    [Fact]
    public void EffectsOnlyChainWithoutSource_RendersTransparentBlack()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GraphScheduler scheduler = CreateScheduler(harness);

        scheduler.Apply(SceneGraph.Create(
            [
                Node("inv", "fx.invert"),
                Node("contour", "fx.contour_glitch"),
                Output(),
            ],
            [new SceneEdge("inv", "contour", 0), new SceneEdge("contour", "out", 0)]));

        byte[] pixels = ExecuteFrame(harness, scheduler, frame: 12, time: 0.5);
        AssertAllBlack(pixels);
    }

    [Fact]
    public void SingleArtifactEffectWithoutSource_RendersTransparentBlack()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GraphScheduler scheduler = CreateScheduler(harness);

        scheduler.Apply(SceneGraph.Create(
            [Node("contour", "fx.contour_glitch"), Output()],
            [new SceneEdge("contour", "out", 0)]));

        AssertAllBlack(ExecuteFrame(harness, scheduler, frame: 12, time: 0.5));
        AssertAllBlack(ExecuteFrame(harness, scheduler, frame: 48, time: 2.0));
    }

    [Fact]
    public void GeneratorWithoutSource_StillRenders_AndFeedsDownstreamEffects()
    {
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(Width, Height);
        GraphScheduler scheduler = CreateScheduler(harness);

        scheduler.Apply(SceneGraph.Create(
            [
                new SceneNode("solid", NodeKind.Effect, "gen.solid", true, new System.Collections.Generic.Dictionary<string, ParamValue>
                {
                    ["color"] = new ParamValue(1f, 1f, 1f, 1f),
                }),
                Node("contour", "fx.contour_glitch"),
                Output(),
            ],
            [new SceneEdge("solid", "contour", 0), new SceneEdge("contour", "out", 0)]));

        byte[] pixels = ExecuteFrame(harness, scheduler, frame: 12, time: 0.5);
        int nonZero = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 200 && pixels[i + 3] > 200)
                nonZero++;
        }
        Assert.True(nonZero > 0, "A generator-backed chain must keep rendering, not be blacked out.");
    }

    private static SceneNode Node(string id, string effectId)
        => new(id, NodeKind.Effect, effectId, true, SceneNode.EmptyParams);

    private static SceneNode Output()
        => new("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams);

    private static GraphScheduler CreateScheduler(EffectGoldenTests.CpuSkiaRenderHarness harness)
    {
        EffectRegistry registry = new();
        foreach (IEffect fx in EffectCatalog.CreateAll(harness))
            registry.Register(fx);
        return new GraphScheduler(new SceneCompiler(registry, harness));
    }

    private static byte[] ExecuteFrame(EffectGoldenTests.CpuSkiaRenderHarness harness,
        GraphScheduler scheduler, long frame, double time)
    {
        GpuTextureRef output = scheduler.Execute(new FrameContext(frame, time), harness, EmptySources.Instance,
            Width, Height);
        Assert.True(output.IsValid);
        return harness.ReadRgba(output);
    }

    private static void AssertAllBlack(byte[] rgba)
    {
        for (int i = 0; i < rgba.Length; i++)
            Assert.True(rgba[i] == 0, $"Expected transparent black output, byte {i} was {rgba[i]}.");
    }

    private sealed class EmptySources : ISourceFrameProvider
    {
        public static readonly EmptySources Instance = new();

        public bool TryGetSource(string sourceId, out GpuTextureRef texture)
        {
            texture = default;
            return false;
        }
    }
}
