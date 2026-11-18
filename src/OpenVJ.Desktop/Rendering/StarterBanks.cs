using OpenVJ.Control.Banks;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// The eight bank slots of a fresh show (spec §12.3): each is a whole scene, so a pad or a key press swaps the
/// look off air instead of editing the running graph in place. Every bank reads the same capture ids the shell
/// publishes, and the ones that carry modulation declare a shared <see cref="ModSource"/> plus the routes that read
/// it — bank 2 already fans one sine onto two parameters, which is the shape the editor offers.
/// </summary>
internal static class StarterBanks
{
    /// <summary>Bank slot count; the UI grid and <c>CommandKind.SelectBank</c> agree on it.</summary>
    public const int Count = 8;

    /// <summary>[Command] Builds the eight slots in grid order; index 0 is the mockup DAG.</summary>
    public static IReadOnlyList<SceneBank> Create()
    {
        return
        [
            new SceneBank("bank_01", "Основной", SceneRenderer.ReferenceScene),
            Glitch(), Scanlines(), Trails(), Chroma(), PixelSort(), Vhs(), Blend(),
        ];
    }

    /// <summary>
    /// One tempo-locked sine onto two parameters of the same node: the fan-out the owner asked for, visible without
    /// opening an editor.
    /// </summary>
    private static SceneBank Glitch() => new("bank_02", "Глитч", Chain(
        Effect("n_glitch", "fx.block_glitch", new Dictionary<string, ParamValue>
        {
            ["blockSize"] = 40f,
            ["probability"] = 0.35f,
            ["shift"] = 0.2f,
            ["rgbSplit"] = 0.6f,
        })),
        [Lfo("sin_1", LfoShape.Sine, rate: 2.0, tempo: true), Audio("audio_low", band: 1, threshold: 0.15f)],
        [
            Route("sin_1", "n_glitch/probability", depth: 0.35f),
            Route("sin_1", "n_glitch/shift", depth: 0.25f),
            Route("audio_low", "n_glitch/rgbSplit", depth: 0.6f),
        ]);

    private static SceneBank Scanlines() => new("bank_03", "Строб", Chain(
        Effect("n_scan", "fx.scanlines", new Dictionary<string, ParamValue>
        {
            ["frequency"] = 40f,
            ["intensity"] = 0.9f,
            ["roll"] = 0.2f,
        })),
        [Lfo("square_1", LfoShape.Square, rate: 4.0, tempo: true)],
        [Route("square_1", "n_scan/intensity", depth: 0.5f)]);

    private static SceneBank Trails() => new("bank_04", "След", Chain(
        Effect("n_trails", "fx.trails", new Dictionary<string, ParamValue>
        {
            ["decay"] = 0.93f,
            ["zoom"] = 1.01f,
            ["rotate"] = 0.2f,
            ["blend"] = 1f,
        })),
        [Lfo("sin_1", LfoShape.Sine, rate: 0.25, tempo: true)],
        [Route("sin_1", "n_trails/rotate", depth: 0.3f)]);

    /// <summary>Free-running triangle (not tempo-locked): the slow drift a VJ uses under a beat-locked glitch.</summary>
    private static SceneBank Chroma() => new("bank_05", "Хрома", Chain(
        Effect("n_chroma", "fx.chroma_bleed", new Dictionary<string, ParamValue>
        {
            ["amount"] = 0.6f,
            ["softness"] = 0.4f,
            ["thickness"] = 0.5f,
        })),
        [Lfo("tri_1", LfoShape.Triangle, rate: 0.5, tempo: false, title: "Треугольник · свободный")],
        [Route("tri_1", "n_chroma/amount", depth: 0.3f)]);

    private static SceneBank PixelSort() => new("bank_06", "Пиксель", Chain(
        Effect("n_sort", "fx.pixel_sort", new Dictionary<string, ParamValue>
        {
            ["threshold"] = 0.35f,
            ["direction"] = 1f,
            ["maxRun"] = 0.15f,
        })));

    private static SceneBank Vhs() => new("bank_07", "VHS", Chain(
        Effect("n_vhs", "fx.vhs", new Dictionary<string, ParamValue>
        {
            ["jitter"] = 0.5f,
            ["noise"] = 0.35f,
            ["vignette"] = 0.4f,
        })),
        [new ModSource("rnd_1", ModSourceKind.Random, "Случайный · smooth", Random: RandomMode.Smooth,
            RateHz: 0.7, Seed: 11)],
        [Route("rnd_1", "n_vhs/jitter", depth: 0.5f)]);

    /// <summary>Both capture ids into one merge: the mockup's topology with two stylize passes on the branches.</summary>
    private static SceneBank Blend() => new("bank_08", "Сведение", SceneGraph.Create(
        [
            new SceneNode("n_cam1", NodeKind.Source, SceneRenderer.CameraSourceId, true, SceneNode.EmptyParams),
            new SceneNode("n_bg", NodeKind.Source, SceneRenderer.BackgroundCameraSourceId, true, SceneNode.EmptyParams),
            Effect("n_poster", "fx.posterize", new Dictionary<string, ParamValue> { ["levels"] = 5f }),
            Effect("n_halftone", "fx.halftone",
                new Dictionary<string, ParamValue> { ["dotSize"] = 0.5f, ["angle"] = 0.8f, ["frequency"] = 30f }),
            new SceneNode("n_merge", NodeKind.Merge, "core.merge", true, MergeParams(0f, 1f)),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [
            new SceneEdge("n_cam1", "n_poster", 0),
            new SceneEdge("n_bg", "n_halftone", 0),
            new SceneEdge("n_poster", "n_merge", 0),
            new SceneEdge("n_halftone", "n_merge", 1),
            new SceneEdge("n_merge", "n_out", 0),
        ]));

    /// <summary>[Query] camera 1 -> effect -> output, the single-chain shape every simple bank shares.</summary>
    private static SceneGraph Chain(SceneNode effect) => SceneGraph.Create(
        [
            new SceneNode("n_cam1", NodeKind.Source, SceneRenderer.CameraSourceId, true, SceneNode.EmptyParams),
            effect,
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [new SceneEdge("n_cam1", effect.InstanceId, 0), new SceneEdge(effect.InstanceId, "n_out", 0)]);

    private static SceneNode Effect(string instanceId, string effectId, Dictionary<string, ParamValue> parameters)
        => new(instanceId, NodeKind.Effect, effectId, Enabled: true, parameters);

    /// <summary>[Query] Merge defaults: blend mode ordinal (Normal is 0), opacity, input swap.</summary>
    private static Dictionary<string, ParamValue> MergeParams(float blend, float opacity) => new(StringComparer.Ordinal)
    {
        ["blendMode"] = blend,
        ["opacity"] = opacity,
        ["swapInputs"] = 0f,
    };

    private static ModSource Lfo(string id, LfoShape shape, double rate, bool tempo, string? title = null)
        => new(id, ModSourceKind.Lfo, title ?? (shape + (tempo ? " · такт" : string.Empty)), shape, rate, tempo);

    /// <summary>[Query] An audio band with an activation threshold: quiet input leaves the parameter alone.</summary>
    private static ModSource Audio(string id, int band, float threshold)
        => new(id, ModSourceKind.Audio, "Аудио · " + (band + 1), Band: band, Threshold: threshold);

    /// <summary>[Query] One target of a source; every starter route swings symmetrically around the base value.</summary>
    private static ModRoute Route(string sourceId, string targetAddress, float depth)
        => new(sourceId, targetAddress, Depth: depth);
}
