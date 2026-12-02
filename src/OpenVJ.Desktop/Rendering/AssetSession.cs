using System.Collections.Concurrent;
using System.Diagnostics;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Scene;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>UI-readable load state of a single media asset slot (<c>gen.image</c> or <c>gen.video_loop</c>).</summary>
public enum AssetLoadState
{
    Idle,
    Loading,
    Ready,
    Error,
}

/// <summary>Immutable status snapshot published by <see cref="AssetSession"/> only on state transitions.</summary>
public readonly record struct AssetStatus(AssetLoadState State, string Message);

/// <summary>
/// Render-thread asset owner for <c>gen.image</c> (cached decoded RGBA texture) and <c>gen.video_loop</c>
/// (live/offline zero-copy <see cref="IVideoSource"/>): runs async decoding/opening off-thread, executes all GPU
/// creates/uploads/blits/releases strictly at the render-thread frame boundary, flushes synchronously before
/// detaching video bridges, and publishes lock-free status snapshots for the node inspector UI.
/// </summary>
internal sealed class AssetSession
{
    public const int DefaultMaxImageSide = 4096;
    private const int DefaultOfflineWaitTimeoutMs = 10_000;
    private const int OfflineFrameSpins = 5_000;

    private readonly IEngineRenderBackend _backend;
    private readonly IAssetDecoder? _decoder;
    private readonly ICaptureRig? _capture;
    private readonly int _maxImageSide;
    private readonly int _offlineWaitTimeoutMs;

    private readonly Dictionary<string, ImageEntry> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VideoEntry> _videos = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AssetStatus> _statuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, VideoPlaybackSnapshot> _audioPlayback = new(StringComparer.Ordinal);

    private readonly List<DesiredAsset> _desired = [];
    private readonly HashSet<string> _activeImageKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeVideoKeys = new(StringComparer.Ordinal);
    private readonly List<string> _removeScratch = [];

    private SceneGraph? _lastGraphA;
    private SceneGraph? _lastGraphB;
    private bool _hasLastGraphs;
    private bool _hasReadyAsset;
    private bool _offlineActive;
    private bool _disposed;

    public AssetSession(
        IEngineRenderBackend backend,
        IAssetDecoder? decoder,
        ICaptureRig? capture,
        int maxImageSide = DefaultMaxImageSide,
        int offlineWaitTimeoutMs = DefaultOfflineWaitTimeoutMs)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _decoder = decoder;
        _capture = capture;
        _maxImageSide = Math.Max(16, maxImageSide);
        _offlineWaitTimeoutMs = Math.Max(100, offlineWaitTimeoutMs);
    }

    /// <summary>Raised on status transitions only; listeners in UI code must marshal to UI thread.</summary>
    public event Action<string, AssetStatus>? StatusChanged;

    /// <summary>[Query] True when at least one asset texture has been uploaded and bound for rendering.</summary>
    public bool HasReadyAsset => _hasReadyAsset;

    /// <summary>[Query] True while offline deterministic mode owns video-loop decoders.</summary>
    public bool IsOfflineActive => _offlineActive;

    /// <summary>[Query] Non-blocking status lookup for a canonical asset source key.</summary>
    public bool TryGetStatus(string sourceKey, out AssetStatus status)
    {
        if (string.IsNullOrEmpty(sourceKey))
        {
            status = default;
            return false;
        }

        return _statuses.TryGetValue(sourceKey, out status);
    }

    /// <summary>[Query] Thread-safe playback snapshot for a live <c>gen.video_loop</c> key (<c>asset.vid:...</c>).</summary>
    public AudioPlaybackState GetVideoPlaybackState(string sourceKey)
    {
        if (string.IsNullOrEmpty(sourceKey) || _disposed || _offlineActive)
            return new AudioPlaybackState(0, IsPaused: true, HasVideo: false);

        return _audioPlayback.TryGetValue(sourceKey, out VideoPlaybackSnapshot? snapshot)
            ? snapshot.Read()
            : new AudioPlaybackState(0, IsPaused: true, HasVideo: false);
    }

    /// <summary>
    /// [Command] Render-thread frame boundary: reconciles awake decks against active GPU image/video entries,
    /// drains completed async loads, syncs speed/loop parameters, and tears down orphaned or sleeping entries.
    /// Allocates zero heap bytes on steady-state frames with unchanged graphs and no pending transitions.
    /// </summary>
    public void Reconcile((SceneGraph? DeckA, SceneGraph? DeckB) awakeGraphs, Action<string, GpuTextureRef> bindSource)
    {
        ArgumentNullException.ThrowIfNull(bindSource);
        if (_disposed)
            return;

        bool graphChanged = !_hasLastGraphs
            || !ReferenceEquals(awakeGraphs.DeckA, _lastGraphA)
            || !ReferenceEquals(awakeGraphs.DeckB, _lastGraphB);

        if (graphChanged)
        {
            _lastGraphA = awakeGraphs.DeckA;
            _lastGraphB = awakeGraphs.DeckB;
            _hasLastGraphs = true;
            RebuildDesiredList(awakeGraphs);
        }

        if (!graphChanged && !HasPendingWork())
            return;

        ReconcileDesiredEntries(bindSource, offline: false);
        RefreshHasReadyFlag();
    }

    /// <summary>
    /// [Command] Render-thread pre-pass before offline frame 0: ensures all active <c>gen.image</c> assets finish
    /// CPU decode + GPU upload and active <c>gen.video_loop</c> nodes open with <c>offline: true</c>.
    /// </summary>
    public void PrepareOfflineOnRenderThread((SceneGraph? DeckA, SceneGraph? DeckB) awakeGraphs,
        Action<string, GpuTextureRef> bindSource)
    {
        ArgumentNullException.ThrowIfNull(bindSource);
        if (_disposed)
            return;

        _lastGraphA = awakeGraphs.DeckA;
        _lastGraphB = awakeGraphs.DeckB;
        _hasLastGraphs = true;
        RebuildDesiredList(awakeGraphs);

        // Switching into deterministic offline mode requires offline readers instead of live wall-clock readers.
        if (!_offlineActive && _videos.Count > 0)
        {
            _removeScratch.Clear();
            foreach (string key in _videos.Keys)
                _removeScratch.Add(key);

            for (int i = 0; i < _removeScratch.Count; i++)
                ReleaseVideo(_removeScratch[i], bindSource, synchronousTeardown: false);
        }

        _offlineActive = true;
        ReconcileDesiredEntries(bindSource, offline: true);

        // Wait bounded time on render thread for in-flight image decodes and offline video opens so frame 0 renders real content.
        Stopwatch waitWatch = Stopwatch.StartNew();
        while (HasPendingWork() && waitWatch.ElapsedMilliseconds < _offlineWaitTimeoutMs)
        {
            Thread.Sleep(5);
            ReconcileDesiredEntries(bindSource, offline: true);
        }

        ReconcileDesiredEntries(bindSource, offline: true);
        RefreshHasReadyFlag();
    }

    /// <summary>
    /// [Command] Leaves offline deterministic mode on the render thread so live readers reopen cleanly on next frame.
    /// </summary>
    public void ExitOfflineMode(Action<string, GpuTextureRef> bindSource)
    {
        ArgumentNullException.ThrowIfNull(bindSource);
        if (!_offlineActive)
            return;

        _offlineActive = false;
        _removeScratch.Clear();
        foreach (string key in _videos.Keys)
            _removeScratch.Add(key);

        for (int i = 0; i < _removeScratch.Count; i++)
            ReleaseVideo(_removeScratch[i], bindSource, synchronousTeardown: false);

        _hasLastGraphs = false;
        RefreshHasReadyFlag();
    }

    /// <summary>
    /// [Command] Inside active render frame (<c>BeginFrame</c>..<c>EndFrame</c>): pulls the latest video frame for live
    /// <c>gen.video_loop</c> nodes and blits via zero-copy bridge into their GPU RGBA target.
    /// </summary>
    public void PullVideoFrames(Action<string, GpuTextureRef> bindSource)
    {
        if (_disposed || _offlineActive || _videos.Count == 0)
            return;

        foreach ((string key, VideoEntry entry) in _videos)
        {
            if (entry.Source is not { } source || !entry.Target.IsValid)
                continue;

            UpdatePlaybackSnapshot(key, source, entry.LastSpeed);

            if (!source.TryAcquireLatestFrame(out VideoFrame frame))
                continue;

            if (!frame.IsValid)
            {
                source.ReleaseFrame(frame);
                continue;
            }

            entry.HeldFrame = frame;
            entry.HasHeldFrame = true;
            BlitVideoFrame(key, entry, frame, bindSource);
        }
    }

    /// <summary>
    /// [Command] Inside offline render frame: pulls one deterministic frame per active <c>gen.video_loop</c> node,
    /// holding the last decoded frame cleanly once a shorter clip hits EOS.
    /// </summary>
    public void PullOfflineVideoFrames(Action<string, GpuTextureRef> bindSource, ManualResetEventSlim? stopSignal = null)
    {
        if (_disposed || !_offlineActive || _videos.Count == 0)
            return;

        foreach ((string key, VideoEntry entry) in _videos)
        {
            if (entry.Source is not { } source || !entry.Target.IsValid)
                continue;

            bool acquired = source.TryAcquireLatestFrame(out VideoFrame frame);
            for (int spin = 0; !acquired && !source.OfflineCompleted && spin < OfflineFrameSpins; spin++)
            {
                if (stopSignal?.IsSet == true)
                    break;
                Thread.Sleep(1);
                acquired = source.TryAcquireLatestFrame(out frame);
            }

            if (!acquired || !frame.IsValid)
                continue;

            entry.HeldFrame = frame;
            entry.HasHeldFrame = true;
            BlitVideoFrame(key, entry, frame, bindSource);
        }
    }

    /// <summary>
    /// [Command] Called strictly after <see cref="IEngineRenderBackend.EndFrame"/> so acquired D3D11On12 bridge pool
    /// slots stay pinned until GPU submission finishes.
    /// </summary>
    public void ReleasePulledVideoFrames(bool notifyConsumed)
    {
        if (_videos.Count == 0)
            return;

        foreach (VideoEntry entry in _videos.Values)
        {
            if (!entry.HasHeldFrame || entry.Source is null)
                continue;

            entry.Source.ReleaseFrame(entry.HeldFrame);
            entry.HeldFrame = default;
            entry.HasHeldFrame = false;
            if (notifyConsumed)
                entry.Source.NotifyFrameConsumed();
        }
    }

    /// <summary>
    /// [Command] Render-thread shutdown: releases all plane wraps, flushes synchronously, frees GPU textures,
    /// and synchronously tears down every active decoder before the GPU device / capture rig is disposed.
    /// </summary>
    public void DisposeGpuResources(Action<string, GpuTextureRef> bindSource)
    {
        if (_disposed)
            return;

        _disposed = true;
        _removeScratch.Clear();
        foreach (string key in _videos.Keys)
            _removeScratch.Add(key);
        for (int i = 0; i < _removeScratch.Count; i++)
            ReleaseVideo(_removeScratch[i], bindSource, synchronousTeardown: true);

        _removeScratch.Clear();
        foreach (string key in _images.Keys)
            _removeScratch.Add(key);
        for (int i = 0; i < _removeScratch.Count; i++)
            ReleaseImage(_removeScratch[i], bindSource);

        _desired.Clear();
        _activeImageKeys.Clear();
        _activeVideoKeys.Clear();
        _audioPlayback.Clear();
        _hasReadyAsset = false;
    }

    private void RebuildDesiredList((SceneGraph? DeckA, SceneGraph? DeckB) awakeGraphs)
    {
        _desired.Clear();
        _activeImageKeys.Clear();
        _activeVideoKeys.Clear();

        if (awakeGraphs.DeckA is not null)
            CollectFromGraph(awakeGraphs.DeckA, "A");
        if (awakeGraphs.DeckB is not null)
            CollectFromGraph(awakeGraphs.DeckB, "B");
    }

    private void CollectFromGraph(SceneGraph graph, string deckTag)
    {
        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            SceneNode node = nodes[i];
            if (!node.Enabled || node.Kind != NodeKind.Effect)
                continue;

            bool isImage = string.Equals(node.EffectId, "gen.image", StringComparison.Ordinal);
            bool isVideo = !isImage && string.Equals(node.EffectId, "gen.video_loop", StringComparison.Ordinal);
            if (!isImage && !isVideo)
                continue;

            string? rawPath = node.AssetOf(AssetPathKey.PathParamId);
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            string canonical = AssetPathKey.Canonicalize(rawPath);
            string? key = AssetPathKey.ResolveSourceKey(deckTag, node);
            if (canonical.Length == 0 || string.IsNullOrEmpty(key))
                continue;
            if (key.Length == 0)
                continue;

            if (isImage)
            {
                if (_activeImageKeys.Add(key))
                    _desired.Add(new DesiredAsset(IsVideo: false, key, canonical, Speed: 1f, Loop: true));
            }
            else if (_activeVideoKeys.Add(key))
            {
                float speed = ReadFloatParam(node, "speed", 1f);
                bool loop = ReadBoolParam(node, "seekLoop", true);
                _desired.Add(new DesiredAsset(IsVideo: true, key, canonical, speed, loop));
            }
        }
    }

    private void ReconcileDesiredEntries(Action<string, GpuTextureRef> bindSource, bool offline)
    {
        // Release images orphaned by path change, node removal, preset switch, or sleeping deck.
        _removeScratch.Clear();
        foreach (string existing in _images.Keys)
        {
            if (!_activeImageKeys.Contains(existing))
                _removeScratch.Add(existing);
        }
        for (int i = 0; i < _removeScratch.Count; i++)
            ReleaseImage(_removeScratch[i], bindSource);

        // Release videos orphaned or re-pointed to a new file path on the same nodeId.
        _removeScratch.Clear();
        foreach ((string key, VideoEntry entry) in _videos)
        {
            if (!_activeVideoKeys.Contains(key) || DesiredVideoPathChanged(key, entry.CanonicalPath))
                _removeScratch.Add(key);
        }
        for (int i = 0; i < _removeScratch.Count; i++)
            ReleaseVideo(_removeScratch[i], bindSource, synchronousTeardown: false);

        for (int i = 0; i < _desired.Count; i++)
        {
            DesiredAsset asset = _desired[i];
            if (!asset.IsVideo)
                ReconcileImage(asset, bindSource);
            else
                ReconcileVideo(asset, bindSource, offline);
        }
    }

    private bool DesiredVideoPathChanged(string key, string currentPath)
    {
        for (int i = 0; i < _desired.Count; i++)
        {
            DesiredAsset d = _desired[i];
            if (d.IsVideo && string.Equals(d.SourceKey, key, StringComparison.Ordinal))
                return !string.Equals(d.CanonicalPath, currentPath, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private void ReconcileImage(DesiredAsset asset, Action<string, GpuTextureRef> bindSource)
    {
        if (!_images.TryGetValue(asset.SourceKey, out ImageEntry? entry))
        {
            entry = new ImageEntry(asset.CanonicalPath);
            _images[asset.SourceKey] = entry;

            if (_decoder is null)
            {
                PublishStatus(asset.SourceKey, AssetLoadState.Error, "Декодер изображений недоступен");
                bindSource(asset.SourceKey, default);
                return;
            }

            try
            {
                entry.Cts = new CancellationTokenSource();
                PublishStatus(asset.SourceKey, AssetLoadState.Loading, "Загрузка...");
                entry.PendingDecode = _decoder.DecodeImageAsync(asset.CanonicalPath, _maxImageSide, entry.Cts.Token);
            }
            catch (Exception ex)
            {
                DisposeCts(entry);
                PublishStatus(asset.SourceKey, AssetLoadState.Error, ex.Message);
                bindSource(asset.SourceKey, default);
                return;
            }
        }

        if (entry.PendingDecode is { IsCompleted: true } task)
        {
            entry.PendingDecode = null;
            DisposeCts(entry);

            if (task.IsCompletedSuccessfully)
            {
                DecodedImage decoded = task.Result;
                if (decoded.Width > 0 && decoded.Height > 0 && decoded.PremulRgba.Length >= decoded.Width * decoded.Height * 4)
                {
                    GpuTextureRef texture = _backend.CreateTexture(decoded.Width, decoded.Height, TexturePixelFormat.Rgba8);
                    _backend.UploadRgba(texture, decoded.PremulRgba, decoded.Width, decoded.Height);
                    entry.Texture = texture;
                    PublishStatus(asset.SourceKey, AssetLoadState.Ready, $"{decoded.Width}x{decoded.Height}");
                    bindSource(asset.SourceKey, texture);
                }
                else
                {
                    PublishStatus(asset.SourceKey, AssetLoadState.Error, "Пустые пиксели изображения");
                    bindSource(asset.SourceKey, default);
                }
            }
            else
            {
                string message = task.Exception?.GetBaseException().Message ?? "Ошибка загрузки изображения";
                PublishStatus(asset.SourceKey, AssetLoadState.Error, message);
                bindSource(asset.SourceKey, default);
            }
        }
        else if (entry.Texture.IsValid)
        {
            bindSource(asset.SourceKey, entry.Texture);
        }
    }

    private void ReconcileVideo(DesiredAsset asset, Action<string, GpuTextureRef> bindSource, bool offline)
    {
        if (!_videos.TryGetValue(asset.SourceKey, out VideoEntry? entry))
        {
            entry = new VideoEntry(asset.CanonicalPath);
            _videos[asset.SourceKey] = entry;

            if (_capture is null)
            {
                PublishStatus(asset.SourceKey, AssetLoadState.Error, "Декодер видео недоступен");
                bindSource(asset.SourceKey, default);
                return;
            }

            try
            {
                entry.Cts = new CancellationTokenSource();
                PublishStatus(asset.SourceKey, AssetLoadState.Loading, "Открытие видео...");
                entry.PendingOpen = _capture.CreateFileSourceAsync(asset.CanonicalPath, offline, startPaused: false, entry.Cts.Token);
            }
            catch (Exception ex)
            {
                DisposeCts(entry);
                PublishStatus(asset.SourceKey, AssetLoadState.Error, ex.Message);
                bindSource(asset.SourceKey, default);
                return;
            }
        }

        if (entry.PendingOpen is { IsCompleted: true } openTask)
        {
            entry.PendingOpen = null;
            DisposeCts(entry);

            if (openTask.IsCompletedSuccessfully)
            {
                IVideoSource source = openTask.Result;
                int w = Math.Max(16, source.Info.Width > 0 ? source.Info.Width : 1280);
                int h = Math.Max(16, source.Info.Height > 0 ? source.Info.Height : 720);
                entry.Source = source;
                entry.Target = _backend.CreateTexture(w, h, TexturePixelFormat.Rgba8);
                ApplyVideoControls(entry, asset.Speed, asset.Loop, force: true);
                PublishStatus(asset.SourceKey, AssetLoadState.Ready, $"{w}x{h} · {source.Info.Fps:0} fps");
            }
            else
            {
                string message = openTask.Exception?.GetBaseException().Message ?? "Не удалось открыть видео";
                PublishStatus(asset.SourceKey, AssetLoadState.Error, message);
                bindSource(asset.SourceKey, default);
                return;
            }
        }

        if (entry.Source is not null)
        {
            ApplyVideoControls(entry, asset.Speed, asset.Loop, force: false);
            UpdatePlaybackSnapshot(asset.SourceKey, entry.Source, entry.LastSpeed);
            if (entry.HasUploadedFrame && entry.Target.IsValid)
                bindSource(asset.SourceKey, entry.Target);
        }
    }

    private void BlitVideoFrame(string key, VideoEntry entry, in VideoFrame frame, Action<string, GpuTextureRef> bindSource)
    {
        GpuTextureRef wrap = WrapVideoPlane(entry, frame);
        _backend.BlitExternal(wrap, entry.Target);
        entry.HasUploadedFrame = true;
        RefreshHasReadyFlag();
        bindSource(key, entry.Target);
    }

    private GpuTextureRef WrapVideoPlane(VideoEntry entry, in VideoFrame frame)
    {
        GpuTextureRef plane = frame.Texture;
        GpuTextureRef wrapped = _backend.CreateExternalTexture(frame.NativeHandle, plane.Width, plane.Height, plane.Format);
        for (int i = 0; i < entry.PlaneWraps.Count; i++)
        {
            if (entry.PlaneWraps[i].SlotId == wrapped.SlotId)
                return wrapped;
        }

        entry.PlaneWraps.Add(wrapped);
        return wrapped;
    }

    private void ReleaseImage(string key, Action<string, GpuTextureRef> bindSource)
    {
        if (!_images.Remove(key, out ImageEntry? entry))
            return;

        entry.Cts?.Cancel();
        if (entry.PendingDecode is { IsCompleted: false } inFlight)
            _ = inFlight.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        DisposeCts(entry);

        if (entry.Texture.IsValid)
        {
            _backend.ReleaseTexture(entry.Texture);
            entry.Texture = default;
        }

        bindSource(key, default);
        _statuses.TryRemove(key, out _);
    }

    private void ReleaseVideo(string key, Action<string, GpuTextureRef> bindSource, bool synchronousTeardown)
    {
        if (!_videos.Remove(key, out VideoEntry? entry))
            return;

        entry.Cts?.Cancel();
        Task<IVideoSource>? pending = entry.PendingOpen;
        entry.PendingOpen = null;
        if (pending is not null)
        {
            if (synchronousTeardown)
            {
                try
                {
                    IVideoSource opened = pending.GetAwaiter().GetResult();
                    DisposeSourceSafe(opened);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[assets] orphaned open settled during shutdown: {ex.Message}");
                }
            }
            else if (pending.IsCompletedSuccessfully)
            {
                DispatchReleaseSource(pending.Result);
            }
            else if (!pending.IsCompleted)
            {
                _ = pending.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully)
                        DispatchReleaseSource(t.Result);
                    else
                        _ = t.Exception;
                }, TaskScheduler.Default);
            }
        }
        DisposeCts(entry);

        if (entry.HasHeldFrame && entry.Source is not null)
        {
            entry.Source.ReleaseFrame(entry.HeldFrame);
            entry.HeldFrame = default;
            entry.HasHeldFrame = false;
        }

        ClearPlaybackSnapshot(key);
        bindSource(key, default);

        // Spec §4 & Track 3 safeguard: unwrap cached plane refs and drain GPU commands BEFORE releasing D3D11On12 bridge.
        for (int i = 0; i < entry.PlaneWraps.Count; i++)
            _backend.ReleaseExternalTexture(entry.PlaneWraps[i]);
        entry.PlaneWraps.Clear();

        if (entry.Target.IsValid || entry.Source is not null)
            _backend.FlushSynchronous();

        if (entry.Target.IsValid)
        {
            _backend.ReleaseTexture(entry.Target);
            entry.Target = default;
        }

        if (entry.Source is { } source)
        {
            entry.Source = null;
            if (synchronousTeardown)
                DisposeSourceSafe(source);
            else
                DispatchReleaseSource(source);
        }

        _statuses.TryRemove(key, out _);
    }

    private void DispatchReleaseSource(IVideoSource source)
        => _ = Task.Run(() => DisposeSourceSafe(source));

    private void DisposeSourceSafe(IVideoSource source)
    {
        try
        {
            if (_capture is not null)
                _capture.ReleaseFileSource(source);
            else
                source.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[assets] video source release failed: {ex.Message}");
        }
    }

    private static void ApplyVideoControls(VideoEntry entry, float speed, bool loop, bool force)
    {
        if (entry.Source is not IVideoLoopControl control)
            return;

        if (force || loop != entry.LastLoop)
        {
            control.SetLoop(loop);
            entry.LastLoop = loop;
        }

        float clampedSpeed = Math.Clamp(float.IsFinite(speed) ? speed : 0f, 0f, 8f);
        if (force || MathF.Abs(clampedSpeed - entry.LastSpeed) > 0.001f)
        {
            control.SetPlaybackSpeed(clampedSpeed);
            entry.LastSpeed = clampedSpeed;
        }
    }

    private bool HasPendingWork()
    {
        foreach (ImageEntry image in _images.Values)
        {
            if (image.PendingDecode is not null)
                return true;
        }

        foreach (VideoEntry video in _videos.Values)
        {
            if (video.PendingOpen is not null)
                return true;
        }

        return false;
    }

    private void RefreshHasReadyFlag()
    {
        bool ready = false;
        foreach (ImageEntry image in _images.Values)
        {
            if (image.Texture.IsValid)
            {
                ready = true;
                break;
            }
        }

        if (!ready)
        {
            foreach (VideoEntry video in _videos.Values)
            {
                if (video.HasUploadedFrame && video.Target.IsValid)
                {
                    ready = true;
                    break;
                }
            }
        }

        _hasReadyAsset = ready;
    }

    private void PublishStatus(string key, AssetLoadState state, string message)
    {
        AssetStatus next = new(state, message);
        if (_statuses.TryGetValue(key, out AssetStatus current) && current == next)
            return;

        _statuses[key] = next;
        StatusChanged?.Invoke(key, next);
    }

    private static float ReadFloatParam(SceneNode node, string paramId, float fallback)
    {
        if (node.Params is null || !node.Params.TryGetValue(paramId, out Plugin.Contract.ParamValue value))
            return fallback;
        return float.IsFinite(value.X) ? value.X : fallback;
    }

    private static bool ReadBoolParam(SceneNode node, string paramId, bool fallback)
    {
        if (node.Params is null || !node.Params.TryGetValue(paramId, out Plugin.Contract.ParamValue value))
            return fallback;
        return value.X >= 0.5f;
    }

    private static void DisposeCts(ImageEntry entry)
    {
        entry.Cts?.Dispose();
        entry.Cts = null;
    }

    private static void DisposeCts(VideoEntry entry)
    {
        entry.Cts?.Dispose();
        entry.Cts = null;
    }

    private readonly record struct DesiredAsset(bool IsVideo, string SourceKey, string CanonicalPath, float Speed, bool Loop);

    private sealed class ImageEntry(string canonicalPath)
    {
        public string CanonicalPath { get; } = canonicalPath;
        public CancellationTokenSource? Cts { get; set; }
        public Task<DecodedImage>? PendingDecode { get; set; }
        public GpuTextureRef Texture { get; set; }
    }

    private sealed class VideoEntry(string canonicalPath)
    {
        public string CanonicalPath { get; } = canonicalPath;
        public CancellationTokenSource? Cts { get; set; }
        public Task<IVideoSource>? PendingOpen { get; set; }
        public IVideoSource? Source { get; set; }
        public GpuTextureRef Target { get; set; }
        public List<GpuTextureRef> PlaneWraps { get; } = new(4);
        public VideoFrame HeldFrame { get; set; }
        public bool HasHeldFrame { get; set; }
        public bool HasUploadedFrame { get; set; }
        public bool LastLoop { get; set; } = true;
        public float LastSpeed { get; set; } = 1f;
    }

    private void UpdatePlaybackSnapshot(string key, IVideoSource source, float speed)
    {
        if (source is not IMediaPlayback playback)
            return;

        VideoPlaybackSnapshot holder = _audioPlayback.GetOrAdd(key, static _ => new VideoPlaybackSnapshot());
        holder.Write(playback.PositionSeconds, playback.IsPaused, hasVideo: true, speed);
    }

    private void ClearPlaybackSnapshot(string key)
    {
        if (_audioPlayback.TryRemove(key, out VideoPlaybackSnapshot? holder))
            holder.Clear();
    }

    private sealed class VideoPlaybackSnapshot
    {
        private readonly object _gate = new();
        private double _positionSeconds;
        private bool _isPaused = true;
        private bool _hasVideo;
        private float _speed = 1f;

        public void Write(double positionSeconds, bool isPaused, bool hasVideo, float speed)
        {
            lock (_gate)
            {
                _positionSeconds = positionSeconds;
                _isPaused = isPaused;
                _hasVideo = hasVideo;
                _speed = speed;
            }
        }

        public void Clear() => Write(0, isPaused: true, hasVideo: false, speed: 1f);

        public AudioPlaybackState Read()
        {
            lock (_gate)
                return new AudioPlaybackState(_positionSeconds, _isPaused, _hasVideo, _speed);
        }
    }
}
