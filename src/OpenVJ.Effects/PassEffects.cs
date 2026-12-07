using System.Buffers.Binary;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects;

/// <summary>
/// Injected draw seam for a pass: binds the compiled shader, samples <paramref name="source"/> through the
/// shader's srcTex child and draws into <paramref name="destination"/>. <paramref name="phase"/> is the same
/// value already packed into <paramref name="uniformBlock"/>; it lets a caller drive its own block instead.
/// Skia stays out of this assembly, exactly like <see cref="GenPlasmaEffect"/>.
/// </summary>
public delegate void DrawPassDelegate(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
    ReadOnlySpan<byte> uniformBlock, float phase);

/// <summary>
/// One cheap sampling pass over a source texture. Every pass declares the same contract:
/// <c>uniform shader srcTex; uniform float uPhase; uniform float2 uResolution;</c>, so the backend can bind any
/// source slot as the child while the stress chain drives phase and frame size.
/// </summary>
public sealed class PassEffect : IEffect, IDescribableEffect
{
    /// <summary>Child shader slot name every pass source declares.</summary>
    public const string SourceChild = "srcTex";

    /// <summary>Uniform block layout: uPhase Float @0/4, uResolution Vec2 @4/8.</summary>
    private static readonly UniformField[] LayoutFields =
    [
        new("uPhase", ParamType.Float, 0, 4),
        new("uResolution", ParamType.Vec2, 4, 8),
    ];

    private readonly Func<string, ShaderLanguage, UniformField[], ICompiledShader> _compileShader;
    private readonly DrawPassDelegate _drawPass;

    public PassEffect(string id, string title, string sksl,
        Func<string, ShaderLanguage, UniformField[], ICompiledShader> compileShader, DrawPassDelegate drawPass)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(title);
        ArgumentException.ThrowIfNullOrEmpty(sksl);

        Id = id;
        Title = title;
        SkSl = sksl;
        _compileShader = compileShader ?? throw new ArgumentNullException(nameof(compileShader));
        _drawPass = drawPass ?? throw new ArgumentNullException(nameof(drawPass));
        Params =
        [
            new EffectParam("phase", ParamType.Float, "Phase", 0f, 0f, 1f),
            new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f,
                AutoDriven: true),
        ];
    }

    public string Id { get; }

    public string Title { get; }

    public EffectCategory Category => EffectCategory.Stylize;

    /// <summary>One-line explanation; empty until the catalog's description table is applied.</summary>
    public string Description { get; private set; } = string.Empty;

    void IDescribableEffect.ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts)
    {
        Description = summary;
        Params = EffectDescriptionWriter.Describe(Params, paramTexts);
    }

    public IReadOnlyList<EffectParam> Params { get; private set; }

    /// <summary>SkSL source this pass compiles; exposed so a headless test can compile it directly.</summary>
    public string SkSl { get; }

    /// <summary>Uniform layout the runtime effect expects, shared with the uniform-blob cache.</summary>
    public static ReadOnlySpan<UniformField> Layout => LayoutFields;

    public IEffectInstance Create(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.SupportsShaderLanguage(ShaderLanguage.SkSl))
            throw new NotSupportedException($"The active backend cannot compile SkSL, so {Id} cannot run.");

        ICompiledShader shader = _compileShader(SkSl, ShaderLanguage.SkSl, LayoutFields);
        return new Instance(this, shader);
    }

    /// <summary>Per-node pass instance: packs uPhase and delegates the draw to the injected seam.</summary>
    public sealed class Instance : IEffectInstance
    {
        private const int UniformBlockSize = 3 * sizeof(float);

        private readonly PassEffect _owner;
        private readonly ICompiledShader _shader;
        private int _width = 1;
        private int _height = 1;

        public Instance(PassEffect owner, ICompiledShader shader)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _shader = shader ?? throw new ArgumentNullException(nameof(shader));
        }

        /// <summary>[Command] Pass phase in 0..1; the stress chain advances it per frame.</summary>
        public float Phase { get; set; }

        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        /// <summary>[Command] Declared order is (phase); the stress chain drives it directly.</summary>
        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            if (!values.IsEmpty)
                Phase = values[0].X;
        }

        public void Initialize(in FrameInfo frame)
        {
            _width = Math.Max(1, frame.Width);
            _height = Math.Max(1, frame.Height);
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);

            Span<byte> block = stackalloc byte[UniformBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(block, Phase);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(sizeof(float), sizeof(float)), _width);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(2 * sizeof(float), sizeof(float)), _height);
            _owner._drawPass(_shader, src, dst, block, Phase);
        }

        // The compiled shader is owned by the backend's per-source cache; nothing here is disposable.
        public void Dispose()
        {
        }
    }
}

/// <summary>
/// The ten pass sources of the DoD stress chain (spec §3): hue rotate, warp, offset glitch, scanline,
/// posterize, vignette, chroma shift, quantize, ripple, edge glow. Each one is a single cheap sample of the
/// source texture, so ten of them stay inside the frame budget while still doing real GPU work.
/// </summary>
public static class PassEffects
{
    /// <summary>Both uniforms every pass declares; the child slot name matches <see cref="PassEffect.SourceChild"/>.</summary>
    private const string Prelude = "uniform shader srcTex; uniform float uPhase; uniform float2 uResolution;\n";

    /// <summary>
    /// [Query] Builds one effect per pass, all sharing the caller's compile seam and draw seam. Nothing is
    /// compiled here: each instance compiles its own source in Create.
    /// </summary>
    public static PassEffect[] CreatePasses(
        Func<string, ShaderLanguage, UniformField[], ICompiledShader> compileShader, DrawPassDelegate drawPass)
    {
        ArgumentNullException.ThrowIfNull(compileShader);
        ArgumentNullException.ThrowIfNull(drawPass);

        return
        [
            new PassEffect("pass.hue", "Hue Rotate", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float3 rgb = float3(c.r, c.g, c.b);
                    float3 axis = float3(0.5773503);
                    float a = uPhase * 6.2831853;
                    float ca = cos(a);
                    float sa = sin(a);
                    // Rodrigues rotation around the grey axis: keeps luminance, rotates hue.
                    float3 outRgb = rgb * ca + cross(axis, rgb) * sa + axis * dot(axis, rgb) * (1.0 - ca);
                    return half4(outRgb.r, outRgb.g, outRgb.b, c.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.warp", "Warp", Prelude + """
                half4 main(float2 p) {
                    float t = uPhase * 6.2831853;
                    float scale = uResolution.y / 720.0;
                    float2 ref = p / scale;
                    float2 q = p + float2(sin(ref.y * 0.05 + t) * 12.0,
                        cos(ref.x * 0.04 + t) * 12.0) * scale;
                    return srcTex.eval(q);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.glitch", "Offset Glitch", Prelude + """
                half4 main(float2 p) {
                    float scale = uResolution.y / 720.0;
                    float band = floor(p.y / (16.0 * scale));
                    float hash = fract(sin(band * 12.9898 + uPhase * 6.2831853) * 43758.5453);
                    float shift = step(0.7, hash) * 24.0 * scale;
                    return srcTex.eval(float2(p.x + shift, p.y));
                }
                """, compileShader, drawPass),

            new PassEffect("pass.scanline", "Scanline", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float refY = p.y / (uResolution.y / 720.0);
                    float s = 0.6 + 0.4 * sin((refY + uPhase * 64.0) * 1.5707963);
                    return half4(c.r * s, c.g * s, c.b * s, c.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.posterize", "Posterize", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float levels = mix(2.0, 12.0, 0.5 + 0.5 * sin(uPhase * 6.2831853));
                    float3 rgb = floor(float3(c.r, c.g, c.b) * levels + 0.5) / levels;
                    return half4(rgb.r, rgb.g, rgb.b, c.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.vignette", "Vignette", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float2 uv = (p / uResolution) * 2.0 - 1.0;
                    uv.x *= uResolution.x / uResolution.y;
                    float v = clamp(1.0 - 0.65 * dot(uv, uv), 0.0, 1.0);
                    return half4(c.r * v, c.g * v, c.b * v, c.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.chroma", "Chroma Shift", Prelude + """
                half4 main(float2 p) {
                    float d = (2.0 + 8.0 * abs(sin(uPhase * 6.2831853))) * (uResolution.y / 720.0);
                    half4 base = srcTex.eval(p);
                    half4 left = srcTex.eval(float2(p.x + d, p.y));
                    half4 right = srcTex.eval(float2(p.x - d, p.y));
                    return half4(left.r, base.g, right.b, base.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.quantize", "Quantize", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float steps = 8.0;
                    float3 rgb = clamp(floor(float3(c.r, c.g, c.b) * steps + uPhase) / steps, 0.0, 1.0);
                    return half4(rgb.r, rgb.g, rgb.b, c.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.ripple", "Ripple", Prelude + """
                half4 main(float2 p) {
                    float2 center = uResolution * 0.5;
                    float2 d = p - center;
                    float resolutionScale = uResolution.y / 720.0;
                    float r = length(d / resolutionScale);
                    float scale = 1.0 + 0.02 * sin(r * 0.08 - uPhase * 6.2831853);
                    return srcTex.eval(center + d * scale);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.edge", "Edge Glow", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float self = c.r * 0.299 + c.g * 0.587 + c.b * 0.114;
                    float tap = 2.0 * (uResolution.y / 720.0);
                    // Red channel as a cheap luma proxy: four taps, no full RGB neighbourhood.
                    half4 left = srcTex.eval(p + float2(-tap, 0.0));
                    half4 right = srcTex.eval(p + float2(tap, 0.0));
                    half4 up = srcTex.eval(p + float2(0.0, -tap));
                    half4 down = srcTex.eval(p + float2(0.0, tap));
                    float sum = left.r + right.r + up.r + down.r;
                    float edge = max(sum * 0.25 - self, 0.0) * (0.5 + 2.0 * uPhase);
                    return half4(clamp(c.r + edge, 0.0, 1.0),
                                 clamp(c.g + edge, 0.0, 1.0),
                                 clamp(c.b + edge, 0.0, 1.0), c.a);
                }
                """, compileShader, drawPass),
        ];
    }
}
