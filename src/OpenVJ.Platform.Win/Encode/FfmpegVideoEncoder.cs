using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Plugin.Contract;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// ffmpeg-backed record path: the composite is converted BGRA→NV12 on the render adapter through the
/// shared NV12 surface pool, read back on a worker thread and streamed as rawvideo to an ffmpeg child
/// process; audio accumulates as a sidecar WAV and is muxed on stop (video copy). The render thread
/// only hands pool slots to the worker — when every slot is in flight the recording frame is dropped,
/// never the render. The intermediate is always Matroska, so a crash mid-take leaves a playable file.
/// Threading: Encode runs on the render thread, conversion/readback/stdin on the worker, EncodeAudio
/// writes the WAV under a lock from the render thread (small PCM chunks, page-cache bound).
/// </summary>
public sealed class FfmpegVideoEncoder : IVideoEncoder
{
    private const long HnsPerSecond = 10_000_000;
    private const int PoolSlotCount = 3;
    private const int StderrTailLines = 50;
    private const int FinalizeTimeoutMilliseconds = 30_000;

    private readonly D3D11On12Bridge _bridge;
    private readonly IEngineRenderBackend _backend;
    private readonly nint _adapter;
    private readonly FfmpegVideoOptions _options;

    private Process? _process;
    private Stream? _stdin;
    private long _workerConvertTicks;
    private long _workerReadbackTicks;
    private long _workerWriteTicks;
    private Thread? _worker;
    private Thread? _stderrThread;
    private readonly BlockingCollection<(int Slot, long EnqueuedTick)> _readySlots = new();
    private readonly List<string> _stderrTail = [];
    private readonly object _stderrGate = new();
    private readonly object _wavGate = new();

    private ID3D11Device? _encoderDevice;
    private ID3D11DeviceContext? _encoderContext;
    private ID3D11Device? _renderDevice;
    private D3D11Nv12SurfacePool? _pool;
    private D3D11On12Bridge.EncoderSurface _surface;
    private GpuTextureRef _target;
    private byte[]? _nv12Buffer;
    private int _width;
    private int _height;
    private int _fps;
    private string _finalPath = string.Empty;
    private string _tempVideoPath = string.Empty;
    private string? _tempAudioPath;
    private FileStream? _wavStream;
    private AudioTrackOptions? _audioFormat;
    private long _wavDataBytes;
    private long _audioFirstStamp;
    private long _audioSamplesTotal;
    private nint _jobHandle;
    private Action? _pendingRenderCleanup;

    private long _framesWritten;
    private long _framesDropped;
    private long _encodeTicks;
    private long _encodeCalls;
    private long _turnaroundTicks;
    private long _turnaroundSamples;
    private long _writeFailures;
    private long _audioChunksWritten;
    private string? _firstFailure;
    private string? _finalizeFailure;
    private volatile bool _recording;
    private volatile bool _disposed;

    public FfmpegVideoEncoder(D3D11On12Bridge bridge, IEngineRenderBackend backend, nint adapter, FfmpegVideoOptions options)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _adapter = adapter;
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public bool IsRecording => _recording && _process is { HasExited: false };

    public long FramesWritten => Interlocked.Read(ref _framesWritten);
    public long FramesDropped => Interlocked.Read(ref _framesDropped);
    public long WriteFailures => Interlocked.Read(ref _writeFailures);
    public long AudioSamplesWritten => Interlocked.Read(ref _audioChunksWritten);
    public string? FirstFailure => _firstFailure;
    public string? FinalizeFailure => _finalizeFailure;
    public string? EncoderName => _recording || _process is not null
        ? $"ffmpeg {_options.VideoCodec}"
        : null;
    public string? CodecConfiguration => $"ffmpeg {_options.VideoCodec}, container {_options.Container}, "
        + $"{_options.QualityMode}={(_options.QualityMode == "bitrate" ? $"{_options.BitrateKbps}k" : _options.Crf.ToString())}";

    public void Start(string path, int width, int height, int fps, AudioTrackOptions? audio = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (IsRecording)
            throw new InvalidOperationException("A take is already open.");
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("Recording needs even frame dimensions for NV12.", nameof(width));
        if (fps <= 0)
            throw new ArgumentOutOfRangeException(nameof(fps), fps, "Recording needs a positive frame rate.");

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _width = width;
        _height = height;
        _fps = fps;
        _finalPath = path;
        _tempVideoPath = path + ".video.mkv";
        _tempAudioPath = audio is null ? null : path + ".audio.wav";
        _audioFormat = audio;
        _framesWritten = 0;
        _framesDropped = 0;
        _nextFeedDueHns = 0;
        _writeFailures = 0;
        _audioChunksWritten = 0;
        _firstFailure = null;
        _finalizeFailure = null;
        _wavDataBytes = 0;
        _audioFirstStamp = 0;
        _audioSamplesTotal = 0;
        _nv12Buffer = new byte[width * height * 3 / 2];

        // Encoder-side D3D11 device on the render adapter (NV12 conversion targets live there).
        var created = D3D11CreateDevice(
            _adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
            out ID3D11Device? device, out ID3D11DeviceContext? context);
        if (created.Failure || device is null || context is null)
            throw new InvalidOperationException($"D3D11 encoder device failed: {created}");

        _encoderDevice = device;
        _encoderContext = context;
        EnableMultithreadProtection(context.NativePointer);
        _renderDevice = new ID3D11Device(_bridge.Device11Pointer);
        _pool = D3D11Nv12SurfacePool.Create(device, context, _renderDevice, width, height, fps, PoolSlotCount);
        _surface = _bridge.CreateEncoderSurface(width, height);
        _target = default;

        try
        {
            StartVideoProcess(path, width, height, fps);
        }
        catch
        {
            CleanupEncoderSide();
            throw;
        }

        if (audio is { } audioFormat)
            OpenAudioWav(audioFormat);

        _recording = true;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "OpenVJ ffmpeg feeder" };
        _worker.Start();
    }

    private void StartVideoProcess(string path, int width, int height, int fps)
    {
        string[] args = FfmpegCommandBuilder.BuildVideoArgs(_options, width, height, fps, _tempVideoPath);
        ProcessStartInfo startInfo = new(_options.FfmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);

        _process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"ffmpeg could not be started: {_options.FfmpegPath}");
        // No extra buffering: ffmpeg stamps wall-clock arrivals, so batching several frames into one
        // flush would collapse their timestamps onto each other and drop most of them downstream.
        _stdin = _process.StandardInput.BaseStream;
        AssignToKillOnCloseJob(_process);
        _stderrThread = new Thread(ReadStderr) { IsBackground = true, Name = "OpenVJ ffmpeg stderr" };
        _stderrThread.Start();
        ThreadPool.QueueUserWorkItem(_ => DrainStdout());

        // Early-exit detection: a refused encoder (bad codec/profile args) must fail Start so the
        // shell can fall back to the built-in recorder instead of recording into the void.
        _process.WaitForExit(300);
        if (_process.HasExited)
        {
            string tail = StderrTailText();
            int code = _process.ExitCode;
            throw new InvalidOperationException(
                $"ffmpeg завершился сразу (код {code}): {tail}");
        }
    }

    private void WorkerLoop()
    {
        try
        {
            foreach ((int slot, long enqueuedTick) in _readySlots.GetConsumingEnumerable())
            {
                try
                {
                    long started = Stopwatch.GetTimestamp();
                    bool timedOut = false;
                    Exception? mutexFailure = null;
                    if (_pool is null || !_pool.TryConvertSlotToNv12(slot, 2_000, out _, out timedOut, out mutexFailure))
                    {
                        NoteFailure($"slot {slot} conversion failed (timeout={timedOut}): {mutexFailure?.Message}");
                        Interlocked.Increment(ref _writeFailures);
                        continue;
                    }

                    long converted = Stopwatch.GetTimestamp();
                    _workerConvertTicks += converted - started;
                    if (!_pool.TryReadbackNv12(slot, _nv12Buffer!, out Exception? failure))
                    {
                        NoteFailure($"slot {slot} NV12 readback failed: {failure?.Message}");
                        Interlocked.Increment(ref _writeFailures);
                        continue;
                    }

                    long readBack = Stopwatch.GetTimestamp();
                    _workerReadbackTicks += readBack - converted;
                    _stdin!.Write(_nv12Buffer, 0, _nv12Buffer.Length);
                    long finished = Stopwatch.GetTimestamp();
                    _workerWriteTicks += finished - readBack;
                    _turnaroundTicks += finished - enqueuedTick;
                    _turnaroundSamples++;
                    Interlocked.Increment(ref _framesWritten);
                }
                catch (Exception failure)
                {
                    NoteFailure($"slot {slot} write to ffmpeg failed: {failure.Message}");
                    Interlocked.Increment(ref _writeFailures);
                }
            }
        }
        catch (Exception failure)
        {
            NoteFailure($"ffmpeg feeder stopped: {failure.Message}");
        }
    }

    private void NoteFailure(string message)
    {
        Interlocked.Exchange(ref _firstFailure, message);
        Trace.WriteLine($"[record-ffmpeg] {message}");
    }

    private long _nextFeedDueHns;

    public void Encode(GpuTextureRef composite, long timestampHns)
    {
        long encodeStarted = Stopwatch.GetTimestamp();
        if (!IsRecording || _pool is null)
            return;

        // Thin the (faster) render cadence to the record rate on a fixed due-grid: advancing the due
        // from the last accepted stamp instead would quantize to the render grid (48 fps from 144).
        long interval = HnsPerSecond / Math.Max(1, _fps);
        if (timestampHns < _nextFeedDueHns)
        {
            Interlocked.Increment(ref _framesDropped);
            return;
        }

        _nextFeedDueHns = timestampHns - interval < _nextFeedDueHns
            ? _nextFeedDueHns + interval
            : timestampHns + interval;

        if (!_pool.TryAcquireRenderSlot(out int slot, out var sharedTarget))
        {
            Interlocked.Increment(ref _framesDropped);
            return; // every staging slot is in flight: drop the recording frame, never stall render
        }

        try
        {
            if (!_target.IsValid)
                _target = _backend.CreateDrawableTarget(_surface.Resource12, _width, _height, TexturePixelFormat.Bgra8);

            _backend.Blit(composite, _target, BlendMode.Normal);
            _backend.Submit();
            _bridge.CopyEncoderSurfaceToShared(_surface, sharedTarget);
        }
        catch (Exception failure)
        {
            _pool.AbortRenderSlot(slot);
            NoteFailure($"shared copy failed: {failure.Message}");
            return;
        }

        if (!_pool.TryReleaseRenderSlotToEncoder(slot, out Exception? releaseFailure))
        {
            NoteFailure($"slot release failed: {releaseFailure?.Message}");
            return;
        }

        _readySlots.Add((slot, Stopwatch.GetTimestamp()));
        _encodeTicks += Stopwatch.GetTimestamp() - encodeStarted;
        Interlocked.Increment(ref _encodeCalls);
    }

    public void EncodeAudio(ReadOnlySpan<byte> pcm, long timestampHns)
    {
        if (pcm.IsEmpty || _wavStream is null || _audioFormat is not { } format)
            return;

        if (_audioFirstStamp == 0)
            _audioFirstStamp = Stopwatch.GetTimestamp();
        _audioSamplesTotal += pcm.Length / Math.Max(1, format.Channels * (format.BitsPerSample / 8));

        lock (_wavGate)
        {
            try
            {
                if (format.BitsPerSample == 16)
                {
                    _wavStream.Write(pcm);
                    _wavDataBytes += pcm.Length;
                }
                else if (format.BitsPerSample == 32)
                {
                    // WASAPI loopback delivers float32 for a 32-bit mix format; WAV here is PCM16.
                    ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(pcm);
                    byte[] converted = ArrayPool<byte>.Shared.Rent(samples.Length * 2);
                    try
                    {
                        Span<short> shorts = MemoryMarshal.Cast<byte, short>(converted.AsSpan(0, samples.Length * 2));
                        for (int i = 0; i < samples.Length; i++)
                            shorts[i] = (short)Math.Clamp(samples[i] * short.MaxValue, short.MinValue, short.MaxValue);
                        _wavStream.Write(converted.AsSpan(0, samples.Length * 2));
                        _wavDataBytes += samples.Length * 2;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(converted);
                    }
                }
                else
                {
                    return;
                }

                Interlocked.Increment(ref _audioChunksWritten);
            }
            catch (Exception failure)
            {
                NoteFailure($"audio WAV write failed: {failure.Message}");
            }
        }
    }

    public void Stop()
    {
        if (!_recording && _process is null)
            return;

        _recording = false;
        try
        {
            _readySlots.CompleteAdding();
            if (_worker is not null && !_worker.Join(FinalizeTimeoutMilliseconds))
            {
                NoteFailure("ffmpeg feeder did not drain in time; killing the process.");
                KillProcessTree();
            }
        }
        catch (Exception failure)
        {
            NoteFailure($"ffmpeg feeder stop failed: {failure.Message}");
        }

        long written = FramesWritten;
        if (written > 0)
        {
            double freq = Stopwatch.Frequency;
            Console.WriteLine(
                $"[record-ffmpeg] worker per frame: convert={_workerConvertTicks / freq * 1000.0 / written:F2}ms "
                + $"readback={_workerReadbackTicks / freq * 1000.0 / written:F2}ms "
                + $"write={_workerWriteTicks / freq * 1000.0 / written:F2}ms frames={written} dropped={FramesDropped} "
                + $"encodeAvg={(_encodeCalls > 0 ? _encodeTicks / freq * 1000.0 / _encodeCalls : 0):F2}ms "
                + $"turnaroundAvg={(_turnaroundSamples > 0 ? _turnaroundTicks / freq * 1000.0 / _turnaroundSamples : 0):F2}ms");
        }

        CloseAudioWav();
        try
        {
            _stdin?.Dispose();
            _stdin = null;
            if (_process is not null && !_process.WaitForExit(FinalizeTimeoutMilliseconds))
            {
                NoteFailure("ffmpeg did not exit after stdin close; killing it.");
                KillProcessTree();
                _process.WaitForExit(5_000);
            }
        }
        catch (Exception failure)
        {
            NoteFailure($"ffmpeg shutdown failed: {failure.Message}");
        }

        try
        {
            FinalizeTake();
        }
        catch (Exception failure)
        {
            _finalizeFailure = $"{failure.GetType().Name}: {failure.Message}";
        }

        CleanupEncoderSide();
        _process?.Dispose();
        _process = null;
        _worker = null;
    }

    private void FinalizeTake()
    {
        bool hasAudio = _tempAudioPath is not null && _wavDataBytes > 0;
        string extension = Path.GetExtension(_finalPath).TrimStart('.').ToLowerInvariant();
        if (!hasAudio && extension == "mkv")
        {
            File.Move(_tempVideoPath, _finalPath, overwrite: true);
            return;
        }

        int measuredRate = MeasureAudioRateHz();
        if (!TryMuxTake(
                _options, _tempVideoPath, hasAudio ? _tempAudioPath : null, _finalPath,
                measuredRate, _audioFormat?.SampleRate ?? 0, out string? muxError))
        {
            throw new InvalidOperationException(muxError);
        }

        TryDelete(_tempVideoPath);
        if (_tempAudioPath is not null)
            TryDelete(_tempAudioPath);
    }

    /// <summary>
    /// [Command] Runs the final mux (video copy + audio transcode) synchronously with the finalize
    /// timeout; shared by take finalization and crash recovery. Temps are deleted by the caller.
    /// </summary>
    /// <summary>
    /// [Query] Capture-device rate measured from chunk arrivals (samples / wall seconds) for mux
    /// compensation; 0 when the take is too short to trust the estimate.
    /// </summary>
    private int MeasureAudioRateHz()
        => _audioFormat is { } format
            ? EstimateDeviceRateHz(_audioSamplesTotal, Stopwatch.GetTimestamp() - _audioFirstStamp, format.SampleRate)
            : 0;

    /// <summary>
    /// [Query] Device-rate estimate from accumulated chunk arrivals, clamped to ±200 ppm of nominal and
    /// only trusted once at least 60 s of arrivals back it (short takes keep the nominal rate).
    /// </summary>
    internal static int EstimateDeviceRateHz(long samples, long elapsedTicks, int nominalHz)
    {
        if (samples <= 0 || elapsedTicks <= 0 || nominalHz <= 0)
            return 0;

        double elapsedSeconds = elapsedTicks / (double)Stopwatch.Frequency;
        if (elapsedSeconds < 60.0)
            return 0;

        double actual = samples / elapsedSeconds;
        double corrected = Math.Clamp(actual, nominalHz * 0.9998, nominalHz * 1.0002);
        int rounded = (int)Math.Round(corrected);
        return rounded != nominalHz ? rounded : 0;
    }

    internal static bool TryMuxTake(
        FfmpegVideoOptions options, string tempVideoPath, string? tempAudioWavPath, string finalPath,
        int audioInputRateHz, int nominalRateHz, out string? error)
    {
        error = null;
        string[] muxArgs = FfmpegCommandBuilder.BuildMuxArgs(
            options, tempVideoPath, tempAudioWavPath, finalPath, audioInputRateHz, nominalRateHz);
        ProcessStartInfo startInfo = new(options.FfmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in muxArgs)
            startInfo.ArgumentList.Add(arg);

        using Process mux = Process.Start(startInfo)
            ?? throw new InvalidOperationException("ffmpeg mux could not be started.");
        List<string> tail = [];
        Task capture = Task.Run(() =>
        {
            try
            {
                string? line;
                while ((line = mux.StandardError.ReadLine()) is not null)
                {
                    lock (tail)
                    {
                        tail.Add(line);
                        if (tail.Count > 20)
                            tail.RemoveAt(0);
                    }
                }
            }
            catch
            {
                // Process teardown races.
            }
        });

        if (!mux.WaitForExit(FinalizeTimeoutMilliseconds))
        {
            mux.Kill(entireProcessTree: true);
            error = $"ffmpeg mux timed out after {FinalizeTimeoutMilliseconds} ms.";
            return false;
        }

        capture.Wait(1_000);
        if (mux.ExitCode != 0)
        {
            lock (tail)
                error = $"ffmpeg mux exited with code {mux.ExitCode}: {string.Join(" | ", tail.TakeLast(5))}";
            return false;
        }

        return true;
    }

    private void OpenAudioWav(AudioTrackOptions format)
    {
        _tempAudioPath ??= _finalPath + ".audio.wav";
        _wavStream = new FileStream(_tempAudioPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024);
        Span<byte> header = stackalloc byte[44];
        WriteWavHeader(header, format, dataBytes: 0);
        _wavStream.Write(header);
    }

    private void CloseAudioWav()
    {
        lock (_wavGate)
        {
            if (_wavStream is null || _audioFormat is not { } format)
            {
                _wavStream?.Dispose();
                _wavStream = null;
                return;
            }

            try
            {
                Span<byte> header = stackalloc byte[44];
                WriteWavHeader(header, format, dataBytes: (uint)_wavDataBytes);
                _wavStream.Seek(0, SeekOrigin.Begin);
                _wavStream.Write(header);
            }
            catch (Exception failure)
            {
                NoteFailure($"WAV finalize failed: {failure.Message}");
            }
            finally
            {
                _wavStream.Dispose();
                _wavStream = null;
            }
        }
    }

    private static void WriteWavHeader(Span<byte> header, AudioTrackOptions format, uint dataBytes)
    {
        header.Clear();
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 36 + dataBytes);
        "WAVE"u8.CopyTo(header[8..]);
        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], (ushort)format.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)format.SampleRate);
        uint byteRate = (uint)(format.SampleRate * format.Channels * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], (ushort)(format.Channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], dataBytes);
    }

    private void CleanupEncoderSide()
    {
        _pool?.DisposeEncoderSide();
        _pool = null;
        _encoderContext?.Dispose();
        _encoderContext = null;
        _encoderDevice?.Dispose();
        _encoderDevice = null;
    }

    public Action? TakeRenderCleanup()
    {
        GpuTextureRef target = _target;
        D3D11On12Bridge.EncoderSurface surface = _surface;
        D3D11Nv12SurfacePool? pool = _pool;
        ID3D11Device? renderDevice = _renderDevice;
        _target = default;
        _surface = default;
        _pool = null;
        _renderDevice = null;
        if (!target.IsValid && pool is null && renderDevice is null)
            return null;

        return () =>
        {
            _backend.FlushSynchronous();
            if (target.IsValid)
                _backend.ReleaseTexture(target);
            surface.Dispose();
            pool?.DisposeRenderSide();
            renderDevice?.Dispose();
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_recording)
            Stop();
        TakeRenderCleanup()?.Invoke();
        CleanupEncoderSide();
        CloseJobHandle();
        _readySlots.Dispose();
    }

    private void KillProcessTree()
    {
        try
        {
            if (_process is { HasExited: false })
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[record-ffmpeg] kill failed: {failure.Message}");
        }
    }

    private void ReadStderr()
    {
        try
        {
            string? line;
            while (_process is not null && (line = _process.StandardError.ReadLine()) is not null)
                AppendStderr(line);
        }
        catch
        {
            // Pipe teardown during shutdown.
        }
    }

    private void DrainStdout()
    {
        try
        {
            _process?.StandardOutput.ReadToEnd();
        }
        catch
        {
            // Pipe teardown during shutdown.
        }
    }

    private void AppendStderr(string line)
    {
        lock (_stderrGate)
        {
            _stderrTail.Add(line);
            if (_stderrTail.Count > StderrTailLines)
                _stderrTail.RemoveAt(0);
        }
    }

    private string StderrTailText()
    {
        lock (_stderrGate)
            return string.Join(" | ", _stderrTail.TakeLast(5));
    }

    private void AssignToKillOnCloseJob(Process process)
    {
        try
        {
            _jobHandle = CreateJobObjectW(IntPtr.Zero, null);
            if (_jobHandle == 0)
                return;

            JobObjectExtendedLimitInformation limits = default;
            limits.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(limits, buffer, false);
                if (!SetInformationJobObject(_jobHandle, 9, buffer, (uint)size)
                    || !AssignProcessToJobObject(_jobHandle, process.Handle))
                {
                    CloseJobHandle();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            CloseJobHandle();
        }
    }

    /// <summary>[Query] Marshaled size of <see cref="JobObjectExtendedLimitInformation"/> (144 bytes on x64).</summary>
    internal static int JobObjectExtendedLimitInformationSize
        => Marshal.SizeOf<JobObjectExtendedLimitInformation>();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTime;
        public long PerJobUserTime;
        public uint LimitFlags;
        public uint ReservedPadding;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public uint ReservedPadding2;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private void CloseJobHandle()
    {
        if (_jobHandle != 0)
        {
            CloseHandle(_jobHandle);
            _jobHandle = 0;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static void EnableMultithreadProtection(nint context11)
    {
        Guid multithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
        if (Marshal.QueryInterface(context11, in multithreadId, out nint ptr) != 0 || ptr == 0)
            return;

        var multithread = (Windows.Win32.Graphics.Direct3D10.ID3D10Multithread)Marshal.GetObjectForIUnknown(ptr);
        Marshal.Release(ptr);
        try
        {
            multithread.SetMultithreadProtected(true);
        }
        finally
        {
            Marshal.ReleaseComObject(multithread);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Temp cleanup is best-effort.
        }
    }
}
