using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopItchWorkflowTests
{
    [Fact]
    public async Task ArchiveOnlyJobRunsWithoutALibraryItemAndTheInstallFlowCanReuseTheArchivedPackage()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var settings = new AppSettings { Downloads = downloadSettings };
        var jobTitle = DesktopItchWorkflow.CreateItem(new StoreGameRecord(StoreProviderIds.Itch, "2", "Test game", null, null));
        var node = new MediaNode("Library");
        var roots = new ObservableCollection<MediaNode> { node };
        var workspace = new DesktopStoreWorkspace(settings, GetWindow: () => null, GetStorageProvider: () => null,
            GetRootItems: () => roots, GetMultiSelectionActive: () => false, GetOperationInProgress: () => false,
            SetOperationInProgress: _ => { }, FindParentNode: item => node.Items.Contains(item) ? node : null,
            FindInheritedEmulator: _ => null, SaveLibraryAsync: () => Task.FromResult(true),
            MarkLibraryDirty: () => { }, MarkLibraryDirtyAndSaveSoon: () => { }, RefreshActions: () => { },
            RefreshItemAsync: _ => Task.CompletedTask, PublishImportAsync: (_, _) => Task.CompletedTask);
        var workflow = new DesktopItchWorkflow(workspace, null, null, null!, new RecordingErrorService());
        var original = ItchArchiveStoreTests.CreateZip(root.CreateDirectory("source"), "manual", "user.zip");
        var supplied = ItchLocalPackageSource.Capture(root.RootPath, original, true);
        var archiveOnly = ItchArchiveStoreTests.Plan(target) with { LocalSource = supplied };
        var archiveJob = ItchArchiveStoreTests.Order(archiveOnly);
        var result = await workflow.ExecuteArchiveAsync(new(archiveJob, downloadSettings, true, _ => { }, () => true), default);
        Assert.Equal(DownloadState.Completed, result.State);
        Assert.Empty(node.Items);
        Assert.Single(store.Browse(downloadSettings).Packages);

        node.Items.Add(jobTitle);
        var games = root.CreateDirectory("installed");
        var upload = new ItchUpload(17, null, "game.zip", 10, "1.0", true, false, ItchUploadStatus.Ready);
        var selection = new ItchPackageSelection(archiveOnly.AccountId, archiveOnly.Session, upload, "linux");
        var installPlan = ItchDownloadPlan.Create(root.RootPath, selection, null, Path.Combine(games, "Game")) with
        {
            LocalSource = supplied, Archive = archiveOnly.Archive! with { Only = false }
        };
        var installJob = archiveJob with { Id = Guid.NewGuid(), ItemId = jobTitle.Id, Kind = DownloadKind.Installation, Itch = installPlan };
        Assert.True(DownloadQueueStore.IsValid(installJob));
        var installed = await workflow.ExecuteInstallAsync(jobTitle, new(installJob, downloadSettings, true, _ => { }, () => true), default);
        Assert.Equal(DownloadState.Completed, installed.State);
        Assert.True(File.Exists(Path.Combine(games, "Game", "game.sh")));
        Assert.Equal(2, store.Browse(downloadSettings).Packages.Length);
        Assert.True(File.Exists(original));
        Assert.NotNull(StoreInstallationReceipt.Read(jobTitle));
    }

    [Fact]
    public void ImportTargetResolvesTheDisplayedCategoryById()
    {
        var sameName = new MediaNode("PC Games");
        var target = new MediaNode("PC Games");
        var parent = new MediaNode("Games") { Children = [target] };
        var projection = new MediaNode(target.Name) { Id = target.Id };
        var roots = new ObservableCollection<MediaNode> { sameName, parent };
        var workspace = new DesktopStoreWorkspace(
            new AppSettings(),
            GetWindow: () => null,
            GetStorageProvider: () => null,
            GetRootItems: () => roots,
            GetMultiSelectionActive: () => false,
            GetOperationInProgress: () => false,
            SetOperationInProgress: _ => { },
            FindParentNode: _ => null,
            FindInheritedEmulator: _ => null,
            SaveLibraryAsync: () => Task.FromResult(true),
            MarkLibraryDirty: () => { },
            MarkLibraryDirtyAndSaveSoon: () => { },
            RefreshActions: () => { },
            RefreshItemAsync: _ => Task.CompletedTask,
            PublishImportAsync: (_, _) => Task.CompletedTask);
        var workflow = new DesktopItchWorkflow(workspace, null, null, null!, null!);

        Assert.Same(target, workflow.ResolveImportTarget(projection));
        Assert.Same(target, workflow.ResolveImportTarget(target));

        parent.Children.Remove(target);
        Assert.Null(workflow.ResolveImportTarget(projection));
    }
}
