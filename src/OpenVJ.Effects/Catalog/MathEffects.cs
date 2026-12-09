using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Track-2 pixel math and channel manipulation pack: per-pixel frame math, curve/value remapping,
/// and channel extraction/combining/swizzling.
/// </summary>
public static class MathEffects
{
    private static readonly string[] RemapOpLabels =
        ["Add", "Subtract", "Multiply", "Divide", "Power", "Step", "Smoothstep", "Remap", "Invert", "Abs", "Frac", "Posterize", "Sine", "Cosine"];

    private static readonly string[] RemapChannelLabels = ["RGB", "Luma", "Alpha"];
    private static readonly string[] ExtractChannelLabels = ["R", "G", "B", "A", "Luma"];
    private static readonly string[] CombineAlphaLabels = ["Luma", "Alpha"];
    private static readonly string[] SwizzleSourceLabels = ["R", "G", "B", "A", "0", "1"];

    /// <summary>[Query] Declarations only: shaders compile on <see cref="SkSlEffect.Create"/>.</summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
        [
            // One node per binary operation (Unity Shader Graph style): the legacy fx.image_math mode
            // enum was split so each operation is discoverable and self-describing in the palette.
            MathEffect("fx.math_add", "Math Add", "a + b"),
            MathEffect("fx.math_subtract", "Math Subtract", "a - b"),
            MathEffect("fx.math_multiply", "Math Multiply", "a * b"),
            MathEffect("fx.math_divide", "Math Divide", "safeDivide(a, b)"),
            MathEffect("fx.math_min", "Math Min", "min(a, b)"),
            MathEffect("fx.math_max", "Math Max", "max(a, b)"),
            MathEffect("fx.math_absdiff", "Math Abs Diff", "abs(a - b)"),
            MathEffect("fx.math_power", "Math Power", "pow(max(a, float4(0.0)), max(b, float4(0.0)))"),
            MathEffect("fx.math_step", "Math Step", "step(b, a)"),
            MathEffect("fx.math_modulo", "Math Modulo", "modulo(a, b)"),
            MathEffect("fx.math_smoothstep", "Math Smoothstep", "safeSmoothstep(float4(edge0), b, a)", smoothstep: true),

            new SkSlEffect("fx.image_remap", "Image Remap", EffectCategory.Math, ImageRemapSkSl,
                new EffectParam("remapOp", ParamType.Enum, "Mode", 2, 0f, 13f, 1f, EnumLabels: RemapOpLabels),
                new EffectParam("channel", ParamType.Enum, "Channel", 0, 0f, 2f, 1f, EnumLabels: RemapChannelLabels),
                new EffectParam("valueB", ParamType.Float, "Value B", 1f, -2f, 4f, 0.01f),
                new EffectParam("edge0", ParamType.Float, "Edge 0 / In Min", 0f, -2f, 2f, 0.01f),
                new EffectParam("edge1", ParamType.Float, "Edge 1 / In Max", 1f, -2f, 2f, 0.01f),
                new EffectParam("outMin", ParamType.Float, "Out Min", 0f, -2f, 2f, 0.01f),
                new EffectParam("outMax", ParamType.Float, "Out Max", 1f, -2f, 2f, 0.01f),
                new EffectParam("steps", ParamType.Float, "Steps / Freq", 4f, 1f, 32f, 0.5f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.channel_extract", "Channel Extract", EffectCategory.Math, ChannelExtractSkSl,
                new EffectParam("channel", ParamType.Enum, "Channel", 4, 0f, 4f, 1f, EnumLabels: ExtractChannelLabels),
                new EffectParam("invert", ParamType.Toggle, "Invert", false, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.channel_combine", "Channel Combine", EffectCategory.Math, ChannelCombineSkSl,
                new EffectParam("alphaSource", ParamType.Enum, "Alpha Input", 0, 0f, 1f, 1f, EnumLabels: CombineAlphaLabels),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithInputs(
                    new EffectInputPort("r", "R", PortFallbackKind.Black),
                    new EffectInputPort("g", "G", PortFallbackKind.Black),
                    new EffectInputPort("b", "B", PortFallbackKind.Black),
                    new EffectInputPort("a", "A", PortFallbackKind.White)),

            new SkSlEffect("fx.channel_swizzle", "Channel Swizzle", EffectCategory.Math, ChannelSwizzleSkSl,
                new EffectParam("outR", ParamType.Enum, "Out R", 0, 0f, 5f, 1f, EnumLabels: SwizzleSourceLabels),
                new EffectParam("outG", ParamType.Enum, "Out G", 1, 0f, 5f, 1f, EnumLabels: SwizzleSourceLabels),
                new EffectParam("outB", ParamType.Enum, "Out B", 2, 0f, 5f, 1f, EnumLabels: SwizzleSourceLabels),
                new EffectParam("outA", ParamType.Enum, "Out A", 3, 0f, 5f, 1f, EnumLabels: SwizzleSourceLabels),
                new EffectParam("invertR", ParamType.Toggle, "Invert R", false, 0f, 1f, 1f),
                new EffectParam("invertG", ParamType.Toggle, "Invert G", false, 0f, 1f, 1f),
                new EffectParam("invertB", ParamType.Toggle, "Invert B", false, 0f, 1f, 1f),
                new EffectParam("invertA", ParamType.Toggle, "Invert A", false, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
        ];
    }

    /// <summary>
    /// One binary-math node: ports A (transparent fallback) and B (black fallback, or the modulatable
    /// <c>valueB</c> color when unwired), then the single operation <paramref name="expression"/> applied
    /// per channel in straight RGB. Smoothstep additionally takes the scalar <c>edge0</c> lower edge;
    /// its upper edge is B (the <c>valueB</c> fallback when B is unwired).
    /// </summary>
    private static SkSlEffect MathEffect(string id, string title, string expression, bool smoothstep = false)
    {
        List<EffectParam> parameters =
        [
            new EffectParam("valueB", ParamType.Color, "Value B", new ParamValue(0.5f, 0.5f, 0.5f, 1f)),
            new EffectParam("clamp01", ParamType.Toggle, "Clamp [0..1]", true, 0f, 1f, 1f),
            new EffectParam("affectAlpha", ParamType.Toggle, "Affect Alpha", false, 0f, 1f, 1f),
        ];
        if (smoothstep)
            parameters.Add(new EffectParam("edge0", ParamType.Float, "Edge 0", 0f, 0f, 1f, 0.01f));
        parameters.Add(new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true));
        parameters.Add(new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true));

        string sksl = MathTemplate
            .Replace("__EDGE0_UNIFORM__", smoothstep ? "uniform float edge0;" : string.Empty, StringComparison.Ordinal)
            .Replace("__EXPR__", expression, StringComparison.Ordinal);
        return new SkSlEffect(id, title, EffectCategory.Math, sksl, [.. parameters])
            .WithInputs(
                new EffectInputPort("a", "A", PortFallbackKind.Transparent),
                new EffectInputPort("b", "B", PortFallbackKind.Black));
    }

    // __EDGE0_UNIFORM__ is present only in the smoothstep node's shader (its ParamLayout has no edge0
    // otherwise); __EXPR__ is the single per-node operation over the straight-RGB float4 pair (a, b).
    private const string MathTemplate = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        __EDGE0_UNIFORM__
        uniform half4 valueB;
        uniform float clamp01;
        uniform float affectAlpha;
        uniform float2 uResolution;
        uniform half4 uHasInputs;

        float4 safeDivide(float4 a, float4 b) {
            float4 s = mix(float4(-1.0), float4(1.0), step(float4(0.0), b));
            return a / (s * max(abs(b), float4(0.0001)));
        }

        float4 modulo(float4 a, float4 b) {
            float4 d = max(abs(b), float4(0.0001));
            return a - d * floor(a / d);
        }

        float4 safeSmoothstep(float4 lo, float4 hi, float4 x) {
            float4 t = clamp((x - lo) / max(hi - lo, float4(0.0001)), 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 aPre = srcTex0.eval(q);
            float aAlpha = float(aPre.a);
            float3 aRgb = aAlpha > 0.0001 ? float3(aPre.rgb) / aAlpha : float3(0.0);
            float4 a = float4(aRgb, aAlpha);

            half4 bPre = srcTex1.eval(q);
            float bAlphaTex = float(bPre.a);
            float3 bRgbTex = bAlphaTex > 0.0001 ? float3(bPre.rgb) / bAlphaTex : float3(0.0);
            float4 b = uHasInputs.y >= 0.5 ? float4(bRgbTex, bAlphaTex) : float4(valueB);

            float4 r = __EXPR__;

            if (clamp01 >= 0.5)
                r = clamp(r, 0.0, 1.0);

            float outA = clamp(mix(aAlpha, r.a, step(0.5, affectAlpha)), 0.0, 1.0);
            float3 outRgb = max(r.rgb, float3(0.0)) * outA;
            return half4(half3(outRgb), half(outA));
        }
        """;

    private const string ImageRemapSkSl = """
        uniform shader srcTex;
        uniform float remapOp;
        uniform float channel;
        uniform float valueB;
        uniform float edge0;
        uniform float edge1;
        uniform float outMin;
        uniform float outMax;
        uniform float steps;
        uniform float2 uResolution;

        // Shader-Graph-style math per channel: A is the image value, B is valueB.
        // Binary: Add(0) Subtract(1) Multiply(2) Divide(3) Power(4) Step(5, edge=B)
        // Range:  Smoothstep(6, edge0..edge1) Remap(7, in->out range) Invert(8) Abs(9, unary)
        // Curve:  Frac(10, unary) Posterize(11, steps) Sine(12) Cosine(13, steps freq, B phase)
        float evalRemap(float x) {
            int op = int(floor(remapOp + 0.5));
            float b = valueB;
            if (op == 0) return x + b;
            if (op == 1) return x - b;
            if (op == 2) return x * b;
            if (op == 3) return abs(b) < 0.0001 ? 0.0 : x / b;
            if (op == 4) return pow(max(x, 0.0), b);
            if (op == 5) return step(b, x);
            if (op == 6) {
                float lo = min(edge0, edge1);
                float hi = max(edge0, edge1);
                if (hi - lo < 0.0001) hi = lo + 0.0001;
                return smoothstep(lo, hi, x);
            }
            if (op == 7) {
                float denom = abs(edge1 - edge0) > 0.0001 ? (edge1 - edge0) : 0.0001;
                return mix(outMin, outMax, clamp((x - edge0) / denom, 0.0, 1.0));
            }
            if (op == 8) return 1.0 - x;
            if (op == 9) return abs(x);
            if (op == 10) return fract(x);
            if (op == 11) {
                float n = max(floor(steps + 0.5), 2.0);
                return floor(clamp(x, 0.0, 1.0) * n) / max(n - 1.0, 1.0);
            }
            float phase = x * max(steps, 0.1) * 6.2831853 + b * 6.2831853;
            if (op == 12) return 0.5 + 0.5 * sin(phase);
            return 0.5 + 0.5 * cos(phase);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? float3(c.rgb) / a : float3(0.0);
            int ch = int(floor(channel + 0.5));
            if (ch == 1) {
                float y = clamp(evalRemap(dot(rgb, float3(0.299, 0.587, 0.114))), 0.0, 1.0);
                return half4(half3(y * a), c.a);
            }
            if (ch == 2) {
                float outA = clamp(evalRemap(a), 0.0, 1.0);
                return half4(half3(rgb * outA), half(outA));
            }
            float3 mapped = float3(
                clamp(evalRemap(rgb.r), 0.0, 1.0),
                clamp(evalRemap(rgb.g), 0.0, 1.0),
                clamp(evalRemap(rgb.b), 0.0, 1.0));
            return half4(half3(mapped * a), c.a);
        }
        """;

    private const string ChannelExtractSkSl = """
        uniform shader srcTex;
        uniform float channel;
        uniform float invert;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? float3(c.rgb) / a : float3(0.0);
            int ch = int(floor(channel + 0.5));
            float v = dot(rgb, float3(0.299, 0.587, 0.114));
            if (ch == 0) v = rgb.r;
            else if (ch == 1) v = rgb.g;
            else if (ch == 2) v = rgb.b;
            else if (ch == 3) v = a;
            v = mix(v, 1.0 - v, step(0.5, invert));
            v = clamp(v, 0.0, 1.0);
            return half4(half3(v), 1.0);
        }
        """;

    private const string ChannelCombineSkSl = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform shader srcTex2;
        uniform shader srcTex3;
        uniform float alphaSource;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 cR = srcTex0.eval(q);
            half4 cG = srcTex1.eval(q);
            half4 cB = srcTex2.eval(q);
            half4 cA = srcTex3.eval(q);
            float lumaA = dot(float3(cA.rgb), float3(0.299, 0.587, 0.114));
            float outA = clamp(mix(lumaA, float(cA.a), step(0.5, alphaSource)), 0.0, 1.0);
            float3 rgb = clamp(float3(float(cR.r), float(cG.g), float(cB.b)), 0.0, 1.0);
            return half4(half3(rgb * outA), half(outA));
        }
        """;

    private const string ChannelSwizzleSkSl = """
        uniform shader srcTex;
        uniform float outR;
        uniform float outG;
        uniform float outB;
        uniform float outA;
        uniform float invertR;
        uniform float invertG;
        uniform float invertB;
        uniform float invertA;
        uniform float2 uResolution;

        float pickChannel(float3 rgb, float a, float sel, float inv) {
            int idx = int(floor(sel + 0.5));
            float v = 0.0;
            if (idx == 0) v = rgb.r;
            else if (idx == 1) v = rgb.g;
            else if (idx == 2) v = rgb.b;
            else if (idx == 3) v = a;
            else if (idx == 5) v = 1.0;
            v = mix(v, 1.0 - v, step(0.5, inv));
            return clamp(v, 0.0, 1.0);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? float3(c.rgb) / a : float3(0.0);
            float r = pickChannel(rgb, a, outR, invertR);
            float g = pickChannel(rgb, a, outG, invertG);
            float b = pickChannel(rgb, a, outB, invertB);
            float oa = pickChannel(rgb, a, outA, invertA);
            return half4(half3(float3(r, g, b) * oa), half(oa));
        }
        """;
}
