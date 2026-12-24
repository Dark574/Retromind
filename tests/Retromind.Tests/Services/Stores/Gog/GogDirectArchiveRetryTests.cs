using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallerWorkflowServiceTests
{
    [Theory]
    [InlineData("automatic", 1)]
    [InlineData("automatic", 2)]
    [InlineData("retry", 1)]
    [InlineData("retry", 2)]
    [InlineData("medium-missing", 1)]
    [InlineData("cancel-before", 1)]
    [InlineData("partial-dlcs", 2)]
    public async Task F28G_DirectDlcArchiveUsesTheExistingBaseAndRecoversWithoutInstallingAgain(string scenario, int count)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("Library", "Games", "Game");
        var executable = root.CreateFile("Library/Games/Game/game.x86_64", "base");
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, target, executable, portable: true);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Archive", KeepGogInstallers = true });
        using var archive = new GogArchiveCleanupTests.Fixture(root: root, confirmed: settings, enableCleanup: false);
        var baseReceipt = await archive.AdoptInPlace(productId: "123", folder: "Game", version: "1.0", installer: "base.sh", explicitBinding: true);
        var basePackage = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Game", "1.0",
            [VerifiedInstallerFile("https://unused.invalid/base.sh", archive.PartPath(baseReceipt))]) { Language = "en", GroupId = "fixture-group" };
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = "linux";
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = basePackage.Version;
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledInstallerSignature] = GogInstallerFingerprint.BuildSignature(basePackage);
        item.CustomFields[CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage] = "en";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = Guid.NewGuid().ToString("N");
        var before = Assert.Single((await archive.Store.LoadAsync(settings)).Assignments);
        var releases = new List<GogQueuedStagingRelease>();
        var stages = new List<string>();
        var installed = new Dictionary<string, DateTime>();
        var retained = new List<string>();
        var dlcs = new List<GogDlcInstallationState>();
        for (var i = 0; i < count; i++)
        {
            var id = (124 + i).ToString();
            var name = "expansion-" + id;
            var source = CreateInstallerScript(root.CreateDirectory("fixture-" + id));
            var renamed = Path.Combine(Path.GetDirectoryName(source)!, name + ".sh");
            File.Move(source, renamed);
            File.WriteAllText(renamed, File.ReadAllText(renamed).Replace("game.x86_64", name + ".dat"));
            var package = new GogInstallerPackage(id, GogInstallPlatform.Linux, name, "1.0",
                [VerifiedInstallerFile("https://unused.invalid/dlc.sh", renamed)])
                { BaseProductId = "123", ProductTitle = name, Language = "en", GroupId = "dlc-group" };
            var stage = Path.Combine(target, ".retromind-gog-installers", "dlc", id, "linux", GogInstallerArchive.GetRevision(package));
            var handler = new DlcDownloadHandler(File.ReadAllBytes(renamed));
            using var http = new HttpClient(handler);
            var result = await CreateService(root.RootPath, http).RunAsync(new(item, "123", target, GogInstallPlatform.Linux,
                package, stage, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, true,
                scenario == "automatic" ? settings : settings with { GogArchiveDirectory = "DetachedArchive" }), _ => { });
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(scenario != "automatic", result.ArchivePending);
            Assert.Equal(1, handler.Requests);
            var state = new GogDlcInstallationState { ProductId = id, Title = name, Platform = "linux", InstalledVersion = package.Version,
                InstalledProviderSignature = GogInstallerFingerprint.BuildSignature(package), InstallationReceipt = Guid.NewGuid().ToString("N") };
            dlcs.Add(state);
            item.GogDlcInstallations = dlcs.ToList();
            var output = Path.Combine(target, name + ".dat");
            installed.Add(output, File.GetLastWriteTimeUtc(output));
            Assert.Equal("game", File.ReadAllText(output));
            if (!result.ArchivePending) continue;
            var release = Assert.IsType<GogQueuedStagingRelease>(result.StagingUse!.CaptureRelease(item, "123", target,
                StoreInstallationReceipt.ReadDlc(item, state)!.Receipt!, settings, true, true));
            releases.Add(release with { Direct = release.Direct! with { Published = true } });
            result.StagingUse.TransferToQueue();
            retained.Add(result.DownloadedPackage!.EntryFilePath);
            stages.Add(stage);
        }
        if (releases.Count != 0)
        {
            using (var queue = new DownloadQueueStore(root.GetPath("State", "downloads.json")))
            {
                queue.Load();
                queue.Save([], true, pendingGogStaging: releases);
            }
            File.WriteAllText(root.GetPath("retry-settings.json"), JsonSerializer.Serialize(settings));
            File.WriteAllText(root.GetPath("retry-item.json"), JsonSerializer.Serialize(item));
            if (scenario == "medium-missing")
            {
                Directory.Move(archive.Archive, archive.Archive + "-detached");
                try { await RunProbe("medium-missing"); }
                finally { Directory.Move(archive.Archive + "-detached", archive.Archive); }
            }
            if (scenario == "cancel-before") await RunProbe("cancel-before");
            if (scenario == "partial-dlcs") File.AppendAllText(retained[0], "changed");
            await RunProbe(scenario == "partial-dlcs" ? "partial-dlcs" : count == 2 ? "multiple" : "retry");
            if (scenario != "partial-dlcs")
            {
                await RunProbe("cleanup");
                Assert.All(stages, path => Assert.False(Directory.Exists(path)));
            }
            else Assert.True(File.Exists(retained[0]));
        }

        var overview = await archive.Store.LoadOverviewAsync(settings);
        Assert.Empty(overview.Issues);
        Assert.Equal(before, overview.Manifest.Assignments.Single(entry => entry.ProductId == "123"));
        Assert.Equal(count + 1 - (scenario == "partial-dlcs" ? 1 : 0), overview.Receipts.Count);
        Assert.All(overview.Receipts.Where(receipt => receipt.Assignment.BaseProductId == "123"), receipt =>
        {
            Assert.False(receipt.Assignment.HasDirectoryScope);
            Assert.Equal("Game", receipt.SourceDirectory);
            Assert.Single(receipt.Assignment.BoundInstallers);
        });
        using (var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false))
        using (var model = new Retromind.ViewModels.GogArchiveInventoryViewModel(api.Inventory, () => settings,
                   () => Task.FromResult<string?>(null), _ => Task.FromResult(false), archive.Store))
        {
            var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"));
            var check = await health.CheckArchiveAsync(settings, default);
            model.SetLocalArchiveCheck(check);
            await model.LoadAssignments.ExecuteAsync(null);
            Assert.All(model.OverviewProducts.Where(product => product.Id != "123"), product =>
            {
                model.SelectedOverviewProduct = product;
                Assert.Equal(Retromind.ViewModels.GogArchiveInventoryViewModel.LocalStatusText(Retromind.ViewModels.GameArchiveLocalState.Ok), model.SelectedLocalStatus);
            });
        }
        Assert.Equal(count, Directory.GetFiles(root.GetPath("installer-logs"), "retromind-install.log", SearchOption.AllDirectories).Length);
        Assert.All(installed, file => Assert.Equal(file.Value, File.GetLastWriteTimeUtc(file.Key)));
        Assert.Equal("base", File.ReadAllText(executable));

        async Task RunProbe(string mode)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { typeof(GogInstallerWorkflowServiceTests).Assembly.Location,
                         "--gog-direct-archive-retry-probe", root.RootPath, mode }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
            }
            finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
        }
    }

    [Theory]
    [InlineData(true, "retry")]
    [InlineData(false, "retry")]
    [InlineData(true, "changed")]
    [InlineData(true, "missing")]
    [InlineData(false, "declined")]
    [InlineData(false, "published")]
    [InlineData(false, "published-busy")]
    [InlineData(false, "busy")]
    [InlineData(false, "space")]
    [InlineData(false, "readonly")]
    [InlineData(false, "concurrent")]
    [InlineData(false, "medium-missing")]
    [InlineData(false, "medium-different")]
    [InlineData(false, "ownership-lost")]
    [InlineData(false, "reconfirmed")]
    [InlineData(false, "multiple")]
    [InlineData(false, "multiple-dlc-failure")]
    [InlineData(true, "offer-changed")]
    [InlineData(true, "offer-json")]
    [InlineData(true, "offer-timeout")]
    [InlineData(true, "offer-link")]
    [InlineData(true, "offer-unauthorized")]
    [InlineData(true, "offer-cancelled")]
    [InlineData(false, "staging-nochange")]
    public async Task F28D_DirectArchiveRetrySurvivesProcessRestart(bool legacy, string scenario)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("Library", "Games", "Game");
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, target, Path.Combine(target, "game.x86_64"), portable: true);
        var original = CreateInstallerScript(root.CreateDirectory("fixture"));
        var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Game", "1.0",
            [VerifiedInstallerFile("https://unused.invalid/dlc.sh", original)])
            { ProductTitle = "Game", Language = "en", GroupId = "fixture-group" };
        var revision = GogInstallerArchive.GetRevision(package);
        var stage = root.CreateDirectory("Library", "Games", "Game", ".retromind-gog-installers", "123", "linux", revision);
        var historical = root.CreateFile("Archive/Game/fremd.sh", "unrelated historical installer");
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Archive", KeepGogInstallers = true });
        using var http = new HttpClient(new DlcDownloadHandler(File.ReadAllBytes(original)));
        var service = CreateService(root.RootPath, http);
        var result = await service.RunAsync(new(item, "123", target, GogInstallPlatform.Linux, package, stage,
            GogWindowsInstallerPreference.AutoPrefer64, false, false, false, true, true, settings,
            TrackBaseGameInstallation: true), _ => { });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ArchivePending);
        Assert.Equal(DownloadReason.GogArchiveFolderConflict, result.ArchiveFailure);
        var logfile = Assert.Single(Directory.GetFiles(root.GetPath("installer-logs"), "retromind-install.log", SearchOption.AllDirectories));
        Assert.Contains("GogArchiveFolderConflict", File.ReadAllText(logfile));
        GogInstallDirectorySafety.WriteMarker(target, item, incomplete: false);
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = "linux";
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = package.Version;
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledInstallerSignature] = GogInstallerFingerprint.BuildSignature(package);
        item.CustomFields[CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage] = "en";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = Guid.NewGuid().ToString("N");
        var applied = StoreInstallationReceipt.Read(item)!;
        var release = Assert.IsType<GogQueuedStagingRelease>(result.StagingUse!.CaptureRelease(item, "123", target,
            applied.Receipt!, settings, isDlc: false, awaitingArchive: true));
        release = release with { Direct = release.Direct! with { Published = true } };
        Assert.NotNull(release.Installer);
        if (legacy)
            release = release with { Installer = null, ProductTitle = null, ArchiveFailure = DownloadReason.None };
        if (scenario == "reconfirmed")
            release = release with { AwaitingArchive = release.AwaitingArchive! with { Identity = null } };
        var releases = new List<GogQueuedStagingRelease> { release };
        var stages = new List<string> { stage };
        var revisions = new List<string> { revision };
        var expectedContents = "game";
        GogInstallerStagingUse? secondUse = null;
        if (scenario == "multiple")
        {
            var laterSource = CreateInstallerScript(root.CreateDirectory("later-fixture"));
            File.WriteAllText(laterSource, File.ReadAllText(laterSource).Replace("printf 'game'", "printf 'game two'"));
            var laterPackage = package with { Version = "2.0", Files = [VerifiedInstallerFile("https://unused.invalid/dlc.sh", laterSource)] };
            var laterRevision = GogInstallerArchive.GetRevision(laterPackage);
            var laterStage = Path.Combine(target, ".retromind-gog-installers", "123", "linux", laterRevision);
            using var laterHttp = new HttpClient(new DlcDownloadHandler(File.ReadAllBytes(laterSource)));
            var later = await CreateService(root.RootPath, laterHttp).RunAsync(new(item, "123", target, GogInstallPlatform.Linux,
                laterPackage, laterStage, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, true, true,
                settings, TrackBaseGameInstallation: true), _ => { });
            Assert.True(later.Success, later.ErrorMessage);
            Assert.True(later.ArchivePending);
            GogInstallDirectorySafety.WriteMarker(target, item, incomplete: false);
            item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = laterPackage.Version;
            item.CustomFields[CustomFieldKeyHelper.StoreInstalledInstallerSignature] = GogInstallerFingerprint.BuildSignature(laterPackage);
            item.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = Guid.NewGuid().ToString("N");
            secondUse = later.StagingUse!;
            var laterRelease = Assert.IsType<GogQueuedStagingRelease>(secondUse.CaptureRelease(item, "123", target,
                StoreInstallationReceipt.Read(item)!.Receipt!, settings, false, true));
            releases.Add(laterRelease with { Direct = laterRelease.Direct! with { Published = true } });
            stages.Add(laterStage);
            revisions.Add(laterRevision);
            expectedContents = "game two";
        }
        if (scenario == "multiple-dlc-failure")
        {
            var dlcSource = CreateInstallerScript(root.CreateDirectory("dlc-fixture"));
            File.WriteAllText(dlcSource, File.ReadAllText(dlcSource).Replace("game.x86_64", "dlc.x86_64"));
            var dlcPackage = package with { GameId = "124", BaseProductId = "123", ProductTitle = "DLC",
                Files = [VerifiedInstallerFile("https://unused.invalid/dlc.sh", dlcSource)] };
            var dlcRevision = GogInstallerArchive.GetRevision(dlcPackage);
            var dlcStage = Path.Combine(target, ".retromind-gog-installers", "dlc", "124", "linux", dlcRevision);
            using var dlcHttp = new HttpClient(new DlcDownloadHandler(File.ReadAllBytes(dlcSource)));
            // Install with the archive detached so that the retained DLC is a genuine pending component.
            var detached = settings with { GogArchiveDirectory = "DetachedArchive" };
            var dlc = await CreateService(root.RootPath, dlcHttp).RunAsync(new(item, "123", target, GogInstallPlatform.Linux,
                dlcPackage, dlcStage, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, true,
                detached), _ => { });
            Assert.True(dlc.Success, dlc.ErrorMessage);
            Assert.True(dlc.ArchivePending);
            var state = new GogDlcInstallationState { ProductId = "124", Title = "DLC", Platform = "linux",
                InstalledVersion = dlcPackage.Version, InstalledProviderSignature = GogInstallerFingerprint.BuildSignature(dlcPackage),
                InstallationReceipt = Guid.NewGuid().ToString("N") };
            item.GogDlcInstallations = [state];
            secondUse = dlc.StagingUse!;
            var dlcRelease = Assert.IsType<GogQueuedStagingRelease>(secondUse.CaptureRelease(item, "123", target,
                StoreInstallationReceipt.ReadDlc(item, state)!.Receipt!, settings, true, true));
            releases.Insert(0, dlcRelease with { Direct = dlcRelease.Direct! with { Published = true } });
            revisions.Add(dlcRevision);
            stages.Add(dlcStage);
            File.AppendAllText(dlc.DownloadedPackage!.EntryFilePath, "changed DLC installer");
        }
        var queuePath = root.GetPath("State", "downloads.json");
        using (var queue = new DownloadQueueStore(queuePath))
        {
            _ = queue.Load();
            var jobs = scenario is "busy" or "published-busy" ? new[] { new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Gog,
                DownloadKind.Update, revision, false, false, false, scenario == "busy" ? DownloadState.Paused : DownloadState.InstallationPending,
                PayloadReady: scenario == "published-busy", Platform: "linux", StoreGameId: "123", PayloadRevision: scenario == "published-busy" ? releases[0].PayloadRevision : null) } : [];
            queue.Save(jobs, true, pendingGogStaging: releases);
        }
        result.StagingUse.TransferToQueue();
        secondUse?.TransferToQueue();
        File.WriteAllText(root.GetPath("retry-settings.json"), JsonSerializer.Serialize(settings));
        File.WriteAllText(root.GetPath("retry-item.json"), JsonSerializer.Serialize(item));
        var installedFile = Path.Combine(target, "game.x86_64");
        var before = File.GetLastWriteTimeUtc(installedFile);
        if (scenario == "changed")
            File.AppendAllText(result.DownloadedPackage!.EntryFilePath, "changed");
        if (scenario == "missing")
            File.Delete(result.DownloadedPackage!.EntryFilePath);
        if (scenario == "ownership-lost")
        {
            var ownershipPath = Path.Combine(target, GogInstallDirectorySafety.MarkerFileName);
            var ownership = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ownershipPath))!;
            ownership["MediaItemId"] = "different-item";
            File.WriteAllText(ownershipPath, ownership.ToJsonString());
        }
        if (scenario is "published" or "published-busy")
        {
            var store = new GogArchiveManifestStore();
            var destination = await store.ResolveDestinationAsync(settings, GogArchiveVolume.Validate(settings),
                new("123", "Game", null), null, default);
            await store.PublishDownloadAsync(destination, package, result.DownloadedPackage!, null, null, default);
        }

        var archiveRoot = root.GetPath("Archive");
        var marker = Path.Combine(archiveRoot, GogArchiveVolume.MarkerName);
        var originalMarker = File.ReadAllText(marker);
        if (scenario == "medium-missing") Directory.Move(archiveRoot, archiveRoot + "-detached");
        if (scenario == "medium-different") File.WriteAllText(marker, Guid.NewGuid().ToString("N"));
        try { await RunProbe(scenario); }
        finally
        {
            if (scenario == "medium-missing") Directory.Move(archiveRoot + "-detached", archiveRoot);
            if (scenario == "medium-different") File.WriteAllText(marker, originalMarker);
        }
        Assert.Equal(before, File.GetLastWriteTimeUtc(installedFile));
        Assert.Equal(expectedContents, File.ReadAllText(installedFile));
        Assert.Equal("unrelated historical installer", File.ReadAllText(historical));
        Assert.Equal(revisions.Count, Directory.GetFiles(root.GetPath("installer-logs"), "retromind-install.log", SearchOption.AllDirectories).Length);
        if (scenario is "changed" or "missing" or "declined" or "busy" or "space" or "readonly" or
            "medium-missing" or "medium-different" or "ownership-lost" or "staging-nochange" || scenario.StartsWith("offer-", StringComparison.Ordinal))
        {
            Assert.Equal(scenario != "missing", File.Exists(result.DownloadedPackage!.EntryFilePath));
            Assert.Empty((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts);
            return;
        }
        if (scenario == "multiple-dlc-failure")
        {
            Assert.Equal("game", File.ReadAllText(Path.Combine(target, "dlc.x86_64")));
            Assert.Equal("123", Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts).Assignment.ProductId);
            Assert.True(Directory.Exists(stages[1]));
            return;
        }
        var overview = await new GogArchiveManifestStore().LoadOverviewAsync(settings);
        Assert.Equal(revisions.Order(), overview.Receipts.Select(archived => archived.PackageRevision).Order());
        Assert.All(overview.Receipts, archived => Assert.Equal("Game (2)", archived.Assignment.RelativePath));
        if (scenario == "published-busy")
        {
            Assert.All(stages, path => Assert.True(Directory.Exists(path)));
            using var queue = new DownloadQueueStore(queuePath);
            var state = queue.Load();
            Assert.Single(state.Jobs, job => job.State == DownloadState.InstallationPending);
            Assert.All(state.PendingGogStaging!, release => { Assert.Null(release.AwaitingArchive); Assert.NotNull(release.Archive); });
            queue.Save([], true, pendingGogStaging: state.PendingGogStaging);
        }
        await RunProbe("cleanup");
        Assert.All(stages, path => Assert.False(Directory.Exists(path)));
        await RunProbe("cleanup");
        Assert.Equal(revisions.Count, (await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts.Count);

        async Task RunProbe(string mode)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(typeof(GogInstallerWorkflowServiceTests).Assembly.Location);
            start.ArgumentList.Add("--gog-direct-archive-retry-probe");
            start.ArgumentList.Add(root.RootPath);
            start.ArgumentList.Add(mode);
            using var process = Process.Start(start)!;
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
            }
            finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
        }
    }

    internal static async Task<int> RunDirectArchiveRetryProbe(string profile, string mode)
    {
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(profile, "Retromind.AppImage")));
        var settings = JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(Path.Combine(profile, "retry-settings.json")))!;
        var item = JsonSerializer.Deserialize<MediaItem>(File.ReadAllText(Path.Combine(profile, "retry-item.json")))!;
        var queuePath = Path.Combine(profile, "State", "downloads.json");
        var synced = 0;
        var checks = new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true, SingleWriter = true };
        var work = System.Threading.Channels.Channel.CreateUnbounded<int>(checks);
        var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System,
            queueCheckpoint: stage => { if (stage == DownloadQueueCheckpoint.Synced) Interlocked.Increment(ref synced); });
        try
        {
            manager.Start(settings, (_, _) => throw new InvalidOperationException("No transfer or installation expected."),
                gogStagingTransfer: mode is "cleanup" or "staging-nochange" ? action =>
                {
                    var before = Volatile.Read(ref synced);
                    action();
                    work.Writer.TryWrite(Volatile.Read(ref synced) - before);
                    return Task.CompletedTask;
                } : null);
            manager.SetPublishedInstallations([StoreInstallationReceipt.Read(item)!, .. (item.GogDlcInstallations ?? [])
                .Select(state => StoreInstallationReceipt.ReadDlc(item, state)).OfType<InstalledGameVersion>()]);
            if (mode == "staging-nochange")
            {
                var first = await work.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                manager.RequestArchiveCleanup();
                var second = await work.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, first + second);
                Assert.Single(manager.PendingDirectArchives(item.Id));
                return 0;
            }
            if (mode == "cleanup")
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    var state = JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllBytes(queuePath))!;
                    if (state.PendingGogStaging is not { Count: > 0 }) return 0;
                    await Task.Delay(50);
                }
                return 1;
            }
            if (mode == "published-busy")
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    if (manager.PendingDirectArchives(item.Id).Length == 0)
                    {
                        Assert.Equal(DownloadState.InstallationPending, Assert.Single(manager.Snapshot()).Job.State);
                        return 0;
                    }
                    await Task.Delay(50);
                }
                throw new InvalidOperationException("The exact archive publication was not reconciled while the prepared job retained its source.");
            }
            var pendingArchives = manager.PendingDirectArchives(item.Id);
            if (mode == "partial-dlcs")
            {
                Assert.Equal(2, pendingArchives.Length);
                var partialWorkflow = CreateService(profile);
                Task<bool> RetryComponent(GogQueuedStagingRelease component) => manager.RetryDirectGogArchiveAsync(component,
                    (release, selection, current) => partialWorkflow.RetryDirectArchiveAsync(release, selection, release.ProductTitle!,
                        item.Title, null, null, current, _ => throw new InvalidOperationException("No new folder expected."), default));
                var broken = pendingArchives.Single(release => release.GameId == "124");
                var error = await Assert.ThrowsAnyAsync<IOException>(() => RetryComponent(broken));
                Assert.Equal(DownloadReason.GogArchiveStagingProtected, GogArchivePublication.FailureReason(error));
                Assert.True(await RetryComponent(pendingArchives.Single(release => release.GameId == "125")));
                Assert.Equal("124", Assert.Single(manager.PendingDirectArchives(item.Id)).GameId);
                return 0;
            }
            if (mode == "multiple-dlc-failure")
            {
                Assert.Equal(2, pendingArchives.Length);
                var multipleWorkflow = CreateService(profile);
                Task<bool> RetryComponent(GogQueuedStagingRelease component) => manager.RetryDirectGogArchiveAsync(component,
                    (release, selection, current) => multipleWorkflow.RetryDirectArchiveAsync(release, selection,
                        release.ProductTitle!, item.Title, null, null, current, _ => Task.FromResult(true), default));
                var dlc = pendingArchives.Single(component => component.Direct!.IsDlc);
                var error = await Assert.ThrowsAnyAsync<IOException>(() => RetryComponent(dlc));
                Assert.Equal(DownloadReason.GogArchiveStagingProtected, GogArchivePublication.FailureReason(error));
                Assert.True(await RetryComponent(pendingArchives.Single(component => !component.Direct!.IsDlc)));
                Assert.Equal("124", Assert.Single(manager.PendingDirectArchives(item.Id)).GameId);
                return 0;
            }
            if (mode == "multiple")
            {
                Assert.Equal(2, pendingArchives.Length);
                var multipleWorkflow = CreateService(profile);
                foreach (var old in pendingArchives)
                    Assert.True(await manager.RetryDirectGogArchiveAsync(old, (release, selection, current) =>
                        multipleWorkflow.RetryDirectArchiveAsync(release, selection, item.Title, item.Title,
                            null, null, current, _ => Task.FromResult(true), default)));
                Assert.Empty(manager.PendingDirectArchives(item.Id));
                Assert.Empty(manager.Snapshot());
                return 0;
            }
            var pending = Assert.Single(pendingArchives);
            var workflow = CreateService(profile, checkpoint: (step, _) =>
            {
                if (step == GogArchivePublicationStep.CopyFile && mode is "space" or "readonly")
                    throw new IOException("Synthetic storage failure", mode == "space" ? 28 : 30);
            });
            using var cancellation = new CancellationTokenSource();
            using var changedOffer = mode.StartsWith("offer-", StringComparison.Ordinal) ? new GogArchiveInventoryTests.Fixture(["123"], ["123"]) : null;
            if (changedOffer != null)
            {
                changedOffer.AddProduct("123", "Game", [], changedOffer.Group("linux", "en", "fixture-group", "3.0",
                    changedOffer.Part("installer.sh", "newer provider bytes")));
                await changedOffer.SignInAsync();
                if (mode == "offer-json")
                    changedOffer.Responses["/products/123"] = () => new(System.Net.HttpStatusCode.OK) { Content = new StringContent("{") };
                if (mode == "offer-link")
                    changedOffer.Responses["/products/123"] = () => new(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("{\"downloads\":{\"installers\":[{\"os\":\"linux\",\"language\":\"en\",\"version\":\"1.0\",\"files\":[{\"size\":1},{\"downlink\":\"https://api.gog.com/files/test\"}]}]}}") };
                if (mode == "offer-timeout")
                    changedOffer.BeforeRequest = (path, _) => path == "/products/123" ? throw new TaskCanceledException("timeout") : Task.CompletedTask;
                if (mode == "offer-cancelled")
                    changedOffer.BeforeRequest = (path, _) =>
                    {
                        if (path == "/products/123")
                        {
                            cancellation.Cancel();
                            cancellation.Token.ThrowIfCancellationRequested();
                        }
                        return Task.CompletedTask;
                    };
                if (mode == "offer-unauthorized")
                    changedOffer.Responses["/products/123"] = () => new(System.Net.HttpStatusCode.Unauthorized);
                workflow = new GogInstallerWorkflowService(changedOffer.Installer,
                    new GogInstallerExecutionService(new GogInstallerProcessService(), Path.Combine(profile, "Library")),
                    new ProtonPrefixRelocationService(Path.Combine(profile, "Library"), new AppSettings()), Path.Combine(profile, "installer-logs"));
            }
            var decisionReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowDecision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> Retry() => manager.RetryDirectGogArchiveAsync(pending, (release, selection, current) =>
                workflow.RetryDirectArchiveAsync(release, selection, item.Title, item.Title,
                    changedOffer != null ? null : item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion), "en", current,
                    async path =>
                    {
                        if (mode == "concurrent")
                        {
                            decisionReached.TrySetResult();
                            await allowDecision.Task;
                        }
                        return mode != "declined";
                    }, cancellation.Token));
            if (mode == "cancel-before")
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Retry);
                Assert.Single(manager.PendingDirectArchives(item.Id));
                return 0;
            }
            if (mode == "offer-cancelled")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Retry);
                Assert.Single(manager.PendingDirectArchives(item.Id));
                Assert.DoesNotContain(changedOffer!.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
                return 0;
            }
            if (mode is "changed" or "missing" or "declined" or "busy" or "space" or "readonly" or
                "medium-missing" or "medium-different" or "ownership-lost" || changedOffer != null)
            {
                var error = await Assert.ThrowsAnyAsync<IOException>(Retry);
                Assert.Equal(mode switch
                {
                    "declined" => DownloadReason.GogArchiveFolderConflict,
                    "busy" => DownloadReason.ArchiveBusy,
                    "space" => DownloadReason.ArchiveSpace,
                    "readonly" => DownloadReason.GogArchiveReadOnly,
                    "medium-missing" => DownloadReason.ArchiveVolumeMissing,
                    "medium-different" => DownloadReason.ArchiveVolumeDifferent,
                    "offer-changed" => DownloadReason.GogOfferChanged,
                    "offer-json" or "offer-link" => DownloadReason.ProviderCheckFailed,
                    "offer-timeout" => DownloadReason.NetworkFailure,
                    "offer-unauthorized" => DownloadReason.SignIn,
                    _ => DownloadReason.GogArchiveStagingProtected
                }, GogArchivePublication.FailureReason(error));
                Assert.Single(manager.PendingDirectArchives(item.Id));
                if (changedOffer != null)
                {
                    Assert.Contains("/products/123", changedOffer.RequestPaths);
                    Assert.DoesNotContain(changedOffer.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
                }
            }
            else
            {
                var running = Retry();
                if (mode == "concurrent")
                {
                    await decisionReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    try
                    {
                        var busy = await Assert.ThrowsAsync<GogArchivePublicationDeferred>(Retry);
                        Assert.Equal(DownloadReason.ArchiveBusy, busy.Reason);
                    }
                    finally { allowDecision.TrySetResult(); }
                }
                Assert.True(await running);
                Assert.Empty(manager.PendingDirectArchives(item.Id));
                Assert.False(await Retry());
            }
            Assert.Equal(mode == "busy" ? 1 : 0, manager.Snapshot().Length);
            return 0;
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }
}
