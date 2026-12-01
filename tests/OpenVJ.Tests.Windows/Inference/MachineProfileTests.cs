using OpenVJ.Inference;
using Xunit;

namespace OpenVJ.Tests.Inference;

/// <summary>
/// Machine-profile cache checks (step-4 §4): in production the file sits next to the executable, so every test
/// passes its own temp path — the suite never reads or writes the test host's own folder.
/// </summary>
public sealed class MachineProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openvj-machine-profile", Guid.NewGuid().ToString("N"));

    private string ProfilePath => Path.Combine(_root, MachineProfile.FileName);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsTheChoice()
    {
        MachineProfile saved = new(MachineProfile.DmlProvider, 0.57);

        Assert.True(saved.TrySave(ProfilePath)); // also creates the missing folder

        string json = File.ReadAllText(ProfilePath);
        Assert.Equal("openvj.machine.json", Path.GetFileName(ProfilePath));
        Assert.Contains("\"maskProvider\"", json);
        Assert.Contains("\"measuredMs\"", json);
        Assert.Contains("\"modelId\"", json);

        Assert.True(MachineProfile.TryLoad(ProfilePath, out MachineProfile loaded));
        Assert.Equal(MachineProfile.DmlProvider, loaded.MaskProvider);
        Assert.Equal(0.57, loaded.MeasuredMs, 6);
        Assert.Equal(MachineProfile.DefaultModelId, loaded.ModelId);
        Assert.True(MachineProfile.TryLoad(ProfilePath, MachineProfile.DefaultModelId, out _));
        Assert.False(MachineProfile.TryLoad(ProfilePath, "other_model", out _));
    }

    [Fact]
    public void LegacyJsonWithoutModelId_FallsBackToBenchmarking()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(ProfilePath, """{ "maskProvider": "DmlExecutionProvider", "measuredMs": 1.2 }""");

        Assert.False(MachineProfile.TryLoad(ProfilePath, out _));
    }

    [Fact]
    public void UnknownProvider_FallsBackToBenchmarking()
    {
        // A cached CPU choice must be accepted as readily as DirectML, or it would re-race on every start.
        Assert.True(MachineProfile.IsSupportedProvider(MachineProfile.CpuProvider));

        Directory.CreateDirectory(_root);
        File.WriteAllText(ProfilePath, """{ "maskProvider": "CUDAExecutionProvider", "measuredMs": 1.5 }""");

        Assert.False(MachineProfile.TryLoad(ProfilePath, out _));
    }

    [Fact]
    public void CorruptJson_IsNotFatal()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(ProfilePath, "{ not json");

        Assert.False(MachineProfile.TryLoad(ProfilePath, out _));
    }

    [Fact]
    public void MissingFile_FallsBackToBenchmarking()
        => Assert.False(MachineProfile.TryLoad(ProfilePath, out _));
}
