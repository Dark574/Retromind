using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Retromind.Services;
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
    [InlineData("linux", false)]
    [InlineData("linux", true)]
    [InlineData("windows", false)]
    [InlineData("windows", true)]
    [InlineData("html", false)]
    [InlineData("html", true)]
    public void F28K04_F28K05_ManualReplacementHasTheSamePlatformAndIdentityAsInitialInstall(string platform, bool account)
    {
        var first = DesktopItchWorkflow.ManualPackageChoices().Single(choice => choice.Value.Platform == platform).Value;
        var installed = new ItchInstallReceipt(Guid.NewGuid(), "game", "207", null, null, platform,
            new string('A', 64), null!, ItchPackageOrigin.ManualFile);
        var session = Guid.NewGuid();
        var current = account ? new ItchPackageList(207, session, false, [], null) : null;
        var replacement = DesktopItchWorkflow.ManualReplacementSelection(installed, current);
        Assert.Equal(first.Platform, replacement.Platform);
        Assert.Equal(first.Upload.Html, replacement.Upload.Html);
        Assert.Equal(first.Upload.Linux, replacement.Upload.Linux);
        Assert.Equal(first.Upload.Windows, replacement.Upload.Windows);
        Assert.True(replacement.Upload.CanUseLocalPackage);
        Assert.Equal(0, replacement.AccountId);
        Assert.Equal(Guid.Empty, replacement.Session);
        Assert.Null(replacement.Upload.Id);
        Assert.Null(replacement.Upload.BuildId);
        var bound = DesktopItchWorkflow.ManualReplacementSelection(installed with { Upload = 301, Build = 77 }, current);
        Assert.Equal(account ? 207 : 0, bound.AccountId);
        Assert.Equal(account ? session : Guid.Empty, bound.Session);
        Assert.Equal(301, bound.Upload.Id);
        Assert.Equal(77, bound.Upload.BuildId);
    }

    [Theory]
    [InlineData("linux", false)]
    [InlineData("linux", true)]
    [InlineData("windows", false)]
    [InlineData("windows", true)]
    public async Task F28F_ManualDownloadUsesExistingProviderItemAndOptionalArchive(string platform, bool archive)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var (store, configured, target) = ItchArchiveStoreTests.Configure(root);
        var settings = new AppSettings { Downloads = archive ? configured : configured with { GameArchiveDisabled = true } };
        if (platform == "windows")
        {
            var wine = root.CreateFile("synthetic-wine", "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            settings.RunnerVersions.Add(new() { Id = "synthetic-wine", Kind = RunnerVersionKind.Wine, Path = wine });
        }
        var node = new MediaNode("Library");
        var item = new MediaItem { Title = "Strike Alert", Source = "itch.io", CustomFields = new()
        {
            [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch,
            [CustomFieldKeyHelper.StoreGameId] = "207"
        }};
        node.Items.Add(item);
        var file = ItchManualInstallationTests.CreateArchive(root, platform, "StrikeAlert.zip");
        var bytes = File.ReadAllBytes(file);
        var selection = DesktopItchWorkflow.ManualPackageChoices().Single(choice => choice.Value.Platform == platform).Value;
        Assert.Null(selection.Upload.Id);
        Assert.Null(selection.Upload.BuildId);
        Assert.Equal(0, selection.AccountId);
        var destination = Path.Combine(root.CreateDirectory("games"), "Strike Alert");
        var plan = ItchDownloadPlan.Create(root.RootPath, selection, platform == "windows" ? "synthetic-wine" : null, destination) with
        {
            LocalSource = ItchLocalPackageSource.Capture(root.RootPath, file, true) with { DisplayVersion = "1.3 Beta" },
            Archive = archive ? new(target, item.Title, ItchArchiveOffer.From(selection.Upload), Only: false) : null
        };
        var job = new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Itch, DownloadKind.Installation, "", false, false, false,
            DownloadState.Queued, Platform: platform, StoreGameId: "207", Itch: plan);
        Assert.True(DownloadQueueStore.IsValid(job));
        var queue = root.GetPath("State", "downloads.json");
        using (var state = new DownloadQueueStore(queue)) { state.Load(); state.Save([job]); }
        using (var state = new DownloadQueueStore(queue)) job = Assert.Single(state.Load().Jobs);
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(queue, errors, TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(CreateWorkspace(settings, node), null, null, manager, errors);
        try
        {
            var outcome = await workflow.ExecuteInstallAsync(item, new(job, settings.Downloads, true, _ => { }, () => true), default);
            Assert.Equal(DownloadState.Completed, outcome.State);
            var installed = Assert.IsType<ItchInstallReceipt>(ItchUpdateTarget.Capture(item)!.ReadReceipt(root.RootPath));
            Assert.Equal("207", installed.ProductKey);
            Assert.Null(installed.Upload);
            Assert.Null(installed.Build);
            Assert.Equal(ItchPackageOrigin.ManualFile, installed.PackageOrigin);
            Assert.Equal("1.3 Beta", CustomFieldKeyHelper.ItchDisplayVersion(item.CustomFields));
            Assert.Same(item, Assert.Single(node.Items));
            Assert.Equal(bytes, File.ReadAllBytes(file));
            if (archive)
            {
                var entry = Assert.Single(store.List(configured));
                Assert.Equal(entry.Receipt.Generation, installed.ArchiveGeneration);
                Assert.Equal("1.3 Beta", entry.ManualVersion);
                store.SetVersion(configured, entry, "1.4");
                entry = Assert.Single(store.List(configured));
                Assert.True(DesktopDownloadWorkflow.ApplyInheritedItchVersion(item, installed, entry));
                Assert.Equal("1.4", CustomFieldKeyHelper.ItchDisplayVersion(item.CustomFields));
                item.CustomFields[CustomFieldKeyHelper.StoreItchVersionOverride] = "Individual";
                store.SetVersion(configured, entry, "1.5");
                entry = Assert.Single(store.List(configured));
                Assert.True(DesktopDownloadWorkflow.ApplyInheritedItchVersion(item, installed, entry));
                Assert.Equal("Individual", CustomFieldKeyHelper.ItchDisplayVersion(item.CustomFields));
                Assert.False(DesktopDownloadWorkflow.ApplyInheritedItchVersion(item, installed with { ArchiveGeneration = Guid.NewGuid() }, entry));
                Assert.False(DesktopDownloadWorkflow.ApplyInheritedItchVersion(item, installed with { Sha256 = new string('F', 64) }, entry));
                Assert.Equal(installed.Sha256, item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
                item.CustomFields.Remove(CustomFieldKeyHelper.StoreItchVersionOverride);
                Assert.Equal("1.5", CustomFieldKeyHelper.ItchDisplayVersion(item.CustomFields));
            }
            else
            {
                Assert.Null(installed.ArchiveGeneration);
                Assert.Empty(store.List(configured));
            }
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Theory]
    [InlineData("StrikeAlert-windows.zip", "Strike Alert", null, "windows")]
    [InlineData("dwarf_fortress_53_18_linux.tar.bz2", "Dwarf Fortress", "53.18", "linux")]
    public void ImportSuggestsEditableTitleVersionAndPlatform(string filename, string title, string? version, string platform)
    {
        Assert.Equal((title, version, platform), DesktopItchWorkflow.SuggestArchiveImport(filename));
    }

    [Theory]
    [InlineData("game-v1.2.3-windows.zip", "1.2.3")]
    [InlineData("game_2.4.1_linux.zip", "2.4.1")]
    [InlineData("game-1.3-beta.zip", "1.3 beta")]
    [InlineData("game-2026-linux.zip", null)]
    [InlineData("game-2026.12-linux.zip", null)]
    [InlineData("game-2-linux.zip", null)]
    [InlineData("game-x86_64-linux.zip", null)]
    [InlineData("game-1920x1080-windows.zip", null)]
    public void F23_ImportVersionSuggestionsRemainConservative(string filename, string? expected)
    {
        Assert.Equal(expected, DesktopItchWorkflow.SuggestArchiveImport(filename).Version);
    }

    [Theory]
    [InlineData("linux", false)]
    [InlineData("windows", false)]
    [InlineData("linux", true)]
    [InlineData("windows", true)]
    public async Task ReloadsOfflineArchiveInstallationWithoutAnAccountAndLeavesTheArchiveUntouched(string platform, bool unbound)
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
        var product = unbound ? Guid.NewGuid().ToString("N") : "2";
        if (unbound)
            import = import with { StoreGameId = product, Itch = import.Itch! with
            {
                BuildId = null, UploadId = null,
                Archive = import.Itch.Archive! with { Association = new(null), ManualVersion = "1.3 Beta" }
            }};
        Assert.True(DownloadQueueStore.IsValid(import));
        Assert.Equal(DownloadState.Completed,
            (await workflow.ExecuteArchiveAsync(new(import, downloadSettings, true, _ => { }, () => true), timeout.Token)).State);
        Assert.Empty(node.Items);
        var entry = Assert.Single(new ItchArchiveStore(root.RootPath).ListProduct(downloadSettings, product));
        var item = DesktopItchWorkflow.CreateItem(new StoreGameRecord(StoreProviderIds.Itch, "2", entry.Receipt.Title, platform, "1.3"));
        if (unbound)
        {
            item.CustomFields.Remove(CustomFieldKeyHelper.StoreGameId);
            item.CustomFields[CustomFieldKeyHelper.StoreItchArchiveProduct] = product;
            Assert.True(DesktopItchWorkflow.ShouldOfferInstall(item));
        }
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

        if (unbound)
        {
            // The durable source remains valid even when its optional binding changes after queueing.
            store.SetAssociation(downloadSettings, entry, new(1301, 2001), confirmMerge: false);
            var associated = Assert.Single(store.List(downloadSettings));
            Assert.Equal(product, associated.ProductKey);
            Assert.Equal(1301L, associated.Association.GameId);
            Assert.Equal(entry.Receipt, associated.Receipt);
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
            Assert.Equal(unbound ? (long?)null : 501, receipt.Build);
            Assert.Equal(product, receipt.ProductKey);
            Assert.Equal(product, StoreInstallationReceipt.Read(item)?.StoreGameId);
            if (unbound)
            {
                Assert.Null(receipt.Game);
                Assert.Null(receipt.Upload);
                Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreGameId));
                Assert.Equal(receipt.Sha256, item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
                Assert.Equal("1.3 Beta", item.CustomFields[CustomFieldKeyHelper.StoreItchDisplayVersion]);
                Assert.True(DesktopItchWorkflow.CanReplace(item));
                Assert.True(DesktopItchWorkflow.HasUninstallAction(item));
            }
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

    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    public async Task UnboundArchiveInstallationSurvivesProcessRestartAndPrivateNamespace(string platform)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var settings = new AppSettings { Downloads = downloadSettings };
        if (platform == "windows")
        {
            var wine = root.CreateFile("synthetic-wine", "#!/bin/sh\ntest -f \"$1\"\n");
            File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            settings.RunnerVersions.Add(new() { Id = "synthetic-wine", Kind = RunnerVersionKind.Wine, Path = wine });
        }
        var product = Guid.NewGuid().ToString("N");
        var node = new MediaNode("Library");
        var item = new MediaItem { Title = "Strike Alert", Source = "itch.io", CustomFields = new()
        {
            [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch,
            [CustomFieldKeyHelper.StoreItchArchiveProduct] = product
        }};
        node.Items.Add(item);
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize(new ObservableCollection<MediaNode> { node }));
        var queue = root.GetPath("State", "downloads.json");
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(queue, errors, TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(CreateWorkspace(settings, node), null, null, manager, errors);
        var package = ItchManualInstallationTests.CreateArchive(root, platform, "StrikeAlert-windows.zip");
        var import = ItchArchiveStoreTests.ImportPlan(root, target, package) with { UploadId = null, BuildId = null };
        import = import with { Archive = import.Archive! with { Association = new(null), ManualVersion = "1.3 Beta" } };
        var job = ItchArchiveStoreTests.Order(import) with { StoreGameId = product, Platform = platform };
        Assert.Equal(DownloadState.Completed,
            (await workflow.ExecuteArchiveAsync(new(job, downloadSettings, true, _ => { }, () => true), default)).State);
        var source = Assert.Single(store.List(downloadSettings));
        var destination = Path.Combine(root.CreateDirectory("games"), "Game");
        var install = ItchDownloadPlan.Create(root.RootPath, source.Selection, platform == "windows" ? "synthetic-wine" : null, destination)
            with { ArchivedSource = source.Source };
        job = job with { Id = Guid.NewGuid(), ItemId = item.Id, Kind = DownloadKind.Installation, Itch = install };
        using (var state = new DownloadQueueStore(queue))
        {
            state.Load();
            state.Save([job]);
        }
        root.CreateFile("manual-settings.json", JsonSerializer.Serialize(settings));
        var privateNetwork = Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") == "1";
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new ProcessStartInfo(privateNetwork ? "unshare" : dotnet) { UseShellExecute = false };
        if (privateNetwork)
            foreach (var argument in new[] { "--net", "--", dotnet }) start.ArgumentList.Add(argument);
        foreach (var argument in new[] { typeof(DesktopItchWorkflowTests).Assembly.Location, "--itch-unbound-install-probe", root.RootPath, platform })
            start.ArgumentList.Add(argument);
        var (exit, stdout, stderr) = await CometProbeProgram.RunProcessAsync(start, TimeSpan.FromSeconds(30));
        Assert.True(exit == 0, stdout + stderr);
        var installed = Assert.Single(Assert.Single(await library.LoadAsync()).Items);
        Assert.Equal(product, StoreInstallationReceipt.Read(installed)?.StoreGameId);
        Assert.Equal("1.3 Beta", installed.CustomFields[CustomFieldKeyHelper.StoreItchDisplayVersion]);
        Assert.True(File.Exists(package));
        Assert.Equal(source.Receipt, Assert.Single(store.List(downloadSettings)).Receipt);
        using var completed = new DownloadQueueStore(queue);
        Assert.Equal(DownloadState.Completed, Assert.Single(completed.Load().Jobs).State);
    }

    internal static async Task<int> RunUnboundInstallProbeAsync(string directory, string platform)
    {
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(directory, "test.AppImage")), ("APPDIR", null));
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(directory, "manual-settings.json")))!;
        var library = new MediaDataService();
        var nodes = await library.LoadAsync();
        var node = Assert.Single(nodes);
        var item = Assert.Single(node.Items);
        var workspace = CreateWorkspace(settings, node) with
        {
            SaveLibraryAsync = async () => { await library.SaveJsonAsync(library.Serialize(nodes)); return true; }
        };
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(Path.Combine(directory, "State", "downloads.json"), errors, TimeProvider.System, itchDataRoot: directory);
        var workflow = new DesktopItchWorkflow(workspace, null, null, manager, errors);
        manager.Start(settings.Downloads, (execution, ct) => workflow.ExecuteInstallAsync(item, execution, ct));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            while (Assert.Single(manager.Snapshot()).Job.State is not (DownloadState.Completed or DownloadState.Failed))
                await Task.Delay(20, timeout.Token);
            Assert.Equal(DownloadState.Completed, Assert.Single(manager.Snapshot()).Job.State);
            var receipt = Assert.IsType<ItchInstallReceipt>(ItchUpdateTarget.Capture(item)!.ReadReceipt(directory));
            Assert.Null(receipt.Game);
            Assert.Null(receipt.Upload);
            var destination = Path.Combine(directory, "games", "Game");
            var launch = new ProcessStartInfo(platform == "linux" ? "/bin/sh" : Path.Combine(directory, "synthetic-wine"))
            {
                UseShellExecute = false, WorkingDirectory = destination
            };
            launch.ArgumentList.Add(Path.Combine(destination, receipt.Launch.Path));
            using var process = Process.Start(launch)!;
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            return 0;
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(301L)]
    public async Task ManualInstallationAndReplacementWithAnOptionalProviderBinding(long? upload)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var (store, settings, target) = ItchArchiveStoreTests.Configure(root);
        var node = new MediaNode("Library");
        var workspace = CreateWorkspace(new AppSettings { Downloads = settings }, node);
        var errors = new RecordingErrorService();
        var downloads = new DownloadManagerService(root.GetPath("queue.json"), errors, TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(workspace, null, null, downloads, errors);
        var product = Guid.NewGuid().ToString("N");
        var item = new MediaItem { Title = "Independent game", Source = "itch.io", CustomFields = new()
        {
            [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch,
            [CustomFieldKeyHelper.StoreItchArchiveProduct] = product
        }};
        node.Items.Add(item);
        var first = await Import("first", "1.0", new(null));
        var destination = Path.Combine(root.CreateDirectory("games"), "Game");
        var plan = ItchDownloadPlan.Create(root.RootPath, first.Selection, null, destination) with { ArchivedSource = first.Source };
        var job = new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Itch, DownloadKind.Installation, "", false, false,
            true, DownloadState.Queued, Platform: "linux", StoreGameId: product, Itch: plan);
        Assert.True(DownloadQueueStore.IsValid(job));
        Assert.Equal(DownloadState.Completed, (await workflow.ExecuteInstallAsync(item, new(job, settings, true, _ => { }, () => true), default)).State);
        var previous = Assert.IsType<ItchInstallReceipt>(ItchUpdateTarget.Capture(item)!.ReadReceipt(root.RootPath));
        Assert.Null(previous.Game);
        item.CustomFields[CustomFieldKeyHelper.StoreItchDisplayVersion] = "My installed copy";
        store.SetVersion(settings, first, "Archive-only change");
        Assert.Equal("My installed copy", item.CustomFields[CustomFieldKeyHelper.StoreItchDisplayVersion]);
        Assert.Equal(previous.Sha256, item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
        var second = await Import("second", "2.0", new(207L, upload));
        Assert.True(DesktopItchWorkflow.CanReplaceFromArchive(previous, second.Receipt, second.Association.GameId));
        var inode = LinuxFileSystemHelper.ReadEntryIdentity(destination)!.Value.Inode;
        var replacement = new ItchReplacement(previous.Job, previous.Sha256, inode, previous.Upload, previous.Build, null, ConfirmedOlder: upload != null);
        var update = job with { Id = Guid.NewGuid(), Kind = DownloadKind.Update, Itch =
            ItchDownloadPlan.Create(root.RootPath, second.Selection, null, destination, replacement: replacement, storedReplacementPath: "games/Game")
            with { ArchivedSource = second.Source }};
        Assert.True(DownloadQueueStore.IsValid(update));
        var wrongSource = update.Itch!.ArchivedSource! with { Sha256 = new string('F', 64) };
        var failed = update with { Id = Guid.NewGuid(), Itch = update.Itch with { ArchivedSource = wrongSource } };
        Assert.Equal(DownloadState.Failed, (await workflow.ExecuteInstallAsync(item, new(failed, settings, true, _ => { }, () => true), default)).State);
        Assert.Equal("My installed copy", item.CustomFields[CustomFieldKeyHelper.StoreItchDisplayVersion]);
        Assert.Equal(previous.Sha256, item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
        Assert.Equal(DownloadState.Completed, (await workflow.ExecuteInstallAsync(item, new(update, settings, true, _ => { }, () => true), default)).State);
        var installed = Assert.IsType<ItchInstallReceipt>(ItchUpdateTarget.Capture(item)!.ReadReceipt(root.RootPath));
        Assert.Equal(second.Receipt.Generation, installed.ArchiveGeneration);
        Assert.Equal(product, installed.ProductKey);
        Assert.Equal(upload, installed.Upload);
        Assert.Equal("2.0", item.CustomFields[CustomFieldKeyHelper.StoreItchDisplayVersion]);
        Assert.Equal(installed.Sha256, item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion]);
        Assert.Single(node.Items);
        Assert.True(DesktopItchWorkflow.HasUninstallAction(item));
        Assert.Equal(2, store.List(settings).Length);

        async Task<ItchArchiveStore.Entry> Import(string payload, string version, ItchArchiveAssociation association)
        {
            var path = ItchArchiveStoreTests.CreateZip(root.CreateDirectory("archive/" + payload), "#!/bin/sh\nexit 0\n# " + payload, payload + ".zip");
            var importPlan = ItchArchiveStoreTests.ImportPlan(root, target, path) with { UploadId = association.UploadId,
                BuildId = association.BuildId };
            importPlan = importPlan with { Archive = importPlan.Archive! with { Association = association, ManualVersion = version } };
            var import = ItchArchiveStoreTests.Order(importPlan) with { StoreGameId = product };
            Assert.True(DownloadQueueStore.IsValid(import));
            Assert.Equal(DownloadState.Completed, (await workflow.ExecuteArchiveAsync(new(import, settings, true, _ => { }, () => true), default)).State);
            return Assert.Single(store.ListProduct(settings, product), entry => entry.Receipt.Generation == import.Id);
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
        var archived = Assert.Single(store.Browse(downloadSettings).Packages);
        Assert.Equal(archived.Generation, ItchUpdateTarget.Capture(jobTitle)!.ReadReceipt(root.RootPath)!.ArchiveGeneration);
        Assert.True(File.Exists(original));
        Assert.NotNull(StoreInstallationReceipt.Read(jobTitle));
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, false, false, true, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, true, false, true, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(false, true, true, true, true)]
    public async Task F25_F26_RealArchiveQueuePublishesOnceAndReusesSourceForLibraryInstallation(bool identical, bool alreadyRunning, bool pauseArchive, bool automaticRemoval, bool revokeDuringTransfer)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var first = automaticRemoval
            ? await ItchArchiveStoreTests.F26Publish(root, store, downloadSettings, ItchArchiveStoreTests.F26Plan(target, 90, 5, architecture: "amd64", version: "1.3"), "old")
            : await ItchArchiveStoreTests.F24Publish(root, store, downloadSettings, target, "first", "old", 90, 5);
        if (automaticRemoval) downloadSettings = store.AllowFutureCleanup(downloadSettings);
        var path = identical ? Path.Combine(first.Directory.Path, Path.GetFileName(first.Receipt.PackagePath)) :
            ItchArchiveStoreTests.CreateZip(root.CreateDirectory("source"), "new", "game.zip");
        var bytes = File.ReadAllBytes(path);
        var transfers = 0;
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new F25DownloadHandler(async ct =>
        {
            Interlocked.Increment(ref transfers);
            requested.TrySetResult();
            if (alreadyRunning) await release.Task.WaitAsync(ct);
            return new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var upload = ItchArchiveStoreTests.F24Wharf(17, 10, 6);
        var provider = ItchArchiveStoreTests.F24Provider(root, http, (_, _) =>
            Task.FromResult(ItchArchiveStoreTests.F24Uploads(upload)));
        var checks = new List<ItchArchiveCheck>();
        long account = 0;
        Guid session = default;
        await store.CheckUpdatesAsync(downloadSettings, provider, "2", batch => checks.AddRange(batch.Checks), timeout.Token,
            (id, current) => (account, session) = (id, current), prepareDownload: true);
        var plan = Assert.Single(store.UpdatePlans(downloadSettings, target, provider.ArchiveAccountContext!, account, session, "2", checks, timeout.Token));
        var node = new MediaNode("Library");
        var workspace = CreateWorkspace(new() { Downloads = downloadSettings }, node);
        var manager = new DownloadManagerService(root.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(workspace, provider, null, manager, new RecordingErrorService());
        var item = DesktopItchWorkflow.CreateItem(new StoreGameRecord(StoreProviderIds.Itch, "2", "Test game", "Linux", null));
        node.Items.Add(item);
        var destination = Path.Combine(root.CreateDirectory("games"), "Game");
        var installation = ItchDownloadPlan.Create(root.RootPath, new(account, session, ItchUpload.Parse(upload), "linux"), null, destination);
        manager.Start(downloadSettings, (execution, ct) => execution.Job.Itch!.Archive?.Only == true
            ? workflow.ExecuteArchiveAsync(execution, ct) : workflow.ExecuteInstallAsync(item, execution, ct));
        try
        {
            if (!alreadyRunning) manager.ToggleQueuePause();
            Assert.True(manager.Enqueue(item.Id, DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "2", itch: installation));
            if (alreadyRunning) await requested.Task.WaitAsync(timeout.Token);
            Assert.Equal(1, manager.EnqueueItchArchives([("2", "linux", plan)]));
            Assert.Equal(0, manager.EnqueueItchArchives([("2", "linux", plan)]));
            var archiveJob = manager.Snapshot().Single(row => row.Job.Kind == DownloadKind.OfflineInstaller).Job;
            if (pauseArchive) Assert.True(manager.Change(archiveJob.Id, DownloadAction.Pause));
            if (revokeDuringTransfer)
            {
                downloadSettings = downloadSettings.ProtectItchPackages();
                workspace.Settings.Downloads = downloadSettings;
                manager.UpdateSettings(downloadSettings);
            }
            var shouldRemove = automaticRemoval && !revokeDuringTransfer && !identical;
            if (alreadyRunning) release.TrySetResult();
            else
            {
                Assert.Equal(DownloadKind.OfflineInstaller, manager.Snapshot()[0].Job.Kind);
                manager.ToggleQueuePause();
            }
            if (pauseArchive)
            {
                while (manager.Snapshot().Single(row => row.Job.ItemId == item.Id).Job.State != DownloadState.Completed)
                    await Task.Delay(20, timeout.Token);
                Assert.Equal(DownloadState.Paused, manager.Snapshot().Single(row => row.Job.Id == archiveJob.Id).Job.State);
                if (shouldRemove) await WaitForCleanup();
                Assert.Equal(ItchArchiveUpdateStatus.Current, store.CheckOrder(downloadSettings, plan.Archive!, timeout.Token).Status);
                Assert.True(manager.Change(archiveJob.Id, DownloadAction.Resume));
            }
            while (manager.Snapshot().Any(row => row.Job.State is not (DownloadState.Completed or DownloadState.Failed)))
                await Task.Delay(20, timeout.Token);
            Assert.All(manager.Snapshot(), row => Assert.Equal(DownloadState.Completed, row.Job.State));
            Assert.Equal(1, transfers);
            if (shouldRemove) await WaitForCleanup();
            Assert.Equal(identical || shouldRemove ? 1 : 2, store.List(downloadSettings).Length);
            Assert.Equal(!shouldRemove, File.Exists(Path.Combine(first.Directory.Path, Path.GetFileName(first.Receipt.PackagePath))));
            Assert.Equal(ItchArchiveUpdateStatus.Current, store.CheckOrder(downloadSettings, plan.Archive!, timeout.Token).Status);
            Assert.Equal(10, ItchUpdateTarget.Capture(item)!.ReadReceipt(root.RootPath)!.Build);
            Assert.Single(node.Items);
        }
        finally { await manager.StopAsync(); manager.Release(); }

        async Task WaitForCleanup()
        {
            while (true)
            {
                try
                {
                    var manifest = store.Browse(downloadSettings);
                    if (manifest.Cleanup == null && manifest.Packages.Length == 1) return;
                }
                catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException) { }
                await Task.Delay(20, timeout.Token);
            }
        }
    }

    private sealed class F25DownloadHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(cancellationToken);
    }

    [Fact]
    public async Task F26_CombinedArchiveDownloadRetiresPredecessorBeforeInstallationBegins()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (store, downloadSettings, target) = ItchArchiveStoreTests.Configure(root);
        var first = await ItchArchiveStoreTests.F26Publish(root, store, downloadSettings,
            ItchArchiveStoreTests.F26Plan(target, 90, 5, architecture: "amd64", version: "1.3"), "old");
        downloadSettings = store.AllowFutureCleanup(downloadSettings);
        var oldPath = Path.Combine(first.Directory.Path, Path.GetFileName(first.Receipt.PackagePath));
        var bytes = File.ReadAllBytes(ItchArchiveStoreTests.CreateZip(root.CreateDirectory("source"), "new", "game.zip"));
        using var http = new HttpClient(new F25DownloadHandler(_ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new ByteArrayContent(bytes) })));
        var upload = ItchArchiveStoreTests.F24Wharf(17, 10, 6);
        var provider = ItchArchiveStoreTests.F24Provider(root, http, (_, _) => Task.FromResult(ItchArchiveStoreTests.F24Uploads(upload)));
        var packages = await provider.GetPackagesAsync(2, timeout.Token);
        var selection = new ItchPackageSelection(packages.AccountId, packages.Session, Assert.Single(packages.Uploads), "linux");
        var node = new MediaNode("Library");
        var workspace = CreateWorkspace(new() { Downloads = downloadSettings }, node);
        var manager = new DownloadManagerService(root.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: root.RootPath);
        var workflow = new DesktopItchWorkflow(workspace, provider, null, manager, new RecordingErrorService());
        var item = DesktopItchWorkflow.CreateItem(new StoreGameRecord(StoreProviderIds.Itch, "2", "Test game", "Linux", null));
        node.Items.Add(item);
        var destination = Path.Combine(root.CreateDirectory("games"), "Game");
        var installation = ItchDownloadPlan.Create(root.RootPath, selection, null, destination) with
        {
            Archive = new(target, "Readable Game", ItchArchiveOffer.From(selection.Upload), Only: false)
        };
        var didInstall = false;
        manager.Start(downloadSettings, (execution, ct) => workflow.ExecuteInstallAsync(item, execution with
        {
            BeginInstallation = () =>
            {
                Assert.False(File.Exists(oldPath));
                Assert.Single(store.Browse(downloadSettings).Packages);
                didInstall = true;
                return execution.BeginInstallation();
            }
        }, ct));
        try
        {
            Assert.True(manager.Enqueue(item.Id, DownloadStore.Itch, DownloadKind.Installation, platform: "linux", storeGameId: "2", itch: installation));
            while (manager.Snapshot().Single().Job.State is not (DownloadState.Completed or DownloadState.Failed))
                await Task.Delay(20, timeout.Token);
            Assert.True(didInstall);
            Assert.Equal(DownloadState.Completed, Assert.Single(manager.Snapshot()).Job.State);
            Assert.Equal(10, ItchUpdateTarget.Capture(item)!.ReadReceipt(root.RootPath)!.Build);
        }
        finally { await manager.StopAsync(); manager.Release(); }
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
