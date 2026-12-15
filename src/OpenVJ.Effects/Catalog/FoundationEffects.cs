using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Stage-2 foundational VJ operations: 2D affine transform, primary color grading, and separable Gaussian blur.
/// User-facing controls stay scalar (<c>Float</c>/<c>Enum</c>) so the inspector gives every control a slider,
/// modulation band, and MIDI Learn target.
/// </summary>
public static class FoundationEffects
{
    /// <summary>
    /// [Query] Declarations only: SkSL compiles on <see cref="SkSlEffect.Create"/>, never here.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
        [
            new SkSlEffect("fx.transform", "Transform", EffectCategory.Stylize, TransformSkSl,
                new EffectParam("translateX", ParamType.Float, "Translate X", 0f, -1f, 1f, 0.01f),
                new EffectParam("translateY", ParamType.Float, "Translate Y", 0f, -1f, 1f, 0.01f),
                new EffectParam("scale", ParamType.Float, "Scale", 1f, 0.1f, 4f, 0.01f),
                new EffectParam("rotate", ParamType.Float, "Rotate", 0f, -0.5f, 0.5f, 0.005f),
                new EffectParam("anchorX", ParamType.Float, "Anchor X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("anchorY", ParamType.Float, "Anchor Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("edgeMode", ParamType.Enum, "Edge Mode", 0, 0f, 2f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.color_grade", "Color Grade", EffectCategory.Stylize, ColorGradeSkSl,
                new EffectParam("brightness", ParamType.Float, "Brightness", 0f, -0.5f, 0.5f, 0.01f),
                new EffectParam("contrast", ParamType.Float, "Contrast", 1f, 0f, 2f, 0.01f),
                new EffectParam("saturation", ParamType.Float, "Saturation", 1f, 0f, 2f, 0.01f),
                new EffectParam("hue", ParamType.Float, "Hue", 0f, -0.5f, 0.5f, 0.01f),
                new EffectParam("temperature", ParamType.Float, "Temperature", 0f, -1f, 1f, 0.01f),
                new EffectParam("gamma", ParamType.Float, "Gamma", 1f, 0.2f, 3f, 0.01f),
                new EffectParam("lift", ParamType.Float, "Lift", 0f, -0.5f, 0.5f, 0.01f),
                new EffectParam("gain", ParamType.Float, "Gain", 1f, 0f, 2f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.blur", "Blur", EffectCategory.Stylize,
                [BlurHorizontalSkSl, BlurVerticalSkSl],
                [
                    new EffectParam("radius", ParamType.Float, "Radius", 8f, 0f, 48f, 0.5f),
                    new EffectParam("horizontal", ParamType.Float, "Horizontal", 1f, 0f, 2f, 0.01f),
                    new EffectParam("vertical", ParamType.Float, "Vertical", 1f, 0f, 2f, 0.01f),
                    new EffectParam("quality", ParamType.Enum, "Quality", 1, 0f, 1f, 1f),
                    new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                ],
                2),

            new SkSlEffect("fx.sharpen", "Sharpen", EffectCategory.Stylize, SharpenSkSl,
                new EffectParam("amount", ParamType.Float, "Amount", 1f, 0f, 3f, 0.01f),
                new EffectParam("radius", ParamType.Float, "Radius", 1.5f, 0.5f, 6f, 0.25f),
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.05f, 0f, 0.5f, 0.005f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.bloom", "Bloom", EffectCategory.Stylize, BloomSkSl,
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.6f, 0f, 1f, 0.01f),
                new EffectParam("intensity", ParamType.Float, "Intensity", 0.8f, 0f, 2f, 0.01f),
                new EffectParam("radius", ParamType.Float, "Radius", 8f, 1f, 48f, 0.5f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.metaballs", "Metaballs", EffectCategory.Stylize, MetaballsSkSl,
                new EffectParam("radius", ParamType.Float, "Radius", 24f, 4f, 96f, 1f),
                new EffectParam("threshold", ParamType.Float, "Threshold", 0.35f, 0f, 1f, 0.005f),
                new EffectParam("wobble", ParamType.Float, "Wobble", 0.4f, 0f, 1f, 0.01f),
                new EffectParam("amount", ParamType.Float, "Amount", 1f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.gradient_map", "Gradient Map", EffectCategory.Stylize, GradientMapSkSl,
                new EffectParam("channel", ParamType.Enum, "Channel", 0, 0f, 4f, 1f, EnumLabels: ["Luma", "R", "G", "B", "Alpha"]),
                new EffectParam("offset", ParamType.Float, "Offset", 0f, -2f, 2f, 0.005f),
                new EffectParam("scale", ParamType.Float, "Scale", 1f, 0.1f, 8f, 0.01f),
                new EffectParam("wrap", ParamType.Enum, "Wrap", 1, 0f, 2f, 1f, EnumLabels: ["Clamp", "Repeat", "PingPong"]),
                new EffectParam("amount", ParamType.Float, "Mix", 1f, 0f, 1f, 0.01f),
                new EffectParam("gradient", ParamType.Gradient, "Gradient", GradientPresets.Thermal),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
        ];
    }

    /// <summary>Inverse 2D affine UV transform with aspect-preserving rotation and Transparent/Clamp/Mirror edges.</summary>
    private const string TransformSkSl = """
        uniform shader srcTex;
        uniform float translateX;
        uniform float translateY;
        uniform float scale;
        uniform float rotate;
        uniform float anchorX;
        uniform float anchorY;
        uniform float edgeMode;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            float2 anchor = float2(anchorX, anchorY);
            // Rotate in height-normalized isotropic space so wide frames do not shear.
            float2 aspect = float2(res.x / res.y, 1.0);
            float2 q = (uv - float2(translateX, translateY) - anchor) * aspect;
            float angle = -rotate * 6.2831853;
            float cs = cos(angle);
            float sn = sin(angle);
            float2 rotated = float2(q.x * cs - q.y * sn, q.x * sn + q.y * cs);
            float2 srcUv = (rotated / aspect) / max(scale, 0.001) + anchor;

            if (edgeMode < 0.5) {
                if (srcUv.x < 0.0 || srcUv.x > 1.0 || srcUv.y < 0.0 || srcUv.y > 1.0)
                    return half4(0.0);
                return srcTex.eval(srcUv * res);
            }

            if (edgeMode < 1.5)
                return srcTex.eval(clamp(srcUv, 0.0, 1.0) * res);

            // Ping-pong mirror fold handles both negative and >1 UVs without mod() sign pitfalls.
            float2 m = srcUv - 2.0 * floor(srcUv * 0.5);
            m = min(m, 2.0 - m);
            return srcTex.eval(m * res);
        }
        """;

    /// <summary>Primary colour grade operating in straight RGB so premultiplied alpha edges stay valid.</summary>
    private const string ColorGradeSkSl = """
        uniform shader srcTex;
        uniform float brightness;
        uniform float contrast;
        uniform float saturation;
        uniform float hue;
        uniform float temperature;
        uniform float gamma;
        uniform float lift;
        uniform float gain;
        uniform float2 uResolution;

        half4 main(float2 p) {
            half4 c = srcTex.eval(p);
            float a = float(c.a);
            if (a <= 0.0001)
                return half4(0.0);

            float3 rgb = clamp(float3(c.r, c.g, c.b) / a, 0.0, 1.0);
            rgb = clamp(rgb * gain + lift * (1.0 - rgb), 0.0, 1.0);
            rgb = pow(max(rgb, float3(0.0)), float3(1.0 / max(gamma, 0.01)));
            rgb = clamp(rgb * float3(1.0 + temperature * 0.25, 1.0, 1.0 - temperature * 0.25), 0.0, 1.0);
            rgb = (rgb - 0.5) * contrast + 0.5 + brightness;

            // Rodrigues rotation around the achromatic diagonal preserves greyscale neutrals.
            float angle = hue * 6.2831853;
            float cs = cos(angle);
            float sn = sin(angle);
            float3 k = float3(0.57735027);
            float3 kCross = float3(
                k.y * rgb.z - k.z * rgb.y,
                k.z * rgb.x - k.x * rgb.z,
                k.x * rgb.y - k.y * rgb.x);
            rgb = rgb * cs + kCross * sn + k * dot(k, rgb) * (1.0 - cs);

            float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
            rgb = clamp(mix(float3(luma), rgb, saturation), 0.0, 1.0);
            return half4(half3(rgb * a), c.a);
        }
        """;

    /// <summary>Pass 1: horizontal Gaussian into a half-res intermediate (<c>tempDivisor = 2</c>).</summary>
    private const string BlurHorizontalSkSl = """
        uniform shader srcTex;
        uniform float radius;
        uniform float horizontal;
        uniform float vertical;
        uniform float quality;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 centre = p * 2.0;
            float use9 = step(0.5, quality);
            float r = clamp(radius, 0.0, 48.0) * clamp(horizontal, 0.0, 2.0) * (res.y / 720.0);
            float stepPx = r / mix(2.0, 4.0, use9);
            float sigma = mix(1.1, 2.0, use9);
            float maxTap = mix(2.5, 4.5, use9);
            float2 maxCoord = max(res - 0.5, float2(0.5));

            float4 acc = float4(0.0);
            float total = 0.0;
            for (int i = -4; i <= 4; i++) {
                float d = abs(float(i));
                float active = step(d, maxTap);
                float w = exp(-0.5 * (d * d) / (sigma * sigma)) * active;
                float2 pos = clamp(centre + float2(float(i) * stepPx, 0.0), float2(0.5), maxCoord);
                half4 s = srcTex.eval(pos);
                acc += float4(s.r, s.g, s.b, s.a) * w;
                total += w;
            }
            return half4(acc / max(total, 0.0001));
        }
        """;

    /// <summary>Pass 2: vertical Gaussian reading the half-res intermediate back into the full-res target.</summary>
    private const string BlurVerticalSkSl = """
        uniform shader srcTex;
        uniform float radius;
        uniform float horizontal;
        uniform float vertical;
        uniform float quality;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 halfRes = max(uResolution * 0.5, float2(1.0));
            float2 centre = p * 0.5;
            float use9 = step(0.5, quality);
            float r = clamp(radius, 0.0, 48.0) * clamp(vertical, 0.0, 2.0) * (max(uResolution.y, 1.0) / 720.0) * 0.5;
            float stepPx = r / mix(2.0, 4.0, use9);
            float sigma = mix(1.1, 2.0, use9);
            float maxTap = mix(2.5, 4.5, use9);
            float2 maxCoord = max(halfRes - 0.5, float2(0.5));

            float4 acc = float4(0.0);
            float total = 0.0;
            for (int i = -4; i <= 4; i++) {
                float d = abs(float(i));
                float active = step(d, maxTap);
                float w = exp(-0.5 * (d * d) / (sigma * sigma)) * active;
                float2 pos = clamp(centre + float2(0.0, float(i) * stepPx), float2(0.5), maxCoord);
                half4 s = srcTex.eval(pos);
                acc += float4(s.r, s.g, s.b, s.a) * w;
                total += w;
            }
            return half4(acc / max(total, 0.0001));
        }
        """;

    private const string GradientMapSkSl = """
        uniform shader srcTex;
        uniform float channel;
        uniform float offset;
        uniform float scale;
        uniform float wrap;
        uniform float amount;
        uniform float4 uGradColors[8];
        uniform float uGradPos[8];
        uniform float uGradCount;
        uniform float uGradStep;
        uniform float2 uResolution;

        float wrapT(float x, int mode) {
            if (mode == 1) return fract(x);
            if (mode == 2) {
                float p = fract(x * 0.5) * 2.0;
                return p > 1.0 ? 2.0 - p : p;
            }
            return clamp(x, 0.0, 1.0);
        }

        float4 evalGradient(float t) {
            float4 col = uGradColors[0];
            for (int i = 1; i < 8; i++) {
                if (float(i) < uGradCount) {
                    float p0 = uGradPos[i - 1];
                    float p1 = uGradPos[i];
                    float span = p1 - p0;
                    float w = span > 0.0001 ? clamp((t - p0) / span, 0.0, 1.0) : step(p1, t);
                    col = mix(col, uGradColors[i], mix(w, step(p1, t), uGradStep));
                }
            }
            return col;
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            half4 c = srcTex.eval(clamp(p, float2(0.5), max(res - 0.5, float2(0.5))));
            float a = float(c.a);
            float3 rgb = a > 0.0001 ? clamp(float3(c.rgb) / a, 0.0, 1.0) : float3(0.0);

            int ch = int(floor(channel + 0.5));
            float srcScalar = dot(rgb, float3(0.299, 0.587, 0.114));
            if (ch == 1) srcScalar = rgb.r;
            else if (ch == 2) srcScalar = rgb.g;
            else if (ch == 3) srcScalar = rgb.b;
            else if (ch == 4) srcScalar = a;

            float t = wrapT(srcScalar * max(scale, 0.001) + offset, int(floor(wrap + 0.5)));
            float4 mapped = evalGradient(t);
            float mixAmt = clamp(amount, 0.0, 1.0);
            float outA = clamp(mix(a, a * mapped.a, mixAmt), 0.0, 1.0);
            float3 outRgb = mix(rgb, clamp(mapped.rgb, 0.0, 1.0), mixAmt) * outA;
            return half4(half3(outRgb), half(outA));
        }
        """;

    /// <summary>
    /// Artifact-controlled unsharp masking: detail is the center minus a Gaussian-weighted ring blur at
    /// <c>radius</c>, gated by local luma contrast so flat/noisy areas are left alone (<c>threshold</c>),
    /// amplified by <c>amount</c>, then clamped per channel to the sampled neighborhood's min/max extended
    /// by half the local range, and to the center alpha. The clamp is the anti-halo step: detail inside the
    /// neighborhood range is enhanced freely, overshoot past the extrema (the visible halo) is bounded,
    /// and premultiplied range is preserved.
    /// </summary>
    private const string SharpenSkSl = """
        uniform shader srcTex;
        uniform float amount;
        uniform float radius;
        uniform float threshold;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 lo = float2(0.5);
            float2 hi = max(res - 0.5, float2(0.5));
            float r = clamp(radius, 0.5, 6.0) * (res.y / 720.0);
            half4 c0 = srcTex.eval(clamp(p, lo, hi));
            float3 mn = float3(c0.r, c0.g, c0.b);
            float3 mx = mn;
            float lumC = dot(mn, vec3(0.299, 0.587, 0.114));
            float lumMn = lumC;
            float lumMx = lumC;
            float4 blur = float4(c0) * 0.28;
            for (int i = 0; i < 8; i++) {
                float ang = float(i) * 0.7853981634;
                float2 off = vec2(cos(ang), sin(ang)) * r;
                half4 s = srcTex.eval(clamp(p + off, lo, hi));
                float w = (i == 0 || i == 2 || i == 4 || i == 6) ? 0.12 : 0.06;
                blur += float4(s) * w;
                mn = min(mn, float3(s.r, s.g, s.b));
                mx = max(mx, float3(s.r, s.g, s.b));
                float lum = dot(float3(s.r, s.g, s.b), vec3(0.299, 0.587, 0.114));
                lumMn = min(lumMn, lum);
                lumMx = max(lumMx, lum);
            }
            float gate = smoothstep(clamp(threshold, 0.0, 0.5), clamp(threshold, 0.0, 0.5) + 0.05,
                lumMx - lumMn);
            float4 sharpened = float4(c0) + (float4(c0) - blur) * (clamp(amount, 0.0, 3.0) * gate);
            float3 range = mx - mn;
            float3 rgb = clamp(float3(sharpened.r, sharpened.g, sharpened.b),
                mn - range * 0.5, mx + range * 0.5);
            rgb = clamp(rgb, float3(0.0), float3(c0.a));
            return half4(half3(rgb), c0.a);
        }
        """;

    /// <summary>
    /// Screen metaballs over the live frame: every bright pixel becomes a field source, so nearby regions
    /// merge into liquid blobs where the Gaussian-weighted potential of the frame's own luma crosses
    /// <c>threshold</c> (lower threshold = targets glue together harder). The sample center boils under
    /// smooth animated noise (<c>wobble</c>), a field-gradient specular shades the liquid surface, the
    /// sharp center color carries the blob interior (blurred color only bleeds at the edge, micro-detail
    /// is boosted back, a rim line defines the boundary) so goo stays crisp instead of smearing, and
    /// outside the field the source is dimmed so blobs read as floating liquid. One pass: center + two
    /// rings of taps.
    /// </summary>
    private const string MetaballsSkSl = """
        uniform shader srcTex;
        uniform float radius;
        uniform float threshold;
        uniform float wobble;
        uniform float amount;
        uniform float uTime;
        uniform float2 uResolution;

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
            float2 res = max(uResolution, float2(1.0));
            float2 lo = float2(0.5);
            float2 hi = max(res - 0.5, float2(0.5));
            float r = clamp(radius, 4.0, 96.0) * (res.y / 720.0);
            // Boiling surface: smooth animated offset of the sample center.
            float2 nq = (p / res) * float2(res.x / res.y, 1.0) * 4.0 + float2(uTime * 0.25, uTime * 0.19);
            float2 wob = (vec2(valueNoise(nq), valueNoise(nq + float2(31.7, 17.3))) - 0.5)
                * clamp(wobble, 0.0, 1.0) * r * 0.6;
            float2 pc = clamp(p + wob, lo, hi);
            half4 c0 = srcTex.eval(pc);
            float4 blur = float4(c0) * 0.34;
            float px = 0.0;
            float nx = 0.0;
            float py = 0.0;
            float ny = 0.0;
            for (int i = 0; i < 16; i++) {
                int k = i < 8 ? i : i - 8;
                float dist = i < 8 ? r * 0.5 : r;
                float w = i < 8 ? 0.045 : 0.0375;
                float ang = float(k) * 0.7853981634;
                vec2 off = vec2(cos(ang), sin(ang)) * dist;
                half4 s = srcTex.eval(clamp(pc + off, lo, hi));
                blur += float4(s) * w;
                if (i == 0) px = dot(float3(s.r, s.g, s.b), vec3(0.299, 0.587, 0.114));
                if (i == 4) nx = dot(float3(s.r, s.g, s.b), vec3(0.299, 0.587, 0.114));
                if (i == 2) py = dot(float3(s.r, s.g, s.b), vec3(0.299, 0.587, 0.114));
                if (i == 6) ny = dot(float3(s.r, s.g, s.b), vec3(0.299, 0.587, 0.114));
            }
            float field = dot(float3(blur.r, blur.g, blur.b), vec3(0.299, 0.587, 0.114));
            float thr = clamp(threshold, 0.0, 1.0);
            float mask = smoothstep(thr - 0.03, thr + 0.03, field);
            float gx = px - nx;
            float gy = py - ny;
            float spec = clamp(0.5 - (gx + gy) * 1.5, 0.0, 1.0);
            float shade = 0.55 + 0.8 * spec;
            // Crisp body: sharp center color deep inside the blob, blurred color only near the edge
            // (bleed into transparency), micro-detail boosted back, bright rim line on the boundary.
            float3 sharpMix = mix(float3(blur.r, blur.g, blur.b), float3(c0.r, c0.g, c0.b),
                smoothstep(thr, thr + 0.15, field));
            float3 detail = (float3(c0.r, c0.g, c0.b) - float3(blur.r, blur.g, blur.b)) * 0.6;
            float rim = smoothstep(thr - 0.015, thr + 0.015, field)
                * (1.0 - smoothstep(thr + 0.015, thr + 0.09, field));
            float gooA = clamp(max(float(c0.a), mask), 0.0, 1.0);
            float3 liquidRgb = sharpMix * shade + detail * mask + float3(1.0) * rim * 0.25;
            float4 liquid = float4(liquidRgb, gooA);
            float4 goo = mix(float4(float3(c0.r, c0.g, c0.b) * 0.35, c0.a), liquid, mask);
            float4 outColor = mix(float4(c0), goo, clamp(amount, 0.0, 1.0));
            float3 rgb = clamp(float3(outColor.r, outColor.g, outColor.b),
                float3(0.0), float3(outColor.a));
            return half4(half3(rgb), half(outColor.a));
        }
        """;

    // Single-pass bloom: a 5x5 Gaussian blur over bright pixels (brightness = max RGB channel, above threshold)
    // added to the straight-RGB source; alpha is preserved and transparent pixels stay empty. Radius is in
    // pixels at 720p and scales with frame height.
    private const string BloomSkSl = """
        uniform shader srcTex;
        uniform float threshold;
        uniform float intensity;
        uniform float radius;
        uniform float2 uResolution;

        float3 brightRgb(float2 p, float2 minCoord, float2 maxCoord, float threshold) {
            half4 c = srcTex.eval(clamp(p, minCoord, maxCoord));
            float a = float(c.a);
            if (a <= 0.0001) return float3(0.0);
            float3 rgb = clamp(float3(c.rgb) / a, 0.0, 1.0);
            float peak = max(rgb.r, max(rgb.g, rgb.b));
            if (peak <= threshold) return float3(0.0);
            float gate = clamp((peak - threshold) / max(1.0 - threshold, 0.0001), 0.0, 1.0);
            return rgb * gate;
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 q = clamp(p, minCoord, maxCoord);
            half4 c = srcTex.eval(q);
            float a = clamp(float(c.a), 0.0, 1.0);
            if (a <= 0.0001) return half4(0.0);
            float3 base = float3(c.rgb) / a;

            float thr = clamp(threshold, 0.0, 1.0);
            float r = clamp(radius, 1.0, 48.0) * (res.y / 720.0);
            float stepPx = r * 0.45;
            float3 acc = float3(0.0);
            float total = 0.0;
            for (int y = -2; y <= 2; y++) {
                for (int x = -2; x <= 2; x++) {
                    float w = exp(-0.35 * float(x * x + y * y));
                    float2 pos = q + float2(float(x), float(y)) * stepPx;
                    acc += brightRgb(pos, minCoord, maxCoord, thr) * w;
                    total += w;
                }
            }
            float3 glow = acc / max(total, 0.0001);
            float3 outRgb = clamp(base + glow * clamp(intensity, 0.0, 2.0), 0.0, 1.0);
            return half4(half3(outRgb * a), half(a));
        }
        """;
}
