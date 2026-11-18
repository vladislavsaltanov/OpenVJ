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
/// <c>uniform shader srcTex; uniform float uPhase;</c>, so the backend can bind any source slot as the
/// child and drive a single 0..1 phase from the stress chain.
/// </summary>
public sealed class PassEffect : IEffect
{
    /// <summary>Child shader slot name every pass source declares.</summary>
    public const string SourceChild = "srcTex";

    /// <summary>Uniform block layout: uPhase Float @0/4.</summary>
    private static readonly UniformField[] LayoutFields = [new("uPhase", ParamType.Float, 0, 4)];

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
        Params = [new EffectParam("phase", ParamType.Float, "Phase", 0f, 0f, 1f)];
    }

    public string Id { get; }

    public string Title { get; }

    public EffectCategory Category => EffectCategory.Stylize;

    public IReadOnlyList<EffectParam> Params { get; }

    /// <summary>SkSL source this pass compiles; exposed so a headless test can compile it directly.</summary>
    public string SkSl { get; }

    /// <summary>Uniform layout the runtime effect expects, shared with the uniform-blob cache.</summary>
    public static ReadOnlySpan<UniformField> Layout => LayoutFields;

    public IEffectInstance Create(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.SupportsShaderLanguage(ShaderLanguage.SkSl))
            throw new NotSupportedException($"The active backend cannot compile SkSL, so {Id} cannot run.");

        return new Instance(this);
    }

    /// <summary>Per-node pass instance: packs uPhase and delegates the draw to the injected seam.</summary>
    public sealed class Instance : IEffectInstance
    {
        private const int UniformBlockSize = sizeof(float);

        private readonly PassEffect _owner;
        private ICompiledShader? _shader;

        public Instance(PassEffect owner) => _owner = owner ?? throw new ArgumentNullException(nameof(owner));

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

        // Passes carry no resolution-dependent state: uPhase is their only uniform.
        public void Initialize(in FrameInfo frame)
        {
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);

            // Compiled once per instance: the backend caches by source+layout, so this is a single compile.
            ICompiledShader shader = _shader ??= _owner._compileShader(_owner.SkSl, ShaderLanguage.SkSl, LayoutFields);

            Span<byte> block = stackalloc byte[UniformBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(block, Phase);
            _owner._drawPass(shader, src, dst, block, Phase);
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
    private const string Prelude = "uniform shader srcTex; uniform float uPhase;\n";

    /// <summary>
    /// [Query] Builds one effect per pass, all sharing the caller's compile seam and draw seam. Nothing is
    /// compiled here: each instance compiles its own source on first Process.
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
                    float2 q = p + float2(sin(p.y * 0.05 + t) * 12.0, cos(p.x * 0.04 + t) * 12.0);
                    return srcTex.eval(q);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.glitch", "Offset Glitch", Prelude + """
                half4 main(float2 p) {
                    float band = floor(p.y / 16.0);
                    float hash = fract(sin(band * 12.9898 + uPhase * 6.2831853) * 43758.5453);
                    float shift = step(0.7, hash) * 24.0;
                    return srcTex.eval(float2(p.x + shift, p.y));
                }
                """, compileShader, drawPass),

            new PassEffect("pass.scanline", "Scanline", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float s = 0.6 + 0.4 * sin((p.y + uPhase * 64.0) * 1.5707963);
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
                    // The pass contract carries no resolution, so the falloff is centred on 1280x720.
                    float2 uv = p * float2(0.0015625, 0.0027778) - 1.0;
                    float v = clamp(1.0 - 0.65 * dot(uv, uv), 0.0, 1.0);
                    return half4(c.r * v, c.g * v, c.b * v, c.a);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.chroma", "Chroma Shift", Prelude + """
                half4 main(float2 p) {
                    float d = 2.0 + 8.0 * abs(sin(uPhase * 6.2831853));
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
                    float2 center = float2(640.0, 360.0);
                    float2 d = p - center;
                    float r = length(d);
                    float scale = 1.0 + 0.02 * sin(r * 0.08 - uPhase * 6.2831853);
                    return srcTex.eval(center + d * scale);
                }
                """, compileShader, drawPass),

            new PassEffect("pass.edge", "Edge Glow", Prelude + """
                half4 main(float2 p) {
                    half4 c = srcTex.eval(p);
                    float self = c.r * 0.299 + c.g * 0.587 + c.b * 0.114;
                    // Red channel as a cheap luma proxy: four taps, no full RGB neighbourhood.
                    half4 left = srcTex.eval(p + float2(-2.0, 0.0));
                    half4 right = srcTex.eval(p + float2(2.0, 0.0));
                    half4 up = srcTex.eval(p + float2(0.0, -2.0));
                    half4 down = srcTex.eval(p + float2(0.0, 2.0));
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
