using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>Capture origin for an OS-backed audio source or extractor node.</summary>
public enum AudioSourceMode
{
    FromNode = 0,
    Loopback = 1,
    Process = 2,
    Capture = 3,
    /// <summary>Use the wired spectrum input when present, otherwise the default OS loopback stream.</summary>
    Auto = 4,
}

/// <summary>
/// Pure key builder and resolver for per-stream audio reactivity (Functional Core). Precomputes deterministic
/// stream keys at scene compile / reconciliation time so frame-path lookups allocate zero bytes.
/// </summary>
public static class AudioStreamKey
{
    /// <summary>Asset dictionary key on <see cref="SceneNode.Assets"/> storing the selected device id or process exe name.</summary>
    public const string TargetAssetKey = "audioTarget";

    /// <summary>Asset dictionary key on <see cref="SceneNode.Assets"/> storing per-node local viewport mute (<c>"1"</c>).</summary>
    public const string ViewportMuteAssetKey = "viewportMute";

    /// <summary>[Query] True when <paramref name="node"/> is muted locally for app speaker monitoring.</summary>
    public static bool IsViewportMuted(SceneNode node)
        => node.Assets is not null
           && node.Assets.TryGetValue(ViewportMuteAssetKey, out string? flag)
           && (string.Equals(flag, "1", StringComparison.Ordinal)
               || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase));

    /// <summary>Fallback OS render loopback stream for default <c>ctrl.audio_in</c> nodes and legacy presets.</summary>
    public const string DefaultLoopback = "os.loopback:default";

    /// <summary>Default OS audio capture endpoint key when <c>Capture</c> mode has no explicit device selected.</summary>
    public const string DefaultCapture = "os.capture:default";

    /// <summary>[Query] Canonical stream key for a render loopback endpoint (or default render endpoint when empty).</summary>
    public static string ForLoopback(string? deviceId)
        => string.IsNullOrWhiteSpace(deviceId) ? DefaultLoopback : "os.loopback:" + deviceId.Trim();

    /// <summary>[Query] Canonical stream key for a WASAPI capture endpoint (mic, webcam mic, line-in).</summary>
    public static string ForCapture(string? deviceId)
        => string.IsNullOrWhiteSpace(deviceId) ? DefaultCapture : "os.capture:" + deviceId.Trim();

    /// <summary>[Query] Canonical stream key for Windows process loopback, normalized to lowercase exe name (e.g. <c>chrome.exe</c>).</summary>
    public static string ForProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return string.Empty;

        string trimmed = processName.Trim();
        string fileName = Path.GetFileName(trimmed);
        return fileName.Length == 0 ? string.Empty : "os.process:" + fileName.ToLowerInvariant();
    }

    /// <summary>[Query] Canonical stream key for a <c>src.file:&lt;path&gt;</c> video node.</summary>
    public static string ForVideoFile(string? path)
    {
        string canonical = AssetPathKey.Canonicalize(path);
        return canonical.Length == 0 ? string.Empty : "src.file:" + canonical;
    }

    /// <summary>[Query] Canonical stream key for a <c>gen.video_loop</c> node on <paramref name="deckTag"/>.</summary>
    public static string ForVideoLoop(string deckTag, string instanceId, string? path)
    {
        string canonical = AssetPathKey.Canonicalize(path);
        if (canonical.Length == 0 || string.IsNullOrEmpty(instanceId))
            return string.Empty;

        string tag = string.IsNullOrEmpty(deckTag) ? "A" : deckTag;
        return $"src.loop:{tag}:{instanceId}:{canonical}";
    }

    /// <summary>[Query] Canonical stream key for a standalone <c>ctrl.audio_file</c> import node on a deck.</summary>
    public static string ForAudioFile(string deckTag, string instanceId, string? path)
    {
        string canonical = AssetPathKey.Canonicalize(path);
        if (canonical.Length == 0 || string.IsNullOrEmpty(instanceId))
            return string.Empty;

        string tag = string.IsNullOrEmpty(deckTag) ? "A" : deckTag;
        return $"audio.file:{tag}:{instanceId}:{canonical}";
    }

    /// <summary>[Query] Canonical stream key for a camera capture node (<c>src.camera.*</c>).</summary>
    public static string ForCamera(string effectId, string? linkedCaptureDeviceId = null)
    {
        if (!string.IsNullOrWhiteSpace(linkedCaptureDeviceId))
            return ForCapture(linkedCaptureDeviceId);

        return string.IsNullOrWhiteSpace(effectId) ? string.Empty : "src.cam:" + effectId.Trim();
    }

    /// <summary>[Query] Resolves the <see cref="AudioSourceMode"/> configured on <paramref name="node"/>.</summary>
    public static AudioSourceMode ResolveMode(SceneNode node, float? evaluatedParam = null)
    {
        ArgumentNullException.ThrowIfNull(node);

        float raw = evaluatedParam ?? (node.Params.TryGetValue("sourceMode", out ParamValue stored) ? stored.X : float.NaN);
        int idx = float.IsFinite(raw) ? (int)MathF.Round(raw) : 0;

        if (string.Equals(node.EffectId, ControlNodeCatalog.AudioInId, StringComparison.Ordinal))
        {
            return idx switch
            {
                1 => AudioSourceMode.Process,
                2 => AudioSourceMode.Capture,
                _ => AudioSourceMode.Loopback,
            };
        }

        if (string.Equals(node.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal)
            || string.Equals(node.EffectId, ControlNodeCatalog.AudioReactId, StringComparison.Ordinal))
        {
            return idx switch
            {
                1 => AudioSourceMode.Loopback,
                2 => AudioSourceMode.Process,
                3 => AudioSourceMode.Capture,
                _ => AudioSourceMode.FromNode,
            };
        }

        if (string.Equals(node.EffectId, ControlNodeCatalog.BeatReactId, StringComparison.Ordinal))
        {
            return idx switch
            {
                1 => AudioSourceMode.Loopback,
                2 => AudioSourceMode.Process,
                3 => AudioSourceMode.Capture,
                4 => AudioSourceMode.FromNode,
                _ => AudioSourceMode.Auto,
            };
        }

        return AudioSourceMode.FromNode;
    }

    /// <summary>
    /// [Query] Resolves the own stream key produced by <paramref name="node"/> (for <c>Source</c>,
    /// <c>gen.video_loop</c>, <c>ctrl.audio_in</c>, or OS-mode <c>ctrl.audio_extract</c>). Returns empty when
    /// the node waits on an upstream wire or has no target configured yet.
    /// </summary>
    public static string ResolveOwnStreamKey(string deckTag, SceneNode node, float? evaluatedSourceMode = null)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.Kind == NodeKind.Source)
        {
            if (node.EffectId.StartsWith("src.file:", StringComparison.OrdinalIgnoreCase))
                return ForVideoFile(node.EffectId["src.file:".Length..]);

            return ForCamera(node.EffectId, node.AssetOf(TargetAssetKey));
        }

        if (node.Kind == NodeKind.Effect
            && string.Equals(node.EffectId, AssetPathKey.VideoLoopEffectId, StringComparison.Ordinal))
        {
            return ForVideoLoop(deckTag, node.InstanceId, node.AssetOf(AssetPathKey.PathParamId));
        }

        if (string.Equals(node.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
            return ForAudioFile(deckTag, node.InstanceId, node.AssetOf(AssetPathKey.PathParamId));

        if (string.Equals(node.EffectId, ControlNodeCatalog.AudioInId, StringComparison.Ordinal)
            || string.Equals(node.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal)
            || string.Equals(node.EffectId, ControlNodeCatalog.AudioReactId, StringComparison.Ordinal)
            || string.Equals(node.EffectId, ControlNodeCatalog.BeatReactId, StringComparison.Ordinal))
        {
            AudioSourceMode mode = ResolveMode(node, evaluatedSourceMode);
            string? target = node.AssetOf(TargetAssetKey);
            return mode switch
            {
                AudioSourceMode.Auto => ForLoopback(target),
                AudioSourceMode.Loopback => ForLoopback(target),
                AudioSourceMode.Process => ForProcess(target),
                AudioSourceMode.Capture => ForCapture(target),
                _ => string.Empty, // FromNode inherits upstream producer's StreamKey during compilation
            };
        }

        return string.Empty;
    }
}
