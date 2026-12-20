using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests(ITestOutputHelper output)
{
    private static GogOriginalScope? HistoricalScope(DownloadSettings settings, Guid operation, IReadOnlyCollection<string> products)
    {
        if (settings.ConfirmedGogCleanupConsent == null) return null;
        var sets = new GogArchiveManifestStore().ReadOriginalsAsync(settings).GetAwaiter().GetResult();
        var claims = sets.Where(set => (products.Contains(set.Key.ProductId) ||
                set.BaseProductId != null && products.Contains(set.BaseProductId)) &&
                set.Decision is { CanAuthorize: true, Variant: not null } &&
                (set.Generation == null || set.Approved))
            .Select(set => new GogOriginalClaim(set.Decision!.Revision, set.Key.ProductId, set.Decision.Variant!)).ToArray();
        return claims.Length == 0 ? null : new(operation, [.. claims]);
    }

    private static (GogPreparedOriginalInstall? Base, GogPreparedDlcApprovals? Dlcs) HistoricalPrepared(
        DownloadSettings settings, Retromind.Services.Downloads.DownloadJob job, IReadOnlyCollection<string> products)
    {
        if (job.ArchiveInstallConsent is not { } consent || consent != settings.ConfirmedGogCleanupConsent ||
            job.StoreGameId == null || HistoricalScope(settings, Guid.NewGuid(), [job.StoreGameId]) is not { } scope)
            return default;
        var receipt = new GogArchiveManifestStore().LoadOverviewAsync(settings).GetAwaiter().GetResult().Receipts
            .SingleOrDefault(r => r.Assignment.ProductId == job.StoreGameId && r.PackageRevision == job.Revision);
        return (new(consent, receipt?.GenerationId, receipt?.VerifiedUtc,
            scope with { Claims = [.. scope.Claims.Where(c => c.ProductId == job.StoreGameId)] }), null);
    }

    [Fact]
    public async Task CurrentManagedSetHasNoCleanupWarningWhenItHasNoReplacement()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture(["11"], ["11"]);
        await fixture.Publish("11", "1.2", "current bytes");
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), fixture.Store);
        await model.LoadAssignments.ExecuteAsync(null);

        var current = Assert.Single(model.SelectedInstallerSets);
        Assert.Equal(GogArchiveStrings.Get("InstallerSet.Complete", "Complete"), current.InstallerStatus);
        Assert.Equal(GogArchiveStrings.Get("Cleanup.Reason.NoReplacement", "No documented replacement"), current.CleanupDetails);
        Assert.False(current.CleanupNeedsAttention);
        Assert.False(model.RemoveReviewedInstaller.CanExecute(null));
    }

    [Theory]
    [InlineData("alpha_1.12.0.18", true)]
    [InlineData("alpha_mod_1.12.0.18", false)]
    public async Task ManualCleanupUsesTheExplicitBindingAndRefreshesTheArchiveOverview(
        string oldLabel, bool candidateExpected)
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        const string product = "1446930743";
        const string folder = "Foundation";
        var oldStem = $"setup_foundation_{oldLabel}_(64bit)_(95105)";
        var old = fixture.Root.CreateFile($"Archive/{folder}/{oldStem}.exe", "original installer");
        var part = fixture.Root.CreateFile($"Archive/{folder}/{oldStem}-1.bin", "original installer data");
        var reference = new GogArchiveInstallerReference(folder, oldStem + ".exe");
        var assignment = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings),
            new(product, folder, folder, InstallerSets: [reference]));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, assignment.Status);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Null(Assert.Single(vm.SelectedInstallerSets).Receipt);
        Assert.False(vm.CheckInstallerIntegrity.CanExecute(null));

        var replacement = await fixture.Publish(product, "alpha 1.12.0.19", "provider payload",
            installerFileName: "setup_foundation_alpha_1.12.0.19_(64bit)_(95897).exe");
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([old, part, fixture.PartPath(replacement)]))
        {
            await NotifyArchiveAndWait(vm);
            vm.TitleSearch = "Found";
            vm.CleanupFilter = vm.OverviewCleanupOptions[1];
            Assert.False(monitor.HasActivity());
        }

        Assert.Empty(api.RequestPaths);
        Assert.Contains(reference, Assert.Single((await fixture.Store.LoadAsync(fixture.Settings)).Assignments).BoundInstallers);
        // The automatic diagnostic filter is independent of manual deletion.
        Assert.Empty(vm.SelectedInstallerSets);
        Assert.False(vm.ShowsInstallerRemoval);
        vm.CleanupFilter = vm.OverviewCleanupOptions[0];
        vm.SelectedOverviewGeneration = Assert.Single(vm.SelectedInstallerSets, row => row.Reference == reference);
        Assert.True(vm.ShowsInstallerRemoval);
        var diagnostic = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Equal(candidateExpected, diagnostic.ManualRows.Any(row => row.Installer == reference));
        Assert.True(File.Exists(old));
        Assert.True(File.Exists(part));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task CleanupFilterShowsReviewableSetsAndRemovalRequiresExplicitConfirmation()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var old = await fixture.Publish("11", "1.3.1.0", "older");
        var current = await fixture.Publish("11", "1.3.1.2", "current", installedRevision: old.PackageRevision);
        await fixture.Publish("11", "1.3.1.2", "other language", language: "de");
        var settings = fixture.Settings.ProtectExistingInstallers();
        string? confirmation = null;
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), message =>
            {
                confirmation = message;
                return Task.FromResult(false);
            }, fixture.Store, removalQueue: queue.Manager);
        await model.LoadAssignments.ExecuteAsync(null);

        Assert.Equal(3, model.SelectedInstallerSets.Count);
        model.CleanupFilter = model.OverviewCleanupOptions[1];
        var selected = Assert.Single(model.SelectedInstallerSets);
        Assert.Same(selected, model.SelectedOverviewGeneration);
        await model.RemovalReady;
        Assert.True(model.RemoveReviewedInstaller.CanExecute(null));
        var candidate = Assert.IsType<GogArchiveCleanupRow>(selected.Cleanup);
        Assert.Equal("1.3.1.0", selected.Version);
        Assert.Equal("1.3.1.2", candidate.Replacement!.VersionLabel);
        Assert.Equal(current.GenerationId, candidate.Replacement.GenerationId);
        model.CleanupFilter = model.OverviewCleanupOptions[0];
        Assert.Equal(3, model.SelectedInstallerSets.Count);
        Assert.Same(selected, model.SelectedOverviewGeneration);
        await model.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.Contains("setup-1.bin", confirmation);
        Assert.DoesNotContain("1.3.1.2", confirmation);
        Assert.DoesNotContain("other language", confirmation);
        Assert.All(fixture.PayloadPaths(), path => Assert.True(File.Exists(path)));
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(current)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameAndDlcUpdatesLinkOnlyTheInstalledProviderRevisionAndRequireManualRelease(bool dlc)
    {
        using var fixture = new Fixture();
        if (dlc)
            await fixture.Publish("11", "1", "base");
        var product = dlc ? "22" : "11";
        var parent = dlc ? "11" : null;
        var german = await fixture.Publish(product, "9", "other language", language: "de", parent: parent);
        var old = await fixture.Publish(product, "1", "old", parent: parent);
        var unrelated = await fixture.Publish(product, "2", "another installed build", parent: parent, historicalReceipt: true);
        var replacement = await fixture.Publish(product, "1.1", "new checksums", parent: parent, installedRevision: old.PackageRevision);
        Assert.Equal(GogArchivePredecessor.From(old), Assert.Single(replacement.Replaces));
        Assert.Null(replacement.CleanupConsent);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(preview, old).Reason);
        Assert.Equal(GogArchiveCleanupReason.NoReplacement, Find(preview, unrelated).Reason);
        Assert.Equal(GogArchiveCleanupReason.NoReplacement, Find(preview, german).Reason);
        var reviewed = Assert.Single(preview.ManualRows);
        Assert.Equal(old.GenerationId, reviewed.Previous?.GenerationId);
        Assert.Equal(replacement.GenerationId, reviewed.Replacement.GenerationId);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));

        var result = await fixture.Store.RemoveReviewedInstallerAsync(fixture.Settings, preview, reviewed, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(old.Files.Length, result.Removed.Count);
        Assert.False(File.Exists(fixture.PartPath(old)));
        var after = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.All(Assert.Single(after.Receipts, item => item.GenerationId == old.GenerationId).Cleanup!.Steps,
            step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
        Assert.Equal("new checksums", File.ReadAllText(fixture.PartPath(replacement)));
        Assert.Equal("other language", File.ReadAllText(fixture.PartPath(german)));
        Assert.Equal("another installed build", File.ReadAllText(fixture.PartPath(unrelated)));

        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), fixture.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        if (dlc)
        {
            model.ToggleDlcGroup.Execute(Assert.Single(model.ArchiveRows));
            model.SelectedArchiveRow = model.ArchiveRows.Single(row => row.Product.Id == product);
        }
        Assert.DoesNotContain(model.SelectedInstallerSets, generation => generation.Receipt?.GenerationId == old.GenerationId);
        model.SelectedOverviewVariant = model.SelectedOverviewProduct!.Variants.Single(variant => variant.Language == old.Language);
        Assert.Equal(replacement.GenerationId, model.SelectedOverviewGeneration?.Receipt?.GenerationId);
        Assert.DoesNotContain(fixture.Store.CheckLocalInventory(fixture.Settings, default).Findings, finding =>
            finding.Kind == GogArchiveLocalFindingKind.MissingInstaller &&
            finding.Path.StartsWith(old.SourceDirectory + "/", StringComparison.Ordinal));

        Directory.CreateDirectory(Path.GetDirectoryName(fixture.PartPath(old))!);
        File.WriteAllText(fixture.PartPath(old), "a new file in the former generation directory");
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Receipt?.GenerationId == old.GenerationId);
        Assert.False(model.CheckInstallerIntegrity.CanExecute(null));
        Assert.False(model.RemoveReviewedInstaller.CanExecute(null));
        Assert.False(model.CanRetryCleanup);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Equal("a new file in the former generation directory", File.ReadAllText(fixture.PartPath(old)));
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("changed replacement")]
    [InlineData("bad replacement digest")]
    [InlineData("changed source")]
    [InlineData("shared part")]
    [InlineData("ignored")]
    public async Task ExplicitUnverifiedImportCanOnlyRemoveItsOwnSetAfterReplacementVerification(string scenario)
    {
        using var fixture = new Fixture();
        const string folder = "Core Keeper";
        const string oldName = "setup_core_keeper_1.3.1.0-e883_(64bit)_(95342).exe";
        const string oldPart = "setup_core_keeper_1.3.1.0-e883_(64bit)_(95342)-1.bin";
        const string newName = "setup_core_keeper_1.3.1.2-9977_(64bit)_(95768).exe";
        const string modName = "setup_core_keeper_mod_1.0_(12345).exe";
        var original = fixture.Root.CreateFile("Archive/" + folder + "/" + oldName, "old unverified");
        var part = fixture.Root.CreateFile("Archive/" + folder + "/" + oldPart, "old part");
        var mod = fixture.Root.CreateFile("Archive/" + folder + "/" + modName, "keep MOD");
        var other = fixture.Root.CreateFile("Archive/" + folder + "/setup_core_keeper_1.2.0_(81234).exe", "unassigned");
        var note = fixture.Root.CreateFile("Archive/" + folder + "/notes.txt", "keep notes");
        var reference = new GogArchiveInstallerReference(folder, oldName);
        var assigned = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings),
            new("11", "Core Keeper", folder, InstallerSets: [reference, new(folder, modName)]));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, assigned.Status);
        var keep = fixture.Settings.ProtectExistingInstallers();
        var replacement = await fixture.Publish("11", "1.3.1.2-9977", "new provider payload", installerFileName: newName);
        Assert.Empty(replacement.Replaces);
        if (scenario == "shared part")
            GogArchiveManifestTests.MountCommand("ln", part, fixture.Root.GetPath("shared.bin"));
        if (scenario == "bad replacement digest")
        {
            var path = fixture.PartPath(replacement);
            await File.WriteAllTextAsync(path, new string('x', "new provider payload".Length));
            var source = Path.GetDirectoryName(path)!;
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(source, LinuxFileSystemHelper.ReadEntryIdentity(source)!.Value);
            var fake = replacement with { Files = replacement.Files.SetItem(0,
                replacement.Files[0] with { FileIdentity = directory.ObserveFile(Path.GetFileName(path))!.Value }) };
            await File.WriteAllTextAsync(Path.Combine(fixture.Archive, folder, replacement.FileName),
                JsonSerializer.Serialize(fake, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }
        if (scenario == "ignored")
        {
            var manifest = Path.Combine(fixture.Archive, GogArchiveManifest.FileName);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!;
            json["ignoredImports"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { new { directory = folder, files = new[] { oldPart } } });
            await File.WriteAllTextAsync(manifest, json.ToJsonString());
            Assert.Equal(GogArchiveManifestStatus.Ready, (await fixture.Store.LoadAsync(keep)).Status);
        }

        GogArchiveCleanupPreview preview;
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([original, part, fixture.PartPath(replacement)]))
        {
            preview = await fixture.Store.PreviewReviewedCleanupAsync(keep, default);
            Assert.False(monitor.HasActivity());
        }
        Assert.DoesNotContain(preview.Rows, row => row.IsCandidate);
        if (scenario is "shared part" or "ignored")
            Assert.Empty(preview.ManualRows);
        else
        {
            var candidate = Assert.Single(preview.ManualRows);
            Assert.Equal(reference, candidate.Installer);
            Assert.Equal("1.3.1.0-e883", candidate.Version);
            Assert.Null(candidate.Previous);
            Assert.Equal([oldPart, oldName], candidate.Files.Select(file => file.Name));
            Assert.Equal(new FileInfo(original).Length + new FileInfo(part).Length, candidate.Bytes);
            preview = await SeedHistoricalReviewAsync(fixture, keep, preview, candidate);
            candidate = Assert.Single(preview.ManualRows);
            await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
            Assert.True(File.Exists(original));
            if (scenario == "changed replacement")
                await File.WriteAllTextAsync(fixture.PartPath(replacement), "changed provider payload");
            else if (scenario == "changed source")
                await File.WriteAllTextAsync(part, "changed source");
            var result = await fixture.Store.RemoveReviewedInstallerAsync(keep, preview, candidate, () => true, default);
            if (scenario == "approved")
            {
                Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
                Assert.Equal([folder + "/" + oldPart, folder + "/" + oldName], result.Removed);
                Assert.False(File.Exists(original));
                Assert.False(File.Exists(part));
                var registered = Assert.Single((await fixture.Store.LoadAsync(keep)).Assignments);
                Assert.DoesNotContain(reference, registered.BoundInstallers);
                Assert.Contains(new GogArchiveInstallerReference(folder, modName), registered.BoundInstallers);
                Assert.Single((await fixture.Store.LoadOverviewAsync(keep)).Receipts);
            }
            else
            {
                Assert.Equal(GogArchiveCleanupRun.Protected, result.Status);
                Assert.Empty(result.Removed);
                Assert.True(File.Exists(original));
                Assert.True(File.Exists(part));
            }
        }
        Assert.Equal("keep MOD", File.ReadAllText(mod));
        Assert.Equal("unassigned", File.ReadAllText(other));
        Assert.Equal("keep notes", File.ReadAllText(note));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.Equal(scenario switch
        {
            "changed replacement" => "changed provider payload",
            "bad replacement digest" => new string('x', "new provider payload".Length),
            _ => "new provider payload"
        }, File.ReadAllText(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task PublishedEdgesResolveToTheLatestCompleteSetWithoutAnyPreviewPayloadReads()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "OLD");
        var second = await fixture.Publish("11", "2", "MID", [old], historicalReceipt: true);
        var newest = await fixture.Publish("11", "3", "NEW", [second], historicalReceipt: true);
        var native = await fixture.Publish("11", "20", "Linux", platform: GogInstallPlatform.Linux);
        var german = await fixture.Publish("11", "21", "Deutsch", language: "de");
        var dlc = await fixture.Publish("22", "1", "DLC", parent: "11");
        var dlcCurrent = await fixture.Publish("22", "2", "DLC update", [dlc], parent: "11");
        var mod = fixture.Root.CreateFile("Archive/Game_11/mod.exe", "mod");
        var bin = fixture.Root.CreateFile("Archive/Game_11/mod.bin", "mod part");
        var notes = fixture.Root.CreateFile("Archive/Game_11/readme.txt", "notes");
        var bundle = fixture.Root.CreateFile("Archive/Game_11/archive.zip", "personal archive");
        var before = fixture.PayloadSnapshot();
        var known = new[] { old, newest }.SelectMany(receipt => receipt.Files.Select(part =>
            Path.Combine(fixture.Archive, receipt.SourceDirectory, part.RelativePath))).ToHashSet(StringComparer.Ordinal);
        var untouched = fixture.PayloadPaths().Where(path => !known.Contains(path)).ToArray();
        using var monitored = new GogArchiveManifestTests.OpenMonitor(known);
        using var unrelated = new GogArchiveManifestTests.OpenMonitor(untouched);
        var reads = new List<string>();
        var store = new GogArchiveManifestStore((step, path) =>
        {
            if (step == GogArchiveManifestCheckpoint.CleanupFileChecked)
                reads.Add(path);
        });

        var preview = await store.PreviewCleanupAsync(fixture.Settings);
        Assert.False(monitored.HasActivity());
        Assert.False(unrelated.HasActivity());
        Assert.Empty(reads);
        Assert.Equal(1, preview.Rows.Count(row => row.IsCandidate));
        Assert.Equal(GogArchivePredecessor.From(second), Assert.Single(newest.Replaces));
        Assert.Equal(newest.GenerationId, Find(preview, old).Replacement?.GenerationId);
        Assert.Equal(dlcCurrent.GenerationId, Find(preview, dlc).Replacement?.GenerationId);
        Assert.Equal(GogArchiveCleanupReason.NoReplacement, Find(preview, german).Reason);
        Assert.Equal(GogArchiveCleanupReason.NoReplacement, Find(preview, native).Reason);
        var row = Find(preview, old);
        var checkedRow = await store.CheckCleanupAsync(fixture.Settings, preview, row);
        Assert.Equal(GogArchiveCleanupStatus.Passed, checkedRow.Status);
        Assert.Equal(old.Files.Sum(file => file.Size) + newest.Files.Sum(file => file.Size), checkedRow.CheckedBytes);
        Assert.Equal(4, reads.Count);
        Assert.True(monitored.HasActivity());
        Assert.False(unrelated.HasActivity());
        Assert.All(reads, file => Assert.True(file.StartsWith(old.SourceDirectory + "/", StringComparison.Ordinal) ||
            file.StartsWith(newest.SourceDirectory + "/", StringComparison.Ordinal)));
        Assert.All(new[] { mod, bin, notes, bundle }, path => Assert.True(File.Exists(path)));
        Assert.Equal(before, fixture.PayloadSnapshot());
        output.WriteLine($"Cleanup preview over {preview.Rows.Count} receipts took {preview.Elapsed.TotalMilliseconds:F2} ms.");
        output.WriteLine($"No inotify opens on {known.Count + untouched.Length} payload files during preview. Safety check opened only the selected sets and read {checkedRow.CheckedBytes} bytes.");
    }

    [Theory]
    [InlineData("content", nameof(GogArchiveCleanupStatus.FileChanged))]
    [InlineData("same bytes", nameof(GogArchiveCleanupStatus.FileChanged))]
    [InlineData("symlink", nameof(GogArchiveCleanupStatus.FileChanged))]
    [InlineData("hardlink", nameof(GogArchiveCleanupStatus.FileChanged))]
    [InlineData("parent", nameof(GogArchiveCleanupStatus.FileChanged))]
    [InlineData("replacement", nameof(GogArchiveCleanupStatus.MissingReplacement))]
    [InlineData("corrupt replacement", nameof(GogArchiveCleanupStatus.MissingReplacement))]
    public async Task ChangedOrLinkedEntriesNeverPassTheSafetyCheck(string change, string expected)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "v1", "old", platform: GogInstallPlatform.Linux, legacyLayout: change == "parent");
        var replacement = await fixture.Publish("11", "v2", "new", [old], platform: GogInstallPlatform.Linux);
        var oldFile = fixture.PartPath(old);
        var rescue = fixture.Root.GetPath("extra-copy.sh");
        switch (change)
        {
            case "content": File.WriteAllText(oldFile, "modified"); break;
            case "same bytes": File.Move(oldFile, rescue); File.Copy(rescue, oldFile); break;
            case "symlink": File.Move(oldFile, rescue); File.CreateSymbolicLink(oldFile, rescue); break;
            case "hardlink": GogArchiveManifestTests.MountCommand("ln", oldFile, rescue); break;
            case "parent":
                var parent = Path.GetDirectoryName(oldFile)!;
                Directory.Move(parent, parent + ".saved");
                Directory.CreateDirectory(parent);
                File.Move(Path.Combine(parent + ".saved", Path.GetFileName(oldFile)), oldFile);
                break;
            case "replacement": File.Delete(fixture.PartPath(replacement)); break;
            case "corrupt replacement": File.WriteAllText(fixture.PartPath(replacement), "bad"); break;
        }
        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        var result = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old));
        Assert.Equal(expected, result.Status.ToString());
        Assert.Equal(0, result.CheckedBytes);
    }

    [Fact]
    public async Task AdoptionAndRenewedConsentDoNotGrantRetrospectivePermission()
    {
        using var fixture = new Fixture();
        var adopted = await fixture.AdoptInPlace(version: "0.9");
        var current = await fixture.Publish("11", "1", "new", [adopted], platform: GogInstallPlatform.Linux);
        Assert.Equal(GogArchiveReceiptOrigin.Adopted, adopted.Origin);
        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        var row = Find(preview, adopted);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, row.Reason);
        Assert.True(row.CanCheck);
        var checkedRow = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, row);
        Assert.Equal(GogArchiveCleanupStatus.Passed, checkedRow.Status);
        Assert.False(checkedRow.IsCandidate);

        var next = await fixture.Publish("11", "2", "newest", [current], platform: GogInstallPlatform.Linux);
        var keep = fixture.Settings.ProtectExistingInstallers();
        var keeping = await fixture.Store.PreviewCleanupAsync(keep);
        Assert.Equal(GogArchiveCleanupReason.RetentionDisabled, Find(keeping, current).Reason);
        var renewed = GogArchiveVolume.Validate(keep).AllowFutureCleanup(keep);
        var protectedAgain = await fixture.Store.PreviewCleanupAsync(renewed);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(protectedAgain, current).Reason);
        Assert.DoesNotContain(protectedAgain.Rows, row => row.IsCandidate);
        Assert.Equal("original", File.ReadAllText(fixture.PartPath(adopted)));
    }

    [Fact]
    public async Task CurrentOfferHistoricalOrDifferentGroupCannotEstablishAnEdge()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old", platform: GogInstallPlatform.Linux);
        var other = await fixture.Publish("11", "2", "second", [old], platform: GogInstallPlatform.Linux, group: "other");
        var independent = await fixture.Publish("11", "3", "third", platform: GogInstallPlatform.Linux);
        var local = await fixture.Publish("11", "4", "local", platform: GogInstallPlatform.Linux, withChecksum: false);
        Assert.Empty(other.Replaces);
        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(preview, old).Reason);
        Assert.Equal(GogArchiveCleanupReason.NoReplacement, Find(preview, independent).Reason);
        Assert.Equal(GogArchiveCleanupReason.InsufficientEvidence, Find(preview, local).Reason);
        Assert.Equal(0, preview.PotentialBytes);
    }

    [Fact]
    public async Task AReplacementReceiptMustBeDurableBeforeItsPredecessorIsEligible()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old");
        var receiptWrites = 0;
        var interrupted = new GogArchiveManifestStore((step, name) =>
        {
            if (step == GogArchiveManifestCheckpoint.BeforeRename &&
                name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) && ++receiptWrites == 2)
                throw new IOException("Synthetic interruption before the replacement relationship is written.");
        });
        await Assert.ThrowsAsync<IOException>(() => fixture.Publish("11", "2", "new", [old], publisher: interrupted));
        var initial = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.False(Find(initial, old).IsCandidate);

        var retry = await fixture.Publish("11", "2", "new", [old], withCleanupConsent: false);
        Assert.Equal(fixture.Settings.GogCleanupConsent, retry.CleanupConsent);
        var renewed = GogArchiveVolume.Validate(fixture.Settings.ProtectExistingInstallers()).AllowFutureCleanup(fixture.Settings.ProtectExistingInstallers());
        var after = await fixture.Store.PreviewCleanupAsync(renewed);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(after, old).Reason);
        Assert.Equal(0, after.PotentialBytes);
    }

    [Fact]
    public async Task ArchiveLeaseAndChangesDuringChecksKeepTheFilesProtected()
    {
        using var fixture = new Fixture();
        var previous = await fixture.Publish("11", "v1", "one");
        await fixture.Publish("11", "v2", "two", [previous]);
        var ready = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        using (GogArchiveManifestStore.HoldArchiveInstallerUse((await fixture.Destination("11")).Volume))
        {
            var busy = await fixture.Store.CheckCleanupAsync(fixture.Settings, ready, Find(ready, previous));
            Assert.Equal(GogArchiveCleanupStatus.InUse, busy.Status);
            Assert.Equal(0, busy.CheckedBytes);
        }

        var modified = false;
        var store = new GogArchiveManifestStore((step, _) =>
        {
            if (step == GogArchiveManifestCheckpoint.CleanupFileChecked && !modified)
            {
                modified = true;
                File.WriteAllText(fixture.PartPath(previous), "changed by another process");
            }
        });
        var result = await store.CheckCleanupAsync(fixture.Settings, ready, Find(ready, previous));
        Assert.Equal(GogArchiveCleanupStatus.FileChanged, result.Status);
        Assert.True(result.CheckedBytes > 0);
    }

    [Fact]
    public async Task ACorruptReceiptAndSharedReferencesAreExcludedFromTheEstimate()
    {
        using var fixture = new Fixture();
        var previous = await fixture.Publish("11", "v1", "one");
        await fixture.Publish("11", "v2", "two", [previous]);
        var secondBinding = await fixture.AddSharedReceipt(previous);
        var shared = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Equal(GogArchiveCleanupReason.SharedFiles, Find(shared, previous).Reason);
        Assert.Equal(0, shared.PotentialBytes);
        File.WriteAllText(secondBinding, "{");
        var corrupt = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.NotEmpty(corrupt.Overview.Issues);
        Assert.Equal(GogArchiveCleanupStatus.MetadataProblem, Find(corrupt, previous).Status);
        Assert.Equal(0, corrupt.PotentialBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupRestorePreservesTheBytesOfInstallersButCannotRestoreAnEdgeOrConsent(bool gameInstallation)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "v1", "one");
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var replacement = gameInstallation
            ? await fixture.Publish("11", "v2", "two", installedRevision: old.PackageRevision, installAuthorization: authorization)
            : await fixture.Publish("11", "v2", "two", [old]);
        if (gameInstallation)
            Assert.True(await fixture.Store.CompleteInstallCleanupAsync(fixture.Settings, authorization, "11", replacement.PackageRevision));
        var before = fixture.PayloadSnapshot();
        var capture = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, capture.Status);
        var receiptPath = fixture.Root.GetPath("Archive", replacement.Assignment.RelativePath, replacement.FileName);
        File.Delete(receiptPath); // Metadata fixture only.
        var proposal = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, capture.Data!, default);
        var key = Assert.Single(proposal.Entries, entry => entry.CanSelect).Key;
        var result = await fixture.Store.RestoreBackupAsync(fixture.Settings, proposal, [key], default);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(result.Entries).Outcome);
        var after = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        var restored = Find(after, replacement).Previous;
        Assert.Equal(GogArchiveReceiptOrigin.Restored, restored.Origin);
        Assert.Empty(restored.Replaces);
        Assert.Null(restored.CleanupConsent);
        Assert.Null(restored.InstallCleanup);
        Assert.Equal(0, after.PotentialBytes);
        Assert.Equal(before, fixture.PayloadSnapshot());
        var reviewAgain = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, capture.Data!, default);
        Assert.All(reviewAgain.Entries, entry => Assert.Equal(GogArchiveRestoreState.Identical, entry.State));
    }

    [Fact]
    public async Task NewAndExistingArchivesKeepAllUntilAnExplicitConfirmationAndRestoresStripIt()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var service = new SettingsService();
        var fresh = await service.LoadAsync();
        Assert.False(fresh.Downloads.GogCleanupNewProfileDefault);
        Assert.Equal(GogInstallerRetention.KeepAll, fresh.Downloads.GogRetention);
        var existing = root.CreateFile("Existing/notes.txt", "existing archive");
        var confirmExisting = GogArchiveVolume.ConfirmWithRetention(fresh.Downloads with { GogArchiveDirectory = "Existing" });
        Assert.Equal(GogInstallerRetention.KeepAll, confirmExisting.GogRetention);
        Assert.Null(confirmExisting.GogCleanupConsent);
        Assert.Equal("existing archive", File.ReadAllText(existing));
        var confirmedNew = GogArchiveVolume.ConfirmWithRetention(fresh.Downloads with { GogArchiveDirectory = "New" });
        Assert.Equal(GogInstallerRetention.KeepAll, confirmedNew.GogRetention);
        Assert.Null(confirmedNew.GogCleanupConsent);
        fresh.Downloads = confirmedNew;
        await service.SaveAsync(fresh);
        Assert.Equal(confirmedNew, (await new SettingsService().LoadAsync()).Downloads);
        var consented = GogArchiveVolume.Validate(confirmedNew).AllowFutureCleanup(confirmedNew);
        Assert.NotNull(consented.ConfirmedGogCleanupConsent);
        Assert.Equal(consented, GogArchiveVolume.ConfirmWithRetention(consented));

        fresh.Downloads = consented;
        await service.RestoreJsonAsync(JsonSerializer.Serialize(fresh));
        Assert.Equal(confirmedNew, (await new SettingsService().LoadAsync()).Downloads);
        await service.SaveAsync(fresh);
        var restarted = (await new SettingsService().LoadAsync()).Downloads;
        Assert.Equal(consented, restarted);
        Assert.True(GogArchiveVolume.Validate(restarted).HasCleanupConsent(restarted));
        await service.SaveAsync(fresh); // The application fallback now contains consent.
        File.WriteAllText(root.GetPath(SettingsService.FileName), "{");
        var recovered = await new SettingsService().LoadAsync();
        Assert.Equal(confirmedNew, recovered.Downloads);
        Assert.Equal(confirmedNew, (await new SettingsService().LoadAsync()).Downloads);
    }

    [Theory]
    [InlineData("legacy default")]
    [InlineData("no explicit confirmation")]
    [InlineData("no consent")]
    [InlineData("empty consent")]
    [InlineData("different consent")]
    [InlineData("unknown retention")]
    [InlineData("different path")]
    [InlineData("different marker")]
    [InlineData("different filesystem")]
    [InlineData("missing medium")]
    public async Task MissingLegacyAndInvalidSettingsAreNormalizedWithoutLosingTheArchiveTarget(string condition)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var confirmed = GogArchiveVolume.ConfirmWithRetention(new DownloadSettings { GogArchiveDirectory = "Archive", KeepGogInstallers = true });
        var explicitlyAllowed = GogArchiveVolume.Validate(confirmed).AllowFutureCleanup(confirmed);
        var invalid = condition switch
        {
            "legacy default" => explicitlyAllowed with { GogCleanupNewProfileDefault = true },
            "no explicit confirmation" => explicitlyAllowed with { GogCleanupExplicitConfirmation = null },
            "no consent" => explicitlyAllowed with { GogCleanupConsent = null },
            "empty consent" => explicitlyAllowed with { GogCleanupConsent = Guid.Empty },
            "different consent" => explicitlyAllowed with { GogCleanupConsent = Guid.NewGuid() },
            "unknown retention" => explicitlyAllowed with { GogRetention = (GogInstallerRetention)99 },
            "different path" => explicitlyAllowed with { GogArchiveDirectory = "Another" },
            "different marker" => explicitlyAllowed with { GogArchiveIdentity = $"v1:{Guid.NewGuid():N}:-1" },
            "different filesystem" => explicitlyAllowed with { GogCleanupFileSystem = "another" },
            _ => explicitlyAllowed with { GogCleanupExplicitConfirmation = explicitlyAllowed.GogCleanupExplicitConfirmation! with { Medium = "" } }
        };
        var settings = new AppSettings { Downloads = invalid };
        var service = new SettingsService();
        await service.SaveAsync(settings);

        var diskSettings = File.ReadAllText(root.GetPath(SettingsService.FileName));
        Assert.Equal(invalid.ProtectExistingInstallers(), (await new SettingsService().LoadAsync()).Downloads);
        Assert.Equal(diskSettings, File.ReadAllText(root.GetPath(SettingsService.FileName)));
    }

    [Fact]
    public async Task PrivateMount_CleanupRejectsAnUnmountAndReplacementDuringTheSafetyCheck()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true);
        var previous = await fixture.Publish("11", "v1", "one");
        await fixture.Publish("11", "v2", "two", [previous]);
        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        var empty = fixture.Root.CreateDirectory("DifferentDisk");
        fixture.Root.CreateFile("DifferentDisk/note.txt", "keep replacement");
        var swapped = false;
        try
        {
            var store = new GogArchiveManifestStore((step, _) =>
            {
                if (step != GogArchiveManifestCheckpoint.CleanupFileChecked || swapped)
                    return;
                fixture.Unmount(lazy: true);
                GogArchiveManifestTests.MountCommand("mount", "--bind", empty, fixture.Archive);
                swapped = true;
            });
            var result = await store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, previous));
            Assert.Equal(GogArchiveCleanupStatus.VolumeUnavailable, result.Status);
            Assert.Equal("keep replacement", File.ReadAllText(Path.Combine(empty, "note.txt")));
            Assert.Single(Directory.EnumerateFileSystemEntries(empty));
            Assert.True(swapped);
        }
        finally
        {
            if (swapped)
                GogArchiveManifestTests.MountCommand("umount", fixture.Archive);
        }
        var missing = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing, missing.Overview.Manifest.Status);
        Assert.Equal(0, missing.PotentialBytes);
    }

    private static GogArchiveCleanupRow Find(GogArchiveCleanupPreview preview, GogArchivePackageReceipt receipt) =>
        Assert.Single(preview.Rows, row => row.Previous.GenerationId == receipt.GenerationId);

    private sealed class Fixture : IDisposable
    {
        internal TemporaryDirectory Root { get; }
        internal GogArchiveManifestStore Store { get; }
        internal GogArchiveCheckStore Checks { get; }
        internal DownloadSettings Settings { get; }
        internal string Archive { get; }
        private readonly EnvironmentVariableScope _environment;
        private readonly bool _ownsRoot;
        private bool _mounted;

        internal Fixture(bool useMount = false, bool enableCleanup = true, TemporaryDirectory? root = null,
            DownloadSettings? confirmed = null, bool recordChecks = false)
        {
            Root = root ?? new();
            Checks = new(Root.RootPath);
            Store = new(checks: recordChecks ? Checks : null);
            _ownsRoot = root == null;
            _environment = new EnvironmentVariableScope(("APPIMAGE", Root.GetPath("Retromind.AppImage")));
            Archive = Root.CreateDirectory("Archive");
            if (useMount)
            {
                var volume = Root.CreateDirectory("Disk");
                GogArchiveManifestTests.MountCommand("mount", "--bind", volume, Archive);
                _mounted = true;
            }
            var settings = confirmed ?? GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Archive" });
            var volumeBinding = GogArchiveVolume.Validate(settings);
            Settings = enableCleanup ? volumeBinding.AllowFutureCleanup(settings) : settings;
        }

        internal Task<GogArchiveDestination> Destination(string id, string? parent = null) =>
            Store.ResolveDestinationAsync(Settings, GogArchiveVolume.Validate(Settings), new(id, "Game " + id, parent),
                parent == null ? null : new(parent, "Game " + parent, null), default);

        internal async Task<GogArchivePackageReceipt> Publish(string id, string version, string contents,
            GogArchivePackageReceipt[]? previous = null, GogInstallPlatform platform = GogInstallPlatform.Windows,
            string language = "en", string group = "fixture-group", string? parent = null, bool withChecksum = true,
            GogArchiveManifestStore? publisher = null, bool withCleanupConsent = true,
            string? installedRevision = null, string? installerFileName = null,
            GogArchiveInstallAuthorization? installAuthorization = null, Guid? combinedInstallation = null,
            GogOriginalScope? originalOrder = null, int binParts = 1, Action? afterPublication = null, bool legacyLayout = false,
            Action<GogArchivePublicationStep, string>? publicationCheckpoint = null, GogArchiveDownload? orderOverride = null,
            bool publicationBased = false, bool historicalReceipt = false)
        {
            var target = await Destination(id, parent);
            var entry = installerFileName ?? (platform == GogInstallPlatform.Windows ? "setup.exe" : "setup.sh");
            var parts = new List<(string Name, string Data)> { (entry, contents) };
            if (platform == GogInstallPlatform.Windows)
                parts.AddRange(Enumerable.Range(1, binParts).Select(number =>
                    ($"{Path.GetFileNameWithoutExtension(entry)}-{number}.bin", "part " + contents)));
            var staging = Root.CreateDirectory("staging", Guid.NewGuid().ToString("N"));
            var files = parts.Select(part =>
            {
                var bytes = Encoding.UTF8.GetBytes(part.Data);
                File.WriteAllBytes(Path.Combine(staging, part.Name), bytes);
                return new GogInstallerDownloadFile("", part.Name, bytes.Length)
                {
                    Checksum = withChecksum ? new(bytes.Length, Convert.ToHexString(MD5.HashData(bytes))) : null
                };
            }).ToArray();
            var paths = files.Select(file => Path.Combine(staging, file.FileName!)).ToArray();
            var package = new GogInstallerPackage(id, platform, target.Product.Title, version, files)
                { GroupId = group, Language = language, BaseProductId = parent };
            var historical = !publicationBased && orderOverride?.PublicationBased != true &&
                installAuthorization?.PublicationBased != true &&
                (historicalReceipt || legacyLayout || originalOrder != null || combinedInstallation != null ||
                    installAuthorization != null || installedRevision != null);
            var order = orderOverride ?? (previous == null && originalOrder == null ? null : new GogArchiveDownload(GogArchiveTarget.Capture(Settings), new string('A', 64),
                target.Product, target.BaseProduct, target.RelativePath, platform, language, group, GogInstallerArchive.GetRevision(package),
                [.. (previous ?? []).Select(receipt => receipt.GenerationId)],
                previous == null ? GogArchiveDownloadReason.ArchiveOffer : GogArchiveDownloadReason.UpdateVariant,
                withCleanupConsent ? Settings.CleanupConsentFor(target.Volume.ArchiveId!) : null, combinedInstallation, originalOrder,
                ImportedCleanupConsent: !historical && withCleanupConsent ? Settings.ConfirmedGogImportedCleanupConsent : null,
                PublicationBased: !historical));
            // Historical scenarios explicitly seed the old receipt format. The
            // production publisher now only produces V5; these fixtures model
            // receipts written by earlier application versions.
            var before = historical ? (await Store.LoadOverviewAsync(Settings)).Receipts : [];
            var originalScope = order?.OriginalScope ?? installAuthorization?.OriginalScope;
            var originalSets = historical && originalScope != null ? await Store.ReadOriginalsAsync(Settings) : [];
            GogArchivePackageReceipt? receipt = null;
            await (publisher ?? Store).PublishDownloadAsync(target, package, new(staging, paths[0], paths), order, null, default,
                installAuthorization: installAuthorization, publishedReceipt: value => receipt = value,
                checkpoint: publicationCheckpoint);
            afterPublication?.Invoke();
            var result = Assert.IsType<GogArchivePackageReceipt>(receipt);
            if (historical && !before.Any(old => old.GenerationId == result.GenerationId))
            {
                var oldLinks = previous?.Where(result.IsReplacementFor).ToArray() ?? (installedRevision == null
                    ? []
                    : before.Where(old => old.PackageRevision == installedRevision && result.IsReplacementFor(old)).ToArray());
                var consent = order?.CleanupConsent ?? installAuthorization?.Consent;
                var operation = order?.CleanupInstallation ?? installAuthorization?.Operation;
                var originalLinks = originalSets.Where(set => set.Decision is { CanAuthorize: true } decision &&
                        originalScope!.Claims.Any(claim => claim.Revision == decision.Revision &&
                            claim.ProductId == result.Assignment.ProductId &&
                            claim.Variant.Allows(new(result.Platform, result.Language!, result.GroupId!))))
                    .Select(set => new GogOriginalReplacement(set.Decision!.Revision, set.Key.Installer,
                        set.Generation, set.Parts.Length)).ToArray();
                var completion = order != null ? GogOriginalCompletion.ArchiveOrder : installAuthorization?.Completion;
                var publication = originalLinks.Length == 0 ? null : new GogOriginalPublication(originalScope!.Operation,
                    completion!.Value, [.. originalLinks], OriginalsOnly: originalScope.OriginalsOnly);
                if (oldLinks.Length == 0 && publication == null)
                    consent = null;
                if (consent != Settings.ConfirmedGogCleanupConsent)
                    consent = null;
                if (consent == null) publication = null;
                result = result with
                {
                    SchemaVersion = GogArchivePackageReceipt.PublicationSchema,
                    Predecessors = [.. oldLinks.Select(GogArchivePredecessor.From)],
                    CleanupConsent = consent,
                    ImportedCleanupConsent = null,
                    DownloadCompletion = null,
                    OriginalPublication = publication,
                    InstallCleanup = consent != null && operation != null && completion != GogOriginalCompletion.QueuedDownload
                        ? new(operation.Value) : null
                };
                File.WriteAllText(ReceiptPath(this, result), JsonSerializer.Serialize(result,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
            }
            return legacyLayout ? GogHistoricalArchiveFixture.UseVersionsDirectory(Archive, result) : result;
        }

        internal async Task<GogArchivePackageReceipt> AdoptInPlace(string? subdirectory = null, string version = "old",
            string productId = "11", string title = "Game 11", string folder = "My custom game",
            string installer = "setup.sh", bool explicitBinding = false)
        {
            var source = subdirectory == null ? folder : folder + "/" + subdirectory;
            var local = Root.CreateFile("Archive/" + source + "/" + installer, "original");
            var assignment = new GogArchiveAssignment(productId, title, folder,
                InstallerSets: explicitBinding ? [new(source, installer)] : default);
            var saved = await Store.SaveAsync(Settings, await Store.LoadAsync(Settings), assignment);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
            var directory = Path.GetDirectoryName(local)!;
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(directory, LinuxFileSystemHelper.ReadEntryIdentity(directory)!.Value);
            var bytes = File.ReadAllBytes(local);
            var metadata = new GogArchiveFileMetadata(null, installer, bytes.Length, Convert.ToHexString(MD5.HashData(bytes)));
            var variant = new GogArchiveVariant(GogInstallPlatform.Linux, "en", "fixture-group", version, [metadata]);
            var package = new GogArchivePackageResult(new(productId, title, null), variant, GogArchiveEvidence.Current,
                [new(installer, GogArchivePartStatus.Verified, Convert.ToHexString(SHA256.HashData(bytes)), dir.ObserveFile(installer))],
                CheckedAt: DateTimeOffset.UtcNow);
            var adopted = Store.PublishPackage(Settings, saved.Snapshot!, assignment, source, dir.Identity, package,
                () => true, default);
            Assert.Equal(GogArchiveAdoptionStatus.Saved, adopted.Status);
            return adopted.Receipt!;
        }

        internal async Task<string> AddSharedReceipt(GogArchivePackageReceipt previous, GogArchiveAssignment? binding = null)
        {
            var newAssignment = binding ?? new GogArchiveAssignment("22", "DLC 22", previous.Assignment.RelativePath, "11");
            var saved = await Store.SaveAsync(Settings, await Store.LoadAsync(Settings), newAssignment);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
            var source = Path.Combine(Archive, previous.SourceDirectory);
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(source, LinuxFileSystemHelper.ReadEntryIdentity(source)!.Value);
            var variant = new GogArchiveVariant(previous.Platform, previous.Language!, previous.GroupId, previous.VersionLabel!,
                previous.Files.Select(part => new GogArchiveFileMetadata(null, part.RelativePath, part.Size, part.ProviderMd5)).ToArray());
            var result = new GogArchivePackageResult(new(newAssignment.ProductId,
                newAssignment.ProductTitle ?? previous.Assignment.ProductTitle!, newAssignment.BaseProductId),
                variant, GogArchiveEvidence.Current,
                previous.Files.Select(part => new GogArchivePartResult(part.RelativePath, GogArchivePartStatus.Verified, part.Sha256, part.FileIdentity)).ToArray());
            var adopted = Store.PublishPackage(Settings, saved.Snapshot!, newAssignment, previous.SourceDirectory, dir.Identity, result, () => true, default);
            Assert.Equal(GogArchiveAdoptionStatus.Saved, adopted.Status);
            return Path.Combine(Archive, newAssignment.RelativePath, adopted.Receipt!.FileName);
        }

        internal string PartPath(GogArchivePackageReceipt receipt) =>
            Path.Combine(Archive, receipt.SourceDirectory, receipt.Files[0].RelativePath);

        internal IEnumerable<string> PayloadPaths() => Directory.EnumerateFiles(Archive, "*", SearchOption.AllDirectories)
            .Where(file => !Path.GetFileName(file).StartsWith(".retromind-", StringComparison.Ordinal));

        internal string[] PayloadSnapshot() => PayloadPaths()
            .Select(file => Path.GetRelativePath(Archive, file) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))))
            .Order(StringComparer.Ordinal).ToArray();

        internal void Unmount(bool lazy = false)
        {
            if (_mounted)
            {
                GogArchiveManifestTests.MountCommand("umount", lazy ? ["-l", Archive] : [Archive]);
                _mounted = false;
            }
        }

        internal void Remount()
        {
            GogArchiveManifestTests.MountCommand("mount", "--bind", Root.GetPath("Disk"), Archive);
            _mounted = true;
        }

        public void Dispose()
        {
            Unmount();
            _environment.Dispose();
            if (_ownsRoot)
                Root.Dispose();
        }
    }
}
