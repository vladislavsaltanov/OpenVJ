using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Platform.Contract;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Zero-copy H.264 recording (spec §10.2, invariant 2): a hardware Media Foundation encoder MFT reads NV12 textures that
/// never leave the GPU. The composite is drawn into the bridge's encoder surface (BGRA), copied into a keyed-mutex
/// shared texture, converted to NV12 by a D3D11 video processor on the encoder's own device, and handed to the MFT as
/// an <c>IMFDXGIBuffer</c>. The MFT's Annex B samples go straight into an MPEG-4 media sink through a SinkWriter, so
/// only the compressed bitstream reaches the CPU. The CPU readback path in <see cref="MfH264SinkWriter"/> stays the
/// explicit fallback when the machine has no hardware H.264 MFT or the shared-texture interop fails.
/// Threading: Create, TryAcquireTarget, Submit and Stop hop to MTA when called from the STA UI thread; the frame path
/// itself runs on the render loop's MTA thread. Failure at creation is reported through the out reason; failure during
/// a take is traced and counted, never thrown into the loop.
/// </summary>
public sealed partial class H264HardwareEncoder : IDisposable
{
    // Eight shared/NV12 pairs: the MFT buffers input frames before it emits a bitstream, so a slot must not be reused
    // until the encoder released it. A producer that cannot acquire a free slot drops the frame (newest wins).
    private const int SlotCount = 8;

    // ~10 s of 20 ms PCM chunks: enough to bridge the encoder warm-up before the first output creates the muxer.
    private const int AudioQueueCapacity = 512;

    private const uint MfVersion = 0x00020070;
    private const uint InterlaceProgressive = 2;
    private const int EUnexpected = unchecked((int)0x8000FFFF);
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int NotAccepting = unchecked((int)0xC00D36B5);
    private const int AcquireTimeoutMs = 2000;

    private readonly string _path;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitrate;
    private readonly long _frameDurationHns;
    private readonly AudioTrackOptions? _audio;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IMFDXGIDeviceManager _deviceManager;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly ID3D11VideoProcessorEnumerator _videoEnumerator;
    private readonly ID3D11VideoProcessor _videoProcessor;
    private readonly ID3D11VideoProcessorOutputView[] _nv12OutputViews;

    private readonly SharedSlot[] _slots;
    private readonly ID3D11Texture2D[] _nv12Textures;
    private readonly ID3D11VideoProcessorInputView[] _sharedInputViews;

    private IMFTransform? _transform;
    private string _encoderName = "hardware H.264";
    private int _nextSlot;
    private bool _streaming;
    private bool _outputSeen;

    // The hardware MFT blocks in ProcessOutput until it finishes a frame (~6 ms measured). The submit worker owns
    // that wait: the render thread only publishes a filled slot, and this ordered queue keeps timestamps in order.
    private Thread? _worker;
    private readonly object _jobGate = new();
    private readonly int[] _jobSlots = new int[SlotCount];
    private readonly long[] _jobTimes = new long[SlotCount];
    private int _jobHead;
    private int _jobTail;
    private int _jobCount;
    private bool _workerStop;

    // PCM chunks wait here until the muxer exists and the submit worker has no encoded frame to write. The same
    // gate guards both queues; the worker is the only muxer writer.
    private readonly Queue<AudioJob> _audioQueue = new();
    private volatile bool _audioUnavailable;
    private long _audioSamplesWritten;
    private long _audioWriteFailures;
    private long _audioDropped;

    private IMFByteStream? _muxStream;
    private IMFMediaSink? _muxSink;
    private IMFSinkWriter? _muxWriter;
    private bool _mediaFoundationStarted;
    private bool _disposed;
    private int _renderReleased;

    private long _framesWritten;
    private long _framesDropped;
    private long _writeFailures;

    private H264HardwareEncoder(
        string path, int width, int height, int fps, int bitrate, AudioTrackOptions? audio,
        ID3D11Device device, ID3D11DeviceContext context,
        IMFDXGIDeviceManager deviceManager, ID3D11VideoDevice videoDevice, ID3D11VideoContext videoContext,
        ID3D11VideoProcessorEnumerator enumerator, ID3D11VideoProcessor processor,
        ID3D11VideoProcessorOutputView[] outputViews, SharedSlot[] slots,
        ID3D11Texture2D[] nv12Textures, ID3D11VideoProcessorInputView[] sharedViews)
    {
        _path = path;
        _width = width;
        _height = height;
        _fps = fps;
        _bitrate = bitrate;
        _frameDurationHns = MfH264SinkWriter.TimestampHns(1, fps);
        _audio = audio;
        _device = device;
        _context = context;
        _deviceManager = deviceManager;
        _videoDevice = videoDevice;
        _videoContext = videoContext;
        _videoEnumerator = enumerator;
        _videoProcessor = processor;
        _nv12OutputViews = outputViews;
        _slots = slots;
        _nv12Textures = nv12Textures;
        _sharedInputViews = sharedViews;
    }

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
    internal string? AudioConfigurationFailure { get; private set; }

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
    /// <paramref name="audio"/> adds an AAC track to the MP4; null records video only.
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
        ID3D11VideoDevice? videoDevice = null;
        ID3D11VideoContext? videoContext = null;
        ID3D11VideoProcessorEnumerator? enumerator = null;
        ID3D11VideoProcessor? processor = null;
        ID3D11VideoProcessorOutputView[]? outputViews = null;
        SharedSlot[]? slots = null;
        ID3D11Texture2D[]? nv12Textures = null;
        ID3D11VideoProcessorInputView[]? sharedViews = null;
        IMFTransform? transform = null;
        bool mediaFoundationStarted = false;

        try
        {
            // MFTEnumEx and the hardware transforms need a started Media Foundation before they can be activated.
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

            videoDevice = device.QueryInterface<ID3D11VideoDevice>();
            videoContext = context.QueryInterface<ID3D11VideoContext>();

            VideoProcessorContentDescription content = new()
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputWidth = (uint)width,
                InputHeight = (uint)height,
                InputFrameRate = new Rational((uint)fps, 1),
                OutputWidth = (uint)width,
                OutputHeight = (uint)height,
                OutputFrameRate = new Rational((uint)fps, 1),
                Usage = VideoUsage.PlaybackNormal,
            };
            enumerator = videoDevice.CreateVideoProcessorEnumerator(content);
            processor = videoDevice.CreateVideoProcessor(enumerator, 0);
            videoContext.VideoProcessorSetStreamColorSpace(processor, 0, new VideoProcessorColorSpace
            {
                Usage = 0,
                RGB_Range = 0,
                YCbCr_Matrix = 0,
                YCbCr_xvYCC = 0,
                Nominal_Range = 2, // full-range BGRA in
            });
            videoContext.VideoProcessorSetOutputColorSpace(processor, new VideoProcessorColorSpace
            {
                Usage = 0,
                RGB_Range = 0,
                YCbCr_Matrix = 0, // BT.601, the H.264 default the encoder expects
                YCbCr_xvYCC = 0,
                Nominal_Range = 1, // limited-range YCbCr out
            });
            RawRect frameRect = new System.Drawing.Rectangle(0, 0, width, height);
            videoContext.VideoProcessorSetStreamSourceRect(processor, 0, new RawBool(true), frameRect);
            videoContext.VideoProcessorSetStreamDestRect(processor, 0, new RawBool(true), frameRect);
            videoContext.VideoProcessorSetOutputTargetRect(processor, new RawBool(true), frameRect);
            videoContext.VideoProcessorSetStreamOutputRate(processor, 0, VideoProcessorOutputRate.Normal, new RawBool(false), null);

            nv12Textures = new ID3D11Texture2D[SlotCount];
            sharedViews = new ID3D11VideoProcessorInputView[SlotCount];
            outputViews = new ID3D11VideoProcessorOutputView[SlotCount];
            slots = new SharedSlot[SlotCount];
            for (int i = 0; i < SlotCount; i++)
            {
                // The private NV12 target is what the MFT reads. RenderTarget is what the video processor output needs.
                ID3D11Texture2D nv12 = device.CreateTexture2D(new Texture2DDescription(
                    Format.NV12, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget,
                    ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));
                nv12Textures[i] = nv12;
                slots[i] = CreateSharedSlot(device, renderDevice, width, height);
                sharedViews[i] = videoDevice.CreateVideoProcessorInputView(slots[i].EncoderTexture, enumerator,
                    new VideoProcessorInputViewDescription
                    {
                        FourCC = 0,
                        ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
                    });
                outputViews[i] = videoDevice.CreateVideoProcessorOutputView(nv12, enumerator,
                    new VideoProcessorOutputViewDescription
                    {
                        ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
                    });
            }

            H264HardwareEncoder encoder = new(
                path, width, height, fps, bitrate, audio,
                device, context, manager, videoDevice, videoContext, enumerator, processor,
                outputViews, slots, nv12Textures, sharedViews);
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
                // The encoder now owns every resource above; dispose once here and keep the outer cleanup from
                // touching the same COM objects a second time.
                bool encoderHadMediaFoundation = encoder._mediaFoundationStarted;
                encoder.Dispose();
                slots = null;
                nv12Textures = null;
                sharedViews = null;
                outputViews = null;
                processor = null;
                enumerator = null;
                videoContext = null;
                videoDevice = null;
                manager = null;
                context = null;
                device = null;
                if (encoderHadMediaFoundation)
                    mediaFoundationStarted = false; // StopCore balanced MFStartup
                throw;
            }
        }
        catch (Exception failure)
        {
            reason = $"{failure.GetType().Name}: {failure.Message}";
            Trace.WriteLine($"[encode] hardware path unavailable: {reason}");
            ReleaseCom(transform);
            for (int i = 0; i < SlotCount; i++)
            {
                if (slots is not null && i < slots.Length && slots[i] is not null)
                {
                    if (sharedViews is not null && i < sharedViews.Length)
                        sharedViews[i]?.Dispose();
                    if (outputViews is not null && i < outputViews.Length)
                        outputViews[i]?.Dispose();
                    slots[i].Dispose();
                }
                if (nv12Textures is not null && i < nv12Textures.Length)
                    nv12Textures[i]?.Dispose();
            }
            processor?.Dispose();
            enumerator?.Dispose();
            videoContext?.Dispose();
            videoDevice?.Dispose();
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
        if (_disposed || !_streaming)
        {
            slot = -1;
            target = null!;
            return false;
        }

        for (int i = 0; i < SlotCount; i++)
        {
            int index = (_nextSlot + i) % SlotCount;
            SharedSlot candidate = _slots[index];
            if (candidate.RenderOwned)
                continue;

            try
            {
                if (TryAcquireKeyedMutex(candidate.RenderMutex, 0, 0, out _))
                {
                    candidate.RenderOwned = true;
                    _nextSlot = (index + 1) % SlotCount;
                    slot = index;
                    target = candidate.RenderTexture;
                    return true;
                }
            }
            catch
            {
                // A slot that cannot be entered is simply busy; try the next one.
            }
        }

        Interlocked.Increment(ref _framesDropped);
        slot = -1;
        target = null!;
        return false;
    }

    /// <summary>[Command] Returns a claimed slot without submitting it (the producer's copy failed).</summary>
    public void AbortTarget(int slot)
    {
        if (slot < 0 || slot >= SlotCount)
            return;
        Interlocked.Increment(ref _framesDropped);
        SharedSlot shared = _slots[slot];
        if (!shared.RenderOwned)
            return;
        shared.RenderOwned = false;
        try
        {
            shared.RenderMutex.ReleaseSync(0);
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[encode] hardware slot abort failed: {failure.Message}");
        }
    }

    /// <summary>
    /// [Command] Producer side: hands a filled slot to the submit worker and returns immediately. The MFT wait lives
    /// on the worker; this call only releases the keyed mutex and enqueues, so the render thread never blocks on it.
    /// </summary>
    public void Submit(int slot, long timestampHns)
    {
        if (_disposed || _transform is null || slot < 0 || slot >= SlotCount)
            return;

        SharedSlot shared = _slots[slot];
        if (!shared.RenderOwned)
        {
            Interlocked.Increment(ref _framesDropped);
            return;
        }

        shared.RenderOwned = false;
        try
        {
            shared.RenderMutex.ReleaseSync(1);
        }
        catch (Exception failure)
        {
            Interlocked.Increment(ref _writeFailures);
            FirstFailure ??= FormatFailure(failure);
            Trace.WriteLine($"[encode] hardware slot release failed: {FirstFailure}");
            return;
        }

        lock (_jobGate)
        {
            if (_jobCount == _jobSlots.Length)
            {
                // TryAcquireTarget gates on the same slots, so this is unreachable; drop rather than overwrite a job.
                Interlocked.Increment(ref _framesDropped);
                return;
            }

            _jobSlots[_jobTail] = slot;
            _jobTimes[_jobTail] = timestampHns;
            _jobTail = (_jobTail + 1) % _jobSlots.Length;
            _jobCount++;
            Monitor.Pulse(_jobGate);
        }
    }

    /// <summary>
    /// [Command] Producer side: copies one interleaved PCM chunk into the muxer queue and returns immediately, so
    /// the record sink's render thread never waits on the AAC encoder behind the SinkWriter.
    /// </summary>
    public void SubmitAudio(ReadOnlySpan<byte> pcm, long timestampHns)
    {
        if (pcm.IsEmpty || _audio is not { } audio || _audioUnavailable || _disposed)
            return;

        AudioJob job = new(
            pcm.ToArray(),
            timestampHns,
            MfH264SinkWriter.TimestampHns(pcm.Length / audio.BlockAlign, audio.SampleRate));

        lock (_jobGate)
        {
            if (_audioQueue.Count == AudioQueueCapacity)
            {
                Interlocked.Increment(ref _audioDropped);
                return;
            }

            _audioQueue.Enqueue(job);
            Monitor.Pulse(_jobGate);
        }
    }

    // Worker side: one queued slot or PCM chunk at a time. Video jobs go first and H.264 timestamps stay monotonic;
    // audio is written in the gaps, and only once the muxer exists (it is created by the first encoded frame).
    private void SubmitLoop()
    {
        while (true)
        {
            int slot;
            long timestampHns;
            AudioJob? audio;
            lock (_jobGate)
            {
                while (!_workerStop && _jobCount == 0 && (_audioQueue.Count == 0 || _muxWriter is null))
                    Monitor.Wait(_jobGate);

                if (_muxWriter is not null && _audioQueue.Count > 0
                    && (_jobCount == 0 || _audioQueue.Peek().TimestampHns <= _jobTimes[_jobHead]))
                {
                    // Interleave audio in timestamp order so 144 fps video never starves AAC and stalls MPEG4MediaSink.
                    slot = -1;
                    timestampHns = 0;
                    audio = _audioQueue.Dequeue();
                }
                else if (_jobCount > 0)
                {
                    slot = _jobSlots[_jobHead];
                    timestampHns = _jobTimes[_jobHead];
                    _jobHead = (_jobHead + 1) % _jobSlots.Length;
                    _jobCount--;
                    audio = null;
                }
                else
                {
                    return; // stopped after the last job; StopCore flushes what remains
                }
            }

            if (audio is { } job)
                WriteAudioJob(job);
            else
                SubmitCore(slot, timestampHns);
        }
    }

    private unsafe void WriteAudioJob(AudioJob job)
    {
        IMFSinkWriter? writer = _muxWriter;
        if (writer is null)
            return;

        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            buffer = MfH264SinkWriter.CreatePcmBuffer(job.Pcm);
            PInvoke.MFCreateSample(out IMFSample created);
            sample = created;
            sample.AddBuffer(buffer);
            sample.SetSampleTime(job.TimestampHns);
            sample.SetSampleDuration(job.DurationHns);
            writer.WriteSample(1, sample);
            Interlocked.Increment(ref _audioSamplesWritten);
        }
        catch (Exception failure)
        {
            // Degrade, never fail (invariant 8): the take keeps its video and the counter explains the gap.
            Interlocked.Increment(ref _audioWriteFailures);
            Trace.WriteLine($"[encode] hardware audio chunk rejected: {failure.GetType().Name}: {failure.Message}");
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    private void SubmitCore(int slot, long timestampHns)
    {
        SharedSlot shared = _slots[slot];
        try
        {
            try
            {
                if (!TryAcquireKeyedMutex(shared.EncoderMutex, 1, AcquireTimeoutMs, out int hr))
                {
                    if (hr != WaitTimeoutHResult)
                        Trace.WriteLine($"[encode] encoder mutex acquire returned 0x{hr:X8} on slot {slot}");
                    Interlocked.Increment(ref _framesDropped);
                    return;
                }

                shared.EncoderOwned = true;
            }
            catch (Exception failure)
            {
                Interlocked.Increment(ref _writeFailures);
                FirstFailure ??= FormatFailure(failure);
                Trace.WriteLine($"[encode] encoder mutex acquire threw: {FirstFailure}");
                return;
            }

            try
            {
                _videoContext.VideoProcessorBlt(_videoProcessor, _nv12OutputViews[slot], 0,
                    [new VideoProcessorStream { Enable = true, InputSurface = _sharedInputViews[slot] }])
                    .CheckError();
                _context.Flush();
            }
            finally
            {
                if (shared.EncoderOwned)
                {
                    shared.EncoderOwned = false;
                    shared.EncoderMutex.ReleaseSync(0);
                }
            }

            // Collect any async MFT output that finished between frames before submitting a new input texture.
            DrainOutput();

            IMFSample sample = CreateTextureSample(_nv12Textures[slot], timestampHns);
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

    // [Command] Submits an NV12 texture sample to the unlocked async MFT, draining ready output first if MF_E_NOTACCEPTING fires.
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

    /// <summary>[Command] Ends the stream, flushes the encoder and finalizes the MP4. Idempotent.</summary>
    public void Stop()
    {
        if (_disposed)
            return;

        // The UI thread is STA; the SinkWriter and MFT were created on the MTA and must be finalized there.
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            Exception? captured = null;
            Thread worker = new(() =>
            {
                try { StopCore(); }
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
            return;
        }

        StopCore();
    }

    private void StopCore()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            // Finish every frame the render thread already published before the MFT is drained and released.
            StopWorker();
            if (_transform is not null && _streaming)
            {
                _streaming = false;
                try { _transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0); } catch { }
                try { _transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0); } catch { }
                DrainOutput(allowErrors: true);
            }

            // Every encoded frame is in the muxer now; the queued audio goes last, so the AAC track keeps
            // whatever the take already queued even when the render loop stopped feeding it first.
            FlushPendingAudio();

            try
            {
                _muxWriter?.Finalize();
            }
            catch (Exception failure)
            {
                FinalizeFailure = FormatFailure(failure);
                Trace.WriteLine($"[encode] hardware finalize failed: {FinalizeFailure}");
            }
            finally
            {
                CloseMuxer();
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
            for (int i = 0; i < SlotCount; i++)
            {
                _sharedInputViews[i]?.Dispose();
                _nv12OutputViews[i]?.Dispose();
                // Render-side 11on12 handles (RenderTexture/RenderMutex) are disposed on the render thread via
                // ReleaseRenderResources() after this encoder-side StopCore finishes.
                _slots[i].DisposeEncoderSide();
                _nv12Textures[i]?.Dispose();
            }
            _videoProcessor?.Dispose();
            _videoEnumerator?.Dispose();
            _videoContext?.Dispose();
            _videoDevice?.Dispose();
            ReleaseCom(_deviceManager);
            _context?.Dispose();
            _device?.Dispose();
        }
    }

    /// <summary>
    /// [Command] Disposes the 11on12 render-device shared texture/mutex wrappers; runs on the render thread (or
    /// after the render loop has exited) so render-device COM state is never freed cross-thread. Idempotent.
    /// </summary>
    public void ReleaseRenderResources()
    {
        if (Interlocked.Exchange(ref _renderReleased, 1) != 0)
            return;

        for (int i = 0; i < _slots.Length; i++)
            _slots[i].DisposeRenderSide();
    }

    public void Dispose()
    {
        Stop();
        ReleaseRenderResources();
    }

    // [Command] Activates the first hardware H.264 MFT that accepts this device manager and the NV12/H.264 types.
    // Hardware MFTs are asynchronous; MF_TRANSFORM_ASYNC_UNLOCK lets the render thread drive them synchronously.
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
                IMFTransform? transform = null;
                try
                {
                    Guid transformId = typeof(IMFTransform).GUID;
                    transform = (IMFTransform)((IMFActivate)activateObject).ActivateObject(&transformId);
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

                    transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)managerPtr);
                    ConfigureTypes(transform);
                    ConfigureCodecApi(transform);
                    _encoderName = $"hardware H.264 MFT #{i}";
                    return transform;
                }
                catch (Exception failure)
                {
                    rejections.Add($"#{i}: {failure.GetType().Name} 0x{failure.HResult:X8} {failure.Message}");
                    Trace.WriteLine($"[encode] hardware MFT #{i} rejected: {failure.Message}");
                    ReleaseCom(transform);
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

    private unsafe void ConfigureTypes(IMFTransform transform)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType outputType);
        try
        {
            ConfigureVideoType(outputType, PInvoke.MFVideoFormat_H264, includeBitrate: true);
            transform.SetOutputType(0, outputType, 0);
        }
        finally
        {
            ReleaseCom(outputType);
        }

        PInvoke.MFCreateMediaType(out IMFMediaType inputType);
        try
        {
            ConfigureVideoType(inputType, PInvoke.MFVideoFormat_NV12, includeBitrate: false);
            Guid strideKey = PInvoke.MF_MT_DEFAULT_STRIDE;
            inputType.SetUINT32(&strideKey, (uint)_width);
            transform.SetInputType(0, inputType, 0);
        }
        finally
        {
            ReleaseCom(inputType);
        }
    }

    private unsafe void ConfigureVideoType(IMFMediaType type, Guid subtype, bool includeBitrate)
    {
        Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
        Guid videoId = PInvoke.MFMediaType_Video;
        type.SetGUID(&majorKey, &videoId);
        Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
        type.SetGUID(&subtypeKey, &subtype);
        Guid sizeKey = PInvoke.MF_MT_FRAME_SIZE;
        type.SetUINT64(&sizeKey, ((ulong)(uint)_width << 32) | (uint)_height);
        Guid rateKey = PInvoke.MF_MT_FRAME_RATE;
        type.SetUINT64(&rateKey, ((ulong)(uint)_fps << 32) | 1u);
        Guid interlaceKey = PInvoke.MF_MT_INTERLACE_MODE;
        type.SetUINT32(&interlaceKey, InterlaceProgressive);
        if (includeBitrate)
        {
            Guid bitrateKey = PInvoke.MF_MT_AVG_BITRATE;
            type.SetUINT32(&bitrateKey, (uint)_bitrate);
        }
    }

    // [Command] Hardware MFTs ignore MF_MT_AVG_BITRATE (measured: ~38 Mbps at a 12 Mbps type with CBR), so the rate
    // control and latency are set through ICodecAPI. VBR at the mean rate measured 11.4 Mbps on the live path; low
    // latency + no B-frames keeps input and output one-to-one.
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
            // Not every hardware MFT implements ICodecAPI; the stream is still valid, just with its own defaults.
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

        // The MFT and the encoder device are MTA objects; the worker inherits that apartment and drives them alone.
        _worker = new Thread(SubmitLoop)
        {
            IsBackground = true,
            Name = "OpenVJ hardware encoder submit",
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    private void StopWorker()
    {
        Thread? worker;
        lock (_jobGate)
        {
            _workerStop = true;
            Monitor.PulseAll(_jobGate);
            worker = _worker;
            _worker = null;
        }

        if (worker is not null && !worker.Join(2000))
            Trace.WriteLine("[encode] submit worker did not stop within 2 s; draining anyway.");
    }

    private void DrainOutput(bool allowErrors = false)
    {
        if (_transform is null)
            return;

        // Hardware encoders buffer input frames, so "not ready yet" is the normal answer for the first few frames.
        // During Stop (allowErrors) that same answer can mean the drain is still in flight; keep polling briefly so
        // the frames already accepted before end-of-stream are not lost from the tail of the take.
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
            EnsureMuxer(sample);
            _muxWriter!.WriteSample(0, sample);
            Interlocked.Increment(ref _framesWritten);
        }
        catch (Exception failure)
        {
            Interlocked.Increment(ref _writeFailures);
            FirstFailure ??= $"{failure.GetType().Name}: {failure.Message}";
            Trace.WriteLine($"[encode] hardware muxer rejected a sample: {failure.Message}");
        }
    }

    // [Command] The MP4 muxer needs SPS/PPS before the first sample, so it is created from the first encoded output.
    // With an audio option the sink also gets the AAC stream and its SinkWriter converts the queued PCM into it; any
    // audio step that fails rebuilds the same file video-only, so a take never fails because of its track.
    private unsafe void EnsureMuxer(IMFSample sample)
    {
        if (_muxWriter is not null)
            return;

        byte[] sequenceHeader = ReadSequenceHeader(sample);
        if (sequenceHeader.Length == 0)
            throw new InvalidOperationException("The hardware encoder's first sample carries no SPS/PPS.");

        if (_audio is { } audio && !_audioUnavailable)
        {
            try
            {
                CreateMuxer(sequenceHeader, audio);
                FlushPendingAudio(); // chunks queued while the muxer did not exist, in timestamp order
                return;
            }
            catch (Exception failure)
            {
                // Degrade, never fail (invariant 8): a missing AAC encoder or converter leaves the take video only.
                AudioConfigurationFailure = $"{failure.GetType().Name}: {failure.Message}";
                _audioUnavailable = true;
                Trace.WriteLine($"[encode] hardware AAC track unavailable, rebuilding video only: {AudioConfigurationFailure}");
                CloseMuxer();
                DropPendingAudio();
            }
        }

        try
        {
            CreateMuxer(sequenceHeader, audio: null);
        }
        catch
        {
            CloseMuxer();
            throw;
        }
    }

    // [Command] Creates the MPEG-4 sink and the SinkWriter over the take's file. The video-only chain keeps the
    // exact attributes it had before; with audio the converters stay enabled so the SinkWriter inserts the AAC encoder.
    private unsafe void CreateMuxer(byte[] sequenceHeader, AudioTrackOptions? audio)
    {
        HRESULT opened = PInvoke.MFCreateFile(
            MF_FILE_ACCESSMODE.MF_ACCESSMODE_READWRITE,
            MF_FILE_OPENMODE.MF_OPENMODE_DELETE_IF_EXIST,
            MF_FILE_FLAGS.MF_FILEFLAGS_NONE,
            _path, out IMFByteStream stream);
        if (opened.Failed)
            throw new COMException($"MFCreateFile failed: {Describe(opened)}");
        _muxStream = stream;

        PInvoke.MFCreateMediaType(out IMFMediaType videoType);
        IMFMediaType? audioType = null;
        IMFMediaType? pcmType = null;
        try
        {
            ConfigureVideoType(videoType, PInvoke.MFVideoFormat_H264, includeBitrate: true);
            Guid sequenceKey = PInvoke.MF_MT_MPEG_SEQUENCE_HEADER;
            videoType.SetBlob(&sequenceKey, sequenceHeader, (uint)sequenceHeader.Length);

            if (audio is { } options)
            {
                audioType = CreateAacOutputType(options);
                pcmType = CreatePcmInputType(options);
            }

            HRESULT sinkResult = PInvoke.MFCreateMPEG4MediaSink(stream, videoType, audioType!, out IMFMediaSink sink);
            if (sinkResult.Failed)
                throw new COMException($"MFCreateMPEG4MediaSink failed: {Describe(sinkResult)}");
            _muxSink = sink;

            PInvoke.MFCreateAttributes(out IMFAttributes attributes, 2);
            try
            {
                if (audio is null)
                {
                    Guid disableKey = PInvoke.MF_READWRITE_DISABLE_CONVERTERS;
                    attributes.SetUINT32(&disableKey, 1);
                }

                HRESULT writerResult = PInvoke.MFCreateSinkWriterFromMediaSink(sink, attributes, out IMFSinkWriter writer);
                if (writerResult.Failed)
                    throw new COMException($"MFCreateSinkWriterFromMediaSink failed: {Describe(writerResult)}");
                _muxWriter = writer;
            }
            finally
            {
                ReleaseCom(attributes);
            }

            _muxWriter.SetInputMediaType(0, videoType, null);
            if (pcmType is not null)
                _muxWriter.SetInputMediaType(1, pcmType, null);
            _muxWriter.BeginWriting();
        }
        finally
        {
            ReleaseCom(pcmType);
            ReleaseCom(audioType);
            ReleaseCom(videoType);
        }
    }

    private void CloseMuxer()
    {
        ReleaseCom(_muxWriter);
        _muxWriter = null;
        ReleaseCom(_muxSink);
        _muxSink = null;
        ReleaseCom(_muxStream);
        _muxStream = null;
    }

    // [Command] Writes the queued PCM chunks now, on the thread that owns the muxer (the worker, or StopCore after it).
    private void FlushPendingAudio()
    {
        if (_muxWriter is null || _audioUnavailable)
            return;

        while (true)
        {
            AudioJob job;
            lock (_jobGate)
            {
                if (_audioQueue.Count == 0)
                    return;
                job = _audioQueue.Dequeue();
            }

            WriteAudioJob(job);
        }
    }

    private void DropPendingAudio()
    {
        lock (_jobGate)
        {
            Interlocked.Add(ref _audioDropped, _audioQueue.Count);
            _audioQueue.Clear();
        }
    }

    // [Command] Output type of the stored AAC-LC track, the same shape the CPU writer proved; the MPEG-4 sink
    // writes it into the file and the SinkWriter derives the encoder's media type from it.
    private static unsafe IMFMediaType CreateAacOutputType(AudioTrackOptions audio)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audioMajor = PInvoke.MFMediaType_Audio;
            type.SetGUID(&majorKey, &audioMajor);
            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid aac = PInvoke.MFAudioFormat_AAC;
            type.SetGUID(&subtypeKey, &aac);
            SetUint32(type, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)audio.SampleRate);
            SetUint32(type, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)audio.Channels);
            SetUint32(type, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)audio.BitsPerSample);
            SetUint32(type, PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24_000); // ~192 kbps
            SetUint32(type, PInvoke.MF_MT_AAC_PAYLOAD_TYPE, 0); // raw AAC, what the MP4 sink stores
            SetUint32(type, PInvoke.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29); // AAC-LC
            return type;
        }
        catch
        {
            ReleaseCom(type);
            throw;
        }
    }

    // [Command] Input type of the render loop's PCM; the SinkWriter converts it to the AAC output type.
    private static unsafe IMFMediaType CreatePcmInputType(AudioTrackOptions audio)
    {
        PInvoke.MFCreateMediaType(out IMFMediaType type);
        try
        {
            Guid majorKey = PInvoke.MF_MT_MAJOR_TYPE;
            Guid audioMajor = PInvoke.MFMediaType_Audio;
            type.SetGUID(&majorKey, &audioMajor);
            Guid subtypeKey = PInvoke.MF_MT_SUBTYPE;
            Guid pcm = PInvoke.MFAudioFormat_PCM;
            type.SetGUID(&subtypeKey, &pcm);
            SetUint32(type, PInvoke.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)audio.SampleRate);
            SetUint32(type, PInvoke.MF_MT_AUDIO_NUM_CHANNELS, (uint)audio.Channels);
            SetUint32(type, PInvoke.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)audio.BitsPerSample);
            SetUint32(type, PInvoke.MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)audio.BlockAlign);
            SetUint32(type, PInvoke.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)audio.AverageBytesPerSecond);
            return type;
        }
        catch
        {
            ReleaseCom(type);
            throw;
        }
    }

    private static unsafe void SetUint32(IMFMediaType mediaType, Guid key, uint value)
        => mediaType.SetUINT32(&key, value);

    private IMFSample CreateTextureSample(ID3D11Texture2D texture, long timestampHns)
    {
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

    // [Query] SPS (type 7) + PPS (type 8) NAL units with their Annex B start codes, as the MPEG-4 sink expects.
    private static unsafe byte[] ReadSequenceHeader(IMFSample sample)
    {
        IMFMediaBuffer? buffer = null;
        try
        {
            sample.ConvertToContiguousBuffer(out buffer);
            buffer.Lock(out byte* data, out _, out uint length);
            try
            {
                ReadOnlySpan<byte> bytes = new(data, (int)length);
                return ExtractSpsPps(bytes);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            ReleaseCom(buffer);
        }
    }

    internal static byte[] ExtractSpsPps(ReadOnlySpan<byte> annexB)
    {
        List<byte> header = [];
        int offset = 0;
        while (offset + 4 < annexB.Length)
        {
            if (annexB[offset] != 0 || annexB[offset + 1] != 0 || annexB[offset + 2] != 1)
            {
                offset++;
                continue;
            }

            int start = offset > 0 && annexB[offset - 1] == 0 ? offset - 1 : offset;
            int nalType = annexB[offset + 3] & 0x1F;
            int next = offset + 3;
            while (next + 3 < annexB.Length &&
                   !(annexB[next] == 0 && annexB[next + 1] == 0 && annexB[next + 2] == 1))
            {
                next++;
            }

            // A four-byte start code is a zero followed by the three-byte pattern; that zero belongs to the next
            // NAL, not to the payload of this one.
            int nextStart = next > 0 && next < annexB.Length && annexB[next - 1] == 0 ? next - 1 : next;
            if (nalType is 7 or 8)
                header.AddRange(annexB.Slice(start, nextStart - start));
            if (nalType == 5)
                break;
            offset = next;
        }
        return [.. header];
    }

    private static unsafe SharedSlot CreateSharedSlot(
        ID3D11Device encoderDevice, ID3D11Device renderDevice, int width, int height)
    {
        // Created on the encoder device, opened on the 11on12 device: both are D3D11, so the keyed mutex is legal.
        ID3D11Texture2D texture = encoderDevice.CreateTexture2D(new Texture2DDescription(
            Format.B8G8R8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None,
            1, 0, ResourceOptionFlags.SharedKeyedMutex));
        try
        {
            using IDXGIResource resource = texture.QueryInterface<IDXGIResource>();
            ID3D11Texture2D renderTexture = renderDevice.OpenSharedResource<ID3D11Texture2D>(resource.SharedHandle);
            try
            {
                return new SharedSlot(
                    texture,
                    renderTexture,
                    texture.QueryInterface<IDXGIKeyedMutex>(),
                    renderTexture.QueryInterface<IDXGIKeyedMutex>());
            }
            catch
            {
                renderTexture.Dispose();
                throw;
            }
        }
        catch
        {
            texture.Dispose();
            throw;
        }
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

    private const int WaitTimeoutHResult = 0x00000102;

    // IDXGIKeyedMutex::AcquireSync returns WAIT_TIMEOUT (0x102) and WAIT_ABANDONED (0x80) as non-negative HRESULTs;
    // Vortice's void projection suppresses them without throwing, so query the raw COM HRESULT strictly for S_OK (0).
    private static unsafe bool TryAcquireKeyedMutex(IDXGIKeyedMutex mutex, ulong key, uint timeoutMs, out int hr)
    {
        nint ptr = mutex.NativePointer;
        if (ptr == 0)
        {
            hr = unchecked((int)0x80070006); // E_HANDLE
            return false;
        }

        hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)(*(nint**)ptr)[8])(ptr, key, timeoutMs);
        return hr == 0;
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

    // One copied PCM chunk waiting for the muxer; the caller's timestamp and the duration its byte count implies.
    private readonly record struct AudioJob(byte[] Pcm, long TimestampHns, long DurationHns);

    private sealed class SharedSlot : IDisposable
    {
        private bool _encoderDisposed;
        private bool _renderDisposed;

        public SharedSlot(ID3D11Texture2D encoderTexture, ID3D11Texture2D renderTexture,
            IDXGIKeyedMutex encoderMutex, IDXGIKeyedMutex renderMutex)
        {
            EncoderTexture = encoderTexture;
            RenderTexture = renderTexture;
            EncoderMutex = encoderMutex;
            RenderMutex = renderMutex;
        }

        public ID3D11Texture2D EncoderTexture { get; }
        public ID3D11Texture2D RenderTexture { get; }
        public IDXGIKeyedMutex EncoderMutex { get; }
        public IDXGIKeyedMutex RenderMutex { get; }
        public bool RenderOwned { get; set; }
        public bool EncoderOwned { get; set; }

        public void DisposeEncoderSide()
        {
            if (_encoderDisposed)
                return;
            _encoderDisposed = true;
            EncoderMutex.Dispose();
            EncoderTexture.Dispose();
        }

        public void DisposeRenderSide()
        {
            if (_renderDisposed)
                return;
            _renderDisposed = true;
            RenderMutex.Dispose();
            RenderTexture.Dispose();
        }

        public void Dispose()
        {
            DisposeRenderSide();
            DisposeEncoderSide();
        }
    }
}
