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
    [InlineData(true, "retry")]
    [InlineData(false, "retry")]
    [InlineData(true, "changed")]
    [InlineData(true, "missing")]
    [InlineData(false, "declined")]
    [InlineData(false, "published")]
    [InlineData(false, "busy")]
    [InlineData(false, "space")]
    [InlineData(false, "readonly")]
    [InlineData(false, "concurrent")]
    [InlineData(false, "medium-missing")]
    [InlineData(false, "medium-different")]
    [InlineData(false, "ownership-lost")]
    [InlineData(false, "reconfirmed")]
    [InlineData(false, "multiple")]
    [InlineData(true, "offer-changed")]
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
        var queuePath = root.GetPath("State", "downloads.json");
        using (var queue = new DownloadQueueStore(queuePath))
        {
            _ = queue.Load();
            var jobs = scenario == "busy" ? new[] { new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Gog,
                DownloadKind.Update, revision, false, false, false, DownloadState.Paused, Platform: "linux", StoreGameId: "123") } : [];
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
        if (scenario == "published")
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
            "medium-missing" or "medium-different" or "ownership-lost" or "offer-changed")
        {
            Assert.Equal(scenario != "missing", File.Exists(result.DownloadedPackage!.EntryFilePath));
            Assert.Empty((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts);
            return;
        }
        var overview = await new GogArchiveManifestStore().LoadOverviewAsync(settings);
        Assert.Equal(revisions.Order(), overview.Receipts.Select(archived => archived.PackageRevision).Order());
        Assert.All(overview.Receipts, archived => Assert.Equal("Game (2)", archived.Assignment.RelativePath));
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
        var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
        try
        {
            manager.Start(settings, (_, _) => throw new InvalidOperationException("No transfer or installation expected."),
                gogStagingTransfer: mode == "cleanup" ? action => { action(); return Task.CompletedTask; } : null);
            manager.SetPublishedInstallations([StoreInstallationReceipt.Read(item)!]);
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
            var pendingArchives = manager.PendingDirectArchives(item.Id);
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
            using var changedOffer = mode == "offer-changed" ? new GogArchiveInventoryTests.Fixture(["123"], ["123"]) : null;
            if (changedOffer != null)
            {
                changedOffer.AddProduct("123", "Game", [], changedOffer.Group("linux", "en", "fixture-group", "3.0",
                    changedOffer.Part("installer.sh", "newer provider bytes")));
                await changedOffer.SignInAsync();
                workflow = new GogInstallerWorkflowService(changedOffer.Installer,
                    new GogInstallerExecutionService(new GogInstallerProcessService(), Path.Combine(profile, "Library")),
                    new ProtonPrefixRelocationService(Path.Combine(profile, "Library"), new AppSettings()), Path.Combine(profile, "installer-logs"));
            }
            var decisionReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowDecision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> Retry() => manager.RetryDirectGogArchiveAsync(pending, (release, selection, current) =>
                workflow.RetryDirectArchiveAsync(release, selection, item.Title, item.Title,
                    mode == "offer-changed" ? null : item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion), "en", current,
                    async path =>
                    {
                        if (mode == "concurrent")
                        {
                            decisionReached.TrySetResult();
                            await allowDecision.Task;
                        }
                        return mode != "declined";
                    }, default));
            if (mode is "changed" or "missing" or "declined" or "busy" or "space" or "readonly" or
                "medium-missing" or "medium-different" or "ownership-lost" or "offer-changed")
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
