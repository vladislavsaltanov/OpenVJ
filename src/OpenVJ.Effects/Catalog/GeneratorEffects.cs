using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Background generator pack (spec §7.4): four declaration-only SkSL generators. <c>gen.plasma</c> keeps its
/// hand-written <see cref="GenPlasmaEffect"/>; these four go through <see cref="SkSlEffect"/>, so param ranges,
/// the uniform layout and the packing all come from the declaration, including the engine-written frame size.
/// </summary>
public static class GeneratorEffects
{
    /// <summary>
    /// [Query] Declarations only: SkSL compiles when a node is instantiated (<see cref="SkSlEffect.Create"/>),
    /// never here — the host parameter is the catalog's uniform factory shape.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
        [
            new SkSlEffect("gen.noise", "Noise", EffectCategory.Generator, NoiseSkSl,
                new EffectParam("scale", ParamType.Float, "Scale", 8f, 1f, 32f, 1f),
                new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f),
                new EffectParam("octaves", ParamType.Float, "Octaves", 4f, 1f, 6f, 1f),
                new EffectParam("palette", ParamType.Float, "Palette", 0.5f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.gradient", "Gradient", EffectCategory.Generator, GradientSkSl,
                new EffectParam("type", ParamType.Enum, "Type", 0, 0f, 2f, 1f),
                new EffectParam("stops", ParamType.Float, "Stops", 3f, 2f, 4f, 1f),
                new EffectParam("animate", ParamType.Float, "Animate", 0.5f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // path is an asset slot: Texture params own no uniform, so the shader sticks to the placeholder.
            new SkSlEffect("gen.image", "Image", EffectCategory.Generator, ImageSkSl,
                new EffectParam("path", ParamType.Texture, "Image", 0f),
                new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f),
                new EffectParam("parallax", ParamType.Float, "Parallax", 0.25f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
            {
                IsVisible = false, // shortcut: no asset decoder yet; keep the declaration for old presets
            },

            new SkSlEffect("gen.video_loop", "Video Loop", EffectCategory.Generator, VideoLoopSkSl,
                new EffectParam("path", ParamType.Texture, "Video", 0f),
                new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f),
                new EffectParam("seekLoop", ParamType.Toggle, "Loop", true, 0f, 1f, 1f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
            {
                IsVisible = false, // shortcut: no asset decoder yet; keep the declaration for old presets
            },
        ];
    }

    /// <summary>
    /// FBM over value noise (spec prefers it to simplex on iGPUs): <c>octaves</c> gates how many of the six
    /// hard-coded octaves contribute, <c>palette</c> rotates a cosine ramp.
    /// </summary>
    private const string NoiseSkSl = """
        uniform shader srcTex;
        uniform float scale;
        uniform float speed;
        uniform float octaves;
        uniform float palette;
        uniform float uTime;
        uniform float2 uResolution;

        float hash21(float2 p) {
            // Precision-safe hash: fract(sin(x)) loses every bit of detail on drivers that reduce large
            // arguments coarsely, which collapses the whole field to one colour.
            float3 q = fract(float3(p.x, p.y, p.x) * 0.1031);
            q += dot(q, q.yzx + 33.33);
            return fract((q.x + q.y) * q.z);
        }

        float valueNoise(float2 p) {
            float2 cell = floor(p);
            float2 f = fract(p);
            float2 w = f * f * (3.0 - 2.0 * f);
            float a = hash21(cell);
            float b = hash21(cell + float2(1.0, 0.0));
            float c = hash21(cell + float2(0.0, 1.0));
            float d = hash21(cell + float2(1.0, 1.0));
            return mix(mix(a, b, w.x), mix(c, d, w.x), w.y);
        }

        half4 main(float2 p) {
            // A generator ignores the incoming frame, but the srcTex child stays *referenced*: the pass seam
            // binds it unconditionally and a program that never samples it loses the slot. A real unorm alpha
            // is never negative, so srcTick is exactly 1 and the frame is generated, not mixed.
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(p).a));
            float t = uTime * clamp(speed, 0.0, 4.0);
            float oct = clamp(octaves, 1.0, 6.0);
            float2 q = (p / uResolution) * float2(uResolution.x / uResolution.y, 1.0)
                * clamp(scale, 1.0, 32.0) + float2(t * 0.35, t * 0.21);
            float sum = 0.0;
            float amp = 0.5;
            float norm = 0.0;
            for (int i = 0; i < 6; i++) {
                // The gate zeroes every octave past the declared count instead of breaking the loop: SkSL wants
                // a constant loop bound, so the cut-off lives in the weight.
                float weight = step(float(i) + 0.5, oct) * amp;
                sum = sum + valueNoise(q) * weight;
                norm = norm + weight;
                q = q * 2.03;
                amp = amp * 0.5;
            }
            float v = sum / max(norm, 0.0001);
            float phase = clamp(palette, 0.0, 1.0) * 6.2831853;
            float3 rgb = float3(
                0.5 + 0.45 * sin(v * 6.2831853 + phase),
                0.5 + 0.45 * sin(v * 6.2831853 + 2.0944 + phase),
                0.5 + 0.45 * sin(v * 6.2831853 + 4.1888 + phase));
            return half4(half3(rgb.r * srcTick, rgb.g * srcTick, rgb.b * srcTick), 1.0);
        }
        """;

    /// <summary>
    /// Animated ramp with 2..4 stops; <c>type</c> picks linear, radial or conic geometry. Linear and conic mirror
    /// the ramp instead of wrapping it: a sawtooth seam reads as a hard 1→0 flash once <c>animate</c> sweeps it.
    /// </summary>
    private const string GradientSkSl = """
        uniform shader srcTex;
        uniform float type;
        uniform float stops;
        uniform float animate;
        uniform float uTime;
        uniform float2 uResolution;

        float3 stopColor(float i) {
            float k = i - floor(i / 4.0) * 4.0;
            if (k < 0.5) {
                return float3(0.09, 0.16, 0.52);
            }
            if (k < 1.5) {
                return float3(0.86, 0.24, 0.44);
            }
            if (k < 2.5) {
                return float3(0.98, 0.84, 0.32);
            }
            return float3(0.12, 0.78, 0.72);
        }

        half4 main(float2 p) {
            // See NoiseSkSl: srcTex is sampled only so the child survives compilation, weight exactly 1.
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(p).a));
            float2 uv = p / uResolution;
            float2 c = uv - 0.5;
            c.x *= uResolution.x / uResolution.y;
            float a = uTime * clamp(animate, 0.0, 1.0) * 0.4;
            float t = 0.0;
            if (type < 0.5) {
                // abs() folds the sawtooth into a triangle: no 1->0 edge to snap the eye while animating.
                t = abs(fract(uv.x * cos(a) + uv.y * sin(a) + a * 0.1) * 2.0 - 1.0);
            } else if (type < 1.5) {
                t = clamp(length(c) * (1.6 + a), 0.0, 1.0);
            } else {
                t = abs(fract(atan(c.y, c.x) / 6.2831853 + 0.5 + a) * 2.0 - 1.0);
            }
            // The stop count sets how many ramp segments the coordinate spans: fewer stops, wider bands.
            float s = clamp(stops, 2.0, 4.0);
            float pos = clamp(t, 0.0, 1.0) * (s - 1.0);
            float index = floor(pos);
            float3 rgb = mix(stopColor(index), stopColor(index + 1.0), pos - index);
            return half4(half3(rgb.r * srcTick, rgb.g * srcTick, rgb.b * srcTick), 1.0);
        }
        """;

    /// <summary>
    /// Still-image slot. No asset is decoded in this slice, so the shader draws the aspect plate that
    /// <c>fit</c> implies plus a checker that drifts with <c>parallax</c> and <c>uTime</c>.
    /// </summary>
    private const string ImageSkSl = """
        uniform shader srcTex;
        uniform float fit;
        uniform float parallax;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            // See NoiseSkSl: srcTex is sampled only so the child survives compilation, weight exactly 1.
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(p).a));
            float2 uv = p / uResolution;
            // fit: 0 = cover (16:9 plate fills the frame), 1 = contain (4:3 plate), 2 = stretch.
            float2 plate = float2(1.0, 1.0);
            if (fit < 0.5) {
                plate = float2(16.0 / 9.0, 1.0);
            } else if (fit < 1.5) {
                plate = float2(4.0 / 3.0, 1.0);
            }
            // parallax drifts the plate; phase 3 feeds the mask centroid in, uTime stands in until then.
            float drift = parallax * 0.12 * sin(uTime * 0.8);
            float2 q = (uv - 0.5) / plate + float2(0.5 + drift, 0.5 + parallax * 0.05);
            float checker = fract((floor(q.x * 8.0) + floor(q.y * 8.0)) * 0.5) * 2.0;
            float3 rgb = mix(float3(0.10, 0.12, 0.16), float3(0.22, 0.26, 0.33), checker);
            rgb = mix(rgb, float3(0.16, 0.36, 0.62), clamp(q.y, 0.0, 1.0) * 0.6);
            // A soft dark border marks the plate edge, so a missing asset reads as "image slot empty".
            float inside = smoothstep(0.0, 0.03, 0.5 - abs(q.x - 0.5)) * smoothstep(0.0, 0.03, 0.5 - abs(q.y - 0.5));
            rgb = rgb * mix(0.25, 1.0, inside);
            // ponytail: phase 2 decodes `path` into a texture here; the checker keeps the chain rendering.
            return half4(half3(rgb.r * srcTick, rgb.g * srcTick, rgb.b * srcTick), 1.0);
        }
        """;

    /// <summary>
    /// Video-loop slot. Without a decoder the shader plays a synthetic clip: sprocket bars, a colour ramp and a
    /// playhead, with <c>seekLoop</c> choosing wrap-around or hold-last-frame.
    /// </summary>
    private const string VideoLoopSkSl = """
        uniform shader srcTex;
        uniform float speed;
        uniform float seekLoop;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            // See NoiseSkSl: srcTex is sampled only so the child survives compilation, weight exactly 1.
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(p).a));
            float2 uv = p / uResolution;
            float t = uTime * clamp(speed, 0.0, 4.0) * 0.25;
            // seekLoop: 1 wraps forever (loop), 0 runs once and holds the last frame (one-shot).
            float phase = mix(min(t, 1.0), fract(t), clamp(seekLoop, 0.0, 1.0));
            float3 rgb = float3(0.10 + 0.55 * phase, 0.12 + 0.45 * fract(phase * 3.0), 0.40 - 0.25 * phase);
            float bar = step(0.94, fract(uv.y * 14.0 + phase));
            float playhead = 1.0 - smoothstep(0.0, 0.015, abs(uv.x - phase));
            rgb = mix(rgb, float3(0.90), bar * 0.35);
            rgb = mix(rgb, float3(0.98, 0.86, 0.24), playhead);
            // ponytail: phase 2 replaces this placeholder with the decoder-owned texture of `path`.
            return half4(half3(rgb.r * srcTick, rgb.g * srcTick, rgb.b * srcTick), 1.0);
        }
        """;
}
