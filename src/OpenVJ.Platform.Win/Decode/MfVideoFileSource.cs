using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenVJ.Core.Capture;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Plugin.Contract;
using Vortice.Direct3D11;
using Windows.Win32;
using Windows.Win32.Graphics.Direct3D10;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace OpenVJ.Platform.Win.Decode;

/// <summary>
/// Media Foundation video-file decoder into a 11On12 pool (spec §9.1 <c>FileSource</c>): decodes NV12 samples
/// (scaling to bridge geometry via Advanced Video Processing), paces against wall-clock PTS anchored cleanly on the
/// first sample of each pass, and supports live Pause, Seek, Duration readout, and seamless EOS looping.
/// </summary>
public sealed class MfVideoFileSource : IVideoSource, IMediaPlayback, IVideoLoopControl
{
    private const uint MfVersion = 0x00020070;
    private const uint FirstVideoStream = 0xFFFFFFFC;
    private const uint MediaSourceStream = 0xFFFFFFFF;
    private const uint StreamFlagEndOfStream = 0x2;
    private const uint ShutdownTimeoutMilliseconds = 2000;
    private const double FallbackFps = 30;
    private const double WaitChunkSeconds = 0.02;
    private const double StallResyncThresholdSeconds = 0.25;

    private const int OfflineConsumeTimeoutMilliseconds = 15_000;
    private const int OfflinePublishAttempts = 15_000;

    private static readonly Guid MultithreadId = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");

    private readonly D3D11On12Bridge _bridge;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly bool _useHardwareDecode;
    private readonly bool _ownsBridge;

    private CancellationTokenSource? _lifecycle;
    private Thread? _decodeThread;
    private SourceInfo _info = new("FILE", 0, 0, 0);
    private long _startedAt;
    private long _framesCopied;
    private long _samplesSeen;
    private long _samplesWithoutTexture;
    private int _stride;
    private double _durationSeconds;
    private double _positionSeconds;
    private double _passAnchorWallSeconds;
    private long _passFirstPtsTicks;
    private bool _hasPassAnchor;
    private long _pendingSeekTicks = -1;
    private volatile bool _filePaused;
    private volatile bool _loop = true;
    private float _playbackSpeed = 1f;
    private double _anchoredSpeed = 1d;
    private bool _disposed;
    private volatile bool _offline;
    private readonly ManualResetEventSlim _consumed = new(false);

    public MfVideoFileSource(D3D11On12Bridge bridge, string path, TimeProvider? timeProvider = null,
        bool offline = false, bool startPaused = false, bool useHardwareDecode = true, bool ownsBridge = false)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _time = timeProvider ?? TimeProvider.System;
        _offline = offline;
        _filePaused = startPaused && !offline;
        _useHardwareDecode = useHardwareDecode;
        _ownsBridge = ownsBridge;
    }

    public SourceInfo Info => _info;

    /// <summary>
    /// [Query] Probes native frame size (rounded to even pixels and capped at 1920px) so the decode bridge matches
    /// portrait/non-16:9 clips without Media Foundation AVP zero-padding NV12 edges green.
    /// </summary>
    public static unsafe bool TryProbeFrameSize(string path, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        bool started = false;
        IMFSourceReader? reader = null;
        IMFMediaType? native = null;
        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            started = true;
            PInvoke.MFCreateSourceReaderFromURL(path, null, out reader);
            reader.GetNativeMediaType(FirstVideoStream, 0, out native);
            if (native is null)
                return false;

            Guid key = PInvoke.MF_MT_FRAME_SIZE;
            native.GetUINT64(&key, out ulong packed);
            int rawW = (int)(packed >> 32);
            int rawH = (int)(packed & 0xFFFF_FFFF);
            if (rawW <= 0 || rawH <= 0)
                return false;

            const int MaxSide = 1920;
            if (rawW > MaxSide || rawH > MaxSide)
            {
                double scale = MaxSide / (double)Math.Max(rawW, rawH);
                rawW = (int)Math.Round(rawW * scale);
                rawH = (int)Math.Round(rawH * scale);
            }

            width = Math.Max(16, (rawW / 2) * 2);
            height = Math.Max(16, (rawH / 2) * 2);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            ReleaseCom(native);
            ReleaseCom(reader);
            if (started)
                PInvoke.MFShutdown();
        }
    }

    public long SamplesSeen => Volatile.Read(ref _samplesSeen);

    public double DurationSeconds => Volatile.Read(ref _durationSeconds);

    public double PositionSeconds => Volatile.Read(ref _positionSeconds);

    public bool IsPaused => _filePaused;

    public string Describe()
        => $"seen={SamplesSeen} noTexture={Volatile.Read(ref _samplesWithoutTexture)}"
            + $" copied={Volatile.Read(ref _framesCopied)} failure={LastFailure ?? "none"}";

    public void SetLoop(bool loop) => _loop = loop;

    public void SetPlaybackSpeed(float speed)
    {
        float clamped = Math.Clamp(float.IsFinite(speed) ? speed : 0f, 0f, 8f);
        Volatile.Write(ref _playbackSpeed, clamped);
    }

    public string? LastFailure { get; private set; }

    private volatile bool _offlineCompleted;

    public bool OfflineCompleted
    {
        get => _offlineCompleted;
        private set => _offlineCompleted = value;
    }

    public void SetOffline(bool offline)
    {
        _offline = offline;
        if (offline)
            _filePaused = false;
        OfflineCompleted = false;
    }

    /// <summary>[Command] Pauses or resumes live playback without stopping the render loop.</summary>
    public void SetPaused(bool paused) => _filePaused = paused;

    /// <summary>[Command] Requests a non-blocking seek to <paramref name="seconds"/> on the decode thread.</summary>
    public void SeekSeconds(double seconds)
    {
        if (!double.IsFinite(seconds))
            return;

        double max = DurationSeconds;
        double clamped = max > 0 ? Math.Clamp(seconds, 0d, max) : Math.Max(0d, seconds);
        long ticks = (long)(clamped * TimeSpan.TicksPerSecond);
        Volatile.Write(ref _positionSeconds, clamped);
        Interlocked.Exchange(ref _pendingSeekTicks, ticks);
    }

    public void NotifyFrameConsumed()
    {
        if (_offline)
            _consumed.Set();
    }

    public long DroppedFrames => _bridge.DroppedFrames;

    public Task StartAsync(SourceSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_decodeThread is not null)
            throw new InvalidOperationException("The video file source is already started.");

        _lifecycle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _startedAt = _time.GetTimestamp();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _decodeThread = new Thread(() => DecodeLoop(ready))
        {
            IsBackground = true,
            Name = "OpenVJ MF file decode",
        };
        _decodeThread.SetApartmentState(ApartmentState.MTA);
        _decodeThread.Start();

        return ready.Task;
    }

    public bool TryAcquireLatestFrame(out VideoFrame frame)
    {
        frame = default;

        if (!_bridge.TryAcquireEntry(out int entry))
            return false;

        frame = _bridge.CreateFrame(
            entry,
            Volatile.Read(ref _framesCopied),
            NowSeconds(),
            ColorMatrix.Bt709,
            ColorRange.Limited);
        return true;
    }

    public void ReleaseFrame(in VideoFrame frame) => _bridge.ReleaseFrame(frame);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lifecycle?.Cancel();
        _consumed.Set();

        Thread? decodeThread = _decodeThread;
        if (decodeThread is not null && decodeThread != Thread.CurrentThread)
            await Task.Run(() => decodeThread.Join((int)ShutdownTimeoutMilliseconds)).ConfigureAwait(false);

        if (decodeThread is null || !decodeThread.IsAlive)
        {
            _lifecycle?.Dispose();
            _lifecycle = null;
            _consumed.Dispose();
            if (_ownsBridge)
                _bridge.Dispose();
        }
        _decodeThread = null;
    }

    private void DecodeLoop(TaskCompletionSource ready)
    {
        CancellationToken cancellation = _lifecycle!.Token;
        bool mediaFoundationStarted = false;
        IMFSourceReader? reader = null;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mediaFoundationStarted = true;
            EnableMultithreadProtection(_bridge.Context11Pointer);

            reader = OpenReader(_path, _bridge, _useHardwareDecode, out double fps, out double duration);
            _stride = ReadStride(reader) ?? _bridge.Width;
            Volatile.Write(ref _durationSeconds, duration);
            _info = new SourceInfo("FILE", _bridge.Width, _bridge.Height, fps);
            if (cancellation.IsCancellationRequested)
            {
                ready.TrySetCanceled(cancellation);
                return;
            }
            ready.TrySetResult();

            while (!cancellation.IsCancellationRequested)
            {
                bool finished = DecodeFrames(ref reader, cancellation);
                if (finished || cancellation.IsCancellationRequested)
                    break;

                ReleaseCom(reader);
                reader = OpenReader(_path, _bridge, _useHardwareDecode, out _, out _);
                _stride = ReadStride(reader) ?? _bridge.Width;
            }
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[decode] stopped: {failure.GetType().Name}: {failure.Message}");
            LastFailure = $"{failure.GetType().Name}: {failure.Message} @ {FirstStackFrame(failure)}";
            if (cancellation.IsCancellationRequested)
                ready.TrySetCanceled(cancellation);
            else
                ready.TrySetException(failure);
        }
        finally
        {
            ReleaseCom(reader);
            if (mediaFoundationStarted)
                PInvoke.MFShutdown();
        }
    }

    private bool DecodeFrames(ref IMFSourceReader reader, CancellationToken cancellation)
    {
        _hasPassAnchor = false;
        long skipUntilTicks = -1;
        bool wasPaused = false;
        // Interactive import opens paused on frame 0 so the viewport shows the first frame instead of auto-playing.
        bool stepOnceWhilePaused = !_offline && _filePaused && Volatile.Read(ref _framesCopied) == 0;

        while (!cancellation.IsCancellationRequested)
        {
            if (!_offline)
            {
                long seekTicks = Interlocked.Exchange(ref _pendingSeekTicks, -1);
                if (seekTicks >= 0)
                {
                    skipUntilTicks = SeekReader(ref reader, seekTicks);
                    _hasPassAnchor = false;
                    // Decode and publish one preview frame when scrubbing while paused.
                    stepOnceWhilePaused = _filePaused;
                }
                else if ((_filePaused || Volatile.Read(ref _playbackSpeed) <= 0.001f) && !stepOnceWhilePaused)
                {
                    wasPaused = true;
                    Thread.Sleep(15);
                    continue;
                }

                if (wasPaused && !_filePaused && Volatile.Read(ref _playbackSpeed) > 0.001f)
                {
                    wasPaused = false;
                    _hasPassAnchor = false;
                }
            }

            IMFSample? sample = TryReadSample(reader, out uint streamFlags, out long timestamp);
            bool endOfStream = (streamFlags & StreamFlagEndOfStream) != 0;

            if (sample is not null)
            {
                if (skipUntilTicks > 0 && timestamp < skipUntilTicks && !endOfStream)
                {
                    ReleaseCom(sample);
                    continue;
                }

                skipUntilTicks = -1;
                long before = Volatile.Read(ref _framesCopied);
                PublishSample(sample, timestamp, cancellation);
                if (Volatile.Read(ref _framesCopied) > before)
                    stepOnceWhilePaused = false;
            }

            if (!endOfStream)
                continue;

            if (_offline)
            {
                OfflineCompleted = true;
                return true;
            }

            // Hold cleanly on the last decoded frame when looping is disabled; resume if loop or seek arrives.
            while (!_loop && !cancellation.IsCancellationRequested)
            {
                if (Volatile.Read(ref _pendingSeekTicks) >= 0)
                    break;
                Thread.Sleep(25);
            }

            if (cancellation.IsCancellationRequested)
                return true;

            if (Volatile.Read(ref _pendingSeekTicks) >= 0)
            {
                long seekTicks = Interlocked.Exchange(ref _pendingSeekTicks, -1);
                skipUntilTicks = SeekReader(ref reader, seekTicks);
                _hasPassAnchor = false;
                stepOnceWhilePaused = _filePaused;
                continue;
            }

            return false;
        }

        return true;
    }

    private long SeekReader(ref IMFSourceReader reader, long targetTicks)
    {
        try
        {
            PROPVARIANT pos = default;
            pos.vt = VARENUM.VT_I8;
            pos.hVal = targetTicks;
            reader.SetCurrentPosition(Guid.Empty, in pos);
            return -1;
        }
        catch (COMException)
        {
            // Advanced video processing rejects SetCurrentPosition on some streams: reopen clean and advance.
            ReleaseCom(reader);
            reader = OpenReader(_path, _bridge, _useHardwareDecode, out _, out _);
            _stride = ReadStride(reader) ?? _bridge.Width;
            return targetTicks;
        }
    }

    private void PublishSample(IMFSample sample, long timestamp, CancellationToken cancellation)
    {
        _samplesSeen++;
        try
        {
            if (_offline)
            {
                _consumed.Reset();
                PublishOffline(sample, cancellation);
                _consumed.Wait(OfflineConsumeTimeoutMilliseconds, cancellation);
                return;
            }

            float speedNow = Volatile.Read(ref _playbackSpeed);
            bool isFirstInPass = !_hasPassAnchor;
            if (isFirstInPass)
            {
                _passFirstPtsTicks = timestamp;
                _passAnchorWallSeconds = NowSeconds();
                _anchoredSpeed = Math.Max(0.01f, speedNow);
                _hasPassAnchor = true;
            }
            else if (speedNow > 0.001f && Math.Abs(speedNow - _anchoredSpeed) > 0.001)
            {
                double relOnChange = Math.Max(0d, (timestamp - _passFirstPtsTicks) / (double)TimeSpan.TicksPerSecond);
                _passAnchorWallSeconds = NowSeconds() - relOnChange / speedNow;
                _anchoredSpeed = speedNow;
            }

            double relSeconds = Math.Max(0d, (timestamp - _passFirstPtsTicks) / (double)TimeSpan.TicksPerSecond);
            if (!WaitUntilDue(relSeconds, cancellation, out double due))
                return;

            double lateness = NowSeconds() - due;
            if (!isFirstInPass && lateness > StallResyncThresholdSeconds)
            {
                // Re-anchor instead of permanently dropping frames after a decoder or UI stall.
                _passAnchorWallSeconds = NowSeconds() - relSeconds / Math.Max(0.01, _anchoredSpeed);
            }
            else if (!isFirstInPass && lateness > FrameInterval)
            {
                return;
            }

            Volatile.Write(ref _positionSeconds, Math.Max(0d, timestamp / (double)TimeSpan.TicksPerSecond));

            if (!MfSampleTransfer.TryResolveTexture(sample, out ID3D11Texture2D? texture))
            {
                _samplesWithoutTexture++;
                if (MfSampleTransfer.TryPublishSystemMemory(_bridge, sample, _stride))
                    _framesCopied++;
                return;
            }

            using (texture)
                MfSampleTransfer.PublishTexture(_bridge, texture);

            _framesCopied++;
        }
        finally
        {
            ReleaseCom(sample);
        }
    }

    private void PublishOffline(IMFSample sample, CancellationToken cancellation)
    {
        for (int attempt = 0; attempt < OfflinePublishAttempts; attempt++)
        {
            if (cancellation.IsCancellationRequested)
                return;

            if (MfSampleTransfer.TryResolveTexture(sample, out ID3D11Texture2D? texture))
            {
                bool published;
                using (texture)
                    published = MfSampleTransfer.PublishTexture(_bridge, texture);

                if (published)
                {
                    _framesCopied++;
                    return;
                }
            }
            else if (MfSampleTransfer.TryPublishSystemMemory(_bridge, sample, _stride))
            {
                _framesCopied++;
                return;
            }

            Thread.Sleep(1);
        }
    }

    private static string FirstStackFrame(Exception failure)
    {
        string? stack = failure.StackTrace;
        if (string.IsNullOrEmpty(stack))
            return "no-stack";

        int end = stack.IndexOf(" at ", startIndex: 3, StringComparison.Ordinal);
        return end > 0 ? stack[..end] : stack;
    }

    private bool WaitUntilDue(double relSeconds, CancellationToken cancellation, out double dueSeconds)
    {
        dueSeconds = _passAnchorWallSeconds + relSeconds / Math.Max(0.01, _anchoredSpeed);
        while (!cancellation.IsCancellationRequested)
        {
            if (Volatile.Read(ref _pendingSeekTicks) >= 0)
                return true;

            float liveSpeed = Volatile.Read(ref _playbackSpeed);
            if (liveSpeed <= 0.001f)
            {
                Thread.Sleep(20);
                // Re-anchor on unpause so paused time is never treated as late frames.
                float resumedSpeed = Volatile.Read(ref _playbackSpeed);
                if (resumedSpeed > 0.001f)
                {
                    _passAnchorWallSeconds = NowSeconds() - relSeconds / resumedSpeed;
                    _anchoredSpeed = resumedSpeed;
                    dueSeconds = NowSeconds();
                    return true;
                }
                continue;
            }

            if (Math.Abs(liveSpeed - _anchoredSpeed) > 0.001)
            {
                _passAnchorWallSeconds = NowSeconds() - relSeconds / liveSpeed;
                _anchoredSpeed = liveSpeed;
                dueSeconds = _passAnchorWallSeconds + relSeconds / _anchoredSpeed;
            }

            double remaining = dueSeconds - NowSeconds();
            if (remaining <= 0)
                return true;

            Thread.Sleep(remaining > WaitChunkSeconds ? 20 : Math.Max(1, (int)(remaining * 1000)));
        }

        return false;
    }

    private double FrameInterval => _info.Fps > 0 ? 1 / _info.Fps : 1 / FallbackFps;

    private double NowSeconds() => _time.GetElapsedTime(_startedAt).TotalSeconds;

    private static IMFSourceReader OpenReader(string path, D3D11On12Bridge bridge, bool useHardwareDecode,
        out double fps, out double durationSeconds)
    {
        fps = FallbackFps;
        durationSeconds = 0d;
        IMFSourceReader? reader = null;

        try
        {
            reader = CreateReader(path, bridge, useHardwareDecode);
            fps = ReadFileFps(reader);
            durationSeconds = ReadDurationSeconds(reader);
            ApplyNv12(reader, bridge.Width, bridge.Height);
            return reader;
        }
        catch (COMException failure)
        {
            ReleaseCom(reader);
            throw new InvalidOperationException(
                $"Media Foundation cannot decode the video file '{path}' (0x{failure.HResult:X8}): {failure.Message}",
                failure);
        }
    }

    private static unsafe double ReadDurationSeconds(IMFSourceReader reader)
    {
        PROPVARIANT prop = default;
        try
        {
            Guid key = PInvoke.MF_PD_DURATION;
            reader.GetPresentationAttribute(MediaSourceStream, in key, out prop);
            long hns = prop.vt == VARENUM.VT_UI8 ? (long)prop.uhVal : prop.vt == VARENUM.VT_I8 ? prop.hVal : 0L;
            return hns > 0 ? hns / (double)TimeSpan.TicksPerSecond : 0d;
        }
        catch (COMException)
        {
            return 0d;
        }
        finally
        {
            PInvoke.PropVariantClear(ref prop);
        }
    }

    private static IMFSourceReader CreateReader(string path, D3D11On12Bridge bridge, bool useHardwareDecode)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0))
            throw new PlatformNotSupportedException("OpenVJ requires Windows 10 or newer.");
        PInvoke.MFCreateAttributes(out IMFAttributes attributes, 2);
        IMFDXGIDeviceManager? manager = null;
        try
        {
            if (useHardwareDecode)
            {
                PInvoke.MFCreateDXGIDeviceManager(out uint resetToken, out manager);
                object deviceUnknown = Marshal.GetObjectForIUnknown(bridge.Device11Pointer);
                try
                {
                    manager.ResetDevice(deviceUnknown, resetToken);
                }
                finally
                {
                    Marshal.ReleaseComObject(deviceUnknown);
                }
                SetUnknown(attributes, PInvoke.MF_SOURCE_READER_D3D_MANAGER, manager);
                SetUint32(attributes, PInvoke.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
            }
            else
            {
                // Software fallback: keep D3D_MANAGER and hardware transforms off so hung/quirky MFTs cannot block.
                SetUint32(attributes, PInvoke.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 0);
            }

            PInvoke.MFCreateSourceReaderFromURL(path, attributes, out IMFSourceReader reader);
            return reader;
        }
        finally
        {
            ReleaseCom(manager);
            ReleaseCom(attributes);
        }
    }

    private static unsafe int? ReadStride(IMFSourceReader reader)
    {
        IMFMediaType? type = null;
        try
        {
            reader.GetCurrentMediaType(FirstVideoStream, out type);
            if (type is null)
                return null;

            Guid strideKey = PInvoke.MF_MT_DEFAULT_STRIDE;
            type.GetUINT32(&strideKey, out uint stride);
            if (stride == 0 || stride > int.MaxValue)
                return null;

            return (int)stride;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            ReleaseCom(type);
        }
    }

    private static unsafe double ReadFileFps(IMFSourceReader reader)
    {
        IMFMediaType? native = null;
        try
        {
            reader.GetNativeMediaType(FirstVideoStream, 0, out native);
        }
        catch (COMException)
        {
            return FallbackFps;
        }

        try
        {
            if (native is null)
                return FallbackFps;

            Guid frameRateKey = PInvoke.MF_MT_FRAME_RATE;
            native.GetUINT64(&frameRateKey, out ulong packed);

            int numerator = (int)(packed >> 32);
            int denominator = (int)(packed & 0xFFFF_FFFF);
            return numerator > 0 && denominator > 0 ? Math.Round((double)numerator / denominator) : FallbackFps;
        }
        catch (COMException)
        {
            return FallbackFps;
        }
        finally
        {
            ReleaseCom(native);
        }
    }

    private static unsafe void ApplyNv12(IMFSourceReader reader, int width, int height)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType mediaType);
        try
        {
            Guid major = PInvoke.MF_MT_MAJOR_TYPE;
            Guid video = PInvoke.MFMediaType_Video;
            mediaType.SetGUID(&major, &video);

            Guid subtype = PInvoke.MF_MT_SUBTYPE;
            Guid nv12 = PInvoke.MFVideoFormat_NV12;
            mediaType.SetGUID(&subtype, &nv12);

            // Omit MF_MT_FRAME_RATE so fractional/VFR streams (23.976, 29.97, VFR) are never rejected or stalled.
            Guid frameSize = PInvoke.MF_MT_FRAME_SIZE;
            mediaType.SetUINT64(&frameSize, PackPair(width, height));

            reader.SetCurrentMediaType(FirstVideoStream, null, mediaType);
        }
        finally
        {
            ReleaseCom(mediaType);
        }
    }

    private static unsafe IMFSample? TryReadSample(IMFSourceReader reader, out uint streamFlags, out long timestamp)
    {
        uint actualStream;
        uint flags;
        long sampleTimestamp;
        IMFSample_unmanaged storage = default;
        reader.ReadSample(FirstVideoStream, 0, &actualStream, &flags, &sampleTimestamp, (IMFSample_unmanaged**)&storage);

        streamFlags = flags;
        timestamp = sampleTimestamp;

        nint samplePointer = Unsafe.As<IMFSample_unmanaged, nint>(ref storage);
        if (samplePointer == 0)
            return null;

        IMFSample sample = (IMFSample)Marshal.GetObjectForIUnknown(samplePointer);
        Marshal.Release(samplePointer);
        return sample;
    }

    private static void EnableMultithreadProtection(nint context11)
    {
        Guid multithreadId = MultithreadId;
        if (Marshal.QueryInterface(context11, in multithreadId, out nint multithreadPointer) != 0 || multithreadPointer == 0)
            throw new InvalidOperationException("ID3D10Multithread query failed: multithread protection cannot be enabled.");

        ID3D10Multithread multithread = (ID3D10Multithread)Marshal.GetObjectForIUnknown(multithreadPointer);
        Marshal.Release(multithreadPointer);
        try
        {
            multithread.SetMultithreadProtected(true);
        }
        finally
        {
            Marshal.ReleaseComObject(multithread);
        }
    }

    private static unsafe void SetUint32(IMFAttributes attributes, Guid key, uint value)
        => attributes.SetUINT32(&key, value);

    private static unsafe void SetUnknown(IMFAttributes attributes, Guid key, object value)
        => attributes.SetUnknown(&key, value);

    private static ulong PackPair(int numerator, int denominator)
        => ((ulong)(uint)numerator << 32) | (uint)denominator;

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
