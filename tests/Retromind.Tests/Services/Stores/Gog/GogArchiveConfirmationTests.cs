using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveConfirmationTests
{
    [Theory]
    [InlineData("1446930743", "windows", 2, 2)]
    [InlineData("1453298883", "linux", 1, 3)]
    [InlineData("1347700224", "windows", 9, 3)]
    public async Task PreparedInstallerAndRepublishedGenerationReuseHistoricalPackage(string id, string platform, int parts, int schema)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = await Fixture.CreateAsync(root, id, platform, parts);
        fixture.SetHistoricalReceipt(schema);
        var historical = File.ReadAllBytes(fixture.Marker);
        var before = fixture.Api.RequestPaths.Count;
        var prepared = await fixture.Api.Installer.DownloadInstallerPackageAsync(fixture.Package, fixture.Staging, null, null, null, default,
            archiveDirectory: fixture.Destination.FullPath, registeredArchive: fixture.Destination,
            archiveVolume: fixture.Destination.Volume, requireCachedPayload: true, preparedPayloadRevision: fixture.Job.PayloadRevision,
            protectArchiveStaging: true, prepareForInstallation: true);
        Assert.Equal(parts, prepared.DownloadedFiles.Count);
        GogStagingArchiveProof? proof = null;
        await fixture.Store.PublishDownloadAsync(fixture.Destination, fixture.Package, prepared, null, null, default,
            confirmed: confirmed => proof = confirmed);

        Assert.Equal(fixture.Archived, Assert.IsType<GogStagingArchiveProof>(proof).Path);
        Assert.Equal(historical, File.ReadAllBytes(fixture.Marker));
        Assert.DoesNotContain(fixture.Api.RequestPaths.Skip(before), IsInstallerTransfer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompletedInstallationRetryPersistsAcrossRestartAndDoesNotAdvanceCleanup(bool activeCleanup, bool missingEvidence)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = await Fixture.CreateAsync(root, "1446930743", "windows", 2, retainCleanup: activeCleanup);
        fixture.SetHistoricalReceipt(3);
        var staged = await fixture.PrepareLocalAsync();
        if (missingEvidence)
            File.Delete(Path.Combine(staged.StagingDirectory, GogStagingEvidence.Name));
        var receipt = File.ReadAllBytes(fixture.Marker);
        int before = fixture.Api.RequestPaths.Count;

        fixture.SaveCompletedJob();
        var unstarted = fixture.StartManager();
        Assert.True(Assert.Single(unstarted.Snapshot()).Job.GogArchivePendingAfterInstall);
        await unstarted.StopAsync();
        unstarted.Release();

        var restarted = fixture.StartManager();
        try
        {
            var job = Assert.Single(restarted.Snapshot()).Job;
            Assert.True(await restarted.HasCompletedGogArchiveAsync(job));
            Assert.True(await restarted.RetryCompletedGogArchiveAsync(job,
                (settings, current) => fixture.NewWorkflow().RetryCompletedArchiveAsync(job, settings, fixture.Installation, current, default)));
            var updated = Assert.Single(restarted.Snapshot()).Job;
            Assert.False(updated.GogArchivePendingAfterInstall);
            Assert.True(updated.ArchiveInstallApplied);
            Assert.Equal(missingEvidence ? GogArchiveRetryStatus.StagingProtected : GogArchiveRetryStatus.Confirmed, updated.GogArchiveRetry);
            Assert.False(await restarted.RetryCompletedGogArchiveAsync(updated,
                (_, _) => throw new InvalidOperationException("The finished retry cannot run again.")));
        }
        finally { await restarted.StopAsync(); restarted.Release(); }

        Assert.Equal(receipt, File.ReadAllBytes(fixture.Marker));
        Assert.Equal(missingEvidence, Directory.Exists(staged.StagingDirectory));
        using var queue = new DownloadQueueStore(fixture.QueuePath);
        var saved = queue.Load();
        Assert.False(Assert.Single(saved.Jobs).GogArchivePendingAfterInstall);
        Assert.Equal(fixture.Job, Assert.Single(saved.PendingArchiveJobs!));
        Assert.Equal(before, fixture.Api.RequestPaths.Count);
        Assert.Equal(2, (await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts.Count);
    }

    [Theory]
    [InlineData("explicit-zero")]
    [InlineData("chmod")]
    [InlineData("replaced")]
    [InlineData("missing")]
    [InlineData("sha256")]
    [InlineData("volume")]
    public async Task CompletedRetryDoesNotReleaseStagingWhenArchivedIdentityIsUnconfirmed(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = await Fixture.CreateAsync(root, "1446930743", "windows", 2);
        var staged = await fixture.PrepareLocalAsync();
        if (scenario == "explicit-zero")
            fixture.EditReceipt(json => json["files"]![0]!["fileIdentity"]!["mode"] = 0);
        else
            fixture.SetHistoricalReceipt(3);

        var archivePart = Path.Combine(fixture.Archived, fixture.Package.Files[0].FileName);
        switch (scenario)
        {
            case "chmod":
                File.SetUnixFileMode(archivePart, UnixFileMode.UserRead);
                break;
            case "replaced":
                var replacement = root.GetPath("replacement");
                File.Copy(archivePart, replacement);
                File.Move(replacement, archivePart, overwrite: true);
                break;
            case "missing":
                File.Move(archivePart, root.GetPath("retained-original"));
                break;
            case "sha256":
                fixture.EditReceipt(json => json["files"]![0]!["sha256"] = new string('A', 64));
                break;
            case "volume":
                File.WriteAllText(root.GetPath("Offline", GogArchiveVolume.MarkerName), Guid.NewGuid().ToString("N"));
                break;
        }

        await Assert.ThrowsAnyAsync<IOException>(() => fixture.RetryAsync());
        Assert.True(File.Exists(Path.Combine(fixture.Staging, GogStagingEvidence.Name)));
        Assert.All(staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("foreign-owner")]
    [InlineData("shared-directory")]
    [InlineData("second-candidate")]
    [InlineData("changed-part")]
    [InlineData("queued-staging")]
    public async Task ArchiveConfirmationKeepsUnownedOrAmbiguousStaging(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = await Fixture.CreateAsync(root, "1446930743", "windows", 2);
        var staged = await fixture.PrepareLocalAsync(queueJobId: scenario == "foreign-owner" ? Guid.NewGuid() : null);
        if (scenario == "second-candidate")
            Directory.CreateDirectory(fixture.Staging + ".pending-1");
        if (scenario == "changed-part")
            File.WriteAllText(staged.EntryFilePath, "User content");
        string? queued = null;
        if (scenario == "queued-staging")
        {
            queued = Path.Combine(GogInstallerArchive.GetKnownStagingDirectory(fixture.Job)!, "retained.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(queued)!);
            File.WriteAllText(queued, "Another task's bytes");
        }

        var result = await fixture.NewWorkflow().RetryCompletedArchiveAsync(fixture.Job, fixture.Settings,
            scenario == "shared-directory" ? null : fixture.Installation, () => true, default);
        Assert.Equal(GogArchiveRetryStatus.StagingProtected, result);
        if (queued != null)
            Assert.Equal("Another task's bytes", File.ReadAllText(queued));
        else
            Assert.All(staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("receipt")]
    [InlineData("after-confirmation")]
    public async Task InterruptedConfirmationKeepsStagingUntilDurableRetry(string point)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = await Fixture.CreateAsync(root, "1446930743", "windows", 2);
        fixture.SetHistoricalReceipt(3);
        var staged = await fixture.PrepareLocalAsync();
        var reached = false;
        fixture.Api.Installer.ArchivePublicationCheckpoint = (step, name) =>
        {
            if (point == "file" && step == GogArchivePublicationStep.SyncFile && !name.EndsWith(".json") ||
                point == "directory" && step == GogArchivePublicationStep.SyncDirectory ||
                point == "receipt" && step == GogArchivePublicationStep.SyncFile && name == Path.GetFileName(fixture.Marker) ||
                point == "after-confirmation" && step == GogArchivePublicationStep.ReleasingStaging)
            {
                reached = true;
                throw new IOException("Synthetic synchronization failure or interruption.");
            }
        };
        await Assert.ThrowsAnyAsync<IOException>(() => fixture.RetryAsync());
        Assert.True(reached);
        Assert.All(staged.DownloadedFiles, path => Assert.True(File.Exists(path)));

        fixture.Api.Installer.ArchivePublicationCheckpoint = null;
        Assert.Equal(GogArchiveRetryStatus.Confirmed, await fixture.RetryAsync());
        Assert.False(Directory.Exists(staged.StagingDirectory));
    }

    [Fact]
    public async Task PrivateMount_RemountedHistoricalArchiveCanBeReusedAndConfirmedWithProtectedStaging()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var archive = root.CreateDirectory("Offline");
        var backing = root.CreateDirectory("backing");
        var spacer = root.CreateDirectory("spare-mount");
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
        var mounted = true;
        try
        {
            using var fixture = await Fixture.CreateAsync(root, "1446930743", "windows", 2);
            fixture.SetHistoricalReceipt(3);
            var before = File.ReadAllBytes(fixture.Marker);
            var staged = await fixture.PrepareLocalAsync();
            var requested = fixture.Api.RequestPaths.Count;
            fixture.SaveCompletedJob();
            var original = LinuxFileSystemHelper.ReadEntryIdentity(archive)!.Value;
            GogArchiveManifestTests.MountCommand("umount", archive);
            mounted = false;
            GogArchiveManifestTests.MountCommand("mount", "--bind", spacer, spacer);
            try
            {
                GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
                mounted = true;
            }
            finally { GogArchiveManifestTests.MountCommand("umount", spacer); }
            var current = LinuxFileSystemHelper.ReadEntryIdentity(archive)!.Value;
            Assert.NotEqual(original.MountId, current.MountId);
            Assert.Equal(original, current with { MountId = original.MountId });
            Assert.True(await fixture.Store.HasQueuedInstallerAsync(fixture.Settings, fixture.Package.GameId, fixture.Package.InstallerName,
                fixture.Package.Platform, fixture.Job.Revision, fixture.Job.PayloadRevision!));

            var destination = fixture.Destination with { Volume = GogArchiveVolume.Validate(fixture.Settings) };
            await fixture.Store.PublishDownloadAsync(destination, fixture.Package, staged, null, null, default);
            Assert.Equal(before, File.ReadAllBytes(fixture.Marker));
            Assert.All(staged.DownloadedFiles, path => Assert.True(File.Exists(path)));

            foreach (var failure in new[] { GogArchivePublicationStep.SyncFile, GogArchivePublicationStep.SyncDirectory })
            {
                var reached = false;
                fixture.Api.Installer.ArchivePublicationCheckpoint = (step, _) =>
                {
                    if (step != failure) return;
                    reached = true;
                    throw new IOException("Synthetic synchronization failure.");
                };
                await Assert.ThrowsAnyAsync<IOException>(() => fixture.RetryAsync());
                Assert.True(reached);
                Assert.All(staged.DownloadedFiles, path => Assert.True(File.Exists(path)));
                Assert.Equal(before, File.ReadAllBytes(fixture.Marker));
            }
            fixture.Api.Installer.ArchivePublicationCheckpoint = null;
            var restarted = fixture.StartManager();
            try
            {
                var job = Assert.Single(restarted.Snapshot()).Job;
                Assert.True(await restarted.RetryCompletedGogArchiveAsync(job,
                    (settings, active) => fixture.NewWorkflow().RetryCompletedArchiveAsync(job, settings, fixture.Installation, active, default)));
                var updated = Assert.Single(restarted.Snapshot()).Job;
                Assert.False(updated.GogArchivePendingAfterInstall);
                Assert.Equal(GogArchiveRetryStatus.Confirmed, updated.GogArchiveRetry);
            }
            finally { await restarted.StopAsync(); restarted.Release(); }
            Assert.False(Directory.Exists(staged.StagingDirectory));
            Assert.Equal(before, File.ReadAllBytes(fixture.Marker));
            Assert.Equal(requested, fixture.Api.RequestPaths.Count);
        }
        finally { if (mounted) GogArchiveManifestTests.MountCommand("umount", archive); }
    }

    [Fact]
    public async Task MissingArchiveIsPublishedFromProtectedStagingWithoutInstallerTransfer()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = await Fixture.CreateAsync(root, "1453298883", "linux", 1, alreadyArchived: false);
        await fixture.PrepareLocalAsync(fromArchive: false);
        var before = fixture.Api.RequestPaths.Count;
        Assert.Equal(GogArchiveRetryStatus.Confirmed, await fixture.RetryAsync());
        Assert.DoesNotContain(fixture.Api.RequestPaths.Skip(before), IsInstallerTransfer);
        Assert.False(Directory.Exists(fixture.Staging));
        Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts);
    }

    [Fact]
    public async Task PrivateMount_ReadOnlyArchiveKeepsCompletedInstallationStagingForRetry()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var archive = root.CreateDirectory("Offline");
        var backing = root.CreateDirectory("backing");
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
        try
        {
            using var fixture = await Fixture.CreateAsync(root, "1446930743", "windows", 2);
            fixture.SetHistoricalReceipt(3);
            var staged = await fixture.PrepareLocalAsync();
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", archive);
            var failure = await Assert.ThrowsAnyAsync<IOException>(() => fixture.RetryAsync());
            Assert.Equal(DownloadReason.GogArchiveReadOnly, GogArchivePublication.StorageFailure(failure));
            Assert.All(staged.DownloadedFiles, path => Assert.True(File.Exists(path)));

            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,rw", archive);
            Assert.Equal(GogArchiveRetryStatus.Confirmed, await fixture.RetryAsync());
            Assert.False(Directory.Exists(staged.StagingDirectory));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", archive); }
    }

    private static bool IsInstallerTransfer(string path) => path.StartsWith("/files/", StringComparison.Ordinal);

    internal sealed class Fixture(TemporaryDirectory root, Api api, GogInstallerPackage package, DownloadSettings settings,
        GogArchiveDestination destination, DownloadJob job, string game, string? archived, string? marker) : IDisposable
    {
        internal Api Api => api;
        internal GogArchiveManifestStore Store { get; } = new();
        internal GogInstallerPackage Package => package;
        internal GogArchiveDestination Destination => destination;
        internal DownloadSettings Settings => settings;
        internal DownloadJob Job => job;
        internal string Staging => Path.Combine(game, ".retromind-gog-installers", job.StoreGameId!, job.Platform!, job.Revision);
        internal string Archived => archived!;
        internal string Marker => marker!;
        internal string QueuePath => root.GetPath("queue", "downloads.json");
        internal StoreDirectoryDeletionHelper.DirectoryIdentity Installation => StoreDirectoryDeletionHelper.CaptureDirectory(game);

        internal static async Task<Fixture> CreateAsync(TemporaryDirectory root, string id, string os, int parts,
            bool retainCleanup = false, bool alreadyArchived = true)
        {
            var api = new Api([id], [id]);
            await api.SignInAsync();
            var configuration = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
            var volume = GogArchiveVolume.Validate(configuration);
            var originalConsent = volume.AllowFutureCleanup(configuration);
            var settings = retainCleanup ? originalConsent : originalConsent.ProtectExistingInstallers();
            var platform = os == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows;
            var game = root.CreateDirectory("Library", "Game");
            var store = new GogArchiveManifestStore();
            var destination = await store.ResolveDestinationAsync(settings, volume, new(id, "Game", null), null, default);
            var sequence = 0;
            var queued = new GogQueuedDownloadService(api.Installer);
            string? stage = null;
            string? marker = null;
            string? baseline = null;
            GogInstallerPackage? current = null;
            DownloadJob? job = null;
            for (var version = 1; version <= (alreadyArchived ? 2 : 1); version++)
            {
                var metadata = Enumerable.Range(0, parts).Select(part =>
                {
                    var name = $"setup_{version}" + (part == 0 ? os == "linux" ? ".sh" : ".exe" : $"-{part}.bin");
                    var content = Encoding.UTF8.GetBytes($"Test package {version}, part {part}");
                    api.Responses[$"/files/{++sequence}/{name}"] = () => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
                    return api.Part(name, Encoding.UTF8.GetString(content));
                }).ToArray();
                api.AddProduct(id, "Game", [], api.Group(os, "en", "installer_" + os + "_en", version.ToString(), metadata));
                current = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync(id, platform));
                var revision = GogInstallerArchive.GetRevision(current);
                job = new(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, revision, false, false, false,
                    DownloadState.Completed, PayloadReady: true, Platform: os, StoreGameId: id, PayloadRevision: revision,
                    ArchiveTarget: GogArchiveTarget.Capture(settings), ArchiveInstallConsent: originalConsent.GogCleanupConsent,
                    ArchiveInstallApplied: true, GogArchivePendingAfterInstall: true);
                if (!alreadyArchived)
                    break;
                var queuedJob = job with { State = DownloadState.Queued, ArchiveInstallApplied = false, GogArchivePendingAfterInstall = false };
                var result = await queued.DownloadAsync(new(queuedJob, originalConsent, false, _ => { }, () => false),
                    id, platform, game, baseline, default, "Game");
                Assert.Equal(DownloadState.InstallationPending, result.State);
                baseline = revision;
                var receipt = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts, entry => entry.PackageRevision == revision);
                receipt = GogHistoricalArchiveFixture.UseVersionsDirectory(volume.Root, receipt);
                stage = Path.Combine(volume.Root, receipt.SourceDirectory);
                marker = Path.Combine(volume.Root, receipt.Assignment.RelativePath, receipt.FileName);
            }
            return new(root, api, current!, settings, destination, job!, game, stage, marker);
        }

        internal void EditReceipt(Action<JsonNode> edit)
        {
            var old = JsonNode.Parse(File.ReadAllBytes(Marker))!;
            edit(old);
            File.WriteAllText(Marker, old.ToJsonString());
        }

        internal void SetHistoricalReceipt(int schema) => EditReceipt(json =>
        {
            json["schemaVersion"] = schema;
            foreach (var part in json["files"]!.AsArray())
                part!["fileIdentity"]!.AsObject().Remove("mode");
        });

        internal Task<GogDownloadedInstallerPackage> PrepareLocalAsync(bool fromArchive = true, Guid? queueJobId = null) =>
            api.Installer.DownloadInstallerPackageAsync(package, Staging, null, null, null, default,
                archiveDirectory: fromArchive ? destination.FullPath : null, registeredArchive: fromArchive ? destination : null,
                archiveVolume: fromArchive ? destination.Volume : null, requireCachedPayload: fromArchive,
                preparedPayloadRevision: fromArchive ? job.PayloadRevision : null,
                protectArchiveStaging: true, queueJobId: queueJobId, prepareForInstallation: true);

        internal GogInstallerWorkflowService NewWorkflow() => new(api.Installer,
            new GogInstallerExecutionService(new GogInstallerProcessService(), root.GetPath("Library")),
            new ProtonPrefixRelocationService(root.GetPath("Library"), new AppSettings()), root.GetPath("Logs"));

        internal Task<GogArchiveRetryStatus> RetryAsync() => NewWorkflow()
            .RetryCompletedArchiveAsync(job, settings, Installation, () => true, default);

        internal void SaveCompletedJob()
        {
            using var store = new DownloadQueueStore(QueuePath);
            store.Load();
            store.Save([job], isPaused: true, pendingArchiveJobs: [job]);
        }

        internal DownloadManagerService StartManager()
        {
            var manager = new DownloadManagerService(QueuePath, new RecordingErrorService(), TimeProvider.System);
            manager.Start(settings, (_, _) => throw new InvalidOperationException("No installation or transfer is expected."));
            return manager;
        }

        public void Dispose() => api.Dispose();
    }
}
