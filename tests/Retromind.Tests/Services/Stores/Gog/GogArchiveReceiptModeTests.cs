using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveReceiptModeTests
{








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

        UpdateRecordedStamp(Assert.Single(ReceiptPaths(root)), stamp => stamp.Remove("mode"));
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
        UpdateRecordedStamp(path, stamp => stamp.Remove("mode"));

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
            part["fileIdentity"]!["mode"] = null;
            document["sourceIdentity"]!["inode"] = directory.Identity.Inode + 1;
            File.WriteAllText(path, document.ToJsonString());
        }
        AssertChanged();

        void AssertChanged() => Assert.Equal(GogArchiveLocalFindingKind.ChangedInstaller,
            Assert.Single(setup.Store.CheckLocalInventory(setup.Settings, default).Findings).Kind);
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
    public async Task MalformedModeMakesAReceiptUnreadable(string json)
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("original");
        root.CreateFile("archive/Box/setup.sh", "original");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Box"));
        Saved(await Adopt(api, setup));
        UpdateRecordedStamp(Assert.Single(ReceiptPaths(root)), stamp => stamp["mode"] = JsonNode.Parse(json));

        var result = setup.Store.CheckLocalInventory(setup.Settings, default);
        Assert.Equal(GogArchiveLocalStatus.Partial, result.Status);
        Assert.Contains(result.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.Unreadable);
    }

    [Fact]
    public async Task BackupRestorePreservesUnknownAndExplicitZeroModesInV6Receipts()
    {
        using var root = new TemporaryDirectory();
        var fixture = GogArchiveBackupTests.MakeFixture(root);
        var receipts = ReceiptPaths(root).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, receipts.Length);
        UpdateRecordedStamp(receipts[0], stamp => stamp.Remove("mode"));
        UpdateRecordedStamp(receipts[1], stamp => stamp.Remove("mode"), origin: GogArchiveReceiptOrigin.Adopted);
        UpdateRecordedStamp(receipts[2], stamp => stamp["mode"] = 0);
        Assert.False(ReadV6Stamp(receipts[0]).ContainsKey("mode"));
        Assert.False(ReadV6Stamp(receipts[1]).ContainsKey("mode"));
        Assert.Equal(0, ReadV6Stamp(receipts[2])["mode"]!.GetValue<int>());

        var backup = await fixture.Service.CreateBackupAsync(GogArchiveBackupTests.Content(fixture.Settings), MetadataBackupReason.Manual);
        foreach (var receipt in receipts)
            File.Delete(receipt);

        var review = await GogArchiveBackupTests.Review(fixture, backup);
        var selected = review.Plan.Entries.Where(row => row.CanSelect).Select(row => row.Key).ToArray();
        Assert.Equal(3, selected.Length);
        var restored = await fixture.Service.RestoreArchiveMetadataAsync(review, fixture.Settings, selected);
        Assert.All(restored.Entries, item => Assert.Equal(GogArchiveRestoreOutcome.Restored, item.Outcome));
        Assert.False(ReadV6Stamp(receipts[0]).ContainsKey("mode"));
        var rewritten = ReadV6Stamp(receipts[1]);
        Assert.True(rewritten.ContainsKey("mode"));
        Assert.Null(rewritten["mode"]);
        Assert.Equal(0, ReadV6Stamp(receipts[2])["mode"]!.GetValue<int>());

        static JsonObject ReadV6Stamp(string path)
        {
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Equal(6, json["schemaVersion"]!.GetValue<int>());
            return json["files"]![0]!["fileIdentity"]!.AsObject();
        }
    }

    private static void UpdateRecordedStamp(string path, Action<JsonObject> update, GogArchiveReceiptOrigin? origin = null)
    {
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        if (origin is { } recordedOrigin)
            json["origin"] = (int)recordedOrigin;
        update(json["files"]![0]!["fileIdentity"]!.AsObject());
        File.WriteAllText(path, json.ToJsonString());
    }

    private static string Label(string key) => GogArchiveStrings.Get(key, string.Empty);

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string source, string destination);
}
