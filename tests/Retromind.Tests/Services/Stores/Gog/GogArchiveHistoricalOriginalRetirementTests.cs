using System.Collections.Immutable;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Downloads;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static async Task<(GogArchivePackageReceipt Middle, GogArchivePackageReceipt Current)> HistoricalOriginalChain(
        Fixture f, bool changed = true, int schema = 3, bool prepared = true)
    {
        var scope = await ApproveParts(f);
        var b = await f.Publish("11", "2.5.3 r25983", "B", originalOrder: prepared ? null : scope,
            installerFileName: "middle.exe", historicalReceipt: true);
        var consent = f.Settings.GogCleanupConsent!.Value;
        // Recreate a durable completed physical journal from the historical
        // version. The current version must not manufacture these old claims.
        var originalSets = (await f.Store.ReadOriginalsAsync(f.Settings)).Where(set =>
            set.Decision != null && scope.Claims.Any(claim => claim.Revision == set.Decision.Revision)).ToArray();
        var links = originalSets.Select(set =>
        {
            foreach (var part in set.Parts)
                File.Delete(Path.Combine(f.Archive, set.Key.Installer.Directory, part.Name));
            var revision = set.Decision!.Revision;
            return new GogOriginalReplacement(revision, set.Key.Installer, set.Generation, set.Parts.Length,
                new(scope.Operation, b.GenerationId, consent, false,
                    [.. set.Parts.Select((part, index) => new GogArchiveCleanupStep(index,
                        GogArchiveCleanupStepState.Removed, OriginalFile: part.Name))], OriginalRevision: revision));
        }).ToArray();
        var oldPublication = new GogOriginalPublication(scope.Operation,
            prepared ? GogOriginalCompletion.PreparedInstallation : GogOriginalCompletion.ArchiveOrder, [.. links],
            QueueCompleted: true, PreparedConsent: prepared ? consent : null);
        b = prepared ? b with { PreparedPublications = [oldPublication] } :
            b with { OriginalPublication = oldPublication, CleanupConsent = consent };
        File.WriteAllText(ReceiptPath(f, b), JsonSerializer.Serialize(b,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        b = Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts);
        Assert.All(Assert.Single(b.OriginalPublications()).Originals, link =>
            Assert.All(link.Progress!.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State)));
        if (schema < 4)
            b = await HistoricalCarrier(f, b, schema, changed);
        else if (changed)
            RemoveRecordedModes(f, b, schema);
        Assert.Empty(f.Store.CheckLocalInventory(f.Settings, default).Findings);
        var c = await f.Publish("11", "2.5.4 r26035", "C", [b], installerFileName: "current.exe");
        if (changed)
        {
            var journal = new GogArchiveCleanupProgress(Guid.NewGuid(), c.GenerationId, f.Settings.GogCleanupConsent!.Value,
                false, [.. b.Files.Select((_, index) => new GogArchiveCleanupStep(index, GogArchiveCleanupStepState.Changed))]);
            EditReceipt(f, b, json => json["cleanup"] = JsonSerializer.SerializeToNode(journal,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var state = (await ReadRemovalOverview(f)).Receipts.Single(r => r.GenerationId == b.GenerationId);
            Assert.Equal(2, state.Cleanup!.Steps.Length);
            Assert.All(state.Cleanup.Steps, step =>
            {
                Assert.Equal(GogArchiveCleanupStepState.Changed, step.State);
                Assert.Equal(GogArchiveCleanupFailure.None, step.Failure);
            });
        }
        return (b, c);
    }

    private static async Task<GogArchivePackageReceipt> HistoricalCarrier(Fixture f, GogArchivePackageReceipt receipt, int schema, bool missingMode)
    {
        var relative = $"{receipt.Assignment.RelativePath}/Versions/2.5.3 ({receipt.Assignment.ProductId}-windows-{receipt.PayloadRevision})";
        var destination = Directory.CreateDirectory(Path.Combine(f.Archive, relative)).FullName;
        foreach (var part in receipt.Files)
            File.Move(Path.Combine(f.Archive, receipt.SourceDirectory, part.RelativePath), Path.Combine(destination, part.RelativePath));
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(destination, LinuxFileSystemHelper.ReadEntryIdentity(destination)!.Value);
        var snapshot = await f.Store.LoadAsync(f.Settings);
        var assignment = snapshot.Assignments.Single(a => a.ProductId == receipt.Assignment.ProductId);
        var reference = assignment.BoundInstallers.Single(r => r.Directory == receipt.SourceDirectory && r.FileName == receipt.Files.Single(f => f.RelativePath.EndsWith(".exe")).RelativePath);
        var updated = assignment with { InstallerSets = assignment.BoundInstallers.Replace(reference, reference with { Directory = relative }) };
        var historical = receipt with
        {
            SchemaVersion = schema, Layout = GogArchivePublicationLayout.Unspecified,
            SourceDirectory = relative, SourceIdentity = directory.Identity, Assignment = updated,
            Files = [.. receipt.Files.Select(part => part with
            { RecordedFileIdentity = new(directory.ObserveFile(part.RelativePath)!.Value, HasMode: !missingMode) })]
        };
        historical = historical with { GenerationId = historical.ComputeGenerationId() };
        GogOriginalPublication Update(GogOriginalPublication p) => p with
        {
            Originals = [.. p.Originals.Select(o => o with
            { Progress = o.Progress == null ? null : o.Progress with { Replacement = historical.GenerationId } })]
        };
        historical = historical with
        {
            OriginalPublication = receipt.OriginalPublication == null ? null : Update(receipt.OriginalPublication),
            PreparedPublications = receipt.PreparedPublications.IsDefault ? default : [.. receipt.PreparedPublications.Select(Update)]
        };
        File.Delete(ReceiptPath(f, receipt));
        File.WriteAllText(ReceiptPath(f, historical), JsonSerializer.Serialize(historical, JsonOptionsForAbandonment));
        var manifest = snapshot.Document! with { Assignments = snapshot.Assignments.Replace(assignment, updated) };
        File.WriteAllText(Path.Combine(f.Archive, GogArchiveManifest.FileName), JsonSerializer.Serialize(manifest, JsonOptionsForAbandonment));
        return historical;
    }

    private static async Task<(GogArchivePackageReceipt Middle, GogArchivePackageReceipt Current)> HistoricalDlcChain(
        Fixture f, string product, bool linked)
    {
        var name = "setup_dlc_" + product + "_2.4.3.exe";
        f.Root.CreateFile("Archive/Game/" + name, "original dlc");
        var assignment = new GogArchiveAssignment(product, linked ? "Call of Olympus" : "Norse Lands", "Game", "11",
            [new("Game", name)]);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings,
            await f.Store.LoadAsync(f.Settings), assignment)).Status);
        var selected = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), set => set.Key.ProductId == product);
        await f.Store.SaveOriginalsAsync(f.Settings, [new(selected, GogOriginalDecisionKind.Approved, OriginalVariant)]);
        var scope = HistoricalScope(f.Settings, Guid.NewGuid(), ["11"])!;
        var auth = new GogArchiveInstallAuthorization(scope.Operation, GogArchiveTarget.Capture(f.Settings),
            f.Settings.GogCleanupConsent!.Value, scope, GogOriginalCompletion.ReappliedDlc);
        var old = await f.Publish(product, "2.5.3 r25983", "middle dlc " + product, parent: "11",
            installerFileName: "middle-" + product + ".exe", binParts: 0, installAuthorization: auth);
        var original = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), set => set.Key.ProductId == product && set.Decision != null);
        var publication = Assert.IsType<GogOriginalPublication>(old.OriginalPublication);
        var link = Assert.Single(publication.Originals);
        foreach (var part in original.Parts) File.Delete(Path.Combine(f.Archive, original.Key.Installer.Directory, part.Name));
        var progress = new GogArchiveCleanupProgress(publication.Operation, old.GenerationId, auth.Consent, false,
            [.. original.Parts.Select((part, index) => new GogArchiveCleanupStep(index, GogArchiveCleanupStepState.Removed, OriginalFile: part.Name))],
            OriginalRevision: link.Revision);
        old = old with { OriginalPublication = publication with { Originals = [link with { Progress = progress }], QueueCompleted = false },
            InstallCleanup = old.InstallCleanup! with { Completed = true } };
        File.WriteAllText(ReceiptPath(f, old), JsonSerializer.Serialize(old, JsonOptionsForAbandonment));
        old = await HistoricalCarrier(f, old, 2, true);
        var next = await f.Publish(product, "2.5.4 r26035", "current dlc " + product,
            previous: linked ? [old] : null, parent: "11", binParts: 0,
            installerFileName: "current-" + product + ".exe", combinedInstallation: linked ? Guid.NewGuid() : null);
        return (old, next);
    }

    private static async Task<(GogArchivePackageReceipt Middle, GogArchivePackageReceipt Current)[]> HistoricalOriginalFamily(Fixture f)
    {
        var main = await HistoricalOriginalChain(f);
        var call = await HistoricalDlcChain(f, "22", true);
        var norse = await HistoricalDlcChain(f, "23", false);
        return [main, call, norse];
    }

    [Theory]
    [InlineData(true, 3, true)]
    [InlineData(true, 2, false)]
    [InlineData(false, 4, true)]
    [InlineData(false, 4, false)]
    public async Task MiddleGenerationHistoricalOriginalIsRetired(bool changed, int schema, bool prepared)
    {
        using var f = new Fixture(recordChecks: true);
        var (b, c) = await HistoricalOriginalChain(f, changed, schema, prepared);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, c));
        Assert.Equal(ArchiveRemovalBlock.None, await Delete(f, b));
        await AssertHistoricalClosure(f, b, c);
        Assert.False(monitor.HasActivity());
    }

    private static async Task AssertHistoricalClosure(Fixture f, GogArchivePackageReceipt b, GogArchivePackageReceipt c)
    {
        var reopened = new GogArchiveManifestStore(checks: f.Checks);
        Assert.Empty(reopened.CheckLocalInventory(f.Settings, default).Findings);
        var overview = await reopened.LoadOverviewAsync(f.Settings);
        Assert.Empty(overview.Issues);
        Assert.Equal(c.GenerationId, Assert.Single(overview.Receipts).GenerationId);
        Assert.All(PartPaths(f, c), path => Assert.True(File.Exists(path)));
        Assert.All(PartPaths(f, b), path => Assert.False(File.Exists(path)));
        Assert.Single(overview.Manifest.Assignments.Single().BoundInstallers);
        Assert.DoesNotContain(overview.Manifest.Assignments.Single().BoundInstallers, r => r.FileName == OriginalExe);
        Assert.Null(HistoricalScope(f.Settings, Guid.NewGuid(), ["11"]));
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile)));
        Assert.Equal((int)GogOriginalDecisionKind.Consumed, Assert.Single(document.RootElement.GetProperty("entries").EnumerateArray()).GetProperty("kind").GetInt32());
        Assert.Equal(File.ReadAllBytes(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile)),
            File.ReadAllBytes(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalAuthorityFile)));
        await new LibraryHealthService(f.Root.RootPath, f.Root.GetPath("Library"), f.Checks).CheckArchiveAsync(f.Settings, default);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false, checkStore: f.Checks);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), reopened, removalQueue: q.Manager);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedArchiveRow = Assert.Single(model.ArchiveRows);
        Assert.Equal(c.GenerationId, Assert.Single(model.SelectedInstallerSets).Receipt!.GenerationId);
        Assert.Empty(model.SelectedLocalFindings);
        Assert.Empty(api.RequestPaths);
    }

    [Theory]
    [InlineData("AfterRename|.retromind-gog-original-authority-v1.json")]
    [InlineData("AfterRename|.retromind-gog-original-decisions-v1.json")]
    [InlineData("RemovalMetadata")]
    [InlineData("RemovalReceipt")]
    public async Task MiddleGenerationHistoricalClosureSurvivesProcessExit(string checkpoint)
    {
        using var f = new Fixture(recordChecks: true);
        var (b, c) = await HistoricalOriginalChain(f);
        await InterruptRemoval(f, b, checkpoint);
        await InterruptRemoval(f, b, "finish", expectedExit: 0);
        await AssertHistoricalClosure(f, b, c);
    }

    [Fact]
    public async Task MiddleGenerationHistoricalAutomaticClosureUsesSameConsumedDecision()
    {
        using var f = new Fixture(recordChecks: true);
        var (b, c) = await HistoricalOriginalChain(f, false, 4);
        await using (var queue = new RemovalQueue(f.Root.RootPath, f.Settings))
        {
            var store = CompactingStore(f, queue);
            Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings,
                [Completion(f.Settings, c, b)], () => true));
        }
        await AssertHistoricalClosure(f, b, c);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MiddleGenerationHistoricalOrphanCanBeExplicitlyUnregisteredWithoutInventingCompletion(bool presentCompanion)
    {
        using var f = new Fixture(recordChecks: true);
        var (b, c) = await HistoricalOriginalChain(f, false, 4);
        // Recreate the persisted E8.4b result independently of the corrected removal.
        foreach (var path in PartPaths(f, b)) File.Delete(path);
        File.Delete(ReceiptPath(f, b));
        var snapshot = await f.Store.LoadAsync(f.Settings);
        var assignment = snapshot.Assignments.Single();
        var binding = assignment.BoundInstallers.Single(r => r.FileName == b.Files.Single(f => f.RelativePath.EndsWith(".exe")).RelativePath);
        var edited = snapshot.Document! with { Assignments = [assignment with { InstallerSets = assignment.BoundInstallers.Remove(binding) }] };
        File.WriteAllText(Path.Combine(f.Archive, GogArchiveManifest.FileName), JsonSerializer.Serialize(edited, JsonOptionsForAbandonment));
        // The current C receipt has an ordinary prior-generation reference. The
        // earlier manual action would have detached it.
        EditReceipt(f, c, json =>
        {
            json.AsObject().Remove("predecessors");
            json.AsObject().Remove("cleanupConsent");
            json.AsObject().Remove("downloadCompletion");
            json.AsObject().Remove("importedCleanupConsent");
        });
        if (presentCompanion) f.Root.CreateFile("Archive/Game/" + OriginalBin, "foreign");
        var key = new GogOriginalKey("11", new("Game", OriginalExe));
        var original = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), s => s.Key == key);
        Assert.Equal(GogOriginalDecisionKind.Approved, original.Decision!.Kind);
        await new LibraryHealthService(f.Root.RootPath, f.Root.GetPath("Library"), f.Checks)
            .CheckArchiveAsync(f.Settings, default);
        Assert.Contains(f.Store.CheckLocalInventory(f.Settings, default).Findings, row =>
            row.Kind == GogArchiveLocalFindingKind.MissingInstaller && row.Path.EndsWith(OriginalExe));
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false, checkStore: f.Checks);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), f.Store, removalQueue: q.Manager,
            confirmDeletion: _ => Task.FromResult(true));
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedArchiveRow = Assert.Single(model.ArchiveRows);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(r => r.Reference == key.Installer);
        await model.RemovalReady;
        Assert.True(model.RemoveReviewedInstaller.CanExecute(null), model.RemovalHint);
        await model.RemoveReviewedInstaller.ExecuteAsync(null);
        var manifest = await f.Store.LoadAsync(f.Settings);
        Assert.True(!manifest.Assignments.Single().BoundInstallers.Contains(key.Installer),
            model.OverviewStatus + " / " + model.ManifestStatus);
        Assert.True(File.Exists(f.PartPath(c)));
        Assert.False(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalBin)));
        await model.RemovalReady;
        var decision = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), s => s.Key == key).Decision;
        Assert.Equal(GogOriginalDecisionKind.Revoked, decision!.Kind);
        if (!presentCompanion)
        {
            Assert.Equal(c.GenerationId, Assert.Single(model.SelectedInstallerSets).Receipt!.GenerationId);
            Assert.Empty(model.SelectedLocalFindings);
            Assert.Empty(f.Store.CheckLocalInventory(f.Settings, default).Findings);
        }
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task MiddleGenerationHistoricalFamilyKeepsIndependentOriginalsAndCurrentVersions()
    {
        using var f = new Fixture(recordChecks: true);
        var family = await HistoricalOriginalFamily(f);
        Assert.Empty(f.Store.CheckLocalInventory(f.Settings, default).Findings);
        foreach (var (middle, current) in family)
        {
            Assert.Equal(ArchiveRemovalBlock.None, await Delete(f, middle));
            Assert.Empty(f.Store.CheckLocalInventory(f.Settings, default).Findings);
            Assert.All(family.SelectMany(pair => PartPaths(f, pair.Current)), path => Assert.True(File.Exists(path)));
            var overview = await f.Store.LoadOverviewAsync(f.Settings);
            Assert.Single(overview.Manifest.Assignments.Single(a => a.ProductId == current.Assignment.ProductId).BoundInstallers);
        }
        var final = await f.Store.LoadOverviewAsync(f.Settings);
        Assert.Equal(3, final.Receipts.Count);
        Assert.Null(final.Receipts.Single(r => r.Assignment.ProductId == "22").InstallCleanup);
        Assert.Null(final.Receipts.Single(r => r.Assignment.ProductId == "23").InstallCleanup);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile)));
        Assert.All(document.RootElement.GetProperty("entries").EnumerateArray(), entry =>
            Assert.Equal((int)GogOriginalDecisionKind.Consumed, entry.GetProperty("kind").GetInt32()));
    }

    [Theory]
    [InlineData("reused")]
    [InlineData("companion")]
    [InlineData("partial")]
    public async Task MiddleGenerationHistoricalContradictionProtectsLastCarrier(string problem)
    {
        using var f = new Fixture();
        var (middle, current) = await HistoricalOriginalChain(f, false, 4);
        if (problem == "partial")
            EditReceipt(f, middle, json => json["preparedPublications"]![0]!["originals"]![0]!["progress"]!["steps"]!.AsArray().RemoveAt(0));
        else
            f.Root.CreateFile("Archive/Game/" + (problem == "reused" ? OriginalExe : OriginalBin), "user file");
        Assert.NotEqual(ArchiveRemovalBlock.None, await Delete(f, middle));
        Assert.True(File.Exists(ReceiptPath(f, middle)));
        Assert.All(PartPaths(f, middle).Concat(PartPaths(f, current)), path => Assert.True(File.Exists(path)));
    }


    [Theory]
    [InlineData("authority")]
    [InlineData("decisions")]
    [InlineData("manifest")]
    [InlineData("receipt")]
    public async Task MiddleGenerationHistoricalClosureRetriesFailedMetadataWrite(string failure)
    {
        using var f = new Fixture(recordChecks: true);
        var (middle, current) = await HistoricalOriginalChain(f);
        var unlinked = false;
        var injected = false;
        var store = new GogArchiveManifestStore((phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.RemovalReceipt) unlinked = true;
            if (failure == "receipt" && phase == GogArchiveManifestCheckpoint.RemovalReceipt ||
                phase == GogArchiveManifestCheckpoint.BeforeRename &&
                (failure == "authority" && name == GogArchiveManifestStore.OriginalAuthorityFile ||
                 failure == "decisions" && name == GogArchiveManifestStore.OriginalsFile ||
                 failure == "manifest" && unlinked && name == GogArchiveManifest.FileName))
            {
                injected = true;
                throw new IOException("Synthetic metadata persistence failure");
            }
        });
        Assert.NotEqual(ArchiveRemovalBlock.None, await Delete(f, middle, store));
        Assert.True(injected);
        Assert.NotNull((await store.InventoryAsync(f.Settings, default)).Overview.Manifest.Document?.Removal);
        await InterruptRemoval(f, middle, "finish", expectedExit: 0);
        await AssertHistoricalClosure(f, middle, current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MiddleGenerationHistoricalClosureHandlesMultipleClaimsAndIndependentRevocation(bool revokeSecond)
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f, twice: true);
        if (revokeSecond)
        {
            var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), s => s.Key.Installer.FileName != OriginalExe);
            await f.Store.SaveOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Revoked)]);
            scope = HistoricalScope(f.Settings, Guid.NewGuid(), ["11"])!;
        }
        var middle = await f.Publish("11", "2", "middle", originalOrder: scope, installerFileName: "middle.exe");
        middle = await SeedHistoricalOriginalIntentAsync(f, middle);
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [ArchiveProof(f, middle, scope)], () => true));
        var current = await f.Publish("11", "3", "current", [middle], installerFileName: "current.exe");
        var oldDecisions = File.ReadAllBytes(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile));
        Assert.Equal(ArchiveRemovalBlock.None, await Delete(f, middle));
        var findings = f.Store.CheckLocalInventory(f.Settings, default).Findings;
        Assert.DoesNotContain(findings, finding => finding.Kind == GogArchiveLocalFindingKind.MissingInstaller);
        if (revokeSecond)
            Assert.Equal(GogArchiveLocalFindingKind.InstallerCandidate, Assert.Single(findings).Kind);
        else Assert.Empty(findings);
        using var final = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile)));
        var entries = final.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(revokeSecond ? 1 : 2, entries.Count(e => e.GetProperty("kind").GetInt32() == (int)GogOriginalDecisionKind.Consumed));
        Assert.Equal(revokeSecond ? 1 : 0, entries.Count(e => e.GetProperty("kind").GetInt32() == (int)GogOriginalDecisionKind.Revoked));
        File.WriteAllBytes(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile), oldDecisions);
        Assert.Null(HistoricalScope(f.Settings, Guid.NewGuid(), ["11"]));
        Assert.True(File.Exists(f.PartPath(current)));
    }

    [Fact]
    public async Task PrivateMount_MiddleGenerationHistoricalClosureAfterConfirmedRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true, recordChecks: true);
        var (middle, current) = await HistoricalOriginalChain(f);
        var oldMount = middle.SourceIdentity!.Value.MountId;
        f.Unmount();
        f.Remount();
        if (LinuxFileSystemHelper.ReadEntryIdentity(f.Archive)!.Value.MountId == oldMount)
            RemountWithSpare(f);
        Assert.NotEqual(oldMount, LinuxFileSystemHelper.ReadEntryIdentity(f.Archive)!.Value.MountId);
        Assert.Equal(ArchiveRemovalBlock.None, await Delete(f, middle));
        await AssertHistoricalClosure(f, middle, current);
    }

}
