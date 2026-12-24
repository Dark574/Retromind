using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed class ArchiveInstallSetupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28I05_ShownHintIsSharedAcrossProvidersAndSurvivesFreshSettingsLoad(bool itchFirst)
    {
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var service = new SettingsService();
        var settings = await service.LoadAsync();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            windows.AttachRetromindTheme();
            var workspace = Workspace(settings, windows.Owner, () => saved.TrySetResult());
            var hint = await DesktopArchiveInstallSetup.CreateHintAsync(workspace, itchFirst, _ => Assert.Fail("Unexpected setup."));
            Assert.NotNull(hint);
            Assert.True(settings.Downloads.FirstArchiveInstallHintPending);
            Assert.True(settings.Downloads.GameArchiveDisabled);
            Window dialog;
            if (itchFirst)
                dialog = new Window { Content = hint, Width = 480, Height = 190 };
            else
            {
                var gogDialog = new GogInstallDialogView
                {
                    DataContext = new GogInstallDialogViewModel("Fixture", root.GetPath("Library/Game"), [])
                };
                gogDialog.SetArchiveSetupHint(hint);
                dialog = gogDialog;
            }
            dialog.Show(windows.Owner);
            dialog.UpdateLayout();
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dialog.Close();
            Assert.False(settings.Downloads.FirstArchiveInstallHintPending);
            Assert.True(settings.Downloads.GameArchiveDisabled);
            Assert.Null(await DesktopArchiveInstallSetup.CreateHintAsync(workspace, !itchFirst, _ => { }));
        });
        await service.SaveAsync(settings);
        var restarted = await new SettingsService().LoadAsync();
        Assert.False(restarted.Downloads.FirstArchiveInstallHintPending);
        Assert.True(restarted.Downloads.GameArchiveDisabled);
        Assert.False(Directory.Exists(root.GetPath("Spielearchiv")));
    }

    [Fact]
    public async Task F28I05_ConfirmedFolderEnablesOnlyTheArchiveAndTheSameGogDialogKeepsItsInputs()
    {
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = await new SettingsService().LoadAsync();
        var saves = 0;
        var workspace = Workspace(settings, null, () => saves++);
        var path = root.GetPath("NewArchive");
        Assert.Null(await DesktopArchiveInstallSetup.ConfirmSelectedFolderAsync(workspace, settings.Downloads, path, () => false, default));
        Assert.False(Directory.Exists(path));
        var enabled = await DesktopArchiveInstallSetup.ConfirmSelectedFolderAsync(workspace, settings.Downloads, path, () => true, default);
        Assert.Equal(1, saves);
        Assert.NotNull(enabled);
        Assert.False(enabled.GameArchiveDisabled);
        Assert.False(enabled.DownloadManagerDisabled);
        Assert.False(enabled.EffectiveKeepGogInstallers);
        Assert.False(enabled.FirstArchiveInstallHintPending);
        Assert.NotNull(enabled.ItchArchiveIdentity);
        Assert.NotNull(enabled.GogArchiveIdentity);
        Assert.NotNull(enabled.LocalArchiveIdentity);
        Assert.Null(enabled.ConfirmedGogCleanupConsent);
        Assert.Null(enabled.ConfirmedItchCleanupConsent);
        Assert.Null(await DesktopArchiveInstallSetup.CreateHintAsync(workspace, itch: true, _ => { }));

        var dialog = new GogInstallDialogViewModel("Fixture", root.GetPath("Library/Game"), [], canArchiveInstallers: false);
        dialog.InstallPath = root.GetPath("Library/Other");
        var platform = dialog.SelectedPlatform;
        dialog.EnableArchiveOption();
        Assert.Equal(root.GetPath("Library/Other"), dialog.InstallPath);
        Assert.Equal(platform, dialog.SelectedPlatform);
        Assert.False(dialog.KeepOfflineInstallers);
        dialog.KeepOfflineInstallers = true;
        Assert.True(dialog.KeepOfflineInstallers);
    }

    private static DesktopStoreWorkspace Workspace(AppSettings settings, Window? owner, Action save) =>
        new(settings, () => owner, () => null, () => [], () => false, () => false, _ => { }, _ => null, _ => null,
            () => Task.FromResult(true), () => { }, () => { }, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask,
            SaveSettingsOnly: save);
}
