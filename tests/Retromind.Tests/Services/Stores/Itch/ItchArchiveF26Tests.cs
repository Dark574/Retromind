using System.Net;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed partial class ItchArchiveStoreTests
{
    internal static ItchDownloadPlan F26Plan(ItchArchiveTarget target, long? build, long? number,
        long upload = 17, string channel = "linux", string? architecture = null, long? parent = null, string? version = null)
    {
        var plan = F24Plan(target, build, number) with { UploadId = upload };
        return plan with { Archive = plan.Archive! with { Offer = plan.Archive.Offer with
            { Channel = channel, LinuxArchitecture = architecture, ParentBuildId = parent, DeveloperVersion = version } } };
    }

    internal static async Task<ItchArchiveStore.Published> F26Publish(TemporaryDirectory root, ItchArchiveStore store,
        DownloadSettings settings, ItchDownloadPlan plan, string payload, byte[]? bytes = null,
        string platform = "linux", string product = "2", DownloadJob? job = null, Action? afterPublish = null)
    {
        var work = Work(root, "work-" + Guid.NewGuid().ToString("N"));
        if (bytes == null) CreateZip(work.Path, payload);
        else File.WriteAllBytes(Path.Combine(work.Path, "package"), bytes);
        using var input = ItchPackageFile.Open(work, "package");
        var package = await input.HashAsync(null, null, default);
        if (plan.LocalSource == null) package = package with { ArchiveEvidence = new(plan.Archive!.Offer, null) };
        return await store.PublishAsync(job ?? Order(plan) with { Platform = platform, StoreGameId = product },
            input, package, settings, default, afterPublish: afterPublish);
    }

    private static string F26Path(TemporaryDirectory root, ItchArchiveStore.Published published) => root.GetPath("archive", published.Receipt.PackagePath);

    private static Task<bool> F26Cleanup(ItchArchiveStore store, DownloadSettings settings, DownloadManagerService queue,
        List<string>? changed = null, List<ArchiveRemovalBlock>? failures = null) => store.RunCleanupAsync(settings, queue,
            product => changed?.Add(product), failure => failures?.Add(failure));

    [Fact]
    public async Task F28F_BlockedCleanupReusesUnchangedLargeCatalog()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings,
            store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var manifest = store.Browse(settings);
        var packages = manifest.Packages.ToList();
        var cleanup = new Dictionary<Guid, ItchPendingCleanup>(manifest.Cleanup!);
        for (var i = 3; i <= 101; i++)
        {
            var previous = Clone(old.Receipt, i);
            var successor = Clone(next.Receipt, i);
            packages.Add(previous);
            packages.Add(successor);
            cleanup.Add(successor.Generation, new(settings.ConfirmedItchCleanupConsent!.Value,
                previous.Generation, ItchArchiveUpdate.Basis([new ItchArchiveStore.Entry(target, previous, true)])[0]));
        }
        for (var i = 102; i <= 10001; i++)
            packages.Add(Clone(old.Receipt, i));
        var path = root.GetPath("archive", ItchArchiveStore.ManifestName);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest with { Packages = packages.ToArray(), Cleanup = cleanup }));
        var entry = store.ListProduct(settings, "2", default).Single(package => package.Receipt.Generation == old.Receipt.Generation);
        await using var q = new RemovalQueue(root.RootPath, settings);
        using var reader = store.OpenSource(entry.Source, 2, 17, 90, "linux", settings).Input;
        using var monitor = new GogArchiveManifestTests.OpenMonitor([path, F26Path(root, old), F26Path(root, next)]);
        var allocation = GC.GetTotalAllocatedBytes(true);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await F26Cleanup(store, settings, q.Manager));
        timer.Stop();
        var allocated = GC.GetTotalAllocatedBytes(true) - allocation;
        var opens = monitor.CountOpens();
        Console.WriteLine($"F28F blocked=100 products=10000 packages={packages.Count} manifest opens={opens[path]} allocated={allocated} elapsed_ms={timer.Elapsed.TotalMilliseconds:F1}");
        Assert.Equal(0, opens[F26Path(root, old)] + opens[F26Path(root, next)]);
        Assert.Equal(100, store.Browse(settings).Cleanup!.Count);
        Assert.InRange(opens[path], 1, 2);

        static ItchArchiveReceipt Clone(ItchArchiveReceipt receipt, int game)
        {
            var generation = Guid.NewGuid();
            return receipt with { Generation = generation, GameId = game, ReadablePath = false,
                PackagePath = ItchArchiveMetadata.PackagePath(receipt.Title, game, generation, receipt.Format) };
        }
    }

    [Theory]
    [InlineData("disabled", false)]
    [InlineData("enabled", true)]
    [InlineData("historical", false)]
    [InlineData("revokedBeforePublish", false)]
    [InlineData("revokedAfterPublish", false)]
    [InlineData("renewed", false)]
    [InlineData("gogOnly", false)]
    public async Task F26_ConsentIsExplicitFutureScopedAndIndependentlyRevocable(string mode, bool remove)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        Assert.Null(settings.ConfirmedItchCleanupConsent);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var requested = F26Plan(target, 10, 6);
        if (mode is not ("disabled" or "gogOnly" or "historical")) settings = store.AllowFutureCleanup(settings);
        if (mode == "gogOnly")
        {
            var archive = Guid.NewGuid().ToString("N");
            settings = (settings with { GogArchiveIdentity = "v1:" + archive + ":0", GogArchiveDirectory = "gog" })
                .AllowFutureCleanup(archive, null, "synthetic");
            Assert.NotNull(settings.ConfirmedGogCleanupConsent);
        }
        var authorized = store.AuthorizeSelectedCleanup(settings, "2", "linux", requested);
        if (mode == "historical") settings = store.AllowFutureCleanup(settings);
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.Single(store.Browse(settings).Packages);
        if (mode == "revokedBeforePublish") settings = settings.ProtectItchPackages();
        var next = await F26Publish(root, store, settings, authorized, "new");
        if (mode is "revokedAfterPublish" or "renewed")
        {
            var consent = settings.ConfirmedItchCleanupConsent;
            settings = settings.ProtectItchPackages();
            if (mode == "renewed")
            {
                settings = store.AllowFutureCleanup(settings);
                Assert.NotEqual(consent, settings.ConfirmedItchCleanupConsent);
            }
        }
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.Equal(!remove, File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
        Assert.Equal(remove ? 1 : 2, store.Browse(settings).Packages.Length);
        Assert.Null(store.Browse(settings).Cleanup);
    }

    [Theory]
    [InlineData(90L, 10L, 5L, 6L, null, "1.3", "1.3", true)]
    [InlineData(10L, 90L, null, null, null, null, null, false)]
    [InlineData(90L, 10L, null, null, 90L, "1.3", "1.3", true)]
    [InlineData(10L, 90L, 6L, 5L, null, null, null, false)]
    [InlineData(10L, 90L, 6L, 5L, 10L, null, null, false)]
    [InlineData(10L, 90L, 6L, 6L, null, null, null, false)]
    [InlineData(90L, 10L, 5L, 6L, null, "2.0", "1.9", false)]
    [InlineData(90L, 10L, 5L, 6L, 10L, null, null, false)]
    public async Task F26_OnlyTechnicallyProvenWharfSuccessorsRetirePrevious(long earlier, long later,
        long? before, long? after, long? parent, string? previousVersion, string? nextVersion, bool remove)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, earlier, before, version: previousVersion), "old");
        var nextPlan = store.AuthorizeSelectedCleanup(settings, "2", "linux",
            F26Plan(target, later, after, parent: parent, version: nextVersion));
        Assert.Equal(remove, nextPlan.Archive!.Cleanup != null);
        var next = await F26Publish(root, store, settings, nextPlan, "new");
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.Equal(!remove, File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
    }

    [Theory]
    [InlineData("platform")]
    [InlineData("upload")]
    [InlineData("channel")]
    [InlineData("architecture")]
    [InlineData("product")]
    [InlineData("unknownArchitecture")]
    public async Task F26_DifferentPackageVariantsCannotBeRetired(string difference)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5, architecture: "amd64"), "previous");
        var platform = difference == "platform" ? "windows" : "linux";
        var product = difference == "product" ? "3" : "2";
        var plan = F26Plan(target, 10, 6, upload: difference == "upload" ? 18 : 17,
            channel: difference == "channel" ? "other" : "linux", architecture: difference == "architecture" ? "386" : difference == "unknownArchitecture" ? null : "amd64");
        plan = store.AuthorizeSelectedCleanup(settings, product, platform, plan);
        Assert.Null(plan.Archive!.Cleanup);
        await F26Publish(root, store, settings, plan, "new", platform: platform, product: product);
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.Equal(2, store.Browse(settings).Packages.Length);
    }

    [Fact]
    public async Task F26_OnlyConcreteLatestPredecessorIsRemovedAndLaterPublicationInvalidatesOldPlan()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var a = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "A");
        var b = await F26Publish(root, store, settings, F26Plan(target, 10, 6), "B");
        settings = store.AllowFutureCleanup(settings);
        var stale = store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 11, 7));
        Assert.Equal(b.Receipt.Generation, stale.Archive!.Cleanup!.Previous);
        var later = await F26Publish(root, store, settings, F26Plan(target, 12, 8), "D");
        await F26Publish(root, store, settings, stale, "C late");
        Assert.Null(store.Browse(settings).Cleanup);
        var current = store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 13, 9));
        Assert.Equal(later.Receipt.Generation, current.Archive!.Cleanup!.Previous);
        await F26Publish(root, store, settings, current, "E");
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.True(File.Exists(F26Path(root, a)));
        Assert.True(File.Exists(F26Path(root, b)));
        Assert.False(File.Exists(F26Path(root, later)));
        Assert.Equal(4, store.Browse(settings).Packages.Length);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("validator")]
    [InlineData("metadata")]
    public async Task F26_ClassicChangesNeverGrantRemovalAuthority(string change)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, null, null), "A");
        var plan = F26Plan(target, null, null);
        var offer = plan.Archive!.Offer;
        plan = plan with { Archive = plan.Archive with { Offer = change == "size" ? offer with { CatalogLength = 1000 } :
            offer with { Filename = "new.zip", UpdatedAt = DateTimeOffset.UtcNow } } };
        // A scoped HTTP identity is useful for detecting a changed offer but
        // cannot establish a Wharf predecessor.
        if (change == "validator")
        {
            var candidate = plan with { Archive = plan.Archive! with { Validator = new(new string('A', 64), new string('B', 64), 1000) } };
            Assert.Null(store.AuthorizeSelectedCleanup(settings, "2", "linux", candidate).Archive!.Cleanup);
        }
        plan = store.AuthorizeSelectedCleanup(settings, "2", "linux", plan);
        Assert.Null(plan.Archive!.Cleanup);
        await F26Publish(root, store, settings, plan, "new content");
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.Equal(2, store.Browse(settings).Packages.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F26_ManuallyImportedStrikeAlertRetainsProtectionAfterAssignmentAndSameBytesDownload(bool assign)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var source = CreateZip(root.CreateDirectory("external"), "Strike Alert", "strike.zip");
        var manually = await ImportAsync(store, root, Order(ImportPlan(root, target, source)), settings);
        var entry = Assert.Single(store.List(settings));
        if (assign)
        {
            store.SetAssociation(settings, entry, new(2, 17, 90, F26Plan(target, 90, 5).Archive!.Offer), confirmMerge: true);
            entry = Assert.Single(store.List(settings));
            store.SetVersion(settings, entry, "99.0");
        }
        var plan = store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6));
        Assert.Null(plan.Archive!.Cleanup);
        await F26Publish(root, store, settings, plan, "unused", File.ReadAllBytes(F26Path(root, manually)));
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        var manual = store.List(settings).Single(package => package.Receipt.Generation == manually.Receipt.Generation);
        Assert.Equal(ItchArchiveOrigin.Manual, manual.Receipt.Origin);
        Assert.Equal(assign ? "99.0" : null, manual.ManualVersion);
        Assert.True(File.Exists(F26Path(root, manually)));
        // The separate explicit manual path remains available.
        var removal = await store.PrepareRemovalAsync(settings, manual, q.Manager);
        Assert.Equal(None, (await store.RemoveAsync(settings, manual, removal, q.Manager, () => true)).Block);
        Assert.False(File.Exists(F26Path(root, manually)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F26_IdenticalContentCannotAuthorizeRemovalAndReusedOriginalCancelsEarlierRelationship(bool firstSame)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var a = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "A");
        var bytes = File.ReadAllBytes(F26Path(root, a));
        var b = await F26Publish(root, store, settings,
            store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "B", firstSame ? bytes : null);
        Assert.Equal(firstSame, a.Receipt.Generation == b.Receipt.Generation);
        Assert.Equal(!firstSame, b.CleanupPending);
        var c = await F26Publish(root, store, settings,
            store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 11, 7)), "C", bytes);
        Assert.Equal(a.Receipt.Generation, c.Receipt.Generation);
        Assert.Equal(a.Receipt, c.Receipt);
        Assert.Null(store.Browse(settings).Cleanup);
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.Equal(bytes, File.ReadAllBytes(F26Path(root, a)));
        Assert.Equal(11, store.Browse(settings).Observations![a.Receipt.Generation].BuildId);
    }

    [Fact]
    public async Task F26_RepeatedPublicationOfSameReplacementPreservesOnlyOriginalOutstandingPermission()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "A");
        var next = F26Plan(target, 10, 6);
        var published = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", next), "B");
        var pending = store.Browse(settings).Cleanup![published.Receipt.Generation];
        var repeated = await F26Publish(root, store, settings, next, "unused", File.ReadAllBytes(F26Path(root, published)));
        Assert.Equal(published.Receipt.Generation, repeated.Receipt.Generation);
        Assert.Equal(pending, store.Browse(settings).Cleanup![published.Receipt.Generation]);
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, published)));
        Assert.Null(store.Browse(settings).Cleanup);
    }

    [Theory]
    [InlineData("missingReplacement")]
    [InlineData("changedReplacement")]
    [InlineData("changedPrevious")]
    [InlineData("replacedPrevious")]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    [InlineData("missingBinding")]
    public async Task F26_AutomaticRemovalChecksBothExactFilesAndHistoricalEvidence(string damage)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var oldPath = F26Path(root, old);
        var nextPath = F26Path(root, next);
        var original = File.ReadAllBytes(oldPath);
        var foreign = root.CreateFile("foreign", "unrelated");
        switch (damage)
        {
            case "missingReplacement": File.Delete(nextPath); break;
            case "changedReplacement": Tamper(nextPath); break;
            case "changedPrevious": Tamper(oldPath); break;
            case "replacedPrevious": File.Move(oldPath, oldPath + ".saved"); File.WriteAllBytes(oldPath, original); break;
            case "symlink": File.Delete(oldPath); File.CreateSymbolicLink(oldPath, foreign); break;
            case "hardlink":
                using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln") { ArgumentList = { oldPath, oldPath + ".link" } })!)
                { link.WaitForExit(); Assert.Equal(0, link.ExitCode); }
                break;
            case "missingBinding":
                var manifest = store.Browse(settings);
                manifest.FileBindings!.Remove(old.Receipt.Generation);
                File.WriteAllText(root.GetPath("archive", ItchArchiveStore.ManifestName), JsonSerializer.Serialize(manifest));
                break;
        }
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.Equal(damage != "missingBinding", File.Exists(oldPath));
        Assert.Equal("unrelated", File.ReadAllText(foreign));
        Assert.Equal(damage == "missingBinding" ? 1 : 2, store.Browse(settings).Packages.Length);
        if (damage == "replacedPrevious") Assert.Equal(original, File.ReadAllBytes(oldPath + ".saved"));

        static void Tamper(string path)
        {
            var data = File.ReadAllBytes(path);
            data[0] ^= 0x7f;
            File.WriteAllBytes(path, data);
        }
    }

    [Theory]
    [InlineData("JournalPublished", false)]
    [InlineData("Moved", false)]
    [InlineData("Prepared", false)]
    [InlineData("Unlinked", false)]
    [InlineData("Removed", false)]
    [InlineData("ManifestCommitted", false)]
    [InlineData("JournalPublished", true)]
    [InlineData("Moved", true)]
    [InlineData("Prepared", true)]
    public async Task F26_ExistingRemovalJournalResumesOrReturnsAfterRevocation(string boundary, bool revoke)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var selected = store.List(settings).Single(entry => entry.Receipt.Generation == old.Receipt.Generation);
        var pending = selected.Catalog!.Manifest.Cleanup![next.Receipt.Generation];
        await using (var q = new RemovalQueue(root.RootPath, settings))
        {
            var preview = await store.PrepareRemovalAsync(settings, selected, q.Manager);
            Assert.Equal(None, preview.Block);
            var result = await store.RemoveAsync(settings, selected, preview, q.Manager, () => true,
                (step, _) => { if (step.ToString() == boundary) throw new IOException("Interrupted"); }, automatic: (next.Receipt.Generation, pending));
            Assert.NotEqual(None, result.Block);
        }
        store = new ItchArchiveStore(root.RootPath);
        if (revoke) settings = settings.ProtectItchPackages();
        await using var restarted = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, restarted.Manager);
        var manifest = store.Browse(settings);
        Assert.Null(manifest.Cleanup);
        Assert.Null(manifest.Removal);
        Assert.False(File.Exists(root.GetPath("archive", ArchiveManifestJournal.Name)));
        Assert.True(File.Exists(F26Path(root, next)));
        // If unlink was interrupted before its durable checkpoint, the shared
        // journal conservatively returns its remaining parts and keeps metadata.
        if (boundary != "Unlinked") Assert.Equal(revoke, File.Exists(F26Path(root, old)));
        if (revoke) Assert.True(store.List(settings).Single(entry => entry.Receipt.Generation == old.Receipt.Generation).Available);
    }

    [Fact]
    public async Task F26_CrashBeforeManifestRegistrationIsRecoveredBeforeAnyRemoval()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var plan = store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6));
        var order = Order(plan);
        await Assert.ThrowsAsync<IOException>(() => F26Publish(root, store, settings, plan, "new", job: order,
            afterPublish: () => throw new IOException("Stopped before durable registration")));
        Assert.Single(store.Browse(settings).Packages);
        Assert.True(File.Exists(F26Path(root, old)));
        var recovered = await store.RecoverAsync(order, settings, default);
        Assert.NotNull(recovered);
        Assert.True(recovered.CleanupPending);
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.Single(store.Browse(settings).Packages);
    }

    [Fact]
    public async Task F26_ReaderLeaseAndQueuedOfflineSourceReleaseAllowDeferredRetirement()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var entry = store.List(settings).Single(package => package.Receipt.Generation == old.Receipt.Generation);
        await using var q = new RemovalQueue(root.RootPath, settings);
        using (var reader = store.OpenSource(entry.Source, 2, 17, 90, "linux", settings).Input)
        {
            Assert.True(await F26Cleanup(store, settings, q.Manager));
            Assert.True(File.Exists(F26Path(root, old)));
        }
        q.Manager.ToggleQueuePause();
        var install = ItchDownloadPlan.Create(root.RootPath, entry.Selection, null, Path.Combine(root.CreateDirectory("Library"), "Game")) with { ArchivedSource = entry.Source };
        Assert.True(q.Manager.Enqueue("install", DownloadStore.Itch, DownloadKind.Installation, platform: "linux", storeGameId: "2", itch: install));
        var id = Assert.Single(q.Manager.Snapshot()).Job.Id;
        Assert.True(q.Manager.Change(id, DownloadAction.Pause));
        Assert.True(await F26Cleanup(store, settings, q.Manager));
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.True(q.Manager.Change(id, DownloadAction.Cancel));
        var changed = new List<string>();
        Assert.False(await F26Cleanup(store, settings, q.Manager, changed));
        Assert.Equal(new[] { "2" }, changed);
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
    }

    [Fact]
    public async Task F26_ArchiveUpdatePlanningPinsAuthorizationFromFreshProviderCheck()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5, architecture: "amd64", version: "1.3"), "old");
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException("Unexpected payload.")));
        var provider = F24Provider(root, http, (_, _) => Task.FromResult(F24Uploads(F24Wharf(17, 10, 6))));
        var checks = new List<ItchArchiveCheck>();
        long account = 0;
        Guid session = default;
        await store.CheckUpdatesAsync(settings, provider, null, batch => checks.AddRange(batch.Checks), default,
            (id, current) => (account, session) = (id, current), prepareDownload: true);
        var plan = Assert.Single(store.UpdatePlans(settings, target, provider.ArchiveAccountContext!, account, session, "2", checks, default));
        Assert.Equal(old.Receipt.Generation, plan.Archive!.Cleanup!.Previous);
        Assert.Null(plan.Archive.Cleanup.Basis);
        Assert.Equal(settings.ConfirmedItchCleanupConsent, plan.Archive.Cleanup.Consent);
        Assert.True(plan.IsValid);
        var next = await F26Publish(root, store, settings, plan, "new");
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.Equal(next.Receipt.Generation, Assert.Single(store.List(settings)).Receipt.Generation);
        Assert.Equal(ItchArchiveUpdateStatus.Current, store.CheckOrder(settings, plan.Archive, default).Status);
    }

    [Fact]
    public async Task F26_ReplacedArchiveMediumCannotUseOldConsentOrPendingRelationship()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        Directory.Move(root.GetPath("archive"), root.GetPath("detached"));
        root.CreateDirectory("archive");
        var foreign = root.CreateFile("archive/foreign.zip", "unrelated");
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.True(await F26Cleanup(store, settings, q.Manager));
        Assert.Equal("unrelated", File.ReadAllText(foreign));
        Assert.True(File.Exists(root.GetPath("detached", old.Receipt.PackagePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F26_ConfirmedOlderProviderOfferCancelsDeferredRetirement(bool subsequentFailure)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5, architecture: "amd64", version: "1.3"), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux",
            F26Plan(target, 10, 6, architecture: "amd64", version: "1.3")), "new");
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException("Unexpected payload.")));
        var fail = false;
        var provider = F24Provider(root, http, (_, _) => fail ? throw new ItchException(ItchFailure.Forbidden) :
            Task.FromResult(F24Uploads(F24Wharf(17, 90, 5))));
        await using var q = new RemovalQueue(root.RootPath, settings);
        var predecessor = store.List(settings).Single(entry => entry.Receipt.Generation == old.Receipt.Generation);
        using (var reader = store.OpenSource(predecessor.Source, 2, 17, 90, "linux", settings).Input)
        {
            Assert.True(await F26Cleanup(store, settings, q.Manager));
            await store.CheckUpdatesAsync(settings, provider, "2", _ => { }, default);
            if (subsequentFailure)
            {
                fail = true;
                await store.CheckUpdatesAsync(settings, provider, "2", _ => { }, default);
                var check = Assert.Single(F24Statuses(store, settings, provider)).Value;
                Assert.Equal(ItchFailure.Forbidden, check.Failure);
                Assert.Equal(90L, check.Offer!.Build);
            }
        }
        store = new ItchArchiveStore(root.RootPath);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
        Assert.Null(store.Browse(settings).Cleanup);
    }

    [Fact]
    public async Task F26_ConsentRevokedAtLastPreparationCannotUnlinkAndRecoveryReturnsSource()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        await using var q = new RemovalQueue(root.RootPath, settings);
        var selected = store.List(settings).Single(entry => entry.Receipt.Generation == old.Receipt.Generation);
        var pending = selected.Catalog!.Manifest.Cleanup![next.Receipt.Generation];
        var preview = await store.PrepareRemovalAsync(settings, selected, q.Manager);
        var result = await store.RemoveAsync(settings, selected, preview, q.Manager,
            () => q.Manager.IsItchCleanupCurrent(settings, requireConsent: true), (step, _) =>
            {
                if (step == RemovalEvent.Prepared) q.Manager.UpdateSettings(settings.ProtectItchPackages());
            }, automatic: (next.Receipt.Generation, pending));
        Assert.NotEqual(None, result.Block);
        settings = settings.ProtectItchPackages();
        await F26Cleanup(store, settings, q.Manager);
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
        Assert.Null(store.Browse(settings).Cleanup);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task F26_IndependentExtractedInstallationsAreUnchangedAfterArchiveRetirement(int count)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old installation");
        var entry = Assert.Single(store.List(settings));
        var installed = new List<(string Path, byte[] Game, byte[] Receipt)>();
        var games = root.CreateDirectory("Library");
        for (var index = 0; index < count; index++)
        {
            var destination = Path.Combine(games, "Game-" + index);
            var plan = ItchDownloadPlan.Create(root.RootPath, entry.Selection, null, destination) with { ArchivedSource = entry.Source };
            var job = Order(plan) with { Kind = DownloadKind.Installation, ItemId = "installed-" + index };
            var installation = new ItchInstallation(root.RootPath, job);
            var installRoot = installation.Target();
            var work = await installation.OpenWorkAsync(installRoot, default);
            var opened = store.OpenSource(entry.Source, 2, 17, 90, "linux", settings);
            using var input = opened.Input;
            await input.HashAsync(opened.Package, null, default);
            var candidate = installation.Extract(installRoot, work, input, default);
            var launch = Assert.Single(ItchLaunchTarget.Find(candidate.Directory, "linux"));
            installation.Publish(installRoot, candidate, opened.Package, launch);
            installed.Add((destination, File.ReadAllBytes(Path.Combine(destination, "game.sh")),
                File.ReadAllBytes(Path.Combine(destination, ItchPackageExtractor.ReceiptName))));
        }
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        await using var q = new RemovalQueue(root.RootPath, settings);
        await F26Cleanup(store, settings, q.Manager);
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
        foreach (var install in installed)
        {
            Assert.Equal(install.Game, File.ReadAllBytes(Path.Combine(install.Path, "game.sh")));
            Assert.Equal(install.Receipt, File.ReadAllBytes(Path.Combine(install.Path, ItchPackageExtractor.ReceiptName)));
        }
    }


    [Theory]
    [InlineData("JournalPublished")]
    [InlineData("Prepared")]
    [InlineData("Removed")]
    [InlineData("ManifestCommitted")]
    public async Task F26_ActualChildProcessExitResumesAutomaticRemoval(string boundary)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        root.CreateFile("removal-settings.json", JsonSerializer.Serialize(settings));
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(ItchArchiveStoreTests).Assembly.Location, "--itch-archive-removal-probe", root.RootPath, boundary })
            start.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(start, TimeSpan.FromSeconds(30));
        Assert.True(code == 76, stdout + stderr);
        store = new ItchArchiveStore(root.RootPath);
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
        Assert.Null(store.Browse(settings).Cleanup);
        Assert.Null(store.Browse(settings).Removal);
        Assert.False(File.Exists(root.GetPath("archive", ArchiveManifestJournal.Name)));
    }

    [Fact]
    public async Task F26_PrivateMount_PredecessorCannotBeReplacedByForeignBindMount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var predecessor = F26Path(root, old);
        var original = File.ReadAllBytes(predecessor);
        var foreign = root.CreateFile("foreign", "unrelated");
        GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, predecessor);
        try
        {
            await using var q = new RemovalQueue(root.RootPath, settings);
            await F26Cleanup(store, settings, q.Manager);
            Assert.Equal("unrelated", File.ReadAllText(foreign));
            Assert.Equal("unrelated", File.ReadAllText(predecessor));
            Assert.True(File.Exists(F26Path(root, next)));
            Assert.Equal(2, store.Browse(settings).Packages.Length);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", predecessor); }
        Assert.Equal(original, File.ReadAllBytes(predecessor));
    }

    [Fact]
    public async Task F26_PausedSourceSurvivesQueueRestartAndNewConsumerInvalidatesRemovalPreview()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var entry = store.List(settings).Single(package => package.Receipt.Generation == old.Receipt.Generation);
        var pending = entry.Catalog!.Manifest.Cleanup![next.Receipt.Generation];
        Guid consumer;
        await using (var q = new RemovalQueue(root.RootPath, settings))
        {
            q.Manager.ToggleQueuePause();
            var preview = await store.PrepareRemovalAsync(settings, entry, q.Manager);
            Assert.Equal(None, preview.Block);
            var install = ItchDownloadPlan.Create(root.RootPath, entry.Selection, null, Path.Combine(root.CreateDirectory("Library"), "Game")) with { ArchivedSource = entry.Source };
            Assert.True(q.Manager.Enqueue("late-consumer", DownloadStore.Itch, DownloadKind.Installation, platform: "linux", storeGameId: "2", itch: install));
            consumer = Assert.Single(q.Manager.Snapshot()).Job.Id;
            Assert.True(q.Manager.Change(consumer, DownloadAction.Pause));
            Assert.Equal(InUse, (await store.RemoveAsync(settings, entry, preview, q.Manager, () => true,
                automatic: (next.Receipt.Generation, pending))).Block);
        }
        await using var restarted = new RemovalQueue(root.RootPath, settings);
        Assert.Equal(DownloadState.Paused, Assert.Single(restarted.Manager.Snapshot()).Job.State);
        Assert.True(await F26Cleanup(store, settings, restarted.Manager));
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.True(restarted.Manager.Change(consumer, DownloadAction.Cancel));
        Assert.False(await F26Cleanup(store, settings, restarted.Manager));
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
    }

    [Fact]
    public async Task F26_ReplacementLostAfterCaptureReturnsOriginalSourceOnRecovery()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var entry = store.List(settings).Single(package => package.Receipt.Generation == old.Receipt.Generation);
        var pending = entry.Catalog!.Manifest.Cleanup![next.Receipt.Generation];
        await using var q = new RemovalQueue(root.RootPath, settings);
        var preview = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        Assert.NotEqual(None, (await store.RemoveAsync(settings, entry, preview, q.Manager, () => true,
            (step, _) => { if (step == RemovalEvent.Prepared) File.Delete(F26Path(root, next)); }, automatic: (next.Receipt.Generation, pending))).Block);
        await F26Cleanup(store, settings, q.Manager);
        Assert.True(File.Exists(F26Path(root, old)));
        Assert.Null(store.Browse(settings).Cleanup);
        Assert.Null(store.Browse(settings).Removal);
    }


    [Fact]
    public async Task F26_MediumDisappearsDuringPreparedRemovalAndReturnsWithExactOriginalBinding()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var next = await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        var entry = store.List(settings).Single(package => package.Receipt.Generation == old.Receipt.Generation);
        var pending = entry.Catalog!.Manifest.Cleanup![next.Receipt.Generation];
        await using var q = new RemovalQueue(root.RootPath, settings);
        var preview = await store.PrepareRemovalAsync(settings, entry, q.Manager);
        try
        {
            Assert.NotEqual(None, (await store.RemoveAsync(settings, entry, preview, q.Manager, () => true,
                (step, _) => { if (step == RemovalEvent.Prepared) Directory.Move(root.GetPath("archive"), root.GetPath("detached")); },
                automatic: (next.Receipt.Generation, pending))).Block);
            Assert.True(await F26Cleanup(store, settings, q.Manager));
            Assert.True(File.Exists(root.GetPath("detached", next.Receipt.PackagePath)));
        }
        finally
        {
            if (Directory.Exists(root.GetPath("detached"))) Directory.Move(root.GetPath("detached"), root.GetPath("archive"));
        }
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.False(File.Exists(F26Path(root, old)));
        Assert.True(File.Exists(F26Path(root, next)));
    }

    [Fact]
    public async Task F26_CompletedRetirementDoesNotEraseLaterForeignFileAtSamePath()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        await F26Publish(root, store, settings, store.AuthorizeSelectedCleanup(settings, "2", "linux", F26Plan(target, 10, 6)), "new");
        await using var q = new RemovalQueue(root.RootPath, settings);
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        var oldPath = F26Path(root, old);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        File.WriteAllText(oldPath, "new unrelated file");
        Assert.False(await F26Cleanup(store, settings, q.Manager));
        Assert.Equal("new unrelated file", File.ReadAllText(oldPath));
        Assert.Single(store.Browse(settings).Packages);
    }

    [Fact]
    public async Task F26_TechnicalCleanupFailureDoesNotFailCompletedArchiveDownload()
    {
        using var root = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (store, settings, target) = Configure(root);
        settings = store.AllowFutureCleanup(settings);
        var old = await F26Publish(root, store, settings, F26Plan(target, 90, 5), "old");
        var oldPath = F26Path(root, old);
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(root.GetPath("State", "downloads.json"), errors, TimeProvider.System, itchDataRoot: root.RootPath);
        manager.Start(settings, async (execution, ct) =>
        {
            var published = await F26Publish(root, store, execution.Settings, execution.Job.Itch!, "new", job: execution.Job);
            var damaged = File.ReadAllBytes(oldPath);
            damaged[0] ^= 0x7f;
            File.WriteAllBytes(oldPath, damaged);
            Assert.True(published.CleanupPending);
            manager.RequestItchArchiveCleanup();
            return new(DownloadState.Completed, ResolvedRevision: published.Receipt.Sha256);
        });
        try
        {
            Assert.Equal(1, manager.EnqueueItchArchives([("2", "linux", F26Plan(target, 10, 6))]));
            while (true)
            {
                try
                {
                    var manifest = store.Browse(settings);
                    if (manifest.Packages.Length == 2 && manifest.Cleanup == null &&
                        manager.Snapshot().Single().Job.State == DownloadState.Completed &&
                        errors.Reports.Any(error => error.Code == "Downloads.ItchArchiveCleanupFailed")) break;
                }
                catch (Exception ex) when (ex is ItchException or IOException) { }
                await Task.Delay(20, timeout.Token);
            }
            Assert.True(File.Exists(oldPath));
            Assert.False(manager.PersistenceFailed);
            Assert.Equal(DownloadReason.None, Assert.Single(manager.Snapshot()).Job.Reason);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

}
