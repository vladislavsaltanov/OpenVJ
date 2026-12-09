using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using OpenVJ.Core.Inference;

namespace OpenVJ.Inference;

/// <summary>
/// Async person-mask service: resolves the best parity-verified execution provider, maintains pre-allocated
/// zero-alloc ORT buffers (including static-shape recurrent <c>r1..r4</c> ping-pong banks for RVM MobileNetV3),
/// strips letterbox bars into tight active coverage, and publishes immutable <see cref="PersonMask"/> frames.
/// </summary>
public sealed class OrtMaskSource : IMaskSource
{
    private const int ShutdownTimeoutMilliseconds = 2000;

    private readonly string _modelPath;
    private readonly string _modelId;
    private readonly int _inputSize;
    private readonly float _downsampleRatio;
    private readonly string? _forcedProvider;
    private readonly int _dmlDeviceId;
    private readonly TimeProvider _time;
    private readonly SingleSlotChannel<PersonMask> _masks = new();
    private readonly SemaphoreSlim _submitted = new(0, 1);
    private readonly object _gate = new();

    private volatile bool _enabled = true;
    private int _lifecycleState; // 0 = idle, 1 = starting, 2 = running, 3 = disposing/disposed
    private int _resetRequested;

    // Submission slot: TrySubmit writes _submitRgb, the worker swaps it for _workRgb under _gate.
    private byte[]? _submitRgb;
    private byte[]? _workRgb;
    private bool _pending;
    private long _pendingFrameIndex;
    private double _pendingTimestampSeconds;
    private int _pendingSourceWidth;
    private int _pendingSourceHeight;
    private long _submitDrops;

    // Worker-owned inference state built once during StartAsync.
    private int _pixels;
    private InferenceSession? _session;
    private MaskSessionRunner? _runner;
    private MaskContentRect _lastContentRect;
    private bool _hasLastContentRect;
    private CancellationTokenSource? _lifecycle;
    private Thread? _worker;

    private MaskBackendInfo _backend = new("not started", 0, 0, "StartAsync has not run");

    public OrtMaskSource(
        string modelPath,
        int inputSize = 256,
        string? forcedProvider = null,
        TimeProvider? time = null,
        string? modelId = null,
        float downsampleRatio = 1.0f,
        int dmlDeviceId = -1)
    {
        _dmlDeviceId = dmlDeviceId;
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("The segmentation model path is required.", nameof(modelPath));
        if (inputSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(inputSize), inputSize, "The model input size must be positive.");

        _modelPath = modelPath;
        _inputSize = inputSize;
        _forcedProvider = forcedProvider;
        _time = time ?? TimeProvider.System;
        _modelId = string.IsNullOrWhiteSpace(modelId) ? Path.GetFileNameWithoutExtension(modelPath) : modelId;
        _downsampleRatio = downsampleRatio > 0f ? downsampleRatio : 1.0f;
    }

    /// <summary>[Query] Resolved provider and measured cost; a placeholder until StartAsync returns.</summary>
    public MaskBackendInfo Backend => _backend;

    /// <summary>
    /// [Command] False stops inference cost; transitioning false -> true requests clean recurrent reset.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!_enabled && value)
                ResetState();
            _enabled = value;
        }
    }

    /// <summary>[Query] Frames superseded before inference plus unconsumed masks.</summary>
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

    /// <summary>[Command] Requests clearing temporal RVM buffers on the next inferred frame.</summary>
    public void ResetState() => Interlocked.Exchange(ref _resetRequested, 1);

    /// <summary>
    /// [Command] Resolves the EP with DirectML vs CPU parity verification, allocates static ping-pong runners,
    /// and starts the MTA worker thread.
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

        if (!TryBuildRunner(provider, out InferenceSession? session, out MaskSessionRunner? runner))
        {
            backend = new MaskBackendInfo(MachineProfile.CpuProvider, 0, 0, $"preferred {provider} unusable; default CPU EP");
            if (!TryBuildRunner(MachineProfile.CpuProvider, out session, out runner))
                throw new InvalidOperationException($"The segmentation model '{_modelPath}' could not be loaded by any execution provider.");
        }

        lock (_gate)
        {
            if (Volatile.Read(ref _lifecycleState) == 3)
            {
                runner!.Dispose();
                session!.Dispose();
                return;
            }

            _backend = backend;
            _session = session;
            _runner = runner;

            _pixels = _inputSize * _inputSize;
            _submitRgb = new byte[_pixels * 3];
            _workRgb = new byte[_pixels * 3];

            _lifecycle = new CancellationTokenSource();
            _worker = new Thread(Run) { IsBackground = true, Name = "OpenVJ mask inference" };
            if (OperatingSystem.IsWindows())
                _worker.SetApartmentState(ApartmentState.MTA);
            Interlocked.CompareExchange(ref _lifecycleState, 2, 1);
            _worker.Start();
        }
    }

    public bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds)
        => TrySubmit(rgb, size, frameIndex, timestampSeconds, size, size);

    public bool TrySubmit(ReadOnlySpan<byte> rgb, int size, long frameIndex, double timestampSeconds,
        int sourceWidth, int sourceHeight)
    {
        if (!_enabled || size != _inputSize)
            return false;

        lock (_gate)
        {
            byte[]? target = _submitRgb;
            int bytes = _pixels * 3;
            if (Volatile.Read(ref _lifecycleState) != 2 || target is null || bytes <= 0 || rgb.Length < bytes)
                return false;

            if (_pending)
                _submitDrops++;
            else
                _pending = true;

            rgb[..bytes].CopyTo(target);
            _pendingFrameIndex = frameIndex;
            _pendingTimestampSeconds = timestampSeconds;
            _pendingSourceWidth = sourceWidth;
            _pendingSourceHeight = sourceHeight;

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

        if (worker is null || !worker.IsAlive)
        {
            _runner?.Dispose();
            _runner = null;
            _session?.Dispose();
            _session = null;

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

    private async Task<(string Provider, MaskBackendInfo Backend)> ResolveBackendAsync(CancellationToken cancellationToken)
    {
        if (_forcedProvider is not null)
            return (_forcedProvider, new MaskBackendInfo(_forcedProvider, 0, 0, "forced by the caller; not measured"));

        if (MachineProfile.TryLoad(MachineProfile.DefaultPath, _modelId, out MachineProfile cached))
        {
            return (cached.MaskProvider, new MaskBackendInfo(
                cached.MaskProvider,
                cached.MeasuredMs,
                cached.MeasuredMs > 0 ? 1000.0 / cached.MeasuredMs : 0,
                $"cached openvj.machine.json ({_modelId})"));
        }

        MaskBackendInfo raced = await EpBenchmark.SelectAsync(
            _modelPath, _inputSize, _modelId, _downsampleRatio, _time, cancellationToken, _dmlDeviceId).ConfigureAwait(false);
        new MachineProfile(raced.Provider, raced.MillisecondsPerFrame, _modelId).TrySave(MachineProfile.DefaultPath);
        return (raced.Provider, raced);
    }

    private bool TryBuildRunner(string provider, out InferenceSession? session, out MaskSessionRunner? runner)
    {
        session = null;
        runner = null;
        SessionOptions? options = null;
        try
        {
            options = MaskExecutionProviderFactory.CreateSessionOptions(provider, dmlDeviceId: _dmlDeviceId);
            session = new InferenceSession(_modelPath, options);
            runner = new MaskSessionRunner(session, _inputSize, _downsampleRatio);
            return true;
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[mask] {provider} session failed: {exception.GetType().Name}: {exception.Message}");
            runner?.Dispose();
            session?.Dispose();
            runner = null;
            session = null;
            return false;
        }
        finally
        {
            options?.Dispose();
        }
    }

    private void Run()
    {
        MaskSessionRunner runner = _runner!;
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

            if (!TryTakePending(out byte[] rgb, out long frameIndex, out double timestampSeconds,
                    out int srcWidth, out int srcHeight))
            {
                continue;
            }

            try
            {
                Infer(runner, rgb, frameIndex, timestampSeconds, srcWidth, srcHeight);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"[mask] inference failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    private bool TryTakePending(out byte[] rgb, out long frameIndex, out double timestampSeconds,
        out int srcWidth, out int srcHeight)
    {
        lock (_gate)
        {
            if (!_pending)
            {
                rgb = [];
                frameIndex = 0;
                timestampSeconds = 0;
                srcWidth = 0;
                srcHeight = 0;
                return false;
            }

            byte[] taken = _submitRgb!;
            _submitRgb = _workRgb;
            _workRgb = taken;

            rgb = taken;
            frameIndex = _pendingFrameIndex;
            timestampSeconds = _pendingTimestampSeconds;
            srcWidth = _pendingSourceWidth;
            srcHeight = _pendingSourceHeight;
            _pending = false;
            return true;
        }
    }

    private void Infer(MaskSessionRunner runner, byte[] rgb, long frameIndex, double timestampSeconds,
        int srcWidth, int srcHeight)
    {
        MaskContentRect rect = MaskLetterbox.ComputeContentRect(srcWidth, srcHeight, _inputSize);
        bool reset = Interlocked.Exchange(ref _resetRequested, 0) != 0
            || (_hasLastContentRect && rect != _lastContentRect);
        _lastContentRect = rect;
        _hasLastContentRect = true;

        MaskTransforms.ToNchw(rgb, runner.SrcBuffer.AsSpan(0, _pixels * 3), _inputSize);
        ReadOnlySpan<float> alphaBox = runner.RunStep(resetState: reset);

        byte[] mask = new byte[rect.PixelCount];
        MaskTransforms.ExtractContentMask(alphaBox, _inputSize, rect, mask);
        _masks.TryPublish(new PersonMask(mask, rect.ContentWidth, rect.ContentHeight, frameIndex, timestampSeconds));
    }
}
