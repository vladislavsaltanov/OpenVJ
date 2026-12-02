using System.Security.Cryptography;
using OpenVJ.Core.Inference;
using Xunit;

namespace OpenVJ.Tests.Inference;

public sealed class MaskModelLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openvj-locator-{Guid.NewGuid():N}");

    public MaskModelLocatorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Resolve_AcceptsVerifiedUserCacheWeights_AndFallsBackWhenCorrupt()
    {
        string baseDir = Path.Combine(_root, "app");
        string cacheDir = Path.Combine(_root, "cache");
        Directory.CreateDirectory(Path.Combine(baseDir, "models"));
        Directory.CreateDirectory(cacheDir);

        byte[] dummyWeights = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(dummyWeights));
        string cacheFile = Path.Combine(cacheDir, "rvm_mobilenetv3_fp32.onnx");
        File.WriteAllBytes(cacheFile, dummyWeights);

        string standInFile = Path.Combine(baseDir, "models", "segmentation_standin.onnx");
        File.WriteAllBytes(standInFile, [42, 43]);

        File.WriteAllText(Path.Combine(baseDir, "models", "models.manifest.json"),
            $$"""
            {
              "schema": "openvj.models/1",
              "mask": {
                "id": "rvm_mobilenetv3_fp32",
                "contract": "rvm",
                "file": "rvm_mobilenetv3_fp32.onnx",
                "inputSize": 256,
                "downsampleRatio": 1.0,
                "license": "GPL-3.0",
                "byteSize": {{dummyWeights.Length}},
                "sha256": "{{sha256}}"
              },
              "fallbackStandin": {
                "id": "segmentation_standin",
                "contract": "single_mask",
                "file": "segmentation_standin.onnx",
                "inputSize": 256
              }
            }
            """);

        ResolvedMaskModel? verified = MaskModelLocator.Resolve(baseDir, cacheDir, customOverridePath: string.Empty);
        Assert.NotNull(verified);
        Assert.False(verified!.IsStandIn);
        Assert.Equal("rvm_mobilenetv3_fp32", verified.ModelId);
        Assert.Equal("rvm", verified.Contract);

        // Corrupt bytes must fail SHA-256 and degrade gracefully to stand-in.
        dummyWeights[0] ^= 0xFF;
        File.WriteAllBytes(cacheFile, dummyWeights);
        List<string> warnings = [];

        ResolvedMaskModel? degraded = MaskModelLocator.Resolve(baseDir, cacheDir, customOverridePath: string.Empty,
            logWarning: warnings.Add);
        Assert.NotNull(degraded);
        Assert.True(degraded!.IsStandIn);
        Assert.Equal(standInFile, degraded.ModelPath);
        Assert.Contains(warnings, w => w.Contains("checksum mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Resolve_AllowsCustomOverrideWithExplicitWarning_AndReturnsNullWhenNothingExists()
    {
        string baseDir = Path.Combine(_root, "empty-app");
        string cacheDir = Path.Combine(_root, "empty-cache");
        string custom = Path.Combine(_root, "custom_model.onnx");
        File.WriteAllBytes(custom, [9, 8, 7]);

        List<string> warnings = [];
        ResolvedMaskModel? over = MaskModelLocator.Resolve(baseDir, cacheDir, custom, warnings.Add);
        Assert.NotNull(over);
        Assert.True(over!.IsCustomOverride);
        Assert.Equal(custom, over.ModelPath);
        Assert.Contains(warnings, w => w.Contains("without manifest SHA-256 verification", StringComparison.OrdinalIgnoreCase));

        Assert.Null(MaskModelLocator.Resolve(baseDir, cacheDir, customOverridePath: string.Empty));
    }
}
