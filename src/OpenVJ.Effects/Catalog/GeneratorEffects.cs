using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Background generator pack (spec §7.4): declaration-only SkSL generators. <c>gen.plasma</c> keeps its
/// hand-written <see cref="GenPlasmaEffect"/>; these go through <see cref="SkSlEffect"/>, so param ranges,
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

            new SkSlEffect("gen.solid", "Solid", EffectCategory.Generator, SolidSkSl,
                new EffectParam("color", ParamType.Color, "Color", new ParamValue(0.18f, 0.42f, 0.85f, 1f)),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.checker", "Checker", EffectCategory.Generator, CheckerSkSl,
                new EffectParam("cells", ParamType.Float, "Cells", 8f, 2f, 64f, 1f),
                new EffectParam("colorA", ParamType.Color, "Color A", new ParamValue(0.92f, 0.92f, 0.94f, 1f)),
                new EffectParam("colorB", ParamType.Color, "Color B", new ParamValue(0.12f, 0.14f, 0.18f, 1f)),
                new EffectParam("speed", ParamType.Float, "Speed", 0f, 0f, 4f),
                new EffectParam("angle", ParamType.Float, "Angle", 0f, -0.5f, 0.5f, 0.005f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.grid", "Grid", EffectCategory.Generator, GridSkSl,
                new EffectParam("cells", ParamType.Float, "Cells", 12f, 2f, 64f, 1f),
                new EffectParam("thickness", ParamType.Float, "Thickness", 0.08f, 0.01f, 0.5f, 0.01f),
                new EffectParam("lineColor", ParamType.Color, "Line Color", new ParamValue(0.20f, 0.90f, 0.95f, 1f)),
                new EffectParam("bgColor", ParamType.Color, "Background", new ParamValue(0.04f, 0.05f, 0.08f, 1f)),
                new EffectParam("softness", ParamType.Float, "Softness", 0.02f, 0f, 0.25f),
                new EffectParam("speed", ParamType.Float, "Speed", 0f, 0f, 4f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.image", "Image", EffectCategory.Generator, ImageSkSl,
                new EffectParam("path", ParamType.Texture, "Image", 0f),
                new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f),
                new EffectParam("parallax", ParamType.Float, "Parallax", 0.25f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam("uAssetSize", ParamType.Vec2, "Asset Size", default(ParamValue), 0f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.video_loop", "Video Loop", EffectCategory.Generator, VideoLoopSkSl,
                new EffectParam("path", ParamType.Texture, "Video", 0f),
                new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f),
                new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f),
                new EffectParam("seekLoop", ParamType.Toggle, "Loop", true, 0f, 1f, 1f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam("uAssetSize", ParamType.Vec2, "Asset Size", default(ParamValue), 0f, 16384f, 1f, AutoDriven: true)),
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
    /// Image slot: samples the GPU-resident RGBA asset bound to <c>srcTex</c> with Cover / Contain / Stretch framing
    /// when <c>uAssetSize</c> is positive, and renders the diagnostic plate placeholder when no asset is loaded.
    /// </summary>
    private const string ImageSkSl = """
        uniform shader srcTex;
        uniform float fit;
        uniform float parallax;
        uniform float uTime;
        uniform float2 uResolution;
        uniform float2 uAssetSize;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            if (uAssetSize.x > 0.5 && uAssetSize.y > 0.5) {
                float frameAspect = res.x / res.y;
                float assetAspect = uAssetSize.x / max(uAssetSize.y, 1.0);
                float2 auv = uv;
                if (fit < 0.5) {
                    if (assetAspect > frameAspect) {
                        auv = float2(0.5 + (uv.x - 0.5) * (frameAspect / assetAspect), uv.y);
                    } else {
                        auv = float2(uv.x, 0.5 + (uv.y - 0.5) * (assetAspect / frameAspect));
                    }
                    auv.x = clamp(auv.x + parallax * 0.03 * sin(uTime * 0.8), 0.0, 1.0);
                } else if (fit < 1.5) {
                    if (assetAspect > frameAspect) {
                        auv = float2(uv.x, 0.5 + (uv.y - 0.5) * (assetAspect / frameAspect));
                    } else {
                        auv = float2(0.5 + (uv.x - 0.5) * (frameAspect / assetAspect), uv.y);
                    }
                    if (auv.x < 0.0 || auv.x > 1.0 || auv.y < 0.0 || auv.y > 1.0) {
                        return half4(0.0);
                    }
                }
                float2 samplePos = clamp(auv * uAssetSize, float2(0.5), max(uAssetSize - 0.5, float2(0.5)));
                half4 s = srcTex.eval(samplePos);
                float a = clamp(float(s.a), 0.0, 1.0);
                float3 rgb = clamp(float3(s.r, s.g, s.b), 0.0, a);
                return half4(half3(rgb), half(a));
            }

            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(float2(0.5)).a));
            float2 plate = float2(1.0, 1.0);
            if (fit < 0.5) {
                plate = float2(16.0 / 9.0, 1.0);
            } else if (fit < 1.5) {
                plate = float2(4.0 / 3.0, 1.0);
            }
            float drift = parallax * 0.12 * sin(uTime * 0.8);
            float2 q = (uv - 0.5) / plate + float2(0.5 + drift, 0.5 + parallax * 0.05);
            float checker = fract((floor(q.x * 8.0) + floor(q.y * 8.0)) * 0.5) * 2.0;
            float3 prgb = mix(float3(0.10, 0.12, 0.16), float3(0.22, 0.26, 0.33), checker);
            prgb = mix(prgb, float3(0.16, 0.36, 0.62), clamp(q.y, 0.0, 1.0) * 0.6);
            float inside = smoothstep(0.0, 0.03, 0.5 - abs(q.x - 0.5)) * smoothstep(0.0, 0.03, 0.5 - abs(q.y - 0.5));
            prgb = prgb * mix(0.25, 1.0, inside);
            return half4(half3(prgb.r * srcTick, prgb.g * srcTick, prgb.b * srcTick), 1.0);
        }
        """;

    /// <summary>
    /// Video-loop slot: samples the decoded GPU frame bound to <c>srcTex</c> with Cover / Contain / Stretch framing
    /// when <c>uAssetSize</c> is positive, and falls back to the sprocket/playhead placeholder before load completes.
    /// </summary>
    private const string VideoLoopSkSl = """
        uniform shader srcTex;
        uniform float fit;
        uniform float speed;
        uniform float seekLoop;
        uniform float uTime;
        uniform float2 uResolution;
        uniform float2 uAssetSize;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            if (uAssetSize.x > 0.5 && uAssetSize.y > 0.5) {
                float frameAspect = res.x / res.y;
                float assetAspect = uAssetSize.x / max(uAssetSize.y, 1.0);
                float2 auv = uv;
                if (fit < 0.5) {
                    if (assetAspect > frameAspect) {
                        auv = float2(0.5 + (uv.x - 0.5) * (frameAspect / assetAspect), uv.y);
                    } else {
                        auv = float2(uv.x, 0.5 + (uv.y - 0.5) * (assetAspect / frameAspect));
                    }
                } else if (fit < 1.5) {
                    if (assetAspect > frameAspect) {
                        auv = float2(uv.x, 0.5 + (uv.y - 0.5) * (assetAspect / frameAspect));
                    } else {
                        auv = float2(0.5 + (uv.x - 0.5) * (frameAspect / assetAspect), uv.y);
                    }
                    if (auv.x < 0.0 || auv.x > 1.0 || auv.y < 0.0 || auv.y > 1.0) {
                        return half4(0.0);
                    }
                }
                float2 samplePos = clamp(auv * uAssetSize, float2(0.5), max(uAssetSize - 0.5, float2(0.5)));
                half4 s = srcTex.eval(samplePos);
                float a = clamp(float(s.a), 0.0, 1.0);
                float3 rgb = clamp(float3(s.r, s.g, s.b), 0.0, a);
                return half4(half3(rgb), half(a));
            }

            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(float2(0.5)).a));
            float t = uTime * clamp(speed, 0.0, 4.0) * 0.25;
            float phase = mix(min(t, 1.0), fract(t), clamp(seekLoop, 0.0, 1.0));
            float3 prgb = float3(0.10 + 0.55 * phase, 0.12 + 0.45 * fract(phase * 3.0), 0.40 - 0.25 * phase);
            float bar = step(0.94, fract(uv.y * 14.0 + phase));
            float playhead = 1.0 - smoothstep(0.0, 0.015, abs(uv.x - phase));
            prgb = mix(prgb, float3(0.90), bar * 0.35);
            prgb = mix(prgb, float3(0.98, 0.86, 0.24), playhead);
            return half4(half3(prgb.r * srcTick, prgb.g * srcTick, prgb.b * srcTick), 1.0);
        }
        """;

    /// <summary>Constant premultiplied fill; static so golden and key tests get an exact solid canvas.</summary>
    private const string SolidSkSl = """
        uniform shader srcTex;
        uniform half4 color;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float a = clamp(float(color.a) * srcTick, 0.0, 1.0);
            float3 rgb = clamp(float3(color.r, color.g, color.b), 0.0, 1.0) * a;
            return half4(half3(rgb.r, rgb.g, rgb.b), half(a));
        }
        """;

    /// <summary>Aspect-correct rotated checkerboard; static by default (speed = 0) for deterministic goldens.</summary>
    private const string CheckerSkSl = """
        uniform shader srcTex;
        uniform float cells;
        uniform half4 colorA;
        uniform half4 colorB;
        uniform float speed;
        uniform float angle;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 q = (p - res * 0.5) / res.y;
            float a = angle * 6.2831853;
            float cs = cos(a);
            float sn = sin(a);
            float2 r = float2(q.x * cs - q.y * sn, q.x * sn + q.y * cs);
            float2 grid = r * max(floor(cells + 0.5), 2.0) + float2(uTime * clamp(speed, 0.0, 4.0), 0.0);
            float2 idx = floor(grid + 0.0001);
            float parity = abs(fract((idx.x + idx.y) * 0.5) * 2.0 - 1.0);
            float4 ca = clamp(float4(colorA), 0.0, 1.0);
            float4 cb = clamp(float4(colorB), 0.0, 1.0);
            float4 chosen = mix(cb, ca, step(0.5, parity));
            float outA = clamp(chosen.a * srcTick, 0.0, 1.0);
            float3 outRgb = chosen.rgb * outA;
            return half4(half3(outRgb.r, outRgb.g, outRgb.b), half(outA));
        }
        """;

    /// <summary>Aspect-correct grid in normalized cell units; softness clamped above zero to avoid smoothstep UB.</summary>
    private const string GridSkSl = """
        uniform shader srcTex;
        uniform float cells;
        uniform float thickness;
        uniform half4 lineColor;
        uniform half4 bgColor;
        uniform float softness;
        uniform float speed;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 q = (p - res * 0.5) / res.y * max(floor(cells + 0.5), 2.0)
                + float2(uTime * clamp(speed, 0.0, 4.0), 0.0);
            float2 f = abs(fract(q) - 0.5);
            float distToLine = min(0.5 - f.x, 0.5 - f.y);
            float halfWidth = clamp(thickness, 0.01, 0.5) * 0.5;
            float feather = max(softness, 0.001) * 0.5;
            float lineMask = 1.0 - smoothstep(max(halfWidth - feather, 0.0), halfWidth + feather, distToLine);
            float4 bg = clamp(float4(bgColor), 0.0, 1.0);
            float4 fg = clamp(float4(lineColor), 0.0, 1.0);
            float3 bgPremul = bg.rgb * bg.a;
            float3 fgPremul = fg.rgb * fg.a;
            float outA = clamp(mix(bg.a, fg.a, lineMask) * srcTick, 0.0, 1.0);
            float3 outRgb = clamp(mix(bgPremul, fgPremul, lineMask) * srcTick, 0.0, outA);
            return half4(half3(outRgb.r, outRgb.g, outRgb.b), half(outA));
        }
        """;
}
