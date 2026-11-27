using System.Buffers;
using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenVJ.Core.Inference;

namespace OpenVJ.Inference;

/// <summary>
/// Async person-mask service (step-4 §2). StartAsync resolves the EP (cached machine profile, else a first-run
/// race), then one MTA worker infers the newest submitted frame off the render thread. The frame path never
/// waits: a submit copies into a single slot that collapses to the newest frame, and the render loop pulls the
/// newest mask (spec §6.1 pull model).
/// </summary>
public sealed class OrtMaskSource : IMaskSource
{
    private const int ShutdownTimeoutMilliseconds = 2000;

    private readonly string _modelPath;
    private readonly int _inputSize;
    private readonly string? _forcedProvider;
    private readonly TimeProvider _time;
    private readonly SingleSlotChannel<PersonMask> _masks = new();
    private readonly SemaphoreSlim _submitted = new(0, 1);
    private readonly object _gate = new();

    private volatile bool _enabled = true;
    private int _lifecycleState; // 0 = idle, 1 = starting, 2 = running, 3 = disposing/disposed

    // Submission slot: TrySubmit writes _submitRgb, the worker swaps it for _workRgb under _gate, so the render
    // thread never touches a buffer inference is reading and no frame is copied twice.
    private byte[]? _submitRgb;
    private byte[]? _workRgb;
    private bool _pending;
    private long _pendingFrameIndex;
    private double _pendingTimestampSeconds;
    private long _submitDrops;

    // Worker-owned inference state, built once in StartAsync.
    private float[]? _inputFloats;
    private NamedOnnxValue[]? _inputs;
    private string[]? _outputNames;
    private int _pixels;
    private InferenceSession? _session;
    private CancellationTokenSource? _lifecycle;
    private Thread? _worker;

    private MaskBackendInfo _backend = new("not started", 0, 0, "StartAsync has not run");

    /// <param name="modelPath">ONNX segmentation model, 1x3xSxS float32 RGB in [0,1] to 1x1xSxS sigmoid.</param>
    /// <param name="inputSize">Model input edge; the submitted frame must match it exactly.</param>
    /// <param name="forcedProvider">Diagnostic override: skips both the profile and the race.</param>
    /// <param name="time">Clock for the race; defaults to <see cref="TimeProvider.System"/>.</param>
    public OrtMaskSource(string modelPath, int inputSize = 256, string? forcedProvider = null, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("The segmentation model path is required.", nameof(modelPath));
        if (inputSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(inputSize), inputSize, "The model input size must be positive.");

        _modelPath = modelPath;
        _inputSize = inputSize;
        _forcedProvider = forcedProvider;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>[Query] Resolved provider and measured cost; a placeholder until StartAsync returns.</summary>
    public MaskBackendInfo Backend => _backend;

    /// <summary>
    /// [Command] False makes <see cref="TrySubmit"/> refuse before it copies, so a disabled cutout costs neither
    /// the downscale nor the inference (spec §6.2). Enabled with no submitter already costs nothing.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>[Query] Frames that never reached inference plus masks that were never acquired (HUD counter).</summary>
    public long DroppedFrames
    {
        get
        {
            long submitDrops;
            lock (_gate)
                submitDrops = _submitDrops;

            return submitDrops + _masks.Dropped;
        }
    }

    /// <summary>
    /// [Command] Resolves the EP, builds the session and starts the worker. Throws only when the model cannot be
    /// loaded at all: an unusable preferred EP degrades to the default CPU EP (invariant 8).
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        int prev = Interlocked.CompareExchange(ref _lifecycleState, 1, 0);
        if (prev == 3)
            throw new ObjectDisposedException(nameof(OrtMaskSource));
        if (prev != 0)
            throw new InvalidOperationException("The mask source is already started.");
        cancellationToken.ThrowIfCancellationRequested();

        (string provider, MaskBackendInfo backend) = await ResolveBackendAsync(cancellationToken).ConfigureAwait(false);

        if (Volatile.Read(ref _lifecycleState) == 3)
            return;

        InferenceSession? session = TryCreateSession(provider);
        if (session is null)
        {
            // A cached or forced EP disappears with a driver update or an unplugged GPU. The default CPU EP
            // always exists in this package, so a dead EP costs frame rate, never the mask. The cache keeps the
            // preferred EP on purpose: the next start retries it once the hardware is back.
            backend = new MaskBackendInfo(MachineProfile.CpuProvider, 0, 0, $"preferred {provider} unusable; default CPU EP");
            session = TryCreateSession(MachineProfile.CpuProvider)
                ?? throw new InvalidOperationException($"The segmentation model '{_modelPath}' could not be loaded by any execution provider.");
        }

        lock (_gate)
        {
            if (Volatile.Read(ref _lifecycleState) == 3)
            {
                session.Dispose();
                return;
            }

            _backend = backend;
            _session = session;

            // Everything the worker touches exists before the thread starts, so it never races the start.
            _pixels = _inputSize * _inputSize;
            _submitRgb = new byte[_pixels * 3];
            _workRgb = new byte[_pixels * 3];

            // One rented float plane wrapped by one DenseTensor for the whole session: only its contents change
            // per frame, never the tensor (step-4 §2).
            float[] inputFloats = ArrayPool<float>.Shared.Rent(_pixels * 3);
            _inputFloats = inputFloats;
            DenseTensor<float> input = new(
                inputFloats.AsMemory(0, _pixels * 3),
                new[] { 1, 3, _inputSize, _inputSize });
            _inputs = [NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(), input)];
            _outputNames = [session.OutputMetadata.Keys.First()];

            _lifecycle = new CancellationTokenSource();
            _worker = new Thread(Run) { IsBackground = true, Name = "OpenVJ mask inference" };
            _worker.SetApartmentState(ApartmentState.MTA);
            Interlocked.CompareExchange(ref _lifecycleState, 2, 1);
            _worker.Start();
        }
    }

    public bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds)
    {
        if (!_enabled || size != _inputSize)
            return false;

        lock (_gate)
        {
            byte[]? target = _submitRgb;
            int bytes = _pixels * 3;
            if (Volatile.Read(ref _lifecycleState) != 2 || target is null || bytes <= 0 || rgb.Length < bytes)
                return false;

            // Depth 1: a frame the worker has not taken yet is replaced here, so only the newest is ever inferred.
            if (_pending)
                _submitDrops++;
            else
                _pending = true;

            rgb[..bytes].CopyTo(target);
            _pendingFrameIndex = frameIndex;
            _pendingTimestampSeconds = timestampSeconds;

            // The semaphore is a wakeup, not a queue: a pending wakeup already covers this newest frame.
            if (_submitted.CurrentCount == 0)
                _submitted.Release();
        }

        return true;
    }

    public bool TryAcquireLatestMask(out PersonMask mask) => _masks.TryTake(out mask);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _lifecycleState, 3) == 3)
            return;

        _lifecycle?.Cancel();

        Thread? worker = _worker;
        if (worker is not null && worker != Thread.CurrentThread)
            await Task.Run(() => worker.Join(ShutdownTimeoutMilliseconds)).ConfigureAwait(false);

        // A worker wedged in native inference cannot be torn down from here: disposing the session under it would
        // crash the process, so its buffers and the EP leak with the broken provider instead.
        if (worker is null || !worker.IsAlive)
        {
            _session?.Dispose();
            _session = null;

            if (_inputFloats is not null)
                ArrayPool<float>.Shared.Return(_inputFloats);

            _inputFloats = null;
            _inputs = null;
            _outputNames = null;

            lock (_gate)
            {
                _submitted.Dispose();
                _submitRgb = null;
                _workRgb = null;
            }

            _lifecycle?.Dispose();
            _lifecycle = null;
        }
        else
        {
            Trace.WriteLine("[mask] worker did not stop within 2 s; leaving its session and buffers alive");
        }

        _worker = null;
    }

    // [Query] Forced provider beats the cache, the cache beats a fresh race. Only the race writes the cache.
    private async Task<(string Provider, MaskBackendInfo Backend)> ResolveBackendAsync(CancellationToken cancellationToken)
    {
        if (_forcedProvider is not null)
            return (_forcedProvider, new MaskBackendInfo(_forcedProvider, 0, 0, "forced by the caller; not measured"));

        if (MachineProfile.TryLoad(MachineProfile.DefaultPath, out MachineProfile cached))
        {
            return (cached.MaskProvider, new MaskBackendInfo(
                cached.MaskProvider,
                cached.MeasuredMs,
                cached.MeasuredMs > 0 ? 1000.0 / cached.MeasuredMs : 0,
                "cached openvj.machine.json"));
        }

        MaskBackendInfo raced = await EpBenchmark.SelectAsync(_modelPath, _inputSize, _time, cancellationToken).ConfigureAwait(false);
        // A read-only install folder only costs a re-race on the next start, so the result is kept in memory.
        new MachineProfile(raced.Provider, raced.MillisecondsPerFrame).TrySave(MachineProfile.DefaultPath);
        return (raced.Provider, raced);
    }

    // [Command] One session attempt; null when the EP or the model refuses, so the caller can degrade.
    private InferenceSession? TryCreateSession(string provider)
    {
        SessionOptions options = new();
        try
        {
            if (provider != MachineProfile.CpuProvider)
                options.AppendExecutionProvider(provider);

            return new InferenceSession(_modelPath, options);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[mask] {provider} session failed: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
        finally
        {
            options.Dispose();
        }
    }

    // [Command] The worker: wait for a wakeup, take the newest frame, infer, publish. Nothing escapes this loop.
    private void Run()
    {
        InferenceSession session = _session!;
        CancellationToken cancellation = _lifecycle!.Token;

        while (true)
        {
            try
            {
                _submitted.Wait(cancellation);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!TryTakePending(out byte[] rgb, out long frameIndex, out double timestampSeconds))
                continue;

            try
            {
                Infer(session, rgb, frameIndex, timestampSeconds);
            }
            catch (Exception exception)
            {
                // A failed inference (EP reset, unexpected model output) must never kill the worker: the last
                // published mask keeps serving until a good frame arrives (invariant 8).
                Trace.WriteLine($"[mask] inference failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    // [Command] Hands the newest submitted frame to the worker by swapping buffers under the gate.
    private bool TryTakePending(out byte[] rgb, out long frameIndex, out double timestampSeconds)
    {
        lock (_gate)
        {
            if (!_pending)
            {
                rgb = [];
                frameIndex = 0;
                timestampSeconds = 0;
                return false;
            }

            byte[] taken = _submitRgb!;
            _submitRgb = _workRgb;
            _workRgb = taken;

            rgb = taken;
            frameIndex = _pendingFrameIndex;
            timestampSeconds = _pendingTimestampSeconds;
            _pending = false;
            return true;
        }
    }

    // [Command] One inference: planar NCHW into the reused tensor, one Run, publish an immutable mask.
    private void Infer(InferenceSession session, byte[] rgb, long frameIndex, double timestampSeconds)
    {
        MaskTransforms.ToNchw(rgb, _inputFloats!.AsSpan(0, _pixels * 3), _inputSize);

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(_inputs!, _outputNames!);

        // A fresh R8 array per mask: the record is handed to the render thread, so its bytes must never be
        // rewritten under a reader. Together with the output ToArray() (the tensor cannot be read in place) it is
        // the worker's only per-frame allocation — the input tensor and its float plane live for the whole session.
        byte[] mask = new byte[_pixels];
        Tensor<float> output = results.First().AsTensor<float>();
        ReadOnlySpan<float> logits = output is DenseTensor<float> dense
            ? dense.Buffer.Span
            : output.ToArray();
        MaskTransforms.ToMaskBytes(logits, mask);

        _masks.TryPublish(new PersonMask(mask, _inputSize, _inputSize, frameIndex, timestampSeconds));
    }
}
