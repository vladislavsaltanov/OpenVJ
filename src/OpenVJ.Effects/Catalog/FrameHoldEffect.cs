using System.Buffers.Binary;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>Private frame capture with a rising-edge Hold/Live pulse toggle and a timed release crossfade.</summary>
public sealed class FrameHoldEffect : IEffect, IDescribableEffect
{
    public const string SkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform float uLiveMix;
        uniform float uTime;
        uniform float2 uResolution;

        half4 main(float2 p) {
            half4 live = srcTex.eval(p);
            half4 held = histTex.eval(p);
            float4 outColor = mix(
                float4(held.r, held.g, held.b, held.a),
                float4(live.r, live.g, live.b, live.a),
                clamp(uLiveMix, 0.0, 1.0));
            return half4(half3(outColor.r, outColor.g, outColor.b), outColor.a);
        }
        """;

    private static readonly UniformField[] LayoutFields =
    [
        new("uLiveMix", ParamType.Float, 0, 4),
        new("uTime", ParamType.Float, 4, 4),
        new("uResolution", ParamType.Vec2, 8, 8),
    ];

    public string Id => "fx.frame_hold";

    public string Title => "Frame Hold";

    public EffectCategory Category => EffectCategory.Feedback;

    /// <summary>One-line explanation; empty until the catalog's description table is applied.</summary>
    public string Description { get; private set; } = string.Empty;

    public IReadOnlyList<EffectParam> Params { get; private set; } =
    [
        new EffectParam("holdSec", ParamType.Float, "Hold", 0.5f, 0.05f, 4f),
        new EffectParam("release", ParamType.Toggle, "Release", false, 0f, 1f, 1f),
        new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true),
        new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f,
            AutoDriven: true),
    ];

    public static ReadOnlySpan<UniformField> Layout => LayoutFields;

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

        ICompiledShader shader = host.CompileShader(SkSl, ShaderLanguage.SkSl, LayoutFields);
        return new Instance(host, shader);
    }

    /// <summary>One node-local capture texture and a three-state Live/Held/Releasing machine.</summary>
    public sealed class Instance : IEffectInstance
    {
        private const int UniformBlockSize = 4 * sizeof(float);

        private readonly IEffectHost _host;
        private readonly ICompiledShader _shader;
        private GpuTextureRef _capture;
        private int _width = 1;
        private int _height = 1;
        private float _holdSec = 0.5f;
        private bool _release;
        private bool _lastRelease;
        private bool _holding;
        private bool _releasing;
        private float _releaseElapsed;
        private double _lastFrameTime;
        private bool _hasLastFrameTime;
        private float _liveMix = 1f;
        private bool _disposed;

        public Instance(IEffectHost host, ICompiledShader shader)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _shader = shader ?? throw new ArgumentNullException(nameof(shader));
        }

        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            if (!values.IsEmpty)
                _holdSec = Math.Max(values[0].X, 0.001f);
            if (values.Length > 1)
                _release = values[1].X >= 0.5f;
        }

        public void Initialize(in FrameInfo frame)
        {
            int width = Math.Max(1, frame.Width);
            int height = Math.Max(1, frame.Height);
            if (_capture.IsValid && _width == width && _height == height)
                return;

            bool resizing = _capture.IsValid;
            if (resizing)
                _host.ReleaseTexture(_capture);
            _width = width;
            _height = height;
            _capture = _host.CreateTexture(width, height, TexturePixelFormat.Rgba8);

            // A new capture has no content: degrade to Live instead of presenting uninitialized pixels.
            _holding = false;
            _releasing = false;
            _releaseElapsed = 0;
            _lastFrameTime = 0;
            _hasLastFrameTime = false;
            _liveMix = 1f;
            _lastRelease = resizing && _release;
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);
            if (!_capture.IsValid)
            {
                if (src.IsValid)
                    render.Blit(src, dst);
                else
                    render.Clear(dst);
                return;
            }
            if (!src.IsValid)
            {
                // A half-wired branch must degrade, not throw from the backend's source-slot lookup.
                _lastRelease = _release;
                _hasLastFrameTime = false;
                render.Clear(dst);
                return;
            }

            double delta = _hasLastFrameTime ? Math.Max(0, ctx.TimeSeconds - _lastFrameTime) : 0;
            _lastFrameTime = ctx.TimeSeconds;
            _hasLastFrameTime = true;
            bool pulse = _release && !_lastRelease;
            _lastRelease = _release;
            if (pulse)
            {
                if (_holding)
                {
                    _holding = false;
                    _releasing = true;
                    _releaseElapsed = 0;
                    _liveMix = 0f;
                }
                else
                {
                    render.Clear(_capture);
                    render.Blit(src, _capture);
                    _holding = true;
                    _releasing = false;
                    _liveMix = 0f;
                }
            }
            else if (_holding)
            {
                _liveMix = 0f;
            }
            else if (_releasing)
            {
                _releaseElapsed += (float)delta;
                float t = Math.Clamp(_releaseElapsed / _holdSec, 0f, 1f);
                _liveMix = t * t * (3f - 2f * t);
                if (t >= 1f)
                    _releasing = false;
            }
            else
            {
                _liveMix = 1f;
            }

            Span<byte> block = stackalloc byte[UniformBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(block, _liveMix);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(sizeof(float), sizeof(float)), (float)ctx.TimeSeconds);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(2 * sizeof(float), sizeof(float)), _width);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(3 * sizeof(float), sizeof(float)), _height);
            Span<GpuTextureRef> capture = stackalloc GpuTextureRef[1];
            capture[0] = _capture;
            render.DrawPassHistory(_shader, src, capture, dst, block);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_capture.IsValid)
                _host.ReleaseTexture(_capture);
            _capture = default;
        }
    }
}
