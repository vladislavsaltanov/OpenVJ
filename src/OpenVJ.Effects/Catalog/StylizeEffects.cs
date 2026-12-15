using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Stylize pack (spec §7.4): five declaration-only effects. Every pass declares the <c>srcTex</c> child the
/// engine's DrawPass seam binds and the engine-written <c>uResolution</c> uniform used to scale pixel-space
/// controls with the frame.
/// </summary>
public static class StylizeEffects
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
            new SkSlEffect("fx.ascii", "ASCII", EffectCategory.Stylize, AsciiSkSl,
                new EffectParam("cell", ParamType.Float, "Cell Size", 8f, 4f, 24f, 1f),
                new EffectParam("charset", ParamType.Enum, "Charset", 0, 0f, 1f, 1f),
                new EffectParam("colorMode", ParamType.Enum, "Color Mode", 0, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.dither", "Dither", EffectCategory.Stylize, DitherSkSl,
                new EffectParam("bayerLevel", ParamType.Enum, "Bayer Level", 1, 0f, 2f, 1f),
                new EffectParam("paletteSize", ParamType.Float, "Palette Size", 0.5f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.halftone", "Halftone", EffectCategory.Stylize, HalftoneSkSl,
                new EffectParam("dotSize", ParamType.Float, "Dot Size", 0.5f),
                new EffectParam("angle", ParamType.Float, "Angle", 0f),
                new EffectParam("frequency", ParamType.Float, "Frequency", 0.5f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.posterize", "Posterize", EffectCategory.Stylize, PosterizeSkSl,
                new EffectParam("levels", ParamType.Float, "Levels", 6f, 2f, 16f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.kuwahara", "Kuwahara", EffectCategory.Stylize,
                [KuwaharaSectorsSkSl, KuwaharaUpscaleSkSl],
                [
                    new EffectParam("radius", ParamType.Float, "Radius", 2f, 1f, 4f, 1f),
                    new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                ],
                2),

            new SkSlEffect("fx.edge_detect", "Edge Detect", EffectCategory.Stylize, EdgeDetectSkSl,
                new EffectParam("strength", ParamType.Float, "Strength", 1.5f, 0f, 5f, 0.05f),
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.08f, 0f, 0.8f, 0.01f),
                new EffectParam("edgeColor", ParamType.Color, "Edge Color", new ParamValue(1f, 1f, 1f, 1f)),
                new EffectParam("overlay", ParamType.Float, "Source Mix", 0f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.invert_threshold", "Invert & Threshold", EffectCategory.Stylize, InvertThresholdSkSl,
                new EffectParam("invert", ParamType.Float, "Invert", 1f, 0f, 1f, 0.01f),
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("softness", ParamType.Float, "Softness", 0.1f, 0f, 1f, 0.01f),
                new EffectParam("thresholdMix", ParamType.Float, "Threshold Mix", 0f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.invert", "Invert", EffectCategory.Stylize, InvertSkSl,
                new EffectParam("invert", ParamType.Float, "Invert", 1f, 0f, 1f, 0.01f),
                new EffectParam("invertAlpha", ParamType.Toggle, "Invert Alpha", true, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.grain", "Grain", EffectCategory.Stylize, GrainSkSl,
                new EffectParam("mode", ParamType.Enum, "Mode", 0, 0f, 1f, 1f, EnumLabels: ["Cinematic", "Regular"]),
                new EffectParam("amount", ParamType.Float, "Amount", 0.3f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
        ];
    }

    // Film/video grain in two modes: Cinematic (soft two-scale monochrome grain held on a 24 fps cadence,
    // strongest in midtones) and Regular (crisp per-pixel uniform white grain at 60 Hz). Both work on straight
    // RGB, preserve source alpha and leave transparent pixels empty.
    private const string GrainSkSl = """
        uniform shader srcTex;
        uniform float mode;
        uniform float amount;
        uniform float uTime;
        uniform float2 uResolution;

        float hash21(float2 p) {
            float3 q = fract(float3(p.x, p.y, p.x) * float3(0.1031, 0.1030, 0.0973));
            q += dot(q, q.yzx + 33.33);
            return fract((q.x + q.y) * q.z);
        }

        float valueNoise(float2 p) {
            float2 cell = floor(p);
            float2 f = fract(p);
            float2 w = f * f * (3.0 - 2.0 * f);
            float a = hash21(cell);
            float b = hash21(cell + float2(1.1043, 0.1031));
            float c = hash21(cell + float2(0.1031, 1.1043));
            float d = hash21(cell + float2(1.1043, 1.1043));
            return mix(mix(a, b, w.x), mix(c, d, w.x), w.y);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 c = srcTex.eval(q);
            float a = clamp(float(c.a), 0.0, 1.0);
            if (a <= 0.0001) return half4(0.0);
            float3 rgb = float3(c.rgb) / a;
            float amt = clamp(amount, 0.0, 1.0);
            float grain = 0.0;
            if (mode < 0.5) {
                float tick = floor(uTime * 24.0);
                float soft = valueNoise(p * 0.7 + float2(tick * 13.7, tick * 7.3));
                float fine = hash21(floor(p) + float2(tick * 17.3, tick * 9.1));
                float luma = dot(rgb, float3(0.299, 0.587, 0.114));
                float mid = 1.0 - abs(2.0 * luma - 1.0);
                float weight = 0.35 + 0.65 * mid;
                grain = ((soft * 0.6 + fine * 0.4) - 0.5) * 2.0 * amt * 0.24 * weight;
            } else {
                float tick = floor(uTime * 60.0);
                float n = hash21(floor(p) + float2(tick * 17.3, tick * 9.1)) - 0.5;
                grain = n * 2.0 * amt * 0.3;
            }
            float3 outRgb = clamp(rgb + grain, 0.0, 1.0);
            return half4(half3(outRgb * a), half(a));
        }
        """;

    /// <summary>
    /// 3x5 dot-matrix glyphs. The spec's <c>glyphAtlas</c> child cannot be bound through the srcTex-only pass
    /// seam, so the glyph is procedural: the cell luma picks which dots of the matrix light up.
    /// </summary>
    private const string AsciiSkSl = """
        uniform shader srcTex;
        uniform float cell;
        uniform float charset;
        uniform float colorMode;
        uniform float2 uResolution;

        float luma(half4 c) {
            return dot(float3(c.r, c.g, c.b), float3(0.299, 0.587, 0.114));
        }

        half4 main(float2 p) {
            float size = clamp(cell, 4.0, 24.0) * (uResolution.y / 720.0);
            float2 coord = floor(p / size);
            float2 local = fract(p / size);
            half4 c = srcTex.eval((coord + 0.5) * size);
            float l = luma(c);
            float2 dotGrid = floor(local * float2(3.0, 5.0));
            float index = dotGrid.y * 3.0 + dotGrid.x;
            // charset rotates the dot pattern, so the same luma picks a different glyph per cell.
            float seed = fract(sin(index * 12.9898 + (coord.x + coord.y) * 78.233) * 43758.5453);
            float glyph = step(seed + clamp(charset, 0.0, 1.0) * 0.35, l * 1.4);
            float3 ink = mix(float3(0.92), float3(c.r * 1.4, c.g * 1.4, c.b * 1.4), step(0.5, colorMode));
            float3 lit = clamp(ink * glyph, 0.0, 1.0);
            return half4(half3(lit.r, lit.g, lit.b), c.a);
        }
        """;

    /// <summary>Ordered Bayer dither (2x2 / 4x4 / 8x8 by <c>bayerLevel</c> enum 0..2) plus palette quantisation.</summary>
    private const string DitherSkSl = """
        uniform shader srcTex;
        uniform float bayerLevel;
        uniform float paletteSize;
        uniform float2 uResolution;

        float bayer2(float2 a) {
            float2 f = floor(a);
            return fract(f.x * 0.5 + f.y * f.y * 0.75);
        }

        float bayer4(float2 a) {
            return bayer2(a * 0.5) * 0.25 + bayer2(a);
        }

        float bayer8(float2 a) {
            return bayer4(a * 0.5) * 0.25 + bayer4(a);
        }

        half4 main(float2 p) {
            // Fold to an 8 px tile first: raw pixel coordinates lose fract precision at 700+ (matrix degrades).
            float2 tile = p - floor(p / 8.0) * 8.0;
            // bayerLevel enum: 0 = 2x2, 1 = 4x4, 2 = 8x8.
            float threshold = mix(bayer2(tile), bayer4(tile), step(0.5, bayerLevel));
            threshold = mix(threshold, bayer8(tile), step(1.5, bayerLevel));
            // Nearest integer palette steps 2..16 across the full [0..1] range.
            float levels = floor(clamp(paletteSize, 0.0, 1.0) * 14.0 + 0.5) + 2.0;
            half4 c = srcTex.eval(p);
            float3 rgb = floor(float3(c.r, c.g, c.b) * levels + threshold) / levels;
            float3 clamped = clamp(rgb, 0.0, 1.0);
            return half4(half3(clamped.r, clamped.g, clamped.b), c.a);
        }
        """;

    /// <summary>Rotated dot grid; the dot radius follows the inverted luma (ink coverage).</summary>
    private const string HalftoneSkSl = """
        uniform shader srcTex;
        uniform float dotSize;
        uniform float angle;
        uniform float frequency;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float a = clamp(angle, 0.0, 1.0) * 6.2831853;
            float cs = cos(a);
            float sn = sin(a);
            // Rotate about the frame centre and size the lattice from the frame height: the dot pitch is the
            // same fraction of the picture at any resolution.
            float2 q = p - uResolution * 0.5;
            float2 r = float2(q.x * cs - q.y * sn, q.x * sn + q.y * cs);
            float cells = mix(12.0, 64.0, clamp(frequency, 0.0, 1.0));
            float2 local = fract(r / (uResolution.y / cells)) - 0.5;
            half4 c = srcTex.eval(p);
            float l = dot(float3(c.r, c.g, c.b), float3(0.299, 0.587, 0.114));
            float radius = sqrt(clamp(1.0 - l, 0.0, 1.0)) * (0.25 + 0.65 * clamp(dotSize, 0.0, 1.0));
            float coverage = 1.0 - smoothstep(radius - 0.08, radius + 0.08, length(local));
            float3 ink = mix(float3(1.0), clamp(float3(c.r * 1.6, c.g * 1.6, c.b * 1.6), 0.0, 1.0), coverage) * c.a;
            return half4(half3(ink.r, ink.g, ink.b), c.a);
        }
        """;

    /// <summary>Channel quantisation into <c>levels</c> bands.</summary>
    private const string PosterizeSkSl = """
        uniform shader srcTex;
        uniform float levels;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float steps = max(levels, 2.0);
            half4 c = srcTex.eval(p);
            float3 rgb = floor(float3(c.r, c.g, c.b) * steps + 0.5) / steps;
            float3 clamped = clamp(rgb, 0.0, 1.0);
            return half4(half3(clamped.r, clamped.g, clamped.b), c.a);
        }
        """;

    /// <summary>
    /// Pass 1: four sector windows, lowest-variance mean wins. The destination is half-res, so source
    /// coordinates and the sector radius both double (keeps the iGPU budget of spec §7.4).
    /// </summary>
    private const string KuwaharaSectorsSkSl = """
        uniform shader srcTex;
        uniform float radius;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 centre = p * 2.0;
            float r = clamp(radius, 1.0, 4.0) * 2.0 * (uResolution.y / 720.0);
            half4 seed = srcTex.eval(centre);
            float3 best = float3(seed.r, seed.g, seed.b);
            float bestVariance = 1000000.0;
            for (int s = 0; s < 4; s++) {
                // Quadrant order: (-1,-1), (1,-1), (-1,1), (1,1).
                float sx = float(s) - 2.0 * floor(float(s) * 0.5);
                float sy = floor(float(s) * 0.5);
                float2 dir = float2(sx * 2.0 - 1.0, sy * 2.0 - 1.0);
                float3 sum = float3(0.0);
                float3 sumSq = float3(0.0);
                for (int i = 0; i < 8; i++) {
                    float a = float(i) * 0.7853982;
                    float2 offset = float2(cos(a), sin(a)) * r;
                    half4 tap = srcTex.eval(centre + dir * r + offset);
                    float3 rgb = float3(tap.r, tap.g, tap.b);
                    sum += rgb;
                    sumSq += rgb * rgb;
                }
                float3 mean = sum / 8.0;
                float3 variance = sumSq / 8.0 - mean * mean;
                float score = variance.r + variance.g + variance.b;
                if (score < bestVariance) {
                    bestVariance = score;
                    best = mean;
                }
            }
            return half4(half3(best.r, best.g, best.b), seed.a);
        }
        """;

    /// <summary>Pass 2: radius-weighted 5-tap upscale of the half-res intermediate.</summary>
    private const string KuwaharaUpscaleSkSl = """
        uniform shader srcTex;
        uniform float radius;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 q = p * 0.5;
            float r = clamp(radius, 1.0, 4.0) * 0.35 * (uResolution.y / 720.0);
            half4 c = srcTex.eval(q);
            half4 sum = c + srcTex.eval(q + float2(r, 0.0)) + srcTex.eval(q - float2(r, 0.0))
                + srcTex.eval(q + float2(0.0, r)) + srcTex.eval(q - float2(0.0, r));
            float3 rgb = float3(sum.r, sum.g, sum.b) * 0.2;
            return half4(half3(rgb.r, rgb.g, rgb.b), c.a);
        }
        """;

    /// <summary>3x3 Sobel contour filter over BT.709 luminance with clamped neighbor reads and Porter-Duff over mix.</summary>
    private const string EdgeDetectSkSl = """
        uniform shader srcTex;
        uniform float strength;
        uniform float threshold;
        uniform half4 edgeColor;
        uniform float overlay;
        uniform float2 uResolution;

        float sampleLuma(float2 pos, float2 minCoord, float2 maxCoord) {
            half4 s = srcTex.eval(clamp(pos, minCoord, maxCoord));
            float a = float(s.a);
            if (a <= 0.0001)
                return 0.0;
            float3 rgb = clamp(float3(s.r, s.g, s.b) / a, 0.0, 1.0);
            return dot(rgb, float3(0.299, 0.587, 0.114)) * a;
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float stepPx = max(res.y / 360.0, 0.5);

            float tl = sampleLuma(p + float2(-stepPx, -stepPx), minCoord, maxCoord);
            float tc = sampleLuma(p + float2(0.0, -stepPx), minCoord, maxCoord);
            float tr = sampleLuma(p + float2(stepPx, -stepPx), minCoord, maxCoord);
            float ml = sampleLuma(p + float2(-stepPx, 0.0), minCoord, maxCoord);
            float mr = sampleLuma(p + float2(stepPx, 0.0), minCoord, maxCoord);
            float bl = sampleLuma(p + float2(-stepPx, stepPx), minCoord, maxCoord);
            float bc = sampleLuma(p + float2(0.0, stepPx), minCoord, maxCoord);
            float br = sampleLuma(p + float2(stepPx, stepPx), minCoord, maxCoord);

            float gx = (tr + 2.0 * mr + br) - (tl + 2.0 * ml + bl);
            float gy = (bl + 2.0 * bc + br) - (tl + 2.0 * tc + tr);
            float mag = sqrt(gx * gx + gy * gy) * clamp(strength, 0.0, 5.0);
            float th = clamp(threshold, 0.0, 0.8);
            float edgeIntensity = smoothstep(th, th + 0.1, mag);

            float4 ec = clamp(float4(edgeColor), 0.0, 1.0);
            float edgeAlpha = clamp(edgeIntensity * ec.a, 0.0, 1.0);
            float3 edgePremul = ec.rgb * edgeAlpha;

            half4 c = srcTex.eval(clamp(p, minCoord, maxCoord));
            float ov = clamp(overlay, 0.0, 1.0);
            float3 bgRgb = float3(c.r, c.g, c.b) * ov;
            float bgA = float(c.a) * ov;

            // Premultiplied Porter-Duff over preserves RGB <= A even for semi-transparent edges/backgrounds.
            float outA = clamp(edgeAlpha + bgA * (1.0 - edgeAlpha), 0.0, 1.0);
            float3 outRgb = clamp(edgePremul + bgRgb * (1.0 - edgeAlpha), 0.0, outA);
            return half4(half3(outRgb.r, outRgb.g, outRgb.b), half(outA));
        }
        """;

    /// <summary>Premultiplied-safe channel invert and soft luminance threshold.</summary>
    private const string InvertThresholdSkSl = """
        uniform shader srcTex;
        uniform float invert;
        uniform float threshold;
        uniform float softness;
        uniform float thresholdMix;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            if (a <= 0.0001)
                return half4(0.0);

            float3 straight = clamp(float3(c.r, c.g, c.b) / a, 0.0, 1.0);
            float luma = dot(straight, float3(0.299, 0.587, 0.114));
            float th = clamp(threshold, 0.0, 1.0);
            float s = max(softness, 0.001) * 0.5;
            float tMask = smoothstep(th - s, th + s, luma);
            float3 rgb = mix(straight, float3(tMask), clamp(thresholdMix, 0.0, 1.0));
            float3 outRgb = mix(rgb, 1.0 - rgb, clamp(invert, 0.0, 1.0));
            return half4(half3(clamp(outRgb, 0.0, 1.0) * a), c.a);
        }
        """;

    /// <summary>
    /// Standalone color flip: every channel value v becomes 1-v (0 becomes 1, 1 becomes 0). The source alpha
    /// is taken before any multiplication: with <c>invertAlpha</c> the premultiplied values flip directly
    /// (1-rgb) and alpha rises to opaque with the invert amount, so transparent black (a=0, the usual
    /// generator/kaleidoscope background) flips to opaque white and semi-transparent merge output flips at
    /// full range with no dimming; flipping premultiplied values (instead of unpremultiplying) keeps alpha
    /// edges smooth — dividing by tiny alpha would amplify 8-bit noise into a speckled outline. Without
    /// <c>invertAlpha</c> the flipped straight color is re-premultiplied and the source alpha carried
    /// through for strict premul consumers downstream.
    /// </summary>
    private const string InvertSkSl = """
        uniform shader srcTex;
        uniform float invert;
        uniform float invertAlpha;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 straight = a > 0.0001
                ? clamp(float3(c.r, c.g, c.b) / a, 0.0, 1.0)
                : float3(c.r, c.g, c.b);
            float amt = clamp(invert, 0.0, 1.0);
            float3 flipped = mix(straight, 1.0 - straight, amt);
            float3 direct = mix(float3(c.r, c.g, c.b), 1.0 - float3(c.r, c.g, c.b), amt);
            float keep = step(0.5, invertAlpha);
            float3 rgb = mix(flipped * a, direct, keep);
            return half4(rgb, mix(a, 1.0, keep * amt));
        }
        """;
}
