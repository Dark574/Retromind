using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveManifestTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveBackupTests(ITestOutputHelper output)
{
    [Fact]
    public async Task BackupStoresRegisteredMetadataAndRestoresItIndependentlyAtItsOriginalPaths()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var before = SnapshotPayload(root);
        var full = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, full.Archive.Status);
        Assert.Equal(3, full.Archive.Assignments);
        Assert.Equal(3, full.Archive.PackageReceipts);
        Assert.Equal(2, full.Archive.HistoricalFiles);
        using (var zip = ZipFile.OpenRead(full.FilePath))
        {
            var files = zip.Entries.Where(entry => entry.FullName.StartsWith(MetadataBackupService.ArchiveFilePrefix, StringComparison.Ordinal))
                .Select(entry => entry.FullName[MetadataBackupService.ArchiveFilePrefix.Length..]).Order(StringComparer.Ordinal);
            Assert.Equal(fixture.Files.Select(file => file.Path).Append(GogArchiveVolume.MarkerName).Order(StringComparer.Ordinal), files);
        }
        var identical = await Review(fixture, full);
        Assert.All(identical.Plan.Entries, row => Assert.Equal(GogArchiveRestoreState.Identical, row.State));

        var receipt = fixture.Files.First(file => file.Path.Contains(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
        File.Delete(PathInArchive(root, receipt.Path));
        var selective = await Review(fixture, full);
        Assert.Equal(receipt.Path, Assert.Single(selective.Plan.Entries, row => row.CanSelect).Key);
        var one = await fixture.Service.RestoreArchiveMetadataAsync(selective, fixture.Settings, [receipt.Path]);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(one.Entries).Outcome);
        Assert.Equal(receipt.Bytes, File.ReadAllBytes(PathInArchive(root, receipt.Path)));

        foreach (var file in fixture.Files)
            File.Delete(PathInArchive(root, file.Path));
        var lost = await Review(fixture, full);
        Assert.Equal(GogArchiveManifestStatus.Missing, lost.Plan.TargetStatus);
        Assert.Equal(3, lost.Plan.Entries.Count(row => row.State == GogArchiveRestoreState.Missing));
        Assert.Equal(5, lost.Plan.Entries.Count(row => row.State == GogArchiveRestoreState.NeedsAssignment));
        Assert.All(fixture.Files, file => Assert.False(File.Exists(PathInArchive(root, file.Path))));
        var recovered = await RestoreAll(fixture, lost);
        Assert.Equal(GogArchiveRestoreStatus.Finished, recovered.Status);
        Assert.All(recovered.Entries, row => Assert.Equal(GogArchiveRestoreOutcome.Restored, row.Outcome));
        Assert.All(fixture.Files, file => Assert.Equal(file.Bytes, File.ReadAllBytes(PathInArchive(root, file.Path))));
        Assert.Equal(before, SnapshotPayload(root));
        Assert.False(File.Exists(root.GetPath("app_settings.json")));
        Assert.False(File.Exists(root.GetPath("retromind_tree.json")));
    }

    [Fact]
    public async Task RotationKeepsLastCompleteArchiveThroughOfflineAndIncompleteBackups()
    {
        using var root = new TemporaryDirectory();
        var clock = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        var fixture = MakeFixture(root) with { Service = new MetadataBackupService(root.RootPath, () => clock) };
        var full = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.OnStartup);
        Directory.Move(root.GetPath("archive"), root.GetPath("offline"));
        for (var index = 0; index < 12; index++)
        {
            clock = clock.AddMinutes(1);
            var offline = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.OnStartup);
            Assert.Equal(MetadataArchiveBackupStatus.VolumeMissing, offline.Archive.Status);
            Assert.Null(offline.Archive.CapturedUtc);
        }
        var backups = await fixture.Service.GetBackupsAsync();
        Assert.Equal(11, backups.Count);
        Assert.Equal(full.Archive.CapturedUtc, Assert.Single(backups,
            item => item.Archive.Status == MetadataArchiveBackupStatus.Complete).Archive.CapturedUtc);

        Directory.Move(root.GetPath("offline"), root.GetPath("archive"));
        var problem = root.CreateFile("archive/Hand named/Nested/.retromind-gog-archive-package-invalid.json", "{");
        clock = clock.AddMinutes(1);
        var partial = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.OnStartup);
        Assert.Equal(MetadataArchiveBackupStatus.Partial, partial.Archive.Status);
        Assert.Equal(1, partial.Archive.Skipped);
        Assert.Equal(3, partial.Archive.PackageReceipts);
        Assert.True(File.Exists(full.FilePath));
        File.Delete(problem);
        clock = clock.AddMinutes(1);
        var current = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.OnStartup);
        Assert.Equal(clock, current.Archive.CapturedUtc);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, current.Archive.Status);
        Assert.False(File.Exists(full.FilePath));
        Assert.Equal(10, (await fixture.Service.GetBackupsAsync()).Count);
    }

    [Fact]
    public async Task BackupStatusAndLegacySettingsRestoreKeepTheLiveArchiveBinding()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(new("[]", "{}"), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.NotConfigured, backup.Archive.Status);
        EditZip(backup.FilePath, "backup-manifest.json", node =>
        {
            node["formatVersion"] = 1;
            node.Remove("archiveStatus");
            node.Remove("archiveIndexSha256");
        });
        Assert.Equal(MetadataArchiveBackupStatus.Legacy, Assert.Single(await fixture.Service.GetBackupsAsync()).Archive.Status);
        Assert.Null(await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, fixture.Settings));
        Assert.Equal("{}", (await fixture.Service.ReadBackupAsync(backup.FilePath)).SettingsJson);
        var restored = JsonSerializer.Deserialize<AppSettings>(DesktopMetadataBackupCoordinator.PreserveArchiveBinding("{}", fixture.Settings))!;
        Assert.Equal(fixture.Settings.GogArchiveIdentity, restored.Downloads.GogArchiveIdentity);
        Assert.Equal(fixture.Settings.GogArchiveDirectory, restored.Downloads.GogArchiveDirectory);
        var withoutLocal = JsonSerializer.Deserialize<AppSettings>(DesktopMetadataBackupCoordinator.PreserveArchiveBinding(
            Content(fixture.Settings).SettingsJson, null))!;
        Assert.Null(withoutLocal.Downloads.GogArchiveIdentity);

        var unconfirmed = await fixture.Service.CreateBackupAsync(Content(fixture.Settings with { GogArchiveIdentity = null }),
            MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Unconfirmed, unconfirmed.Archive.Status);
        Directory.Move(root.GetPath("archive"), root.GetPath("offline"));
        root.CreateDirectory("archive");
        var foreign = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.VolumeDifferent, foreign.Archive.Status);
        Assert.Empty(Directory.GetFileSystemEntries(root.GetPath("archive")));
    }

    [Fact]
    public async Task BackupRestorePreservesVerificationAndRestrictionsAfterLegacyV1PayloadAdoption()
    {
        using var root = new TemporaryDirectory();
        using var api = GogArchiveAdoptionTests.SingleProduct("newer");
        const string historical = "ancient";
        var revision = new string('A', 64);
        root.CreateFile("archive/Game/setup.sh", historical);
        root.CreateFile($"archive/Game/.retromind-gog-123-linux-{revision}", string.Empty);
        var v1 = new GogInstallerPayload(1, revision, [new("setup.sh", historical.Length, Hex(Encoding.UTF8.GetBytes(historical)))]);
        root.CreateFile($"archive/Game/.retromind-gog-payload-v1-{revision}.json", JsonSerializer.Serialize(v1));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var inventory = await api.Inventory.ScanAsync(setup.Settings);
        var historicalPackage = Assert.Single(inventory.Directories.Single(dir => dir.RelativePath == "Game").Packages,
            package => package.Evidence == GogArchiveEvidence.Historical);
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api, setup, new("Game", historicalPackage)));
        var path = "Game/" + receipt.FileName;
        AssertV6OnDisk();
        var service = new MetadataBackupService(root.RootPath);
        var backup = await service.CreateBackupAsync(Content(setup.Settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Archive.Status);
        Assert.Equal(2, backup.Archive.HistoricalFiles);
        File.Delete(PathInArchive(root, path));
        var plan = await service.PreviewArchiveRestoreAsync(backup.FilePath, setup.Settings);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single((await service.RestoreArchiveMetadataAsync(plan!, setup.Settings, [path])).Entries).Outcome);
        var restored = Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts);
        AssertV6OnDisk();
        Assert.Equal(6, receipt.SchemaVersion);
        Assert.Equal(6, restored.SchemaVersion);
        Assert.Equal(receipt.GenerationId, restored.GenerationId);
        Assert.Equal(receipt.Files.ToArray(), restored.Files.ToArray());
        Assert.Equal(GogArchiveReceiptOrigin.Restored, restored.Origin);
        Assert.Equal(GogArchiveReceiptEvidence.Historical, restored.Evidence);
        Assert.Equal(receipt.VerifiedUtc, restored.VerifiedUtc);
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, restored.Management);
        Assert.Null(restored.Language);

        void AssertV6OnDisk()
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(PathInArchive(root, path)));
            Assert.Equal(6, json.RootElement.GetProperty("schemaVersion").GetInt32());
        }
    }

    [Fact]
    public async Task AConfiguredArchiveCannotAlsoBeTheZipDestination()
    {
        using var root = new TemporaryDirectory();
        var service = new MetadataBackupService(root.RootPath);
        var settings = GogArchiveVolume.Confirm(new() { GogArchiveDirectory = root.CreateDirectory("Backups") });
        await Assert.ThrowsAsync<IOException>(() => service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual));
        Assert.Equal(GogArchiveVolume.MarkerName, Path.GetFileName(Assert.Single(Directory.GetFiles(service.BackupDirectory))));
    }

    [Fact]
    public async Task OlderBackupPreservesCorrectedAndRemovedAssignmentsAndNewPackageData()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var store = new GogArchiveManifestStore();
        Directory.Delete(root.GetPath("archive", "Manual"));
        root.CreateDirectory("archive", "Corrected");
        var snapshot = await store.LoadAsync(fixture.Settings);
        var corrected = await Save(store, fixture.Settings, snapshot, new("200", "DLC", "Corrected", "100"));
        var removed = await store.RemoveAsync(fixture.Settings, corrected, "300");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, removed.Status);
        var receipt = fixture.Files.First(file => file.Path.Contains(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
        File.WriteAllText(PathInArchive(root, receipt.Path), "protected unknown metadata");
        var future = WriteReceipt(root, fixture.Settings, new("100", "Game", "Hand named/Nested"),
            "Hand named/Nested", "future.sh", "later content");
        var plan = await Review(fixture, backup);
        Assert.Equal(GogArchiveRestoreState.Conflict, plan.Plan.Entries.Single(entry => entry.Assignment?.ProductId == "200").State);
        Assert.Equal(GogArchiveRestoreState.MissingDirectory, plan.Plan.Entries.Single(entry => entry.Assignment?.ProductId == "300").State);
        Assert.Equal(GogArchiveRestoreState.Conflict, plan.Plan.Entries.Single(entry => entry.Key == receipt.Path).State);
        Assert.DoesNotContain(plan.Plan.Entries, entry => entry.CanSelect);
        var attempted = await fixture.Service.RestoreArchiveMetadataAsync(plan, fixture.Settings, [receipt.Path, "assignment:200", "assignment:300"]);
        Assert.Equal(GogArchiveRestoreStatus.Stale, attempted.Status);
        Assert.Equal("protected unknown metadata", File.ReadAllText(PathInArchive(root, receipt.Path)));
        Assert.Equal(future.Bytes, File.ReadAllBytes(PathInArchive(root, future.Path)));
        Assert.False(Directory.Exists(root.GetPath("archive", "Manual")));
        Assert.Equal("Corrected", (await store.LoadAsync(fixture.Settings)).Assignments.Single(entry => entry.ProductId == "200").RelativePath);
    }

    [Fact]
    public async Task ConfirmedRelocationWorksAndAReplacedDestinationNeedsANewPreview()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var chosen = fixture.Files.First(file => file.Path.Contains(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
        File.Delete(PathInArchive(root, chosen.Path));
        var originalPlan = await Review(fixture, backup);

        var newPath = root.GetPath("relocated");
        Directory.Move(root.GetPath("archive"), newPath);
        var moved = GogArchiveVolume.Confirm(fixture.Settings with { GogArchiveDirectory = newPath });
        Assert.StartsWith($"v1:{backup.Archive.ArchiveId}:", moved.GogArchiveIdentity);
        Assert.Equal(GogArchiveRestoreStatus.Stale, (await fixture.Service.RestoreArchiveMetadataAsync(originalPlan, moved, [chosen.Path])).Status);
        var plan = await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, moved);
        Assert.NotNull(plan);
        var result = await fixture.Service.RestoreArchiveMetadataAsync(plan!, moved, [chosen.Path]);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(result.Entries).Outcome);
        Assert.Equal(chosen.Bytes, File.ReadAllBytes(Path.Combine(newPath, chosen.Path)));

        var other = GogArchiveVolume.Confirm(new() { GogArchiveDirectory = root.CreateDirectory("other") });
        var wrong = await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, other);
        Assert.Equal(GogArchiveManifestStatus.ArchiveMismatch, wrong!.Plan.TargetStatus);
        Assert.Empty(wrong.Plan.Entries);
    }

    [Theory]
    [InlineData("absolute")]
    [InlineData("traversal")]
    [InlineData("duplicate")]
    [InlineData("archive-id")]
    [InlineData("manipulated-package")]
    [InlineData("unknown-package-version")]
    [InlineData("volume-marker")]
    [InlineData("unknown-version")]
    public async Task RecomputedZipHashesDoNotAuthorizeUntrustedNamesOrManifests(string damage)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var before = SnapshotPayload(root);
        using (var zip = ZipFile.Open(backup.FilePath, ZipArchiveMode.Update))
        {
            var index = ReadNode(zip, MetadataBackupService.ArchiveIndexEntryName);
            var files = index["files"]!.AsArray();
            var entry = files.First(item => item!["path"]!.GetValue<string>().Contains(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))!;
            if (damage is "manipulated-package" or "unknown-package-version")
            {
                var name = MetadataBackupService.ArchiveFilePrefix + entry["path"]!.GetValue<string>();
                var data = ReadNode(zip, name);
                if (damage == "manipulated-package")
                    data["sourceDirectory"] = "../outside";
                else
                    data["schemaVersion"] = 923;
                entry["sha256"] = Replace(zip, name, data);
            }
            else if (damage == "archive-id")
                index["archiveId"] = Guid.NewGuid().ToString("N");
            else if (damage == "volume-marker")
            {
                var marker = files.Single(item => item!["path"]!.GetValue<string>() == GogArchiveVolume.MarkerName)!;
                var name = MetadataBackupService.ArchiveFilePrefix + GogArchiveVolume.MarkerName;
                var bytes = Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"));
                zip.GetEntry(name)!.Delete();
                using (var stream = zip.CreateEntry(name).Open())
                    stream.Write(bytes);
                marker["sha256"] = Hex(bytes);
            }
            else if (damage == "unknown-version")
                index["version"] = 923;
            else
            {
                var previous = entry["path"]!.GetValue<string>();
                if (damage == "duplicate")
                    entry["path"] = files[0]!["path"]!.GetValue<string>();
                else
                {
                    var changed = damage == "absolute" ? "/outside/" + Path.GetFileName(previous) : "../" + Path.GetFileName(previous);
                    var zipFile = zip.GetEntry(MetadataBackupService.ArchiveFilePrefix + previous)!;
                    byte[] content;
                    using (var stream = zipFile.Open())
                    using (var memory = new MemoryStream())
                    {
                        stream.CopyTo(memory);
                        content = memory.ToArray();
                    }
                    zipFile.Delete();
                    using (var stream = zip.CreateEntry(MetadataBackupService.ArchiveFilePrefix + changed).Open())
                        stream.Write(content);
                    entry["path"] = changed;
                }
            }
            var outer = ReadNode(zip, "backup-manifest.json");
            outer["archiveIndexSha256"] = Replace(zip, MetadataBackupService.ArchiveIndexEntryName, index);
            Replace(zip, "backup-manifest.json", outer);
        }
        Assert.False(Assert.Single(await fixture.Service.GetBackupsAsync()).IsValid);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, fixture.Settings));
        Assert.Equal(before, SnapshotPayload(root));
    }

    [Fact]
    public async Task OriginalMarkerBytesRequireAnExplicitSelectionAndConfirmation()
    {
        using var root = new TemporaryDirectory();
        const string archiveId = "ABCDEF0123456789ABCDEF0123456789";
        var marker = root.CreateFile("archive/" + GogArchiveVolume.MarkerName, archiveId);
        var original = File.ReadAllBytes(marker);
        var fixture = MakeFixture(root);
        PersistSettings(root, fixture.Settings with { GogArchiveDirectory = "archive" });
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        Assert.Equal(archiveId, backup.Archive.ArchiveId);
        using (var zip = ZipFile.OpenRead(backup.FilePath))
        using (var entry = zip.GetEntry(MetadataBackupService.ArchiveFilePrefix + GogArchiveVolume.MarkerName)!.Open())
        using (var bytes = new MemoryStream())
        {
            entry.CopyTo(bytes);
            Assert.Equal(original, bytes.ToArray());
        }

        File.Delete(marker);
        var before = SnapshotMetadata(root);
        using var guard = new GogArchiveManifestTests.OpenMonitor(PayloadPaths(root));
        var view = new MetadataBackupViewModel(fixture.Service, _ => Task.FromResult(backup),
            (_, _) => throw new Xunit.Sdk.XunitException("Marker recovery called the library restore."), false, () => fixture.Settings);
        var confirm = false;
        var confirmationCount = 0;
        view.RequestConfirmation += prompt =>
        {
            Assert.Contains(root.GetPath("archive"), prompt);
            confirmationCount++;
            return Task.FromResult(confirm);
        };
        await view.LoadAsync();
        await view.PreviewArchiveCommand.ExecuteAsync(null);
        var row = Assert.Single(view.ArchiveRows);
        Assert.True(row.CanSelect);
        Assert.False(row.Chosen);
        Assert.False(view.SelectMissingArchiveEntriesCommand.CanExecute(null));
        view.SelectMissingArchiveEntriesCommand.Execute(null);
        Assert.False(row.Chosen);
        Assert.False(view.ApplyArchiveCommand.CanExecute(null));
        row.Chosen = true;
        await view.ApplyArchiveCommand.ExecuteAsync(null);
        Assert.Equal(1, confirmationCount);
        Assert.False(File.Exists(marker));
        Assert.Equal(before, SnapshotMetadata(root));

        confirm = true;
        await view.ApplyArchiveCommand.ExecuteAsync(null);
        Assert.Equal(2, confirmationCount);
        Assert.Equal(original, File.ReadAllBytes(marker));
        Assert.Equal(archiveId, GogArchiveVolume.Validate(fixture.Settings).ArchiveId);
        File.Delete(marker);
        Assert.Equal(before, WithoutNewAuthoritySnapshot(SnapshotMetadata(root)));
        Assert.False(guard.HasActivity());
    }

    [Fact]
    public async Task UnreleasedPreMarkerArchiveSectionIsProtected()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        using (var zip = ZipFile.Open(backup.FilePath, ZipArchiveMode.Update))
        {
            var index = ReadNode(zip, MetadataBackupService.ArchiveIndexEntryName);
            var files = index["files"]!.AsArray();
            files.Remove(files.Single(item => item!["path"]!.GetValue<string>() == GogArchiveVolume.MarkerName));
            index["version"] = 1;
            index.Remove("volume");
            zip.GetEntry(MetadataBackupService.ArchiveFilePrefix + GogArchiveVolume.MarkerName)!.Delete();
            var outer = ReadNode(zip, "backup-manifest.json");
            outer["archiveIndexSha256"] = Replace(zip, MetadataBackupService.ArchiveIndexEntryName, index);
            Replace(zip, "backup-manifest.json", outer);
        }

        Assert.False(Assert.Single(await fixture.Service.GetBackupsAsync()).IsValid);
    }

    [Fact]
    public async Task MarkerRestoreRejectsCopiedArchivesAndPreviouslyGrantedCleanup()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var marker = PathInArchive(root, GogArchiveVolume.MarkerName);
        var volume = GogArchiveVolume.Validate(fixture.Settings);
        var archiveId = volume.ArchiveId!;
        var cleanup = volume.AllowFutureCleanup(fixture.Settings);
        PersistSettings(root, cleanup);
        var backup = await fixture.Service.CreateBackupAsync(Content(cleanup), MetadataBackupReason.Manual);
        File.Delete(marker);

        var protectedReview = (await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, cleanup))!;
        Assert.False(Assert.Single(protectedReview.Plan.Entries).CanSelect);
        var reviewed = await Review(fixture, backup);
        var result = await fixture.Service.RestoreArchiveMetadataAsync(reviewed, cleanup, [GogArchiveManifestStore.RestoreVolumeMarkerKey]);
        Assert.Equal(GogArchiveRestoreStatus.Stale, result.Status);
        Assert.False(File.Exists(marker));
        Assert.Equal(GogArchiveRestoreStatus.RetentionNotSaved, (await RestoreAll(fixture, reviewed)).Status);
        Assert.False(File.Exists(marker));
        PersistSettings(root, cleanup.ProtectExistingInstallers());

        var original = root.GetPath("archive");
        Directory.Move(original, root.GetPath("disconnected"));
        Directory.CreateDirectory(original);
        File.Copy(root.GetPath("disconnected", GogArchiveManifest.FileName), Primary(root));
        Assert.Empty((await Review(fixture, backup)).Plan.Entries);
        Assert.Equal(GogArchiveRestoreStatus.Stale, (await RestoreAll(fixture, reviewed)).Status);
        Assert.False(File.Exists(marker));

        Directory.Delete(original, recursive: true);
        Directory.Move(root.GetPath("disconnected"), original);
        var restored = await RestoreAll(fixture, await Review(fixture, backup));
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(restored.Entries).Outcome);
        Assert.Null(fixture.Settings.CleanupConsentFor(archiveId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkerCreatedAfterConfirmationIsPreserved(bool symbolicLink)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        PersistSettings(root, fixture.Settings);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var marker = PathInArchive(root, GogArchiveVolume.MarkerName);
        File.Delete(marker);
        var reviewed = await Review(fixture, backup);
        Assert.True(Assert.Single(reviewed.Plan.Entries).CanSelect);
        var other = root.CreateFile("foreign", "existing marker");
        var store = new GogArchiveManifestStore((step, name) =>
        {
            if (step != GogArchiveManifestCheckpoint.BeforeRename || name != GogArchiveVolume.MarkerName)
                return;
            if (symbolicLink)
                File.CreateSymbolicLink(marker, other);
            else
                File.Copy(other, marker);
        });
        var service = new MetadataBackupService(root.RootPath, archiveStore: store);
        var result = await service.RestoreArchiveMetadataAsync(reviewed, fixture.Settings, [GogArchiveManifestStore.RestoreVolumeMarkerKey]);
        Assert.Equal(GogArchiveRestoreOutcome.Failed, Assert.Single(result.Entries).Outcome);
        Assert.Equal(symbolicLink ? other : null, new FileInfo(marker).LinkTarget);
        Assert.Equal("existing marker", File.ReadAllText(marker));
        Assert.Empty((await Review(fixture, backup)).Plan.Entries);
    }

    [Fact]
    public async Task ExistingMetadataBackupViewRequiresSelectionAndConfirmationForArchiveOnlyRestore()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var chosen = fixture.Files.First(file => file.Path.Contains(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal));
        File.Delete(PathInArchive(root, chosen.Path));
        var confirm = false;
        using var guard = new GogArchiveManifestTests.OpenMonitor(PayloadPaths(root));
        var view = new MetadataBackupViewModel(fixture.Service, _ => Task.FromResult(backup),
            (_, _) => throw new Xunit.Sdk.XunitException("Archive-only restore called the library restore."), false, () => fixture.Settings);
        view.RequestConfirmation += _ => Task.FromResult(confirm);
        view.RequestClose += _ => throw new Xunit.Sdk.XunitException("Archive-only restore closed the application.");
        await view.LoadAsync();
        Assert.NotEmpty(view.LastArchiveBackup);
        await view.PreviewArchiveCommand.ExecuteAsync(null);
        Assert.All(view.ArchiveRows, item => Assert.False(item.Chosen));
        var row = Assert.Single(view.ArchiveRows, item => item.Entry.CanSelect);
        Assert.Contains(view.ArchiveRows, item => item.Entry.ReceiptToConfirm != null && item.CanSelect);
        view.SelectMissingArchiveEntriesCommand.Execute(null);
        Assert.Same(row, Assert.Single(view.ArchiveRows, item => item.Chosen));
        await view.ApplyArchiveCommand.ExecuteAsync(null);
        Assert.False(File.Exists(PathInArchive(root, chosen.Path)));
        confirm = true;
        await view.ApplyArchiveCommand.ExecuteAsync(null);
        Assert.True(File.Exists(PathInArchive(root, chosen.Path)));
        await view.PreviewArchiveCommand.ExecuteAsync(null);
        Assert.False(view.SelectMissingArchiveEntriesCommand.CanExecute(null));
        var restored = Assert.Single(view.ArchiveRows, item => item.Entry.Key == chosen.Path);
        Assert.True(restored.CanSelect);
        restored.Chosen = true;
        await view.ApplyArchiveCommand.ExecuteAsync(null);
        Assert.Contains("1 confirmed", view.ArchiveReviewText);
        Assert.False(guard.HasActivity());
    }

    [Fact]
    public async Task BackupAndRestoreOf320ProductsDoNotOpenPayloadsOrRunInstallerHashes()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive");
        var settings = Confirm(root);
        var a = new List<GogArchiveAssignment>();
        var fileCount = 0;
        for (var index = 0; index < 320; index++)
        {
            var path = $"Library/Game {index / 2:D3}";
            var product = (1000 + index).ToString();
            var assignment = new GogArchiveAssignment(product, $"Title {index}", path, index % 2 == 0 ? null : (999 + index).ToString());
            WriteReceipt(root, settings, assignment, path, $"{product}.sh", new string((char)('a' + index % 26), 4096));
            if (index % 2 == 0)
                root.CreateFile("archive/" + path + "/MOD.exe", "user data");
            a.Add(assignment);
            fileCount++;
        }
        WriteManifest(root, settings, a);
        var service = new MetadataBackupService(root.RootPath);
        var before = SnapshotPayload(root);
        var metaBefore = SnapshotMetadata(root);
        var baseline = GC.GetTotalMemory(false);
        var clock = Stopwatch.StartNew();
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PayloadPaths(root));
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        var backupTime = clock.Elapsed;
        var afterCapture = GC.GetTotalMemory(false);
        using var zip = ZipFile.OpenRead(backup.FilePath);
        var archiveCompressedBytes = zip.Entries.Where(entry => entry.FullName.StartsWith("gog-archive/", StringComparison.Ordinal))
            .Sum(entry => entry.CompressedLength);
        Assert.Equal(320, backup.Archive.Assignments);
        Assert.Equal(fileCount, backup.Archive.PackageReceipts);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Archive.Status);
        Assert.Equal(metaBefore, SnapshotMetadata(root));
        Assert.False(File.Exists(root.GetPath("archive", GogArchiveManifest.LeaseName))); // Backup was read-only even with no lease file.
        Assert.False(monitor.HasActivity());
        foreach (var file in Directory.EnumerateFiles(root.GetPath("archive"), GogArchivePackageReceipt.Prefix + "*.json", SearchOption.AllDirectories))
            File.Delete(file);
        File.Delete(Primary(root));
        clock.Restart();
        var reviewed = (await service.PreviewArchiveRestoreAsync(backup.FilePath, settings))!;
        var previewTime = clock.Elapsed;
        var afterPreview = GC.GetTotalMemory(false);
        var restored = await service.RestoreArchiveMetadataAsync(reviewed, settings, reviewed.Plan.Entries.Select(row => row.Key).ToArray());
        var restoredTime = clock.Elapsed;
        var afterRestore = GC.GetTotalMemory(false);
        Assert.Equal(640, restored.Entries.Count(row => row.Outcome == GogArchiveRestoreOutcome.Restored));
        Assert.False(monitor.HasActivity());
        using (File.OpenRead(PayloadPaths(root)[0])) { }
        Assert.True(monitor.HasActivity());
        Assert.Equal(before, SnapshotPayload(root));
        Assert.Equal(metaBefore, WithoutNewAuthoritySnapshot(SnapshotMetadata(root)));
        output.WriteLine($"320 assignments; 160 product folders; 321 metadata files; {archiveCompressedBytes} compressed archive metadata bytes; " +
            $"backup {backupTime.TotalMilliseconds:F2} ms; preview {previewTime.TotalMilliseconds:F2} ms; " +
            $"apply {(restoredTime - previewTime).TotalMilliseconds:F2} ms; managed memory baseline={baseline} " +
            $"peak={new[] { afterCapture, afterPreview, afterRestore }.Max()}; zero payload opens/hash passes/bytes/API requests");
    }

    [Fact]
    public async Task BackupOf15000ProductsSupportsCompleteCaptureAndSelectiveRestore()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive");
        var settings = Confirm(root);
        var assignments = new List<GogArchiveAssignment>();
        GogArchiveBackupFile? first = null;
        for (var index = 0; index < 15000; index++)
        {
            var directory = $"Library/Äther 世界 {index / 2:D5}";
            var product = (100000 + index).ToString();
            var assignment = new GogArchiveAssignment(product, $"Title {index}", directory,
                index % 2 == 0 ? null : (99999 + index).ToString());
            var receipt = WriteReceipt(root, settings, assignment, directory, product + ".sh", "payload");
            first ??= receipt;
            assignments.Add(assignment);
        }
        WriteManifest(root, settings, assignments);
        var service = new MetadataBackupService(root.RootPath);
        var missing = first!;
        var payload = PathInArchive(root, assignments[0].RelativePath + "/100000.sh");
        using var monitor = new OpenMonitor([payload]);
        var backup = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Archive.Status);
        Assert.Equal(assignments.Count, backup.Archive.Assignments);
        Assert.Equal(assignments.Count, backup.Archive.PackageReceipts);
        Assert.True(Assert.Single(await service.GetBackupsAsync()).IsValid);
        File.Delete(PathInArchive(root, missing.Path));
        var reviewed = Assert.IsType<PreparedArchiveRestore>(await service.PreviewArchiveRestoreAsync(backup.FilePath, settings));
        Assert.Contains(reviewed.Plan.Entries, row => row.Key == missing.Path && row.CanSelect);
        var restored = await service.RestoreArchiveMetadataAsync(reviewed, settings, [missing.Path]);
        Assert.Equal(GogArchiveRestoreStatus.Finished, restored.Status);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(restored.Entries).Outcome);
        Assert.Equal(missing.Bytes, File.ReadAllBytes(PathInArchive(root, missing.Path)));
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task ChangedMultipartBindingIsExcludedDuringCaptureButRejectedInsideAnIndependentBackup()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Shared");
        var settings = Confirm(root);
        var game = new GogArchiveAssignment("100", "Game", "Shared");
        var dlc = new GogArchiveAssignment("200", "DLC", "Shared", "100", [new("Shared", "dlc.exe")]);
        WriteManifest(root, settings, [game, dlc]);
        var gameReceipt = WriteReceipt(root, settings, game, "Shared", GogInstallPlatform.Windows,
            ("setup.exe", "main"), ("setup-1.bin", "part one"), ("setup-2.bin", "part two"));
        var dlcReceipt = WriteReceipt(root, settings, dlc, "Shared", GogInstallPlatform.Windows, ("dlc.exe", "extra"));
        var payloads = SnapshotPayload(root);
        var service = new MetadataBackupService(root.RootPath);
        using var monitor = new OpenMonitor(PayloadPaths(root));

        var first = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, first.Archive.Status);
        Assert.Equal(2, first.Archive.PackageReceipts);
        Assert.Equal(0, first.Archive.Skipped);

        // The manifest still has two registered products. One part of the old game receipt
        // now belongs to the DLC, so the complete old set must cease to be included.
        var changed = dlc with { InstallerSets = dlc.BoundInstallers.Add(new("Shared", "setup-1.bin")) };
        WriteManifest(root, settings, [game, changed]);
        var second = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, second.Archive.Status);
        Assert.Equal(1, second.Archive.PackageReceipts);
        Assert.Equal(0, second.Archive.Skipped);
        using (var zip = ZipFile.OpenRead(second.FilePath))
        {
            Assert.Null(zip.GetEntry(MetadataBackupService.ArchiveFilePrefix + gameReceipt.Path));
            Assert.NotNull(zip.GetEntry(MetadataBackupService.ArchiveFilePrefix + dlcReceipt.Path));
        }

        var corruptReceipt = PathInArchive(root, "Shared/" + GogArchivePackageReceipt.Prefix + new string('A', 64) + ".json");
        File.WriteAllText(corruptReceipt, "invalid receipt");
        var partial = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Partial, partial.Archive.Status);
        Assert.Equal(1, partial.Archive.PackageReceipts);
        Assert.Equal(1, partial.Archive.Skipped);
        File.Delete(corruptReceipt);

        // A ZIP with internally consistent hashes and the newer manifest may not retain the old,
        // now foreign-bound multipart receipt. The two genuine snapshots must still validate.
        var invalid = Path.Combine(service.BackupDirectory, "RetromindMetadata-binding-conflict.zip");
        File.Copy(first.FilePath, invalid);
        using (var zip = ZipFile.Open(invalid, ZipArchiveMode.Update))
        {
            var manifestName = MetadataBackupService.ArchiveFilePrefix + GogArchiveManifest.FileName;
            var manifest = ReadNode(zip, manifestName);
            var assignments = manifest["assignments"]!.AsArray();
            var owner = assignments.Single(node => node!["productId"]!.GetValue<string>() == "200")!;
            owner["installerSets"]!.AsArray().Add(new JsonObject { ["directory"] = "Shared", ["fileName"] = "setup-1.bin" });
            var index = ReadNode(zip, MetadataBackupService.ArchiveIndexEntryName);
            var central = index["files"]!.AsArray().Single(node => node!["path"]!.GetValue<string>() == GogArchiveManifest.FileName)!;
            central["sha256"] = Replace(zip, manifestName, manifest);
            var outer = ReadNode(zip, "backup-manifest.json");
            outer["archiveIndexSha256"] = Replace(zip, MetadataBackupService.ArchiveIndexEntryName, index);
            Replace(zip, "backup-manifest.json", outer);
        }

        var listed = await service.GetBackupsAsync();
        Assert.Equal(4, listed.Count);
        Assert.False(listed.Single(item => item.FilePath == invalid).IsValid);
        Assert.All(listed.Where(item => item.FilePath != invalid), item => Assert.True(item.IsValid));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PreviewArchiveRestoreAsync(invalid, settings));

        File.Delete(PathInArchive(root, dlcReceipt.Path));
        var review = Assert.IsType<PreparedArchiveRestore>(await service.PreviewArchiveRestoreAsync(second.FilePath, settings));
        Assert.True(review.Plan.Entries.Single(entry => entry.Key == dlcReceipt.Path).CanSelect);
        var result = await service.RestoreArchiveMetadataAsync(review, settings, [dlcReceipt.Path]);
        Assert.Equal(GogArchiveRestoreStatus.Finished, result.Status);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(result.Entries).Outcome);
        Assert.Equal(dlcReceipt.Bytes, File.ReadAllBytes(PathInArchive(root, dlcReceipt.Path)));
        Assert.Equal(gameReceipt.Bytes, File.ReadAllBytes(PathInArchive(root, gameReceipt.Path)));

        root.CreateDirectory("archive", "Moved");
        WriteManifest(root, settings, [game with { RelativePath = "Moved" }, changed]);
        var relocated = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, relocated.Archive.Status);
        Assert.Equal(1, relocated.Archive.PackageReceipts);
        Assert.Equal(0, relocated.Archive.Skipped);
        WriteManifest(root, settings, [changed]);
        var removed = await service.CreateBackupAsync(Content(settings), MetadataBackupReason.Manual);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, removed.Archive.Status);
        Assert.Equal(1, removed.Archive.PackageReceipts);
        Assert.Equal(0, removed.Archive.Skipped);

        Assert.False(monitor.HasActivity());
        Assert.Equal(payloads, SnapshotPayload(root));
    }

    [Fact]
    public async Task CancellingCapturedBindingsKeepsPreviouslyValidatedBackup()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var prior = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var original = File.ReadAllBytes(prior.FilePath);
        using var cancellation = new CancellationTokenSource();
        var reachedCapture = false;
        var store = new GogArchiveManifestStore(checkpoint: (step, _) =>
        {
            if (step != GogArchiveManifestCheckpoint.BackupCaptured) return;
            reachedCapture = true;
            cancellation.Cancel();
        });
        var service = new MetadataBackupService(root.RootPath, archiveStore: store);
        using var monitor = new OpenMonitor(PayloadPaths(root));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateBackupAsync(
            Content(fixture.Settings), MetadataBackupReason.OnStartup, cancellation.Token));
        Assert.True(reachedCapture);
        Assert.Equal(original, File.ReadAllBytes(prior.FilePath));
        Assert.True(Assert.Single(await service.GetBackupsAsync()).IsValid);
        Assert.False(monitor.HasActivity());
    }

    internal sealed record Fixture(DownloadSettings Settings, MetadataBackupService Service, GogArchiveBackupFile[] Files);

    internal static Fixture MakeFixture(TemporaryDirectory root, string? backupRoot = null)
    {
        root.CreateDirectory("archive", "Hand named", "Nested");
        root.CreateDirectory("archive", "Manual");
        var settings = Confirm(root);
        var game = new GogArchiveAssignment("100", "Game", "Hand named/Nested");
        var dlc = new GogArchiveAssignment("200", "DLC", game.RelativePath, "100");
        var manifest = WriteManifest(root, settings, [game, dlc, new("300", "Manual", "Manual")]);
        var first = WriteReceipt(root, settings, game, game.RelativePath, "setup.sh", "game");
        var second = WriteReceipt(root, settings, game, game.RelativePath + "/New", "setup.sh", "new game");
        var third = WriteReceipt(root, settings, dlc, dlc.RelativePath, "dlc.sh", "extras");
        var revision = new string('A', 64);
        var oldPath = game.RelativePath + $"/Versions/Old (100-linux-{revision})";
        root.CreateFile("archive/" + oldPath + "/old.sh", "old!");
        var legacy = new GogInstallerPayload(1, revision, [new("old.sh", 4, Hex(Encoding.UTF8.GetBytes("old!")))]);
        var historical = WriteFile(root, oldPath + $"/{GogArchiveInventory.ReceiptPrefix}{revision}.json", JsonSerializer.SerializeToUtf8Bytes(legacy));
        var marker = WriteFile(root, oldPath + $"/{GogArchiveInventory.MarkerPrefix}100-linux-{revision}", []);
        root.CreateFile("archive/" + game.RelativePath + "/MOD.exe", "user content");
        root.CreateFile("archive/" + game.RelativePath + "/random.json", "{\"Token\":\"secret\"}");
        root.CreateFile("archive/" + game.RelativePath + "/.retromind-archive.incoming.tmp", "incomplete");
        root.CreateFile("archive/Unassigned/.retromind-gog-100-linux-" + revision, string.Empty);
        root.CreateFile("archive/Unassigned/file.bin", "outside registered zone");
        return new(settings, new MetadataBackupService(backupRoot ?? root.RootPath), [manifest, first, second, third, historical, marker]);
    }

    internal static MetadataBackupContent Content(DownloadSettings settings) => new("[]", JsonSerializer.Serialize(new AppSettings { Downloads = settings }));

    internal static string[] WithoutNewAuthoritySnapshot(string[] snapshot)
    {
        return snapshot;
    }

    internal static void PersistSettings(TemporaryDirectory root, DownloadSettings settings) =>
        root.CreateFile(SettingsService.FileName, Content(settings).SettingsJson);

    private static GogArchiveBackupFile WriteManifest(TemporaryDirectory root, DownloadSettings settings,
        IEnumerable<GogArchiveAssignment> assignments) => WriteFile(root, GogArchiveManifest.FileName,
        JsonSerializer.SerializeToUtf8Bytes(new GogArchiveManifest(GogArchiveManifest.CurrentSchema,
            GogArchiveVolume.Validate(settings).ArchiveId!, [.. assignments]), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

    private static GogArchiveBackupFile WriteReceipt(TemporaryDirectory root, DownloadSettings settings,
        GogArchiveAssignment assignment, string source, string name, string content) =>
        WriteReceipt(root, settings, assignment, source, GogInstallPlatform.Linux, (name, content));

    private static GogArchiveBackupFile WriteReceipt(TemporaryDirectory root, DownloadSettings settings,
        GogArchiveAssignment assignment, string source, GogInstallPlatform platform, params (string Name, string Content)[] files)
    {
        foreach (var file in files)
            root.CreateFile($"archive/{source}/{file.Name}", file.Content);
        var directoryPath = PathInArchive(root, source);
        var identified = StoreDirectoryDeletionHelper.CaptureDirectory(directoryPath);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(directoryPath, identified.Entry);
        var parts = files.Select(file => (file.Name, Bytes: Encoding.UTF8.GetBytes(file.Content),
            Stamp: directory.ObserveFile(file.Name)!.Value)).ToArray();
        var variant = new GogArchiveVariant(platform, "en", "group", "same label",
            parts.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Bytes.Length, Convert.ToHexString(MD5.HashData(part.Bytes)))).ToArray());
        var product = new GogArchiveProduct(assignment.ProductId, assignment.ProductTitle!, assignment.BaseProductId);
        var receipt = GogArchivePackageReceipt.Create(GogArchiveVolume.Validate(settings).ArchiveId!, assignment, source,
            new(product, variant, GogArchiveEvidence.Current, parts.Select(part =>
                new GogArchivePartResult(part.Name, GogArchivePartStatus.Verified, Hex(part.Bytes), part.Stamp)).ToArray()));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        return WriteFile(root, assignment.RelativePath + "/" + receipt.FileName, JsonSerializer.SerializeToUtf8Bytes(receipt, options));
    }

    private static GogArchiveBackupFile WriteFile(TemporaryDirectory root, string relative, byte[] bytes)
    {
        var path = PathInArchive(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return new(relative, bytes);
    }

    internal static string PathInArchive(TemporaryDirectory root, string relative) => Path.Combine(root.GetPath("archive"), relative);

    internal static async Task<PreparedArchiveRestore> Review(Fixture fixture, MetadataBackupInfo backup) =>
        Assert.IsType<PreparedArchiveRestore>(await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, fixture.Settings));

    private static Task<GogArchiveRestoreResult> RestoreAll(Fixture fixture, PreparedArchiveRestore reviewed) =>
        fixture.Service.RestoreArchiveMetadataAsync(reviewed, fixture.Settings,
            reviewed.Plan.Entries.Where(row => row.CanSelect).Select(row => row.Key).ToArray());

    private static string[] PayloadPaths(TemporaryDirectory root) => Directory.GetFiles(root.GetPath("archive"), "*", SearchOption.AllDirectories)
        .Where(path => !Path.GetFileName(path).StartsWith(".retromind-", StringComparison.Ordinal)).ToArray();

    private static string[] SnapshotPayload(TemporaryDirectory root) => Snapshot(root, PayloadPaths(root));

    private static string[] SnapshotMetadata(TemporaryDirectory root) => Snapshot(root,
        Directory.GetFiles(root.GetPath("archive"), ".retromind-*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != GogArchiveManifest.LeaseName).ToArray());

    private static string[] Snapshot(TemporaryDirectory root, string[] paths) => paths
        .Select(path => Path.GetRelativePath(root.RootPath, path) + " " + Hex(File.ReadAllBytes(path))).Order(StringComparer.Ordinal).ToArray();

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static JsonObject ReadNode(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        return JsonNode.Parse(stream)!.AsObject();
    }

    private static string Replace(ZipArchive zip, string name, JsonObject node)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        zip.GetEntry(name)!.Delete();
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(bytes);
        return Hex(bytes);
    }

    private static void EditZip(string path, string name, Action<JsonObject> edit)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        var data = ReadNode(zip, name);
        edit(data);
        Replace(zip, name, data);
    }
}
