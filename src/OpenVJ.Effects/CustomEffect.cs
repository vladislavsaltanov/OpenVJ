using System.Buffers.Binary;
using System.Text;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects;

/// <summary>
/// Author-programmed video node (<c>fx.custom</c>): the user writes an SkSL body fragment and the engine wraps it
/// with the uniform/child plumbing (<c>srcTex</c>, <c>uResolution</c>, <c>uTime</c>, fixed argument slots
/// <c>arg0</c>..<c>arg7</c>, input copy and <c>out</c> identity). Empty code and compile failures pass the input
/// through unchanged (degrade, never fail).
/// </summary>
public sealed class CustomEffect : IEffect, IDescribableEffect
{
    public const string EffectId = "fx.custom";
    public const string DefaultInputName = "In";
    private const int MaxArgs = 8;
    private const int UniformBlockSize = 44; // uResolution(8) + uTime(4) + arg0..arg7(32)

    private static readonly UniformField[] LayoutFields = BuildLayout();

    public string Id => EffectId;

    public string Title => "Custom Function";

    public EffectCategory Category => EffectCategory.Math;

    /// <summary>One-line explanation; empty until the catalog's description table is applied.</summary>
    public string Description { get; private set; } = string.Empty;

    public IReadOnlyList<EffectParam> Params { get; private set; } = DefaultParams();

    void IDescribableEffect.ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts)
    {
        Description = summary;
        Params = EffectDescriptionWriter.Describe(Params, paramTexts);
    }

    /// <summary>[Query] Uniform layout the generated wrapper expects, shared with the uniform-block packing.</summary>
    public static ReadOnlySpan<UniformField> Layout => LayoutFields;

    private static EffectParam[] DefaultParams()
    {
        EffectParam[] parameters = new EffectParam[MaxArgs];
        for (int i = 0; i < MaxArgs; i++)
        {
            parameters[i] = new EffectParam($"arg{i}", ParamType.Float, $"Arg {i + 1}", 0f, -4f, 4f, 0.01f);
        }

        return parameters;
    }

    private static UniformField[] BuildLayout()
    {
        UniformField[] fields = new UniformField[2 + MaxArgs];
        fields[0] = new UniformField("uResolution", ParamType.Vec2, 0, 8);
        fields[1] = new UniformField("uTime", ParamType.Float, 8, 4);
        for (int i = 0; i < MaxArgs; i++)
            fields[2 + i] = new UniformField($"arg{i}", ParamType.Float, 12 + 4 * i, 4);
        return fields;
    }

    /// <summary>
    /// [Query] Generates the SkSL wrapper around <paramref name="code"/>: the declared input becomes a local
    /// <c>half4</c> sampled at <c>p</c>, declared arguments alias <c>arg0</c>..<c>arg7</c>, and <c>out</c> starts as
    /// a copy of the input so an empty body is identity.
    /// </summary>
    public static string BuildSource(string code, string inputName, IReadOnlyList<string>? argNames)
    {
        string input = string.IsNullOrWhiteSpace(inputName) ? DefaultInputName : inputName;
        StringBuilder builder = new(512);
        builder.AppendLine("uniform shader srcTex;");
        builder.AppendLine("uniform float2 uResolution;");
        builder.AppendLine("uniform float uTime;");
        for (int i = 0; i < MaxArgs; i++)
            builder.Append("uniform float arg").Append(i).AppendLine(";");
        builder.AppendLine();
        builder.AppendLine("half4 main(float2 p) {");
        builder.Append("    half4 ").Append(input).AppendLine(" = srcTex.eval(p);");
        if (argNames is not null)
        {
            int count = Math.Min(argNames.Count, MaxArgs);
            for (int i = 0; i < count; i++)
            {
                if (!string.IsNullOrWhiteSpace(argNames[i]))
                    builder.Append("    float ").Append(argNames[i]).Append(" = arg").Append(i).AppendLine(";");
            }
        }

        builder.Append("    half4 Out = ").Append(input).AppendLine(";");
        builder.AppendLine(code);
        builder.AppendLine("    return Out;");
        builder.AppendLine("}");
        return builder.ToString();
    }

    public IEffectInstance Create(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.SupportsShaderLanguage(ShaderLanguage.SkSl))
            throw new NotSupportedException("The active backend cannot compile SkSL, so fx.custom cannot run.");
        return new Instance(host);
    }

    /// <summary>Per-node instance: compiles the wrapped body on custom-data changes and draws one pass per frame.</summary>
    public sealed class Instance : IEffectInstance
    {
        private readonly IEffectHost _host;
        private readonly float[] _args = new float[MaxArgs];
        private readonly byte[] _block = new byte[UniformBlockSize];
        private ICompiledShader? _shader;
        private bool _passthrough = true;
        private int _width = 1;
        private int _height = 1;

        public Instance(IEffectHost host) => _host = host ?? throw new ArgumentNullException(nameof(host));

        /// <summary>Last SkSL compile error, or null when the current body compiled (or is empty).</summary>
        public string? Error { get; private set; }

        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        public void SetCustom(string? code, string? inputName, IReadOnlyList<string>? argNames)
        {
            string body = code ?? string.Empty;
            if (string.IsNullOrWhiteSpace(body))
            {
                _shader = null;
                _passthrough = true;
                Error = null;
                return;
            }

            try
            {
                string source = BuildSource(body, inputName ?? DefaultInputName, argNames);
                _shader = _host.CompileShader(source, ShaderLanguage.SkSl, LayoutFields);
                _passthrough = false;
                Error = null;
            }
            catch (Exception exception)
            {
                _shader = null;
                _passthrough = true;
                Error = exception.Message;
                _host.Log($"fx.custom compile failed, passing input through: {exception.Message}");
            }
        }

        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            int count = Math.Min(values.Length, MaxArgs);
            for (int i = 0; i < count; i++)
                _args[i] = values[i].X;
        }

        public void Initialize(in FrameInfo frame)
        {
            _width = frame.Width;
            _height = frame.Height;
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
            ArgumentNullException.ThrowIfNull(render);

            if (_passthrough || _shader is null)
            {
                if (src.IsValid)
                    render.Blit(src, dst);
                else
                    render.Clear(dst);
                return;
            }

            Span<byte> block = _block;
            BinaryPrimitives.WriteSingleLittleEndian(block[..4], _width);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(4, 4), _height);
            BinaryPrimitives.WriteSingleLittleEndian(block.Slice(8, 4), (float)ctx.TimeSeconds);
            for (int i = 0; i < MaxArgs; i++)
                BinaryPrimitives.WriteSingleLittleEndian(block.Slice(12 + 4 * i, 4), _args[i]);

            render.DrawPass(_shader, src, dst, block);
        }

        // The compiled shader is owned by the backend's per-source cache; nothing here is disposable.
        public void Dispose()
        {
        }
    }
}
