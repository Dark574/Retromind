using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task GameArchiveEntriesShareOwnerAndInstanceWithQueueProtection(bool directFirst, bool corruptQueue)
    {
        using var root = new TemporaryDirectory();
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var denied = new DeniedFamilyRequests();
        using var http = new HttpClient(denied);
        var settings = new AppSettings { Downloads = GameArchiveConfiguration.Confirm(new(), "Archive", root.RootPath, true) };
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize([new MediaNode("Games")]));
        if (corruptQueue) root.CreateFile("State/downloads.json", "{");
        using var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService(), authenticated: false);
        var manager = provider.GetRequiredService<DownloadManagerService>();
        var key = new ArchivePackageKey(DownloadStore.Local, "archive", "product", "package");
        ManagedTestWindows? windows = null;
        MainWindowViewModel? vm = null;
        try
        {
            await UiThreadHelper.InvokeAsync(async () =>
            {
                windows = new ManagedTestWindows(_ => { });
                windows.AttachDesktopLifetime();
                vm = provider.GetRequiredService<MainWindowViewModel>();
                Assert.True(vm.IsGameArchiveConfigured);
                Assert.False(vm.OpenGameArchiveCommand.CanExecute(null));
                Assert.Equal(ArchiveUse.QueueUnavailable, manager.GetArchiveUse(key));
                await vm.LoadData();
                Assert.True(vm.OpenGameArchiveCommand.CanExecute(null));
                Assert.Equal(corruptQueue ? ArchiveUse.QueueUnavailable : ArchiveUse.None, manager.GetArchiveUse(key));

                if (directFirst)
                {
                    vm.OpenGameArchiveCommand.Execute(null);
                    Assert.Empty(windows.Owner.OwnedWindows.OfType<DownloadManagerView>());
                }
                vm.OpenDownloadsCommand.Execute(null);
                var downloads = Assert.Single(windows.Owner.OwnedWindows.OfType<DownloadManagerView>());
                var downloadsModel = Assert.IsType<DownloadManagerViewModel>(downloads.DataContext);
                downloadsModel.ShowGameArchive.Execute(null);
                var archive = Assert.Single(windows.Owner.OwnedWindows.OfType<GogArchiveInventoryView>());
                Assert.Empty(downloads.OwnedWindows.OfType<GogArchiveInventoryView>());
                vm.OpenGameArchiveCommand.Execute(null);
                downloadsModel.ShowGameArchive.Execute(null);
                Assert.Same(archive, Assert.Single(windows.Owner.OwnedWindows.OfType<GogArchiveInventoryView>()));

                archive.WindowState = WindowState.Minimized;
                vm.OpenGameArchiveCommand.Execute(null);
                Assert.Equal(WindowState.Normal, archive.WindowState);

                var modal = new Window();
                var confirmation = modal.ShowDialog<bool>(archive);
                downloadsModel.ShowGameArchive.Execute(null);
                Assert.Same(modal, Assert.Single(archive.OwnedWindows));
                Assert.False(confirmation.IsCompleted);
                modal.Close(true);
                Assert.True(await confirmation);

                downloads.Close();
                Assert.True(archive.IsVisible);
                var model = Assert.IsType<GogArchiveInventoryViewModel>(archive.DataContext);
                using var timeout = new CancellationTokenSource(Timeout);
                while (!model.GameArchiveEmpty)
                    await Task.Delay(20, timeout.Token);
                archive.Close();
                while (archive.IsVisible)
                    await Task.Delay(20, timeout.Token);
                vm.OpenGameArchiveCommand.Execute(null);
                Assert.NotSame(archive, Assert.Single(windows.Owner.OwnedWindows.OfType<GogArchiveInventoryView>()));
            });
            Assert.Equal(0, denied.Count);
        }
        finally
        {
            if (vm != null)
            {
                await UiThreadHelper.InvokeAsync(vm.PrepareAndFlushForCloseAsync);
                await vm.CleanupAsync();
            }
            if (windows != null)
                await UiThreadHelper.InvokeAsync(windows.Dispose);
        }
    }
}
