using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Stage-2 spatial VJ effects: kaleidoscope, pixelate, mirror/tile, and radial zoom blur.
/// All user controls stay scalar (<c>Float</c>/<c>Enum</c>) for slider/modulation/MIDI Learn support.
/// </summary>
public static class SpatialEffects
{
    /// <summary>
    /// [Query] Declarations only: SkSL compiles on <see cref="SkSlEffect.Create"/>, never here.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
        [
            new SkSlEffect("fx.kaleidoscope", "Kaleidoscope", EffectCategory.Stylize, KaleidoscopeSkSl,
                new EffectParam("segments", ParamType.Float, "Segments", 6f, 2f, 12f, 1f),
                new EffectParam("rotation", ParamType.Float, "Rotation", 0f, -0.5f, 0.5f, 0.005f),
                new EffectParam("centerX", ParamType.Float, "Center X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("centerY", ParamType.Float, "Center Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("amount", ParamType.Float, "Mix", 1f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.pixelate", "Pixelate", EffectCategory.Stylize, PixelateSkSl,
                new EffectParam("cellSize", ParamType.Float, "Cell Size", 12f, 2f, 64f, 1f),
                new EffectParam("smooth", ParamType.Float, "Smooth", 0f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.mirror_tile", "Mirror Tile", EffectCategory.Stylize, MirrorTileSkSl,
                new EffectParam("mode", ParamType.Enum, "Mode", 0, 0f, 3f, 1f),
                new EffectParam("tiles", ParamType.Float, "Tiles", 2f, 1f, 8f, 1f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -0.5f, 0.5f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -0.5f, 0.5f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.zoom_blur", "Zoom Blur", EffectCategory.Stylize, ZoomBlurSkSl,
                new EffectParam("strength", ParamType.Float, "Strength", 0.35f, 0f, 1f, 0.01f),
                new EffectParam("samples", ParamType.Float, "Samples", 8f, 4f, 16f, 1f),
                new EffectParam("centerX", ParamType.Float, "Center X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("centerY", ParamType.Float, "Center Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),
        ];
    }

    /// <summary>Polar mirror-fold into <c>segments</c> wedges around an aspect-corrected pivot.</summary>
    private const string KaleidoscopeSkSl = """
        uniform shader srcTex;
        uniform float segments;
        uniform float rotation;
        uniform float centerX;
        uniform float centerY;
        uniform float amount;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            float2 center = float2(centerX, centerY);
            float2 aspect = float2(res.x / res.y, 1.0);
            float2 d = (uv - center) * aspect;
            float r = length(d);
            // Avoid atan(0, 0) undefined behavior at the exact pivot pixel.
            float angle = (r > 0.00001 ? atan(d.y, d.x) : 0.0) + rotation * 6.2831853;

            float n = max(floor(segments + 0.5), 2.0);
            float sector = 6.2831853 / n;
            float local = angle - sector * floor(angle / sector);
            local = min(local, sector - local);

            float2 foldedUv = (float2(cos(local), sin(local)) * r) / aspect + center;
            // Mirror-fold UVs back into [0, 1] so outer radii stay seamless without clamp streaks.
            float2 m = foldedUv - 2.0 * floor(foldedUv * 0.5);
            m = min(m, 2.0 - m);

            half4 orig = srcTex.eval(p);
            half4 kaleid = srcTex.eval(m * res);
            return mix(orig, kaleid, half(clamp(amount, 0.0, 1.0)));
        }
        """;

    /// <summary>Resolution-scaled pixel grid with optional smoothstep boundary blending across 2x2 neighbor cells.</summary>
    private const string PixelateSkSl = """
        uniform shader srcTex;
        uniform float cellSize;
        uniform float smooth;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float size = max(clamp(cellSize, 2.0, 64.0) * (res.y / 720.0), 1.0);
            float2 maxCoord = max(res - 0.5, float2(0.5));

            if (smooth <= 0.001) {
                float2 center = clamp((floor(p / size) + 0.5) * size, float2(0.5), maxCoord);
                return srcTex.eval(center);
            }

            // Offset by half a cell so fract() spans from one cell center to the next smoothly.
            float2 shifted = p / size - 0.5;
            float2 baseCell = floor(shifted);
            float2 f = fract(shifted);
            float edge = clamp(smooth, 0.0, 1.0) * 0.5;
            float2 w = smoothstep(0.5 - edge, 0.5 + edge, f);

            half4 c00 = srcTex.eval(clamp((baseCell + 0.5) * size, float2(0.5), maxCoord));
            half4 c10 = srcTex.eval(clamp((baseCell + float2(1.5, 0.5)) * size, float2(0.5), maxCoord));
            half4 c01 = srcTex.eval(clamp((baseCell + float2(0.5, 1.5)) * size, float2(0.5), maxCoord));
            half4 c11 = srcTex.eval(clamp((baseCell + float2(1.5, 1.5)) * size, float2(0.5), maxCoord));

            half4 top = mix(c00, c10, half(w.x));
            half4 bot = mix(c01, c11, half(w.x));
            return mix(top, bot, half(w.y));
        }
        """;

    /// <summary>Four mirror/tile symmetries: Mirror X, Mirror Y, Mirror Both (quad), and Tile grid.</summary>
    private const string MirrorTileSkSl = """
        uniform shader srcTex;
        uniform float mode;
        uniform float tiles;
        uniform float offsetX;
        uniform float offsetY;
        uniform float2 uResolution;

        float mirror01(float x) {
            float m = x - 2.0 * floor(x * 0.5);
            return min(m, 2.0 - m);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            float n = max(floor(tiles + 0.5), 1.0);
            float2 sampleUv;

            if (mode < 0.5) {
                sampleUv = float2(mirror01(uv.x * n + offsetX), clamp(uv.y + offsetY, 0.0, 1.0));
            } else if (mode < 1.5) {
                sampleUv = float2(clamp(uv.x + offsetX, 0.0, 1.0), mirror01(uv.y * n + offsetY));
            } else if (mode < 2.5) {
                sampleUv = float2(mirror01(uv.x * n + offsetX), mirror01(uv.y * n + offsetY));
            } else {
                sampleUv = fract(uv * n + float2(offsetX, offsetY));
            }

            return srcTex.eval(sampleUv * res);
        }
        """;

    /// <summary>Radial zoom blur pulling 4..16 weighted samples toward the focal point in UV space.</summary>
    private const string ZoomBlurSkSl = """
        uniform shader srcTex;
        uniform float strength;
        uniform float samples;
        uniform float centerX;
        uniform float centerY;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 uv = p / res;
            float2 dir = float2(centerX, centerY) - uv;
            float count = clamp(floor(samples + 0.5), 4.0, 16.0);
            float str = clamp(strength, 0.0, 1.0) * 0.35;

            float4 acc = float4(0.0);
            float total = 0.0;
            for (int i = 0; i < 16; i++) {
                float active = step(float(i) + 0.5, count);
                float t = float(i) / max(count - 1.0, 1.0);
                float w = (1.0 - t * 0.5) * active;
                float2 sampleUv = clamp(uv + dir * (t * str), float2(0.0), float2(1.0));
                half4 s = srcTex.eval(sampleUv * res);
                acc += float4(s.r, s.g, s.b, s.a) * w;
                total += w;
            }
            return half4(acc / max(total, 0.0001));
        }
        """;
}
