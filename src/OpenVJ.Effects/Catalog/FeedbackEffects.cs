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
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            new SkSlEffect("fx.datamosh_lite", "Datamosh Lite", EffectCategory.Feedback, DatamoshSkSl,
                new EffectParam("flow", ParamType.Float, "Flow", 0.35f),
                new EffectParam("blockSize", ParamType.Float, "Block Size", 16f, 4f, 64f, 1f),
                new EffectParam("smear", ParamType.Float, "Smear", 0.5f),
                new EffectParam("respawn", ParamType.Float, "Respawn", 0.25f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

            new SkSlEffect("fx.frame_hold", "Frame Hold", EffectCategory.Feedback, FrameHoldSkSl,
                new EffectParam("holdSec", ParamType.Float, "Hold", 0.5f, 0.05f, 4f),
                new EffectParam("release", ParamType.Toggle, "Release", false, 0f, 1f, 1f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithHistory(1),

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
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 size = max(uResolution, float2(1.0));
            float2 centred = p / size - 0.5;
            float angle = rotate * 6.2831853;
            float ca = cos(angle);
            float sa = sin(angle);
            // Inverse zoom/rotate: where this pixel sat in the previous frame.
            float2 q = float2(centred.x * ca - centred.y * sa, centred.x * sa + centred.y * ca) / max(zoom, 0.001);
            half4 turned = histTex.eval((q + 0.5) * size);
            half4 plain = histTex.eval(p);
            float4 history = mix(
                float4(plain.r, plain.g, plain.b, plain.a),
                float4(turned.r, turned.g, turned.b, turned.a),
                clamp(blend, 0.0, 1.0));
            half4 src = srcTex.eval(p);
            // decay 0.80-0.99 is the spec range: below 0.8 the streak dies in a frame, above 0.99 it never clears.
            float4 outColor = mix(
                float4(src.r, src.g, src.b, src.a),
                history,
                clamp(decay, 0.0, 0.99));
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

    /// <summary>
    /// Re-feeds the previous frame while the trigger is down. A true capture owns its own texture (phase-2 seam:
    /// freeze one frame and crossfade back); the ring only offers the previous frame, so holding re-feeds it and
    /// the chain freezes asymptotically. <c>holdSec</c> paces the fade-in instead of snapping on the grab.
    /// </summary>
    private const string FrameHoldSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float holdSec;
        uniform float release;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            half4 live = srcTex.eval(p);
            half4 held = histTex.eval(p);
            float holding = 1.0 - step(0.5, release);
            float span = max(holdSec, 0.001);
            float ramp = smoothstep(0.0, 0.25, fract(uTime / span));
            float4 outColor = mix(
                float4(live.r, live.g, live.b, live.a),
                float4(held.r, held.g, held.b, held.a),
                clamp(holding * ramp, 0.0, 1.0));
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
                // Copies past the declared count weigh nothing: SkSL wants a constant loop bound, so the
                // cut-off lives in the weight, not in the loop.
                float on = step(float(i) + 0.5, count);
                float t = float(i) / 8.0;
                float w = pow(1.0 - t, mix(1.0, 0.35, clamp(opacityCurve, 0.0, 1.0))) * on;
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
            float phase = fract(band / count + uTime * 0.05);
            float window = clamp(timeWindow, 0.0, 1.0);
            float moment = phase * mix(1.0, 8.0, window);
            float index = floor(moment);
            float next = min(index + 1.0, 7.0);
            half4 past = mix(historyFrame(p, index), historyFrame(p, next), fract(moment) * window);
            half4 live = srcTex.eval(p);
            float4 outColor = mix(
                float4(live.r, live.g, live.b, live.a),
                float4(past.r, past.g, past.b, past.a),
                step(0.0001, window));
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;
}
