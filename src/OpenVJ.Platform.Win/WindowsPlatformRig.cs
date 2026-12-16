using System.Diagnostics;
using OpenVJ.Audio;
using OpenVJ.Core.Inference;
using OpenVJ.Inference;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Audio;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Platform.Win.Encode;
using OpenVJ.Platform.Win.Midi;
using OpenVJ.Platform.Win.Rendering;

namespace OpenVJ.Platform.Win;

/// <summary>
/// Windows composition root for one native viewport: the D3D12 swapchain and the Skia backend over it, plus the
/// capture rig on the same 11on12 bridge and device, so the one GPU universe (spec §5.2) is assembled in one place.
/// Teardown runs capture → backend → host; the shell keeps this rig alive while the render thread may still present.
/// </summary>
public sealed class WindowsPlatformRig : IPlatformRig
{
    private readonly D3D12Swapchain _host;
    private readonly SkiaRenderBackend _backend;
    private readonly WindowsCaptureRig _capture;
    private readonly WindowsAssetDecoder _assets = new();
    private readonly RenderAdapterInfo[] _adapters;
    private readonly RenderAdapterInfo? _selectedAdapter;
    private readonly string? _adapterFallbackWarning;
    private bool _disposed;

    public WindowsPlatformRig(nint childHandle, int width, int height, RenderAdapterIdentity? preferredAdapter = null,
        bool allowTearing = false, int captureWidth = 0, int captureHeight = 0)
    {
        // One GPU universe: every device below derives from this swapchain's adapter (bridge via its
        // D3D12 device, recorder via the adapter pointer), so choosing here chooses for the whole pipeline.
        _adapters = [.. DxgiAdapterCatalog.Enumerate()];
        RenderAdapterInfo? selected = RenderAdapterSelection.Resolve(_adapters, preferredAdapter, out bool fellBack);
        string? warning = fellBack
            ? $"Сохранённый GPU-адаптер не найден ({preferredAdapter}), использован Auto: {selected?.Name ?? "—"}."
            : null;

        if (selected is not null && preferredAdapter is not null && !fellBack
            && !DxgiAdapterCatalog.CanCreateDevice(selected.DxgiIndex))
        {
            warning = $"Не удалось создать устройство на адаптере {selected.Name}, использован Auto.";
            selected = _adapters.Length > 0 ? _adapters[0] : null;
        }

        _selectedAdapter = selected;
        _adapterFallbackWarning = warning;
        if (warning is not null)
            Trace.WriteLine($"[adapter] {warning}");

        _host = new D3D12Swapchain(childHandle, width, height, selected?.DxgiIndex ?? -1, allowTearing);
        _backend = new SkiaRenderBackend(_host);

        // One device universe (spec §1): Media Foundation writes the NV12 pool through the 11On12 bridge over the
        // same D3D12 adapter/device/queue Skia renders with, so a captured frame never crosses the CPU.
        _capture = new WindowsCaptureRig(_host.AdapterPointer, _host.DevicePointer, _host.QueuePointer,
            captureWidth, captureHeight);
    }

    public IRenderHost Host => _host;

    public IEngineRenderBackend Backend => _backend;

    public ICaptureRig Capture => _capture;

    public IAssetDecoder? Assets => _assets;

    public IReadOnlyList<RenderAdapterInfo> RenderAdapters => _adapters;

    public RenderAdapterInfo? SelectedRenderAdapter => _selectedAdapter;

    public string? AdapterFallbackWarning => _adapterFallbackWarning;

    public IVideoEncoder CreateVideoEncoder(bool preferHardware = true)
        => _capture.CreateVideoEncoder(_backend, preferHardware);

    public IVideoEncoder CreateVideoEncoder(bool preferHardware, int bitrateKbps)
        => _capture.CreateVideoEncoder(_backend, preferHardware, bitrateKbps);

    public IVideoEncoder? CreateFfmpegVideoEncoder(FfmpegVideoOptions options)
        => _capture.CreateFfmpegVideoEncoder(_backend, options);

    public bool MuxRecoveredRecording(
        FfmpegVideoOptions options, string tempVideo, string? tempAudioWav, string finalPath, out string? error)
        => FfmpegVideoEncoder.TryMuxTake(options, tempVideo, tempAudioWav, finalPath, 0, 0, out error);

    public IAudioCapture CreateAudioCapture(SpectrumAnalyzer analyzer) => new WindowsAudioCapture(analyzer);

    public IAudioStreamHost? CreateAudioStreamHost(AudioStreamRegistry registry)
        => new WindowsAudioStreamHost(registry);

    public IAudioStreamHost? CreateAudioStreamHost(AudioStreamRegistry registry, AudioOutputMixer? outputMixer)
        => new WindowsAudioStreamHost(registry, outputMixer: outputMixer);

    public IAudioMonitorOutput? CreateAudioMonitorOutput(AudioOutputMixer mixer)
        => new WasapiAudioOutput(mixer);

    public IMidiAdapter CreateMidiAdapter() => new WinMmMidiAdapter();

    public IMonitorWindow CreateMonitorWindow(int x, int y, int width, int height)
        => new WindowsMonitorWindow(x, y, width, height);

    public IMonitorOutput CreateMonitorOutput(nint hwnd, int width, int height)
        => new WindowsMonitorOutput(_host, _backend, hwnd, width, height);

    public IFramePacer CreateFramePacer() => HighResFramePacer.Instance;

    public IMaskSource? CreateMaskSource()
    {
        ResolvedMaskModel? resolved = MaskModelLocator.Resolve(
            logWarning: message => Trace.WriteLine(message));
        if (resolved is null)
        {
            Trace.WriteLine("[mask] no segmentation model or stand-in found; mask bus disabled.");
            return null;
        }

        OrtMaskSource? source = null;
        try
        {
            // DirectML device ordinals follow hardware-adapter enumeration order (same list as _adapters).
            int dmlDeviceId = -1;
            if (_selectedAdapter is not null)
            {
                for (int i = 0; i < _adapters.Length; i++)
                {
                    if (ReferenceEquals(_adapters[i], _selectedAdapter))
                    {
                        dmlDeviceId = i;
                        break;
                    }
                }
            }

            source = new OrtMaskSource(
                resolved.ModelPath,
                inputSize: resolved.InputSize,
                modelId: resolved.ModelId,
                downsampleRatio: resolved.DownsampleRatio,
                dmlDeviceId: dmlDeviceId);
            RunDetached(() => source.StartAsync(CancellationToken.None));
            return source;
        }
        catch (Exception exception)
        {
            // ponytail: ORT failures surface as a family (DllNotFound, BadImageFormat, session init), so the
            // tolerant path catches the base type: degrade-never-fail (invariant 8) beats a dead viewport.
            Trace.WriteLine($"[mask] unavailable from {resolved.ModelPath} ({resolved.ModelId}): {exception.Message}");
            if (source is not null)
                DisposeDetached(source.DisposeAsync(), "mask");
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // The rig stops the source and unwraps every 11on12 resource (the loop already released its plane wraps),
        // then the Skia objects die, then the swapchain.
        DisposeDetached(_capture.DisposeAsync(), "capture");
        _backend.Dispose();
        _host.Dispose();
    }

    // Source lifecycle runs on the pool: Media Foundation blocks and may await inside StartAsync/DisposeAsync,
    // so the UI thread must never be the one waiting on a continuation it would have to resume itself.
    private static void RunDetached(Func<Task> operation) => Task.Run(operation).GetAwaiter().GetResult();

    // Teardown must continue even when a worker refuses to stop: a failed dispose never strands the swapchain.
    private static void DisposeDetached(ValueTask teardown, string label)
    {
        try
        {
            RunDetached(() => teardown.AsTask());
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[{label}] teardown failed: {exception.Message}");
        }
    }
}

/// <summary>Creates the Windows rig once the viewport's child HWND exists and has a laid-out size.</summary>
public sealed class WindowsPlatformRigFactory : IPlatformRigFactory
{
    public IViewportSurface CreateViewportSurface(nint parentHandle, int x, int y, int width, int height)
        => new WindowsViewportSurface(parentHandle, x, y, width, height);

    public IPlatformRig Create(nint childHandle, int width, int height)
        => new WindowsPlatformRig(childHandle, width, height);

    public IPlatformRig Create(nint childHandle, int width, int height, RenderAdapterIdentity? preferred)
        => new WindowsPlatformRig(childHandle, width, height, preferred);

    public IPlatformRig Create(nint childHandle, int width, int height, RenderAdapterIdentity? preferred, bool allowTearing)
        => new WindowsPlatformRig(childHandle, width, height, preferred, allowTearing);

    public IPlatformRig Create(nint childHandle, int width, int height, RenderAdapterIdentity? preferred, bool allowTearing,
        int captureWidth, int captureHeight)
        => new WindowsPlatformRig(childHandle, width, height, preferred, allowTearing, captureWidth, captureHeight);

    public IReadOnlyList<RenderAdapterInfo> EnumerateRenderAdapters()
        => DxgiAdapterCatalog.Enumerate();
}
