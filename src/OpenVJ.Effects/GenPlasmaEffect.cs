using System.Buffers.Binary;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects;

/// <summary>
/// Animated plasma generator: a full-frame SkSL generator that reads no source texture and owns no GPU
/// allocation. Skia stays out of this assembly — the shader compiler arrives as a delegate.
/// </summary>
public sealed class GenPlasmaEffect : IEffect, IDescribableEffect
{
    /// <summary>Generator SkSL: iTime animates the bands, iResolution normalises the pixel coordinate.</summary>
    public const string SkSl = @"uniform float iTime; uniform float2 iResolution; half4 main(float2 p){ float2 uv=(p/iResolution)*2.-1.; uv.x*=iResolution.x/iResolution.y; float v=sin(uv.x*4.+iTime)+sin(uv.y*3.-iTime*1.3)+sin((uv.x+uv.y)*2.+iTime*.7); v/=3.; half3 c=half3(sin(v*3.14),sin(v*3.14+2.1),sin(v*3.14+4.2))*.5+.5; return half4(c,1.); }";

    /// <summary>Uniform block layout: iTime Float @0/4, iResolution Vec2 @4/8 (12 B used of a 16 B block).</summary>
    private static readonly UniformField[] LayoutFields =
    [
        new("iTime", ParamType.Float, 0, 4),
        new("iResolution", ParamType.Vec2, 4, 8),
    ];

    private readonly Func<string, ShaderLanguage, UniformField[], ICompiledShader> _compileShader;

    public GenPlasmaEffect(Func<string, ShaderLanguage, UniformField[], ICompiledShader> compileShader)
        => _compileShader = compileShader ?? throw new ArgumentNullException(nameof(compileShader));

    public string Id => "gen.plasma";

    public string Title => "Plasma";

    public EffectCategory Category => EffectCategory.Generator;

    /// <summary>One-line explanation; empty until the catalog's description table is applied.</summary>
    public string Description { get; private set; } = string.Empty;

    public IReadOnlyList<EffectParam> Params { get; private set; } = [new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f)];

    void IDescribableEffect.ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts)
    {
        Description = summary;
        Params = EffectDescriptionWriter.Describe(Params, paramTexts);
    }

    /// <summary>Uniform layout the runtime effect expects, shared with the uniform-blob cache.</summary>
    public static ReadOnlySpan<UniformField> Layout => LayoutFields;

    public IEffectInstance Create(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.SupportsShaderLanguage(ShaderLanguage.SkSl))
            throw new NotSupportedException("The active backend cannot compile SkSL, so gen.plasma cannot run.");

        return new Instance(this, _compileShader);
    }

    /// <summary>Per-node generator instance: packs the uniform block and draws one full-frame shader pass.</summary>
    public sealed class Instance : IEffectInstance
    {
        // iTime(4) + iResolution(8) + 4 B padding: one caller-owned stack block, no per-frame allocation.
        private const int UniformBlockSize = 16;

        private readonly GenPlasmaEffect _owner;
        private readonly Func<string, ShaderLanguage, UniformField[], ICompiledShader> _compileShader;
        private ICompiledShader? _shader;
        private int _width = 1280;
        private int _height = 720;
        private float _speed = 1f;

        public Instance(GenPlasmaEffect owner, Func<string, ShaderLanguage, UniformField[], ICompiledShader> compileShader)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _compileShader = compileShader ?? throw new ArgumentNullException(nameof(compileShader));
            _shader = _compileShader(SkSl, ShaderLanguage.SkSl, LayoutFields);
        }

        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        /// <summary>[Command] Declared order is (speed); the engine drives it from the scene node.</summary>
        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            if (!values.IsEmpty)
                _speed = values[0].X;
        }

        public void Initialize(in FrameInfo frame)
        {
            _width = frame.Width;
            _height = frame.Height;
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);

            // Compiled once per instance: the backend caches by source+layout, so this is a single compile.
            ICompiledShader shader = _shader ??= _compileShader(SkSl, ShaderLanguage.SkSl, LayoutFields);

            Span<byte> block = stackalloc byte[UniformBlockSize];
            BinaryPrimitives.WriteSingleLittleEndian(block[..sizeof(float)], (float)(ctx.TimeSeconds * _speed));
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(4, sizeof(float)), _width);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(8, sizeof(float)), _height);

            render.DrawShader(shader, dst, block);
        }

        // The compiled shader is owned by the backend's per-source cache; nothing here is disposable.
        public void Dispose()
        {
        }
    }
}
