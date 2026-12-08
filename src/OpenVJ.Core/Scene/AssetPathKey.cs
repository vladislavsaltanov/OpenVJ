using System.Collections.Concurrent;
using System.Security;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Pure key builder and path canonicalizer for generator asset bindings (<c>gen.image</c>, <c>gen.video_loop</c>).
/// Shared by <see cref="GraphScheduler"/> and the shell's asset session so source keys match byte-for-byte with
/// zero per-frame allocation and zero exceptions on malformed preset paths.
/// </summary>
public static class AssetPathKey
{
    public const string ImageEffectId = "gen.image";
    public const string VideoLoopEffectId = "gen.video_loop";
    public const string PathParamId = "path";

    // Fully-qualified paths canonicalize deterministically (no current-directory dependence), and the
    // reconciles call this every frame with the same few asset paths — memoize those. Relative paths
    // stay uncached: their meaning follows the process directory.
    private static readonly ConcurrentDictionary<string, string> CanonicalCache = new(StringComparer.Ordinal);

    /// <summary>
    /// [Query] Canonicalizes a raw file path safely without throwing on malformed preset strings.
    /// </summary>
    public static string Canonicalize(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        string trimmed = rawPath.Trim();
        if (Path.IsPathFullyQualified(trimmed))
        {
            if (CanonicalCache.Count > 4096)
                CanonicalCache.Clear();
            return CanonicalCache.GetOrAdd(trimmed, static path => FullPathOrFallback(path));
        }

        return FullPathOrFallback(trimmed);
    }

    private static string FullPathOrFallback(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or SecurityException)
        {
            return path;
        }
    }

    /// <summary>[Query] Shared source key for immutable decoded image textures.</summary>
    public static string ImageSourceKey(string canonicalPath) => "asset.img:" + canonicalPath;

    /// <summary>[Query] Deck- and node-scoped source key for independent video loop instances.</summary>
    public static string VideoLoopSourceKey(string deckTag, string instanceId, string canonicalPath)
        => $"asset.vid:{deckTag}:{instanceId}:{canonicalPath}";

    /// <summary>
    /// [Query] Precomputes the <see cref="ISourceFrameProvider"/> lookup key for a node's asset binding, or null
    /// when the node binds no file path.
    /// </summary>
    public static string? ResolveSourceKey(string deckTag, SceneNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        string? rawPath = node.AssetOf(PathParamId);
        if (rawPath is null)
            return null;

        string canonical = Canonicalize(rawPath);
        if (canonical.Length == 0)
            return null;

        if (string.Equals(node.EffectId, ImageEffectId, StringComparison.Ordinal))
            return ImageSourceKey(canonical);

        if (string.Equals(node.EffectId, VideoLoopEffectId, StringComparison.Ordinal))
            return VideoLoopSourceKey(deckTag, node.InstanceId, canonical);

        return null;
    }
}
