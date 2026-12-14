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

            new SkSlEffect("gen.solid", "Solid Color", EffectCategory.Generator, SolidSkSl,
                new EffectParam("color", ParamType.Color, "Color", new ParamValue(0f, 0f, 0f, 1f)),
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

            new SkSlEffect("gen.fbm_noise", "FBM Noise", EffectCategory.Generator, FbmNoiseSkSl,
                new EffectParam("scale", ParamType.Float, "Scale", 5f, 0.5f, 32f, 0.1f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -2f, 2f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -2f, 2f, 0.01f),
                new EffectParam("seed", ParamType.Float, "Seed", 1f, 0f, 100f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 0.5f, 0f, 4f, 0.01f),
                new EffectParam("octaves", ParamType.Float, "Octaves", 4f, 1f, 6f, 1f),
                new EffectParam("lacunarity", ParamType.Float, "Lacunarity", 2f, 1.2f, 4f, 0.05f),
                new EffectParam("gain", ParamType.Float, "Gain", 0.5f, 0.1f, 0.9f, 0.01f),
                new EffectParam("contrast", ParamType.Float, "Contrast", 1f, 0.2f, 3f, 0.01f),
                new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.simple_noise", "Simple Noise", EffectCategory.Generator, SimpleNoiseSkSl,
                new EffectParam("scale", ParamType.Float, "Scale", 8f, 0.5f, 64f, 0.5f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -2f, 2f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -2f, 2f, 0.01f),
                new EffectParam("seed", ParamType.Float, "Seed", 2f, 0f, 100f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 0.5f, 0f, 4f, 0.01f),
                new EffectParam("contrast", ParamType.Float, "Contrast", 1f, 0.2f, 3f, 0.01f),
                new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.voronoi", "Voronoi", EffectCategory.Generator, VoronoiSkSl,
                new EffectParam("scale", ParamType.Float, "Scale", 6f, 1f, 32f, 0.1f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -2f, 2f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -2f, 2f, 0.01f),
                new EffectParam("seed", ParamType.Float, "Seed", 3f, 0f, 100f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 0.5f, 0f, 4f, 0.01f),
                new EffectParam("mode", ParamType.Enum, "Mode", 0, 0f, 2f, 1f, EnumLabels: ["Distance", "Cells", "Edges"]),
                new EffectParam("angleOffset", ParamType.Float, "Angle Offset", 1.5f, 0f, 6.283f, 0.01f),
                new EffectParam("edgeWidth", ParamType.Float, "Edge Width", 0.08f, 0.01f, 0.4f, 0.005f),
                new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.sdf_shape", "SDF Shape", EffectCategory.Generator, SdfShapeSkSl,
                new EffectParam("shape", ParamType.Enum, "Shape", 0, 0f, 4f, 1f, EnumLabels: ["Circle", "Ring", "Rounded Rect", "Polygon", "Star"]),
                new EffectParam("radius", ParamType.Float, "Radius", 0.32f, 0.05f, 0.9f, 0.005f),
                new EffectParam("thickness", ParamType.Float, "Thickness", 0.06f, 0.01f, 0.4f, 0.005f),
                new EffectParam("sides", ParamType.Float, "Sides", 5f, 3f, 12f, 1f),
                new EffectParam("softness", ParamType.Float, "Softness", 0.02f, 0.001f, 0.25f, 0.002f),
                new EffectParam("rotation", ParamType.Float, "Rotation", 0f, -1f, 1f, 0.005f),
                new EffectParam("tile", ParamType.Float, "Tile", 1f, 1f, 8f, 1f),
                new EffectParam("scale", ParamType.Float, "Scale", 1f, 0.2f, 4f, 0.01f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -1f, 1f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -1f, 1f, 0.01f),
                new EffectParam("seed", ParamType.Float, "Seed", 0f, 0f, 100f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 0.5f, 0f, 4f, 0.01f),
                new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Hedron object generator: the same polar field as fx.hedron, shaded standalone on transparency.
            new SkSlEffect("gen.hedron", "Hedron", EffectCategory.Generator, HedronGenSkSl,
                new EffectParam("size", ParamType.Float, "Size", 0.55f, 0.15f, 0.95f, 0.005f),
                new EffectParam("segments", ParamType.Float, "Segments", 12f, 3f, 24f, 1f),
                new EffectParam("rings", ParamType.Float, "Rings", 6f, 1f, 16f, 1f),
                new EffectParam("rate", ParamType.Float, "Rate", 8f, 2f, 24f, 1f),
                new EffectParam("jitter", ParamType.Float, "Jitter", 0.4f, 0f, 1f, 0.01f),
                new EffectParam("chroma", ParamType.Float, "Chroma", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("scale", ParamType.Float, "Scale", 1f, 0.2f, 4f, 0.01f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -1f, 1f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -1f, 1f, 0.01f),
                new EffectParam("seed", ParamType.Float, "Seed", 0f, 0f, 100f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 0.5f, 0f, 4f, 0.01f),
                new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Unity Shader Graph Input/Procedural nodes as generators.
            new SkSlEffect("gen.blackbody", "Blackbody", EffectCategory.Generator, BlackbodySkSl,
                new EffectParam("temperature", ParamType.Float, "Temperature (K)", 6500f, 1000f, 40000f, 50f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("gen.gradient_noise", "Gradient Noise", EffectCategory.Generator, GradientNoiseSkSl,
                new EffectParam("scale", ParamType.Float, "Scale", 8f, 0.5f, 64f, 0.5f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -2f, 2f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -2f, 2f, 0.01f),
                new EffectParam("seed", ParamType.Float, "Seed", 1f, 0f, 100f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 0.5f, 0f, 4f, 0.01f),
                new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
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
                if (float(i) >= oct) break;
                float weight = amp;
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

    private const string FbmNoiseSkSl = """
        uniform shader srcTex;
        uniform float scale;
        uniform float offsetX;
        uniform float offsetY;
        uniform float seed;
        uniform float speed;
        uniform float octaves;
        uniform float lacunarity;
        uniform float gain;
        uniform float contrast;
        uniform float uPhase;
        uniform float2 uResolution;

        float hash31(float3 p) {
            float3 q = fract(p * 0.1031);
            q += dot(q, q.yzx + 33.33);
            return fract((q.x + q.y) * q.z);
        }

        float noise3(float3 x) {
            float3 i = floor(x);
            float3 f = fract(x);
            float3 u = f * f * (3.0 - 2.0 * f);
            float n000 = hash31(i + float3(0.0, 0.0, 0.0));
            float n100 = hash31(i + float3(1.0, 0.0, 0.0));
            float n010 = hash31(i + float3(0.0, 1.0, 0.0));
            float n110 = hash31(i + float3(1.0, 1.0, 0.0));
            float n001 = hash31(i + float3(0.0, 0.0, 1.0));
            float n101 = hash31(i + float3(1.0, 0.0, 1.0));
            float n011 = hash31(i + float3(0.0, 1.0, 1.0));
            float n111 = hash31(i + float3(1.0, 1.0, 1.0));
            float nx00 = mix(n000, n100, u.x);
            float nx10 = mix(n010, n110, u.x);
            float nx01 = mix(n001, n101, u.x);
            float nx11 = mix(n011, n111, u.x);
            float nxy0 = mix(nx00, nx10, u.y);
            float nxy1 = mix(nx01, nx11, u.y);
            return mix(nxy0, nxy1, u.z);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 uv = (p - res * 0.5) / res.y * clamp(scale, 0.5, 32.0) + float2(offsetX, offsetY) + float2(seed * 13.7, seed * 7.3);
            float3 q = float3(uv, uPhase + speed * 0.0);
            float oct = clamp(octaves, 1.0, 6.0);
            float lac = clamp(lacunarity, 1.2, 4.0);
            float g = clamp(gain, 0.1, 0.9);

            float sum = 0.0;
            float amp = 0.5;
            float norm = 0.0;
            for (int i = 0; i < 6; i++) {
                if (float(i) >= oct) break;
                float w = amp;
                sum += noise3(q) * w;
                norm += w;
                q = q * float3(lac, lac, lac * 0.65);
                amp *= g;
            }
            float v = sum / max(norm, 0.0001);
            v = clamp((v - 0.5) * clamp(contrast, 0.2, 3.0) + 0.5, 0.0, 1.0) * srcTick;
            return half4(half3(v), 1.0);
        }
        """;

    private const string SimpleNoiseSkSl = """
        uniform shader srcTex;
        uniform float scale;
        uniform float offsetX;
        uniform float offsetY;
        uniform float seed;
        uniform float speed;
        uniform float contrast;
        uniform float uPhase;
        uniform float2 uResolution;

        float hash31(float3 p) {
            float3 q = fract(p * 0.1031);
            q += dot(q, q.yzx + 33.33);
            return fract((q.x + q.y) * q.z);
        }

        float noise3(float3 x) {
            float3 i = floor(x);
            float3 f = fract(x);
            float3 u = f * f * (3.0 - 2.0 * f);
            float nx00 = mix(hash31(i), hash31(i + float3(1.0, 0.0, 0.0)), u.x);
            float nx10 = mix(hash31(i + float3(0.0, 1.0, 0.0)), hash31(i + float3(1.0, 1.0, 0.0)), u.x);
            float nx01 = mix(hash31(i + float3(0.0, 0.0, 1.0)), hash31(i + float3(1.0, 0.0, 1.0)), u.x);
            float nx11 = mix(hash31(i + float3(0.0, 1.0, 1.0)), hash31(i + float3(1.0, 1.0, 1.0)), u.x);
            return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 uv = (p - res * 0.5) / res.y * clamp(scale, 0.5, 64.0) + float2(offsetX, offsetY) + float2(seed * 11.1, seed * 5.9);
            float v = noise3(float3(uv, uPhase + speed * 0.0));
            v = clamp((v - 0.5) * clamp(contrast, 0.2, 3.0) + 0.5, 0.0, 1.0) * srcTick;
            return half4(half3(v), 1.0);
        }
        """;

    private const string VoronoiSkSl = """
        uniform shader srcTex;
        uniform float scale;
        uniform float offsetX;
        uniform float offsetY;
        uniform float seed;
        uniform float speed;
        uniform float mode;
        uniform float angleOffset;
        uniform float edgeWidth;
        uniform float uPhase;
        uniform float2 uResolution;

        float2 hash22(float2 p) {
            float3 q = fract(float3(p.x, p.y, p.x) * float3(0.1031, 0.1030, 0.0973));
            q += dot(q, q.yzx + 33.33);
            return fract((q.xx + q.yz) * q.zy);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 uv = (p - res * 0.5) / res.y * clamp(scale, 1.0, 32.0) + float2(offsetX, offsetY) + float2(seed * 9.3, seed * 4.1);
            float2 n = floor(uv);
            float2 f = fract(uv);

            float f1 = 8.0;
            float f2 = 8.0;
            float cellVal = 0.0;
            float ang = angleOffset + uPhase + speed * 0.0;

            for (int j = -1; j <= 1; j++) {
                for (int i = -1; i <= 1; i++) {
                    float2 g = float2(float(i), float(j));
                    float2 h = hash22(n + g);
                    float2 pt = g + 0.5 + 0.45 * float2(sin(ang + h.x * 6.2831853), cos(ang + h.y * 6.2831853)) - f;
                    float d = length(pt);
                    if (d < f1) {
                        f2 = f1;
                        f1 = d;
                        cellVal = h.x;
                    } else if (d < f2) {
                        f2 = d;
                    }
                }
            }

            int m = int(floor(mode + 0.5));
            float v = clamp(f1, 0.0, 1.0);
            if (m == 1) v = cellVal;
            else if (m == 2) v = 1.0 - smoothstep(0.0, max(edgeWidth, 0.005), f2 - f1);
            v *= srcTick;
            return half4(half3(v), 1.0);
        }
        """;

    private const string SdfShapeSkSl = """
        uniform shader srcTex;
        uniform float shape;
        uniform float radius;
        uniform float thickness;
        uniform float sides;
        uniform float softness;
        uniform float rotation;
        uniform float tile;
        uniform float scale;
        uniform float offsetX;
        uniform float offsetY;
        uniform float seed;
        uniform float speed;
        uniform float uPhase;
        uniform float2 uResolution;

        float sdRoundedBox(float2 p, float2 b, float r) {
            float2 q = abs(p) - b + r;
            return length(max(q, float2(0.0))) + min(max(q.x, q.y), 0.0) - r;
        }

        float sdNgon(float2 p, float r, float n) {
            float a = atan(p.x, p.y) + 3.14159265;
            float slice = 6.2831853 / max(n, 3.0);
            float d = cos(floor(0.5 + a / slice) * slice - a) * length(p) - r;
            return d;
        }

        float sdStar(float2 p, float r, float n, float inner) {
            float slice = 6.2831853 / max(n, 3.0);
            float halfSlice = slice * 0.5;
            float a = atan(p.x, p.y) + 3.14159265;
            float sector = fract(a / slice) * slice - halfSlice;
            float2 q = float2(abs(sin(sector)), cos(sector)) * length(p);
            float2 outerP = float2(0.0, r);
            float2 innerP = float2(sin(halfSlice), cos(halfSlice)) * (r * inner);
            float2 e = innerP - outerP;
            float2 w = q - outerP;
            float proj = clamp(dot(w, e) / max(dot(e, e), 0.0001), 0.0, 1.0);
            float d = length(w - e * proj);
            float signVal = (w.x * e.y - w.y * e.x) >= 0.0 ? 1.0 : -1.0;
            return d * signVal;
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 uv = (p - res * 0.5) / res.y / max(scale, 0.05) - float2(offsetX, offsetY);
            float tiles = max(floor(tile + 0.5), 1.0);
            if (tiles > 1.5)
                uv = fract((uv + 0.5) * tiles) - 0.5;

            float rot = rotation * 6.2831853 + uPhase + seed * 0.0 + speed * 0.0;
            float cs = cos(rot);
            float sn = sin(rot);
            float2 q = float2(cs * uv.x - sn * uv.y, sn * uv.x + cs * uv.y);

            float r = clamp(radius, 0.02, 0.95);
            int kind = int(floor(shape + 0.5));
            float d = length(q) - r;
            if (kind == 1) d = abs(length(q) - r) - clamp(thickness, 0.005, 0.4);
            else if (kind == 2) d = sdRoundedBox(q, float2(r, r * 0.75), clamp(thickness, 0.005, 0.4) * r);
            else if (kind == 3) d = sdNgon(q, r, floor(clamp(sides, 3.0, 12.0) + 0.5));
            else if (kind == 4) d = sdStar(q, r, floor(clamp(sides, 3.0, 12.0) + 0.5), 0.45);

            float edge = max(softness, 0.001);
            float mask = clamp((1.0 - smoothstep(-edge, edge, d)) * srcTick, 0.0, 1.0);
            return half4(half3(mask), 1.0);
        }
        """;

    /// <summary>
    /// Standalone Hedron object: the shared polar field (<see cref="GlitchEffects.HedronFieldSkSl"/>) shaded
    /// with an iridescent cosine palette, per-channel palette dispersion by radius, groove darkening and an
    /// additive boundary glow, premultiplied over the wired input frame (transparent fallback leaves it on
    /// transparency). Sequencer-quantized phase (from <c>uPhase</c>) steps the rings; sample-and-hold jitter and
    /// per-sector glitch rotations re-roll per tick.
    /// </summary>
    private const string HedronGenSkSl = GlitchEffects.HedronFieldSkSl + """
        uniform shader srcTex;
        uniform float size;
        uniform float segments;
        uniform float rings;
        uniform float rate;
        uniform float jitter;
        uniform float chroma;
        uniform float scale;
        uniform float offsetX;
        uniform float offsetY;
        uniform float seed;
        uniform float speed;
        uniform float uPhase;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 behind = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float2 uv = p / res;
            float2 q0 = ((uv - 0.5) * float2(res.x / res.y, 1.0) * 2.0
                + vec2(offsetX, offsetY)) * clamp(scale, 0.2, 4.0);
            float tickF = (uPhase + speed * 0.0) * clamp(rate, 2.0, 24.0);
            float tick = floor(tickF);
            float stepPhase = tick * 0.125;
            float seg = clamp(segments, 3.0, 24.0);
            float ringN = clamp(rings, 1.0, 16.0);
            vec2 jit = vec2(hash11(tick * 1.37 + seed * 0.37) - 0.5,
                    hash11(tick * 2.11 + 5.0 + seed * 0.37) - 0.5)
                * clamp(jitter, 0.0, 1.0) * 0.05;
            vec2 q = q0 + jit;
            float ang0 = atan(q.y, q.x);
            float sector = floor((ang0 / 6.2831853 + 0.5) * seg);
            float rot = (hash11(sector * 3.17 + tick * 7.31 + seed * 1.7) - 0.5)
                * 0.12 * clamp(jitter, 0.0, 1.0);
            float ca = cos(rot);
            float sa = sin(rot);
            vec2 qg = vec2(q.x * ca - q.y * sa, q.x * sa + q.y * ca);
            float r = length(qg);
            float ang = atan(qg.y, qg.x);
            float h = hedronHeight(qg, seg, ringN, stepPhase);
            float radius = clamp(size, 0.15, 0.95);
            float mask = 1.0 - smoothstep(radius - 0.03, radius, r);
            float palT = ang / 6.2831853 + r * 0.8 + uPhase * 0.03;
            float off = clamp(chroma, 0.0, 1.0) * 0.08;
            vec3 col = vec3(
                hedronPalette(palT + off).r,
                hedronPalette(palT).g,
                hedronPalette(palT - off).b);
            float groove = abs(fract(r * ringN + stepPhase) - 0.5);
            col *= (0.35 + 0.65 * h) * (0.55 + 0.45 * smoothstep(0.0, 0.35, groove));
            float glow = exp(-abs(r - radius) * 26.0);
            float alpha = clamp(mask + glow * 0.45, 0.0, 1.0);
            vec3 premul = col * mask + hedronPalette(palT) * glow * 0.45;
            // Premultiplied source-over the connected input frame.
            float3 outRgb = premul + float3(behind.r, behind.g, behind.b) * (1.0 - alpha);
            float outA = clamp(alpha + float(behind.a) * (1.0 - alpha), 0.0, 1.0);
            return half4(half3(clamp(outRgb, 0.0, 1.0)), half(outA));
        }
        """;

    // Unity Shader Graph Blackbody node: Kelvin temperature to color with the Unity generated-code
    // approximation (clamped to 0..1, full alpha).
    private const string BlackbodySkSl = """
        uniform shader srcTex;
        uniform float temperature;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float t = max(temperature, 1.0);
            float3 color = float3(255.0);
            color.x = 56100000.0 * pow(t, -1.5) + 148.0;
            color.y = 100.04 * log(t) - 623.6;
            if (t > 6500.0) color.y = 35200000.0 * pow(t, -1.5) + 184.0;
            color.z = 194.18 * log(t) - 1448.6;
            color = clamp(color, 0.0, 255.0) / 255.0;
            if (t < 1000.0) color *= t / 1000.0;
            color *= srcTick;
            return half4(half3(color), 1.0);
        }
        """;

    // Unity Shader Graph Gradient Noise node: deterministic 2D Perlin gradient noise (Unity 2021.2+
    // deterministic hash) over UV * Scale, shifted by offsets and animated by uPhase, output 0..1.
    private const string GradientNoiseSkSl = """
        uniform shader srcTex;
        uniform float scale;
        uniform float offsetX;
        uniform float offsetY;
        uniform float seed;
        uniform float speed;
        uniform float uPhase;
        uniform float2 uResolution;

        float mod289(float x) {
            return x - 289.0 * floor(x / 289.0);
        }

        float2 gradientDir(float2 p) {
            p = float2(mod289(p.x), mod289(p.y));
            float x = mod289((34.0 * p.x + 1.0) * p.x) + p.y;
            x = mod289((34.0 * x + 1.0) * x);
            x = (x / 41.0 - floor(x / 41.0)) * 2.0 - 1.0;
            return normalize(float2(x - floor(x + 0.5), abs(x) - 0.5));
        }

        float gradientNoise(float2 p) {
            float2 ip = floor(p);
            float2 fp = p - ip;
            float d00 = dot(gradientDir(ip), fp);
            float d01 = dot(gradientDir(ip + float2(0.0, 1.0)), fp - float2(0.0, 1.0));
            float d10 = dot(gradientDir(ip + float2(1.0, 0.0)), fp - float2(1.0, 0.0));
            float d11 = dot(gradientDir(ip + float2(1.0, 1.0)), fp - float2(1.0, 1.0));
            float2 t = fp * fp * fp * (fp * (fp * 6.0 - 15.0) + 10.0);
            return mix(mix(d00, d01, t.y), mix(d10, d11, t.y), t.x);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float srcTick = 1.0 - max(0.0, -float(srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5)))).a));
            float2 uv = (p / res) * clamp(scale, 0.5, 64.0)
                + float2(offsetX + uPhase + seed * 13.7, offsetY + seed * 7.3);
            float v = clamp(gradientNoise(uv) + 0.5, 0.0, 1.0) * srcTick;
            return half4(half3(v), 1.0);
        }
        """;
}
