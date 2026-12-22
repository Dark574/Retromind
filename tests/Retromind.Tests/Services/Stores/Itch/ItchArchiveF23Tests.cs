using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed partial class ItchArchiveStoreTests
{
    [Fact]
    public async Task F23_ArchiveVersionEditingRetainsOriginalEvidenceAndIndependentGeneration()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var firstFile = CreateZip(root.CreateDirectory("first"), "first", "dwarf_fortress_53_18_linux.zip");
        var secondFile = CreateZip(root.CreateDirectory("second"), "second", "dwarf_fortress_53_17_linux.zip");
        var first = Order(ImportPlan(root, target, firstFile));
        first = first with { Itch = first.Itch! with { Archive = first.Itch.Archive! with { Title = "Dwarf Fortress", ManualVersion = "53.18" } } };
        var second = Order(ImportPlan(root, target, secondFile));
        second = second with { Itch = second.Itch! with { Archive = second.Itch.Archive! with { Title = "Dwarf Fortress", ManualVersion = "53.17" } } };
        var published = await ImportAsync(store, root, first, settings);
        await ImportAsync(store, root, second, settings);
        var selected = store.List(settings).Single(entry => entry.Receipt.Generation == first.Id);
        var path = root.GetPath("archive", selected.Receipt.PackagePath);
        Assert.Equal("Games/Dwarf Fortress/Linux/53.18/dwarf_fortress_53_18_linux.zip", selected.Receipt.PackagePath);
        var stamp = LinuxFileSystemHelper.ReadEntryIdentity(path);
        var source = selected.Source;
        store.SetVersion(settings, selected, " Weihnachten 🎄 ");
        store.SetAssociation(settings, selected, new(2, 99), false);
        store = new(root.RootPath);
        var changed = store.List(settings).Single(entry => entry.Receipt.Generation == first.Id);
        Assert.Equal("Weihnachten 🎄", changed.DisplayVersion);
        Assert.Equal("1.3", changed.ProviderVersion);
        Assert.Equal(99, changed.Association.UploadId);
        Assert.Equal(published.Receipt, changed.Receipt);
        Assert.Equal("53.18", source.DisplayVersion);
        Assert.Equal("53.17", store.List(settings).Single(entry => entry.Receipt.Generation == second.Id).DisplayVersion);
        Assert.Equal(stamp, LinuxFileSystemHelper.ReadEntryIdentity(path));
        Assert.Throws<ItchException>(() => store.SetVersion(settings, selected, "stale"));
        store.SetVersion(settings, changed, "  ");
        changed = new ItchArchiveStore(root.RootPath).List(settings).Single(entry => entry.Receipt.Generation == first.Id);
        Assert.Null(changed.ManualVersion);
        Assert.Equal("1.3", changed.DisplayVersion);
        Assert.Equal("1.3", new ItchArchivePackageRow(changed).Version);
        Assert.Equal(published.Receipt, changed.Receipt);
        Assert.Throws<ArgumentException>(() => store.SetVersion(settings, changed, "invalid\u0001version"));
    }

    [Fact]
    public async Task F23_RegularDuplicateUsesOriginalGenerationAndSeparateProviderObservation()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var first = Order(Plan(target, 501));
        var firstWork = Work(root, "first");
        var original = CreateZip(firstWork.Path, "same content");
        var content = File.ReadAllBytes(original);
        var published = await Publish(first, firstWork);
        store.SetVersion(settings, Assert.Single(store.List(settings)), "Special Edition");
        var second = Order(Plan(target, 502));
        second = second with { Itch = second.Itch! with { Archive = second.Itch.Archive! with { Offer = second.Itch.Archive.Offer with { Version = "2.5" } } } };
        var secondWork = Work(root, "second");
        File.WriteAllBytes(Path.Combine(secondWork.Path, "package"), content);
        var reused = await Publish(second, secondWork);
        Assert.Equal(published.Receipt, reused.Receipt);
        Assert.Equal("Special Edition", reused.ManualVersion);
        Assert.Equal("1.3", reused.Receipt.Evidence.Offer.Version);
        var manifest = store.Browse(settings);
        Assert.Single(manifest.Packages);
        Assert.Equal(502, manifest.Observations![published.Receipt.Generation].BuildId);
        Assert.Equal("2.5", manifest.Observations[published.Receipt.Generation].Evidence.Offer.Version);
        Assert.True(File.Exists(Path.Combine(secondWork.Path, "package")));
        store = new(root.RootPath);
        var proof = new ItchLocalPackage(published.Receipt.Length, published.Receipt.Sha256, ArchiveGeneration: published.Receipt.Generation);
        Assert.Equal(published.Receipt, (await store.RecoverAsync(second, settings, default, publishedProof: proof))!.Receipt);
        var other = Order(Plan(target, 502)) with { StoreGameId = "3" };
        var otherWork = Work(root, "other");
        File.WriteAllBytes(Path.Combine(otherWork.Path, "package"), content);
        var separate = await Publish(other, otherWork);
        Assert.NotEqual(published.Receipt.Generation, separate.Receipt.Generation);
        Assert.Contains("Readable Game (2)", separate.Receipt.PackagePath);
        var onDisk = root.GetPath("archive", published.Receipt.PackagePath);
        var changed = content.ToArray();
        changed[30] ^= 0x80;
        File.WriteAllBytes(onDisk, changed);
        Assert.False(store.List(settings).Single(entry => entry.Receipt.Generation == first.Id).Available);
        var thirdWork = Work(root, "third");
        File.WriteAllBytes(Path.Combine(thirdWork.Path, "package"), content);
        var replacement = await Publish(Order(Plan(target, 503)), thirdWork);
        Assert.NotEqual(first.Id, replacement.Receipt.Generation);
        Assert.Equal(changed, File.ReadAllBytes(onDisk));
        Assert.Equal(3, store.Browse(settings).Packages.Length);
        var variantWork = Work(root, "variant");
        File.WriteAllBytes(Path.Combine(variantWork.Path, "package"), content);
        var variantPlan = Plan(target, 503) with { UploadId = 18 };
        var variant = await Publish(Order(variantPlan), variantWork);
        Assert.NotEqual(replacement.Receipt.Generation, variant.Receipt.Generation);
        Assert.Contains("1.3 (", variant.Receipt.PackagePath);
        var windowsWork = Work(root, "windows");
        File.WriteAllBytes(Path.Combine(windowsWork.Path, "package"), content);
        var windows = await Publish(Order(variantPlan) with { Platform = "windows" }, windowsWork);
        Assert.Contains("/Windows/", windows.Receipt.PackagePath);
        Assert.Equal(5, store.Browse(settings).Packages.Length);

        async Task<ItchArchiveStore.Published> Publish(DownloadJob job, Retromind.Services.Stores.StoreDirectoryDeletionHelper.DirectoryIdentity work)
        {
            using var input = ItchPackageFile.Open(work, "package");
            return await store.PublishAsync(job, input, await input.HashAsync(null, null, default), settings, default);
        }
    }

    [Fact]
    public async Task F23_LegacyManualVersionResetRemainsClearedAfterRestart()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var file = CreateZip(root.CreateDirectory("archive/manual"), "legacy", "old.zip");
        var plan = ImportPlan(root, target, file) with { UploadId = null };
        plan = plan with { Archive = plan.Archive! with { Association = new(null), ManualVersion = "Old custom label" } };
        var product = Guid.NewGuid().ToString("N");
        await ImportAsync(store, root, Order(plan) with { StoreGameId = product }, settings);
        var manifest = store.Browse(settings);
        File.WriteAllText(root.GetPath("archive", ItchArchiveStore.ManifestName), JsonSerializer.Serialize(manifest with { Version = 5 }));
        var selected = Assert.Single(store.List(settings));
        Assert.Equal("Old custom label", selected.DisplayVersion);
        store.SetVersion(settings, selected, null);
        Assert.Equal("1.3", Assert.Single(new ItchArchiveStore(root.RootPath).List(settings)).DisplayVersion);
        Assert.Equal(manifest.Packages[0], Assert.Single(store.Browse(settings).Packages));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task F23_ReservedPathSurvivesInterruptedPublicationAndForeignFolders()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var foreign = root.CreateDirectory("archive/Games/Readable Game");
        File.WriteAllText(Path.Combine(foreign, "keep.txt"), "foreign");
        var first = Order(Plan(target));
        var work = Work(root, "first");
        CreateZip(work.Path, "interrupted");
        using (var input = ItchPackageFile.Open(work, "package"))
        {
            var digest = await input.HashAsync(null, null, default);
            await Assert.ThrowsAsync<IOException>(() => store.PublishAsync(first, input, digest, settings, default,
                beforePublish: () => throw new IOException("interrupted")));
        }
        var second = Order(Plan(target));
        var secondWork = Work(root, "second");
        CreateZip(secondWork.Path, "next");
        using (var input = ItchPackageFile.Open(secondWork, "package"))
            await store.PublishAsync(second, input, await input.HashAsync(null, null, default), settings, default);
        var recovered = await new ItchArchiveStore(root.RootPath).RecoverAsync(first, settings, default);
        Assert.NotNull(recovered);
        Assert.Equal("Games/Readable Game (2)/Linux/1.3/game.zip", recovered.Receipt.PackagePath);
        Assert.Equal(2, store.Browse(settings).Packages.Length);
        Assert.Equal("foreign", File.ReadAllText(Path.Combine(foreign, "keep.txt")));
    }

    [Fact]
    public async Task F23_LongUnicodeNamesAndLegacyPathsCanCoexistWithNewGenerations()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var firstFile = CreateZip(root.CreateDirectory("first"), "first", "old.zip");
        var first = await ImportAsync(store, root, Order(ImportPlan(root, target, firstFile)), settings);
        var originalManifest = store.Browse(settings);
        var legacy = first.Receipt with { ReadablePath = false,
            PackagePath = ItchArchiveMetadata.PackagePath(first.Receipt.Title, first.Receipt.ProductKey, first.Receipt.Generation, first.Receipt.Format) };
        var oldPath = root.GetPath("archive", legacy.PackagePath);
        var oldParent = Path.GetDirectoryName(oldPath)!;
        Directory.CreateDirectory(oldParent);
        File.Move(root.GetPath("archive", first.Receipt.PackagePath), oldPath);
        Directory.Delete(root.GetPath("archive", "Games", "Readable Game"), recursive: true);
        File.WriteAllText(Path.Combine(oldParent, "receipt.json"), JsonSerializer.Serialize(legacy));
        using (var handle = new LinuxFileSystemHelper.DirectoryHandle(oldParent, LinuxFileSystemHelper.ReadEntryIdentity(oldParent)!.Value))
        {
            var bindings = new Dictionary<Guid, ItchArchiveFileBinding>
            {
                [legacy.Generation] = new(handle.ObserveFile(Path.GetFileName(oldPath))!.Value, handle.Identity)
            };
            File.WriteAllText(root.GetPath("archive", ItchArchiveStore.ManifestName), JsonSerializer.Serialize(originalManifest with
                { Version = 5, Packages = [legacy], FileBindings = bindings }));
        }
        var longName = new string('界', 78) + ".ZIP";
        var newSource = CreateZip(root.CreateDirectory("next"), "new", longName);
        var package = await ImportAsync(store, root, Order(ImportPlan(root, target, newSource)), settings);
        Assert.True(package.Receipt.ReadablePath);
        Assert.StartsWith("Games/Readable Game/Linux/1.3/", package.Receipt.PackagePath);
        var name = Path.GetFileName(package.Receipt.PackagePath);
        Assert.EndsWith(".ZIP", name);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 180, 240);
        Assert.Contains("界", name);
        Assert.True(File.Exists(oldPath));
        Assert.Contains(legacy, store.Browse(settings).Packages);
        Assert.Equal(2, store.List(settings).Length);
    }

    [Fact]
    public async Task F23_ReplacedReservedParentCannotReceiveThePackage()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var external = root.CreateDirectory("foreign");
        var games = root.CreateDirectory("archive/Games");
        Directory.CreateSymbolicLink(Path.Combine(games, "Readable Game"), external);
        var job = Order(Plan(target));
        var work = Work(root, "source");
        CreateZip(work.Path, "payload");
        var parent = root.GetPath("archive/Games/Readable Game (2)/Linux");
        using (var input = ItchPackageFile.Open(work, "package"))
        {
            var digest = await input.HashAsync(null, null, default);
            await Assert.ThrowsAsync<IOException>(() => store.PublishAsync(job, input, digest, settings, default, beforePublish: () =>
            {
                Directory.Move(parent, parent + "-original");
                Directory.CreateDirectory(parent);
                File.WriteAllText(Path.Combine(parent, "foreign.txt"), "keep");
            }));
        }
        Assert.Empty(store.Browse(settings).Packages);
        Assert.Empty(Directory.GetFileSystemEntries(external));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(parent, "foreign.txt")));
        Directory.Move(parent, parent + "-foreign");
        Directory.Move(parent + "-original", parent);
        Assert.NotNull(await store.RecoverAsync(job, settings, default));
        Assert.Single(store.Browse(settings).Packages);
    }

    [Fact]
    public async Task F23_SupportsNewCountLimitAndRejectsAdditionalPublicationWithoutReplacingManifest()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var packages = Enumerable.Range(1, ItchArchiveStore.MaxPackages).Select(i =>
        {
            var generation = Guid.NewGuid();
            var title = "Synthetic " + i;
            return new ItchArchiveReceipt(generation, i, title, 17, null, "linux",
                ItchArchiveMetadata.PackagePath(title, i, generation, ItchArchiveFormat.Zip), ItchArchiveFormat.Zip,
                100, new string('A', 64), ItchArchiveOrigin.Classic, new(new("game.zip", null, null, "1.0", null), null), DateTimeOffset.UtcNow);
        }).ToArray();
        var manifest = new ItchArchiveManifest(ItchArchiveStore.ManifestVersion, target.Id, packages);
        var path = root.GetPath("archive", ItchArchiveStore.ManifestName);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest));
        Assert.Equal(ItchArchiveStore.MaxPackages, store.Browse(settings).Packages.Length);
        var entry = Assert.Single(store.List(settings, 1));
        store.SetVersion(settings, entry, "Long-lived version");
        Assert.Equal("Long-lived version", Assert.Single(new ItchArchiveStore(root.RootPath).List(settings, 1)).DisplayVersion);
        var before = File.ReadAllBytes(path);
        var work = Work(root, "new");
        CreateZip(work.Path, "overflow");
        using var input = ItchPackageFile.Open(work, "package");
        var digest = await input.HashAsync(null, null, default);
        await Assert.ThrowsAsync<ItchException>(() => store.PublishAsync(Order(Plan(target)), input, digest, settings, default));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.True(File.Exists(Path.Combine(work.Path, "package")));
        var extra = Guid.NewGuid();
        var extraReceipt = packages[0] with { Generation = extra,
            PackagePath = ItchArchiveMetadata.PackagePath(packages[0].Title, packages[0].ProductKey, extra, ItchArchiveFormat.Zip) };
        File.WriteAllText(path, JsonSerializer.Serialize(manifest with { Packages = [.. packages, extraReceipt] }));
        Assert.Throws<ItchException>(() => store.Browse(settings));
    }
    [Fact]
    public void F23_SerializedUtf8CapacityRejectsOversizeEditsWithoutChangingTheExistingManifest()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var longLabel = new string('界', 200);
        var packages = new List<ItchArchiveReceipt>();
        var manifest = new ItchArchiveManifest(ItchArchiveStore.ManifestVersion, target.Id, []);
        long length = JsonSerializer.SerializeToUtf8Bytes(manifest).Length;
        for (var i = 1; i < ItchArchiveStore.MaxPackages; i++)
        {
            var generation = Guid.NewGuid();
            var title = longLabel;
            var next = new ItchArchiveReceipt(generation, i, title, 17, null, "linux",
                ItchArchiveMetadata.PackagePath(title, i, generation, ItchArchiveFormat.Zip), ItchArchiveFormat.Zip, 100,
                new string('A', 64), ItchArchiveOrigin.Classic, new(new(longLabel, longLabel, longLabel, longLabel, null), null), DateTimeOffset.UtcNow);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next).Length + (i == 1 ? 0 : 1);
            if (length + bytes > ItchArchiveStore.MaxManifestBytes - 80) break;
            packages.Add(next);
            length += bytes;
        }
        var overrides = new Dictionary<Guid, string?>();
        var remaining = ItchArchiveStore.MaxManifestBytes - length - 40;
        foreach (var receipt in packages.Skip(1))
        {
            // Fill the small remaining budget with valid labels, leaving room below the limit.
            if (remaining < 1000) break;
            var label = new string('界', (int)Math.Min(200, (remaining - 100) / 6));
            overrides.Add(receipt.Generation, label);
            remaining -= JsonSerializer.SerializeToUtf8Bytes(new Dictionary<Guid, string?> { [receipt.Generation] = label }).Length;
        }
        manifest = manifest with { Packages = [.. packages], VersionOverrides = overrides.Count == 0 ? null : overrides };
        var bytesBefore = JsonSerializer.SerializeToUtf8Bytes(manifest);
        Assert.InRange(bytesBefore.LongLength, ItchArchiveStore.MaxManifestBytes - 1300, ItchArchiveStore.MaxManifestBytes);
        var path = root.GetPath("archive", ItchArchiveStore.ManifestName);
        File.WriteAllBytes(path, bytesBefore);
        var selected = Assert.Single(store.List(settings, 1));
        Assert.Equal(ItchFailure.ArchiveCapacity, Assert.Throws<ItchException>(() => store.SetVersion(settings, selected, longLabel)).Failure);
        Assert.Equal(bytesBefore, File.ReadAllBytes(path));
        Assert.Equal(packages.Count, store.Browse(settings).Packages.Length);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write))
            stream.Write(Enumerable.Repeat((byte)' ', (int)(ItchArchiveStore.MaxManifestBytes - bytesBefore.LongLength)).ToArray());
        Assert.Equal(packages.Count, store.Browse(settings).Packages.Length);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write)) stream.WriteByte((byte)' ');
        Assert.Throws<ItchException>(() => store.Browse(settings));
    }

}
