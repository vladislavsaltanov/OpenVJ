using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Feedback pack (spec §7.4): five history-ring effects. Every pass declares the <c>srcTex</c> child the
/// <c>DrawPass</c> seam binds plus the history children exposed by <c>DrawPass2</c> / <c>DrawPassHistory</c>, and
/// <see cref="SkSlEffect.WithHistory"/> makes the engine keep that ring alive. One-frame techniques keep their
/// local approximations; ghost and slit-scan read distinct committed frames.
/// </summary>
public static class FeedbackEffects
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
            // decay keeps the streak alive across frames, zoom/rotate bend where the streak comes from.
            new SkSlEffect("fx.trails", "Trails", EffectCategory.Feedback, TrailsSkSl,
                new EffectParam("decay", ParamType.Float, "Decay", 0.86f, 0.80f, 0.99f, 0.001f),
                new EffectParam("zoom", ParamType.Float, "Zoom", 1.01f, 0.9f, 1.1f, 0.001f),
                new EffectParam("rotate", ParamType.Float, "Rotate", 0f, -0.25f, 0.25f, 0.001f),
                new EffectParam("blend", ParamType.Float, "Blend", 0.5f),
                new EffectParam("alphaCleanup", ParamType.Float, "Alpha Cleanup (s)", 0f, 0f, 10f, 0.05f),
                new EffectParam("alphaThreshold", ParamType.Float, "Old Alpha Threshold", 0f, 0f, 1f, 0.005f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam("uDeltaTime", ParamType.Float, "Delta Time", 0f, 0f, 5f, 0.001f, AutoDriven: true))
                .WithHistory(1),

            new SkSlEffect("fx.datamosh_lite", "Datamosh Lite", EffectCategory.Feedback, DatamoshSkSl,
                new EffectParam("flow", ParamType.Float, "Flow", 0.35f),
                new EffectParam("blockSize", ParamType.Float, "Block Size", 16f, 4f, 64f, 1f),
                new EffectParam("smear", ParamType.Float, "Smear", 0.5f),
                new EffectParam("respawn", ParamType.Float, "Respawn", 0.25f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            new FrameHoldEffect(),

            // Eight taps: the ring depth the table asks for, even though one frame is what a pass can bind.
            new SkSlEffect("fx.ghost", "Ghost", EffectCategory.Feedback, GhostSkSl,
                new EffectParam("copies", ParamType.Float, "Copies", 4f, 2f, 8f, 1f),
                new EffectParam("spread", ParamType.Float, "Spread", 0.25f),
                new EffectParam("opacityCurve", ParamType.Float, "Opacity Curve", 0.5f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(8),

            new SkSlEffect("fx.slit_scan", "Slit Scan", EffectCategory.Feedback, SlitScanSkSl,
                new EffectParam("timeWindow", ParamType.Float, "Time Window", 0.5f),
                new EffectParam("slices", ParamType.Float, "Slices", 8f, 2f, 24f, 1f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(8),

            // Resonant sibling of slit-scan: a one-frame ring records this node's own output (see GraphScheduler),
            // so each band tears the previous output instead of sampling clean input history. Deliberately unstable.
            new SkSlEffect("fx.slit_glitch", "Slit Glitch", EffectCategory.Feedback, SlitGlitchSkSl,
                new EffectParam("timeWindow", ParamType.Float, "Time Window", 0.5f),
                new EffectParam("slices", ParamType.Float, "Slices", 8f, 2f, 24f, 1f),
                new EffectParam("shear", ParamType.Float, "Shear", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            // Slit glitch plus in-loop invert and animated noise warp: the inverted output is what the one-frame
            // ring records, so recirculating bands strobe between normal and inverted every frame.
            new SkSlEffect("fx.slit_invert_warp", "Slit Invert Warp", EffectCategory.Feedback, SlitInvertWarpSkSl,
                new EffectParam("timeWindow", ParamType.Float, "Time Window", 0.5f),
                new EffectParam("slices", ParamType.Float, "Slices", 8f, 2f, 24f, 1f),
                new EffectParam("shear", ParamType.Float, "Shear", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("invert", ParamType.Float, "Invert", 0.8f, 0f, 1f, 0.01f),
                new EffectParam("warp", ParamType.Float, "Warp", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),
        ];
    }

    /// <summary>
    /// Spec §7.4: dst = mix(src, hist · transform, decay). <c>zoom</c>/<c>rotate</c> scale the inverse transform
    /// about the frame centre; <c>blend</c> tilts the history sample between the transformed and the plain one,
    /// so a video-feedback artist can trade the spiral for a flat smear.
    /// </summary>
    private const string TrailsSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float decay;
        uniform float zoom;
        uniform float rotate;
        uniform float blend;
        uniform float alphaCleanup;
        uniform float alphaThreshold;
        uniform float uDeltaTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 size = max(uResolution, float2(1.0));
            float2 aspect = float2(size.x / size.y, 1.0);
            float2 centred = (p / size - 0.5) * aspect;
            float angle = rotate * 6.2831853;
            float ca = cos(angle);
            float sa = sin(angle);
            // Inverse zoom/rotate in isotropic coordinates so wide frames rotate cleanly without shear.
            float2 q = float2(centred.x * ca - centred.y * sa, centred.x * sa + centred.y * ca) / max(zoom, 0.001);
            float2 uv = q / aspect + 0.5;
            float inBounds = step(0.0, uv.x) * step(uv.x, 1.0) * step(0.0, uv.y) * step(uv.y, 1.0);
            half4 src = srcTex.eval(p);
            float4 src4 = float4(src.r, src.g, src.b, src.a);
            half4 turnedSample = histTex.eval(clamp(uv, float2(0.0), float2(1.0)) * size);
            // Zero border samples outside [0..1] instead of repeating edge streaks from Clamp sampling.
            float4 turned = mix(float4(0.0, 0.0, 0.0, src4.a),
                float4(turnedSample.r, turnedSample.g, turnedSample.b, turnedSample.a), inBounds);
            half4 plainSample = histTex.eval(p);
            float4 plain = float4(plainSample.r, plainSample.g, plainSample.b, plainSample.a);
            float4 history = mix(plain, turned, clamp(blend, 0.0, 1.0));
            // Tunable alpha cleanup while keeping the alpha feedback that gives trails their floatiness:
            // drop history below the old-alpha threshold, then fade only the alpha excess above live input over
            // alphaCleanup seconds, scaling history colour with it to stay premultiplied. Zero = original look.
            float keepOld = step(alphaThreshold, history.a);
            history = history * keepOld;
            if (alphaCleanup > 0.0) {
                float cleanup = exp(-max(uDeltaTime, 0.0) / max(alphaCleanup, 0.001));
                float excess = max(history.a - src4.a, 0.0);
                float cleanedAlpha = history.a - excess * (1.0 - cleanup);
                history = history * (history.a > 0.00001 ? cleanedAlpha / history.a : 0.0);
            }
            // decay 0.80-0.99 is the spec range; nudge sub-LSB deltas so 8-bit RGBA8 never locks stale trails.
            float d = clamp(decay, 0.0, 0.99);
            float4 diff = src4 - history;
            float4 outColor = mix(src4, history, d);
            // The 0.001 floor catches the final 1/255 residue that 0.004 missed and left stuck forever.
            float4 needsStep = step(float4(0.001), abs(diff)) * step(abs(outColor - history), float4(0.002));
            float4 nudged = history + clamp(diff, float4(-0.0024), float4(0.0024));
            outColor = mix(outColor, nudged, needsStep);
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    /// <summary>
    /// Block displacement plus a smear mix in ONE pass. The spec's two-pass version block-matches between frames;
    /// the pass seam binds a single history frame, so the per-cell motion vector is a pseudo-random offset into
    /// that frame and the "respawn" interval only decides how often the vectors are redrawn. Phase-2 seam: a real
    /// block match needs a previous-frame read plus a temp pass, which history cannot combine.
    /// </summary>
    private const string DatamoshSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float flow;
        uniform float blockSize;
        uniform float smear;
        uniform float respawn;
        uniform float uTime;
        uniform float2 uResolution;

        float hash21(float2 p) {
            return fract(sin(dot(p, float2(127.1, 311.7))) * 43758.5453);
        }

        half4 main(float2 p) {
            float2 frame = max(uResolution, float2(1.0));
            float block = clamp(blockSize, 4.0, 64.0) * (uResolution.y / 720.0);
            float2 cell = floor(p / block);
            float tick = floor(uTime * mix(0.5, 8.0, clamp(respawn, 0.0, 1.0)));
            float r1 = hash21(cell + float2(tick, 0.0));
            float r2 = hash21(cell + float2(0.0, tick));
            float2 dir = float2(cos(r1 * 6.2831853), sin(r2 * 6.2831853));
            // Each cell drags a block from the previous frame along its own vector; clamped to the frame so a
            // grazing vector cannot sample outside the history texture.
            float2 moved = clamp((cell + 0.5) * block + dir * (clamp(flow, 0.0, 1.0) * block * 2.0),
                float2(0.0), frame);
            half4 carried = histTex.eval(moved);
            half4 src = srcTex.eval(p);
            float4 outColor = mix(
                float4(src.r, src.g, src.b, src.a),
                float4(carried.r, carried.g, carried.b, carried.a),
                clamp(smear, 0.0, 1.0));
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    private const string HistoryChildrenSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform shader histTex2;
        uniform shader histTex3;
        uniform shader histTex4;
        uniform shader histTex5;
        uniform shader histTex6;
        uniform shader histTex7;
        uniform shader histTex8;

        half4 historyFrame(float2 p, float index) {
            if (index < 0.5) return histTex.eval(p);
            if (index < 1.5) return histTex2.eval(p);
            if (index < 2.5) return histTex3.eval(p);
            if (index < 3.5) return histTex4.eval(p);
            if (index < 4.5) return histTex5.eval(p);
            if (index < 5.5) return histTex6.eval(p);
            if (index < 6.5) return histTex7.eval(p);
            return histTex8.eval(p);
        }
        """;

    /// <summary>
    /// Copies 2..8 of the frame with a decaying weight. Copy <c>i</c> reads committed frame <c>i</c>; angular
    /// offsets come from <c>spread</c>, and <c>opacityCurve</c> bends the fade from linear towards hold-then-drop.
    /// </summary>
    private const string GhostSkSl = HistoryChildrenSkSl + """
        uniform float copies;
        uniform float spread;
        uniform float opacityCurve;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 size = max(uResolution, float2(1.0));
            float count = clamp(floor(copies), 2.0, 8.0);
            half4 first = srcTex.eval(p);
            float4 acc = float4(first.r, first.g, first.b, first.a);
            float weightSum = 1.0;
            for (int i = 1; i < 8; i++) {
                if (float(i) >= count) break;
                float t = float(i) / 8.0;
                float w = pow(1.0 - t, mix(1.0, 0.35, clamp(opacityCurve, 0.0, 1.0)));
                float2 dir = float2(cos(t * 6.2831853), sin(t * 6.2831853));
                half4 tap = historyFrame(p + dir * (spread * size.x * 0.05 * float(i)), float(i - 1));
                acc = acc + float4(tap.r, tap.g, tap.b, tap.a) * w;
                weightSum = weightSum + w;
            }
            float4 outColor = acc / max(weightSum, 0.0001);
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    /// <summary>
    /// Horizontal bands, each showing a different committed moment. <c>timeWindow</c> narrows the accessible
    /// history range; zero is a true live bypass. Bands slide with <c>uTime</c> so the pattern stays alive.
    /// </summary>
    private const string SlitScanSkSl = HistoryChildrenSkSl + """
        uniform float timeWindow;
        uniform float slices;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 size = max(uResolution, float2(1.0));
            float count = clamp(floor(slices), 2.0, 24.0);
            float band = floor(clamp(p.y / size.y, 0.0, 0.999) * count);
            float phase = fract(band / count + uTime * 0.2);
            float window = clamp(timeWindow, 0.0, 1.0);
            float moment = phase * mix(1.0, 8.0, window);
            float index = floor(moment);
            float next = min(index + 1.0, 7.0);
            half4 past = mix(historyFrame(p, index), historyFrame(p, next), fract(moment));
            half4 live = srcTex.eval(p);
            float4 outColor = mix(
                float4(live.r, live.g, live.b, live.a),
                float4(past.r, past.g, past.b, past.a),
                smoothstep(0.0, 0.125, window));
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    /// <summary>
    /// The pre-isolation slit-scan look, kept as its own node: bands sample the previous <em>output</em> frame
    /// displaced vertically by band phase, plus a per-band horizontal tear redrawn on a coarse time tick. Because
    /// the one-frame ring records this node's output, tears feed themselves and the pattern keeps evolving on a
    /// static input — resonance by design, unlike <c>fx.slit_scan</c> which reads clean committed input frames.
    /// </summary>
    private const string SlitGlitchSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float timeWindow;
        uniform float slices;
        uniform float shear;
        uniform float uTime;
        uniform float2 uResolution;

        float hash11(float n) {
            return fract(sin(n * 127.1) * 43758.5453);
        }

        half4 main(float2 p) {
            float2 size = max(uResolution, float2(1.0));
            float count = clamp(floor(slices), 2.0, 24.0);
            float band = floor(clamp(p.y / size.y, 0.0, 0.999) * count);
            float phase = fract(band / count + uTime * 0.05);
            float window = clamp(timeWindow, 0.0, 1.0);
            float amt = clamp(shear, 0.0, 1.0) * window;
            float tick = floor(uTime * 24.0);
            float tear = (hash11(band * 17.0 + tick * 131.0) - 0.5) * amt * size.x * 0.25;
            float2 q = clamp(p + float2(tear, phase * amt * size.y), float2(0.0), size);
            half4 past = histTex.eval(q);
            half4 live = srcTex.eval(p);
            float4 outColor = mix(
                float4(live.r, live.g, live.b, live.a),
                float4(past.r, past.g, past.b, past.a),
                clamp(phase * mix(0.35, 1.0, window), 0.0, 1.0));
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    /// <summary>
    /// <c>fx.slit_glitch</c> with two additions in the same pass: an animated two-octave value-noise warp bends
    /// every sample point (the <c>fx.noise_displace</c> recipe at glitch scale), and the sampled values are
    /// flipped directly (the <c>fx.invert</c> recipe). The inverted output is the frame the
    /// one-frame ring records, so bands recirculate through the inversion and strobe frame-by-frame.
    /// </summary>
    private const string SlitInvertWarpSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float timeWindow;
        uniform float slices;
        uniform float shear;
        uniform float invert;
        uniform float warp;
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
            // Animated noise warp: bend the sample point before banding so live and past tear together.
            float2 warpQ = (p / size) * float2(size.x / size.y, 1.0) * 3.0
                + float2(uTime * 0.35, uTime * 0.23);
            float2 warpOff = float2(17.3, 9.7);
            float nx = valueNoise(warpQ) * 0.67 + valueNoise(warpQ * 2.03) * 0.33;
            float ny = valueNoise(warpQ + warpOff) * 0.67 + valueNoise((warpQ + warpOff) * 2.03) * 0.33;
            float2 delta = (float2(nx, ny) - 0.5) * 2.0 * (clamp(warp, 0.0, 1.0) * size.y * 0.12);
            float2 w = p + delta;
            float count = clamp(floor(slices), 2.0, 24.0);
            float band = floor(clamp(w.y / size.y, 0.0, 0.999) * count);
            float phase = fract(band / count + uTime * 0.05);
            float window = clamp(timeWindow, 0.0, 1.0);
            float amt = clamp(shear, 0.0, 1.0) * window;
            float tick = floor(uTime * 24.0);
            float tear = (hash11(band * 17.0 + tick * 131.0) - 0.5) * amt * size.x * 0.25;
            float2 q = clamp(w + float2(tear, phase * amt * size.y), float2(0.0), size);
            half4 past = histTex.eval(q);
            half4 live = srcTex.eval(clamp(w, float2(0.0), size));
            float4 outColor = mix(
                float4(live.r, live.g, live.b, live.a),
                float4(past.r, past.g, past.b, past.a),
                clamp(phase * mix(0.35, 1.0, window), 0.0, 1.0));
            // Flip sampled values directly (like fx.invert): unpremultiplying here dims semi-transparent
            // bands instead of flipping them. The recorded output strobes next frame either way.
            float3 rgb = float3(outColor.r, outColor.g, outColor.b);
            rgb = mix(rgb, 1.0 - rgb, clamp(invert, 0.0, 1.0));
            outColor = float4(rgb, outColor.a);
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;
}
