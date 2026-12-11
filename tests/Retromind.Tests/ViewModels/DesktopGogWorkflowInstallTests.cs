using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopGogWorkflowInstallTests
{
    [Fact]
    public void DefaultInstallPath_PreservesFormerNativeLinuxInstallDirectory()
    {
        var item = new MediaItem
        {
            Title = "Test Game",
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = "/games/Test Game/start.sh",
                    Index = 1
                }
            ]
        };

        var result = DesktopGogWorkflow.ResolveDefaultGogInstallPath(item, "12345");

        Assert.Equal("/games/Test Game", result);
    }

    [Fact]
    public void DefaultInstallPath_StoredManagedPathTakesPrecedenceOverFormerLauncherDirectory()
    {
        var item = new MediaItem
        {
            Title = "Test Game",
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = "/games/Old Location/start.sh",
                    Index = 1
                }
            ],
            CustomFields = new Dictionary<string, string>
            {
                [CustomFieldKeyHelper.StoreInstallPath] = "/games/Managed Location"
            }
        };

        var result = DesktopGogWorkflow.ResolveDefaultGogInstallPath(item, "12345");

        Assert.Equal("/games/Managed Location", result);
    }

    [Fact]
    public void Dialog_DefaultsShortcutsToDisabled()
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            availableRunnerConfigs: null,
            availablePlatforms: [GogInstallPlatform.Windows],
            preferredPlatform: GogInstallPlatform.Windows);

        Assert.False(viewModel.CreateDesktopShortcut);
        Assert.False(viewModel.CreateStartMenuShortcuts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void InstallDialog_UsesGlobalArchivingOrTheOneTimeChoice(bool archiveAutomatically, bool choice)
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            availableRunnerConfigs: null,
            availablePlatforms: [GogInstallPlatform.Linux],
            keepOfflineInstallers: archiveAutomatically,
            hasArchivedInstaller: true);

        Assert.Equal(!archiveAutomatically, viewModel.ShowOneTimeArchiving);
        Assert.Equal(archiveAutomatically, viewModel.KeepOfflineInstallers);
        Assert.True(viewModel.HasArchivedInstaller);
        viewModel.KeepOfflineInstallers = choice;
        viewModel.ConfirmCommand.Execute(null);

        Assert.NotNull(viewModel.Result);
        Assert.Equal(archiveAutomatically || choice, viewModel.Result.KeepOfflineInstallers);
    }

    [Fact]
    public void InstallDialog_SelectsPreferredRunnerInsteadOfFirstRunner()
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            CreateRunnerConfigs(),
            availablePlatforms: [GogInstallPlatform.Windows],
            preferredPlatform: GogInstallPlatform.Windows,
            preferredRunnerVersionId: "proton-11");

        Assert.Equal("proton-11", viewModel.SelectedRunner?.Id);
    }

    [Fact]
    public void InstallDialog_MissingPreferredRunnerDoesNotSelectFirstRunner()
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            CreateRunnerConfigs(),
            availablePlatforms: [GogInstallPlatform.Windows],
            preferredPlatform: GogInstallPlatform.Windows,
            preferredRunnerVersionId: "removed-runner");

        Assert.Null(viewModel.SelectedRunner);
    }

    [Theory]
    [InlineData(false, false, "/nodesktopshorctut,/nodesktopshortcut,/nostartmenushortcut")]
    [InlineData(false, true, "/nodesktopshorctut,/nodesktopshortcut")]
    [InlineData(true, false, "/nostartmenushortcut")]
    [InlineData(true, true, "")]
    public void BuildWindowsShortcutArguments_ReflectSelections(
        bool createDesktopShortcut,
        bool createStartMenuShortcuts,
        string expectedArguments)
    {
        var arguments = GogInstallerExecutionService.BuildWindowsShortcutArguments(
            createDesktopShortcut,
            createStartMenuShortcuts);
        var expected = expectedArguments.Split(',', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(expected, arguments);
    }

    [Fact]
    public void InstallDialog_UpdateIsAlwaysInPlaceAndShowsDlcCount()
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            availableRunnerConfigs: null,
            isUpdate: true,
            installedDlcsToReinstall: CreateInstalledDlcs());

        Assert.True(viewModel.ShowInstalledDlcReinstallNotice);
        Assert.Contains("2", viewModel.InstalledDlcReinstallNoticeText, StringComparison.Ordinal);
        Assert.True(viewModel.IsUpdate);
        Assert.False(viewModel.ShowCleanInstallOption);
        Assert.False(viewModel.ShowDlcReinstallSelection);
        Assert.False(viewModel.CleanInstall);

        viewModel.ClearInstalledDlcSelectionCommand.Execute(null);
        viewModel.CleanInstall = true;
        viewModel.ConfirmCommand.Execute(null);

        Assert.NotNull(viewModel.Result);
        Assert.False(viewModel.Result!.CleanInstall);
        Assert.Equal(["1", "2"], viewModel.Result.DlcProductIdsToReinstall);
    }

    [Fact]
    public void InstallDialog_CleanReinstallUsesSelectedDlcs()
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            availableRunnerConfigs: null,
            isUpdate: false,
            installedDlcsToReinstall: CreateInstalledDlcs());

        Assert.False(viewModel.IsUpdate);
        Assert.True(viewModel.ShowCleanInstallOption);
        Assert.True(viewModel.CleanInstall);
        Assert.True(viewModel.ShowDlcReinstallSelection);
        Assert.False(viewModel.ShowInstalledDlcReinstallNotice);

        viewModel.InstalledDlcOptions[1].IsSelected = false;

        viewModel.ConfirmCommand.Execute(null);

        Assert.NotNull(viewModel.Result);
        Assert.True(viewModel.Result!.CleanInstall);
        Assert.Equal(["1"], viewModel.Result.DlcProductIdsToReinstall);
    }

    [Fact]
    public void InstallDialog_InPlaceReinstallForcesAllInstalledDlcs()
    {
        var viewModel = new GogInstallDialogViewModel(
            "Test Game",
            "/tmp/test-game",
            availableRunnerConfigs: null,
            isUpdate: false,
            installedDlcsToReinstall: CreateInstalledDlcs());
        viewModel.ClearInstalledDlcSelectionCommand.Execute(null);
        viewModel.CleanInstall = false;

        Assert.False(viewModel.ShowDlcReinstallSelection);
        Assert.True(viewModel.ShowInstalledDlcReinstallNotice);

        viewModel.ConfirmCommand.Execute(null);

        Assert.NotNull(viewModel.Result);
        Assert.False(viewModel.Result!.CleanInstall);
        Assert.Equal(["1", "2"], viewModel.Result.DlcProductIdsToReinstall);
    }

    private static GogDlcInstallationState[] CreateInstalledDlcs() =>
    [
        new() { ProductId = "1", Title = "First DLC" },
        new() { ProductId = "2", Title = "Second DLC" }
    ];

    private static RunnerVersionConfig[] CreateRunnerConfigs() =>
    [
        new()
        {
            Id = "proton-10",
            Name = "Proton 10",
            Kind = RunnerVersionKind.Proton,
            Path = "/runners/proton-10"
        },
        new()
        {
            Id = "proton-11",
            Name = "Proton 11",
            Kind = RunnerVersionKind.Proton,
            Path = "/runners/proton-11"
        }
    ];
}
