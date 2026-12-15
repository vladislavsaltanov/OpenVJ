using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Mask and key pack (spec §7.4): segmentation as an ordinary catalog effect, not a system feature. Both mask
/// composites sample the <c>maskTex</c> child, which is how <see cref="IEffectInstance.RequiresPersonMask"/>
/// becomes true — with no such consumer in the graph the engine never runs the inference.
/// </summary>
public static class MaskKeyEffects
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
            new SkSlEffect("fx.cutout", "Cut Out", EffectCategory.MaskKey, CutoutSkSl,
                new EffectParam("model", ParamType.Enum, "Model", 0, 0f, 1f, 1f),
                new EffectParam("refine", ParamType.Float, "Refine", 0.5f),
                new EffectParam("feather", ParamType.Float, "Feather", 0.3f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam("uMaskSize", ParamType.Vec2, "Mask Size", new ParamValue(256f, 256f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.bg_replace", "Background Replace", EffectCategory.MaskKey, BgReplaceSkSl,
                new EffectParam("bgSource", ParamType.Enum, "Background", 0, 0f, 2f, 1f),
                new EffectParam("fit", ParamType.Enum, "Fit", 0, 0f, 2f, 1f),
                new EffectParam("parallax", ParamType.Float, "Parallax", 0.3f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam("uMaskSize", ParamType.Vec2, "Mask Size", new ParamValue(256f, 256f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.luma_key", "Luma Key", EffectCategory.MaskKey, LumaKeySkSl,
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.5f),
                new EffectParam("softness", ParamType.Float, "Softness", 0.2f),
                new EffectParam("invert", ParamType.Toggle, "Invert", false, 0f, 1f, 1f),
                new EffectParam("spill", ParamType.Float, "Spill", 0.3f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Black-to-alpha key: shared Rec.601 luma below the threshold turns the pixel transparent, keeping
            // the original colour and source alpha above the soft band (no spill/desaturation).
            new SkSlEffect("fx.black_as_alpha", "Black As Alpha", EffectCategory.MaskKey, BlackAsAlphaSkSl,
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.15f, 0f, 1f, 0.005f),
                new EffectParam("softness", ParamType.Float, "Softness", 0.05f, 0f, 0.5f, 0.005f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.chroma_key", "Chroma Key", EffectCategory.MaskKey, ChromaKeySkSl,
                new EffectParam("keyHue", ParamType.Float, "Key Hue", 0.333f, 0f, 1f, 0.005f),
                new EffectParam("tolerance", ParamType.Float, "Tolerance", 0.10f, 0f, 0.5f, 0.005f),
                new EffectParam("softness", ParamType.Float, "Softness", 0.08f, 0f, 0.5f, 0.005f),
                new EffectParam("satMin", ParamType.Float, "Sat Min", 0.20f, 0f, 1f, 0.01f),
                new EffectParam("valMin", ParamType.Float, "Luma Min", 0.15f, 0f, 1f, 0.01f),
                new EffectParam("spill", ParamType.Float, "Spill Suppress", 0.50f, 0f, 1f, 0.01f),
                new EffectParam("invert", ParamType.Toggle, "Invert", false, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.color_mask", "Color Mask", EffectCategory.MaskKey, ColorMaskSkSl,
                new EffectParam("keyColor", ParamType.Color, "Key Color", new ParamValue(1f, 1f, 1f, 1f)),
                new EffectParam("range", ParamType.Float, "Range", 0.25f, 0f, 1.5f, 0.005f),
                new EffectParam("fuzziness", ParamType.Float, "Fuzziness", 0.15f, 0f, 1f, 0.005f),
                new EffectParam("invert", ParamType.Toggle, "Invert", false, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.replace_color", "Replace Color", EffectCategory.MaskKey, ReplaceColorSkSl,
                new EffectParam("fromColor", ParamType.Color, "From Color", new ParamValue(0f, 1f, 0f, 1f)),
                new EffectParam("toColor", ParamType.Color, "To Color", new ParamValue(0.2f, 0.5f, 1f, 1f)),
                new EffectParam("range", ParamType.Float, "Range", 0.25f, 0f, 1.5f, 0.005f),
                new EffectParam("fuzziness", ParamType.Float, "Fuzziness", 0.15f, 0f, 1f, 0.005f),
                new EffectParam("preserveLuma", ParamType.Toggle, "Preserve Luma", false, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
        ];
    }

    /// <summary>
    /// Neural matte straight into the alpha channel. <c>model</c> switches the matte policy between the binary
    /// selfie-segmentation mask and RVM's soft alpha; <c>refine</c> bends the mid-tones, <c>feather</c> the edge.
    /// </summary>
    private const string CutoutSkSl = """
        uniform shader srcTex;
        uniform shader maskTex;
        uniform float model;
        uniform float refine;
        uniform float feather;
        uniform float2 uResolution;
        uniform float2 uMaskSize;

        half4 main(float2 p) {
            half4 c = srcTex.eval(p);
            // The bus carries the unletterboxed matte at uMaskSize pixels, so scaling normalised frame UVs maps any
            // aspect ratio 1:1 onto the canvas and clamping to [0.5, mSize - 0.5] prevents border texel bleed.
            float2 res = max(uResolution, float2(1.0));
            float2 mSize = max(uMaskSize, float2(1.0));
            float m = float(maskTex.eval(clamp(p / res * mSize, float2(0.5), max(mSize - 0.5, float2(0.5)))).a);
            // refine biases mid-tone confidence before feather/threshold so model == 0 still responds to refine and feather.
            m = clamp(m + (refine - 0.5) * 0.4 * m * (1.0 - m), 0.0, 1.0);
            float isSoft = step(0.5, model);
            float f = max(feather, 0.001) * mix(0.25, 0.5, isSoft);
            float feathered = smoothstep(0.5 - f, 0.5 + f, m);
            float useHard = (1.0 - isSoft) * step(feather, 0.0001);
            m = mix(feathered, step(0.5, m), useHard);
            // Pass targets are premultiplied (AlphaType.Premul), so the colour scales with the matte too —
            // an alpha-only cut would leave a bright halo for the merge's AlphaOver.
            return half4(half3(c.r * m, c.g * m, c.b * m), c.a * m);
        }
        """;

    /// <summary>
    /// Preset backdrop under the matte inside one node: three procedural backgrounds (studio sweep, neon grid,
    /// colour bars) so a linear chain needs no second node. <c>fit</c> scales the pattern, <c>parallax</c>
    /// offsets it against the subject.
    /// </summary>
    private const string BgReplaceSkSl = """
        uniform shader srcTex;
        uniform shader maskTex;
        uniform float bgSource;
        uniform float fit;
        uniform float parallax;
        uniform float2 uResolution;
        uniform float2 uMaskSize;

        half4 main(float2 p) {
            half4 c = srcTex.eval(p);
            // Same unletterboxed uMaskSize bus convention as fx.cutout.
            float2 res = max(uResolution, float2(1.0));
            float2 mSize = max(uMaskSize, float2(1.0));
            float m = float(maskTex.eval(clamp(p / res * mSize, float2(0.5), max(mSize - 0.5, float2(0.5)))).a);
            float2 uv = p / res;
            float2 drift = (uv - 0.5) * parallax * 0.15;
            float3 bg = float3(0.05, 0.07, 0.10);
            if (bgSource < 0.5) {
                bg = mix(float3(0.05, 0.07, 0.10), float3(0.30, 0.34, 0.42),
                    clamp(uv.y + drift.y, 0.0, 1.0));
            } else if (bgSource < 1.5) {
                float2 g = abs(fract((uv + drift) * mix(8.0, 24.0, clamp(fit, 0.0, 1.0))) - 0.5);
                bg = mix(float3(0.03, 0.02, 0.06), float3(0.85, 0.15, 0.65), smoothstep(0.44, 0.5, max(g.x, g.y)));
            } else {
                float band = floor(clamp(uv.y + drift.y, 0.0, 0.999) * 6.0);
                bg = float3(0.90 - band * 0.12, 0.25 + band * 0.08, 0.35 + band * 0.06);
            }
            // Soft matte edge: no chroma key needed, and the subject keeps its own alpha through the mix.
            float matte = smoothstep(0.35, 0.65, m);
            float3 rgb = mix(bg, float3(c.r, c.g, c.b), matte);
            return half4(half3(rgb.r, rgb.g, rgb.b), 1.0);
        }
        """;

    /// <summary>
    /// Luminance key without a network: threshold with a soft band, optional inversion and a cheap spill kill
    /// that pulls the retained area towards its own luma.
    /// </summary>
    private const string LumaKeySkSl = """
        uniform shader srcTex;
        uniform float threshold;
        uniform float softness;
        uniform float invert;
        uniform float spill;
        uniform float2 uResolution;

        half4 main(float2 p) {
            half4 c = srcTex.eval(p);
            float3 rgb = float3(c.r, c.g, c.b);
            float luma = dot(rgb, float3(0.299, 0.587, 0.114));
            float s = max(softness, 0.001);
            // key = 1 keeps the pixel; invert flips which side of the threshold survives.
            float key = smoothstep(threshold - s * 0.5, threshold + s * 0.5, luma);
            key = mix(key, 1.0 - key, step(0.5, invert));
            rgb = mix(rgb, float3(luma, luma, luma), clamp(spill, 0.0, 1.0) * 0.5);
            // Premultiplied output: the kept colour is scaled by the key, the way the surface expects it.
            return half4(half3(rgb.r * key, rgb.g * key, rgb.b * key), key);
        }
        """;

    // Black as alpha: common Rec.601 luma below the threshold maps to alpha 0; above threshold + softness the
    // pixel stays opaque with its straight colour, multiplied by the source alpha (premultiplied output).
    private const string BlackAsAlphaSkSl = """
        uniform shader srcTex;
        uniform float threshold;
        uniform float softness;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float srcA = clamp(float(c.a), 0.0, 1.0);
            float3 straight = srcA > 0.0001 ? float3(c.rgb) / srcA : float3(0.0);
            float luma = dot(straight, float3(0.299, 0.587, 0.114));
            float t = clamp(threshold, 0.0, 1.0);
            float soft = clamp(softness, 0.0, 0.5);
            float hi = min(t + soft, 1.0);
            float matte = (soft > 0.0001 && hi > t) ? smoothstep(t, hi, luma) : step(t, luma);
            float outA = clamp(srcA * matte, 0.0, 1.0);
            return half4(half3(straight * outA), half(outA));
        }
        """;

    /// <summary>
    /// Premultiplied-safe HSV chroma key with circular hue distance and fringe despill (disabled when inverted).
    /// </summary>
    private const string ChromaKeySkSl = """
        uniform shader srcTex;
        uniform float keyHue;
        uniform float tolerance;
        uniform float softness;
        uniform float satMin;
        uniform float valMin;
        uniform float spill;
        uniform float invert;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float srcA = float(c.a);
            if (srcA <= 0.0001)
                return half4(0.0);

            float3 rgb = clamp(float3(c.r, c.g, c.b) / srcA, 0.0, 1.0);
            float cmax = max(rgb.r, max(rgb.g, rgb.b));
            float cmin = min(rgb.r, min(rgb.g, rgb.b));
            float delta = cmax - cmin;
            float h = 0.0;
            if (delta > 0.0001) {
                if (rgb.r >= rgb.g && rgb.r >= rgb.b) {
                    float raw = (rgb.g - rgb.b) / delta;
                    h = (raw < 0.0 ? raw + 6.0 : raw) / 6.0;
                } else if (rgb.g >= rgb.b) {
                    h = ((rgb.b - rgb.r) / delta + 2.0) / 6.0;
                } else {
                    h = ((rgb.r - rgb.g) / delta + 4.0) / 6.0;
                }
            }
            float s = cmax > 0.0001 ? delta / cmax : 0.0;
            float v = cmax;

            float targetH = fract(keyHue);
            float dh = abs(h - targetH);
            dh = min(dh, 1.0 - dh);

            float tol = clamp(tolerance, 0.0, 0.5);
            float soft = max(softness, 0.001);
            float hueMatch = 1.0 - smoothstep(tol, tol + soft, dh);

            float sMin = clamp(satMin, 0.0, 1.0);
            float vMin = clamp(valMin, 0.0, 1.0);
            float sGate = sMin <= 0.001 ? 1.0 : smoothstep(max(sMin - 0.05, 0.0), sMin + 0.05, s);
            float vGate = vMin <= 0.001 ? 1.0 : smoothstep(max(vMin - 0.05, 0.0), vMin + 0.05, v);

            float keyedOut = clamp(hueMatch * sGate * vGate, 0.0, 1.0);
            float inv = step(0.5, invert);
            float key = mix(1.0 - keyedOut, keyedOut, inv);

            // Disable spill suppression when invert >= 0.5 so kept target colors stay saturated.
            float spillBand = 1.0 - smoothstep(tol, tol + 0.22, dh);
            float spillAmt = clamp(spill, 0.0, 1.0) * (1.0 - inv) * spillBand * sGate;
            float luma = dot(rgb, float3(0.299, 0.587, 0.114));
            float3 despilled = mix(rgb, float3(luma), spillAmt);

            float outA = clamp(srcA * key, 0.0, 1.0);
            float3 outRgb = clamp(despilled, 0.0, 1.0) * outA;
            return half4(half3(outRgb.r, outRgb.g, outRgb.b), half(outA));
        }
        """;

    private const string ColorMaskSkSl = """
        uniform shader srcTex;
        uniform half4 keyColor;
        uniform float range;
        uniform float fuzziness;
        uniform float invert;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? clamp(float3(c.rgb) / a, 0.0, 1.0) : float3(0.0);
            float3 target = clamp(float3(keyColor.rgb), 0.0, 1.0);
            float d = distance(rgb, target);
            float r = max(range, 0.0);
            float f = max(fuzziness, 0.001);
            float mask = (1.0 - smoothstep(r, r + f, d)) * step(0.001, a);
            mask = clamp(mix(mask, 1.0 - mask, step(0.5, invert)), 0.0, 1.0);
            return half4(half3(mask), 1.0);
        }
        """;

    private const string ReplaceColorSkSl = """
        uniform shader srcTex;
        uniform half4 fromColor;
        uniform half4 toColor;
        uniform float range;
        uniform float fuzziness;
        uniform float preserveLuma;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            if (a <= 0.0001)
                return half4(0.0);

            float3 rgb = clamp(float3(c.rgb) / a, 0.0, 1.0);
            float3 srcKey = clamp(float3(fromColor.rgb), 0.0, 1.0);
            float3 dstKey = clamp(float3(toColor.rgb), 0.0, 1.0);
            float d = distance(rgb, srcKey);
            float r = max(range, 0.0);
            float f = max(fuzziness, 0.001);
            float m = clamp(1.0 - smoothstep(r, r + f, d), 0.0, 1.0);

            float srcLuma = dot(rgb, float3(0.299, 0.587, 0.114));
            float dstLuma = max(dot(dstKey, float3(0.299, 0.587, 0.114)), 0.001);
            float3 lumaMatched = clamp(dstKey * (srcLuma / dstLuma), 0.0, 1.0);
            float3 replacement = mix(dstKey, lumaMatched, step(0.5, preserveLuma));
            float3 outRgb = mix(rgb, replacement, m) * a;
            return half4(half3(outRgb), half(a));
        }
        """;
}
