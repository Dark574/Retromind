using Retromind.Services.Downloads;
using Retromind.Helpers;
using Retromind.Services.LocalArchive;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.LocalArchive.LocalArchiveFailure;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task EditAndReassignmentPreserveProofsAndSharedFilesAcrossReopen()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var first = LocalGameInstallerTests.MakePe(root, "Archive/Games/setup.exe");
        var part = root.CreateFile("Archive/Games/setup-1.bin", "companion");
        var second = LocalGameInstallerTests.MakePe(root, "Archive/Games/patch.exe");
        var a = await AddAsync(store, first, "Same title", "1.0");
        var preflight = await store.InspectAsync(second);
        var b = await store.ImportAsync(Request(preflight) with
        {
            Title = "Same title", Companions = await store.InspectCompanionsAsync([part]),
            ConfirmedParts = true, Type = LocalArchivePackageType.Patch
        });
        var before = (await store.CatalogAsync())!;
        var edit = Edit(before, b.Product, b.Package);
        var originalBytes = File.ReadAllBytes(ManifestPath(store));
        var originalStamp = LinuxFileSystemHelper.ReadEntryIdentity(second);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.EditAsync(edit, _ => false, cancelled.Token));
        await Fails(ActiveInstallation, () => store.EditAsync(edit with { Destination = a.Product }, _ => true));
        Assert.Equal(originalBytes, File.ReadAllBytes(ManifestPath(store)));

        var changed = await store.EditAsync(edit with
        {
            Title = "Correct title", Name = "Renamed", Version = "Classic Edition", Language = "Deutsch",
            Type = LocalArchivePackageType.Expansion
        }, _ => false);
        Assert.Equal(b.Product, changed.Product);
        Assert.Equal("Correct title", changed.Catalog.Index.Products[b.Product].Title);
        Assert.Equal("Classic Edition", changed.Catalog.Index.Products[b.Product].Packages.Single().Version);
        Assert.Equal("Deutsch", changed.Catalog.Index.Products[b.Product].Packages.Single().Language);
        await Fails(ChangedFile, () => store.EditAsync(edit, _ => false));

        var moved = await store.EditAsync(Edit(changed.Catalog, b.Product, b.Package) with
        {
            Destination = a.Product, Version = null, Type = LocalArchivePackageType.Patch
        }, _ => false);
        var final = (await Existing(root).CatalogAsync())!;
        Assert.Equal(a.Product, moved.Product);
        Assert.DoesNotContain(b.Product, final.Index.Products.Keys);
        Assert.Equal(2, final.Index.Consumers["Games/setup-1.bin"]);
        Assert.Equal(before.Manifest.Files, final.Manifest.Files);
        Assert.Equal(originalStamp, LinuxFileSystemHelper.ReadEntryIdentity(second));
        Assert.Equal(3, Directory.EnumerateFiles(root.GetPath("Archive", "Games")).Count());
        var package = final.Index.Products[a.Product].Packages.Single(p => p.Id == b.Package);
        Assert.Null(package.Version);
        Assert.Equal("Renamed", package.Name);
        Assert.Equal(LocalArchivePackageType.Patch, package.Type);
        var row = new LocalArchiveProductRow(final, final.Index.Products[a.Product], await store.CheckStockAsync(final));
        Assert.Equal(2, row.Packages.Count);
        Assert.Equal(Retromind.Services.Stores.StoreDiskSpaceHelper.FormatByteSize(final.Manifest.Files.Sum(file => file.Bytes)), row.Size);

        var newlyAssigned = await store.EditAsync(Edit(final, a.Product, b.Package) with
        {
            Destination = null, Title = "New game"
        }, _ => false);
        Assert.NotEqual(a.Product, newlyAssigned.Product);
        Assert.Equal(b.Package, Assert.Single(newlyAssigned.Catalog.Index.Products[newlyAssigned.Product].Packages).Id);
        Assert.Equal("New game", newlyAssigned.Catalog.Index.Products[newlyAssigned.Product].Title);
    }

    [Fact]
    public async Task ExplicitCheckOpensEachPartOnceAndNeverReplacesTheReferenceHash()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var exe = LocalGameInstallerTests.MakePe(root, "Archive/Game/setup.exe");
        var parts = Enumerable.Range(1, 3).Select(i => root.CreateFile($"Archive/Game/setup-{i}.bin", "original")).ToArray();
        var patch = LocalGameInstallerTests.MakePe(root, "Archive/Game/patch.exe");
        var import = await AddAsync(store, exe);
        var related = await store.ImportAsync(Request(await store.InspectAsync(patch), import.Product) with
        {
            Companions = await store.InspectCompanionsAsync([parts[0]]), ConfirmedParts = true,
            Type = LocalArchivePackageType.Patch
        });
        var catalog = (await store.CatalogAsync())!;
        var key = new LocalArchivePackageKey(catalog.Manifest.Archive, import.Product, import.Package);
        var source = await store.PrepareInstallAsync(key, static source => source, default);
        await Fails(UnsupportedInstaller, () => store.PrepareInstallAsync(key with { Package = related.Package }, static source => source, default));
        var wtime = File.GetLastWriteTimeUtc(parts[0]);
        File.WriteAllText(parts[0], "modified");
        File.SetLastWriteTimeUtc(parts[0], wtime);
        await Fails(ChangedFile, () => store.OpenInstallerAsync(source.Package, null, default));
        var checkedPackage = await store.VerifyAsync(key, null, default);
        Assert.Equal(4, checkedPackage.Opened);
        Assert.Equal(LocalArchiveFileState.Changed, checkedPackage.Stock.Files["Game/setup-1.bin"]);
        Assert.Equal(catalog.Index.Files["Game/setup-1.bin"].Sha256, checkedPackage.Catalog.Index.Files["Game/setup-1.bin"].Sha256);
        Assert.True(checkedPackage.Catalog.Index.Files["Game/setup-1.bin"].Damaged);
        var shared = await store.CheckStockAsync(checkedPackage.Catalog, checkedPackage.Catalog.Index.Products[import.Product]
            .Packages.Single(package => package.Id == related.Package));
        Assert.Equal(LocalArchiveFileState.Changed, shared.Files["Game/setup-1.bin"]);

        File.Delete(parts[1]);
        var incomplete = await store.VerifyAsync(key, null, default);
        Assert.Equal(3, incomplete.Opened);
        Assert.Equal(LocalArchiveFileState.Missing, incomplete.Stock.Files["Game/setup-2.bin"]);
        await Fails(MissingFile, () => store.OpenInstallerAsync(source.Package, null, default));
        File.WriteAllText(parts[0], "original");
        File.WriteAllText(parts[1], "original");
        var restored = await store.VerifyAsync(key, null, default);
        Assert.All(restored.Stock.Files.Values, state => Assert.Equal(LocalArchiveFileState.Confirmed, state));
        using var lease = await store.OpenInstallerAsync(source.Package, null, default);
        Assert.Equal(restored.Catalog.Manifest.Files.First(file => file.Path == "Game/setup.exe").Observation == null ? 4 : 0,
            lease.Opened);
        lease.Verify();
    }

    [Fact]
    public void LocalQueueReservesCompletionDataAndPreservesTheQueueAtBothLimits()
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("jobs", "queue.json");
        var digest = new string('A', 64);
        var source = new LocalArchivePackageRef(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), digest);
        var plan = new LocalArchiveInstallPlan(1, source, "A local game", "1.0", "games", "Library/Game", "Library",
            digest, false, null, null, null, null, digest, null, null, null);
        var prototype = new DownloadJob(Guid.NewGuid(), "entry", DownloadStore.Local, DownloadKind.Installation, digest,
            false, true, true, DownloadState.Queued, PayloadReady: true, Platform: "linux", LocalArchive: plan);
        Assert.True(DownloadQueueStore.IsValid(prototype));

        var many = Enumerable.Range(0, 100).Select(i => prototype with { Id = Guid.NewGuid(), ItemId = $"game-{i}" }).ToArray();
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save(many[..75]);
            var before = File.ReadAllBytes(path);
            Assert.Throws<GogQueueCapacityException>(() => queue.Save(many));
            Assert.Equal(before, File.ReadAllBytes(path));

            var completed = prototype with
            {
                State = DownloadState.Completed, InstallRequested = false, OverrideWindow = false,
                LocalArchive = plan with
                {
                    Phase = LocalArchiveInstallPhase.Applied, TargetIdentity = digest, StartIdentity = digest,
                    Start = string.Join('/', Enumerable.Repeat(new string('&', 250), 16))
                }
            };
            Assert.True(DownloadQueueStore.IsValid(completed));
            queue.Save([completed, .. many[1..75]]);
            var justSaved = File.ReadAllBytes(path);
            var tooMany = Enumerable.Range(0, DownloadQueueStore.Capacity + 1)
                .Select(i => completed with { Id = Guid.NewGuid(), ItemId = $"game-{i}" }).ToArray();
            Assert.Throws<InvalidDataException>(() => queue.Save(tooMany));
            Assert.Equal(justSaved, File.ReadAllBytes(path));
        }

        using var reopened = new DownloadQueueStore(path);
        var jobs = reopened.Load().Jobs;
        Assert.Equal(75, jobs.Count);
        Assert.Equal(LocalArchiveInstallPhase.Applied, jobs[0].LocalArchive?.Phase);
        Assert.Equal(LocalArchiveInstallPhase.Ready, jobs[1].LocalArchive?.Phase);
        Console.WriteLine($"Queue bytes after one worst-case start path and 74 ready local plans = {new FileInfo(path).Length}");
    }

    private static LocalArchivePackageEdit Edit(LocalArchiveCatalog catalog, Guid productId, Guid packageId)
    {
        var product = catalog.Index.Products[productId];
        var package = product.Packages.Single(p => p.Id == packageId);
        return new(new(catalog.Manifest.Archive, product.Id, package.Id), product, package, product.Id, product.Title,
            package.Name, package.Type, package.Version, package.Language);
    }
}
