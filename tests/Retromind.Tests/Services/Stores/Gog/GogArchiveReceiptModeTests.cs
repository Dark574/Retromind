using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveReceiptModeTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task MissingModeIsUnknownWhileAnExplicitZeroStillRequiresAMatch(int schema, bool explicitZero)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        var published = Saved(await Adopt(api, setup));
        var receiptPath = Assert.Single(ReceiptPaths(root));
        UpdateRecordedStamp(receiptPath, schema, stamp =>
        {
            if (explicitZero)
                stamp["mode"] = 0;
            else
                stamp.Remove("mode");
        });
        var bytes = File.ReadAllBytes(receiptPath);

        var local = setup.Store.CheckLocalInventory(setup.Settings, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, local.Status);
        if (explicitZero)
            Assert.Equal(GogArchiveLocalFindingKind.ChangedInstaller, Assert.Single(local.Findings).Kind);
        else
            Assert.Empty(local.Findings);

        var snapshot = await setup.Store.LoadAsync(setup.Settings);
        var verification = setup.Store.ReadImportVerificationEvidence(setup.Settings, snapshot, "123", default);
        Assert.Equal(GogArchiveLocalStatus.Complete, verification.Status);
        var read = Assert.Single(Assert.Single(verification.Receipts).Files);
        Assert.Equal(explicitZero, read.RecordedFileIdentity.HasMode);
        Assert.Equal((UnixFileMode)0, read.FileIdentity.Mode);
        Assert.Equal(explicitZero ? 0 : 1, verification.Unchanged.Count);
        Assert.False(setup.Store.IsRecordedAtCurrentLocation(setup.Settings, snapshot, Assert.Single(verification.Receipts)));

        var integrity = await setup.Store.CheckIntegrityAsync(setup.Settings, new HashSet<string> { "123" }, null, default);
        Assert.Equal(explicitZero ? GogArchiveIntegrityFinding.Changed : GogArchiveIntegrityFinding.Match,
            Assert.Single(integrity.Files).Finding);

        var recorded = Assert.Single(published.Files).FileIdentity;
        var current = recorded with { Mode = 0 };
        Assert.NotEqual(recorded, current);
        Assert.True(read.RecordedFileIdentity.MatchesLocalObservation(current));
        Assert.Equal(bytes, File.ReadAllBytes(receiptPath));
    }

    [Fact]
    public async Task MissingModeCannotHideMetadataChangesOrAnIncorrectDigest()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var payload = root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        Saved(await Adopt(api, setup));
        Assert.Empty(setup.Store.CheckLocalInventory(setup.Settings, default).Findings);
        File.SetUnixFileMode(payload, File.GetUnixFileMode(payload) ^ UnixFileMode.UserExecute);
        Assert.Equal(GogArchiveLocalFindingKind.ChangedInstaller,
            Assert.Single(setup.Store.CheckLocalInventory(setup.Settings, default).Findings).Kind);

        UpdateRecordedStamp(Assert.Single(ReceiptPaths(root)), 3, stamp => stamp.Remove("mode"));
        File.SetLastWriteTimeUtc(payload, DateTime.UtcNow.AddDays(-1));
        Assert.Equal(GogArchiveLocalFindingKind.ChangedInstaller,
            Assert.Single(setup.Store.CheckLocalInventory(setup.Settings, default).Findings).Kind);
        Assert.Equal(GogArchiveIntegrityFinding.Changed, await Verify());

        File.WriteAllText(payload, "modified");
        Assert.Equal(GogArchiveIntegrityFinding.Damaged, await Verify());

        async Task<GogArchiveIntegrityFinding> Verify() => Assert.Single((await setup.Store.CheckIntegrityAsync(
            setup.Settings, new HashSet<string> { "123" }, null, default)).Files).Finding;
    }

    [Fact]
    public async Task MissingModeCannotHideAnUnsafeEntryOrADifferentSourceDirectory()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        var payload = root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        Saved(await Adopt(api, setup));
        var path = Assert.Single(ReceiptPaths(root));
        UpdateRecordedStamp(path, 3, stamp => stamp.Remove("mode"));

        var outside = root.GetPath("original.sh");
        File.Move(payload, outside);
        Assert.Equal(0, Link(outside, payload));
        AssertChanged();

        File.Delete(payload);
        File.CreateSymbolicLink(payload, outside);
        AssertChanged();

        File.Delete(payload);
        File.Move(outside, payload);
        var source = Path.GetDirectoryName(payload)!;
        using (var directory = new DirectoryHandle(source, ReadEntryIdentity(source)!.Value))
        {
            var actual = directory.ObserveFile(Path.GetFileName(payload))!.Value;
            var document = JsonNode.Parse(File.ReadAllText(path))!;
            var part = document["files"]![0]!;
            part["fileIdentity"] = JsonSerializer.SerializeToNode(actual, JsonSerializerOptions.Web);
            part["fileIdentity"]!.AsObject().Remove("mode");
            document["sourceIdentity"]!["inode"] = directory.Identity.Inode + 1;
            File.WriteAllText(path, document.ToJsonString());
        }
        AssertChanged();

        void AssertChanged() => Assert.Equal(GogArchiveLocalFindingKind.ChangedInstaller,
            Assert.Single(setup.Store.CheckLocalInventory(setup.Settings, default).Findings).Kind);
    }

    [Fact]
    public async Task PrivateMount_LegacyReceiptSurvivesARemountButDoesNotAcceptAReplacementVolume()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;

        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = SingleProduct("original");
        var archive = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var replacement = root.CreateDirectory("replacement");
        Context? setup = null;
        await WithArchiveMounted(original, async () =>
        {
            root.CreateFile("archive/Box/setup.sh", "original");
            setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
            Saved(await Adopt(api, setup));
            UpdateRecordedStamp(Directory.GetFiles(root.GetPath("archive/Box"), GogArchivePackageReceipt.Prefix + "*.json").Single(),
                3, stamp => stamp.Remove("mode"));
            Assert.Empty(setup.Store.CheckLocalInventory(setup.Settings, default).Findings);
        });
        Assert.NotNull(setup);

        GogArchiveManifestTests.MountCommand("mount", "-t", "tmpfs", "none", replacement);
        try
        {
            await WithArchiveMounted(replacement, () =>
            {
                var result = setup.Store.CheckLocalInventory(setup.Settings, default);
                Assert.Equal(GogArchiveLocalStatus.Unavailable, result.Status);
                Assert.Equal(GogArchiveManifestStatus.VolumeDifferent, result.ManifestStatus);
                Assert.Empty(result.Findings);
                return Task.CompletedTask;
            });
        }
        finally { GogArchiveManifestTests.MountCommand("umount", replacement); }

        await WithArchiveMounted(original, () =>
        {
            var result = setup.Store.CheckLocalInventory(setup.Settings, default);
            Assert.Equal(GogArchiveLocalStatus.Complete, result.Status);
            Assert.Empty(result.Findings);
            return Task.CompletedTask;
        });

        async Task WithArchiveMounted(string backing, Func<Task> check)
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", backing, archive);
            try { await check(); }
            finally { GogArchiveManifestTests.MountCommand("umount", archive); }
        }
    }

    [Fact]
    public void LocalObservationIgnoresOnlyAnUnrecordedModeAndTheHistoricalMountId()
    {
        var recorded = new FileStamp(new(1, 21, 8, 1, 0x8000), 42, 23, 24, 25, 26, UnixFileMode.UserRead);
        var remounted = recorded with { Identity = recorded.Identity with { MountId = 99 } };
        var legacy = new GogArchiveRecordedFileStamp(recorded with { Mode = 0 }, HasMode: false);
        var known = new GogArchiveRecordedFileStamp(recorded, HasMode: true);
        Assert.True(known.MatchesLocalObservation(remounted));
        Assert.NotEqual(recorded, remounted);
        Assert.True(legacy.MatchesLocalObservation(remounted));
        var chmod = remounted with { Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
        Assert.True(legacy.MatchesLocalObservation(chmod));
        Assert.False(known.MatchesLocalObservation(chmod));
        Assert.NotEqual(remounted, chmod);

        FileStamp[] changed =
        [
            remounted with { Size = 43 },
            remounted with { ChangeSeconds = 43 },
            remounted with { ChangeNanoseconds = 43 },
            remounted with { WriteSeconds = 43 },
            remounted with { WriteNanoseconds = 43 },
            remounted with { Identity = remounted.Identity with { Inode = 43 } },
            remounted with { Identity = remounted.Identity with { DeviceMajor = 9 } },
            remounted with { Identity = remounted.Identity with { DeviceMinor = 9 } },
            remounted with { Identity = remounted.Identity with { FileType = 0x4000 } }
        ];
        Assert.All(changed, stamp => Assert.False(legacy.MatchesLocalObservation(stamp)));
        Assert.False(GogArchiveManifestStore.SameCleanupStamp(legacy.Stamp, remounted, canRebind: true));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("4096")]
    [InlineData("32768")]
    [InlineData("1.5")]
    [InlineData("\"0600\"")]
    [InlineData("null")]
    public async Task MalformedModeMakesAReceiptUnreadable(string json)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        Saved(await Adopt(api, setup));
        UpdateRecordedStamp(Assert.Single(ReceiptPaths(root)), 3, stamp => stamp["mode"] = JsonNode.Parse(json));

        var result = setup.Store.CheckLocalInventory(setup.Settings, default);
        Assert.Equal(GogArchiveLocalStatus.Partial, result.Status);
        Assert.Contains(result.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.Unreadable);
    }

    [Fact]
    public async Task BackupRestorePreservesAbsentAndExplicitModesInMixedV2AndV3Receipts()
    {
        using var root = new TemporaryDirectory();
        var fixture = GogArchiveBackupTests.MakeFixture(root);
        var receipts = ReceiptPaths(root).Order(StringComparer.Ordinal).ToArray();
        UpdateRecordedStamp(receipts[0], 2, stamp => stamp.Remove("mode"));
        UpdateRecordedStamp(receipts[1], 3, stamp => stamp.Remove("mode"), forceReserialization: true);
        UpdateRecordedStamp(receipts[2], 2, stamp => stamp["mode"] = 0);

        var backup = await fixture.Service.CreateBackupAsync(GogArchiveBackupTests.Content(fixture.Settings), MetadataBackupReason.Manual);
        foreach (var receipt in receipts)
            File.Delete(receipt);

        var review = await GogArchiveBackupTests.Review(fixture, backup);
        var selected = review.Plan.Entries.Where(row => row.CanSelect).Select(row => row.Key).ToArray();
        Assert.Equal(3, selected.Length);
        var restored = await fixture.Service.RestoreArchiveMetadataAsync(review, fixture.Settings, selected);
        Assert.All(restored.Entries, item => Assert.Equal(GogArchiveRestoreOutcome.Restored, item.Outcome));
        for (var index = 0; index < receipts.Length; index++)
        {
            var json = JsonNode.Parse(File.ReadAllText(receipts[index]))!;
            Assert.Equal(3, json["schemaVersion"]!.GetValue<int>());
            var stamp = json["files"]![0]!["fileIdentity"]!.AsObject();
            if (index == 2)
                Assert.Equal(0, stamp["mode"]!.GetValue<int>());
            else
                Assert.False(stamp.ContainsKey("mode"));
        }
    }

    private static void UpdateRecordedStamp(string path, int schema, Action<JsonObject> update, bool forceReserialization = false)
    {
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["schemaVersion"] = schema;
        if (forceReserialization)
            json["origin"] = (int)GogArchiveReceiptOrigin.Adopted;
        update(json["files"]![0]!["fileIdentity"]!.AsObject());
        File.WriteAllText(path, json.ToJsonString());
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string source, string destination);
}
