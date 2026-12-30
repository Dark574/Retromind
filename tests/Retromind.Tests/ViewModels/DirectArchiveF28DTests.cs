using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Fact]
    public async Task F28D_SavedDirectArchiveIsReachableFromStoreMenuAndRefreshesAnOpenArchive()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(root.GetPath("starts"), "direct-archive-context");
        using var http = new HttpClient(transport);
        var settings = new AppSettings { EnableAutomaticMetadataBackups = false, BackupOnStartup = false,
            Downloads = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true }) };
        root.CreateFile("Offline/Unrelated historical folder/other.sh", "historical data");
        var target = root.CreateDirectory("Library", "Games", "GOG", "Game");
        var executable = root.CreateFile("Library/Games/GOG/Game/start.sh", "installed game");
        var item = new MediaItem("Game") { Id = "direct-fixture", CustomFields =
        {
            [CustomFieldKeyHelper.StoreProviderId] = "gog", [CustomFieldKeyHelper.StoreGameId] = "123",
            [CustomFieldKeyHelper.StoreInstallPath] = GogInstallPathHelper.ToStoredPath(target, true),
            [CustomFieldKeyHelper.StoreInstallPlatform] = "linux"
        }, Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = executable }] };
        GogInstallDirectorySafety.WriteMarker(target, item);
        using (var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService()))
        {
            var installer = provider.GetRequiredService<GogInstallService>();
            var package = (await installer.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux))!;
            var revision = GogInstallerArchive.GetRevision(package);
            var stage = Path.Combine(target, ".retromind-gog-installers", "123", "linux", revision);
            var use = GogInstallerStagingUse.Begin(stage);
            var files = await installer.DownloadInstallerPackageAsync(package, stage, null, null, null, default, protectArchiveStaging: true);
            use.Capture(files, package, null);
            item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = package.Version;
            item.CustomFields[CustomFieldKeyHelper.StoreInstalledInstallerSignature] = GogInstallerFingerprint.BuildSignature(package);
            item.CustomFields[CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage] = "en";
            item.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = Guid.NewGuid().ToString("N");
            var release = Assert.IsType<GogQueuedStagingRelease>(use.CaptureRelease(item, "123", target,
                StoreInstallationReceipt.Read(item)!.Receipt!, settings.Downloads, false, true));
            using var queue = new DownloadQueueStore(QueuePath(root));
            _ = queue.Load();
            queue.Save([], true, pendingGogStaging: [release with { Direct = release.Direct! with { Published = true } }]);
            use.TransferToQueue();
        }
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize([new MediaNode("GOG") { Items = [item] }]));
        var downloads = transport.Downloads;
        using var services = await CreateServicesAsync(root, settings, http, new RecordingErrorService(), authenticated: false);
        MainWindowViewModel? vm = null;
        ManagedTestWindows? windows = null;
        MainWindow? main = null;
        GogArchiveInventoryView? archive = null;
        try
        {
            await UiThreadHelper.InvokeAsync(async () =>
            {
                windows = new ManagedTestWindows(window =>
                {
                    if (window is InfoView info) info.Close(true);
                    if (window is GogArchiveInventoryView view) archive = view;
                });
                var app = windows.AttachRetromindTheme();
                vm = services.GetRequiredService<MainWindowViewModel>();
                main = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
                Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(app.ApplicationLifetime).MainWindow = main;
                await vm.LoadData();
                main.Show();
                var node = vm.RootItems.Single();
                var current = node.Items.Single();
                var context = new MediaItemMenuContext(vm, current, node);
                Assert.True(context.HasPendingGogArchive);
                Assert.True(vm.RetryGogArchiveCommand.CanExecute(current));
                vm.OpenGameArchiveCommand.Execute(null);
                await Until(() => archive?.DataContext is GogArchiveInventoryViewModel model && !model.LoadAssignments.IsRunning);
                var overview = (GogArchiveInventoryViewModel)archive!.DataContext!;
                await vm.RetryGogArchiveCommand.ExecuteAsync(current);
                await Until(() => overview.GameArchiveRows.Any(row => row.Key.Id == "123" && row.Local == "OK"));
                Assert.False(new MediaItemMenuContext(vm, current, node).HasPendingGogArchive);
                Assert.False(vm.RetryGogArchiveCommand.CanExecute(current));
                Assert.Equal(downloads, transport.Downloads);
                Assert.Equal(0, transport.Starts);
                Assert.Equal("installed game", File.ReadAllText(executable));
            });
        }
        finally
        {
            if (archive != null) await UiThreadHelper.InvokeAsync(archive.Close);
            if (vm != null)
            {
                await UiThreadHelper.InvokeAsync(vm.PrepareAndFlushForCloseAsync);
                await vm.CleanupAsync();
            }
            if (windows != null) await UiThreadHelper.InvokeAsync(() => { if (main != null) main.DataContext = null; windows.Dispose(); });
        }

        static async Task Until(Func<bool> ready)
        {
            for (var attempt = 0; attempt < 150 && !ready(); attempt++) await Task.Delay(20);
            Assert.True(ready());
        }
    }
}
