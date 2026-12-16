using OpenVJ.Desktop;
using OpenVJ.Desktop.Ui;
using OpenVJ.Platform.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

public sealed class RenderAdapterSettingsTests
{
    private static readonly RenderAdapterInfo Amd = new(
        new RenderAdapterIdentity(0x1002, 0x164E, 0, 0, "AMD Radeon(TM) Graphics", 0),
        "AMD Radeon(TM) Graphics", 2UL * 1024 * 1024 * 1024, HasAttachedOutput: true, DxgiIndex: 0);

    private static readonly RenderAdapterInfo Nvidia = new(
        new RenderAdapterIdentity(0x10DE, 0x2504, 0, 0, "NVIDIA GeForce RTX 3060 Ti", 0),
        "NVIDIA GeForce RTX 3060 Ti", 8UL * 1024 * 1024 * 1024, HasAttachedOutput: false, DxgiIndex: 1);

    private static RenderAdapterInfo[] Both => [Amd, Nvidia];

    [Fact]
    public void SettingsStore_RoundTripsTheAdapterIdentity()
    {
        string path = Path.Combine(Path.GetTempPath(), $"openvj-settings-{Guid.NewGuid():N}.json");
        try
        {
            AppSettingsStore.Save(new AppSettings { RenderAdapter = Nvidia.Identity }, path);

            AppSettings loaded = AppSettingsStore.Load(path);

            Assert.Equal(Nvidia.Identity, loaded.RenderAdapter);
            Assert.Contains("10DE:2504", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SettingsStore_MissingOrCorruptFileDegradesToAuto()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"openvj-settings-{Guid.NewGuid():N}.json");
        Assert.Null(AppSettingsStore.Load(missing).RenderAdapter);

        string corrupt = Path.Combine(Path.GetTempPath(), $"openvj-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(corrupt, "{not json");
        try
        {
            Assert.Null(AppSettingsStore.Load(corrupt).RenderAdapter);
        }
        finally
        {
            File.Delete(corrupt);
        }
    }

    [Fact]
    public void ShellContext_SavedPreferenceIsSelectedWithoutRestartNote()
    {
        ShellViewModel shell = new();
        shell.SetRenderAdapterContext(Both, Nvidia.Identity, fallbackWarning: null);

        Assert.Equal(3, shell.RenderAdapterOptions.Count);
        Assert.Contains("первый доступный", shell.RenderAdapterOptions[0], StringComparison.Ordinal);
        Assert.Equal(2, shell.SelectedRenderAdapterIndex);
        Assert.False(shell.RenderAdapterRestartVisible);
        Assert.False(shell.RenderAdapterWarningVisible);
        Assert.Equal(Nvidia.Identity, shell.RenderAdapterIdentityAt(2));
        Assert.Null(shell.RenderAdapterIdentityAt(0));
    }

    [Fact]
    public void ShellContext_MissingSavedAdapterFallsBackToAutoWithWarning()
    {
        RenderAdapterIdentity gone = new(0x8086, 0x9A49, 0, 0, "Intel UHD", 0);
        ShellViewModel shell = new();
        shell.SetRenderAdapterContext(Both, gone, fallbackWarning: "Сохранённый GPU-адаптер не найден.");

        Assert.Equal(0, shell.SelectedRenderAdapterIndex);
        Assert.True(shell.RenderAdapterWarningVisible);
        Assert.Contains("не найден", shell.RenderAdapterWarning!, StringComparison.Ordinal);
        Assert.False(shell.RenderAdapterRestartVisible);
    }

    [Fact]
    public void ShellSelection_ChangeShowsRestartNoteAndFiresCallbackOnce()
    {
        ShellViewModel shell = new();
        shell.SetRenderAdapterContext(Both, savedPreference: null, fallbackWarning: null);
        int? changedTo = null;
        shell.RenderAdapterChanged = index => changedTo = index;

        shell.SelectedRenderAdapterIndex = 2;

        Assert.Equal(2, changedTo);
        Assert.True(shell.RenderAdapterRestartVisible);

        shell.SelectedRenderAdapterIndex = 0;
        Assert.False(shell.RenderAdapterRestartVisible);
    }

    [Fact]
    public void SettingsStore_RoundTripsPreviewThrottleChoice()
    {
        string path = Path.Combine(Path.GetTempPath(), $"openvj-settings-{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(AppSettingsStore.Load(path).ThrottlePreviewOnRecord);
            AppSettingsStore.Save(new AppSettings { ThrottlePreviewOnRecord = true }, path);
            Assert.True(AppSettingsStore.Load(path).ThrottlePreviewOnRecord);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ShellThrottleToggle_SeedsWithoutCallbackAndFiresOnChange()
    {
        ShellViewModel shell = new();
        shell.ThrottlePreviewOnRecord = true;
        bool? observed = null;
        shell.ThrottlePreviewOnRecordChanged = enabled => observed = enabled;

        Assert.True(shell.ThrottlePreviewOnRecord);
        shell.ThrottlePreviewOnRecord = false;
        Assert.False(shell.ThrottlePreviewOnRecord);
        Assert.Equal(false, observed);
    }

    [Fact]
    public void SettingsStore_RoundTripsAutosaveSettings()
    {
        string path = Path.Combine(Path.GetTempPath(), $"openvj-settings-{Guid.NewGuid():N}.json");
        try
        {
            AppSettingsStore.Save(new AppSettings { AutosaveMinutes = 3, AutosaveMode = "appdata" }, path);

            AppSettings loaded = AppSettingsStore.Load(path);

            Assert.Equal(3, loaded.AutosaveMinutes);
            Assert.Equal("appdata", loaded.AutosaveMode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SettingsStore_AutosaveDefaultsAndInvalidValuesDegrade()
    {
        string path = Path.Combine(Path.GetTempPath(), $"openvj-settings-{Guid.NewGuid():N}.json");
        Assert.Equal(5, AppSettingsStore.Load(path).AutosaveMinutes);
        Assert.Equal("separate", AppSettingsStore.Load(path).AutosaveMode);

        File.WriteAllText(path, """{"autosaveMinutes": 999, "autosaveMode": "bogus"}""");
        try
        {
            AppSettings loaded = AppSettingsStore.Load(path);
            Assert.Equal(60, loaded.AutosaveMinutes);
            Assert.Equal("separate", loaded.AutosaveMode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AutosavePath_ModesResolveToExpectedTargets()
    {
        string project = Path.Combine(Path.GetTempPath(), "show.openvj.json");

        Assert.Null(AppSettingsStore.AutosavePath("project", null));
        Assert.Equal(project, AppSettingsStore.AutosavePath("project", project));
        Assert.Equal(
            Path.Combine(Path.GetTempPath(), "show.openvj.autosave.json"),
            AppSettingsStore.AutosavePath("separate", project));
        Assert.Equal(
            AppSettingsStore.AutosavePath("appdata", null),
            AppSettingsStore.AutosavePath("separate", null));
        Assert.EndsWith("autosave.json", AppSettingsStore.AutosavePath("appdata", project));
        Assert.Equal(
            AppSettingsStore.AutosavePath("separate", project),
            AppSettingsStore.AutosavePath("bogus", project));
    }

    [Fact]
    public void ShellAutosave_LoadSeedsWithoutCallback_AndEditsFireIt()
    {
        ShellViewModel shell = new();
        int fired = 0;
        shell.AutosaveSettingsChanged = () => fired++;

        shell.LoadAutosaveSettings(7, "project");

        Assert.Equal("7", shell.AutosaveMinutesText);
        Assert.Equal(1, shell.SelectedAutosaveModeIndex);
        Assert.Equal(0, fired);

        shell.AutosaveMinutesText = "0";
        Assert.Equal(0, shell.AutosaveMinutesValue);
        Assert.Equal(1, fired);

        shell.SelectedAutosaveModeIndex = 2;
        Assert.Equal("appdata", shell.AutosaveModeValue);
        Assert.Equal(2, fired);
    }
}
