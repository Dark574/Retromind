using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task ArchiveCheckUpdates_CoreKeeperWorkflowKeepsOther861FoldersAndTheFullCheckDate()
    {
        using var fixture = new Fixture(enableCleanup: false, recordChecks: true);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var old = await fixture.AdoptInPlace(version: "1.3.1.2-9977");
        var folder = old.Assignment.RelativePath;
        var unrelated = Enumerable.Range(10000, 861).Select(id =>
        {
            var title = "Other " + id;
            fixture.Root.CreateDirectory("Archive", title);
            return new GogArchiveAssignment(id.ToString(System.Globalization.CultureInfo.InvariantCulture), title, title);
        }).ToArray();
        var snapshot = await fixture.Store.LoadAsync(fixture.Settings);
        File.WriteAllText(Path.Combine(fixture.Archive, GogArchiveManifest.FileName),
            JsonSerializer.Serialize(snapshot.Document! with { Assignments = [old.Assignment, .. unrelated] },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var health = new LibraryHealthService(fixture.Root.RootPath, fixture.Root.GetPath("Library"), fixture.Checks);
        await health.CheckArchiveAsync(fixture.Settings, default);
        var target = GogArchiveTarget.Capture(fixture.Settings);
        var baseline = await fixture.Checks.ReadAsync(target, default);
        var fullDate = baseline.Local!.CompletedAt;
        Assert.NotNull(fullDate);
        Assert.Equal(862, baseline.Local.Observation!.Products.Length);
        Assert.NotNull(Assert.Single(baseline.Shards.SelectMany(shard => shard.Content)).SucceededAt);

        using var model = MakeModel(fixture.Checks, fixture.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        const string replacementName = "setup_core_keeper_1.3.1.3-35bc.sh";
        GogArchiveManifestTests.OpenMonitor? publication = null;
        var listings = new List<string>();
        var publisher = new GogArchiveManifestStore((step, directory) =>
        {
            if (step == GogArchiveManifestCheckpoint.LocalCheckDirectoryListed)
                listings.Add(directory);
        }, fixture.Checks);
        GogArchivePackageReceipt replacement;
        try
        {
            replacement = await fixture.Publish("11", "1.3.1.3-35bc", "replacement", [old],
                platform: GogInstallPlatform.Linux, installerFileName: replacementName, publisher: publisher, historicalReceipt: true, publicationCheckpoint: (step, _) =>
                {
                    if (step == GogArchivePublicationStep.PartPublished)
                        publication = new([Path.Combine(fixture.Archive, folder, replacementName)]);
                });
            Assert.Equal(1, Assert.Single(publication!.CountOpens()).Value);
        }
        finally { publication?.Dispose(); }
        Assert.Equal([".", folder], listings.Order(StringComparer.Ordinal));
        var newlyPublished = await fixture.Checks.ReadAsync(target, default);
        var publishedContent = Assert.Single(newlyPublished.Shards.SelectMany(shard => shard.Content),
            row => row.Generation == replacement.GenerationId);
        Assert.NotNull(publishedContent.SucceededAt);
        Assert.Equal(replacement.Files[0].FileIdentity, Assert.Single(publishedContent.Parts).Stamp);
        Assert.Equal(fullDate, newlyPublished.Local!.CompletedAt);
        Assert.Equal(863, newlyPublished.Local.Observation!.Directories.Count);
        foreach (var other in unrelated)
        {
            var prior = baseline.Local.Observation.Directories[other.RelativePath];
            var current = newlyPublished.Local.Observation!.Directories[other.RelativePath];
            Assert.Equal(JsonSerializer.Serialize(prior), JsonSerializer.Serialize(current));
        }

        await NotifyArchiveAndWait(model);
        var row = model.OverviewProducts.Single(product => product.Id == "11");
        Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"),
            row.InstallerSets.Single(set => set.Key == replacement.GenerationId).ContentCheck);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var candidate = Assert.Single(preview.ManualRows, row => row.Previous?.GenerationId == old.GenerationId);
        using var removal = new GogArchiveManifestTests.OpenMonitor([fixture.PartPath(old), fixture.PartPath(replacement)]);
        var result = await fixture.Store.RemoveReviewedInstallerAsync(fixture.Settings, preview, candidate, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(old.Files[0].Size + replacement.Files[0].Size, result.CheckedBytes);
        Assert.All(removal.CountOpens(), file => Assert.Equal(1, file.Value));
        Assert.False(File.Exists(fixture.PartPath(old)));

        await NotifyArchiveAndWait(model);
        AssertCurrent(model);
        var reopenedStore = new GogArchiveCheckStore(fixture.Root.RootPath);
        var reopenedManifest = new GogArchiveManifestStore(checks: reopenedStore);
        using var reopened = MakeModel(reopenedStore, reopenedManifest);
        await reopened.LoadAssignments.ExecuteAsync(null);
        AssertCurrent(reopened);
        var restored = await reopenedStore.ReadAsync(target, default);
        Assert.Equal(fullDate, restored.Local!.CompletedAt);
        Assert.True(Assert.Single(restored.Shards.SelectMany(shard => shard.Content),
            row => row.Generation == replacement.GenerationId).AttemptedAt >= publishedContent.AttemptedAt);
        Assert.Empty(api.RequestPaths);
        output.WriteLine($"862 products. Scoped refresh listed {listings.Count} directories (archive root and affected folder). Published installer opened once " +
            $"({replacement.Files[0].Size} bytes). Removal read {result.CheckedBytes} bytes in two installer opens. HTTP requests: 0.");

        GogArchiveInventoryViewModel MakeModel(GogArchiveCheckStore checks, GogArchiveManifestStore store) => new(
            new GogArchiveInventory(api.Auth, api.Library, api.Installer) { CheckStore = checks }, () => fixture.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), store);

        void AssertCurrent(GogArchiveInventoryViewModel modelToCheck)
        {
            var product = modelToCheck.OverviewProducts.Single(product => product.Id == "11");
            Assert.Equal(GogArchiveStrings.Get("Manager.LocalClear", "No local findings"),
                modelToCheck.ArchiveRows.Single(row => row.Product.Id == "11").LocalStatus);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"),
                product.InstallerSets.Single(set => set.Key == replacement.GenerationId).ContentCheck);
        }
    }

    [Theory]
    [InlineData("new-installer")]
    [InlineData("community-patch")]
    [InlineData("unreadable-candidate")]
    [InlineData("missing-candidate")]
    [InlineData("changed-installer")]
    [InlineData("missing-installer")]
    [InlineData("renamed-installer")]
    [InlineData("unchanged-ignore")]
    [InlineData("replaced-ignore")]
    public async Task ArchiveCheckUpdates_DoesNotAbsorbExternalChangesInASharedDlcFolder(string change)
    {
        using var fixture = new Fixture(recordChecks: true);
        var current = await fixture.Publish("11", "1", "game", platform: GogInstallPlatform.Linux, installerFileName: "game.sh");
        var folder = current.Assignment.RelativePath;
        var dlc = await fixture.Publish("22", "2", "dlc", platform: GogInstallPlatform.Linux, parent: "11", installerFileName: "dlc.sh");
        Assert.Equal(folder, dlc.SourceDirectory);
        var ignored = fixture.Root.CreateFile($"Archive/{folder}/ignored.sh", "keep this ignore");
        var oldCandidate = change == "missing-candidate"
            ? fixture.Root.CreateFile($"Archive/{folder}/foreign-old.sh", "different installer") : null;
        var snapshot = await fixture.Store.LoadAsync(fixture.Settings);
        File.WriteAllText(Path.Combine(fixture.Archive, GogArchiveManifest.FileName),
            JsonSerializer.Serialize(snapshot.Document! with { IgnoredImports = [new(folder, ["ignored.sh"])] },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        fixture.Checks.RecordLocal(fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true));

        string? candidate = null;
        switch (change)
        {
            case "new-installer":
                candidate = "foreign.sh";
                fixture.Root.CreateFile($"Archive/{folder}/{candidate}", "untracked installer");
                break;
            case "community-patch":
                fixture.Root.CreateFile($"Archive/{folder}/community-patch.zip", "untracked patch");
                break;
            case "unreadable-candidate":
                File.CreateSymbolicLink(Path.Combine(fixture.Archive, folder, "foreign.sh"), fixture.PartPath(dlc));
                break;
            case "missing-candidate":
                File.Delete(oldCandidate!);
                break;
            case "changed-installer":
                File.AppendAllText(fixture.PartPath(dlc), "changed");
                break;
            case "missing-installer":
                File.Delete(fixture.PartPath(dlc));
                break;
            case "renamed-installer":
                candidate = "moved.sh";
                File.Move(fixture.PartPath(dlc), Path.Combine(fixture.Archive, folder, candidate));
                break;
            case "replaced-ignore":
                File.Delete(ignored);
                File.WriteAllText(ignored, "unrelated installer");
                candidate = "ignored.sh";
                break;
        }
        var replacement = await fixture.Publish("11", "2", "replacement", [current],
            platform: GogInstallPlatform.Linux, installerFileName: "game-2.sh");
        var data = await fixture.Checks.ReadAsync(GogArchiveTarget.Capture(fixture.Settings), default);
        var overview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var local = await fixture.Store.ReadLocalCheckDisplayAsync(fixture.Settings, overview.Overview,
            overview.InstallerPresence, data.Local, default);
        Assert.NotNull(local);
        Assert.Equal("ignored.sh", Assert.Single(overview.Overview.Manifest.IgnoredImports).Reference.FileName);
        Assert.NotNull(Assert.Single(data.Shards.SelectMany(shard => shard.Content), row => row.Generation == replacement.GenerationId).SucceededAt);
        if (candidate != null)
            Assert.Contains(local.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate &&
                finding.Path == folder + "/" + candidate);
        if (change == "changed-installer")
            Assert.Contains(local.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.ChangedInstaller && finding.Assignment?.ProductId == "22");
        if (change is "missing-installer" or "renamed-installer")
            Assert.Contains(local.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.MissingInstaller && finding.Assignment?.ProductId == "22");
        if (change is "community-patch" or "missing-candidate" or "unreadable-candidate")
            Assert.Equal(["11", "22"], local.Stale.Order());
        if (change == "unreadable-candidate")
            Assert.Contains(local.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.Unreadable &&
                finding.Path == folder + "/foreign.sh");
        if (change == "unchanged-ignore")
        {
            Assert.Empty(local.Findings);
            Assert.Empty(local.Stale);
            Assert.Equal(["11", "22"], local.Checked.Order());
        }
    }

    [Fact]
    public async Task ArchiveCheckUpdates_AutomaticCleanupPersistsTheCheckedReplacementAndLocalStock()
    {
        using var fixture = new Fixture(recordChecks: true);
        var old = await fixture.Publish("11", "1", "older", installerFileName: "setup_1.exe");
        var replacement = await fixture.Publish("11", "2", "new", [old], installerFileName: "setup_2.exe");
        var full = fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true);
        fixture.Checks.RecordLocal(full);
        using var reads = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, old).Concat(PartPaths(fixture, replacement)));

        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, replacement, old)], () => true));
        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.All(reads.CountOpens(), file => Assert.Equal(PartPaths(fixture, old).Contains(file.Key) ? 0 : 1, file.Value));

        var data = await fixture.Checks.ReadAsync(GogArchiveTarget.Capture(fixture.Settings), default);
        var overview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var local = await fixture.Store.ReadLocalCheckDisplayAsync(fixture.Settings, overview.Overview,
            overview.InstallerPresence, data.Local, default);
        Assert.Equal(full.CheckedAt, data.Local!.CompletedAt);
        Assert.Contains("11", local!.Checked);
        Assert.Empty(local.Findings);
        Assert.Empty(local.Stale);
        var content = Assert.Single(data.Shards.SelectMany(shard => shard.Content), row => row.Generation == replacement.GenerationId);
        Assert.NotNull(content.SucceededAt);
        Assert.All(content.Parts, part => Assert.Equal(GogArchiveIntegrityFinding.Match, part.Finding));
    }

    [Fact]
    public async Task ArchiveCheckUpdates_InterruptedMultipartPublicationOnlyBecomesCurrentAfterACompleteRetry()
    {
        using var fixture = new Fixture(recordChecks: true);
        var old = await fixture.Publish("11", "1", "old", installerFileName: "setup_1.exe");
        fixture.Checks.RecordLocal(fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true));
        await Assert.ThrowsAsync<IOException>(() => fixture.Publish("11", "2", "new", [old], installerFileName: "setup_2.exe",
            publicationCheckpoint: (step, _) =>
            {
                if (step == GogArchivePublicationStep.PartPublished)
                    throw new IOException("Synthetic interruption");
            }));
        var target = GogArchiveTarget.Capture(fixture.Settings);
        var interrupted = await fixture.Checks.ReadAsync(target, default);
        Assert.Equal(old.GenerationId, Assert.Single(interrupted.Shards.SelectMany(shard => shard.Content)).Generation);
        Assert.Contains((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Issues,
            issue => issue.Problem == GogArchiveReceiptProblem.PublicationPending);
        var replacement = await fixture.Publish("11", "2", "new", [old], installerFileName: "setup_2.exe");
        Assert.Empty((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Issues);
        var complete = await fixture.Checks.ReadAsync(target, default);
        var content = Assert.Single(complete.Shards.SelectMany(shard => shard.Content), row => row.Generation == replacement.GenerationId);
        Assert.NotNull(content.SucceededAt);
        Assert.Equal(2, content.Parts.Length);
    }

    [Fact]
    public async Task ArchiveCheckUpdates_AnUnavailableProfileDoesNotTurnPublicationIntoAFailure()
    {
        using var fixture = new Fixture();
        var failures = 0;
        var checkStore = new GogArchiveCheckStore(fixture.Root.RootPath, () =>
        {
            failures++;
            throw new IOException("Synthetic profile failure before replacing observation");
        });
        var receiver = new GogArchiveManifestStore(checks: checkStore);
        var receipt = await fixture.Publish("11", "1", "archive bytes", publisher: receiver);
        Assert.Equal(2, failures);
        Assert.True(File.Exists(fixture.PartPath(receipt)));
        Assert.Equal(receipt.GenerationId, Assert.Single((await receiver.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
        var result = await checkStore.ReadAsync(GogArchiveTarget.Capture(fixture.Settings), default);
        Assert.Empty(result.Shards);
        Assert.Null(result.Local);
    }

    [Fact]
    public async Task PrivateMount_ArchiveCheckUpdates_RestoresBothRefreshedAndUntouchedFoldersAfterRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true, recordChecks: true);
        var old = await fixture.Publish("11", "1", "previous");
        var unrelated = await fixture.Publish("22", "1", "unrelated");
        var full = fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true);
        fixture.Checks.RecordLocal(full);
        using (var before = new LinuxFileSystemHelper.DirectoryHandle(fixture.Archive,
            LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value))
        {
            fixture.Unmount(lazy: true);
            fixture.Remount();
            using var after = new LinuxFileSystemHelper.DirectoryHandle(fixture.Archive,
                LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value);
            // A normal mount ID can be reused after unmount. The pinned detached
            // mount and statx unique ID both give this test a definite boundary.
            if (before.ReadUniqueMountId() is { } id)
                Assert.NotEqual(id, after.ReadUniqueMountId());
            else
                Assert.NotEqual(before.Identity.MountId, after.Identity.MountId);
        }
        var replacement = await fixture.Publish("11", "2", "replacement", [old], installerFileName: "setup_2.exe");
        fixture.Unmount();
        fixture.Remount();

        var cache = new GogArchiveCheckStore(fixture.Root.RootPath);
        var store = new GogArchiveManifestStore(checks: cache);
        var state = await cache.ReadAsync(GogArchiveTarget.Capture(fixture.Settings), default);
        var overview = await store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var local = await store.ReadLocalCheckDisplayAsync(fixture.Settings, overview.Overview,
            overview.InstallerPresence, state.Local, default);
        Assert.NotNull(local);
        Assert.Equal(full.CheckedAt, state.Local!.CompletedAt);
        Assert.Equal(["11", "22"], local.Checked.Order());
        Assert.Empty(local.Stale);
        Assert.Empty(local.Findings);
        var present = state.Shards.SelectMany(shard => shard.Content).ToArray();
        foreach (var receipt in new[] { replacement, unrelated })
        {
            var observation = Assert.Single(present, row => row.Generation == receipt.GenerationId);
            Assert.NotNull(observation.SucceededAt);
            Assert.True(overview.Overview.CheckBinding!.Continues(observation.Binding ??
                state.Shards.Single(shard => shard.Content.Contains(observation)).ContentBinding));
        }
    }
}
