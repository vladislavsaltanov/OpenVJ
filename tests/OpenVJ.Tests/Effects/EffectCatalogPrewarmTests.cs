using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Startup validation: every declaration is instantiated once through the real host seam and disposed,
/// while broken declarations are reported without bringing the session down.
/// </summary>
public sealed class EffectCatalogPrewarmTests
{
    [Fact]
    public void Prewarm_DisposesHealthyEffectsAndReportsFailures()
    {
        CountingHost host = new();
        CountingEffect healthy = new("fx.good");
        CountingEffect broken = new("fx.broken") { ThrowOnCreate = true };

        IReadOnlyList<string> failed = EffectCatalog.Prewarm(host, [broken, healthy]);

        Assert.Equal(["fx.broken"], failed);
        Assert.Equal(1, healthy.Created);
        Assert.Equal(1, healthy.Disposed);
        Assert.Contains(host.Logs, log => log.Contains("fx.broken", StringComparison.Ordinal));
    }

    [Fact]
    public void Prewarm_SurvivesEveryDeclarationFailing()
    {
        CountingHost host = new();

        IReadOnlyList<string> failed = EffectCatalog.Prewarm(host,
            [new CountingEffect("fx.a") { ThrowOnCreate = true }, new CountingEffect("fx.b") { ThrowOnCreate = true }]);

        Assert.Equal(["fx.a", "fx.b"], failed);
        Assert.Equal(2, host.Logs.Count);
    }

    [Fact]
    public void Prewarm_RealCatalogReportsNoFalseFailures()
    {
        CountingHost host = new();

        IReadOnlyList<string> failed = EffectCatalog.Prewarm(host, EffectCatalog.CreateAll(host));

        Assert.Empty(failed);
        Assert.Empty(host.Logs);
    }

    private sealed class CountingHost : IEffectHost
    {
        public List<string> Logs { get; } = [];

        public string ResolveAssetPath(string relativePath) => relativePath;

        public void Log(string message) => Logs.Add(message);

        public bool SupportsShaderLanguage(ShaderLanguage language) => true;

        public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
            => new StubShader();

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => default;

        public void ReleaseTexture(GpuTextureRef texture) { }
    }

    private sealed class CountingEffect : IEffect
    {
        public CountingEffect(string id) => Id = id;

        public string Id { get; }

        public string Title => Id;

        public EffectCategory Category => EffectCategory.Stylize;

        public IReadOnlyList<EffectParam> Params => [];

        public bool ThrowOnCreate { get; init; }

        public int Created { get; private set; }

        public int Disposed { get; private set; }

        public IEffectInstance Create(IEffectHost host)
        {
            Created++;
            if (ThrowOnCreate)
                throw new InvalidOperationException($"shader for {Id} failed");
            return new CountingInstance(this);
        }

        private sealed class CountingInstance : IEffectInstance
        {
            private readonly CountingEffect _owner;

            public CountingInstance(CountingEffect owner) => _owner = owner;

            public int HistoryFramesRequired => 0;

            public bool RequiresPersonMask => false;

            public void SetParams(ReadOnlySpan<ParamValue> values) { }

            public void Initialize(in FrameInfo frame) { }

            public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst) { }

            public void Dispose() => _owner.Disposed++;
        }
    }

    private sealed class StubShader : ICompiledShader
    {
    }
}
