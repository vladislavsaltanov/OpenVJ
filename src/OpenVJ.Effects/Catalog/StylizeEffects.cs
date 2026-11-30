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
                new EffectParam("bayerLevel", ParamType.Float, "Bayer Level", 4f, 2f, 8f, 1f),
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
        ];
    }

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

    /// <summary>Ordered Bayer dither (2x2 / 4x4 / 8x8 by <c>bayerLevel</c>) plus palette quantisation.</summary>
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
            float level = clamp(bayerLevel, 2.0, 8.0);
            float threshold = bayer4(tile);
            threshold = mix(threshold, bayer8(tile), step(5.0, level));
            threshold = mix(bayer2(tile), threshold, step(3.0, level));
            float levels = floor(clamp(paletteSize, 0.0, 1.0) * 14.0) + 2.0;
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
}
