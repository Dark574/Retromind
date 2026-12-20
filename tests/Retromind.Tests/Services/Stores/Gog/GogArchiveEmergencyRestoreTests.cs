using System.Security.Cryptography;
using System.Text;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveBackupTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveEmergencyRestoreTests
{
    [Fact]
    public async Task EmergencyRestoreRequiresExplicitRowSelectionAndPreservesTheOriginalAndAllExistingFiles()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var original = Corrupt(root);
        var before = SnapshotWithPayload(root);
        var paths = PayloadPaths(root);
        using (var watch = new GogArchiveManifestTests.OpenMonitor(paths))
        {
            var allow = false;
            string? prompt = null;
            var vm = new MetadataBackupViewModel(fixture.Service, _ => Task.FromResult(backup),
                (_, _) => throw new Xunit.Sdk.XunitException("Emergency archive restore attempted a core metadata restore."),
                false, () => fixture.Settings);
            vm.RequestConfirmation += message => { prompt = message; return Task.FromResult(allow); };
            await vm.LoadAsync();
            await vm.PreviewArchiveCommand.ExecuteAsync(null);
            var emergency = Assert.Single(vm.ArchiveRows, row => row.CanSelect);
            Assert.Equal(GogArchiveEmergencyReview.EntryKey, emergency.Entry.Key);
            Assert.False(emergency.Chosen);
            Assert.False(vm.SelectMissingArchiveEntriesCommand.CanExecute(null));
            Assert.False(vm.ApplyArchiveCommand.CanExecute(null));
            Assert.Empty(Quarantines(root));
            emergency.Chosen = true;
            await vm.ApplyArchiveCommand.ExecuteAsync(null);
            Assert.NotNull(prompt);
            Assert.Empty(Quarantines(root));
            allow = true;
            await vm.ApplyArchiveCommand.ExecuteAsync(null);
            var quarantine = Assert.Single(Quarantines(root));
            Assert.Contains(Path.GetFileName(quarantine), vm.ArchiveReviewText);
            Assert.Equal(original, File.ReadAllBytes(quarantine));
            Assert.Equal(fixture.Files[0].Bytes, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));
            Assert.False(watch.HasActivity());
            using (File.OpenRead(paths[0])) { }
            Assert.True(watch.HasActivity());
        }
        Assert.Equal(before, WithoutNewAuthoritySnapshot(SnapshotWithPayload(root)));
        Assert.False(File.Exists(root.GetPath("app_settings.json")));
        Assert.False(File.Exists(root.GetPath("retromind_tree.json")));
        var overview = await new GogArchiveManifestStore().LoadOverviewAsync(fixture.Settings);
        Assert.Equal(3, overview.Manifest.Assignments.Length);
        Assert.Equal(3, overview.Receipts.Count);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("future")]
    [InlineData("truncated-foreign")]
    [InlineData("truncated-future")]
    [InlineData("valid-local-backup")]
    [InlineData("missing-directory")]
    [InlineData("partial-zip")]
    [InlineData("unconfirmed")]
    public async Task EmergencyRestoreRejectsUnsafeTargetsAndUsesACompleteBackupOnly(string obstacle)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        if (obstacle == "partial-zip")
            root.CreateFile("archive/Hand named/Nested/.retromind-gog-archive-package-invalid.json", "{");
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var marker = Guid.NewGuid().ToString("N");
        var body = obstacle switch
        {
            "foreign" => $$"""{"schemaVersion":2,"archiveId":"{{marker}}","assignments":[]}""",
            "future" => $$"""{"schemaVersion":42,"archiveId":"{{backup.Archive.ArchiveId}}","assignments":[]}""",
            "truncated-foreign" => $$"""{"archiveId":"{{marker}}","assignments":[""",
            "truncated-future" => """{"schemaVersion":42,"assignments":[""",
            _ => "{"
        };
        var damaged = Corrupt(root, body);
        if (obstacle == "valid-local-backup")
            File.WriteAllBytes(GogArchiveManifestTests.Backup(root), fixture.Files[0].Bytes);
        if (obstacle == "missing-directory")
            Directory.Delete(root.GetPath("archive", "Manual"));
        var settings = obstacle == "unconfirmed" ? fixture.Settings with { GogArchiveIdentity = null } : fixture.Settings;
        var reviewed = await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, settings);
        Assert.NotNull(reviewed);
        Assert.DoesNotContain(reviewed.Plan.Entries, row => row.CanSelect);
        switch (obstacle)
        {
            case "foreign": Assert.Equal(GogArchiveManifestStatus.ArchiveMismatch, reviewed.Plan.TargetStatus); break;
            case "future": Assert.Equal(GogArchiveManifestStatus.UnsupportedVersion, reviewed.Plan.TargetStatus); break;
            case "unconfirmed": Assert.Equal(GogArchiveManifestStatus.Unconfirmed, reviewed.Plan.TargetStatus); break;
            default:
                Assert.Equal(obstacle switch
                {
                    "valid-local-backup" => GogArchiveEmergencyState.LocalBackupAvailable,
                    "missing-directory" => GogArchiveEmergencyState.MissingDirectory,
                    "partial-zip" => GogArchiveEmergencyState.IncompleteBackup,
                    _ => GogArchiveEmergencyState.ProtectedManifest
                }, reviewed.Plan.Emergency!.State);
                break;
        }
        var result = await fixture.Service.RestoreArchiveMetadataAsync(reviewed, settings, [GogArchiveEmergencyReview.EntryKey]);
        Assert.Equal(GogArchiveRestoreStatus.Stale, result.Status);
        Assert.Equal(damaged, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));
        Assert.Empty(Quarantines(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmergencyRestoreDefersToSufficientReceiptsAndProtectsConflictingEvidence(bool conflicting)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var store = new GogArchiveManifestStore();
        var current = await store.LoadAsync(fixture.Settings);
        var removed = await store.RemoveAsync(fixture.Settings, current, "300");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, removed.Status);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        if (conflicting)
        {
            // Write a recognized receipt for a conflicting current directory via the regular adopter.
            root.CreateFile("archive/Manual/setup.sh", "new content");
            var corrected = await GogArchiveManifestTests.Save(store, fixture.Settings, removed.Snapshot!, new("100", "Game", "Manual"));
            using var provider = new GogArchiveInventoryTests.Fixture(["100"], ["100"]);
            provider.AddProduct("100", "Game", [], provider.Group("linux", "en", "current", "1", provider.Part("setup.sh", "new content")));
            await provider.SignInAsync();
            GogArchiveAdoptionTests.Saved(await provider.Inventory.AdoptAsync(store, fixture.Settings, corrected, null));
        }
        File.Delete(GogArchiveManifestTests.Backup(root));
        Corrupt(root);
        var reviewed = await Review(fixture, backup);
        Assert.Equal(conflicting ? GogArchiveEmergencyState.ReceiptsConflict : GogArchiveEmergencyState.ReceiptsSufficient,
            reviewed.Plan.Emergency!.State);
        Assert.DoesNotContain(reviewed.Plan.Entries, row => row.CanSelect);
    }

    [Theory]
    [InlineData("quarantine-sync", false, false)]
    [InlineData("manifest-publication", true, false)]
    [InlineData("after-rename", true, true)]
    public async Task FaultsKeepTheOriginalBeforePublicationAndReportUncertainAfterRename(string failure, bool quarantineVisible, bool published)
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var original = Corrupt(root);
        var reviewed = await Review(fixture, backup);
        var fault = new GogArchiveManifestStore((step, name) =>
        {
            if (failure == "quarantine-sync" && step == GogArchiveManifestCheckpoint.BeforeFileSync && name.Contains(".corrupt-", StringComparison.Ordinal) ||
                failure == "manifest-publication" && step == GogArchiveManifestCheckpoint.BeforeRename && name == GogArchiveManifest.FileName ||
                failure == "after-rename" && step == GogArchiveManifestCheckpoint.BeforeDirectorySync && name == GogArchiveManifest.FileName)
                throw new IOException("Injected emergency restore fault.");
        });
        var service = new MetadataBackupService(root.RootPath, archiveStore: fault);
        var result = await service.RestoreArchiveMetadataAsync(reviewed, fixture.Settings, [GogArchiveEmergencyReview.EntryKey]);
        Assert.Equal(published ? GogArchiveRestoreOutcome.Uncertain : GogArchiveRestoreOutcome.Failed, Assert.Single(result.Entries).Outcome);
        Assert.Equal(quarantineVisible, result.QuarantinePath != null);
        Assert.Equal(published ? fixture.Files[0].Bytes : original, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));
        if (quarantineVisible)
            Assert.Equal(original, File.ReadAllBytes(Assert.Single(Quarantines(root))));
        else
            Assert.Empty(Quarantines(root));
    }

    [Fact]
    public async Task ReplacedDirectoryOrNewLocalBackupMakesTheReviewedEmergencyOperationStale()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var original = Corrupt(root);
        var reviewed = await Review(fixture, backup);
        Directory.Move(root.GetPath("archive", "Manual"), root.GetPath("former"));
        root.CreateDirectory("archive", "Manual");
        Assert.Equal(GogArchiveRestoreStatus.Stale, (await fixture.Service.RestoreArchiveMetadataAsync(reviewed,
            fixture.Settings, [GogArchiveEmergencyReview.EntryKey])).Status);
        var second = await Review(fixture, backup);
        File.WriteAllBytes(GogArchiveManifestTests.Backup(root), fixture.Files[0].Bytes);
        Assert.Equal(GogArchiveRestoreStatus.Stale, (await fixture.Service.RestoreArchiveMetadataAsync(second,
            fixture.Settings, [GogArchiveEmergencyReview.EntryKey])).Status);
        Assert.Equal(original, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));
        Assert.Empty(Quarantines(root));
    }

    [Fact]
    public async Task DamagedManifestWithMissingOrForeignMarkerCannotBeReboundByConfirmationOrRestore()
    {
        using var root = new TemporaryDirectory();
        var fixture = MakeFixture(root);
        var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
        var original = Corrupt(root);
        File.Delete(root.GetPath("archive", GogArchiveVolume.MarkerName));
        var before = await Review(fixture, backup);
        Assert.Empty(before.Plan.Entries);
        Assert.False(File.Exists(root.GetPath("archive", GogArchiveVolume.MarkerName)));
        Assert.Throws<GogArchiveMarkerMissingException>(() => GogArchiveVolume.Confirm(fixture.Settings));
        Assert.False(File.Exists(root.GetPath("archive", GogArchiveVolume.MarkerName)));
        File.WriteAllText(root.GetPath("archive", GogArchiveVolume.MarkerName), Guid.NewGuid().ToString("N"));
        var newBinding = GogArchiveVolume.Confirm(fixture.Settings);
        Assert.NotEqual(fixture.Settings.GogArchiveIdentity, newBinding.GogArchiveIdentity);
        var after = await fixture.Service.PreviewArchiveRestoreAsync(backup.FilePath, newBinding);
        Assert.Equal(GogArchiveManifestStatus.ArchiveMismatch, after!.Plan.TargetStatus);
        Assert.Empty(after.Plan.Entries);
        Assert.Equal(original, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));
    }

    [Fact]
    public async Task PrivateMount_EmergencyRestoreKeepsTheOriginalWhenTheMountChangesAfterQuarantine()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        var archive = root.CreateDirectory("archive");
        var underlying = root.CreateDirectory("original-medium");
        var replacement = root.CreateDirectory("replacement-medium");
        GogArchiveManifestTests.MountCommand("mount", "--bind", underlying, archive);
        var replaced = false;
        try
        {
            var fixture = MakeFixture(root);
            var backup = await fixture.Service.CreateBackupAsync(Content(fixture.Settings), MetadataBackupReason.Manual);
            var original = Corrupt(root);
            var reviewed = await Review(fixture, backup);
            var store = new GogArchiveManifestStore((step, name) =>
            {
                if (step != GogArchiveManifestCheckpoint.BeforeRename || name != GogArchiveManifest.FileName)
                    return;
                GogArchiveManifestTests.MountCommand("mount", "--bind", replacement, archive);
                replaced = true;
            });
            var service = new MetadataBackupService(root.RootPath, archiveStore: store);
            var result = await service.RestoreArchiveMetadataAsync(reviewed, fixture.Settings, [GogArchiveEmergencyReview.EntryKey]);
            Assert.True(replaced);
            Assert.Equal(GogArchiveRestoreOutcome.Failed, Assert.Single(result.Entries).Outcome);
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(underlying, GogArchiveManifest.FileName)));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(underlying, result.QuarantinePath!)));
            Assert.Empty(Directory.GetFileSystemEntries(replacement));
        }
        finally
        {
            if (replaced)
                GogArchiveManifestTests.MountCommand("umount", archive);
            GogArchiveManifestTests.MountCommand("umount", archive);
        }
    }

    private static byte[] Corrupt(TemporaryDirectory root, string value = "{\"assignments\":[")
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        File.WriteAllBytes(GogArchiveManifestTests.Primary(root), bytes);
        return bytes;
    }

    private static string[] Quarantines(TemporaryDirectory root) =>
        Directory.GetFiles(root.GetPath("archive"), GogArchiveManifest.FileName + ".corrupt-*");

    private static string[] PayloadPaths(TemporaryDirectory root) => Directory.GetFiles(root.GetPath("archive"), "*", SearchOption.AllDirectories)
        .Where(path => !Path.GetFileName(path).StartsWith(".retromind-", StringComparison.Ordinal)).ToArray();

    private static string[] SnapshotWithPayload(TemporaryDirectory root) => Directory.GetFiles(root.GetPath("archive"), "*", SearchOption.AllDirectories)
        .Where(path => Path.GetFileName(path) != GogArchiveManifest.FileName && Path.GetFileName(path) != GogArchiveManifest.LeaseName &&
            !Path.GetFileName(path).StartsWith(GogArchiveManifest.FileName + ".corrupt-", StringComparison.Ordinal))
        .Select(path => Path.GetRelativePath(root.RootPath, path) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
        .Order(StringComparer.Ordinal).ToArray();
}
