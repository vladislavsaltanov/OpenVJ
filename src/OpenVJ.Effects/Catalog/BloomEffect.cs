using System.Buffers.Binary;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Multi-pass bloom: extract bright pixels (max RGB channel above threshold) into a half-res target, run a
/// separable 27-tap Gaussian blur horizontally and vertically at half res, then add the glow to the full-res
/// straight-RGB source. Half-res separable sampling keeps thin bright features covered while staying cheaper
/// than a dense full-res kernel; source alpha is preserved and transparent pixels stay empty.
/// </summary>
public sealed class BloomEffect : IEffect, IDescribableEffect
{
    public const string ExtractSkSl = """
        uniform shader srcTex;
        uniform float threshold;
        uniform float2 uResolution;

        float3 brightAt(float2 pos, float thr, float2 minCoord, float2 maxCoord) {
            half4 c = srcTex.eval(clamp(pos, minCoord, maxCoord));
            float a = float(c.a);
            if (a <= 0.0001) return float3(0.0);
            float3 rgb = clamp(float3(c.rgb) / a, 0.0, 1.0);
            float peak = max(rgb.r, max(rgb.g, rgb.b));
            if (peak <= thr) return float3(0.0);
            float gate = clamp((peak - thr) / max(1.0 - thr, 0.0001), 0.0, 1.0);
            // Premultiplied emission: a semi-transparent bright pixel emits proportionally less light.
            return rgb * (gate * a);
        }

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float thr = clamp(threshold, 0.0, 1.0);
            float2 center = p * 2.0;
            float3 acc = float3(0.0);
            for (int y = 0; y < 2; y++) {
                for (int x = 0; x < 2; x++) {
                    float2 pos = center + (float2(float(x), float(y)) - 0.5);
                    acc += brightAt(pos, thr, minCoord, maxCoord);
                }
            }
            return half4(half3(acc * 0.25), 1.0);
        }
        """;

    public const string BlurHorizontalSkSl = """
        uniform shader srcTex;
        uniform float radius;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 halfRes = max(uResolution * 0.5, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(halfRes - 0.5, minCoord);
            float r = clamp(radius, 1.0, 48.0) * (max(uResolution.y, 1.0) / 720.0) * 0.5;
            float stepPx = max(r / 13.0, 0.5);
            float sigma = max(r * 0.45, 0.25);
            float3 acc = float3(0.0);
            float total = 0.0;
            for (int i = -13; i <= 13; i++) {
                float off = float(i) * stepPx;
                float w = exp(-0.5 * (off * off) / (sigma * sigma));
                half4 s = srcTex.eval(clamp(p + float2(off, 0.0), minCoord, maxCoord));
                acc += float3(s.r, s.g, s.b) * w;
                total += w;
            }
            return half4(half3(acc / max(total, 0.0001)), 1.0);
        }
        """;

    public const string BlurVerticalCompositeSkSl = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform float intensity;
        uniform float radius;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 minCoord = float2(0.5);
            float2 maxCoord = max(res - 0.5, minCoord);
            float2 q = clamp(p, minCoord, maxCoord);
            half4 c = srcTex0.eval(q);
            float a = clamp(float(c.a), 0.0, 1.0);

            float2 halfRes = max(res * 0.5, float2(1.0));
            float2 halfMin = float2(0.5);
            float2 halfMax = max(halfRes - 0.5, halfMin);
            float r = clamp(radius, 1.0, 48.0) * (res.y / 720.0) * 0.5;
            float stepPx = max(r / 13.0, 0.5);
            float sigma = max(r * 0.45, 0.25);
            float2 hp = q * 0.5;
            float3 acc = float3(0.0);
            float total = 0.0;
            for (int i = -13; i <= 13; i++) {
                float off = float(i) * stepPx;
                float w = exp(-0.5 * (off * off) / (sigma * sigma));
                half4 s = srcTex1.eval(clamp(hp + float2(0.0, off), halfMin, halfMax));
                acc += float3(s.r, s.g, s.b) * w;
                total += w;
            }
            float3 glow = acc / max(total, 0.0001);
            // Additive premultiplied light: c.rgb is already premultiplied, glow is premultiplied emission.
            // A transparent pixel (Black As Alpha output) receives glow and raises its alpha enough to stay premul.
            float3 outRgb = clamp(float3(c.rgb) + glow * clamp(intensity, 0.0, 2.0), 0.0, 1.0);
            float outA = max(a, max(outRgb.r, max(outRgb.g, outRgb.b)));
            return half4(half3(outRgb), half(outA));
        }
        """;

    private static readonly UniformField[] ExtractLayout =
    [
        new("threshold", ParamType.Float, 0, 4),
        new("uResolution", ParamType.Vec2, 4, 8),
    ];

    private static readonly UniformField[] BlurLayout =
    [
        new("radius", ParamType.Float, 0, 4),
        new("uResolution", ParamType.Vec2, 4, 8),
    ];

    private static readonly UniformField[] CompositeLayout =
    [
        new("intensity", ParamType.Float, 0, 4),
        new("radius", ParamType.Float, 4, 4),
        new("uResolution", ParamType.Vec2, 8, 8),
    ];

    private static readonly PortFallbackKind[] CompositeFallbacks =
        [PortFallbackKind.Transparent, PortFallbackKind.Transparent];

    public string Id => "fx.bloom";

    public string Title => "Bloom";

    public EffectCategory Category => EffectCategory.Stylize;

    public string Description { get; private set; } = string.Empty;

    public IReadOnlyList<EffectParam> Params { get; private set; } =
    [
        new EffectParam("threshold", ParamType.Float, "Threshold", 0.6f, 0f, 1f, 0.01f),
        new EffectParam("intensity", ParamType.Float, "Intensity", 0.8f, 0f, 2f, 0.01f),
        new EffectParam("radius", ParamType.Float, "Radius", 8f, 1f, 48f, 0.5f),
        new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f,
            AutoDriven: true),
    ];

    void IDescribableEffect.ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts)
    {
        Description = summary;
        Params = EffectDescriptionWriter.Describe(Params, paramTexts);
    }

    public IEffectInstance Create(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.SupportsShaderLanguage(ShaderLanguage.SkSl))
            throw new NotSupportedException($"The active backend cannot compile SkSL, so {Id} cannot run.");

        ICompiledShader extract = host.CompileShader(ExtractSkSl, ShaderLanguage.SkSl, ExtractLayout);
        ICompiledShader blurH = host.CompileShader(BlurHorizontalSkSl, ShaderLanguage.SkSl, BlurLayout);
        ICompiledShader blurV = host.CompileShader(BlurVerticalCompositeSkSl, ShaderLanguage.SkSl, CompositeLayout);
        return new Instance(extract, blurH, blurV);
    }

    /// <summary>Per-node instance: three passes through one half-res rented temp pair per frame.</summary>
    public sealed class Instance : IEffectInstance
    {
        private const int ExtractBlockSize = 12;
        private const int BlurBlockSize = 12;
        private const int CompositeBlockSize = 16;

        private readonly ICompiledShader _extract;
        private readonly ICompiledShader _blurH;
        private readonly ICompiledShader _blurV;
        private int _width = 1;
        private int _height = 1;
        private float _threshold = 0.6f;
        private float _intensity = 0.8f;
        private float _radius = 8f;

        public Instance(ICompiledShader extract, ICompiledShader blurH, ICompiledShader blurV)
        {
            _extract = extract ?? throw new ArgumentNullException(nameof(extract));
            _blurH = blurH ?? throw new ArgumentNullException(nameof(blurH));
            _blurV = blurV ?? throw new ArgumentNullException(nameof(blurV));
        }

        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            if (values.Length > 0) _threshold = values[0].X;
            if (values.Length > 1) _intensity = values[1].X;
            if (values.Length > 2) _radius = values[2].X;
        }

        public void Initialize(in FrameInfo frame)
        {
            _width = Math.Max(1, frame.Width);
            _height = Math.Max(1, frame.Height);
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);
            if (!src.IsValid)
            {
                render.Clear(dst);
                return;
            }

            int halfW = Math.Max(1, _width / 2);
            int halfH = Math.Max(1, _height / 2);
            GpuTextureRef bright = render.RentTempTexture(halfW, halfH);
            GpuTextureRef blurred = render.RentTempTexture(halfW, halfH);
            if (!bright.IsValid || !blurred.IsValid)
            {
                render.Blit(src, dst); // degrade, never fail: no temp target means identity
                return;
            }

            Span<byte> extract = stackalloc byte[ExtractBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(extract[..4], _threshold);
            BinaryPrimitives.WriteSingleLittleEndian(extract.Slice(4, 4), _width);
            BinaryPrimitives.WriteSingleLittleEndian(extract.Slice(8, 4), _height);
            render.DrawPass(_extract, src, bright, extract);

            Span<byte> blur = stackalloc byte[BlurBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(blur[..4], _radius);
            BinaryPrimitives.WriteSingleLittleEndian(blur.Slice(4, 4), _width);
            BinaryPrimitives.WriteSingleLittleEndian(blur.Slice(8, 4), _height);
            render.DrawPass(_blurH, bright, blurred, blur);

            Span<byte> composite = stackalloc byte[CompositeBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(composite[..4], _intensity);
            BinaryPrimitives.WriteSingleLittleEndian(composite.Slice(4, 4), _radius);
            BinaryPrimitives.WriteSingleLittleEndian(composite.Slice(8, 4), _width);
            BinaryPrimitives.WriteSingleLittleEndian(composite.Slice(12, 4), _height);
            Span<GpuTextureRef> inputs = stackalloc GpuTextureRef[2];
            inputs[0] = src;
            inputs[1] = blurred;
            render.DrawPassMulti(_blurV, inputs, CompositeFallbacks, dst, composite);
        }

        // Compiled shaders are owned by the backend's compile cache; nothing here is disposable.
        public void Dispose()
        {
        }
    }
}
