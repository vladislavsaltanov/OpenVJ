using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Glitch pack (spec §7.4): seven declaration-only effects. Params, ranges and technique follow the spec
/// table; every pass declares the <c>srcTex</c> child the engine's DrawPass seam binds and the engine-written
/// <c>uResolution</c> uniform used to keep pixel-space offsets proportional to the frame.
/// </summary>
public static class GlitchEffects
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
            new SkSlEffect("fx.rgb_shift", "RGB Shift", EffectCategory.Glitch, RgbShiftSkSl,
                new EffectParam("amount", ParamType.Float, "Amount", 0.01f, 0f, 0.05f, 0.001f),
                new EffectParam("angle", ParamType.Float, "Angle", 0f, 0f, 1f),
                new EffectParam("splitMode", ParamType.Enum, "Split Mode", 0, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.chroma_bleed", "Chroma Bleed", EffectCategory.Glitch,
                [ChromaBleedShiftSkSl, ChromaBleedSoftenSkSl],
                [
                    new EffectParam("amount", ParamType.Float, "Amount", 0.3f),
                    new EffectParam("softness", ParamType.Float, "Softness", 0.5f),
                    new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                ],
                1),

            new SkSlEffect("fx.scanlines", "Scanlines", EffectCategory.Glitch, ScanlinesSkSl,
                new EffectParam("thickness", ParamType.Float, "Thickness", 0.35f),
                new EffectParam("frequency", ParamType.Float, "Frequency", 0.5f),
                new EffectParam("intensity", ParamType.Float, "Intensity", 0.5f),
                new EffectParam("roll", ParamType.Float, "Roll Speed", 0.3f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.block_glitch", "Block Glitch", EffectCategory.Glitch, BlockGlitchSkSl,
                new EffectParam("blockSize", ParamType.Float, "Block Size", 16f, 4f, 64f, 1f),
                new EffectParam("probability", ParamType.Float, "Probability", 0.35f),
                new EffectParam("shift", ParamType.Float, "Shift", 0.25f),
                new EffectParam("rgbSplit", ParamType.Float, "RGB Split", 0.2f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.pixel_sort", "Pixel Sort", EffectCategory.Glitch, PixelSortSkSl,
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.5f),
                new EffectParam("direction", ParamType.Float, "Direction", 0f),
                new EffectParam("maxRun", ParamType.Float, "Max Run", 24f, 16f, 32f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.vhs", "VHS", EffectCategory.Glitch, VhsSkSl,
                new EffectParam("jitter", ParamType.Float, "Jitter", 0.3f),
                new EffectParam("bleed", ParamType.Float, "Bleed", 0.3f),
                new EffectParam("noise", ParamType.Float, "Noise", 0.25f),
                new EffectParam("vignette", ParamType.Float, "Vignette", 0.35f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.bad_tracking", "Bad Tracking", EffectCategory.Glitch, BadTrackingSkSl,
                new EffectParam("tearSize", ParamType.Float, "Tear Size", 0.35f),
                new EffectParam("freq", ParamType.Float, "Frequency", 0.5f),
                new EffectParam("noise", ParamType.Float, "Noise", 0.3f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.crt", "CRT", EffectCategory.Glitch, CrtSkSl,
                new EffectParam("curvature", ParamType.Float, "Curvature", 0.25f, 0f, 1f, 0.01f),
                new EffectParam("scanlines", ParamType.Float, "Scanlines", 0.45f, 0f, 1f, 0.01f),
                new EffectParam("chroma", ParamType.Float, "Chroma Shift", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("glow", ParamType.Float, "Phosphor Glow", 0.30f, 0f, 1f, 0.01f),
                new EffectParam("vignette", ParamType.Float, "Vignette", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Hiss-style vertical distortion (Control): columns ride an animated noise flow with quantized
            // jumps; feedback advects the node's own previous output along the same field (cheap fluid fake).
            new SkSlEffect("fx.hiss_glitch", "Hiss Glitch", EffectCategory.Glitch, HissGlitchSkSl,
                new EffectParam("amount", ParamType.Float, "Amount", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("columns", ParamType.Float, "Columns", 24f, 4f, 96f, 1f),
                new EffectParam("tear", ParamType.Float, "Tear", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("feedback", ParamType.Float, "Feedback", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            // Trembling sibling of hiss: no smooth flow, just per-tick white-noise shake, column jitter,
            // row tears and RGB-split jitter, with feedback smear for the resonant accumulation artifacts.
            new SkSlEffect("fx.tremble_glitch", "Tremble Glitch", EffectCategory.Glitch, TrembleGlitchSkSl,
                new EffectParam("amount", ParamType.Float, "Amount", 0.6f, 0f, 1f, 0.01f),
                new EffectParam("rate", ParamType.Float, "Rate", 24f, 4f, 30f, 1f),
                new EffectParam("tear", ParamType.Float, "Tear", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("feedback", ParamType.Float, "Feedback", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            // Hedron-style procedural object (Control): a polar SDF field with sequencer-stepped phases
            // refracts the input inside its disc, iridescent cosine-palette tint and edge glow on top.
            new SkSlEffect("fx.hedron", "Hedron", EffectCategory.Glitch, HedronSkSl,
                new EffectParam("size", ParamType.Float, "Size", 0.55f, 0.15f, 0.95f, 0.005f),
                new EffectParam("segments", ParamType.Float, "Segments", 12f, 3f, 24f, 1f),
                new EffectParam("rings", ParamType.Float, "Rings", 6f, 1f, 16f, 1f),
                new EffectParam("rate", ParamType.Float, "Rate", 8f, 2f, 24f, 1f),
                new EffectParam("jitter", ParamType.Float, "Jitter", 0.4f, 0f, 1f, 0.01f),
                new EffectParam("chroma", ParamType.Float, "Chroma", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Contour-binarize glitch (frames 3-4 pipeline): quantized time drives band/block tears and the
            // UV grid staircase, feedback echoes contours, honest Sobel + hard threshold extracts the lines.
            new SkSlEffect("fx.contour_glitch", "Contour Glitch", EffectCategory.Glitch, ContourGlitchSkSl,
                new EffectParam("grid", ParamType.Float, "Grid", 160f, 32f, 320f, 1f),
                new EffectParam("rate", ParamType.Float, "Rate", 10f, 2f, 24f, 1f),
                new EffectParam("tear", ParamType.Float, "Tear", 0.6f, 0f, 1f, 0.01f),
                new EffectParam("feedback", ParamType.Float, "Feedback", 0.6f, 0f, 1f, 0.01f),
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.5f, 0f, 1f, 0.005f),
                new EffectParam("color", ParamType.Color, "Color", new ParamValue(1f, 1f, 1f, 1f)),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            // Timed glitch inverter + directional pixel sort: interval/gap burst gate, speed/frequency animated
            // band selection, full/partial/step (brightness-range) inversion, and local rank-sort sideways shift.
            new SkSlEffect("fx.glitch_invert_sort", "Glitch Invert Sort", EffectCategory.Glitch, GlitchInvertSortSkSl,
                new EffectParam("mode", ParamType.Enum, "Mode", 0, 0f, 2f, 1f, EnumLabels: ["Partial", "Full", "Step"]),
                new EffectParam("interval", ParamType.Float, "Interval", 1f, 0.1f, 10f, 0.05f),
                new EffectParam("gap", ParamType.Float, "Gap", 0.25f, 0f, 1f, 0.01f),
                new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f, 0.05f),
                new EffectParam("frequency", ParamType.Float, "Frequency", 8f, 1f, 64f, 1f),
                new EffectParam("invert", ParamType.Float, "Invert", 1f, 0f, 1f, 0.01f),
                new EffectParam("stepMin", ParamType.Float, "Step Min", 0f, 0f, 1f, 0.01f),
                new EffectParam("stepMax", ParamType.Float, "Step Max", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("direction", ParamType.Float, "Direction", 0f, 0f, 1f, 0.01f),
                new EffectParam("sort", ParamType.Float, "Sort", 0.6f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
        ];
    }

    /// <summary>Three offset samples along a rotated vector; split mode swaps the crossing channels.</summary>
    private const string RgbShiftSkSl = """
        uniform shader srcTex;
        uniform float amount;
        uniform float angle;
        uniform float splitMode;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float a = angle * 6.2831853;
            float2 dir = float2(cos(a), sin(a));
            // amount is a fraction of the frame width, so the shift looks identical at 720p and 4K.
            float2 off = dir * (amount * uResolution.x);
            half4 base = srcTex.eval(p);
            half4 forward = srcTex.eval(p + off);
            half4 backward = srcTex.eval(p - off);
            float4 simple = float4(forward.r, base.g, backward.b, base.a);
            float4 crossed = float4(backward.r, base.g, forward.b, base.a);
            float4 rgb = mix(simple, crossed, step(0.5, splitMode));
            return half4(half3(rgb.r, rgb.g, rgb.b), base.a);
        }
        """;

    /// <summary>Pass 1: pulls neighbouring chroma into chroma-dominant areas, keeping the local luma.</summary>
    private const string ChromaBleedShiftSkSl = """
        uniform shader srcTex;
        uniform float amount;
        uniform float softness;
        uniform float2 uResolution;

        float luma(half4 c) {
            return dot(float3(c.r, c.g, c.b), float3(0.299, 0.587, 0.114));
        }

        half4 main(float2 p) {
            half4 c = srcTex.eval(p);
            float chroma = length(float3(c.r, c.g, c.b) - float3(luma(c)));
            float weight = clamp(chroma * 3.0, 0.0, 1.0) * clamp(amount, 0.0, 1.0);
            float d = weight * 24.0 * (uResolution.y / 720.0);
            // softness rotates the diagonal bleed axis through horizontal.
            float2 offset = float2(1.0, mix(1.0, -1.0, clamp(softness, 0.0, 1.0))) * d;
            half4 left = srcTex.eval(p - offset);
            half4 right = srcTex.eval(p + offset);
            float3 tinted = mix(float3(c.r, c.g, c.b), float3(right.r, c.g, left.b), weight);
            return half4(half3(tinted.r, tinted.g, tinted.b), c.a);
        }
        """;

    /// <summary>Pass 2: 5-tap blur of the shifted intermediate, folded back to soften the bleed edges.</summary>
    private const string ChromaBleedSoftenSkSl = """
        uniform shader srcTex;
        uniform float amount;
        uniform float softness;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float radius = (1.0 + clamp(softness, 0.0, 1.0) * 7.0) * (uResolution.y / 720.0);
            half4 c = srcTex.eval(p);
            half4 sum = c + srcTex.eval(p + float2(radius, 0.0)) + srcTex.eval(p - float2(radius, 0.0))
                + srcTex.eval(p + float2(0.0, radius)) + srcTex.eval(p - float2(0.0, radius));
            float3 blurred = float3(sum.r, sum.g, sum.b) * 0.2;
            float k = clamp(amount, 0.0, 1.0) * 0.5;
            float3 rgb = mix(float3(c.r, c.g, c.b), blurred, k);
            return half4(half3(rgb.r, rgb.g, rgb.b), c.a);
        }
        """;

    /// <summary>Procedural lines; <c>roll</c> is the rolling phase the engine drives with an LFO.</summary>
    private const string ScanlinesSkSl = """
        uniform shader srcTex;
        uniform float thickness;
        uniform float frequency;
        uniform float intensity;
        uniform float roll;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            // Line count is absolute (64..720 rows); the phase rolls with time at the declared speed.
            float lines = mix(64.0, 720.0, clamp(frequency, 0.0, 1.0));
            float phase = uTime * mix(0.05, 1.5, clamp(roll, 0.0, 1.0));
            float band = fract(p.y / uResolution.y * lines + phase);
            float dark = step(band, clamp(thickness, 0.0, 1.0));
            float dim = 1.0 - dark * clamp(intensity, 0.0, 1.0) * 0.85;
            half4 c = srcTex.eval(p);
            return half4(half3(c.r * dim, c.g * dim, c.b * dim), c.a);
        }
        """;

    /// <summary>UV quantised to blocks; the seed re-rolls six times a second (spec: seed = timecode).</summary>
    private const string BlockGlitchSkSl = """
        uniform shader srcTex;
        uniform float blockSize;
        uniform float probability;
        uniform float shift;
        uniform float rgbSplit;
        uniform float uTime;
        uniform float2 uResolution;

        float hash21(float2 p) {
            return fract(sin(dot(p, float2(12.9898, 78.233))) * 43758.5453);
        }

        half4 main(float2 p) {
            float size = max(blockSize, 1.0) * (uResolution.y / 720.0);
            float2 cell = floor(p / size);
            float seed = floor(uTime * 6.0);
            float roll = hash21(cell + float2(seed * 17.13, seed * 5.71));
            float active = step(1.0 - clamp(probability, 0.0, 1.0), roll);
            float2 jitter = float2(hash21(cell + float2(3.7, seed)), hash21(cell + float2(9.1, seed))) - 0.5;
            float2 q = p + jitter * (active * clamp(shift, 0.0, 1.0) * size * 2.0);
            float split = active * clamp(rgbSplit, 0.0, 1.0) * size * 0.5;
            half4 base = srcTex.eval(q);
            half4 left = srcTex.eval(q - float2(split, 0.0));
            half4 right = srcTex.eval(q + float2(split, 0.0));
            return half4(right.r, base.g, left.b, base.a);
        }
        """;

    /// <summary>
    /// Local ordering along the direction: the centre pixel's rank in a 16-tap window places its replacement.
    /// That is a rank-displaced sort (no nested compare loop), so it stays inside the fragment budget.
    /// </summary>
    private const string PixelSortSkSl = """
        uniform shader srcTex;
        uniform float threshold;
        uniform float direction;
        uniform float maxRun;
        uniform float2 uResolution;

        float luma(half4 c) {
            return dot(float3(c.r, c.g, c.b), float3(0.299, 0.587, 0.114));
        }

        half4 main(float2 p) {
            float a = direction * 6.2831853;
            float2 dir = float2(cos(a), sin(a));
            float run = clamp(maxRun, 16.0, 32.0) * (uResolution.y / 720.0);
            float stride = run / 16.0;
            half4 base = srcTex.eval(p);
            float target = luma(base);
            float darker = 0.0;
            for (int i = 0; i < 16; i++) {
                float offset = (float(i) - 7.5) * stride;
                darker += step(luma(srcTex.eval(p + dir * offset)), target);
            }
            float rank = darker / 16.0;
            half4 sorted = srcTex.eval(p + dir * ((rank - 0.5) * run));
            float amount = step(clamp(threshold, 0.0, 1.0), target);
            float3 rgb = mix(float3(base.r, base.g, base.b), float3(sorted.r, sorted.g, sorted.b), amount);
            return half4(half3(rgb.r, rgb.g, rgb.b), base.a);
        }
        """;

    /// <summary>Line jitter + chroma bleed + grain + vignette, all animated by the 24 Hz tick.</summary>
    private const string VhsSkSl = """
        uniform shader srcTex;
        uniform float jitter;
        uniform float bleed;
        uniform float noise;
        uniform float vignette;
        uniform float uTime;
        uniform float2 uResolution;

        float hash11(float x) {
            return fract(sin(x * 78.233) * 43758.5453);
        }

        half4 main(float2 p) {
            float tick = floor(uTime * 24.0);
            float scale = uResolution.y / 720.0;
            float line = floor(p.y / scale);
            float j = (hash11(line + tick * 7.13) - 0.5) * 2.0 * clamp(jitter, 0.0, 1.0) * 12.0 * scale;
            float2 q = float2(p.x + j, p.y);
            float d = clamp(bleed, 0.0, 1.0) * 8.0 * scale;
            half4 base = srcTex.eval(q);
            half4 left = srcTex.eval(q - float2(d, 0.0));
            half4 right = srcTex.eval(q + float2(d, 0.0));
            float grain = (hash11(dot(p, float2(12.9898, 78.233)) + tick) - 0.5) * clamp(noise, 0.0, 1.0) * 0.5;
            float2 uv = (p / uResolution) * 2.0 - 1.0;
            float vig = max(0.0, 1.0 - clamp(vignette, 0.0, 1.0) * 0.7 * dot(uv, uv));
            float3 rgb = clamp(float3(right.r, base.g, left.b) + grain, 0.0, 1.0) * vig;
            return half4(half3(rgb.r, rgb.g, rgb.b), base.a);
        }
        """;

    /// <summary>Horizontal sync loss: random bands are displaced, the band pattern re-rolls at 12 Hz.</summary>
    private const string BadTrackingSkSl = """
        uniform shader srcTex;
        uniform float tearSize;
        uniform float freq;
        uniform float noise;
        uniform float uTime;
        uniform float2 uResolution;

        float hash11(float x) {
            return fract(sin(x * 12.9898) * 43758.5453);
        }

        half4 main(float2 p) {
            float bands = mix(4.0, 48.0, clamp(freq, 0.0, 1.0));
            float band = floor(p.y / uResolution.y * bands);
            float tick = floor(uTime * 12.0);
            float roll = hash11(band * 7.31 + tick * 3.17);
            float active = step(1.0 - clamp(tearSize, 0.0, 1.0) * 0.5, roll);
            float shift = active * (hash11(band + tick * 5.71) - 0.5) * 2.0 * 0.19 * uResolution.x
                * (0.25 + clamp(noise, 0.0, 1.0));
            return srcTex.eval(float2(p.x + shift, p.y));
        }
        """;

    /// <summary>
    /// CRT curvature + clamped chroma split + phosphor glow + Nyquist-capped scanlines + opaque black outside bounds.
    /// </summary>
    private const string CrtSkSl = """
        uniform shader srcTex;
        uniform float curvature;
        uniform float scanlines;
        uniform float chroma;
        uniform float glow;
        uniform float vignette;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 uv = p / res;
            float curv = clamp(curvature, 0.0, 1.0);
            float2 d = uv - 0.5;
            float2 warpedUv = uv + d * (curv * 0.45 * dot(d, d));

            if (warpedUv.x < 0.0 || warpedUv.x > 1.0 || warpedUv.y < 0.0 || warpedUv.y > 1.0)
                return half4(0.0, 0.0, 0.0, 1.0);

            float2 basePx = clamp(warpedUv * res, minCoord, maxCoord);
            half4 gSample = srcTex.eval(basePx);
            float3 outRgb = float3(gSample.r, gSample.g, gSample.b);
            float outA = float(gSample.a);

            float ch = clamp(chroma, 0.0, 1.0);
            if (ch > 0.0001) {
                float chromaOff = ch * 0.006 * res.x;
                half4 rSample = srcTex.eval(clamp(basePx - float2(chromaOff, 0.0), minCoord, maxCoord));
                half4 bSample = srcTex.eval(clamp(basePx + float2(chromaOff, 0.0), minCoord, maxCoord));
                outRgb = float3(rSample.r, gSample.g, bSample.b);
                outA = clamp((float(rSample.a) + float(gSample.a) + float(bSample.a)) / 3.0, 0.0, 1.0);
            }

            float gl = clamp(glow, 0.0, 1.0);
            if (gl > 0.0001) {
                float gStep = max(res.y / 360.0, 1.0);
                half4 g1 = srcTex.eval(clamp(basePx + float2(gStep, 0.0), minCoord, maxCoord));
                half4 g2 = srcTex.eval(clamp(basePx - float2(gStep, 0.0), minCoord, maxCoord));
                half4 g3 = srcTex.eval(clamp(basePx + float2(0.0, gStep), minCoord, maxCoord));
                half4 g4 = srcTex.eval(clamp(basePx - float2(0.0, gStep), minCoord, maxCoord));
                float4 glowMean = (float4(g1) + float4(g2) + float4(g3) + float4(g4)) * 0.25;
                outRgb = outRgb + glowMean.rgb * (gl * 0.45);
                outA = clamp(max(outA, glowMean.a), 0.0, 1.0);
            }

            // Cap virtual scanline count below Nyquist on small test targets while keeping 240 lines at HD/4K.
            float sl = clamp(scanlines, 0.0, 1.0);
            float effectiveLines = min(240.0, res.y * 0.45);
            float wave = 0.5 + 0.5 * sin(warpedUv.y * effectiveLines * 6.2831853 + uTime * 1.5);
            float scanFactor = 1.0 - sl * 0.45 * (1.0 - wave);

            float vigAmt = clamp(vignette, 0.0, 1.0);
            float2 centeredUv = warpedUv * 2.0 - 1.0;
            float vigFactor = max(0.0, 1.0 - vigAmt * 0.45 * dot(centeredUv, centeredUv));

            float3 finalRgb = clamp(outRgb * (scanFactor * vigFactor), 0.0, outA);
            return half4(half3(finalRgb.r, finalRgb.g, finalRgb.b), half(outA));
        }
        """;

    /// <summary>
    /// Vertical counterpart of bad-tracking, shaped after the Hiss corruption in Control: each column rides an
    /// animated two-octave noise flow (smooth vertical displacement), quantized column jumps land on coarse time
    /// ticks, and RGB splits along Y with the displacement. With <c>feedback</c> the previous output is sampled
    /// along the same field plus a slow downward drift — one-frame semi-Lagrangian advection, the cheap stand-in
    /// for the fluid-solver UV flow the reference look is built from. The one-frame ring records this node's
    /// output, so feedback melts and accumulates like the slit glitches.
    /// </summary>
    private const string HissGlitchSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float amount;
        uniform float columns;
        uniform float tear;
        uniform float feedback;
        uniform float uTime;
        uniform float2 uResolution;

        float hash11(float n) {
            return fract(sin(n * 127.1) * 43758.5453);
        }

        float hash21(float2 p) {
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
            float2 size = max(uResolution, float2(1.0));
            float2 uv = p / size;
            float amt = clamp(amount, 0.0, 1.0);
            float cols = clamp(columns, 4.0, 96.0);
            // Animated flow field, dominant along Y: columns slide vertically on different phases.
            float2 q = float2(uv.x * cols * 0.15, uv.y * 2.0 + uTime * 0.23)
                + float2(uTime * 0.11, 0.0);
            float flow = valueNoise(q) * 0.65 + valueNoise(q * 2.03 + float2(7.3, 3.1)) * 0.35;
            float dyNoise = (flow - 0.5) * 2.0 * amt * size.y * 0.25;
            // Quantized column jumps on a coarse tick (the Hiss tears), scaled by tear.
            float tearAmt = clamp(tear, 0.0, 1.0);
            float col = floor(uv.x * cols);
            float tick = floor(uTime * 12.0);
            float roll = hash11(col * 3.17 + tick * 7.31);
            float active = step(1.0 - tearAmt * 0.5, roll);
            float jump = active * (hash11(col + tick * 5.71) - 0.5) * 2.0 * tearAmt * size.y * 0.19;
            float2 sp = float2(p.x, clamp(p.y + dyNoise + jump, 0.0, size.y));
            // RGB split along Y rides the displacement.
            float split = amt * size.y * 0.02 * (0.5 + tearAmt);
            half4 center = srcTex.eval(sp);
            half4 above = srcTex.eval(float2(sp.x, clamp(sp.y + split, 0.0, size.y)));
            half4 below = srcTex.eval(float2(sp.x, clamp(sp.y - split, 0.0, size.y)));
            float4 live = float4(above.r, center.g, below.b, center.a);
            // Advect the previous output along the field plus a slow downward drift (melt).
            float2 pastP = float2(sp.x, clamp(sp.y + amt * size.y * 0.04, 0.0, size.y));
            half4 past = histTex.eval(pastP);
            float4 outColor = mix(live,
                float4(past.r, past.g, past.b, past.a),
                clamp(feedback, 0.0, 1.0));
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    /// <summary>
    /// The trembling counterpart of <c>fx.hiss_glitch</c>: instead of a smooth flow, the whole frame shakes
    /// on smooth value noise (organic tremble with a pulsing trauma-like envelope) while per-tick hash noise
    /// drives per-column vertical jitter, occasional row tears, and an RGB split vector re-rolled per tick.
    /// Rare ticks flash-invert the result. The one-frame ring records
    /// this node's output and <c>feedback</c> samples it along a per-tick random walk, so repeated jitter
    /// smears and accumulates into resonant artifacts instead of staying a clean per-frame offset.
    /// </summary>
    private const string TrembleGlitchSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float amount;
        uniform float rate;
        uniform float tear;
        uniform float feedback;
        uniform float uTime;
        uniform float2 uResolution;

        float hash11(float n) {
            return fract(sin(n * 127.1) * 43758.5453);
        }

        float vnoise1(float x) {
            float i = floor(x);
            float f = fract(x);
            f = f * f * (3.0 - 2.0 * f);
            return mix(hash11(i), hash11(i + 1.0), f) * 2.0 - 1.0;
        }

        half4 main(float2 p) {
            float2 size = max(uResolution, float2(1.0));
            float2 uv = p / size;
            float amt = clamp(amount, 0.0, 1.0);
            float tearAmt = clamp(tear, 0.0, 1.0);
            float tick = floor(uTime * clamp(rate, 4.0, 30.0));
            // Whole-frame tremble: smooth value noise over time (organic shake, not digital jitter),
            // amplitude pulsed by a slow trauma-like envelope so the tremble flares and settles.
            float envPulse = pow(smoothstep(0.55, 0.95, vnoise1(uTime * 0.35 + 50.0) * 0.5 + 0.5), 2.0);
            float env = envPulse * 0.7 + 0.3;
            float tf = uTime * clamp(rate, 4.0, 30.0) * 0.7;
            float2 shake = vec2(vnoise1(tf), vnoise1(tf + 100.0))
                * amt * size * 0.03 * env;
            // Per-column vertical jitter (white noise across columns, no smoothness).
            float col = floor(uv.x * 48.0);
            float colJitter = (hash11(col * 3.17 + tick * 7.31) - 0.5) * 2.0 * amt * size.y * 0.04;
            // Occasional row tears: whole bands jump sideways for one tick.
            float row = floor(uv.y * 24.0);
            float roll = hash11(row * 5.3 + tick * 9.7);
            float active = step(1.0 - tearAmt * 0.6, roll);
            float rowShift = active * (hash11(row + tick * 3.3) - 0.5) * 2.0 * tearAmt * size.x * 0.12;
            float2 sp = clamp(p + shake + float2(rowShift, colJitter), float2(0.0), size);
            // RGB split re-rolled per tick, riding the jitter.
            float2 splitV = float2(hash11(tick * 4.7) - 0.5, hash11(tick * 6.1 + 9.0) - 0.5)
                * amt * size * 0.02 * (0.5 + tearAmt);
            half4 center = srcTex.eval(sp);
            half4 plus = srcTex.eval(clamp(sp + splitV, float2(0.0), size));
            half4 minus = srcTex.eval(clamp(sp - splitV, float2(0.0), size));
            float4 live = float4(plus.r, center.g, minus.b, center.a);
            // Feedback: previous output sampled along a per-tick random walk (resonant smear).
            float2 walk = float2(hash11(tick * 8.9) - 0.5, hash11(tick * 3.7 + 2.0) - 0.5)
                * amt * size * 0.02;
            half4 past = histTex.eval(clamp(sp + walk, float2(0.0), size));
            float4 outColor = mix(live,
                float4(past.r, past.g, past.b, past.a),
                clamp(feedback, 0.0, 1.0));
            // Rare flash-invert ticks (the Hiss pop).
            float flash = step(1.0 - tearAmt * 0.25, hash11(tick * 11.3)) * amt * 0.7;
            float3 rgb = mix(float3(outColor.r, outColor.g, outColor.b),
                1.0 - float3(outColor.r, outColor.g, outColor.b), flash);
            return half4(half3(clamp(rgb, 0.0, 1.0)), outColor.a);
        }
        """;

    /// <summary>
    /// Shared Hedron field chunk for <c>fx.hedron</c> and <c>gen.hedron</c>: a polar height field of radial
    /// rings crossed by angular spokes. <c>phase</c> is sequencer-quantized by callers (floor(tick)*step), so
    /// geometry steps instead of interpolating — the structured, procedural motion of the reference object.
    /// </summary>
    internal const string HedronFieldSkSl = """
        float hash11(float n) {
            return fract(sin(n * 127.1) * 43758.5453);
        }

        float hedronHeight(float2 q, float seg, float rings, float phase) {
            float r = length(q);
            float ang = atan(q.y, q.x);
            float wave = sin((r * rings + phase) * 6.2831853);
            float spokes = sin(ang * seg + phase * 2.0);
            return 0.5 + 0.5 * wave * (0.65 + 0.35 * spokes);
        }

        vec3 hedronPalette(float t) {
            return 0.5 + 0.5 * cos(6.2831853 * (t + vec3(0.0, 0.33, 0.67)));
        }
        """;

    /// <summary>
    /// Screen-space refraction through the Hedron field: the pseudo-normal is the finite-difference gradient
    /// of the polar height, sample-and-hold jitter and per-sector glitch rotations re-roll on the sequencer
    /// tick, channels disperse along the normal, and an iridescent cosine-palette tint plus boundary glow
    /// sit on the refracted image inside the disc. Outside the disc the input passes through untouched.
    /// </summary>
    private const string HedronSkSl = HedronFieldSkSl + """
        uniform shader srcTex;
        uniform float size;
        uniform float segments;
        uniform float rings;
        uniform float rate;
        uniform float jitter;
        uniform float chroma;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            float2 q0 = (uv - 0.5) * float2(res.x / res.y, 1.0) * 2.0;
            float tickF = uTime * clamp(rate, 2.0, 24.0);
            float tick = floor(tickF);
            float stepPhase = tick * 0.125;
            float seg = clamp(segments, 3.0, 24.0);
            float ringN = clamp(rings, 1.0, 16.0);
            // Sample-and-hold tremble: whole-object offset re-rolled per tick.
            vec2 jit = vec2(hash11(tick * 1.37) - 0.5, hash11(tick * 2.11 + 5.0) - 0.5)
                * clamp(jitter, 0.0, 1.0) * 0.05;
            vec2 q = q0 + jit;
            // Per-sector glitch rotation (discontinuous at sector boundaries on purpose).
            float ang0 = atan(q.y, q.x);
            float sector = floor((ang0 / 6.2831853 + 0.5) * seg);
            float rot = (hash11(sector * 3.17 + tick * 7.31) - 0.5) * 0.12 * clamp(jitter, 0.0, 1.0);
            float ca = cos(rot);
            float sa = sin(rot);
            vec2 qg = vec2(q.x * ca - q.y * sa, q.x * sa + q.y * ca);
            float r = length(qg);
            float ang = atan(qg.y, qg.x);
            // Pseudo-normal from finite differences of the polar height field.
            float e = 0.012;
            vec2 n = vec2(
                hedronHeight(qg + vec2(e, 0.0), seg, ringN, stepPhase)
                    - hedronHeight(qg - vec2(e, 0.0), seg, ringN, stepPhase),
                hedronHeight(qg + vec2(0.0, e), seg, ringN, stepPhase)
                    - hedronHeight(qg - vec2(0.0, e), seg, ringN, stepPhase)) * 14.0;
            float radius = clamp(size, 0.15, 0.95);
            float mask = 1.0 - smoothstep(radius - 0.03, radius, r);
            float minSize = min(res.x, res.y);
            float2 refrP = clamp(p + n * minSize * 0.06, float2(0.0), res);
            float2 chromaV = n * clamp(chroma, 0.0, 1.0) * minSize * 0.03;
            half4 center = srcTex.eval(refrP);
            half4 plus = srcTex.eval(clamp(refrP + chromaV, float2(0.0), res));
            half4 minus = srcTex.eval(clamp(refrP - chromaV, float2(0.0), res));
            float4 refr = float4(plus.r, center.g, minus.b, center.a);
            float palT = ang / 6.2831853 + r * 0.8 + uTime * 0.03;
            vec3 pal = hedronPalette(palT);
            float4 tinted = mix(refr, float4(pal, 1.0) * center.a, 0.35);
            half4 outside = srcTex.eval(p);
            float4 col = mix(float4(outside.r, outside.g, outside.b, outside.a), tinted, mask);
            float glow = exp(-abs(r - radius) * 26.0);
            col.rgb += pal * glow * 0.4;
            col.a = clamp(col.a + glow * 0.4, 0.0, 1.0);
            return half4(half3(clamp(col.rgb, 0.0, 1.0)), half(col.a));
        }
        """;

    /// <summary>
    /// The frames 3-4 contour pipeline in one feedback pass: time is quantized to ticks driving horizontal
    /// band tears and block offsets (hash of id+t tick), UV is snapped to a coarse grid (staircase edges,
    /// dashed thin lines from threshold aliasing), the previous output is mixed in with a slight zoom
    /// (echo contours), an honest 8-tap Sobel over the quantized luma field is hard-thresholded with
    /// per-cell threshold noise, and per-pixel impulse noise confetti flips result bits. Output is the
    /// contour mask tinted by <c>color</c>, opaque.
    /// </summary>
    private const string ContourGlitchSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float grid;
        uniform float rate;
        uniform float tear;
        uniform float feedback;
        uniform float threshold;
        uniform half4 color;
        uniform float uTime;
        uniform float2 uResolution;

        float h21(vec2 p) {
            return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
        }

        float lumWeights(float3 c) {
            return dot(c, vec3(0.299, 0.587, 0.114));
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            float tq = floor(uTime * clamp(rate, 2.0, 24.0));
            float tearAmt = clamp(tear, 0.0, 1.0);
            float band = floor(uv.y * 40.0);
            uv.x += step(1.0 - tearAmt * 0.5, h21(vec2(band, tq)))
                * (h21(vec2(band, tq + 1.0)) - 0.5) * 0.15 * tearAmt;
            float2 blk = floor(uv * vec2(24.0, 14.0));
            uv += step(1.0 - tearAmt * 0.4, h21(blk + tq))
                * (vec2(h21(blk + tq + 3.0), h21(blk + tq + 7.0)) - 0.5) * 0.08 * (0.5 + tearAmt);
            float2 gridV = vec2(clamp(grid, 32.0, 320.0), clamp(grid, 32.0, 320.0) * res.y / res.x);
            float2 uvQ = (floor(uv * gridV) + 0.5) / gridV;
            // Luma field: quantized current mixed with zoomed previous output (echo contours).
            float2 tx = vec2(1.0 / res.x, 0.0);
            float2 ty = vec2(0.0, 1.0 / res.y);
            float fb = clamp(feedback, 0.0, 1.0);
            float lumN = lumWeights(srcTex.eval(uvQ * res).rgb);
            float lumO = lumWeights(histTex.eval(((uvQ - 0.5) * 0.985 + 0.5) * res).rgb);
            float lumC = mix(lumN, lumO, fb);
            // Sobel over the same mixed field at pixel taps (quantization re-applied per tap).
            float2 qTL = (floor((uvQ - tx - ty) * gridV) + 0.5) / gridV;
            float2 qTM = (floor((uvQ - ty) * gridV) + 0.5) / gridV;
            float2 qTR = (floor((uvQ + tx - ty) * gridV) + 0.5) / gridV;
            float2 qML = (floor((uvQ - tx) * gridV) + 0.5) / gridV;
            float2 qMR = (floor((uvQ + tx) * gridV) + 0.5) / gridV;
            float2 qBL = (floor((uvQ - tx + ty) * gridV) + 0.5) / gridV;
            float2 qBM = (floor((uvQ + ty) * gridV) + 0.5) / gridV;
            float2 qBR = (floor((uvQ + tx + ty) * gridV) + 0.5) / gridV;
            float tl = mix(lumWeights(srcTex.eval(qTL * res).rgb),
                lumWeights(histTex.eval(((qTL - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float tm = mix(lumWeights(srcTex.eval(qTM * res).rgb),
                lumWeights(histTex.eval(((qTM - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float tr = mix(lumWeights(srcTex.eval(qTR * res).rgb),
                lumWeights(histTex.eval(((qTR - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float ml = mix(lumWeights(srcTex.eval(qML * res).rgb),
                lumWeights(histTex.eval(((qML - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float mr = mix(lumWeights(srcTex.eval(qMR * res).rgb),
                lumWeights(histTex.eval(((qMR - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float bl = mix(lumWeights(srcTex.eval(qBL * res).rgb),
                lumWeights(histTex.eval(((qBL - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float bm = mix(lumWeights(srcTex.eval(qBM * res).rgb),
                lumWeights(histTex.eval(((qBM - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float br = mix(lumWeights(srcTex.eval(qBR * res).rgb),
                lumWeights(histTex.eval(((qBR - 0.5) * 0.985 + 0.5) * res).rgb), fb);
            float gx = -tl - 2.0 * ml - bl + tr + 2.0 * mr + br;
            float gy = -tl - 2.0 * tm - tr + bl + 2.0 * bm + br;
            float e = clamp(sqrt(gx * gx + gy * gy) * 0.25, 0.0, 1.0);
            float thr = clamp(threshold, 0.0, 1.0)
                + (h21(floor(p / 2.0) + tq) - 0.5) * 0.1;
            float v = smoothstep(thr - 0.02, thr + 0.02, e);
            float s = step(0.997, h21(floor(p) + tq));
            float outB = abs(v - s);
            return half4(half3(color.rgb * outB), 1.0);
        }
        """;

    /// <summary>
    /// Timed glitch inverter plus directional pixel sort. Each <c>interval</c> second cycle is idle for its first
    /// <c>gap</c> fraction; when active, <c>mode</c> selects what glitches: Partial picks animated horizontal bands
    /// (<c>frequency</c>, <c>speed</c>), Full takes the whole frame, Step takes pixels whose source luma lies in
    /// <c>stepMin..stepMax</c>. Glitched pixels are inverted by <c>invert</c> and, when <c>sort</c> &gt; 0, the
    /// glitched part is shifted along <c>direction</c> and rank-sorted in a 16-tap local window, blended by
    /// <c>sort</c>. Straight-RGB processing preserves source alpha and leaves transparent pixels empty.
    /// </summary>
    private const string GlitchInvertSortSkSl = """
        uniform shader srcTex;
        uniform float mode;
        uniform float interval;
        uniform float gap;
        uniform float speed;
        uniform float frequency;
        uniform float invert;
        uniform float stepMin;
        uniform float stepMax;
        uniform float direction;
        uniform float sort;
        uniform float uTime;
        uniform float2 uResolution;

        float hash11(float n) {
            return fract(sin(n * 127.1) * 43758.5453);
        }

        float luma(float3 rgb) {
            return dot(rgb, float3(0.299, 0.587, 0.114));
        }

        float3 straightRgb(half4 c) {
            float a = float(c.a);
            return a > 0.0001 ? clamp(float3(c.rgb) / a, 0.0, 1.0) : float3(0.0);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 pp = clamp(p, minCoord, maxCoord);
            half4 baseSample = srcTex.eval(pp);
            float baseAlpha = clamp(float(baseSample.a), 0.0, 1.0);
            if (baseAlpha <= 0.0001) return half4(0.0);
            float3 baseRgb = clamp(float3(baseSample.rgb) / baseAlpha, 0.0, 1.0);

            // Periodic burst gate: the first gap fraction of each interval seconds is idle.
            float period = max(interval, 0.05);
            float phase = fract(uTime / period);
            float gapAmt = clamp(gap, 0.0, 1.0);
            float active = step(gapAmt, phase);
            if (active <= 0.0001) return baseSample;

            float2 uv = pp / res;
            float spd = clamp(speed, 0.0, 4.0);
            float st = uTime * spd;
            float tick = floor(st * 8.0);
            float bands = max(frequency, 1.0);
            float band = floor(uv.y * bands + st * 0.35);
            float bandRand = hash11(band * 7.31 + tick * 17.13);

            float modeClamped = clamp(mode, 0.0, 2.0);
            float isFull = step(0.5, modeClamped) * step(modeClamped, 1.5);
            float isStep = step(1.5, modeClamped);
            float isPartial = 1.0 - isFull - isStep;

            float lo = min(clamp(stepMin, 0.0, 1.0), clamp(stepMax, 0.0, 1.0));
            float hi = max(clamp(stepMin, 0.0, 1.0), clamp(stepMax, 0.0, 1.0));
            float baseLuma = luma(baseRgb);
            float inRange = step(lo, baseLuma) * step(baseLuma, hi);

            float partial = step(0.5, bandRand);
            float mask = active * (isPartial * partial + isFull + isStep * inRange);
            if (mask <= 0.0001) return baseSample;

            float invertAmt = clamp(invert, 0.0, 1.0) * mask;
            float sortAmt = clamp(sort, 0.0, 1.0) * mask;
            if (invertAmt <= 0.0001 && sortAmt <= 0.0001) return baseSample;
            if (sortAmt <= 0.0001) {
                float3 inverted = mix(baseRgb, 1.0 - baseRgb, invertAmt);
                return half4(half3(inverted * baseAlpha), half(baseAlpha));
            }

            float angle = direction * 6.2831853;
            float2 dir = float2(cos(angle), sin(angle));
            float scale = max(res.y / 720.0, 0.05);
            // Shift the glitched part along +direction, then rank-sort locally around the shifted source point.
            float shiftRand = hash11(band * 5.71 + tick * 3.3 + 1.0);
            float shiftPx = (0.25 + 0.75 * shiftRand) * sortAmt * res.x * 0.25;
            float2 sourceP = clamp(pp - dir * shiftPx, minCoord, maxCoord);
            float3 shiftedRgb = straightRgb(srcTex.eval(sourceP));
            float run = mix(8.0, 28.0, clamp(sort, 0.0, 1.0)) * scale;
            float stride = run / 16.0;
            float target = luma(shiftedRgb);
            float darker = 0.0;
            for (int i = 0; i < 16; i++) {
                float offset = (float(i) - 7.5) * stride;
                float2 tap = clamp(sourceP + dir * offset, minCoord, maxCoord);
                darker += step(luma(straightRgb(srcTex.eval(tap))), target);
            }
            float rank = darker / 16.0;
            float2 sortedP = clamp(sourceP + dir * ((rank - 0.5) * run), minCoord, maxCoord);
            float3 sortedRgb = straightRgb(srcTex.eval(sortedP));
            float3 rgb = mix(shiftedRgb, sortedRgb, sortAmt);
            rgb = mix(rgb, 1.0 - rgb, invertAmt);
            return half4(half3(clamp(rgb, 0.0, 1.0) * baseAlpha), half(baseAlpha));
        }
        """;
}
