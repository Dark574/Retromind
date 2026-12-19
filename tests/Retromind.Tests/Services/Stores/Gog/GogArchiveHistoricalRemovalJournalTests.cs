using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(2, false, false, false)]
    [InlineData(3, true, false, false)]
    [InlineData(3, true, true, false)]
    [InlineData(3, true, true, true)]
    public async Task OddRealmHistoricalRemovalRechecksTheCompletedInstallationJournal(
        int schema, bool remounted, bool retry, bool damaged)
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (old, replacement) = await CompleteOddRealmReplacement(fixture, schema);
        var oldMount = old.SourceIdentity!.Value.MountId == 43 ? 44 : 43;
        var newMount = replacement.SourceIdentity!.Value.MountId == 42 ? 41 : 42;
        if (remounted)
        {
            // Preserve the real inode and device and model two earlier observations of the same ext4 archive.
            EditReceipt(fixture, old, json =>
            {
                json["sourceIdentity"]!["mountId"] = oldMount;
                json["files"]![0]!["fileIdentity"]!["identity"]!["mountId"] = oldMount;
            });
            EditReceipt(fixture, replacement, json =>
            {
                json["sourceIdentity"]!["mountId"] = newMount;
                json["files"]![0]!["fileIdentity"]!["identity"]!["mountId"] = newMount;
            });
        }
        var manual = fixture.Root.CreateFile("Archive/Odd Realm/manual.pdf", "user file");
        var mod = fixture.Root.CreateFile("Archive/Odd Realm/mod-installer.sh", "user installer");
        var before = Find(await fixture.Store.PreviewCleanupAsync(fixture.Settings), old).Previous;
        using (var source = new LinuxFileSystemHelper.DirectoryHandle(Path.GetDirectoryName(fixture.PartPath(old))!, old.SourceIdentity!.Value))
        {
            var observed = source.ObserveFile(old.Files[0].RelativePath)!.Value;
            var historical = before.Files[0].RecordedFileIdentity;
            Assert.False(GogArchiveManifestStore.SameCleanupStamp(historical.Stamp, observed, canRebind: true));
            Assert.Equal(!remounted, historical.MatchesArchiveObservation(observed, allowMountChange: false));
            Assert.True(historical.MatchesArchiveObservation(observed, allowMountChange: true));
        }
        if (retry)
        {
            RecordOldFailedApproval(fixture, before);
            var pending = await ReadRemovalOverview(fixture);
            Assert.Equal(ArchiveRemovalBlock.PendingRemoval, Plan(fixture, pending, old).Block);
            Assert.Equal(ArchiveRemovalBlock.PendingRemoval, Plan(fixture, pending, replacement).Block);
        }
        if (damaged)
        {
            var path = fixture.PartPath(old);
            File.WriteAllText(path, new string('x', (int)old.Files[0].Size));
            using var source = new LinuxFileSystemHelper.DirectoryHandle(Path.GetDirectoryName(path)!, old.SourceIdentity!.Value);
            EditReceipt(fixture, before, json =>
            {
                var stamp = JsonSerializer.SerializeToNode(source.ObserveFile(Path.GetFileName(path)),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
                stamp.Remove("mode");
                stamp["identity"]!["mountId"] = oldMount;
                json["files"]![0]!["fileIdentity"] = stamp;
            });
        }

        var fileChecks = new List<string>();
        var store = new GogArchiveManifestStore((checkpoint, path) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.CleanupFileChecked)
                fileChecks.Add(path);
        });
        await store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Empty(fileChecks);
        Assert.True(File.Exists(fixture.PartPath(old)));
        var replacementRecord = File.ReadAllBytes(ReceiptPath(fixture, replacement));
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var prompts = 0;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(false), store,
            (settings, generation, approvals, ct) => store.RunCleanupAsync(settings, [], () => true, generation, approvals, ct),
            removalQueue: queue.Manager, confirmDeletion: prompt =>
            {
                prompts++;
                Assert.Contains("Odd Realm", prompt.Message);
                Assert.Single(prompt.Files);
                return Task.FromResult(true);
            }, confirmRemoval: (message, paths) =>
            {
                prompts++;
                Assert.Contains("Odd Realm", message);
                Assert.Contains(paths, path => path.StartsWith(fixture.PartPath(old), StringComparison.Ordinal));
                return Task.FromResult(true);
            });
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Receipt?.GenerationId == old.GenerationId);
        Assert.Equal(retry, model.CanRetryCleanup);
        await model.RemovalReady;
        Assert.Equal(!retry, model.RemoveReviewedInstaller.CanExecute(null));
        if (retry)
        {
            Assert.Contains(GogArchiveStrings.Get("Cleanup.ManualApproval", "Manual removal was confirmed."), model.SelectedCleanupDetails);
            Assert.DoesNotContain(GogArchiveStrings.Get("Original.NoAuthority", "No deletion approval has been granted."), model.SelectedCleanupDetails);
            await model.RetryCleanup.ExecuteAsync(null);
        }
        else
            await model.RemoveReviewedInstaller.ExecuteAsync(null);

        Assert.Equal(1, prompts);
        Assert.Equal(damaged, File.Exists(fixture.PartPath(old)));
        Assert.Equal("replacement", File.ReadAllText(fixture.PartPath(replacement)));
        Assert.Equal("user file", File.ReadAllText(manual));
        Assert.Equal("user installer", File.ReadAllText(mod));
        if (retry) Assert.Equal(replacementRecord, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        if (!retry)
        {
            Assert.Empty(fileChecks);
            Assert.False(File.Exists(ReceiptPath(fixture, old)));
            Assert.Empty(Assert.Single((await ReadRemovalOverview(fixture)).Receipts).Replaces);
            return;
        }
        Assert.Single(fileChecks, path => path.EndsWith(replacement.Files[0].RelativePath, StringComparison.Ordinal));
        var after = Find(await new GogArchiveManifestStore().PreviewCleanupAsync(fixture.Settings), old).Previous;
        Assert.Equal(damaged ? GogArchiveCleanupStepState.Changed : GogArchiveCleanupStepState.Removed,
            Assert.Single(after.Cleanup!.Steps).State);
        Assert.False(after.Files[0].RecordedFileIdentity.HasMode);
        if (damaged)
        {
            Assert.True(after.Cleanup.OriginalApproved);
            Assert.Contains(GogArchiveStrings.Get("Cleanup.ManualSafetyCheckFailed",
                "Removal was stopped by a safety check."), model.CleanupNotice);
        }
        else
        {
            Assert.Single(fileChecks, path => path.EndsWith(old.Files[0].RelativePath, StringComparison.Ordinal));
            Assert.True(after.Cleanup.ReviewedOriginal);
            Assert.Equal(after.Cleanup.JobId, after.Cleanup.Consent);
            Assert.Contains(string.Format(GogArchiveStrings.Get("Cleanup.CheckedRemovalSingle",
                "1 file was removed from {0}. Replacement {1} was kept."), "1.2.1", "1.2.3"), model.CleanupNotice);
        }
    }

    [Fact]
    public async Task PrivateMount_OddRealmFailedJournalCanBeRetriedInANewProcess()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true);
        var (old, replacement) = await CompleteOddRealmReplacement(fixture, 3);
        RecordOldFailedApproval(fixture, old);
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        RemountWithSpare(fixture);

        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            fixture.Root.RootPath, "retry-historical-journal", "reviewed-pair" })
            info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        Assert.True(child.ExitCode == 0, (await stdout) + (await stderr));
        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        var after = Find(await fixture.Store.PreviewCleanupAsync(fixture.Settings), old).Previous;
        Assert.Equal(GogArchiveCleanupStepState.Removed, Assert.Single(after.Cleanup!.Steps).State);
        Assert.True(after.Cleanup.ReviewedOriginal);
        var completed = await ReadRemovalOverview(fixture);
        Assert.Equal(ArchiveRemovalBlock.AlreadyRemoved, Plan(fixture, completed, old).Block);
        Assert.Equal(ArchiveRemovalBlock.None, Plan(fixture, completed, replacement).Block);
        Assert.Equal(ArchiveRemovalBlock.None, await Delete(fixture, replacement));
        Assert.False(File.Exists(ReceiptPath(fixture, replacement)));
        Assert.False(File.Exists(ReceiptPath(fixture, old)));
        Assert.Empty((await ReadRemovalOverview(fixture)).Receipts);
    }

    private static async Task<(GogArchivePackageReceipt Old, GogArchivePackageReceipt Replacement)> CompleteOddRealmReplacement(
        Fixture fixture, int schema)
    {
        const string product = "1301888900";
        const string title = "Odd Realm";
        var old = await fixture.AdoptInPlace(version: "1.2.1", productId: product, title: title, folder: title,
            installer: "odd_realm_1_2_1_95302.sh", explicitBinding: true);
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = await fixture.Publish(product, "1.2.3", "replacement", platform: GogInstallPlatform.Linux,
            installedRevision: old.PackageRevision, installAuthorization: authorization, installerFileName: "odd_realm_1_2_3_96070.sh");
        Assert.Equal(GogArchivePackageReceipt.PublicationSchema, replacement.SchemaVersion);
        Assert.Equal(GogArchivePublicationLayout.Flat, replacement.Layout);
        Assert.True(await fixture.Store.CompleteInstallCleanupAsync(fixture.Settings, authorization, product, replacement.PackageRevision));
        WriteHistoricalFixture(fixture, old, schema);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        var before = Find(await fixture.Store.PreviewCleanupAsync(fixture.Settings), old).Previous;
        var recorded = Assert.IsType<GogArchiveCleanupProgress>(before.Cleanup);
        Assert.Equal(authorization.Operation, recorded.JobId);
        Assert.Empty(recorded.Steps);
        Assert.False(recorded.OriginalApproved);
        Assert.Null(before.ModeObservation);
        Assert.True(File.Exists(fixture.PartPath(old)));
        return (old, replacement);
    }

    private static void RecordOldFailedApproval(Fixture fixture, GogArchivePackageReceipt old) =>
        EditReceipt(fixture, old, json =>
        {
            // Reopen the exact form written by the old approval path on a failed stamp comparison.
            json["cleanup"]!["originalApproved"] = true;
            json["cleanup"]!["steps"] = JsonSerializer.SerializeToNode(new[]
            {
                new GogArchiveCleanupStep(0, GogArchiveCleanupStepState.Changed)
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });
}
