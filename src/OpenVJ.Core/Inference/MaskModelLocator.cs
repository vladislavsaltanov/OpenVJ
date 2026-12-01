using System.Security.Cryptography;

namespace OpenVJ.Core.Inference;

/// <summary>Resolved mask model candidate selected by <see cref="MaskModelLocator"/>.</summary>
public sealed record ResolvedMaskModel(
    string ModelPath,
    string ModelId,
    string Contract,
    int InputSize,
    float DownsampleRatio,
    bool IsStandIn,
    bool IsCustomOverride,
    string StatusLabel,
    string? Warning = null);

/// <summary>
/// Resolves mask ONNX weights cleanly without committing heavy GPL-3.0 binaries to git:
/// 1) <c>OPENVJ_MASK_MODEL</c> custom override (allowed with explicit warning, no manifest SHA-256 enforcement),
/// 2) manifest-verified weights in app <c>models/</c> or <c>%LocalAppData%/OpenVJ/models/</c>,
/// 3) graceful degradation to <c>segmentation_standin.onnx</c> or null.
/// </summary>
public static class MaskModelLocator
{
    public const string CustomModelEnvVar = "OPENVJ_MASK_MODEL";
    public const string ManifestRelativePath = "models/models.manifest.json";
    public const string DefaultStandInRelativePath = "models/segmentation_standin.onnx";

    public static string DefaultUserCacheDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenVJ", "models");

    /// <summary>[Query] Resolves the best available verified mask model or stand-in fallback.</summary>
    public static ResolvedMaskModel? Resolve(
        string? baseDirectory = null,
        string? userCacheDirectory = null,
        string? customOverridePath = null,
        Action<string>? logWarning = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        string cacheDir = string.IsNullOrWhiteSpace(userCacheDirectory) ? DefaultUserCacheDirectory : userCacheDirectory;
        string? overridePath = customOverridePath ?? Environment.GetEnvironmentVariable(CustomModelEnvVar);

        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string trimmed = overridePath.Trim();
            if (File.Exists(trimmed))
            {
                string warning = $"[mask] using custom {CustomModelEnvVar} without manifest SHA-256 verification: {trimmed}";
                logWarning?.Invoke(warning);
                string fileName = Path.GetFileName(trimmed);
                return new ResolvedMaskModel(
                    trimmed,
                    $"custom:{fileName}",
                    "auto",
                    256,
                    1.0f,
                    IsStandIn: false,
                    IsCustomOverride: true,
                    StatusLabel: $"Custom ({fileName})",
                    Warning: warning);
            }

            logWarning?.Invoke($"[mask] {CustomModelEnvVar} file not found: {trimmed}");
        }

        string manifestPath = Path.Combine(baseDir, ManifestRelativePath);
        if (MaskModelManifest.TryLoad(manifestPath, out MaskModelManifest? manifest) && manifest is not null)
        {
            MaskModelEntry primary = manifest.Mask;
            string[] candidates =
            [
                Path.Combine(baseDir, "models", primary.File),
                Path.Combine(cacheDir, primary.File),
            ];

            for (int i = 0; i < candidates.Length; i++)
            {
                string candidate = candidates[i];
                if (!File.Exists(candidate))
                    continue;

                if (VerifyChecksum(candidate, primary.ByteSize, primary.Sha256, logWarning))
                {
                    return new ResolvedMaskModel(
                        candidate,
                        primary.Id,
                        primary.Contract,
                        primary.InputSize,
                        primary.DownsampleRatio,
                        IsStandIn: false,
                        IsCustomOverride: false,
                        StatusLabel: "RVM MobileNetV3");
                }
            }

            if (manifest.FallbackStandin is { } standIn)
            {
                string standInPath = Path.Combine(baseDir, "models", standIn.File);
                if (File.Exists(standInPath))
                {
                    return new ResolvedMaskModel(
                        standInPath,
                        standIn.Id,
                        standIn.Contract,
                        standIn.InputSize,
                        1.0f,
                        IsStandIn: true,
                        IsCustomOverride: false,
                        StatusLabel: "Stand-in (установите RVM)");
                }
            }
        }

        string defaultStandIn = Path.Combine(baseDir, DefaultStandInRelativePath);
        if (File.Exists(defaultStandIn))
        {
            return new ResolvedMaskModel(
                defaultStandIn,
                "segmentation_standin",
                "single_mask",
                256,
                1.0f,
                IsStandIn: true,
                IsCustomOverride: false,
                StatusLabel: "Stand-in");
        }

        return null;
    }

    /// <summary>[Query] Streams <paramref name="filePath"/> and verifies exact byte length and lowercase SHA-256 hex digest.</summary>
    public static bool VerifyChecksum(string filePath, long expectedByteSize, string expectedSha256Hex,
        Action<string>? logWarning = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || expectedByteSize <= 0 || string.IsNullOrWhiteSpace(expectedSha256Hex))
            return false;

        try
        {
            FileInfo info = new(filePath);
            if (!info.Exists || info.Length != expectedByteSize)
            {
                logWarning?.Invoke($"[mask] size mismatch for '{filePath}': expected {expectedByteSize}, got {(info.Exists ? info.Length : 0)}.");
                return false;
            }

            using FileStream stream = File.OpenRead(filePath);
            byte[] digest = SHA256.HashData(stream);
            string actualHex = Convert.ToHexStringLower(digest);
            if (!string.Equals(actualHex, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                logWarning?.Invoke($"[mask] checksum mismatch for '{filePath}': expected {expectedSha256Hex}, got {actualHex}.");
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logWarning?.Invoke($"[mask] failed reading model '{filePath}': {ex.Message}");
            return false;
        }
    }
}
