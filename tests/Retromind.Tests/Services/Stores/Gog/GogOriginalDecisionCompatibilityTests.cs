using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogOriginalDecisionCompatibilityTests
{
    private const string First = "setup_game_1.0.exe";
    private const string Second = "setup_game_2.0.exe";
    private const string Third = "setup_game_3.0.exe";
    private static readonly GogOriginalVariant English = new(GogInstallPlatform.Windows, "en", "main");
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    [Fact]
    public async Task ValidHistoricalAndCurrentDecisionsCanBeReadReconfirmedAndRevokedIndependently()
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        var firstPath = root.CreateFile("archive/Game/" + First, "first");
        var secondPath = root.CreateFile("archive/Game/" + Second, "second");
        root.CreateFile("archive/Game/" + Third, "third");
        var setup = await PrepareBound(root, api, First, Second, Third);
        var original = await setup.Store.ReadOriginalsAsync(setup.Settings);
        Assert.All(original, set => Assert.Equal(GogOriginalApprovalStatus.Missing, set.ApprovalStatus));
        var archive = root.GetPath("archive");
        foreach (var set in original)
            Assert.Equal(set.Fingerprint, Fingerprint(archive, setup.Snapshot, set, includeMode: true));
        await setup.Store.SaveOriginalsAsync(setup.Settings, original.Select(s => new GogOriginalSelection(s, GogOriginalDecisionKind.Approved, English)).ToArray());
        var path = DecisionPath(root);
        var document = ReadDocument(path);
        foreach (var name in new[] { First, Second })
            MakeHistorical(document, name, Fingerprint(archive, setup.Snapshot, original.Single(s => s.Key.Installer.FileName == name)));
        Entry(document, Second)["kind"] = (int)GogOriginalDecisionKind.Revoked;
        Entry(document, Second).Remove("variant");
        WriteDocument(path, document);
        var historicBytes = File.ReadAllBytes(path);
        var historicFirstEntry = Entry(document, First).DeepClone();
        var historicRevocation = Entry(document, Second).DeepClone();

        GogOriginalSet first;
        using (var watch = new GogArchiveManifestTests.OpenMonitor([firstPath, secondPath]))
        {
            var preview = await setup.Store.RefreshReviewedCleanupAsync(setup.Settings, default);
            first = preview.OriginalSets.Single(s => s.Key.Installer.FileName == First);
            Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired, first.ApprovalStatus);
            Assert.True(first.MatchesHistoricalFingerprint);
            Assert.False(first.Approved);
            Assert.False(Assert.Single(first.Decision!.LocalParts).RecordedStamp.HasMode);
            Assert.Equal(GogOriginalApprovalStatus.Revoked, preview.OriginalSets.Single(s => s.Key.Installer.FileName == Second).ApprovalStatus);
            Assert.Equal(GogOriginalApprovalStatus.Valid, preview.OriginalSets.Single(s => s.Key.Installer.FileName == Third).ApprovalStatus);
            Assert.Equal(GogArchiveStrings.OriginalReconfirmationRequired, new GogArchiveInventoryViewModel.OriginalApprovalRow(first, []).Status);
            Assert.Equal(historicBytes, File.ReadAllBytes(path));
            Assert.False(watch.HasActivity());
        }

        var third = (await setup.Store.ReadOriginalsAsync(setup.Settings)).Single(s => s.Key.Installer.FileName == Third);
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(third, GogOriginalDecisionKind.Revoked)]);
        document = ReadDocument(path);
        Assert.True(JsonNode.DeepEquals(historicFirstEntry, Entry(document, First)));
        Assert.True(JsonNode.DeepEquals(historicRevocation, Entry(document, Second)));
        Assert.True(Stamp(Entry(document, Third)).ContainsKey("mode"));

        var watchedBytes = new LongProgress();
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(first, GogOriginalDecisionKind.Approved, English)], watchedBytes);
        Assert.Equal(5, watchedBytes.Bytes);
        var renewed = (await setup.Store.ReadOriginalsAsync(setup.Settings)).Single(s => s.Key == first.Key);
        Assert.True(renewed.Approved);
        Assert.NotEqual(first.Decision.Revision, renewed.Decision!.Revision);
        Assert.True(Assert.Single(renewed.Decision.LocalParts).RecordedStamp.HasMode);
        Assert.Equal(English, renewed.Decision.Variant);
        Assert.True(JsonNode.DeepEquals(historicRevocation, Entry(ReadDocument(path), Second)));

        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(renewed, GogOriginalDecisionKind.Revoked)]);
        var revoked = (await setup.Store.ReadOriginalsAsync(setup.Settings)).Single(s => s.Key == first.Key);
        Assert.Equal(GogOriginalApprovalStatus.Revoked, revoked.ApprovalStatus);
        Assert.NotEqual(renewed.Decision.Revision, revoked.Decision!.Revision);
        Assert.True(Assert.Single(revoked.Decision.LocalParts).RecordedStamp.HasMode);
    }

    [Fact]
    public async Task ExplicitZeroIsPresentAndCheckedWhileHistoricalFingerprintStillRequiresConfirmation()
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        root.CreateFile("archive/Game/" + First, "known mode");
        var setup = await PrepareBound(root, api, First);
        var initial = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(initial, GogOriginalDecisionKind.Approved, English)]);
        var path = DecisionPath(root);
        var document = ReadDocument(path);
        Stamp(Entry(document, First))["mode"] = 0;
        WriteDocument(path, document);
        var explicitZero = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.True(Assert.Single(explicitZero.Decision!.LocalParts).RecordedStamp.HasMode);
        Assert.Equal((UnixFileMode)0, Assert.Single(explicitZero.Decision.LocalParts).Stamp.Mode);
        Assert.Equal(GogOriginalApprovalStatus.NotApplicable, explicitZero.ApprovalStatus);

        MakeHistorical(document, First, Fingerprint(root.GetPath("archive"), setup.Snapshot, initial));
        WriteDocument(path, document);
        var historical = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired, historical.ApprovalStatus);
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(historical, GogOriginalDecisionKind.Revoked)]);
        Assert.False(Stamp(Entry(ReadDocument(path), First)).ContainsKey("mode"));
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("archive")]
    [InlineData("schema")]
    [InlineData("duplicate")]
    [InlineData("variant")]
    [InlineData("missingParts")]
    [InlineData("invalidMode")]
    [InlineData("nullMode")]
    [InlineData("insertZero")]
    public async Task DamagedOrContradictoryDecisionsAreRejectedWithoutRewriting(string change)
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        root.CreateFile("archive/Game/" + First, "original");
        var setup = await PrepareBound(root, api, First);
        var initial = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(initial, GogOriginalDecisionKind.Approved, English)]);
        var path = DecisionPath(root);
        var document = ReadDocument(path);
        var entry = Entry(document, First);
        switch (change)
        {
            case "checksum":
                entry["fingerprint"] = new string('A', 64);
                break;
            case "archive":
                document["archiveId"] = new string('F', 64);
                break;
            case "schema":
                document["schema"] = 2;
                break;
            case "duplicate":
                entry["localParts"]!.AsArray().Add(entry["localParts"]![0]!.DeepClone());
                break;
            case "variant":
                entry["variant"]!["language"] = "EN";
                break;
            case "missingParts":
                entry.Remove("localParts");
                break;
            case "invalidMode":
                Stamp(entry)["mode"] = 4096;
                break;
            case "nullMode":
                Stamp(entry)["mode"] = null;
                break;
            case "insertZero":
                MakeHistorical(document, First, Fingerprint(root.GetPath("archive"), setup.Snapshot, initial));
                UpdateChecksum(document);
                Stamp(entry)["mode"] = 0;
                break;
        }
        WriteDocument(path, document, recompute: change is not ("checksum" or "insertZero"));
        var before = File.ReadAllBytes(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.Store.ReadOriginalsAsync(setup.Settings));
        var preview = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        Assert.Equal("Original.DocumentInvalid", Assert.Single(preview.Originals).Reason);
        Assert.Empty(preview.OriginalSets);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("permissions")]
    [InlineData("file")]
    [InlineData("bytes")]
    [InlineData("generation")]
    [InlineData("variant")]
    public async Task HistoricalFingerprintCannotCoverChangedConditionsOrAStaleConfirmation(string change)
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        var payload = root.CreateFile("archive/Game/" + First, "old");
        var setup = await PrepareBound(root, api, First);
        var initial = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(initial, GogOriginalDecisionKind.Approved, English)]);
        var path = DecisionPath(root);
        var document = ReadDocument(path);
        MakeHistorical(document, First, Fingerprint(root.GetPath("archive"), setup.Snapshot, initial));
        WriteDocument(path, document);
        var reviewed = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired, reviewed.ApprovalStatus);

        if (change == "permissions")
            File.SetUnixFileMode(payload, File.GetUnixFileMode(payload) ^ UnixFileMode.UserExecute);
        else if (change == "file")
        {
            File.Move(payload, root.GetPath("original.exe"));
            File.WriteAllText(payload, "old");
        }
        else if (change == "bytes")
            File.WriteAllText(payload, "new");
        else
        {
            if (change == "generation")
                Entry(document, First).Insert(4, "generation", JsonValue.Create(new string('A', 64)));
            else
                Entry(document, First)["variant"]!["platform"] = (int)GogInstallPlatform.Linux;
            WriteDocument(path, document);
        }
        var current = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.Equal(GogOriginalApprovalStatus.NotApplicable, current.ApprovalStatus);
        Assert.False(current.Approved);
        await Assert.ThrowsAsync<IOException>(() => setup.Store.SaveOriginalsAsync(setup.Settings,
            [new(reviewed, GogOriginalDecisionKind.Approved, English)]));
    }

    [Fact]
    public async Task BackupRestoreRetainsHistoricalEvidenceAndRevokesAffectedApproval()
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        root.CreateFile("archive/Game/" + First, "original");
        var setup = await PrepareBound(root, api, First);
        var initial = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(initial, GogOriginalDecisionKind.Approved, English)]);
        var path = DecisionPath(root);
        var document = ReadDocument(path);
        MakeHistorical(document, First, Fingerprint(root.GetPath("archive"), setup.Snapshot, initial));
        WriteDocument(path, document);
        var backupService = new MetadataBackupService(root.RootPath);
        var backup = await backupService.CreateBackupAsync(GogArchiveBackupTests.Content(setup.Settings), MetadataBackupReason.Manual);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(backup.FilePath))
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.EndsWith(GogArchiveManifestStore.OriginalsFile, StringComparison.Ordinal));
        var historic = Entry(document, First).DeepClone();
        File.Delete(root.GetPath("archive", GogArchiveManifest.FileName));
        var restore = Assert.IsType<PreparedArchiveRestore>(await backupService.PreviewArchiveRestoreAsync(backup.FilePath, setup.Settings));
        var restored = await backupService.RestoreArchiveMetadataAsync(restore, setup.Settings,
            restore.Plan.Entries.Where(entry => entry.CanSelect).Select(entry => entry.Key).ToArray());
        Assert.Equal(GogArchiveRestoreStatus.Finished, restored.Status);
        var current = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.Equal(GogOriginalApprovalStatus.Revoked, current.ApprovalStatus);
        var persisted = Entry(ReadDocument(path), First);
        Assert.True(JsonNode.DeepEquals(historic["localParts"], persisted["localParts"]));
        Assert.False(Stamp(persisted).ContainsKey("mode"));
    }

    [Fact]
    public async Task RestorationWithUnreadableAuthorityFencesReplayedApprovalsAndPreservesRevocations()
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        root.CreateFile("archive/Game/" + First, "first");
        root.CreateFile("archive/Game/" + Second, "second");
        var setup = await PrepareBound(root, api, First, Second);
        var initial = await setup.Store.ReadOriginalsAsync(setup.Settings);
        await setup.Store.SaveOriginalsAsync(setup.Settings, initial.Select(set =>
            new GogOriginalSelection(set, GogOriginalDecisionKind.Approved, English)).ToArray());
        var path = DecisionPath(root);
        var archive = root.GetPath("archive");
        var old = File.ReadAllBytes(path);
        var second = (await setup.Store.ReadOriginalsAsync(setup.Settings)).Single(set => set.Key.Installer.FileName == Second);
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(second, GogOriginalDecisionKind.Revoked)]);
        var revoked = Entry(ReadDocument(path), Second).DeepClone();
        var backupService = new MetadataBackupService(root.RootPath);
        var backup = await backupService.CreateBackupAsync(GogArchiveBackupTests.Content(setup.Settings), MetadataBackupReason.Manual);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(backup.FilePath))
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.EndsWith(GogArchiveManifestStore.OriginalAuthorityFile, StringComparison.Ordinal));

        File.WriteAllText(path, "damaged document");
        await RestoreManifest();
        Assert.Equal("damaged document", File.ReadAllText(path));
        Assert.True(File.Exists(Path.Combine(archive, GogArchiveManifestStore.OriginalAuthorityFile)));
        File.WriteAllBytes(path, old);
        var recovered = await new GogArchiveManifestStore().ReadOriginalsAsync(setup.Settings);
        Assert.All(recovered, item => Assert.Equal(GogOriginalApprovalStatus.Revoked, item.ApprovalStatus));
        Assert.True(JsonNode.DeepEquals(revoked, Entry(ReadDocument(Path.Combine(archive, GogArchiveManifestStore.OriginalAuthorityFile)), Second)));

        File.Delete(path);
        await RestoreManifest();
        File.WriteAllBytes(path, old);
        var first = (await new GogArchiveManifestStore().ReadOriginalsAsync(setup.Settings)).Single(set => set.Key.Installer.FileName == First);
        Assert.False(first.Approved);
        using var cancel = new CancellationTokenSource();
        var stopped = new GogArchiveManifestStore((eventId, name) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.BeforeRename && name == GogArchiveManifestStore.OriginalsFile)
                cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.SaveOriginalsAsync(setup.Settings,
            [new(first, GogOriginalDecisionKind.Approved, English)], ct: cancel.Token));
        Assert.Equal(old, File.ReadAllBytes(path));
        first = (await new GogArchiveManifestStore().ReadOriginalsAsync(setup.Settings)).Single(set => set.Key == first.Key);
        Assert.False(first.Approved);

        var progress = new LongProgress();
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(first, GogOriginalDecisionKind.Approved, English)], progress);
        Assert.Equal(5, progress.Bytes);
        recovered = await new GogArchiveManifestStore().ReadOriginalsAsync(setup.Settings);
        Assert.True(recovered.Single(item => item.Key == first.Key).Approved);
        Assert.Equal(GogOriginalApprovalStatus.Revoked, recovered.Single(item => item.Key == second.Key).ApprovalStatus);
        File.WriteAllBytes(path, old);
        Assert.All(await new GogArchiveManifestStore().ReadOriginalsAsync(setup.Settings), item => Assert.False(item.Approved));
        Assert.Equal("first", File.ReadAllText(Path.Combine(archive, "Game", First)));
        Assert.Equal("second", File.ReadAllText(Path.Combine(archive, "Game", Second)));

        async Task RestoreManifest()
        {
            File.Delete(Path.Combine(archive, GogArchiveManifest.FileName));
            var restore = Assert.IsType<PreparedArchiveRestore>(await backupService.PreviewArchiveRestoreAsync(backup.FilePath, setup.Settings));
            var result = await backupService.RestoreArchiveMetadataAsync(restore, setup.Settings,
                restore.Plan.Entries.Where(entry => entry.CanSelect).Select(entry => entry.Key).ToArray());
            Assert.Equal(GogArchiveRestoreStatus.Finished, result.Status);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryWithoutAnyReadableDecisionHistoryCannotAuthorizeAnOlderFile(bool missing)
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        root.CreateFile("archive/Game/" + First, "original");
        var setup = await PrepareBound(root, api, First);
        var initial = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(initial, GogOriginalDecisionKind.Approved, English)]);
        var path = DecisionPath(root);
        var old = File.ReadAllBytes(path);
        var backupService = new MetadataBackupService(root.RootPath);
        var backup = await backupService.CreateBackupAsync(GogArchiveBackupTests.Content(setup.Settings), MetadataBackupReason.Manual);
        if (missing) File.Delete(path);
        else File.WriteAllText(path, "damaged document");
        File.Delete(root.GetPath("archive", GogArchiveManifest.FileName));
        var restore = Assert.IsType<PreparedArchiveRestore>(await backupService.PreviewArchiveRestoreAsync(backup.FilePath, setup.Settings));
        Assert.Equal(GogArchiveRestoreStatus.Finished, (await backupService.RestoreArchiveMetadataAsync(restore, setup.Settings,
            restore.Plan.Entries.Where(entry => entry.CanSelect).Select(entry => entry.Key).ToArray())).Status);
        File.WriteAllBytes(path, old);

        var historical = Assert.Single(await new GogArchiveManifestStore().ReadOriginalsAsync(setup.Settings));
        Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired, historical.ApprovalStatus);
        Assert.False(historical.Approved);
        Assert.Equal(old, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task PrivateMount_RecoveredArchiveRejectsPreRecoveryApprovalAfterRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        var archive = root.CreateDirectory("archive");
        var backing = root.CreateDirectory("backing");
        var other = root.CreateDirectory("other");
        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
        DownloadSettings settings;
        byte[] old;
        try
        {
            root.CreateFile("archive/Game/" + First, "original");
            var setup = await PrepareBound(root, api, First);
            settings = setup.Settings;
            var original = Assert.Single(await setup.Store.ReadOriginalsAsync(settings));
            await setup.Store.SaveOriginalsAsync(settings, [new(original, GogOriginalDecisionKind.Approved, English)]);
            var path = DecisionPath(root);
            old = File.ReadAllBytes(path);
            var backupService = new MetadataBackupService(root.RootPath);
            var backup = await backupService.CreateBackupAsync(GogArchiveBackupTests.Content(settings), MetadataBackupReason.Manual);
            File.WriteAllText(path, "damaged document");
            File.Delete(Path.Combine(archive, GogArchiveManifest.FileName));
            var restore = Assert.IsType<PreparedArchiveRestore>(await backupService.PreviewArchiveRestoreAsync(backup.FilePath, settings));
            var keys = restore.Plan.Entries.Where(entry => entry.CanSelect).Select(entry => entry.Key).ToArray();
            var interrupted = new GogArchiveManifestStore((eventId, name) =>
            {
                if (eventId == GogArchiveManifestCheckpoint.BeforeDirectorySync && name == GogArchiveManifestStore.OriginalAuthorityFile)
                    throw new IOException("Simulated authority-directory synchronization failure.");
            });
            var outcome = await interrupted.RestoreBackupAsync(settings, restore.Plan, keys, default);
            Assert.DoesNotContain(outcome.Entries, entry => entry.Outcome == GogArchiveRestoreOutcome.Restored);
            Assert.False(File.Exists(Path.Combine(archive, GogArchiveManifest.FileName)));
            restore = Assert.IsType<PreparedArchiveRestore>(await backupService.PreviewArchiveRestoreAsync(backup.FilePath, settings));
            Assert.Equal(GogArchiveRestoreStatus.Finished, (await backupService.RestoreArchiveMetadataAsync(restore, settings, keys)).Status);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", archive); }

        GogArchiveManifestTests.MountCommand("mount", "--bind", other, archive);
        try { await Assert.ThrowsAsync<GogArchiveVolumeException>(() => new GogArchiveManifestStore().ReadOriginalsAsync(settings)); }
        finally { GogArchiveManifestTests.MountCommand("umount", archive); }

        GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
        try
        {
            File.WriteAllBytes(DecisionPath(root), old);
            var original = Assert.Single(await new GogArchiveManifestStore().ReadOriginalsAsync(settings));
            Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired, original.ApprovalStatus);
            Assert.Equal("original", File.ReadAllText(Path.Combine(archive, "Game", First)));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", archive); }
    }

    [Fact]
    public async Task CancellationAndCompetingWritesLeaveTheHistoricalDocumentInPlaceUntilExplicitRetry()
    {
        using var root = new TemporaryDirectory();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        root.CreateFile("archive/Game/" + First, "original");
        var setup = await PrepareBound(root, api, First);
        var original = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(original, GogOriginalDecisionKind.Approved, English)]);
        var path = DecisionPath(root);
        var document = ReadDocument(path);
        MakeHistorical(document, First, Fingerprint(root.GetPath("archive"), setup.Snapshot, original));
        WriteDocument(path, document);
        var legacyBytes = File.ReadAllBytes(path);
        var reviewed = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        using var cancel = new CancellationTokenSource();
        var cancelled = new GogArchiveManifestStore((eventId, name) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.BeforeRename && name == GogArchiveManifestStore.OriginalsFile)
                cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.SaveOriginalsAsync(setup.Settings,
            [new(reviewed, GogOriginalDecisionKind.Approved, English)], ct: cancel.Token));
        Assert.Equal(legacyBytes, File.ReadAllBytes(path));

        var changed = new GogArchiveManifestStore((eventId, name) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.BeforeRename && name == GogArchiveManifestStore.OriginalsFile)
                File.AppendAllText(path, Environment.NewLine);
        });
        await Assert.ThrowsAsync<IOException>(() => changed.SaveOriginalsAsync(setup.Settings,
            [new(reviewed, GogOriginalDecisionKind.Approved, English)]));
        Assert.NotEqual(legacyBytes, File.ReadAllBytes(path));
        var reopened = Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings));
        Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired, reopened.ApprovalStatus);
        Assert.Equal(reviewed.Decision!.Revision, reopened.Decision!.Revision);

        await setup.Store.SaveOriginalsAsync(setup.Settings, [new(reopened, GogOriginalDecisionKind.Approved, English)]);
        Assert.True(Assert.Single(await setup.Store.ReadOriginalsAsync(setup.Settings)).Approved);
    }

    internal static string Fingerprint(string archive, GogArchiveManifestSnapshot snapshot, GogOriginalSet set, bool includeMode = false)
    {
        var assignment = snapshot.Assignments.Single(a => a.ProductId == set.Key.ProductId);
        using var root = new DirectoryHandle(archive, ReadEntryIdentity(archive)!.Value);
        var marker = root.ObserveFile(GogArchiveVolume.MarkerName)!.Value;
        var fileSystem = root.ReadExtFileSystemBinding();
        var directory = ReadEntryIdentity(Path.Combine(archive, set.Key.Installer.Directory))!.Value;
        EntryIdentity StableId(EntryIdentity value) => fileSystem == null ? value : value with { MountId = 0, DeviceMajor = 0, DeviceMinor = 0 };
        object StampInFingerprint(FileStamp stamp) => includeMode ? stamp with { Identity = StableId(stamp.Identity) } : new
        {
            Identity = StableId(stamp.Identity), stamp.Size, stamp.ChangeSeconds, stamp.ChangeNanoseconds,
            stamp.WriteSeconds, stamp.WriteNanoseconds
        };
        var body = new
        {
            Id = snapshot.ArchiveId, fileSystem, Marker = StampInFingerprint(marker), Directory = StableId(directory),
            set.Key, assignment.RelativePath, assignment.BaseProductId, set.Generation,
            Proven = set.ProvenVariant is { IsConcrete: true } variant ? variant : null,
            Files = set.Parts.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new { p.Name, Stamp = StampInFingerprint(p.Stamp), p.Sha256 })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body, ReceiptJson)));
    }

    internal static JsonObject ReadDocument(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    internal static void MakeHistorical(JsonObject document, string name, string fingerprint)
    {
        var entry = Entry(document, name);
        entry["fingerprint"] = fingerprint;
        foreach (var part in entry["localParts"]!.AsArray())
            part!["stamp"]!.AsObject().Remove("mode");
    }

    internal static void WriteDocument(string path, JsonObject document, bool recompute = true)
    {
        if (recompute)
            UpdateChecksum(document);
        File.WriteAllText(path, document.ToJsonString(ReceiptJson));
    }

    private static void UpdateChecksum(JsonObject document)
    {
        var body = new JsonObject { ["archiveId"] = document["archiveId"]!.DeepClone(), ["entries"] = document["entries"]!.DeepClone() };
        document["checksum"] = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body, ReceiptJson)));
    }

    private static JsonObject Entry(JsonObject document, string name) =>
        document["entries"]!.AsArray().Select(e => e!.AsObject())
            .Single(e => e["key"]!["installer"]!["fileName"]!.GetValue<string>() == name);

    private static JsonObject Stamp(JsonObject entry) => entry["localParts"]![0]!["stamp"]!.AsObject();

    private static string DecisionPath(TemporaryDirectory root) => root.GetPath("archive", GogArchiveManifestStore.OriginalsFile);

    private static Task<Context> PrepareBound(TemporaryDirectory root, GogArchiveInventoryTests.Fixture api, params string[] names) =>
        Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game", InstallerSets:
            [.. names.Select(name => new GogArchiveInstallerReference("Game", name))]));

    private sealed class LongProgress : IProgress<long>
    {
        public long Bytes { get; private set; }
        public void Report(long value) => Bytes = value;
    }
}
