using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OpenVJ.Core.Inference;
using OpenVJ.Effects;
using OpenVJ.Effects.Catalog;
using OpenVJ.Inference;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Windows.Inference;

/// <summary>
/// Quality and geometric alignment verification for Track 4: validates real RVM segmentation on a portrait fixture
/// and end-to-end letterbox -> inference -> rectangular mask upload -> <c>fx.cutout</c>/<c>fx.bg_replace</c> SkSL
/// composition across 16:9 and 9:16 canvas aspect ratios.
/// </summary>
public sealed class Track4MaskQualityTests
{
    private const int BoxSize = 256;

    [Fact]
    public async Task PortraitFixture_RvmProducesCleanMatteWithSoftEdges()
    {
        ResolvedMaskModel? resolved = MaskModelLocator.Resolve(
            baseDirectory: AppContext.BaseDirectory,
            userCacheDirectory: MaskModelLocator.DefaultUserCacheDirectory);
        if (resolved is null || resolved.IsStandIn)
            return; // RVM weights are excluded from git; CI runners without cached weights skip cleanly.

        using SKBitmap portrait = LoadPortraitFixture();
        await using OrtMaskSource maskSource = new(
            resolved.ModelPath,
            resolved.InputSize,
            modelId: resolved.ModelId,
            downsampleRatio: resolved.DownsampleRatio);
        await maskSource.StartAsync(CancellationToken.None);

        MaskContentRect contentRect = MaskLetterbox.ComputeContentRect(portrait.Width, portrait.Height, BoxSize);
        byte[] rgb = CaptureLetterboxedRgb(portrait, BoxSize, contentRect);

        // Run 3 passes on the steady portrait so RVM recurrent states stabilize as in live video.
        PersonMask matte = default;
        for (int f = 1; f <= 3; f++)
            matte = await InferOneAsync(maskSource, rgb, f, portrait.Width, portrait.Height);

        Assert.Equal(contentRect.ContentWidth, matte.Width);
        Assert.Equal(contentRect.ContentHeight, matte.Height);

        float centerAlpha = MeanNormalizedAlpha(matte, 0.35f, 0.65f, 0.30f, 0.85f);
        float topLeftAlpha = MeanNormalizedAlpha(matte, 0.00f, 0.14f, 0.00f, 0.16f);
        float topRightAlpha = MeanNormalizedAlpha(matte, 0.86f, 1.00f, 0.00f, 0.16f);
        int softPixels = matte.R8.Count(b => b > 0 && b < 255);

        Assert.True(centerAlpha >= 0.80f, $"Subject center mean alpha {centerAlpha:F3} < 0.80 on portrait fixture.");
        Assert.True(topLeftAlpha <= 0.15f, $"Top-left background alpha {topLeftAlpha:F3} > 0.15.");
        Assert.True(topRightAlpha <= 0.15f, $"Top-right background alpha {topRightAlpha:F3} > 0.15.");
        Assert.True(softPixels > 20, $"Expected soft edge matte transition band, got only {softPixels} semi-transparent pixels.");
    }

    [Theory]
    [InlineData(320, 180)]
    [InlineData(180, 320)]
    public async Task MaskPipeline_EndToEndAlignment_PreservesAspectAcross16By9And9By16Canvases(int canvasW, int canvasH)
    {
        using SKBitmap portrait = LoadPortraitFixture();
        using SKSurface canvasSurface = CreatePortraitSceneCanvas(portrait, canvasW, canvasH);

        MaskContentRect contentRect = MaskLetterbox.ComputeContentRect(canvasW, canvasH, BoxSize);
        PersonMask matte;

        ResolvedMaskModel? resolved = MaskModelLocator.Resolve(
            baseDirectory: AppContext.BaseDirectory,
            userCacheDirectory: MaskModelLocator.DefaultUserCacheDirectory);
        if (resolved is { IsStandIn: false })
        {
            byte[] rgb = CaptureLetterboxedRgb(canvasSurface, canvasW, canvasH, BoxSize, contentRect);
            await using OrtMaskSource maskSource = new(
                resolved.ModelPath,
                resolved.InputSize,
                modelId: resolved.ModelId,
                downsampleRatio: resolved.DownsampleRatio);
            await maskSource.StartAsync(CancellationToken.None);

            matte = default;
            for (int f = 1; f <= 3; f++)
                matte = await InferOneAsync(maskSource, rgb, f, canvasW, canvasH);
        }
        else
        {
            // Fallback for CI without downloaded RVM weights: verify rectangular uMaskSize alignment with synthetic ellipse matte.
            matte = BuildCenteredEllipticalMatte(contentRect.ContentWidth, contentRect.ContentHeight);
        }

        Assert.Equal(contentRect.ContentWidth, matte.Width);
        Assert.Equal(contentRect.ContentHeight, matte.Height);

        using CpuMaskEffectHarness harness = new(canvasSurface, canvasW, canvasH, matte);
        IReadOnlyList<IEffect> catalog = MaskKeyEffects.CreateAll(harness);

        // 1. fx.cutout in RVM soft mode (model = 1): centered subject opaque, corners cut out cleanly.
        IEffect cutout = catalog.Single(effect => effect.Id == "fx.cutout");
        byte[] cutoutOut = harness.Render(cutout, values =>
        {
            values[0] = new ParamValue(1f); // model = RVM soft alpha
        });

        float cutCenterA = MeanNormalizedAlphaRgba(cutoutOut, canvasW, canvasH, 0.42f, 0.58f, 0.35f, 0.65f);
        float cutCornerTlA = MeanNormalizedAlphaRgba(cutoutOut, canvasW, canvasH, 0.00f, 0.12f, 0.00f, 0.12f);
        float cutCornerTrA = MeanNormalizedAlphaRgba(cutoutOut, canvasW, canvasH, 0.88f, 1.00f, 0.00f, 0.12f);

        Assert.True(cutCenterA >= 0.75f, $"{canvasW}x{canvasH} fx.cutout center alpha {cutCenterA:F3} < 0.75");
        Assert.True(cutCornerTlA <= 0.20f, $"{canvasW}x{canvasH} fx.cutout TL corner alpha {cutCornerTlA:F3} > 0.20");
        Assert.True(cutCornerTrA <= 0.20f, $"{canvasW}x{canvasH} fx.cutout TR corner alpha {cutCornerTrA:F3} > 0.20");

        // 2. fx.bg_replace: center preserves bright subject pixels while top corners receive gradient backdrop.
        IEffect bgReplace = catalog.Single(effect => effect.Id == "fx.bg_replace");
        byte[] bgOut = harness.Render(bgReplace);

        float centerLuma = MeanLumaRgba(bgOut, canvasW, canvasH, 0.42f, 0.58f, 0.35f, 0.65f);
        float topCornerLuma = MeanLumaRgba(bgOut, canvasW, canvasH, 0.02f, 0.12f, 0.02f, 0.12f);
        Assert.True(centerLuma > topCornerLuma + 0.15f,
            $"{canvasW}x{canvasH} fx.bg_replace subject center luma {centerLuma:F3} did not separate above backdrop corner luma {topCornerLuma:F3}");
    }

    private static SKBitmap LoadPortraitFixture()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "portrait_test.jpg");
        Assert.True(File.Exists(path), $"Portrait fixture not found at {path}");
        SKBitmap? bitmap = SKBitmap.Decode(path);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    private static SKSurface CreatePortraitSceneCanvas(SKBitmap portrait, int width, int height)
    {
        SKSurface surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(new SKColor(28, 32, 36, 255));
        float scale = Math.Min((float)width / portrait.Width, (float)height / portrait.Height);
        float drawW = portrait.Width * scale;
        float drawH = portrait.Height * scale;
        SKRect dest = SKRect.Create((width - drawW) * 0.5f, (height - drawH) * 0.5f, drawW, drawH);
        using SKImage img = SKImage.FromBitmap(portrait);
        surface.Canvas.DrawImage(img, dest, new SKSamplingOptions(SKFilterMode.Linear));
        return surface;
    }

    private static byte[] CaptureLetterboxedRgb(SKBitmap bitmap, int boxSize, MaskContentRect content)
    {
        using SKSurface surface = SKSurface.Create(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using SKImage img = SKImage.FromBitmap(bitmap);
        surface.Canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default);
        return CaptureLetterboxedRgb(surface, bitmap.Width, bitmap.Height, boxSize, content);
    }

    private static byte[] CaptureLetterboxedRgb(SKSurface source, int srcW, int srcH, int boxSize, MaskContentRect content)
    {
        using SKSurface capture = SKSurface.Create(new SKImageInfo(boxSize, boxSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        capture.Canvas.Clear(new SKColor(0, 0, 0, 255));
        capture.Canvas.Save();
        capture.Canvas.Translate(content.PadX, content.PadY);
        capture.Canvas.Scale((float)content.ContentWidth / srcW, (float)content.ContentHeight / srcH);
        source.Draw(capture.Canvas, 0, 0, null);
        capture.Canvas.Restore();

        int pixels = boxSize * boxSize;
        byte[] rgba = new byte[pixels * 4];
        GCHandle pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            Assert.True(capture.ReadPixels(
                new SKImageInfo(boxSize, boxSize, SKColorType.Rgba8888, SKAlphaType.Unpremul),
                pin.AddrOfPinnedObject(), boxSize * 4, 0, 0));
        }
        finally
        {
            pin.Free();
        }

        byte[] rgb = new byte[pixels * 3];
        for (int i = 0, s = 0, d = 0; i < pixels; i++, s += 4, d += 3)
        {
            rgb[d] = rgba[s];
            rgb[d + 1] = rgba[s + 1];
            rgb[d + 2] = rgba[s + 2];
        }
        return rgb;
    }

    private static async Task<PersonMask> InferOneAsync(OrtMaskSource source, byte[] rgb, long frameIndex, int srcW, int srcH)
    {
        Assert.True(source.TrySubmit(rgb, BoxSize, frameIndex, frameIndex / 30.0, srcW, srcH));
        for (int i = 0; i < 400; i++)
        {
            if (source.TryAcquireLatestMask(out PersonMask mask) && mask.FrameIndex == frameIndex)
                return mask;
            await Task.Delay(10);
        }

        throw new TimeoutException($"RVM inference timed out on frame {frameIndex}.");
    }

    private static PersonMask BuildCenteredEllipticalMatte(int width, int height)
    {
        byte[] r8 = new byte[width * height];
        float cx = width * 0.5f;
        float cy = height * 0.52f;
        float rx = width * 0.24f;
        float ry = height * 0.34f;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float nx = (x + 0.5f - cx) / rx;
                float ny = (y + 0.5f - cy) / ry;
                float d = MathF.Sqrt(nx * nx + ny * ny);
                float a = Math.Clamp(1.0f - (d - 0.85f) / 0.25f, 0f, 1f);
                r8[y * width + x] = (byte)Math.Round(a * 255f);
            }
        }
        return new PersonMask(r8, width, height, 1, 0.0);
    }

    private static float MeanNormalizedAlpha(in PersonMask mask, float x0, float x1, float y0, float y1)
    {
        int minX = Math.Clamp((int)(mask.Width * x0), 0, mask.Width - 1);
        int maxX = Math.Clamp((int)(mask.Width * x1), minX + 1, mask.Width);
        int minY = Math.Clamp((int)(mask.Height * y0), 0, mask.Height - 1);
        int maxY = Math.Clamp((int)(mask.Height * y1), minY + 1, mask.Height);

        double sum = 0;
        int count = 0;
        for (int y = minY; y < maxY; y++)
        {
            for (int x = minX; x < maxX; x++)
            {
                sum += mask.R8[y * mask.Width + x] / 255.0;
                count++;
            }
        }

        return (float)(sum / count);
    }

    private static float MeanNormalizedAlphaRgba(byte[] rgba, int w, int h, float x0, float x1, float y0, float y1)
    {
        int minX = Math.Clamp((int)(w * x0), 0, w - 1);
        int maxX = Math.Clamp((int)(w * x1), minX + 1, w);
        int minY = Math.Clamp((int)(h * y0), 0, h - 1);
        int maxY = Math.Clamp((int)(h * y1), minY + 1, h);

        double sum = 0;
        int count = 0;
        for (int y = minY; y < maxY; y++)
        {
            for (int x = minX; x < maxX; x++)
            {
                sum += rgba[(y * w + x) * 4 + 3] / 255.0;
                count++;
            }
        }

        return (float)(sum / count);
    }

    private static float MeanLumaRgba(byte[] rgba, int w, int h, float x0, float x1, float y0, float y1)
    {
        int minX = Math.Clamp((int)(w * x0), 0, w - 1);
        int maxX = Math.Clamp((int)(w * x1), minX + 1, w);
        int minY = Math.Clamp((int)(h * y0), 0, h - 1);
        int maxY = Math.Clamp((int)(h * y1), minY + 1, h);

        double sum = 0;
        int count = 0;
        for (int y = minY; y < maxY; y++)
        {
            for (int x = minX; x < maxX; x++)
            {
                int idx = (y * w + x) * 4;
                sum += (0.299 * rgba[idx] + 0.587 * rgba[idx + 1] + 0.114 * rgba[idx + 2]) / 255.0;
                count++;
            }
        }

        return (float)(sum / count);
    }

    private sealed class CpuMaskEffectHarness : IEffectHost, IRenderContext, IDisposable
    {
        private readonly Dictionary<int, SKSurface> _surfaces = [];
        private readonly GpuTextureRef _source;
        private readonly GpuTextureRef _mask;
        private readonly GpuTextureRef _dest;
        private readonly int _width;
        private readonly int _height;
        private int _nextSlot = 1;

        public CpuMaskEffectHarness(SKSurface sourceSurface, int width, int height, in PersonMask mask)
        {
            _width = width;
            _height = height;
            _source = AllocateSurfaceCopy(sourceSurface, width, height);
            _mask = UploadMaskSurface(mask);
            _dest = CreateSurface(width, height);
        }

        public byte[] Render(IEffect effect, Action<ParamValue[]>? configure = null)
        {
            using IEffectInstance instance = effect.Create(this);
            instance.Initialize(new FrameInfo(_width, _height, 60, ColorMatrix.Bt709, ColorRange.Full));
            ParamValue[] values = [.. effect.Params.Select(ToParamValue)];
            configure?.Invoke(values);
            instance.SetParams(values);
            instance.Process(new FrameContext(0, 0), this, _source, _dest);

            byte[] rgba = new byte[_width * _height * 4];
            GCHandle pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
            try
            {
                Assert.True(_surfaces[_dest.SlotId].ReadPixels(
                    new SKImageInfo(_width, _height, SKColorType.Rgba8888, SKAlphaType.Premul),
                    pin.AddrOfPinnedObject(), _width * 4, 0, 0));
            }
            finally
            {
                pin.Free();
            }
            return rgba;
        }

        private static ParamValue ToParamValue(EffectParam param) => param.Default switch
        {
            ParamValue pv => pv,
            float f => new ParamValue(f),
            int i => new ParamValue(i),
            bool b => new ParamValue(b ? 1f : 0f),
            _ => default,
        };

        public string ResolveAssetPath(string relativePath) => Path.GetFullPath(relativePath);
        public void Log(string message) { }
        public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;
        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => CreateSurface(width, height);
        public void ReleaseTexture(GpuTextureRef texture) { }

        public ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout)
        {
            SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(shaderSource, out string errors);
            Assert.True(effect is not null && string.IsNullOrEmpty(errors), errors);
            return new CompiledCpuShader(effect!, layout.ToArray());
        }

        public GpuTextureRef GetHistoryFrame(int framesAgo) => default;
        public GpuTextureRef GetMaskTexture() => _mask;
        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
            => CreateSurface(width, height);
        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock) { }
        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal) { }
        public void Clear(GpuTextureRef target) => _surfaces[target.SlotId].Canvas.Clear(SKColors.Transparent);

        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
            CompiledCpuShader compiled = (CompiledCpuShader)shader;
            SKSurface dest = _surfaces[destination.SlotId];
            SKSurface src = _surfaces[source.SlotId];
            SKSurface mask = _surfaces[_mask.SlotId];

            using SKImage srcImg = src.Snapshot();
            using SKImage maskImg = mask.Snapshot();
            using SKShader srcShader = SKShader.CreateImage(srcImg, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear));
            using SKShader maskShader = SKShader.CreateImage(maskImg, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear));

            SKRuntimeEffectUniforms uniforms = new(compiled.Effect);
            foreach (UniformField field in compiled.Layout)
            {
                ReadOnlySpan<byte> slice = uniformBlock[field.ByteOffset..];
                if (field.Type == ParamType.Vec2)
                    uniforms[field.Name] = new[] { BinaryPrimitives.ReadSingleLittleEndian(slice), BinaryPrimitives.ReadSingleLittleEndian(slice[4..]) };
                else
                    uniforms[field.Name] = BinaryPrimitives.ReadSingleLittleEndian(slice);
            }

            SKRuntimeEffectChildren children = new(compiled.Effect)
            {
                ["srcTex"] = srcShader,
            };
            if ((compiled.Effect.Children ?? []).Contains(SkSlEffect.MaskChild))
                children[SkSlEffect.MaskChild] = maskShader;

            using SKShader finalShader = compiled.Effect.ToShader(uniforms, children);
            using SKPaint paint = new() { Shader = finalShader, BlendMode = SKBlendMode.Src };
            dest.Canvas.Clear(SKColors.Transparent);
            dest.Canvas.DrawRect(SKRect.Create(destination.Width, destination.Height), paint);
        }

        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) { }
        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity, bool swapInputs) { }

        private GpuTextureRef CreateSurface(int w, int h)
        {
            int id = _nextSlot++;
            _surfaces[id] = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            return new GpuTextureRef(id, w, h, TexturePixelFormat.Rgba8);
        }

        private GpuTextureRef AllocateSurfaceCopy(SKSurface src, int w, int h)
        {
            GpuTextureRef tex = CreateSurface(w, h);
            using SKImage img = src.Snapshot();
            _surfaces[tex.SlotId].Canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default);
            return tex;
        }

        private GpuTextureRef UploadMaskSurface(in PersonMask mask)
        {
            int id = _nextSlot++;
            SKImageInfo info = new(mask.Width, mask.Height, SKColorType.Alpha8, SKAlphaType.Premul);
            SKSurface surface = SKSurface.Create(info);
            using SKImage img = SKImage.FromPixelCopy(info, mask.R8);
            using SKPaint paint = new() { BlendMode = SKBlendMode.Src };
            surface.Canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default, paint);
            surface.Flush();
            _surfaces[id] = surface;
            return new GpuTextureRef(id, mask.Width, mask.Height, TexturePixelFormat.R8);
        }

        public void Dispose()
        {
            foreach (SKSurface surface in _surfaces.Values)
                surface.Dispose();
            _surfaces.Clear();
        }

        private sealed record CompiledCpuShader(SKRuntimeEffect Effect, UniformField[] Layout) : ICompiledShader
        {
            public void Dispose() => Effect.Dispose();
        }
    }
}
