using System.Collections.ObjectModel;
using System.Diagnostics;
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
    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    public async Task ReloadsOfflineArchiveInstallationWithoutAnAccountAndLeavesTheArchiveUntouched(string platform)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var settings = new AppSettings { Downloads = downloadSettings };
        if (platform == "windows")
            settings.RunnerVersions.Add(new RunnerVersionConfig
            {
                Id = "test-runner", Kind = RunnerVersionKind.Wine,
                Path = root.CreateFile("wine", "#!/bin/sh\nexit 0\n")
            });
        var node = new MediaNode("Library");
        var workspace = CreateWorkspace(settings, node);
        var queue = root.GetPath("State", "downloads.json");
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(queue, errors, TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(workspace, null, null, manager, errors);
        root.CreateDirectory("archive/existing");
        var package = ItchManualInstallationTests.CreateArchive(root, platform, "archive/existing/package");
        var originalBytes = File.ReadAllBytes(package);
        var originalDate = File.GetLastWriteTimeUtc(package);
        var import = ItchArchiveStoreTests.Order(ItchArchiveStoreTests.ImportPlan(root, target, package, 501)) with { Platform = platform };
        Assert.True(DownloadQueueStore.IsValid(import));
        Assert.Equal(DownloadState.Completed,
            (await workflow.ExecuteArchiveAsync(new(import, downloadSettings, true, _ => { }, () => true), timeout.Token)).State);
        Assert.Empty(node.Items);
        var entry = Assert.Single(store.List(downloadSettings, 2));
        var item = DesktopItchWorkflow.CreateItem(new StoreGameRecord(StoreProviderIds.Itch, "2", entry.Receipt.Title, platform, "1.3"));
        node.Items.Add(item);
        var path = Path.Combine(root.CreateDirectory("custom"), "Game");
        var plan = ItchDownloadPlan.Create(root.RootPath, entry.Selection, platform == "windows" ? "test-runner" : null, path) with
        {
            ArchivedSource = entry.Source
        };
        var job = import with { Id = Guid.NewGuid(), ItemId = item.Id, Kind = DownloadKind.Installation, Itch = plan };
        Assert.True(DownloadQueueStore.IsValid(job));
        using (var state = new DownloadQueueStore(queue))
        {
            state.Load();
            state.Save([job]);
        }

        manager.Start(downloadSettings, (execution, ct) => workflow.ExecuteInstallAsync(item, execution, ct));
        try
        {
            while (Assert.Single(manager.Snapshot()).Job.State is not (DownloadState.Completed or DownloadState.Failed))
                await Task.Delay(10, timeout.Token);
            var completed = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(DownloadState.Completed, completed.State);
            Assert.Equal(entry.Source, completed.Itch?.ArchivedSource);
            var installation = new ItchInstallation(root.RootPath, completed);
            var receipt = Assert.IsType<ItchInstallReceipt>(installation.Recover(installation.Target()));
            Assert.Equal(501, receipt.Build);
            Assert.Equal(entry.Receipt.Generation, receipt.ArchiveGeneration);
            Assert.Equal(ItchPackageOrigin.ManualFile, receipt.PackageOrigin);
            Assert.Equal(platform == "linux" ? MediaType.Native : MediaType.Emulator, item.MediaType);
            Assert.Equal(platform == "windows" ? "test-runner" : null, item.RunnerVersionId);
            Assert.True(File.Exists(Path.Combine(path, platform == "linux" ? "run.sh" : "Game.exe")));
            if (platform == "linux")
            {
                using var process = Process.Start(new ProcessStartInfo("/bin/sh", "run.sh")
                {
                    WorkingDirectory = path, UseShellExecute = false
                })!;
                await process.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, process.ExitCode);
            }
            var staging = root.GetPath("State", "Downloads", "Itch", job.Id.ToString("N"));
            while (Directory.Exists(staging))
                await Task.Delay(10, timeout.Token);
            Assert.Equal(originalBytes, File.ReadAllBytes(package));
            Assert.Equal(originalDate, File.GetLastWriteTimeUtc(package));
            Assert.True(Assert.Single(store.List(downloadSettings)).Available);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public async Task OfflineDowngradeRequiresConfirmationAndPreservesModsAndLaunchConfiguration()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var previous = await ItchReplacementTests.InitialInstall(root, 502);
        var item = ItchUninstallTests.Item(previous);
        var node = new MediaNode("Library") { Items = [item] };
        var workspace = CreateWorkspace(new AppSettings { Downloads = downloadSettings }, node);
        var errors = new RecordingErrorService();
        var downloads = new DownloadManagerService(root.GetPath("queue.json"), errors, TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(workspace, null, null, downloads, errors);
        var original = ItchArchiveStoreTests.CreateZip(root.CreateDirectory("archive/local"), "previous build", "earlier.zip");
        var import = ItchArchiveStoreTests.ImportPlan(root, target, original, 501) with { UploadId = previous.Upload };
        var archiveJob = ItchArchiveStoreTests.Order(import) with { StoreGameId = previous.Game };
        Assert.Equal(DownloadState.Completed,
            (await workflow.ExecuteArchiveAsync(new(archiveJob, downloadSettings, true, _ => { }, () => true), default)).State);
        var entry = Assert.Single(store.List(downloadSettings));
        Assert.True(DesktopItchWorkflow.CanReplaceFromArchive(previous, entry.Receipt));
        Assert.False(DesktopItchWorkflow.CanReplaceFromArchive(previous, entry.Receipt with { Platform = "windows" }));
        Assert.False(DesktopItchWorkflow.CanReplaceFromArchive(previous, entry.Receipt with { UploadId = previous.Upload + 1 }));

        var mod = root.CreateFile("games/Game/mod.cfg", "keep this mod");
        var path = root.GetPath("games/Game");
        var inode = LinuxFileSystemHelper.ReadEntryIdentity(path)!.Value.Inode;
        var replacement = new ItchReplacement(previous.Job, previous.Sha256, inode, previous.Upload, previous.Build, null);
        var installPlan = ItchDownloadPlan.Create(root.RootPath, entry.Selection, null, path, replacement: replacement,
            storedReplacementPath: "games/Game") with { ArchivedSource = entry.Source };
        var job = archiveJob with { Id = Guid.NewGuid(), ItemId = item.Id, Kind = DownloadKind.Update, Itch = installPlan };
        Assert.False(DownloadQueueStore.IsValid(job));
        job = job with { Itch = installPlan with { Replacement = replacement with { ConfirmedOlder = true } } };
        Assert.True(DownloadQueueStore.IsValid(job));
        var result = await workflow.ExecuteInstallAsync(item, new(job, downloadSettings, true, _ => { }, () => true), default);
        Assert.Equal(DownloadState.Completed, result.State);
        var installed = new ItchInstallation(root.RootPath, job);
        var receipt = Assert.IsType<ItchInstallReceipt>(installed.Recover(installed.Target()));
        Assert.Equal(501, receipt.Build);
        Assert.Equal(entry.Receipt.Generation, receipt.ArchiveGeneration);
        Assert.Equal("keep this mod", File.ReadAllText(mod));
        Assert.Contains("previous build", File.ReadAllText(root.GetPath("games/Game/game.sh")));
        Assert.Equal("--custom", item.LauncherArgs);
        Assert.Equal("runner", item.RunnerVersionId);
        Assert.Equal("my-prefix", item.PrefixPath);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public async Task ArchiveOnlyJobRunsWithoutALibraryItemAndTheInstallFlowCanReuseTheArchivedPackage()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var settings = new AppSettings { Downloads = downloadSettings };
        var jobTitle = DesktopItchWorkflow.CreateItem(new StoreGameRecord(StoreProviderIds.Itch, "2", "Test game", null, null));
        var node = new MediaNode("Library");
        var workspace = CreateWorkspace(settings, node);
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

    private static DesktopStoreWorkspace CreateWorkspace(AppSettings settings, MediaNode node)
    {
        var roots = new ObservableCollection<MediaNode> { node };
        return new(settings, GetWindow: () => null, GetStorageProvider: () => null,
            GetRootItems: () => roots, GetMultiSelectionActive: () => false, GetOperationInProgress: () => false,
            SetOperationInProgress: _ => { }, FindParentNode: item => node.Items.Contains(item) ? node : null,
            FindInheritedEmulator: _ => null, SaveLibraryAsync: () => Task.FromResult(true),
            MarkLibraryDirty: () => { }, MarkLibraryDirtyAndSaveSoon: () => { }, RefreshActions: () => { },
            RefreshItemAsync: _ => Task.CompletedTask, PublishImportAsync: (_, _) => Task.CompletedTask);
    }
}
