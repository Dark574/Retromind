using System.Diagnostics;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicationCleanup_RogueTraderFamilyGenerationsNeedNoInstallation(bool automatic)
    {
        using var f = new Fixture(enableCleanup: automatic);
        var previous = new Dictionary<string, GogArchivePackageReceipt>();
        for (var generation = 1; generation <= 3; generation++)
        {
            foreach (var id in new[] { "11", "21", "22", "23" })
            {
                var old = previous.GetValueOrDefault(id);
                var version = $"{generation}.{(id == "11" ? 0 : 7)}";
                var next = await f.Publish(id, version, $"Rogue Trader {id} {generation}", parent: id == "11" ? null : "11",
                    previous: old == null ? null : [old], publicationBased: true, binParts: 2);
                Assert.Null(next.InstallCleanup);
                Assert.Null(next.OriginalPublication);
                Assert.Null(next.PreparedByInstallation);
                Assert.Equal(GogArchivePackageReceipt.ArchiveLifecycleSchema, next.SchemaVersion);
                if (old != null)
                {
                    Assert.Equal(old.GenerationId, Assert.Single(next.Replaces).GenerationId);
                    Assert.Equal(automatic, next.DownloadCompletion != null);
                    Assert.NotEqual(old.GenerationId, next.GenerationId);
                    Assert.All(PartPaths(f, old), path => Assert.True(File.Exists(path)));
                }
                // Independent of whether the whole family's installation ever starts.
                Assert.Equal(automatic ? GogArchiveCleanupRun.Finished : GogArchiveCleanupRun.Protected,
                    await new GogArchiveManifestStore().RunCleanupAsync(f.Settings, [], () => true));
                if (old != null)
                    Assert.All(PartPaths(f, old), path => Assert.Equal(!automatic, File.Exists(path)));
                Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
                previous[id] = next;
            }
        }
        var reopened = await new GogArchiveManifestStore().LoadOverviewAsync(f.Settings);
        Assert.Empty(reopened.Issues);
        Assert.Equal(automatic ? 4 : 12, reopened.Receipts.Count(receipt => !receipt.IsFullyRemoved));
        Assert.All(previous.Values, r => Assert.Contains(reopened.Receipts, actual => actual.GenerationId == r.GenerationId));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }

    [Fact]
    public async Task PublicationCleanup_QueuedFamilyArchivesAllDlcSourcesBeforeInstallation()
    {
        using var f = new Fixture();
        var ids = new[] { "11", "21", "22", "23" };
        using var api = new GogArchiveInventoryTests.Fixture(ids, ["11"]);
        var settings = f.Settings with { KeepGogInstallers = true };
        var old = new List<GogArchivePackageReceipt>();
        for (var index = 0; index < ids.Length; index++)
        {
            var id = ids[index];
            old.Add(await f.Publish(id, "1.0", "previous " + id, platform: GogInstallPlatform.Linux,
                parent: index == 0 ? null : "11", publicationBased: true, installerFileName: id + ".sh"));
            var data = "replacement " + id;
            var name = id + ".sh";
            api.AddProduct(id, "Game " + id, index == 0 ? ids[1..] : [], api.Group("linux", "en", "fixture-group", "2.0", api.Part(name, data)));
            api.Responses[$"/files/{index + 1}/{name}"] = () => new(System.Net.HttpStatusCode.OK)
                { Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(data)) };
        }
        await api.SignInAsync();
        var service = new GogQueuedDownloadService(api.Installer);
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, "", false, false, false,
            DownloadState.Queued, Platform: "linux", StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(settings),
            ArchiveInstallConsent: settings.GogCleanupConsent, PublicationBased: true);
        var execution = new DownloadExecution(job, settings, false, _ => { }, () => throw new InvalidOperationException("No installation expected"),
            QueueManagesGogStaging: true);
        var result = await service.PrepareFamilyAsync(execution, "11", GogInstallPlatform.Linux,
            f.Root.CreateDirectory("installed"), "Game 11",
            new(new string('A', 64), new string('B', 64), old.Skip(1).Select(part =>
                new GogQueuedDlc(part.Assignment.ProductId, part.Assignment.ProductTitle!, part.PackageRevision)).ToArray()), default);
        Assert.Equal(DownloadState.InstallationPending, result.State);
        var plan = Assert.IsType<GogPreparedInstallPlan>(result.GogPlan);
        Assert.Equal(4, plan.Components.Count());
        Assert.All(plan.Components, part => Assert.NotNull(part.Archive));
        var overview = await f.Store.LoadOverviewAsync(settings);
        Assert.Empty(overview.Issues);
        Assert.All(overview.Receipts.Where(r => r.VersionLabel == "2.0"), receipt =>
        {
            Assert.Null(receipt.InstallCleanup);
            Assert.NotNull(receipt.DownloadCompletion);
        });
        var requests = api.RequestPaths.Count;
        await f.Store.RunCleanupAsync(settings, [], () => true);
        Assert.All(old, receipt => Assert.False(File.Exists(f.PartPath(receipt))));
        Assert.Equal(requests, api.RequestPaths.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationCleanup_FailedPublicationCannotAuthorizeRemoval(bool changedSource)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "old", publicationBased: true);
        if (changedSource) File.AppendAllText(f.PartPath(old), "tampered");
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid(), publicationBased: true);
        if (!changedSource)
        {
            await Assert.ThrowsAnyAsync<IOException>(() => f.Publish("11", "2.0", "new", publicationBased: true,
                installAuthorization: auth, publicationCheckpoint: (step, _) =>
                {
                    if (step == GogArchivePublicationStep.PartPublished) throw new IOException("Synthetic publication interruption");
                }));
            await f.Store.RunCleanupAsync(f.Settings, [], () => true);
            Assert.True(File.Exists(f.PartPath(old)));
        }
        var next = await f.Publish("11", "2.0", "new", publicationBased: true, installAuthorization: auth);
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.Equal(changedSource, File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
        var repeat = await f.Publish("11", "2.0", "new", publicationBased: true, installAuthorization: auth);
        Assert.Equal(next.GenerationId, repeat.GenerationId);
        Assert.DoesNotContain(repeat.Replaces, link => link.GenerationId == repeat.GenerationId);
        Assert.True(File.Exists(f.PartPath(repeat)));
    }

    [Fact]
    public async Task PublicationCleanup_CompleteHistoricalPublicationEvidenceNeedsNoAdditionalRead()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "older", platform: GogInstallPlatform.Linux, historicalReceipt: true);
        Assert.Equal(GogArchivePackageReceipt.PublicationSchema, old.SchemaVersion);
        var next = await f.Publish("11", "2.0", "new", previous: [old], platform: GogInstallPlatform.Linux, publicationBased: true);
        using var opens = new GogArchiveManifestTests.OpenMonitor([f.PartPath(old), f.PartPath(next)]);
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.Equal(0, opens.CountOpens()[f.PartPath(old)]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PublicationCleanup_HistoricalManagedModesRequireOneContentVerification(int schema)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "older", platform: GogInstallPlatform.Linux, legacyLayout: true);
        WriteHistoricalFixture(f, old, schema);
        var next = await f.Publish("11", "2.0", "new", previous: [old], platform: GogInstallPlatform.Linux, publicationBased: true);
        using var opens = new GogArchiveManifestTests.OpenMonitor([f.PartPath(old), f.PartPath(next)]);
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.Equal(1, opens.CountOpens()[f.PartPath(old)]);
    }

    [Fact]
    public async Task PrivateMount_PublicationCleanup_ConfirmedRemountKeepsIdentity()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true);
        var old = await f.Publish("11", "1.0", "old", publicationBased: true);
        var next = await f.Publish("11", "2.0", "new", previous: [old], publicationBased: true);
        f.Unmount();
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, await new GogArchiveManifestStore().RunCleanupAsync(f.Settings, [], () => true));
        f.Remount();
        Assert.Equal(GogArchiveCleanupRun.Finished, await new GogArchiveManifestStore().RunCleanupAsync(f.Settings, [], () => true));
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
    }

    [Theory]
    [InlineData("2.0", "downgrade")]
    [InlineData("3.0", "equal-version")]
    [InlineData("unparseable", "ambiguous")]
    [InlineData("4.0", "different-group")]
    [InlineData("4.0", "different-language")]
    [InlineData("4.0", "different-platform")]
    [InlineData("4.0", "unverified")]
    public async Task PublicationCleanup_ProtectsUnprovenRelationships(string version, string scenario)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "3.0", "old bytes", publicationBased: true);
        var next = await f.Publish("11", version, "changed bytes", publicationBased: true,
            platform: scenario == "different-platform" ? GogInstallPlatform.Linux : old.Platform,
            group: scenario == "different-group" ? "another" : old.GroupId!,
            language: scenario == "different-language" ? "de" : "en", withChecksum: scenario != "unverified",
            installAuthorization: GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid(), publicationBased: true));
        Assert.Null(next.DownloadCompletion);
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.All(PartPaths(f, old).Concat(PartPaths(f, next)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task PublicationCleanup_IndependentArchiveOrderReusesTheAlreadyPublishedOffer()
    {
        using var f = new Fixture();
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval,
            archiveUse: q.Manager.GetArchiveUse, finishRemoval: q.Manager.FinishArchiveRemoval);
        var old = await f.Publish("11", "1.0", "older", publicationBased: true);
        var next = await f.Publish("11", "2.0", "new", previous: [old], publicationBased: true);
        var order = Completion(f.Settings, next, old).ArchiveDownload! with { PublicationBased = true };
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.DoesNotContain((await store.LoadOverviewAsync(f.Settings)).Receipts, receipt => receipt.GenerationId == old.GenerationId);
        var destination = await f.Destination("11");
        store.ValidateOrder(destination, order, default);
        var reused = await f.Publish("11", "2.0", "new", orderOverride: order, publicationBased: true);
        Assert.Equal(next.GenerationId, reused.GenerationId);
        Assert.Empty(reused.Replaces);
        Assert.Null(reused.DownloadCompletion);
        Assert.True(File.Exists(f.PartPath(reused)));
        Assert.Throws<GogArchiveOfferChanged>(() => store.ValidateOrder(destination,
            order with { ProviderRevision = new string('F', 64) }, default));
    }

    [Fact]
    public async Task PublicationCleanup_ContinuesPastIntentionallyRetainedEarlierGeneration()
    {
        using var f = new Fixture();
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval,
            archiveUse: q.Manager.GetArchiveUse, finishRemoval: q.Manager.FinishArchiveRemoval);
        var earlier = await f.Publish("11", "1.0", "retained", publicationBased: true);
        var previous = await f.Publish("11", "2.0", "previous", previous: [earlier],
            publicationBased: true, withCleanupConsent: false);
        for (var generation = 3; generation <= 6; generation++)
        {
            var next = await f.Publish("11", $"{generation}.0", $"generation {generation}",
                previous: [previous], publicationBased: true);
            Assert.Equal(previous.GenerationId, Assert.Single(next.Replaces).GenerationId);
            Assert.NotNull(next.DownloadCompletion);
            Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings, [], () => true));
            Assert.False(File.Exists(f.PartPath(previous)));
            Assert.True(File.Exists(f.PartPath(next)));
            Assert.True(File.Exists(f.PartPath(earlier)));
            previous = next;
        }
        var overview = await store.LoadOverviewAsync(f.Settings);
        Assert.Empty(overview.Issues);
        Assert.Equal(2, overview.Receipts.Count(r => !r.IsFullyRemoved));
        Assert.InRange(overview.Receipts.Count, 2, 3);
    }

    [Fact]
    public async Task PublicationCleanup_RecognizesEarlierRetainedPayloadUnderDifferentLabel()
    {
        using var f = new Fixture();
        var earlier = await f.Publish("11", "1.0", "previous build", publicationBased: true);
        var latest = await f.Publish("11", "2.0", "newer build", previous: [earlier],
            publicationBased: true, withCleanupConsent: false);
        var rolledBack = await f.Publish("11", "3.0", "previous build", previous: [latest], publicationBased: true);
        Assert.Empty(rolledBack.Replaces);
        Assert.Null(rolledBack.DownloadCompletion);
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.All(new[] { earlier, latest, rolledBack }, receipt =>
            Assert.All(PartPaths(f, receipt), path => Assert.True(File.Exists(path))));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task PublicationCleanup_ImportedConsentIsCapturedAtVerifiedImport(bool importEnabled, bool revoke, bool historic)
    {
        using var root = new Fixture();
        var enabled = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var f = new Fixture(root: root.Root, confirmed: importEnabled ? enabled : root.Settings, enableCleanup: false);
        var old = await AdoptForImportedCleanup(f, "11", null, GogInstallPlatform.Linux);
        Assert.Equal(importEnabled ? enabled.GogImportedCleanupConsent : null, old.ImportCleanupConsent);
        if (historic) WriteHistoricalFixture(f, old, 3);
        if (revoke)
        {
            var set = Assert.Single(await f.Store.ReadOriginalsAsync(enabled));
            await f.Store.SaveOriginalsAsync(enabled, [new(set, GogOriginalDecisionKind.Revoked)]);
        }
        using var publisher = new Fixture(root: root.Root, confirmed: enabled, enableCleanup: false);
        var next = await publisher.Publish("11", "1.2.3", "new", platform: GogInstallPlatform.Linux,
            installerFileName: "game_new.sh", publicationBased: true,
            installAuthorization: GogArchiveInstallAuthorization.Capture(enabled, Guid.NewGuid(), publicationBased: true));
        Assert.Null(next.InstallCleanup);
        Assert.Equal(importEnabled && !historic && !revoke, next.DownloadCompletion != null);
        await new GogArchiveManifestStore().RunCleanupAsync(enabled, [], () => true);
        Assert.Equal(!importEnabled || historic || revoke, File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
    }

    [Fact]
    public async Task PublicationCleanup_ActualPreparedSourcesDeferRemovalAcrossRestart()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "old", publicationBased: true);
        var next = await f.Publish("11", "2.0", "new", previous: [old], publicationBased: true);
        var component = Assert.IsType<GogPreparedInstallComponent>(
            GogArchiveManifestStore.CapturePreparedArchive(old, old.PackageRevision));
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, old.PackageRevision,
            false, false, false, DownloadState.Paused, PayloadReady: true, Platform: "windows", StoreGameId: "11",
            PayloadRevision: old.PackageRevision, ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            GogPlan: new(1, component), PublicationBased: true);
        using (var seed = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            seed.Load();
            seed.Save([job]);
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval, archiveUse: q.Manager.GetArchiveUse);
        Assert.Equal(GogArchiveCleanupRun.Busy, await store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.All(PartPaths(f, old), path => Assert.True(File.Exists(path)));
        Assert.True(q.Manager.Change(job.Id, DownloadAction.Cancel));
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task PublicationCleanup_RetiresTheJournalAfterThePreparedReplacementIsReleased()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "older", publicationBased: true);
        var next = await f.Publish("11", "2.0", "new", previous: [old], publicationBased: true);
        var component = Assert.IsType<GogPreparedInstallComponent>(
            GogArchiveManifestStore.CapturePreparedArchive(next, next.PackageRevision));
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, next.PackageRevision,
            false, false, false, DownloadState.Paused, PayloadReady: true, Platform: "windows", StoreGameId: "11",
            PayloadRevision: next.PackageRevision, ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            GogPlan: new(1, component), PublicationBased: true);
        using (var seed = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            seed.Load();
            seed.Save([job]);
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval,
            archiveUse: q.Manager.GetArchiveUse, finishRemoval: q.Manager.FinishArchiveRemoval);
        Assert.Equal(GogArchiveCleanupRun.Busy, await store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.True(q.Manager.Change(job.Id, DownloadAction.Cancel));
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings, [], () => true));
        var overview = await store.LoadOverviewAsync(f.Settings);
        Assert.Empty(overview.Issues);
        var retained = Assert.Single(overview.Receipts);
        Assert.Equal(next.GenerationId, retained.GenerationId);
        Assert.Empty(retained.Replaces);
    }

    [Fact]
    public async Task PublicationCleanup_AdministrativeHandoffDoesNotKeepCompletedInstallerAlive()
    {
        using var f = new Fixture();
        var earlier = await f.Publish("11", "0.9", "earlier");
        var old = await f.Publish("11", "1.0", "older", previous: [earlier], withCleanupConsent: false);
        var next = await f.Publish("11", "2.0", "new", previous: [old], publicationBased: true);
        var administrative = Completion(f.Settings, old, earlier);
        var path = f.Root.GetPath("queue", "queue.json");
        using (var seed = new DownloadQueueStore(path))
        {
            seed.Load();
            seed.Save([administrative], pendingArchiveJobs: [administrative]);
        }
        await using (var q = new RemovalQueue(f.Root.RootPath, f.Settings))
        {
            var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval,
                archiveUse: q.Manager.GetArchiveUse, finishRemoval: q.Manager.FinishArchiveRemoval);
            Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings, [], () => true));
            Assert.False(File.Exists(f.PartPath(old)));
            Assert.True(File.Exists(f.PartPath(next)));
        }
        using var reopened = new DownloadQueueStore(path);
        Assert.Empty(reopened.Load().PendingArchiveJobs!);
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalMove))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalCaptured))]
    public async Task PublicationCleanup_ResumesDurableRemovalAfterProcessExit(string point)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "old", publicationBased: true);
        var next = await f.Publish("11", "2.0", "new", previous: [old], publicationBased: true);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        using (var queue = new DownloadQueueStore(f.Root.GetPath("downloads.json")))
        {
            queue.Load();
            queue.Save([]);
        }
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
                     f.Root.RootPath, "automatic-exit", point })
            info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 73, stdout + stderr);
        Assert.Equal(GogArchiveCleanupRun.Finished, await new GogArchiveManifestStore().RunCleanupAsync(f.Settings, [], () => true));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }
}
