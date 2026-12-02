using OpenVJ.Effects;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// DoD stress graph (spec §3): ten SkSL passes ping-ponged between two pooled temps, one merge composite and
/// the mask cutout. It runs on the render thread only and allocates nothing on the GPU: every texture it
/// touches is either the frame or a pooled temp the backend reclaims at EndFrame.
/// </summary>
internal sealed class StressChain
{
    private const int RingSize = 120;
    private const double PhaseSpeed = 0.25;
    private const double PhaseStep = 0.1;

    private readonly IEngineRenderBackend _backend;
    private readonly TimeProvider _time;
    private readonly PassEffect.Instance[] _instances;
    private readonly double[] _frameMs = new double[RingSize];
    private volatile bool _enabled;
    private int _ringIndex;
    private int _ringCount;
    private double _totalMs;

    public StressChain(IEngineRenderBackend backend,
        Func<string, ShaderLanguage, UniformField[], ICompiledShader> compileShader,
        TimeProvider? timeProvider = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _time = timeProvider ?? TimeProvider.System;

        PassEffect[] passes = PassEffects.CreatePasses(compileShader, DrawPass);
        _instances = new PassEffect.Instance[passes.Length];

        EffectHost host = new(backend);
        for (int i = 0; i < passes.Length; i++)
            _instances[i] = (PassEffect.Instance)passes[i].Create(host);
    }

    /// <summary>[Command] F9 toggle; read once per frame on the render thread.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>[Query] Average issue time over the ring window; 0 until the chain has run.</summary>
    public double MsAverage => _ringCount == 0 ? 0 : _totalMs / _ringCount;

    /// <summary>
    /// [Command] Runs the whole chain over <paramref name="frame"/>: passes, merge, cutout, then the masked
    /// result back onto the frame (SrcOver keeps the frame opaque for Present).
    /// </summary>
    public void Run(in FrameContext ctx, IRenderContext render, GpuTextureRef frame, int width, int height)
    {
        if (!_enabled)
            return;

        ArgumentNullException.ThrowIfNull(render);

        long start = _time.GetTimestamp();
        GpuTextureRef first = render.RentTempTexture(width, height);
        GpuTextureRef second = render.RentTempTexture(width, height);
        GpuTextureRef source = frame;
        GpuTextureRef target = first;
        FrameInfo frameInfo = new(width, height, 60, ColorMatrix.Bt709, ColorRange.Full);

        for (int i = 0; i < _instances.Length; i++)
        {
            PassEffect.Instance pass = _instances[i];
            pass.Initialize(frameInfo);
            pass.Phase = (float)((ctx.TimeSeconds * PhaseSpeed + i * PhaseStep) % 1.0);
            pass.Process(ctx, render, source, target);

            // Each pass reads what the previous one wrote, alternating the two temps: the GPU cost is real.
            source = target;
            target = target.SlotId == first.SlotId ? second : first;
        }

        // One merge step: the other temp still holds the ninth pass, composited onto the final result.
        render.Blit(target, source, BlendMode.Screen);
        _backend.ApplyMask(source, _backend.MaskTexture);
        render.Blit(source, frame, BlendMode.Normal);

        // ponytail: this is issue time on the render thread; the GPU cost surfaces as an FPS drop instead.
        Record(_time.GetElapsedTime(start).TotalMilliseconds);
    }

    // The instance already packed its phase into the block, so the delegate's phase argument is redundant.
    private void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock, float phase)
        => _backend.DrawPass(shader, source, destination, uniformBlock);

    private void Record(double milliseconds)
    {
        if (_ringCount == RingSize)
            _totalMs -= _frameMs[_ringIndex];
        else
            _ringCount++;

        _frameMs[_ringIndex] = milliseconds;
        _totalMs += milliseconds;
        _ringIndex = (_ringIndex + 1) % RingSize;
    }
}
