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
    private static readonly string[] ColorSpaceLabels = ["RGB", "Linear", "HSV"];

    /// <summary>[Query] Declarations only: shaders compile on <see cref="SkSlEffect.Create"/>.</summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
        [
            // One node per binary operation, Unity Shader Graph semantics: ports A/B (Step: In/Edge),
            // an unwired B falls back to the scalar valueB field broadcast over all channels. Defaults are
            // the identity per operation (Unity's own B defaults of 2 for Multiply/Divide/Power are a quirk
            // we deliberately do not copy into an LDR pipeline).
            MathEffect("fx.math_add", "Math Add", "a + b", defaultB: 0f),
            MathEffect("fx.math_subtract", "Math Subtract", "a - b", defaultB: 0f),
            MathEffect("fx.math_multiply", "Math Multiply", "a * b", defaultB: 1f),
            MathEffect("fx.math_divide", "Math Divide", "safeDivide(a, b)", defaultB: 1f),
            MathEffect("fx.math_min", "Math Min", "min(a, b)", defaultB: 1f),
            MathEffect("fx.math_max", "Math Max", "max(a, b)", defaultB: 0f),
            MathEffect("fx.math_absdiff", "Math Abs Diff", "abs(a - b)", defaultB: 0f),
            MathEffect("fx.math_power", "Math Power", "pow(max(a, float4(0.0)), max(b, float4(0.0)))", defaultB: 1f),
            MathEffect("fx.math_step", "Math Step", "step(b, a)", defaultB: 0.5f, valueTitle: "Edge", valueMin: 0f, valueMax: 1f, stepPorts: true),
            MathEffect("fx.math_modulo", "Math Modulo", "modulo(a, b)", defaultB: 1f),
            SmoothstepEffect(),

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

            new SkSlEffect("fx.channel_mixer", "Channel Mixer", EffectCategory.Math, ChannelMixerSkSl,
                new EffectParam("redR", ParamType.Float, "R ← R", 1f, -2f, 2f, 0.01f),
                new EffectParam("redG", ParamType.Float, "R ← G", 0f, -2f, 2f, 0.01f),
                new EffectParam("redB", ParamType.Float, "R ← B", 0f, -2f, 2f, 0.01f),
                new EffectParam("greenR", ParamType.Float, "G ← R", 0f, -2f, 2f, 0.01f),
                new EffectParam("greenG", ParamType.Float, "G ← G", 1f, -2f, 2f, 0.01f),
                new EffectParam("greenB", ParamType.Float, "G ← B", 0f, -2f, 2f, 0.01f),
                new EffectParam("blueR", ParamType.Float, "B ← R", 0f, -2f, 2f, 0.01f),
                new EffectParam("blueG", ParamType.Float, "B ← G", 0f, -2f, 2f, 0.01f),
                new EffectParam("blueB", ParamType.Float, "B ← B", 1f, -2f, 2f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.colorspace_conversion", "Colorspace Conversion", EffectCategory.Math, ColorspaceConversionSkSl,
                new EffectParam("from", ParamType.Enum, "From", 0, 0f, 2f, 1f, EnumLabels: ColorSpaceLabels),
                new EffectParam("to", ParamType.Enum, "To", 0, 0f,2f, 1f, EnumLabels: ColorSpaceLabels),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Unity Shader Graph vector nodes over straight RGB: A is the frame's color vector, B is a second
            // texture or the valueB color fallback; LDR output clips negative/over-range components.
            new SkSlEffect("fx.vector_dot", "Vector Dot", EffectCategory.Math, VectorDotSkSl,
                new EffectParam("valueB", ParamType.Color, "Vector B", new ParamValue(1f, 1f, 1f, 1f), -2f, 2f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true))
                .WithInputs(
                    new EffectInputPort("a", "A", PortFallbackKind.Transparent),
                    new EffectInputPort("b", "B", PortFallbackKind.Black)),

            new SkSlEffect("fx.vector_cross", "Vector Cross", EffectCategory.Math, VectorCrossSkSl,
                new EffectParam("valueB", ParamType.Color, "Vector B", new ParamValue(1f, 1f, 1f, 1f), -2f, 2f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true))
                .WithInputs(
                    new EffectInputPort("a", "A", PortFallbackKind.Transparent),
                    new EffectInputPort("b", "B", PortFallbackKind.Black)),

            new SkSlEffect("fx.vector_length", "Vector Length", EffectCategory.Math, VectorLengthSkSl,
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Unity Shader Graph round/range/log math nodes, one operation per node (not fx.image_remap modes).
            UnaryMathEffect("fx.math_floor", "Math Floor", "floor(v)"),
            UnaryMathEffect("fx.math_ceiling", "Math Ceiling", "ceil(v)"),
            UnaryMathEffect("fx.math_round", "Math Round", "sign(v) * floor(abs(v) + 0.5)"),
            UnaryMathEffect("fx.math_truncate", "Math Truncate", "sign(v) * floor(abs(v))"),
            UnaryMathEffect("fx.math_sign", "Math Sign", "sign(v)"),
            UnaryMathEffect("fx.math_log", "Math Log",
                "float4(safeLog(v.r, base), safeLog(v.g, base), safeLog(v.b, base), safeLog(v.a, base))",
                [new EffectParam("base", ParamType.Enum, "Base", 0, 0f, 2f, 1f, EnumLabels: LogBaseLabels)],
                "uniform float base;"),
            UnaryMathEffect("fx.math_exponential", "Math Exponential",
                "exp(v * mix(1.0, 0.69314718056, step(0.5, base)))",
                [new EffectParam("base", ParamType.Enum, "Base", 0, 0f, 1f, 1f, EnumLabels: ExpBaseLabels)],
                "uniform float base;"),
            UnaryMathEffect("fx.math_reciprocal", "Math Reciprocal",
                "float4(safeRecip(v.r), safeRecip(v.g), safeRecip(v.b), safeRecip(v.a))"),
            UnaryMathEffect("fx.math_sawtooth_wave", "Math Sawtooth Wave", "2.0 * (v - floor(0.5 + v))"),
            UnaryMathEffect("fx.math_square_wave", "Math Square Wave", "1.0 - 2.0 * floor((v - floor(v)) + 0.5)"),
            UnaryMathEffect("fx.math_triangle_wave", "Math Triangle Wave",
                "2.0 * abs(2.0 * (v - floor(0.5 + v))) - 1.0"),
        ];
    }

    private static readonly string[] LogBaseLabels = ["Base E", "Base 2", "Base 10"];
    private static readonly string[] ExpBaseLabels = ["Base E", "Base 2"];

    private static SkSlEffect UnaryMathEffect(string id, string title, string expression,
        EffectParam[]? extraParams = null, string extraUniforms = "")
    {
        List<EffectParam> parameters = new();
        if (extraParams is not null)
            parameters.AddRange(extraParams);
        parameters.Add(new EffectParam("clamp01", ParamType.Toggle, "Clamp [0..1]", false, 0f, 1f, 1f));
        parameters.Add(new EffectParam("affectAlpha", ParamType.Toggle, "Affect Alpha", false, 0f, 1f, 1f));
        parameters.Add(new EffectParam("uResolution", ParamType.Vec2, "Resolution",
            new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true));

        string sksl = UnaryMathTemplate
            .Replace("__EXTRA_UNIFORMS__", extraUniforms, StringComparison.Ordinal)
            .Replace("__EXPR__", expression, StringComparison.Ordinal);
        return new SkSlEffect(id, title, EffectCategory.Math, sksl, [.. parameters]);
    }

    // Unity Shader Graph unary math nodes over straight RGB: operation in __EXPR__ on float4 v (rgb, alpha).
    private const string UnaryMathTemplate = """
        uniform shader srcTex;
        uniform float clamp01;
        uniform float affectAlpha;
        __EXTRA_UNIFORMS__
        uniform float2 uResolution;

        float safeLog(float x, float mode) {
            if (x <= 0.0) return 0.0;
            float l = log(x);
            if (mode > 1.5) return l * 0.4342944819;
            if (mode > 0.5) return l * 1.4426950409;
            return l;
        }

        float safeRecip(float x) {
            return abs(x) < 1e-6 ? 0.0 : 1.0 / x;
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 pre = srcTex.eval(q);
            float alpha = float(pre.a);
            float3 rgb = alpha > 0.0001 ? float3(pre.rgb) / alpha : float3(0.0);
            float4 v = float4(rgb, alpha);
            float4 r = __EXPR__;
            if (clamp01 >= 0.5)
                r = clamp(r, 0.0, 1.0);
            float outA = clamp(mix(alpha, r.a, step(0.5, affectAlpha)), 0.0, 1.0);
            float3 outRgb = max(r.rgb, float3(0.0)) * outA;
            return half4(half3(outRgb), half(outA));
        }
        """;

    /// <summary>
    /// One binary-math node: texture ports (A/In with transparent fallback, B/Edge with black fallback) or,
    /// when B is unwired, the scalar modulatable <c>valueB</c> broadcast to every channel — the Unity
    /// Shader Graph model where an unconnected dynamic input is a value field. The single operation
    /// <paramref name="expression"/> runs per channel in straight RGB; <paramref name="defaultB"/> is the
    /// identity value for the operation.
    /// </summary>
    private static SkSlEffect MathEffect(
        string id, string title, string expression, float defaultB,
        string valueTitle = "Value B", float valueMin = -4f, float valueMax = 4f, bool stepPorts = false)
    {
        EffectParam[] parameters =
        [
            new EffectParam("valueB", ParamType.Float, valueTitle, defaultB, valueMin, valueMax, 0.01f),
            new EffectParam("clamp01", ParamType.Toggle, "Clamp [0..1]", true, 0f, 1f, 1f),
            new EffectParam("affectAlpha", ParamType.Toggle, "Affect Alpha", false, 0f, 1f, 1f),
            new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
            new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true),
        ];

        string sksl = MathTemplate.Replace("__EXPR__", expression, StringComparison.Ordinal);
        return new SkSlEffect(id, title, EffectCategory.Math, sksl, parameters)
            .WithInputs(
                new EffectInputPort("a", stepPorts ? "In" : "A", PortFallbackKind.Transparent),
                new EffectInputPort("b", stepPorts ? "Edge" : "B", PortFallbackKind.Black));
    }

    /// <summary>
    /// Unity Smoothstep: texture ports In / Edge1 / Edge2 (all dynamic inputs in Shader Graph). An unwired
    /// edge port falls back to its scalar field (Edge1 default 0, Edge2 default 1); an unwired In is transparent.
    /// </summary>
    private static SkSlEffect SmoothstepEffect()
    {
        EffectParam[] parameters =
        [
            new EffectParam("edge1", ParamType.Float, "Edge 1", 0f, 0f, 1f, 0.01f),
            new EffectParam("edge2", ParamType.Float, "Edge 2", 1f, 0f, 1f, 0.01f),
            new EffectParam("clamp01", ParamType.Toggle, "Clamp [0..1]", true, 0f, 1f, 1f),
            new EffectParam("affectAlpha", ParamType.Toggle, "Affect Alpha", false, 0f, 1f, 1f),
            new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
            new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true),
        ];
        return new SkSlEffect("fx.math_smoothstep", "Math Smoothstep", EffectCategory.Math, SmoothstepTemplate, parameters)
            .WithInputs(
                new EffectInputPort("in", "In", PortFallbackKind.Transparent),
                new EffectInputPort("edge1", "Edge1", PortFallbackKind.Black),
                new EffectInputPort("edge2", "Edge2", PortFallbackKind.Black));
    }

    // __EXPR__ is the single per-node operation over the straight-RGB float4 pair (a, b).
    private const string MathTemplate = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform float valueB;
        uniform float clamp01;
        uniform float affectAlpha;
        uniform float2 uResolution;
        uniform half4 uHasInputs;

        float4 safeDivide(float4 a, float4 b) {
            float4 s = mix(float4(-1.0), float4(1.0), step(float4(0.0), b));
            return a / (s * max(abs(b), float4(0.0001)));
        }

        // Unity Modulo is fmod(A, B): truncating remainder, sign follows A. B near zero returns A.
        // (SkSL has no trunc(float4); sign*floor(abs) is truncating toward zero per component.)
        float4 modulo(float4 a, float4 b) {
            float4 safeB = mix(float4(1.0), b, step(float4(0.0001), abs(b)));
            float4 q = a / safeB;
            float4 r = a - b * (sign(q) * floor(abs(q)));
            return mix(a, r, step(float4(0.0001), abs(b)));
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

    // Unity Smoothstep over straight-RGB float4 values: In from port 0, edges from texture ports 1/2 when
    // wired, else the scalar edge1/edge2 fields broadcast. The denominator guard makes edge1 >= edge2 act
    // as a hard step at edge1 instead of the undefined HLSL smoothstep result.
    private const string SmoothstepTemplate = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform shader srcTex2;
        uniform float edge1;
        uniform float edge2;
        uniform float clamp01;
        uniform float affectAlpha;
        uniform float2 uResolution;
        uniform half4 uHasInputs;

        float4 toStraight(half4 c) {
            float a = float(c.a);
            return float4(a > 0.0001 ? float3(c.rgb) / a : float3(0.0), a);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            float4 a = toStraight(srcTex0.eval(q));
            float aAlpha = a.a;
            float4 e1 = uHasInputs.y >= 0.5 ? toStraight(srcTex1.eval(q)) : float4(edge1);
            float4 e2 = uHasInputs.z >= 0.5 ? toStraight(srcTex2.eval(q)) : float4(edge2);

            float4 t = clamp((a - e1) / max(e2 - e1, float4(0.0001)), 0.0, 1.0);
            float4 r = t * t * (3.0 - 2.0 * t);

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

    // Unity Channel Mixer: each output channel is the dot product of the straight-RGB input with its
    // weight column; alpha is preserved (premultiplied on output).
    private const string ChannelMixerSkSl = """
        uniform shader srcTex;
        uniform float redR;
        uniform float redG;
        uniform float redB;
        uniform float greenR;
        uniform float greenG;
        uniform float greenB;
        uniform float blueR;
        uniform float blueG;
        uniform float blueB;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? float3(c.rgb) / a : float3(0.0);
            float3 outRgb = float3(
                dot(rgb, float3(redR, redG, redB)),
                dot(rgb, float3(greenR, greenG, greenB)),
                dot(rgb, float3(blueR, blueG, blueB)));
            outRgb = clamp(outRgb, 0.0, 1.0);
            return half4(half3(outRgb * a), half(a));
        }
        """;

    // Unity Colorspace Conversion node: RGB, Linear (sRGB transfer) and HSV modes with the exact
    // generated-node conversion formulas; alpha is preserved, output is clamped to LDR 0..1.
    private const string ColorspaceConversionSkSl = """
        uniform shader srcTex;
        uniform float from;
        uniform float to;
        uniform float2 uResolution;

        float3 rgbToLinear(float3 c) {
            float3 lo = c / 12.92;
            float3 hi = pow(max(abs((c + 0.055) / 1.055), float3(1.192092896e-07)), float3(2.4));
            float3 loSel = step(c, float3(0.04045));
            return mix(hi, lo, loSel);
        }

        float3 linearToRgb(float3 c) {
            float3 lo = c * 12.92;
            float3 hi = pow(max(abs(c), float3(1.192092896e-07)), float3(1.0 / 2.4)) * 1.055 - 0.055;
            float3 loSel = step(c, float3(0.0031308));
            return mix(hi, lo, loSel);
        }

        float3 rgbToHsv(float3 c) {
            float4 K = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
            float4 P = mix(float4(c.bg, K.wz), float4(c.gb, K.xy), step(c.b, c.g));
            float4 Q = mix(float4(P.xyw, c.r), float4(c.r, P.yzx), step(P.x, c.r));
            float D = Q.x - min(Q.w, Q.y);
            float E = 1e-10;
            return float3(abs(Q.z + (Q.w - Q.y) / (6.0 * D + E)), D / (Q.x + E), Q.x);
        }

        float3 hsvToRgb(float3 c) {
            float4 K = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
            float3 P = abs(fract(c.xxx + K.xyz) * 6.0 - K.www);
            return c.z * mix(K.xxx, clamp(P - K.xxx, 0.0, 1.0), c.y);
        }

        float3 convert(float3 c, int f, int t) {
            if (f == t) return c;
            if (f == 0 && t == 1) return rgbToLinear(c);
            if (f == 1 && t == 0) return linearToRgb(c);
            if (f == 0 && t == 2) return rgbToHsv(c);
            if (f == 2 && t == 0) return hsvToRgb(c);
            if (f == 1 && t == 2) return rgbToHsv(linearToRgb(c));
            return rgbToLinear(hsvToRgb(c));
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? float3(c.rgb) / a : float3(0.0);
            float3 outRgb = clamp(convert(rgb, int(floor(from + 0.5)), int(floor(to + 0.5))), 0.0, 1.0);
            return half4(half3(outRgb * a), half(a));
        }
        """;

    // Unity Shader Graph Dot Product over straight RGB vectors; B is the second texture when wired, else
    // the valueB color. The scalar result fills the frame as grayscale in LDR (clamped 0..1), alpha from A.
    private const string VectorDotSkSl = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform half4 valueB;
        uniform float2 uResolution;
        uniform half4 uHasInputs;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 aPre = srcTex0.eval(q);
            float aA = float(aPre.a);
            float3 a = aA > 0.0001 ? float3(aPre.rgb) / aA : float3(0.0);
            float3 b;
            if (uHasInputs.y >= 0.5) {
                half4 bPre = srcTex1.eval(q);
                float bA = float(bPre.a);
                b = bA > 0.0001 ? float3(bPre.rgb) / bA : float3(0.0);
            } else {
                b = float3(valueB.rgb);
            }
            float value = clamp(dot(a, b), 0.0, 1.0);
            float outA = clamp(aA, 0.0, 1.0);
            return half4(half3(value * outA), half(outA));
        }
        """;

    // Unity Shader Graph Cross Product over straight RGB vectors; LDR cannot carry negative components,
    // so each component is clipped to 0..1 (the documented LDR limitation of the catalog).
    private const string VectorCrossSkSl = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform half4 valueB;
        uniform float2 uResolution;
        uniform half4 uHasInputs;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 aPre = srcTex0.eval(q);
            float aA = float(aPre.a);
            float3 a = aA > 0.0001 ? float3(aPre.rgb) / aA : float3(0.0);
            float3 b;
            if (uHasInputs.y >= 0.5) {
                half4 bPre = srcTex1.eval(q);
                float bA = float(bPre.a);
                b = bA > 0.0001 ? float3(bPre.rgb) / bA : float3(0.0);
            } else {
                b = float3(valueB.rgb);
            }
            float3 value = clamp(cross(a, b), 0.0, 1.0);
            float outA = clamp(aA, 0.0, 1.0);
            return half4(half3(value * outA), half(outA));
        }
        """;

    // Unity Shader Graph Length over straight RGB: grayscale magnitude clamped to LDR, alpha from the input.
    private const string VectorLengthSkSl = """
        uniform shader srcTex;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 pre = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = clamp(float(pre.a), 0.0, 1.0);
            float3 rgb = a > 0.0001 ? float3(pre.rgb) / a : float3(0.0);
            float value = clamp(length(rgb), 0.0, 1.0);
            return half4(half3(value * a), half(a));
        }
        """;
}
