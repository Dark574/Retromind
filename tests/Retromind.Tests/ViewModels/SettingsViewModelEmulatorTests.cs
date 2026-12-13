using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.RetroAchievements;
using Retromind.Services.SteamAchievements;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class SettingsViewModelEmulatorTests
{
    [Fact]
    public async Task ProfileSelectionAndUnrelatedSave_PreserveStoredRunnerAndPaths()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var oldConfig = temp.GetPath("Home", ".config");
        var settings = new AppSettings
        {
            PreferPortableLaunchPaths = true,
            Emulators =
            [
                new() { Name = "Ordinary program", Path = "/bin/true", XdgMode = EmulatorConfig.XdgOverrideMode.Host },
                new()
                {
                    Name = "Wine", Path = "wine", UsesWinePrefix = true, DefaultRunnerVersionId = "legacy-wine",
                    XdgMode = EmulatorConfig.XdgOverrideMode.Custom, XdgConfigPath = oldConfig,
                    NativeWrappersOverride = [new() { Path = temp.GetPath("wrapper"), Args = "" }],
                    EnvironmentOverrides = new() { ["HOME"] = temp.GetPath("Home") }
                },
                new() { Name = "PCSX2", Path = "pcsx2", UsePlaylistForMultiDisc = true, XdgMode = EmulatorConfig.XdgOverrideMode.Inherit }
            ]
        };
        var expected = JsonSerializer.Serialize(settings.Emulators);
        using var http = new HttpClient();
        using var runners = new RunnerVersionService(temp.RootPath);
        using var vm = CreateEditor(settings, http, runners);

        vm.SelectedEmulator = vm.Emulators[0];
        Assert.False(vm.IsEmulatorCompatibilityExpanded);
        vm.SelectedEmulator = vm.Emulators[1];
        Assert.True(vm.IsEmulatorCompatibilityExpanded);
        Assert.Equal("legacy-wine", vm.SelectedEmulatorRunnerVersion?.Id);
        vm.SelectedEmulatorRunnerVersion = null; // A transient selection reset while controls rebind.
        Assert.Equal("legacy-wine", vm.SelectedEmulator.DefaultRunnerVersionId);
        vm.SelectedEmulator = vm.Emulators[2];
        Assert.False(vm.IsEmulatorCompatibilityExpanded);
        vm.SelectedEmulator = vm.Emulators[1];
        Assert.Equal(oldConfig, vm.SelectedEmulator.XdgConfigPath);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.IsSaved);
        Assert.Equal(expected, JsonSerializer.Serialize(settings.Emulators));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfileDrafts_RetainWrapperOrderAndPortablePresetsUntilSave(bool save)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var settings = new AppSettings
        {
            Emulators =
            [
                new()
                {
                    Name = "DOSBox", Path = "dosbox",
                    NativeWrappersOverride = [new() { Path = "gamemoderun" }, new() { Path = "mangohud" }],
                    EnvironmentOverrides = new() { ["HOME"] = "/existing/home" }
                },
                new() { Name = "UMU", Path = "umu-run", UsesWinePrefix = true, DefaultRunnerVersionId = "old-runtime" }
            ]
        };
        var previous = JsonSerializer.Serialize(settings.Emulators);
        using var http = new HttpClient();
        using var runners = new RunnerVersionService(temp.RootPath);
        using var vm = CreateEditor(settings, http, runners);

        vm.SelectedEmulator = vm.Emulators[0];
        vm.ApplyPortableXdgPresetCommand.Execute(null);
        vm.MoveEmulatorWrapperUpCommand.Execute(vm.EmulatorNativeWrappers[1]);
        vm.SelectedEmulator = vm.Emulators[1];
        vm.ApplyPortableXdgAndHomePresetCommand.Execute(null);
        vm.SelectedEmulatorRunnerVersion = vm.SelectedEmulatorRunnerVersionOptions.First(option => option.Id == null);
        vm.SelectedEmulator = vm.Emulators[0];
        Assert.Equal("Home/.local/share", vm.SelectedEmulator.XdgDataPath);
        Assert.Equal("/existing/home", Assert.Single(vm.EmulatorEnvironmentOverrides).Value);
        Assert.Equal(["mangohud", "gamemoderun"], vm.EmulatorNativeWrappers.Select(row => row.Path));
        Assert.Equal(previous, JsonSerializer.Serialize(settings.Emulators));

        if (save)
        {
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaved);
            Assert.Equal(EmulatorConfig.XdgOverrideMode.Custom, settings.Emulators[0].XdgMode);
            Assert.Equal(["mangohud", "gamemoderun"], settings.Emulators[0].NativeWrappersOverride!.Select(wrapper => wrapper.Path));
            Assert.Equal("/existing/home", settings.Emulators[0].EnvironmentOverrides["HOME"]);
            Assert.Equal("Home", settings.Emulators[1].EnvironmentOverrides["HOME"]);
            Assert.Equal("Home/.local/state", settings.Emulators[1].XdgStatePath);
            Assert.Null(settings.Emulators[1].DefaultRunnerVersionId);
        }
        else
        {
            await vm.CancelCommand.ExecuteAsync(null);
            Assert.False(vm.IsSaved);
            Assert.Equal(previous, JsonSerializer.Serialize(settings.Emulators));
        }
    }

    private static SettingsViewModel CreateEditor(AppSettings settings, HttpClient http, RunnerVersionService runners)
    {
        var secrets = new InMemorySecretStore();
        return new SettingsViewModel(settings, new SettingsService(),
            new RetroAchievementsAccountService(new RetroAchievementsApiClient(http), secrets),
            new SteamAchievementsAccountService(new SteamApiClient(http), secrets),
            new SteamAccountDiscoveryService([]), runners);
    }
}
