using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Zero-copy H.264 recording (spec §10.2, invariant 2): a hardware Media Foundation encoder MFT reads NV12 textures that
/// never leave the GPU. The composite is drawn into the bridge's encoder surface (BGRA), converted through
/// <see cref="D3D11Nv12SurfacePool"/>, submitted by <see cref="EncoderSubmitWorker"/> to the MFT as an
/// <c>IMFDXGIBuffer</c>, and muxed by <see cref="H264Mp4Muxer"/> into MP4. The CPU readback path in
/// <see cref="MfH264SinkWriter"/> stays the explicit fallback when the machine has no hardware H.264 MFT or interop fails.
/// </summary>
public sealed partial class H264HardwareEncoder : IDisposable
{
    private const int SlotCount = 8;
    private const int AudioQueueCapacity = 512;
    private const uint MfVersion = 0x00020070;
    private const int EUnexpected = unchecked((int)0x8000FFFF);
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int NotAccepting = unchecked((int)0xC00D36B5);
    private const int AcquireTimeoutMs = 2000;
    private const int WorkerStopTimeoutMs = 15_000;
    internal const string WorkerStopTimeoutFailure = "Hardware encoder submit worker did not stop within timeout; skipping native teardown.";

    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitrate;
    private readonly long _frameDurationHns;
    private readonly AudioTrackOptions? _audio;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IMFDXGIDeviceManager _deviceManager;
    private readonly D3D11Nv12SurfacePool _surfacePool;
    private readonly H264Mp4Muxer _muxer;
    private readonly EncoderSubmitWorker _submitWorker;

    private IMFTransform? _transform;
    private string _encoderName = "hardware H.264";
    private volatile bool _streaming;
    private bool _outputSeen;
    private bool _mediaFoundationStarted;
    private volatile bool _stopping;
    private int _encoderReleased;
    private int _renderReleased;

    private long _audioSamplesWritten;
    private long _audioWriteFailures;
    private long _audioDropped;
    private long _framesWritten;
    private long _framesDropped;
    private long _writeFailures;

    private H264HardwareEncoder(
        string path, int width, int height, int fps, int bitrate, AudioTrackOptions? audio,
        ID3D11Device device, ID3D11DeviceContext context,
        IMFDXGIDeviceManager deviceManager, D3D11Nv12SurfacePool surfacePool)
    {
        _width = width;
        _height = height;
        _fps = fps;
        _bitrate = bitrate;
        _frameDurationHns = MfH264SinkWriter.TimestampHns(1, fps);
        _audio = audio;
        _device = device;
        _context = context;
        _deviceManager = deviceManager;
        _surfacePool = surfacePool;
        _muxer = new H264Mp4Muxer(path, width, height, fps, bitrate, audio);
        _submitWorker = new EncoderSubmitWorker(
            SlotCount,
            AudioQueueCapacity,
            () => _muxer.IsReady,
            SubmitCore,
            WriteAudioJob,
            () => Interlocked.Increment(ref _framesDropped),
            () => Interlocked.Increment(ref _audioDropped));
    }

    /// <summary>[Query] True while the background submit worker has not been joined after exit; teardown must wait or skip native disposal.</summary>
    public bool IsWorkerAlive => _submitWorker.IsAlive;

    /// <summary>[Query] Samples the muxer accepted.</summary>
    public long FramesWritten => Volatile.Read(ref _framesWritten);

    /// <summary>[Query] Frames the busy encoder made the producer drop (newest wins).</summary>
    public long FramesDropped => Volatile.Read(ref _framesDropped);

    /// <summary>[Query] Encoded samples the muxer rejected, or null.</summary>
    public long WriteFailures => Volatile.Read(ref _writeFailures);

    /// <summary>[Query] PCM chunks the AAC stream accepted; readable after <see cref="Stop"/>.</summary>
    public long AudioSamplesWritten => Volatile.Read(ref _audioSamplesWritten);

    /// <summary>[Query] PCM chunks lost to a full queue or a rejected write (diagnostics).</summary>
    internal long AudioChunksLost => Volatile.Read(ref _audioWriteFailures) + Volatile.Read(ref _audioDropped);

    /// <summary>[Query] Why the AAC track was dropped and the take records video only, or null.</summary>
    internal string? AudioConfigurationFailure => _muxer.AudioConfigurationFailure;

    /// <summary>[Query] Hardware encoder MFT in use (diagnostics).</summary>
    public string EncoderName => _encoderName;

    /// <summary>[Query] How ICodecAPI rate control was configured, for the record harness.</summary>
    public string CodecConfiguration { get; private set; } = "not set";

    /// <summary>[Query] Why finalization failed, or null when the MP4 index was written.</summary>
    public string? FinalizeFailure { get; private set; }

    /// <summary>[Query] The first per-frame failure, or null.</summary>
    public string? FirstFailure { get; private set; }

    /// <summary>
    /// [Command] Creates the encoder stack on the render thread: a native D3D11 device on the render adapter, the
    /// hardware MFT, the shared-texture ring and the NV12 conversion. Returns null with a reason when this machine
    /// cannot do the zero-copy path, and the caller records through the CPU fallback instead.
    /// </summary>
    public static H264HardwareEncoder? TryCreate(
        nint adapter, nint renderDevice11, string path, int width, int height, int fps, int bitrate,
        AudioTrackOptions? audio, out string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (adapter == 0 || renderDevice11 == 0)
        {
            reason = "no D3D adapter/device";
            return null;
        }
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0))
        {
            reason = "Windows 10 or newer is required";
            return null;
        }

        // The UI thread is STA; Media Foundation hardware MFTs are MTA objects and must be created there.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            H264HardwareEncoder? onMta = null;
            string? mtaReason = null;
            Thread worker = new(() =>
            {
                onMta = TryCreate(adapter, renderDevice11, path, width, height, fps, bitrate, audio, out mtaReason);
            })
            {
                IsBackground = true,
                Name = "OpenVJ hardware encoder MTA",
            };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join();
            reason = mtaReason;
            return onMta;
        }

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IMFDXGIDeviceManager? manager = null;
        D3D11Nv12SurfacePool? surfacePool = null;
        IMFTransform? transform = null;
        bool mediaFoundationStarted = false;

        try
        {
            PInvoke.MFStartup(MfVersion, 0);
            mediaFoundationStarted = true;

            Result created = D3D11.D3D11CreateDevice(
                adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out ID3D11Device createdDevice, out ID3D11DeviceContext createdContext);
            if (created.Failure || createdDevice is null || createdContext is null)
                throw new InvalidOperationException($"D3D11 encoder device failed: {created}");

            device = createdDevice;
            context = createdContext;
            EnableMultithreadProtection(context.NativePointer);
            ID3D11Device renderDevice = new(renderDevice11); // borrowed wrapper over the bridge's 11on12 device

            PInvoke.MFCreateDXGIDeviceManager(out uint resetToken, out IMFDXGIDeviceManager createdManager);
            manager = createdManager;
            object deviceUnknown = Marshal.GetObjectForIUnknown(device.NativePointer);
            try
            {
                manager.ResetDevice(deviceUnknown, resetToken);
            }
            finally
            {
                Marshal.ReleaseComObject(deviceUnknown);
            }

            surfacePool = D3D11Nv12SurfacePool.Create(device, context, renderDevice, width, height, fps, SlotCount);
            H264HardwareEncoder encoder = new(path, width, height, fps, bitrate, audio, device, context, manager, surfacePool);
            try
            {
                transform = encoder.SelectEncoderMft();
                encoder._transform = transform;
                transform = null; // ownership moves to the encoder
                encoder._mediaFoundationStarted = true;
                mediaFoundationStarted = false;
                encoder.StartStreaming();
                reason = null;
                return encoder;
            }
            catch
            {
                bool encoderHadMediaFoundation = encoder._mediaFoundationStarted;
                encoder.Dispose();
                surfacePool = null;
                manager = null;
                context = null;
                device = null;
                if (encoderHadMediaFoundation)
                    mediaFoundationStarted = false;
                throw;
            }
        }
        catch (Exception failure)
        {
            reason = $"{failure.GetType().Name}: {failure.Message}";
            Trace.WriteLine($"[encode] hardware path unavailable: {reason}");
            ReleaseCom(transform);
            surfacePool?.DisposeEncoderSide();
            surfacePool?.DisposeRenderSide();
            ReleaseCom(manager);
            context?.Dispose();
            device?.Dispose();
            if (mediaFoundationStarted)
                PInvoke.MFShutdown();
            return null;
        }
    }

    /// <summary>
    /// [Command] Producer side (11on12 device): claims the next shared BGRA texture for the composite. Returns false
    /// when the encoder still holds every slot — the caller drops that frame instead of stalling the render loop.
    /// </summary>
    public bool TryAcquireTarget(out int slot, out ID3D11Texture2D target)
    {
        if (_stopping || !_streaming)
        {
            slot = -1;
            target = null!;
            return false;
        }

        if (_surfacePool.TryAcquireRenderSlot(out slot, out target))
            return true;

        Interlocked.Increment(ref _framesDropped);
        return false;
    }

    /// <summary>[Command] Returns a claimed slot without submitting it (the producer's copy failed).</summary>
    public void AbortTarget(int slot)
    {
        if (slot < 0 || slot >= SlotCount)
            return;
        Interlocked.Increment(ref _framesDropped);
        _surfacePool.AbortRenderSlot(slot);
    }

    /// <summary>
    /// [Command] Producer side: hands a filled slot to the submit worker and returns immediately.
    /// </summary>
    public void Submit(int slot, long timestampHns)
    {
        if (_stopping || _transform is null || slot < 0 || slot >= SlotCount)
        {
            if (slot >= 0 && slot < SlotCount)
                AbortTarget(slot);
            return;
        }

        if (!_surfacePool.TryReleaseRenderSlotToEncoder(slot, out Exception? failure))
        {
            if (failure is not null)
            {
                Interlocked.Increment(ref _writeFailures);
                FirstFailure ??= FormatFailure(failure);
                Trace.WriteLine($"[encode] hardware slot release failed: {FirstFailure}");
            }
            else
            {
                Interlocked.Increment(ref _framesDropped);
            }
            return;
        }

        _submitWorker.TryEnqueueVideo(slot, timestampHns);
    }

    /// <summary>
    /// [Command] Producer side: copies one interleaved PCM chunk into the muxer queue and returns immediately.
    /// </summary>
    public void SubmitAudio(ReadOnlySpan<byte> pcm, long timestampHns)
    {
        if (pcm.IsEmpty || _audio is not { } audio || _muxer.AudioUnavailable || _stopping)
            return;

        AudioJob job = new(
            pcm.ToArray(),
            timestampHns,
            MfH264SinkWriter.TimestampHns(pcm.Length / audio.BlockAlign, audio.SampleRate));

        _submitWorker.TryEnqueueAudio(job);
    }

    /// <summary>[Command] Ends the stream, flushes the encoder and finalizes the MP4. Idempotent.</summary>
    public void Stop() => TryStop(WorkerStopTimeoutMs);

    /// <summary>
    /// [Command] Signals the worker and waits up to <paramref name="workerTimeoutMs"/> before releasing native COM
    /// and D3D11 resources. Returns false if the worker is still running (native teardown skipped to prevent UAF).
    /// </summary>
    internal bool TryStop(int workerTimeoutMs)
    {
        _stopping = true;
        if (Volatile.Read(ref _encoderReleased) != 0)
            return true;

        // The UI thread is STA; the SinkWriter and MFT were created on the MTA and must be finalized there.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            bool stoppedOnMta = false;
            Exception? captured = null;
            Thread worker = new(() =>
            {
                try { stoppedOnMta = StopCore(workerTimeoutMs); }
                catch (Exception failure) { captured = failure; }
            })
            {
                IsBackground = true,
                Name = "OpenVJ hardware encoder stop",
            };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join();
            if (captured is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
            return stoppedOnMta;
        }

        return StopCore(workerTimeoutMs);
    }

    /// <summary>
    /// [Command] Disposes the 11on12 render-device shared texture/mutex wrappers; runs on the render thread (or
    /// after the render loop has exited) so render-device COM state is never freed cross-thread. Skips disposal if
    /// the submit worker is still alive so shared keyed-mutex state is never torn down under a live worker. Idempotent.
    /// </summary>
    public void ReleaseRenderResources()
    {
        if (IsWorkerAlive)
        {
            Trace.WriteLine("[encode] submit worker still alive; keeping render-side shared slots alive.");
            return;
        }

        if (Interlocked.Exchange(ref _renderReleased, 1) != 0)
            return;

        _surfacePool.DisposeRenderSide();
    }

    public void Dispose()
    {
        if (TryStop(WorkerStopTimeoutMs))
            ReleaseRenderResources();
    }

    internal static byte[] ExtractSpsPps(ReadOnlySpan<byte> annexB) => H264Mp4Muxer.ExtractSpsPps(annexB);

    private bool StopCore(int workerTimeoutMs)
    {
        _stopping = true;
        if (Volatile.Read(ref _encoderReleased) != 0)
            return true;

        // Never dispose MFT, muxer, MF runtime or shared slots while the worker thread can still touch them.
        if (!_submitWorker.TryStop(workerTimeoutMs))
        {
            FinalizeFailure ??= WorkerStopTimeoutFailure;
            Trace.WriteLine($"[encode] submit worker did not stop within {workerTimeoutMs} ms; skipping native teardown.");
            return false;
        }

        if (Interlocked.CompareExchange(ref _encoderReleased, 1, 0) != 0)
            return true;

        try
        {
            if (_transform is not null && _streaming)
            {
                _streaming = false;
                try { _transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0); } catch { }
                try { _transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0); } catch { }
                DrainOutput(allowErrors: true);
            }

            FlushPendingAudio();

            try
            {
                string? muxFailure = _muxer.FinalizeAndClose();
                if (muxFailure is not null)
                    FinalizeFailure ??= muxFailure;
            }
            finally
            {
                ReleaseCom(_transform);
                _transform = null;
                if (_mediaFoundationStarted)
                {
                    PInvoke.MFShutdown();
                    _mediaFoundationStarted = false;
                }
            }
        }
        finally
        {
            _surfacePool.DisposeEncoderSide();
            ReleaseCom(_deviceManager);
            _context?.Dispose();
            _device?.Dispose();
        }

        return true;
    }

    private void WriteAudioJob(AudioJob job)
    {
        if (_muxer.TryWriteAudio(job, out Exception? failure))
        {
            Interlocked.Increment(ref _audioSamplesWritten);
            return;
        }

        if (failure is null)
            return;

        // Degrade, never fail (invariant 8): the take keeps its video and the counter explains the gap.
        Interlocked.Increment(ref _audioWriteFailures);
        Trace.WriteLine($"[encode] hardware audio chunk rejected: {failure.GetType().Name}: {failure.Message}");
    }

    private void SubmitCore(int slot, long timestampHns)
    {
        try
        {
            if (!_surfacePool.TryConvertSlotToNv12(
                slot, AcquireTimeoutMs, out ID3D11Texture2D nv12Texture, out bool timedOut, out Exception? mutexFailure))
            {
                if (mutexFailure is not null)
                {
                    Interlocked.Increment(ref _writeFailures);
                    FirstFailure ??= FormatFailure(mutexFailure);
                    Trace.WriteLine($"[encode] encoder mutex acquire threw: {FirstFailure}");
                }
                else if (timedOut)
                {
                    Interlocked.Increment(ref _framesDropped);
                }
                return;
            }

            // Collect any async MFT output that finished between frames before submitting a new input texture.
            DrainOutput();

            IMFSample sample = CreateTextureSample(nv12Texture, timestampHns);
            try
            {
                ProcessInputWithDrain(sample);
            }
            finally
            {
                ReleaseCom(sample);
            }

            DrainOutput();
        }
        catch (Exception failure)
        {
            Interlocked.Increment(ref _writeFailures);
            FirstFailure ??= FormatFailure(failure);
            Trace.WriteLine($"[encode] hardware frame failed: {FirstFailure}");
        }
    }

    private void ProcessInputWithDrain(IMFSample sample)
    {
        const int maxRetries = 20;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                _transform!.ProcessInput(0, sample, 0);
                return;
            }
            catch (COMException failure) when (failure.HResult == NotAccepting && attempt < maxRetries)
            {
                DrainOutput();
                Thread.Sleep(2);
            }
        }
    }

    private unsafe IMFTransform SelectEncoderMft()
    {
        MFT_REGISTER_TYPE_INFO input = new() { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = PInvoke.MFVideoFormat_NV12 };
        MFT_REGISTER_TYPE_INFO output = new() { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = PInvoke.MFVideoFormat_H264 };
        HRESULT enumerated = PInvoke.MFTEnumEx(
            PInvoke.MFT_CATEGORY_VIDEO_ENCODER,
            MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE,
            input, output,
            out IMFActivate_unmanaged** activates, out uint count);
        if (enumerated.Failed || activates is null)
            throw new InvalidOperationException($"No hardware H.264 encoder MFT: {Describe(enumerated)}");

        nint managerPtr = Marshal.GetComInterfaceForObject(_deviceManager, typeof(IMFDXGIDeviceManager));
        List<string> rejections = [];
        try
        {
            for (uint i = 0; i < count; i++)
            {
                if (activates[i] is null)
                    continue;
                object activateObject = Marshal.GetObjectForIUnknown((nint)activates[i]);
                string friendly = $"#{i}";
                try
                {
                    IMFActivate activate = (IMFActivate)activateObject;
                    Guid friendlyKey = new Guid("314FFBAE-5B41-4C95-9C19-4E7D586FACE3"); // MFT_FRIENDLY_NAME
                    activate.GetStringLength(&friendlyKey, out uint length);
                    if (length > 0 && length < 512)
                    {
                        char[] buffer = new char[length + 1];
                        fixed (char* p = buffer)
                        {
                            uint written = 0;
                            activate.GetString(&friendlyKey, new PWSTR(p), (uint)buffer.Length, &written);
                        }

                        string friendlyName = new string(buffer).TrimEnd('\0');
                        if (!string.IsNullOrWhiteSpace(friendlyName))
                            friendly = $"#{i} '{friendlyName}'";
                    }
                }
                catch
                {
                    // Friendly name is diagnostics only.
                }

                try
                {
                    // Some vendors (NVENC) reject output-type-first configuration; retry input-first
                    // with a freshly activated transform before rejecting the MFT outright.
                    foreach (bool outputFirst in new[] { true, false })
                    {
                        IMFTransform? transform = null;
                        string step = "ActivateObject";
                        try
                        {
                            Guid transformId = typeof(IMFTransform).GUID;
                            transform = (IMFTransform)((IMFActivate)activateObject).ActivateObject(&transformId);
                            step = "GetAttributes";
                            transform.GetAttributes(out IMFAttributes attributes);
                            try
                            {
                                Guid unlockKey = PInvoke.MF_TRANSFORM_ASYNC_UNLOCK;
                                attributes.SetUINT32(&unlockKey, 1);
                            }
                            finally
                            {
                                ReleaseCom(attributes);
                            }

                            step = "SET_D3D_MANAGER";
                            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)managerPtr);
                            ConfigureTypes(transform, outputFirst, s => step = s);
                            ConfigureCodecApi(transform);
                            _encoderName = $"hardware H.264 MFT #{i}";
                            return transform;
                        }
                        catch (Exception failure)
                        {
                            rejections.Add($"{friendly}({(outputFirst ? "out-first" : "in-first")}@{step}): {failure.GetType().Name} 0x{failure.HResult:X8} {failure.Message}");
                            Trace.WriteLine($"[encode] hardware MFT {friendly} rejected at {step}: {failure.Message}");
                            ReleaseCom(transform);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(activateObject);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)activates);
            Marshal.Release(managerPtr);
        }

        throw new InvalidOperationException(
            $"No hardware H.264 MFT accepted the D3D11 device manager and media types (count={count}). " +
            string.Join(" | ", rejections));
    }

    private unsafe void ConfigureTypes(IMFTransform transform, bool outputFirst, Action<string> noteStep)
    {
        void SetOutputType()
        {
            PInvoke.MFCreateMediaType(out IMFMediaType outputType);
            try
            {
                H264Mp4Muxer.ConfigureVideoType(
                    outputType, PInvoke.MFVideoFormat_H264, _width, _height, _fps, _bitrate, includeBitrate: true);
                noteStep("SetOutputType(H264)");
                transform.SetOutputType(0, outputType, 0);
            }
            finally
            {
                ReleaseCom(outputType);
            }
        }

        void SetInputType()
        {
            PInvoke.MFCreateMediaType(out IMFMediaType inputType);
            try
            {
                H264Mp4Muxer.ConfigureVideoType(
                    inputType, PInvoke.MFVideoFormat_NV12, _width, _height, _fps, _bitrate, includeBitrate: false);
                Guid strideKey = PInvoke.MF_MT_DEFAULT_STRIDE;
                inputType.SetUINT32(&strideKey, (uint)_width);
                noteStep("SetInputType(NV12)");
                transform.SetInputType(0, inputType, 0);
            }
            finally
            {
                ReleaseCom(inputType);
            }
        }

        if (outputFirst)
        {
            SetOutputType();
            SetInputType();
        }
        else
        {
            SetInputType();
            SetOutputType();
        }
    }

    private unsafe void ConfigureCodecApi(IMFTransform transform)
    {
        List<string> results = [];
        try
        {
            ICodecAPI codec = (ICodecAPI)transform;
            Guid bitrateKey = typeof(CODECAPI_AVEncCommonMeanBitRate).GUID;
            codec.SetValue(&bitrateKey, (uint)_bitrate);
            Guid rateKey = typeof(CODECAPI_AVEncCommonRateControlMode).GUID;
            codec.SetValue(&rateKey, 2u); // eAVEncCommonRateControlMode_UnconstrainedVBR
            Guid bFramesKey = typeof(CODECAPI_AVEncMPVDefaultBPictureCount).GUID;
            codec.SetValue(&bFramesKey, 0u);
            Guid latencyKey = typeof(CODECAPI_AVLowLatencyMode).GUID;
            codec.SetValue(&latencyKey, true);

            codec.GetValue(&bitrateKey, out object readBitrate);
            codec.GetValue(&rateKey, out object readRate);
            results.Add($"read bitrate={readBitrate}, mode={readRate}");
        }
        catch (Exception failure)
        {
            results.Add($"skipped: {failure.GetType().Name}: {failure.Message}");
            Trace.WriteLine($"[encode] codec API configuration skipped: {failure.GetType().Name}: {failure.Message}");
        }
        CodecConfiguration = string.Join("; ", results);
    }

    private void StartStreaming()
    {
        if (_transform is null)
            throw new InvalidOperationException("The encoder MFT is not selected.");
        _transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        _transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        _streaming = true;
        _submitWorker.Start();
    }

    private void DrainOutput(bool allowErrors = false)
    {
        if (_transform is null)
            return;

        int idle = 0;
        while (true)
        {
            MFT_OUTPUT_DATA_BUFFER[] output = [new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = null }];
            try
            {
                _transform.ProcessOutput(0, (uint)output.Length, output, out _);
            }
            catch (COMException failure) when (failure.HResult is NeedMoreInput or EUnexpected)
            {
                if (!allowErrors || ++idle > 300)
                    return;
                Thread.Sleep(1);
                continue;
            }
            catch (COMException failure)
            {
                if (!allowErrors && !_outputSeen)
                    return;
                Interlocked.Increment(ref _writeFailures);
                FirstFailure ??= $"{failure.GetType().Name}: {failure.Message}";
                Trace.WriteLine($"[encode] hardware ProcessOutput failed: {failure.Message}");
                return;
            }

            IMFSample? sample = output[0].pSample;
            if (sample is null)
                return;
            idle = 0;
            try
            {
                _outputSeen = true;
                WriteSample(sample);
            }
            finally
            {
                ReleaseCom(sample);
            }
        }
    }

    private void WriteSample(IMFSample sample)
    {
        try
        {
            _muxer.WriteVideoSample(sample, FlushPendingAudio, DropPendingAudio);
            Interlocked.Increment(ref _framesWritten);
        }
        catch (Exception failure)
        {
            Interlocked.Increment(ref _writeFailures);
            FirstFailure ??= $"{failure.GetType().Name}: {failure.Message}";
            Trace.WriteLine($"[encode] hardware muxer rejected a sample: {failure.Message}");
        }
    }

    private void FlushPendingAudio()
    {
        if (!_muxer.IsReady || _muxer.AudioUnavailable)
            return;

        _submitWorker.FlushRemainingAudio(WriteAudioJob);
    }

    private void DropPendingAudio()
    {
        int dropped = _submitWorker.DropPendingAudio();
        if (dropped > 0)
            Interlocked.Add(ref _audioDropped, dropped);
    }

    private IMFSample CreateTextureSample(ID3D11Texture2D texture, long timestampHns)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0))
            throw new PlatformNotSupportedException("OpenVJ requires Windows 10 or newer.");
        object surface = Marshal.GetObjectForIUnknown(texture.NativePointer);
        IMFMediaBuffer? buffer = null;
        try
        {
            HRESULT created = PInvoke.MFCreateDXGISurfaceBuffer(
                typeof(ID3D11Texture2D).GUID, surface, 0, false, out buffer);
            if (created.Failed)
                throw new COMException($"MFCreateDXGISurfaceBuffer failed: {Describe(created)}");
        }
        finally
        {
            Marshal.ReleaseComObject(surface);
        }

        PInvoke.MFCreateSample(out IMFSample sample);
        sample.AddBuffer(buffer);
        sample.SetSampleTime(timestampHns);
        sample.SetSampleDuration(_frameDurationHns);
        ReleaseCom(buffer);
        return sample;
    }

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
            ReleaseCom(multithread);
        }
    }

    private static string FormatFailure(Exception failure)
    {
        string? stack = failure.StackTrace;
        string site = string.IsNullOrEmpty(stack)
            ? "no-stack"
            : stack.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        return $"{failure.GetType().Name} (0x{failure.HResult:X8}): {failure.Message} @ {site}";
    }

    private static string Describe(HRESULT hr) => hr.Succeeded ? "S_OK" : $"0x{hr.Value:X8}";

    private static void ReleaseCom(object? com)
    {
        if (com is not null)
            Marshal.ReleaseComObject(com);
    }
}
