using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// Captures render audio exclusively from a Windows process tree (by executable name, e.g. <c>chrome.exe</c>)
/// using <c>VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK</c> (Windows 10 Build 20348+ / Windows 11). Wait/reconnect
/// degrades gracefully to silence while the process is closed or restarting.
/// </summary>
public sealed class WasapiProcessLoopbackSource : IDisposable
{
    private const int ShutdownTimeoutMilliseconds = 2000;
    private const int ReconnectPollMilliseconds = 250;
    private const int ActivationTimeoutMilliseconds = 3000;
    private const int ProcessAliveCheckIntervalTicks = 250;

    private readonly SpectrumAnalyzer _analyzer;
    private readonly string _processName;
    private readonly TimeProvider _time;
    private readonly WasapiPcmPump _pump;
    private readonly object _gate = new();

    private CancellationTokenSource? _lifecycle;
    private Thread? _thread;
    private volatile bool _running;
    private volatile string _status = string.Empty;
    private bool _disposed;

    /// <param name="analyzer">Target spectrum analyzer fed mono float blocks.</param>
    /// <param name="processName">Target executable name (with or without <c>.exe</c>, e.g. <c>chrome.exe</c>).</param>
    /// <param name="time">Clock for idle-silence decay pacing.</param>
    public WasapiProcessLoopbackSource(SpectrumAnalyzer analyzer, string processName, TimeProvider? time = null,
        AudioOutputMixer? outputMixer = null, string? streamKey = null)
    {
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        _processName = NormalizeTargetName(processName);
        _time = time ?? TimeProvider.System;
        _pump = new WasapiPcmPump(_analyzer, _time, outputMixer, streamKey);
    }

    /// <summary>[Query] True while actively capturing packets from the target process tree.</summary>
    public bool IsRunning => _running;

    /// <summary>[Query] Human-readable state (<c>""</c> when running, or wait/OS status).</summary>
    public string Status => _status;

    /// <summary>[Command] Starts the background MTA capture/reconnect loop.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
                throw new InvalidOperationException("The process loopback source is already started.");

            var lifecycle = new CancellationTokenSource();
            _lifecycle = lifecycle;
            CancellationToken cancellation = lifecycle.Token;
            _thread = new Thread(() => RunLoop(cancellation))
            {
                IsBackground = true,
                Name = $"OpenVJ WASAPI process ({_processName})",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    /// <summary>[Command] Stops the pump and joins the MTA thread within 2 seconds.</summary>
    public void Stop()
    {
        Thread? thread;
        CancellationTokenSource? lifecycle;
        lock (_gate)
        {
            thread = _thread;
            lifecycle = _lifecycle;
        }

        lifecycle?.Cancel();
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(ShutdownTimeoutMilliseconds);

        lock (_gate)
        {
            if (thread is null || !thread.IsAlive)
            {
                _lifecycle?.Dispose();
                _lifecycle = null;
                _thread = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }

    private void RunLoop(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            _status = "Нужна Win 10 21H2+";
            WaitSilentlyUntilCancelled(cancellation);
            return;
        }

        while (!cancellation.IsCancellationRequested)
        {
            int pid = FindTargetProcessId(_processName);
            if (pid <= 0)
            {
                _status = $"Ожидание процесса {_processName}...";
                _analyzer.AdvanceIdle(ReconnectPollMilliseconds / 1000.0);
                if (cancellation.WaitHandle.WaitOne(ReconnectPollMilliseconds))
                    return;
                continue;
            }

            CaptureProcessOnce(pid, cancellation);

            if (cancellation.IsCancellationRequested)
                return;

            // Brief pause before retrying when a process restarts or rejects activation mid-startup.
            _analyzer.AdvanceIdle(ReconnectPollMilliseconds / 1000.0);
            if (cancellation.WaitHandle.WaitOne(ReconnectPollMilliseconds))
                return;
        }
    }

    private void WaitSilentlyUntilCancelled(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            _analyzer.AdvanceIdle(ReconnectPollMilliseconds / 1000.0);
            if (cancellation.WaitHandle.WaitOne(ReconnectPollMilliseconds))
                return;
        }
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private unsafe void CaptureProcessOnce(int pid, CancellationToken cancellation)
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        bool started = false;

        try
        {
            client = ActivateProcessAudioClient((uint)pid, cancellation);
            if (client is null)
            {
                _status = $"Недоступен {_processName}";
                return;
            }

            // VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK returns E_NOTIMPL from GetMixFormat(); initialize with
            // explicit 32-bit stereo float + AUTOCONVERTPCM instead.
            WAVEFORMATEX explicitFormat = CoreAudioCom.CreateStereoFloatFormat(_analyzer.SampleRate);
            MixFormat format = CoreAudioCom.Describe(&explicitFormat);
            uint flags = CoreAudioCom.StreamFlagLoopback
                | CoreAudioCom.StreamFlagAutoConvert
                | CoreAudioCom.StreamFlagSrcQuality;

            client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags,
                CoreAudioCom.BufferDuration, 0, &explicitFormat, null);
            capture = CoreAudioCom.GetCaptureClient(client);
            _pump.Prepare(format.SampleRate, enableTap: false);
            client.Start();
            started = true;
            _status = string.Empty;
            _running = true;

            long nextAliveCheckMs = Environment.TickCount64 + ProcessAliveCheckIntervalTicks;
            _pump.Run(capture, format, cancellation, () =>
            {
                long now = Environment.TickCount64;
                if (now < nextAliveCheckMs)
                    return false;

                nextAliveCheckMs = now + ProcessAliveCheckIntervalTicks;
                return HasProcessExited(pid);
            });
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (Exception failure)
        {
            _status = HasProcessExited(pid) ? $"Ожидание процесса {_processName}..." : $"Недоступен {_processName}";
            Trace.WriteLine($"[audio] process loopback ({_processName}, pid={pid}) ended: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            _running = false;
            if (started)
                CoreAudioCom.StopClient(client);

            CoreAudioCom.ReleaseCom(capture);
            CoreAudioCom.ReleaseCom(client);
            _pump.Clear();
        }
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private static unsafe IAudioClient? ActivateProcessAudioClient(uint pid, CancellationToken cancellation)
    {
        var activation = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
        };
        activation.Anonymous.ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            TargetProcessId = pid,
            ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE,
        };

        int blobSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        nint blobPtr = Marshal.AllocHGlobal(blobSize);
        IActivateAudioInterfaceAsyncOperation? operation = null;
        using var completion = new ActivationCompletionHandler();

        try
        {
            Marshal.StructureToPtr(activation, blobPtr, false);
            PROPVARIANT prop = default;
            prop.vt = VARENUM.VT_BLOB;
            prop.blob = new BLOB
            {
                cbSize = (uint)blobSize,
                pBlobData = (byte*)blobPtr,
            };

            Guid iidAudioClient = typeof(IAudioClient).GUID;
            HRESULT hr = PInvoke.ActivateAudioInterfaceAsync(
                PInvoke.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                in iidAudioClient,
                prop,
                completion,
                out operation);
            hr.ThrowOnFailure();

            if (!completion.Wait(ActivationTimeoutMilliseconds, cancellation))
                return null;

            return completion.Client;
        }
        finally
        {
            CoreAudioCom.ReleaseCom(operation);
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    internal static string NormalizeTargetName(string processName)
    {
        string trimmed = Path.GetFileName(processName.Trim());
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + ".exe";
    }

    internal static int FindTargetProcessId(string normalizedExeName)
    {
        string stem = normalizedExeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? normalizedExeName[..^4]
            : normalizedExeName;

        Process[] candidates;
        try
        {
            candidates = Process.GetProcessesByName(stem);
        }
        catch
        {
            return 0;
        }

        int bestPid = 0;
        bool bestHasWindow = false;
        try
        {
            foreach (Process p in candidates)
            {
                try
                {
                    if (p.HasExited)
                        continue;

                    bool hasWindow = p.MainWindowHandle != nint.Zero;
                    // Prefer the main UI process (or lowest PID as root heuristic) because process-tree loopback
                    // includes all descendant audio-utility child processes.
                    if (bestPid == 0
                        || (hasWindow && !bestHasWindow)
                        || (hasWindow == bestHasWindow && p.Id < bestPid))
                    {
                        bestPid = p.Id;
                        bestHasWindow = hasWindow;
                    }
                }
                catch
                {
                    // Protected/exiting child process; check others.
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            return bestPid;
        }

        return bestPid;
    }

    private static bool HasProcessExited(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    // Agile COM callback so Core Audio's worker thread can invoke ActivateCompleted directly in MTA without STA deadlocks.
    [SupportedOSPlatform("windows10.0.20348.0")]
    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject, IDisposable
    {
        private readonly ManualResetEventSlim _done = new(false);
        private IAudioClient? _client;
        private Exception? _error;

        public IAudioClient? Client
        {
            get
            {
                if (_error is not null)
                    throw _error;
                return _client;
            }
        }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out HRESULT hr, out object activated);
                if (hr.Failed)
                {
                    _error = Marshal.GetExceptionForHR(hr.Value) ?? new COMException("Process loopback activation failed.", hr.Value);
                }
                else
                {
                    _client = activated as IAudioClient
                        ?? throw new InvalidOperationException("ActivateAudioInterfaceAsync returned no IAudioClient.");
                }
            }
            catch (Exception failure)
            {
                _error = failure;
            }
            finally
            {
                _done.Set();
            }
        }

        public bool Wait(int timeoutMilliseconds, CancellationToken cancellation)
            => _done.Wait(timeoutMilliseconds, cancellation);

        public void Dispose() => _done.Dispose();
    }
}
