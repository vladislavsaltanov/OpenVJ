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
/// process; live PCM audio travels to the same ffmpeg process through a named pipe and both are muxed
/// directly into the final container (no Matroska/WAV intermediates, no post-take transcode). The render
/// thread only hands pool slots to the worker — when every slot is in flight the recording frame is
/// dropped, never the render. Threading: Encode runs on the render thread, conversion/readback/stdin on
/// the worker, and EncodeAudio copies into the audio pipe pump's bounded ring from the render thread.
/// </summary>
public sealed class FfmpegVideoEncoder : IVideoEncoder
{
    private const long HnsPerSecond = 10_000_000;
    // Absorb render bursts (144 Hz vsync tick jitter + encoder startup) before frames start dropping.
    private const int PoolSlotCount = 6;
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
    private AudioTrackOptions? _audioFormat;
    private AudioPipePump? _audioPipePump;
    private nint _jobHandle;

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

    public string? PipelineStats
    {
        get
        {
            double freq = Stopwatch.Frequency;
            // Snapshot volatile counters first; written last so the averages never divide by a newer count.
            long convertTicks = Interlocked.Read(ref _workerConvertTicks);
            long readbackTicks = Interlocked.Read(ref _workerReadbackTicks);
            long writeTicks = Interlocked.Read(ref _workerWriteTicks);
            long encodeTicks = Interlocked.Read(ref _encodeTicks);
            long calls = Interlocked.Read(ref _encodeCalls);
            long turnaroundTicks = Interlocked.Read(ref _turnaroundTicks);
            long turnaroundSamples = Interlocked.Read(ref _turnaroundSamples);
            long written = Interlocked.Read(ref _framesWritten);
            double perFrame = written > 0 ? 1000.0 / freq / written : 0;
            double convert = convertTicks * perFrame;
            double readback = readbackTicks * perFrame;
            double write = writeTicks * perFrame;
            double encodeAvg = calls > 0 ? encodeTicks / freq * 1000.0 / calls : 0;
            double turnaround = turnaroundSamples > 0 ? turnaroundTicks / freq * 1000.0 / turnaroundSamples : 0;
            int slots = _pool?.SlotCount ?? PoolSlotCount;
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"worker: convert {convert:0.00} ms, readback {readback:0.00} ms, write {write:0.00} ms, encode {encodeAvg:0.00} ms, turnaround {turnaround:0.00} ms, slots {slots}");
        }
    }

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
        _audioFormat = audio;
        _framesWritten = 0;
        _framesDropped = 0;
        _nextFeedDueHns = 0;
        _writeFailures = 0;
        _audioChunksWritten = 0;
        _workerConvertTicks = 0;
        _workerReadbackTicks = 0;
        _workerWriteTicks = 0;
        _encodeTicks = 0;
        _encodeCalls = 0;
        _turnaroundTicks = 0;
        _turnaroundSamples = 0;
        _firstFailure = null;
        _finalizeFailure = null;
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
            if (audio is { } audioFormat)
                _audioPipePump = new AudioPipePump(audioFormat);
            StartVideoProcess(path, width, height, fps);
        }
        catch
        {
            CleanupAudioPipe();
            CleanupEncoderSide();
            throw;
        }

        _recording = true;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "OpenVJ ffmpeg feeder" };
        _worker.Start();
    }

    private void StartVideoProcess(string path, int width, int height, int fps)
    {
        string[] args = FfmpegCommandBuilder.BuildVideoArgs(
            _options, width, height, fps, _finalPath, _audioFormat, _audioPipePump?.PipePath);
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
        // Start the pipe pump before the early-exit wait: ffmpeg opens every input (including the audio pipe)
        // during startup and blocks until our waiter connects.
        _audioPipePump?.Start();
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
                    Interlocked.Add(ref _workerConvertTicks, converted - started);
                    if (!_pool.TryReadbackNv12(slot, _nv12Buffer!, out Exception? failure))
                    {
                        NoteFailure($"slot {slot} NV12 readback failed: {failure?.Message}");
                        Interlocked.Increment(ref _writeFailures);
                        continue;
                    }

                    long readBack = Stopwatch.GetTimestamp();
                    Interlocked.Add(ref _workerReadbackTicks, readBack - converted);
                    Stream? stdin = _stdin;
                    byte[]? nv12 = _nv12Buffer;
                    if (stdin is null || nv12 is null)
                        throw new InvalidOperationException("ffmpeg stdin is closed.");
                    stdin.Write(nv12, 0, nv12.Length);
                    long finished = Stopwatch.GetTimestamp();
                    Interlocked.Add(ref _workerWriteTicks, finished - readBack);
                    Interlocked.Add(ref _turnaroundTicks, finished - enqueuedTick);
                    Interlocked.Increment(ref _turnaroundSamples);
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

    // [Query] Fixed-rate feed gate: accepts the first frame at or up to half a slot before the next due
    // grid slot, then advances the grid by one interval (resetting it when more than a full slot late).
    internal static bool ShouldFeedFrame(ref long nextDueHns, long timestampHns, long intervalHns)
    {
        if (timestampHns + intervalHns / 2 < nextDueHns)
            return false;

        nextDueHns = timestampHns - intervalHns < nextDueHns
            ? nextDueHns + intervalHns
            : timestampHns + intervalHns;
        return true;
    }

    public void Encode(GpuTextureRef composite, long timestampHns)
    {
        long encodeStarted = Stopwatch.GetTimestamp();
        if (!IsRecording || _pool is null)
            return;

        // Live: thin the (faster) render cadence to the record rate on a fixed due-grid. A frame up to half a
        // slot early still counts (144 Hz vsync quantises 60 fps ticks into 14/21 ms stretches; exact
        // wall-clock checks dropped every other frame during the early half of each jitter cycle).
        // Offline: every input frame carries a synthetic frame-index timestamp; never thin or reorder it.
        if (!_options.Offline)
        {
            long interval = HnsPerSecond / Math.Max(1, _fps);
            if (!ShouldFeedFrame(ref _nextFeedDueHns, timestampHns, interval))
                return; // normal cadence thinning from a faster render loop, not a lost frame
        }

        int slot;
        ID3D11Texture2D sharedTarget;
        while (!_pool.TryAcquireRenderSlot(out slot, out sharedTarget))
        {
            if (!_options.Offline)
            {
                Interlocked.Increment(ref _framesDropped);
                return; // every staging slot is in flight: drop the recording frame, never stall render
            }

            if (FirstFailure is not null || !IsRecording)
                return; // ffmpeg failed/stopped mid-render: let the pass finish and report the failure
            Thread.Sleep(1); // offline pass: wait for the encoder to finish a slot, never lose a frame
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
        Interlocked.Add(ref _encodeTicks, Stopwatch.GetTimestamp() - encodeStarted);
        Interlocked.Increment(ref _encodeCalls);
    }

    public void EncodeAudio(ReadOnlySpan<byte> pcm, long timestampHns)
    {
        if (pcm.IsEmpty || _audioPipePump is not { } pump || _audioFormat is not { } format)
            return;
        if (format.BitsPerSample is not (16 or 32))
            return;

        try
        {
            pump.Enqueue(pcm);
            Interlocked.Increment(ref _audioChunksWritten);
        }
        catch (Exception failure)
        {
            NoteFailure($"audio pipe write failed: {failure.Message}");
        }
    }

    public void Stop()
    {
        if (!_recording && _process is null)
            return;

        _recording = false;

        // Close the audio pipe before waiting for the video feeder: when a video packet is stamped
        // past the last available audio packet, ffmpeg's interleaver stops reading stdin until the
        // audio input ends, deadlocking the feeder's final write against a pump closed only after it.
        AudioPipePump? audioPump = _audioPipePump;
        _audioPipePump = null;
        try
        {
            audioPump?.Complete();
            audioPump?.Dispose();
        }
        catch (Exception failure)
        {
            NoteFailure($"ffmpeg audio pipe close failed: {failure.Message}");
        }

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

        try
        {
            _stdin?.Dispose();
            _stdin = null;
        }
        catch (Exception failure)
        {
            NoteFailure($"ffmpeg stdin close failed: {failure.Message}");
        }

        try
        {
            if (_process is not null && !_process.WaitForExit(FinalizeTimeoutMilliseconds))
            {
                NoteFailure("ffmpeg did not exit after stdin close; killing it.");
                KillProcessTree();
                _process.WaitForExit(5_000);
            }
            if (_process is not null && _process.HasExited && _process.ExitCode != 0)
                _finalizeFailure = $"ffmpeg exited with code {_process.ExitCode}: {StderrTailText()}";
        }
        catch (Exception failure)
        {
            NoteFailure($"ffmpeg shutdown failed: {failure.Message}");
        }

        CleanupAudioPipe();
        CleanupEncoderSide();
        _process?.Dispose();
        _process = null;
        _worker = null;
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

    private void CleanupAudioPipe()
    {
        AudioPipePump? pump = _audioPipePump;
        _audioPipePump = null;
        pump?.Dispose();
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
        CleanupAudioPipe();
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

}
