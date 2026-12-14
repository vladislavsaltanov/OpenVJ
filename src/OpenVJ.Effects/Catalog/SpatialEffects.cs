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

            new SkSlEffect("fx.noise_displace", "Noise Displace", EffectCategory.Stylize, NoiseDisplaceSkSl,
                new EffectParam("amount", ParamType.Float, "Amount", 0.04f, 0f, 0.25f, 0.005f),
                new EffectParam("scale", ParamType.Float, "Scale", 6f, 1f, 32f, 0.5f),
                new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f),
                new EffectParam("octaves", ParamType.Float, "Octaves", 3f, 1f, 5f, 1f),
                new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.displace", "Displace", EffectCategory.Stylize, DisplaceSkSl,
                new EffectParam("strengthX", ParamType.Float, "Strength X", 0.15f, -1f, 1f, 0.005f),
                new EffectParam("strengthY", ParamType.Float, "Strength Y", 0.15f, -1f, 1f, 0.005f),
                new EffectParam("center", ParamType.Float, "Center", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("edgeMode", ParamType.Enum, "Edge Mode", 0, 0f, 2f, 1f, EnumLabels: ["Clamp", "Repeat", "Mirror"]),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true),
                new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true))
                .WithInputs(
                    new EffectInputPort("source", "Source", PortFallbackKind.Transparent),
                    new EffectInputPort("map", "Map", PortFallbackKind.Gray05)),

            new SkSlEffect("fx.polar_coords", "Polar Coordinates", EffectCategory.Stylize, PolarCoordsSkSl,
                new EffectParam("mode", ParamType.Enum, "Mode", 0, 0f, 1f, 1f, EnumLabels: ["Rect -> Polar", "Polar -> Rect"]),
                new EffectParam("centerX", ParamType.Float, "Center X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("centerY", ParamType.Float, "Center Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("zoom", ParamType.Float, "Zoom", 1f, 0.2f, 4f, 0.01f),
                new EffectParam("angleOffset", ParamType.Float, "Angle Offset", 0f, -1f, 1f, 0.005f),
                new EffectParam("repeat", ParamType.Float, "Repeat", 1f, 1f, 8f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.tile_offset", "Tile & Offset", EffectCategory.Stylize, TileOffsetSkSl,
                new EffectParam("tileX", ParamType.Float, "Tile X", 2f, 0.25f, 16f, 0.05f),
                new EffectParam("tileY", ParamType.Float, "Tile Y", 2f, 0.25f, 16f, 0.05f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -2f, 2f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -2f, 2f, 0.01f),
                new EffectParam("edgeMode", ParamType.Enum, "Edge Mode", 0, 0f, 2f, 1f, EnumLabels: ["Repeat", "Mirror", "Clamp"]),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.twirl", "Twirl", EffectCategory.Stylize, TwirlSkSl,
                new EffectParam("strength", ParamType.Float, "Strength", 2.5f, -10f, 10f, 0.05f),
                new EffectParam("radius", ParamType.Float, "Radius", 0.5f, 0.05f, 1.5f, 0.01f),
                new EffectParam("centerX", ParamType.Float, "Center X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("centerY", ParamType.Float, "Center Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.spherize", "Spherize", EffectCategory.Stylize, SpherizeSkSl,
                new EffectParam("strength", ParamType.Float, "Strength", 0.6f, -1f, 1f, 0.01f),
                new EffectParam("radius", ParamType.Float, "Radius", 0.5f, 0.05f, 1.5f, 0.01f),
                new EffectParam("centerX", ParamType.Float, "Center X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("centerY", ParamType.Float, "Center Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.radial_shear", "Radial Shear", EffectCategory.Stylize, RadialShearSkSl,
                new EffectParam("strengthX", ParamType.Float, "Strength X", 0.5f, -2f, 2f, 0.01f),
                new EffectParam("strengthY", ParamType.Float, "Strength Y", 0.5f, -2f, 2f, 0.01f),
                new EffectParam("centerX", ParamType.Float, "Center X", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("centerY", ParamType.Float, "Center Y", 0.5f, 0f, 1f, 0.01f),
                new EffectParam("offsetX", ParamType.Float, "Offset X", 0f, -1f, 1f, 0.01f),
                new EffectParam("offsetY", ParamType.Float, "Offset Y", 0f, -1f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            new SkSlEffect("fx.flipbook", "Flipbook", EffectCategory.Stylize, FlipbookSkSl,
                new EffectParam("width", ParamType.Float, "Width (tiles)", 4f, 1f, 16f, 1f),
                new EffectParam("height", ParamType.Float, "Height (tiles)", 4f, 1f, 16f, 1f),
                new EffectParam("tile", ParamType.Float, "Tile", 0f, 0f, 255f, 1f),
                new EffectParam("invertX", ParamType.Toggle, "Invert X", false, 0f, 1f, 1f),
                new EffectParam("invertY", ParamType.Toggle, "Invert Y", true, 0f, 1f, 1f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Unity Shader Graph Parallax Mapping (single step, no occlusion) with the frame luma as the
            // fake height map: brighter pixels shift the sampled UV further along the view direction.
            new SkSlEffect("fx.parallax", "Parallax Mapping", EffectCategory.Stylize, ParallaxSkSl,
                new EffectParam("strength", ParamType.Float, "Strength", 0.06f, 0f, 0.25f, 0.005f),
                new EffectParam("angle", ParamType.Float, "Direction", 0f, -1f, 1f, 0.005f),
                new EffectParam("edgeMode", ParamType.Enum, "Edge Mode", 0, 0f, 2f, 1f, EnumLabels: ["Clamp", "Repeat", "Mirror"]),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true)),

            // Unity Shader Graph Normal From Height adapted to 2D: Sobel gradient of the frame luma becomes a
            // tangent-space normal map encoded in RGB (n * 0.5 + 0.5), premultiplied over the input alpha.
            new SkSlEffect("fx.normal_from_height", "Normal From Height", EffectCategory.Stylize, NormalFromHeightSkSl,
                new EffectParam("strength", ParamType.Float, "Strength", 0.1f, 0f, 1f, 0.005f),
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
                if (float(i) >= count) break;
                float t = float(i) / max(count - 1.0, 1.0);
                float w = 1.0 - t * 0.5;
                float2 sampleUv = clamp(uv + dir * (t * str), float2(0.0), float2(1.0));
                half4 s = srcTex.eval(sampleUv * res);
                acc += float4(s.r, s.g, s.b, s.a) * w;
                total += w;
            }
            return half4(acc / max(total, 0.0001));
        }
        """;

    /// <summary>Value-noise FBM XY displacement in aspect-corrected space with clamped source sampling.</summary>
    private const string NoiseDisplaceSkSl = """
        uniform shader srcTex;
        uniform float amount;
        uniform float scale;
        uniform float speed;
        uniform float octaves;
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
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float ampAmount = clamp(amount, 0.0, 0.25);
            if (ampAmount <= 0.00001)
                return srcTex.eval(clamp(p, minCoord, maxCoord));

            float t = uTime * clamp(speed, 0.0, 4.0);
            float oct = clamp(octaves, 1.0, 5.0);
            float2 q = (p / res) * float2(res.x / res.y, 1.0) * clamp(scale, 1.0, 32.0)
                + float2(t * 0.42, t * 0.27);

            float nx = 0.0;
            float ny = 0.0;
            float amp = 0.5;
            float norm = 0.0;
            for (int i = 0; i < 5; i++) {
                if (float(i) >= oct) break;
                float w = amp;
                nx += valueNoise(q) * w;
                ny += valueNoise(q + float2(17.3, 9.7)) * w;
                norm += w;
                q *= 2.03;
                amp *= 0.5;
            }
            float denom = max(norm, 0.0001);
            float2 delta = (float2(nx / denom, ny / denom) - 0.5) * 2.0 * (ampAmount * res.y);
            return srcTex.eval(clamp(p + delta, minCoord, maxCoord));
        }
        """;

    private const string DisplaceSkSl = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform float strengthX;
        uniform float strengthY;
        uniform float center;
        uniform float edgeMode;
        uniform float2 uResolution;
        uniform half4 uHasInputs;

        float2 wrapUv(float2 uv, int mode) {
            if (mode == 1) return fract(uv);
            if (mode == 2) {
                float2 m = uv - 2.0 * floor(uv * 0.5);
                return min(m, 2.0 - m);
            }
            return clamp(uv, 0.0, 1.0);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            if (uHasInputs.y < 0.5)
                return srcTex0.eval(clamp(p, minCoord, maxCoord));

            half4 mapSample = srcTex1.eval(clamp(p, minCoord, maxCoord));
            float mapA = float(mapSample.a);
            float2 mapRg = mapA > 0.0001 ? float2(mapSample.r, mapSample.g) / mapA : float2(center);
            float2 uv = (p / res) + (mapRg - center) * float2(strengthX, strengthY);
            float2 wrapped = wrapUv(uv, int(floor(edgeMode + 0.5)));
            return srcTex0.eval(clamp(wrapped * res, minCoord, maxCoord));
        }
        """;

    private const string PolarCoordsSkSl = """
        uniform shader srcTex;
        uniform float mode;
        uniform float centerX;
        uniform float centerY;
        uniform float zoom;
        uniform float angleOffset;
        uniform float repeat;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 uv = p / res;
            float2 center = float2(centerX, centerY);
            float2 aspect = float2(res.x / res.y, 1.0);
            float z = max(zoom, 0.05);
            float rep = max(floor(repeat + 0.5), 1.0);
            float2 sampleUv;

            if (mode < 0.5) {
                float2 d = (uv - center) * aspect;
                float r = clamp(length(d) * 2.0 * z, 0.0, 1.0);
                float theta = (r > 0.00001 ? atan(d.y, d.x) : 0.0) / 6.2831853 + 0.5;
                sampleUv = float2(fract(theta * rep + angleOffset), r);
            } else {
                float a = (uv.x * rep + angleOffset) * 6.2831853;
                float rad = uv.y / (2.0 * z);
                sampleUv = fract(center + (float2(cos(a), sin(a)) * rad) / aspect);
            }
            return srcTex.eval(clamp(sampleUv * res, minCoord, maxCoord));
        }
        """;

    private const string TileOffsetSkSl = """
        uniform shader srcTex;
        uniform float tileX;
        uniform float tileY;
        uniform float offsetX;
        uniform float offsetY;
        uniform float edgeMode;
        uniform float2 uResolution;

        float2 wrapTile(float2 uv, int mode) {
            if (mode == 1) {
                float2 m = uv - 2.0 * floor(uv * 0.5);
                return min(m, 2.0 - m);
            }
            if (mode == 2) return clamp(uv, 0.0, 1.0);
            return fract(uv);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 uv = (p / res) * float2(tileX, tileY) + float2(offsetX, offsetY);
            float2 wrapped = wrapTile(uv, int(floor(edgeMode + 0.5)));
            return srcTex.eval(clamp(wrapped * res, minCoord, maxCoord));
        }
        """;

    private const string TwirlSkSl = """
        uniform shader srcTex;
        uniform float strength;
        uniform float radius;
        uniform float centerX;
        uniform float centerY;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 uv = p / res;
            float2 center = float2(centerX, centerY);
            float2 aspect = float2(res.x / res.y, 1.0);
            float2 d = (uv - center) * aspect;
            float dist = length(d);
            float r = max(radius, 0.01);
            float t = clamp(1.0 - dist / r, 0.0, 1.0);
            float angle = strength * t * t;
            float cs = cos(angle);
            float sn = sin(angle);
            float2 twisted = float2(cs * d.x - sn * d.y, sn * d.x + cs * d.y);
            float2 outUv = clamp(center + twisted / aspect, 0.0, 1.0);
            return srcTex.eval(clamp(outUv * res, minCoord, maxCoord));
        }
        """;

    private const string SpherizeSkSl = """
        uniform shader srcTex;
        uniform float strength;
        uniform float radius;
        uniform float centerX;
        uniform float centerY;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 uv = p / res;
            float2 center = float2(centerX, centerY);
            float2 aspect = float2(res.x / res.y, 1.0);
            float2 d = (uv - center) * aspect;
            float r = max(radius, 0.01);
            float dist = length(d);
            if (dist < r && dist > 0.00001) {
                float norm = dist / r;
                float factor = mix(pow(norm, 1.0 + clamp(-strength, 0.0, 1.0) * 1.5),
                                   pow(norm, 1.0 / (1.0 + clamp(strength, 0.0, 1.0) * 1.5)),
                                   step(0.0, strength));
                d = d * (factor / norm);
            }
            float2 outUv = clamp(center + d / aspect, 0.0, 1.0);
            return srcTex.eval(clamp(outUv * res, minCoord, maxCoord));
        }
        """;

    private const string RadialShearSkSl = """
        uniform shader srcTex;
        uniform float strengthX;
        uniform float strengthY;
        uniform float centerX;
        uniform float centerY;
        uniform float offsetX;
        uniform float offsetY;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 uv = p / res;
            float2 center = float2(centerX, centerY);
            float2 aspect = float2(res.x / res.y, 1.0);
            float2 d = (uv - center) * aspect;
            float delta2 = dot(d, d);
            float2 shear = float2(-d.y, d.x) * (delta2 * float2(strengthX, strengthY));
            float2 outUv = fract(uv + shear / aspect + float2(offsetX, offsetY));
            return srcTex.eval(clamp(outUv * res, minCoord, maxCoord));
        }
        """;

    // Unity Shader Graph Flipbook node: samples one Width x Height atlas cell and stretches it over the
    // frame; tile order is row-major from the top-left when Invert Y is on (Unity default).
    private const string FlipbookSkSl = """
        uniform shader srcTex;
        uniform float width;
        uniform float height;
        uniform float tile;
        uniform float invertX;
        uniform float invertY;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float w = max(floor(width + 0.5), 1.0);
            float h = max(floor(height + 0.5), 1.0);
            float count = w * h;
            float t = floor(mod(tile + 0.00001, count));
            float base = floor((t + 0.5) / w);
            float tileX = t - w * base;
            float colFromLeft = mix(tileX, w - 1.0 - tileX, step(0.5, invertX));
            float rowFromTop = mix(h - 1.0 - base, base, step(0.5, invertY));
            float2 cellSize = res / float2(w, h);
            float2 outUv = p / res;
            float2 local = clamp(outUv * cellSize, minCoord, max(cellSize - 0.5, minCoord));
            float2 samplePx = float2(colFromLeft, rowFromTop) * cellSize + local;
            return srcTex.eval(clamp(samplePx, minCoord, maxCoord));
        }
        """;

    // Single-step parallax over the frame's own luma as height: offset scales with frame height so the
    // strength stays resolution-independent; edgeMode wraps the shifted sample like fx.displace.
    private const string ParallaxSkSl = """
        uniform shader srcTex;
        uniform float strength;
        uniform float angle;
        uniform float edgeMode;
        uniform float2 uResolution;

        float lumaOf(half4 c) {
            float a = float(c.a);
            if (a <= 0.0001) return 0.0;
            float3 rgb = float3(c.rgb) / a;
            return clamp(dot(rgb, float3(0.299, 0.587, 0.114)), 0.0, 1.0);
        }

        float2 wrapUv(float2 uv, int mode) {
            if (mode == 1) return fract(uv);
            if (mode == 2) {
                float2 m = uv - 2.0 * floor(uv * 0.5);
                return min(m, 2.0 - m);
            }
            return clamp(uv, 0.0, 1.0);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            half4 center = srcTex.eval(clamp(p, minCoord, maxCoord));
            float height = lumaOf(center);
            float a = angle * 6.2831853;
            float2 dir = float2(cos(a), sin(a));
            float2 offset = dir * (height * clamp(strength, 0.0, 0.25) * res.y);
            float2 uv = (p + offset) / res;
            float2 wrapped = wrapUv(uv, int(floor(edgeMode + 0.5)));
            return srcTex.eval(clamp(wrapped * res, minCoord, maxCoord));
        }
        """;

    // Height is the straight luma of the frame; Sobel gradient over a one-texel step scaled by frame height
    // yields resolution-independent slope. Flat height encodes (0.5, 0.5, 1.0).
    private const string NormalFromHeightSkSl = """
        uniform shader srcTex;
        uniform float strength;
        uniform float2 uResolution;

        float heightAt(float2 p, float2 minCoord, float2 maxCoord) {
            half4 c = srcTex.eval(clamp(p, minCoord, maxCoord));
            float a = float(c.a);
            if (a <= 0.0001) return 0.0;
            return clamp(dot(float3(c.rgb) / a, float3(0.299, 0.587, 0.114)), 0.0, 1.0);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 q = clamp(p, minCoord, maxCoord);

            float h00 = heightAt(q + float2(-1.0, -1.0), minCoord, maxCoord);
            float h10 = heightAt(q + float2(0.0, -1.0), minCoord, maxCoord);
            float h20 = heightAt(q + float2(1.0, -1.0), minCoord, maxCoord);
            float h01 = heightAt(q + float2(-1.0, 0.0), minCoord, maxCoord);
            float h21 = heightAt(q + float2(1.0, 0.0), minCoord, maxCoord);
            float h02 = heightAt(q + float2(-1.0, 1.0), minCoord, maxCoord);
            float h12 = heightAt(q + float2(0.0, 1.0), minCoord, maxCoord);
            float h22 = heightAt(q + float2(1.0, 1.0), minCoord, maxCoord);

            float gx = (-h00 + h20 - 2.0 * h01 + 2.0 * h21 - h02 + h22) * 0.125;
            float gy = (-h00 - 2.0 * h10 - h20 + h02 + 2.0 * h12 + h22) * 0.125;
            float slopeScale = clamp(strength, 0.0, 1.0) * res.y;
            vec3 n = normalize(vec3(-gx * slopeScale, -gy * slopeScale, 1.0));
            vec3 encoded = n * 0.5 + 0.5;

            half4 center = srcTex.eval(q);
            float outA = clamp(float(center.a), 0.0, 1.0);
            return half4(half3(encoded * outA), half(outA));
        }
        """;
}
