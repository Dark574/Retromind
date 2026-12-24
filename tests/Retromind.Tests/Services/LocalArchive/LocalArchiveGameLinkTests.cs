using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task GameLinksKeepLocalPackageIdentityAndMultipartProofsIndependent()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var gog = Guid.NewGuid();
        var arcanum = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog, gog, "1207658694", "Arcanum")!;
        var spellforce = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog, gog, "1207658695", "SpellForce")!;
        var openXcom = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, "x-com", "X-COM")!;
        var closeCombatPath = LocalGameInstallerTests.MakePe(root, "Archive/Close Combat/setup_close_combat_2.0.0.1.exe");
        var closeCombat = await store.ImportAsync(Request(await store.InspectAsync(closeCombatPath)) with
        {
            Title = "Close Combat I", Name = "Complete game", OriginHint = "Bonus from GOG / Close Combat II"
        });
        var independent = await AddAsync(store, Native(root, "Archive/Indie/setup.sh"), "Independent");
        var arcanumPath = LocalGameInstallerTests.MakePe(root, "Archive/Arcanum/community-patch.exe");
        var patch = await store.ImportAsync(Request(await store.InspectAsync(arcanumPath)) with
        {
            Title = "Arcanum Community Patch", Type = LocalArchivePackageType.Patch, GameLink = arcanum
        });
        var spellPath = LocalGameInstallerTests.MakePe(root, "Archive/SpellForce/setup_patch.exe");
        var part1 = root.CreateFile("Archive/SpellForce/setup_patch-1.bin", "first part");
        var part2 = root.CreateFile("Archive/SpellForce/setup_patch-2.bin", "second part");
        var multipart = await store.ImportAsync(Request(await store.InspectAsync(spellPath)) with
        {
            Title = "SpellForce extra patch", Type = LocalArchivePackageType.Patch, GameLink = spellforce
        });
        Assert.Equal(3, multipart.FilesHashed);
        var xcom = await store.ImportAsync(Request(await store.InspectAsync(Native(root, "Archive/OpenXcom/install.sh"))) with
        {
            Title = "OpenXcom", Type = LocalArchivePackageType.Other, GameLink = openXcom
        });
        var secondPatch = await store.ImportAsync(Request(await store.InspectAsync(Native(root, "Archive/Arcanum/extra.sh"))) with
        {
            Title = "Arcanum expansion", Type = LocalArchivePackageType.Expansion, GameLink = arcanum
        });
        var initial = (await Existing(root).CatalogAsync())!;
        LocalArchivePackage Package(LocalArchiveCatalog catalog, LocalArchiveImportResult result) =>
            catalog.Index.Products[result.Product].Packages.Single(p => p.Id == result.Package);

        Assert.Null(Package(initial, independent).GameLink);
        Assert.Null(Package(initial, closeCombat).GameLink);
        Assert.Equal(LocalArchivePackageType.MainGame, Package(initial, closeCombat).Type);
        Assert.Contains("Close Combat II", Package(initial, closeCombat).OriginHint);
        Assert.Equal(arcanum, Package(initial, patch).GameLink);
        Assert.Equal(arcanum, Package(initial, secondPatch).GameLink);
        Assert.Equal(spellforce, Package(initial, multipart).GameLink);
        Assert.Equal(openXcom, Package(initial, xcom).GameLink);
        Assert.Equal(2, Package(initial, multipart).Companions.Length);
        Assert.Equal(8, initial.Manifest.Files.Length);
        var originalStamps = new[] { spellPath, part1, part2 }.Select(LinuxFileSystemHelper.ReadEntryIdentity).ToArray();
        var key = new LocalArchivePackageKey(initial.Manifest.Archive, multipart.Product, multipart.Package);
        var before = await store.PrepareInstallAsync(key, static source => source, default, additional: true);
        var itch = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Itch, Guid.NewGuid(), "18", "SpellForce")!;
        // Association and origin are metadata only. An already prepared source remains valid.
        var edited = await store.EditAsync(Edit(initial, multipart.Product, multipart.Package) with
        {
            GameLink = itch, OriginHint = "Community revision"
        }, _ => true);
        Assert.Equal(itch, Package(edited.Catalog, multipart).GameLink);
        var after = await store.PrepareInstallAsync(key, static source => source, default, additional: true);
        Assert.Equal(before.Package, after.Package);
        Assert.Equal(itch, after.GameLink);
        Assert.Equal(initial.Manifest.Files, edited.Catalog.Manifest.Files);
        Assert.Equal(originalStamps, new[] { spellPath, part1, part2 }.Select(LinuxFileSystemHelper.ReadEntryIdentity));
        var cleared = await store.EditAsync(Edit(edited.Catalog, multipart.Product, multipart.Package) with { GameLink = null }, _ => true);
        Assert.Null(Package(cleared.Catalog, multipart).GameLink);
        Assert.Equal("Community revision", Package(cleared.Catalog, multipart).OriginHint);
        Assert.Equal(arcanum, Package(cleared.Catalog, patch).GameLink);
        Assert.Equal(initial.Manifest.Files, cleared.Catalog.Manifest.Files);
        Assert.Equal(before.Package, (await store.PrepareInstallAsync(key, static source => source, default, additional: true)).Package);
        Assert.Contains(arcanum.Key.Id, string.Join("\n", await Probe(root, store.ArchiveFolder, "read-links")));
        Assert.All(new[] { closeCombatPath, arcanumPath, spellPath, part1, part2 }, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task RemovingOrRenamingALocalTargetKeepsTheLinkedPackageAndItsProofs()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var target = await AddAsync(store, Native(root, "Archive/Main/setup.sh"), "Target game");
        var initial = (await store.CatalogAsync())!;
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Local, initial.Manifest.Archive,
            target.Product.ToString("N"), "Target game")!;
        var patchPath = Native(root, "Archive/Patches/patch.sh");
        var patch = await store.ImportAsync(Request(await store.InspectAsync(patchPath)) with
        { Title = "Independent patch", Type = LocalArchivePackageType.Patch, GameLink = link });
        var before = (await store.CatalogAsync())!;
        var renamed = await store.EditAsync(Edit(before, target.Product, target.Package) with { Title = "Renamed target" }, _ => false);
        var choices = LocalArchiveGameChoices.Local(renamed.Catalog.Manifest).ToDictionary(choice => choice.Link.Key);
        Assert.Contains("Renamed target", LocalArchiveGameChoices.Describe(link, choices));
        var key = Key(renamed.Catalog, patch);
        var proof = renamed.Catalog.Index.Files["Patches/patch.sh"];
        var source = await store.PrepareInstallAsync(key, static x => x, default, additional: true);
        await using var q = new RemovalQueue(root.RootPath, new());
        await Remove(store, q, target);
        var after = (await Existing(root).CatalogAsync())!;
        Assert.DoesNotContain(target.Product, after.Index.Products.Keys);
        Assert.Equal(link, Assert.Single(after.Index.Products[patch.Product].Packages).GameLink);
        Assert.Equal(proof, after.Index.Files["Patches/patch.sh"]);
        Assert.True(File.Exists(patchPath));
        Assert.Contains(LocalArchiveStrings.Get("LinkUnavailable"), LocalArchiveGameChoices.Describe(link,
            LocalArchiveGameChoices.Local(after.Manifest).ToDictionary(choice => choice.Link.Key)));
        Assert.Equal(source.Package, (await store.PrepareInstallAsync(key, static x => x, default, additional: true)).Package);
    }

    [Fact]
    public async Task PendingVersionThreeRemovalCanFinishWithTheNewManifestWriter()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var path = Native(root, "Archive/old.sh");
        var added = await AddAsync(store, path);
        var manifest = (await store.BrowseAsync())! with { Version = LocalArchiveManifest.PreviousVersion };
        File.WriteAllText(ManifestPath(store), JsonSerializer.Serialize(manifest, LocalArchiveManifest.Json));
        var catalog = (await store.CatalogAsync())!;
        await using var q = new RemovalQueue(root.RootPath, new());
        var key = Key(catalog, added);
        var plan = await store.PrepareRemovalAsync(catalog, key, q.Manager);
        Assert.True(plan.CanPlan);

        // Recreate a journal published by the preceding manifest writer, using the
        // unchanged journal format and the original V3 file observation.
        using (var directory = new LinuxFileSystemHelper.DirectoryHandle(store.ArchiveFolder,
            LinuxFileSystemHelper.ReadEntryIdentity(store.ArchiveFolder)!.Value))
        using (var metadata = directory.OpenChildDirectory(LocalArchiveManifest.MetadataDirectory,
            directory.ReadEntry(LocalArchiveManifest.MetadataDirectory, out _)!.Value))
        using (var session = new ArchiveManifestRemovalSession(directory))
        {
            var journal = new ArchiveManifestJournal(metadata, LocalArchiveManifest.Json);
            journal.Read(directory, DownloadStore.Local, catalog.Manifest.Archive, catalog.Stamp!.Value, null);
            Assert.Throws<IOException>(() => session.Execute(plan, null, progress =>
            {
                journal.Save(progress, () => { });
                throw new IOException("Simulated interruption after publishing the V3 removal journal");
            }, _ => throw new InvalidOperationException("Unexpected completion"), () => { }, (_, _) => { }));
        }
        var pending = (await store.CatalogAsync())!;
        Assert.Equal(LocalArchiveManifest.PreviousVersion, pending.Manifest.Version);
        Assert.NotNull(pending.Manifest.Removal);
        Assert.True(File.Exists(path));
        await Remove(Existing(root), q, added);
        Assert.False(File.Exists(path));
        var result = (await store.CatalogAsync())!;
        Assert.Equal(LocalArchiveManifest.CurrentVersion, result.Manifest.Version);
        Assert.Null(result.Manifest.Removal);
        Assert.Empty(result.Manifest.Products);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("42", true)]
    [InlineData("{\"kind\":\"gog\",\"id\":\"123\"}", true)]
    [InlineData("{\"kind\":\"library\",\"id\":8}", true)]
    [InlineData("{\"kind\":\"\",\"id\":\"id\"}", true)]
    [InlineData("{\"kind\":\"other\",\"id\":\"id\"}", true)]
    [InlineData("{\"kind\":\"Gog, Itch\",\"archive\":\"11111111-1111-1111-1111-111111111111\",\"id\":\"11111111111111111111111111111111\"}", true)]
    public async Task HistoricOrDamagedGameLinksKeepThePackageUsable(string value, bool invalid)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var added = await AddAsync(store, Native(root, "Archive/game.sh"));
        var path = ManifestPath(store);
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document["version"] = LocalArchiveManifest.PreviousVersion;
        document["products"]![0]!["packages"]![0]!["gameLink"] = JsonNode.Parse(value);
        File.WriteAllText(path, document.ToJsonString());
        var reopened = (await Existing(root).CatalogAsync())!;
        var package = reopened.Index.Products[added.Product].Packages.Single();
        Assert.Equal(invalid, package.GameLink is { IsValid: false });
        var original = reopened.Manifest.Files;
        var source = await store.PrepareInstallAsync(new(reopened.Manifest.Archive, added.Product, added.Package), static x => x, default);
        Assert.Equal(added.Package, source.Package.Key.Package);
        var edited = await store.EditAsync(Edit(reopened, added.Product, added.Package) with { GameLink = null }, _ => true);
        Assert.Equal(invalid ? LocalArchiveManifest.CurrentVersion : LocalArchiveManifest.PreviousVersion, edited.Catalog.Manifest.Version);
        if (!invalid) Assert.Equal(reopened.Stamp, edited.Catalog.Stamp);
        Assert.Null(edited.Catalog.Index.Products[added.Product].Packages.Single().GameLink);
        Assert.Equal(original, edited.Catalog.Manifest.Files);
    }

    [Fact]
    public async Task LibraryChoicesSurviveRenameDisambiguateAndDoNotSaveCancelledEdits()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var added = await AddAsync(store, Native(root, "Archive/patch.sh"), type: LocalArchivePackageType.Patch);
        var catalog = (await store.CatalogAsync())!;
        var node = new MediaNode("PC games");
        var second = new MediaNode("Other games");
        var item = new MediaItem { Id = "stable-id", Title = "Same game" };
        var other = new MediaItem { Id = "another-id", Title = "Same game" };
        node.Items.Add(item);
        second.Items.Add(other);
        var choices = LocalArchiveGameChoices.Library([node, second], new AppSettings());
        Assert.Equal(2, choices.Length);
        Assert.Equal(2, choices.Select(choice => choice.Details).Distinct().Count());
        other.IsProtected = true;
        Assert.Equal(item.Id, Assert.Single(LocalArchiveGameChoices.Library([node, second], new AppSettings
        {
            ParentalLockPasswordEncrypted = "fixture", ParentalLockUnlocked = false
        })).Link.Key.Id);
        second.Items.Add(new MediaItem { Id = item.Id, Title = "Duplicate identity" });
        Assert.DoesNotContain(LocalArchiveGameChoices.Library([node, second], new AppSettings()),
            choice => choice.Link.Key.Id == item.Id);
        second.Items.RemoveAt(second.Items.Count - 1);
        var link = choices.Single(choice => choice.Link.Key.Id == item.Id).Link;
        var picker = new LocalArchiveGamePickerViewModel(choices, null);
        Assert.False(picker.CanConfirm);
        picker.Search = "PC games";
        Assert.Single(picker.Rows);
        picker.Selected = picker.Rows[0];
        Assert.True(picker.CanConfirm);
        picker.Search = "not found";
        Assert.True(picker.IsEmpty);
        Assert.False(picker.CanConfirm);
        picker.Search = "";
        Assert.Equal(2, picker.Rows.Count);
        var edit = Edit(catalog, added.Product, added.Package);
        var bytes = File.ReadAllBytes(ManifestPath(store));
        var form = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), edit, catalog, _ => true, _ => choices,
            (_, _) => Task.FromResult<LocalArchiveGameChoice?>(null));
        await form.ChooseGame.ExecuteAsync(null);
        Assert.Null(form.GameLink);
        Assert.Equal(bytes, File.ReadAllBytes(ManifestPath(store)));
        var changed = await store.EditAsync(edit with { GameLink = link }, _ => true);
        item.Title = "Renamed";
        var renamed = LocalArchiveGameChoices.Library([node, second], new AppSettings()).ToDictionary(choice => choice.Link.Key);
        Assert.Contains("Renamed", LocalArchiveGameChoices.Describe(link, renamed));
        Assert.Equal(link.Key, renamed[link.Key].Link.Key);
        node.Items.Clear();
        var removed = LocalArchiveGameChoices.Library([node, second], new AppSettings()).ToDictionary(choice => choice.Link.Key);
        Assert.Contains(LocalArchiveStrings.Get("LinkUnavailable"), LocalArchiveGameChoices.Describe(link, removed));
        Assert.Equal(link, changed.Catalog.Index.Products[added.Product].Packages.Single().GameLink);
        Assert.True(File.Exists(root.GetPath("Archive/patch.sh")));
    }

    [Fact]
    public async Task AdditionalPackagePreferenceUsesExplicitIdentityAndRetainsOtherChoices()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var game = new MediaItem { Id = "game-one", Title = "Same name" };
        var second = new MediaItem { Id = "game-two", Title = "Same name" };
        var gog = Guid.NewGuid();
        foreach (var item in new[] { game, second })
        {
            item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
            item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        }
        var settings = new DownloadSettings { GogArchiveIdentity = $"v1:{gog:N}:-1" };
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog, gog, "123", "Same name")!;
        var patch = await store.ImportAsync(Request(await store.InspectAsync(Native(root, "Archive/patch.sh"))) with
        { GameLink = link, Type = LocalArchivePackageType.Patch });
        var unlinked = await AddAsync(store, Native(root, "Archive/other.sh"), type: LocalArchivePackageType.Patch);
        var catalog = (await store.CatalogAsync())!;
        var a = LocalArchiveGameChoices.InstallationKeys(game, settings, catalog.Manifest.Archive);
        var b = LocalArchiveGameChoices.InstallationKeys(second, settings, catalog.Manifest.Archive);
        Assert.Contains(link.Key, a);
        Assert.Contains(link.Key, b);
        Assert.DoesNotContain(new LocalArchiveGameKey(LocalArchiveGameKind.Library, null, game.Id), b);
        using var picker = new LocalAdditionalPackagePickerViewModel(store, catalog, game.Title, LocalInstallPlatform.Linux, null, a);
        Assert.Equal(patch.Package, Assert.Single(picker.Rows).Key.Package);
        picker.AllPackages = true;
        Assert.Equal(2, picker.Rows.Count);
        Assert.Contains(picker.Rows, row => row.Key.Package == unlinked.Package);
        var changedArchive = settings with { GogArchiveIdentity = $"v1:{Guid.NewGuid():N}:-1" };
        Assert.DoesNotContain(link.Key, LocalArchiveGameChoices.InstallationKeys(game, changedArchive, catalog.Manifest.Archive));
    }
}
