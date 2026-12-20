using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("two DLCs")]
    [InlineData("wrong variant")]
    [InlineData("ambiguous replacements")]
    [InlineData("revoked")]
    [InlineData("bad replacement digest")]
    [InlineData("interrupted")]
    public async Task RealRtcwDlcApprovalsAfterDownloadRequireExplicitRemoval(string scenario)
    {
        const string main = "1598952307";
        const string cursedSands = "1170735221";
        const string germanVoicePack = "1611847231";
        const string sands = "setup_realrtcw_-_cursed_sands_5.44c-1.5ee_(64bit)_(95148)";
        const string voice = "setup_realrtcw_-_german_voice_pack_5.44c-1.5ee_(64bit)_(95148)";
        using var f = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        const string folder = "Return to Castle Wolfenstein";
        var sandsExe = f.Root.CreateFile("Archive/" + folder + "/" + sands + ".exe", "sands executable");
        var sandsBin = f.Root.CreateFile("Archive/" + folder + "/" + sands + "-1.bin", "sands data");
        var voiceExe = f.Root.CreateFile("Archive/" + folder + "/" + voice + ".exe", "voice executable");
        var note = f.Root.CreateFile("Archive/" + folder + "/keep.txt", "notes");
        var products = new (string Id, string Title, string? Parent, string? Original)[]
        {
            (main, "RealRTCW", null, null),
            (cursedSands, "RealRTCW - Cursed Sands", main, Path.GetFileName(sandsExe)),
            (germanVoicePack, "RealRTCW - German Voice Pack", main, Path.GetFileName(voiceExe))
        };
        foreach (var (id, title, parent, original) in products)
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings,
                await f.Store.LoadAsync(f.Settings), new(id, title, folder, parent,
                    original == null ? default : [new(folder, original)]))).Status);

        await f.Publish(main, "5.44c+december_ee_updates", "new main");
        var sandReplacement = await f.Publish(cursedSands, "5.44c+december_ee_updates", "new sands",
            parent: main, language: scenario == "wrong variant" ? "de" : "en", group: "installer_windows_en",
            installerFileName: "setup_realrtcw_cursed_sands_5.44cplusdecember_ee_updates_(95898).exe");
        var voiceReplacement = await f.Publish(germanVoicePack, "5.44c+december_ee_updates", "new voice", parent: main,
            group: "installer_windows_en", installerFileName: "setup_realrtcw_german_voice_pack_5.44cplusdecember_ee_updates_(95898).exe");
        if (scenario == "ambiguous replacements")
            await f.Publish(cursedSands, "another", "different sands", parent: main, group: "installer_windows_en");
        var originals = await f.Store.ReadOriginalsAsync(f.Settings);
        Assert.Equal(2, originals.Count);
        Assert.All(originals, set => Assert.Null(set.ProvenVariant));
        var variant = new GogOriginalVariant(GogInstallPlatform.Windows, "en", "installer_windows_en");
        await f.Store.SeedHistoricalOriginalsAsync(f.Settings, originals.Select(set => new GogOriginalSelection(set,
            GogOriginalDecisionKind.Approved, variant)).ToArray());
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.True(File.Exists(sandsExe));
        Assert.True(File.Exists(voiceExe));

        if (scenario == "bad replacement digest")
        {
            var path = f.PartPath(sandReplacement);
            await File.WriteAllTextAsync(path, new string('x', "new sands".Length));
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(Path.GetDirectoryName(path)!,
                LinuxFileSystemHelper.ReadEntryIdentity(Path.GetDirectoryName(path)!)!.Value);
            var receipt = sandReplacement with { Files = sandReplacement.Files.SetItem(0, sandReplacement.Files[0] with
                { FileIdentity = dir.ObserveFile(Path.GetFileName(path))!.Value }) };
            await File.WriteAllTextAsync(Path.Combine(f.Archive, folder, sandReplacement.FileName),
                JsonSerializer.Serialize(receipt, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }

        var settings = f.Settings.ProtectExistingInstallers();
        var preview = await f.Store.PreviewReviewedCleanupAsync(settings, default);
        if (scenario is "wrong variant" or "ambiguous replacements")
        {
            Assert.DoesNotContain(preview.ManualRows, row => row.Assignment.ProductId == cursedSands);
            Assert.True(File.Exists(sandsBin));
            return;
        }

        var candidate = Assert.Single(preview.ManualRows, row => row.Assignment.ProductId == cursedSands);
        Assert.Equal(sandReplacement.GenerationId, candidate.Replacement.GenerationId);
        Assert.Equal(new[] { sands + "-1.bin", sands + ".exe" }, candidate.Files.Select(file => file.Name));
        Assert.NotNull(candidate.OriginalRevision);
        preview = await SeedHistoricalReviewAsync(f, settings, preview, candidate);
        candidate = Assert.Single(preview.ManualRows, row => row.Assignment.ProductId == cursedSands);
        if (scenario == "revoked")
        {
            var current = Assert.Single(await f.Store.ReadOriginalsAsync(settings), set => set.Key.ProductId == cursedSands);
            await f.Store.RevokeOriginalAsync(settings, current);
            var blocked = await f.Store.RemoveReviewedInstallerAsync(settings, preview, candidate, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.Protected, blocked.Status);
            Assert.True(File.Exists(sandsExe));
            Assert.True(File.Exists(sandsBin));
            return;
        }
        if (scenario == "bad replacement digest")
        {
            var blocked = await f.Store.RemoveReviewedInstallerAsync(settings, preview, candidate, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.Protected, blocked.Status);
            var failed = await f.Store.PreviewReviewedCleanupAsync(settings, default);
            Assert.Contains(failed.Originals, row => row.Key?.ProductId == cursedSands && row.Reason == "Cleanup.Block.Replacement");
            Assert.True(File.Exists(sandsExe));
            Assert.True(File.Exists(sandsBin));
            return;
        }
        if (scenario == "interrupted")
        {
            var originalBytes = File.ReadAllBytes(sandsExe);
            using var interrupted = new CancellationTokenSource();
            var store = new GogArchiveManifestStore((checkpoint, path) =>
            {
                if (checkpoint == GogArchiveManifestCheckpoint.CleanupResultSaved && path.EndsWith("-1.bin", StringComparison.Ordinal))
                    interrupted.Cancel();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RemoveReviewedInstallerAsync(
                settings, preview, candidate, () => true, interrupted.Token));
            Assert.False(File.Exists(sandsBin));
            await f.Store.RunCleanupAsync(f.Settings, [], () => true);
            Assert.False(File.Exists(sandsExe));
            var restarted = new GogArchiveManifestStore();
            preview = await restarted.PreviewReviewedCleanupAsync(settings, default);
            var workspace = Assert.Single(preview.Originals, row => row.Key?.ProductId == cursedSands).Progress!.Workspace!;
            Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(f.Archive, workspace.Progress.Folder, Path.GetFileName(sandsExe))));
            Assert.DoesNotContain(preview.RemovedOriginals, key => key.ProductId == cursedSands);
            var remaining = Assert.Single(preview.ManualRows, row => row.Assignment.ProductId == cursedSands);
            Assert.Equal(sands + ".exe", Assert.Single(remaining.Files).Name);
            var confirmations = 0;
            using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => throw new Exception(), restarted,
                confirmRemoval: (_, files) =>
                {
                    Assert.Contains(sands + ".exe", Assert.Single(files));
                    confirmations++;
                    return Task.FromResult(true);
                });
            await model.LoadAssignments.ExecuteAsync(null);
            model.ToggleDlcGroup.Execute(Assert.Single(model.ArchiveRows));
            model.SelectedArchiveRow = model.ArchiveRows.Single(row => row.Product.Id == cursedSands);
            model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == Path.GetFileName(sandsExe));
            Assert.True(model.ShowsInstallerRemoval);
            Assert.True(model.RetryCleanup.CanExecute(null));
            await model.RetryCleanup.ExecuteAsync(null);
            Assert.Equal(1, confirmations);
        }
        else
        {
            // The current manual action is visible without a receipt. This test
            // still verifies compatibility of the older original-approval service.
            using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => throw new Exception(), f.Store);
            await model.LoadAssignments.ExecuteAsync(null);
            model.ToggleDlcGroup.Execute(Assert.Single(model.ArchiveRows));
            model.SelectedArchiveRow = model.ArchiveRows.Single(row => row.Product.Id == cursedSands);
            model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == Path.GetFileName(sandsExe));
            Assert.True(model.ShowsInstallerRemoval);
            Assert.False(model.RemoveReviewedInstaller.CanExecute(null));
            Assert.True(File.Exists(sandsExe));
            Assert.Equal(GogArchiveCleanupRun.Finished, (await f.Store.RemoveReviewedInstallerAsync(
                settings, preview, candidate, () => true, default)).Status);
        }

        Assert.False(File.Exists(sandsExe));
        Assert.False(File.Exists(sandsBin));
        Assert.True(File.Exists(voiceExe));
        Assert.True(File.Exists(note));
        Assert.True(File.Exists(f.PartPath(sandReplacement)));
        Assert.True(File.Exists(f.PartPath(voiceReplacement)));
        var final = await f.Store.PreviewReviewedCleanupAsync(settings, default);
        var completed = Assert.Single(final.Originals, row => row.Key?.ProductId == cursedSands);
        Assert.Equal("Cleaned", completed.State);
        Assert.Contains(completed.Key!, final.RemovedOriginals);
        Assert.NotNull(Assert.Single(final.ManualRows, row => row.Assignment.ProductId == germanVoicePack).OriginalRevision);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task ExplicitRemovalOfAdoptedOriginalPreservesReceiptAndHidesItsGeneration()
    {
        using var f = new Fixture();
        var original = await f.AdoptInPlace();
        var replacement = await f.Publish("11", "2.0", "new installer", platform: GogInstallPlatform.Linux);
        var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        await f.Store.SeedHistoricalOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Approved, set.ProvenVariant)]);
        var preview = await f.Store.PreviewReviewedCleanupAsync(f.Settings, default);
        var candidate = Assert.Single(preview.ManualRows);
        Assert.Equal(original.GenerationId, candidate.Previous?.GenerationId);
        Assert.Equal(replacement.GenerationId, candidate.Replacement.GenerationId);
        preview = await SeedHistoricalReviewAsync(f, f.Settings, preview, candidate);
        candidate = Assert.Single(preview.ManualRows);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await f.Store.RemoveReviewedInstallerAsync(f.Settings, preview, candidate, () => true, default)).Status);
        Assert.False(File.Exists(f.PartPath(original)));
        Assert.True(File.Exists(f.PartPath(replacement)));
        var after = await f.Store.PreviewReviewedCleanupAsync(f.Settings, default);
        Assert.Contains(original.GenerationId, after.RemovedGenerations);
        var receipt = Assert.Single(after.Overview.Receipts, item => item.GenerationId == original.GenerationId);
        Assert.True(receipt.IsFullyRemoved);
        Assert.NotNull(receipt.Cleanup!.OriginalRevision);
        Assert.Empty(after.Overview.Issues);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), f.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(replacement.GenerationId, Assert.Single(model.SelectedInstallerSets).Receipt?.GenerationId);
        Assert.Null(model.SelectedOriginalApproval);
    }
}
