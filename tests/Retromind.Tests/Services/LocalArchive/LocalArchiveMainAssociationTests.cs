using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.LocalArchive;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Fact]
    public async Task F28J03_ImportsAndReassignsOnlyTheChosenMainPackageAcrossReopen()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var firstFile = Native(root, "Archive/first/setup.sh");
        var secondFile = Native(root, "Archive/second/setup.sh");
        var variantFile = Native(root, "Archive/variant/setup.sh");
        var independentFile = Native(root, "Archive/independent/setup.sh");
        var originals = new[] { firstFile, secondFile, variantFile, independentFile }.Select(LinuxFileSystemHelper.ReadEntryIdentity).ToArray();
        var one = new MediaItem("Same title") { Id = "installed-one", LauncherPath = "/test/one" };
        var two = new MediaItem("Same title") { Id = "installed-two", LauncherPath = "/test/two" };
        var library = new MediaNode("Test library") { Items = [one, two] };
        var choices = LocalArchiveGameChoices.Library([library], new());
        Assert.Equal(2, choices.Length);
        var firstLink = Assert.Single(choices, choice => choice.Link.Key.Id == one.Id);
        var secondLink = Assert.Single(choices, choice => choice.Link.Key.Id == two.Id);
        var form = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), gameChoices: _ => choices, chooseGame: (_, _) => Task.FromResult<LocalArchiveGameChoice?>(firstLink));
        await form.Refresh.ExecuteAsync(null);
        await form.PrefillAsync([firstFile]);
        Assert.True(form.ShowGamePicker);
        await form.ChooseGame.ExecuteAsync(null);
        await form.Import.ExecuteAsync(null);
        var first = Assert.Single(form.ImportedResults);

        var second = await AddAsync(store, secondFile, "Same title");
        var variant = await AddAsync(store, variantFile, "Same title");
        var independent = await AddAsync(store, independentFile, "Same title");
        var catalog = (await Existing(root).CatalogAsync())!;
        var edit = Edit(catalog, second.Product, second.Package);
        var secondForm = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), edit, catalog, _ => false, _ => choices,
            (_, _) => Task.FromResult<LocalArchiveGameChoice?>(secondLink));
        Assert.True(secondForm.ShowGamePicker);
        await secondForm.ChooseGame.ExecuteAsync(null);
        await secondForm.Import.ExecuteAsync(null);
        Assert.Equal(second.Product, secondForm.SavedEdit?.Product);

        var reopened = (await Existing(root).CatalogAsync())!;
        var variantEdit = Link(reopened, variant, firstLink.Link);
        var merged = await store.EditAsync(variantEdit, _ => false);
        Assert.Equal(first.Product, merged.Product);
        Assert.DoesNotContain(variant.Product, merged.Catalog.Index.Products.Keys);
        Assert.Equal(2, merged.Catalog.Index.Products[first.Product].Packages.Length);

        var reloaded = (await Existing(root).CatalogAsync())!;
        var stillSecond = Edit(reloaded, second.Product, second.Package);
        Assert.Equal(secondLink.Link, stillSecond.GameLink);
        Assert.Null(Edit(reloaded, independent.Product, independent.Package).GameLink);
        var rebound = await store.EditAsync(Link(reloaded, second, firstLink.Link), _ => false);
        Assert.Equal(first.Product, rebound.Product);
        Assert.Equal(firstLink.Link, Edit(rebound.Catalog, first.Product, second.Package).GameLink);
        var released = await store.EditAsync(Link(rebound.Catalog, second with { Product = rebound.Product }, null), _ => false);
        Assert.Null(Edit(released.Catalog, first.Product, second.Package).GameLink);
        Assert.Equal(firstLink.Link, Edit(released.Catalog, first.Product, first.Package).GameLink);
        Assert.Equal("/test/one", one.LauncherPath);
        Assert.Equal("/test/two", two.LauncherPath);
        Assert.Equal(originals, new[] { firstFile, secondFile, variantFile, independentFile }.Select(LinuxFileSystemHelper.ReadEntryIdentity));
    }

    [Fact]
    public async Task F28J03_MovingOneInstallerKeepsOtherVariantsAndRequiresAChoiceBetweenMatchingGroups()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var source = await AddAsync(store, Native(root, "Archive/source/setup.sh"), "Equal titles");
        var firstTarget = await AddAsync(store, Native(root, "Archive/first-target/setup.sh"), "Equal titles");
        var secondTarget = await AddAsync(store, Native(root, "Archive/second-target/setup.sh"), "Equal titles");
        var extra = await store.ImportAsync(new(await store.InspectAsync(Native(root, "Archive/source/extra.sh")), [],
            source.Product, "Equal titles", LocalArchivePackageType.MainGame, "Another version", "2", null, true));

        var selected = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, "stable-linked-game")!;
        var catalog = (await store.CatalogAsync())!;
        await store.EditAsync(Link(catalog, firstTarget, selected), _ => false);
        catalog = (await store.CatalogAsync())!;
        // Model a previously registered independent group that now links to the same game.
        await store.EditAsync(Edit(catalog, secondTarget.Product, secondTarget.Package) with { GameLink = selected }, _ => false);
        catalog = (await store.CatalogAsync())!;
        var pending = Link(catalog, source, selected);
        Assert.True(pending.MainChoice!.Preview.Conflict);
        var rejected = await Assert.ThrowsAsync<LocalArchiveException>(() => store.EditAsync(pending, _ => false));
        Assert.Equal(LocalArchiveFailure.AssignmentChanged, rejected.Failure);

        var choice = LocalArchiveMainChoice.Resolve(catalog.Manifest, selected, secondTarget.Product, false,
            pending.OriginalProduct, source.Package);
        var moved = await store.EditAsync(pending with { MainChoice = new(secondTarget.Product, false, choice) }, _ => false);
        Assert.Equal(secondTarget.Product, moved.Product);
        Assert.Equal(extra.Package, Assert.Single(moved.Catalog.Index.Products[source.Product].Packages).Id);
        Assert.Equal(firstTarget.Package, Assert.Single(moved.Catalog.Index.Products[firstTarget.Product].Packages).Id);
        Assert.Contains(moved.Catalog.Index.Products[secondTarget.Product].Packages, package => package.Id == source.Package);
    }

    [Fact]
    public async Task F28J03_AssignmentConflictsAndUnchangedSavesLeaveTheManifestUntouched()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var source = await AddAsync(store, Native(root, "Archive/one/setup.sh"), "Source");
        var target = await AddAsync(store, Native(root, "Archive/two/setup.sh"), "Target");
        var associated = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, "stable-id")!;
        var catalog = (await store.CatalogAsync())!;
        await store.EditAsync(Link(catalog, target, associated), _ => false);
        catalog = (await store.CatalogAsync())!;
        var stamp = catalog.Stamp;
        var pending = Link(catalog, source, associated);
        Assert.Equal(stamp, (await store.EditAsync(Edit(catalog, source.Product, source.Package), _ => true)).Catalog.Stamp);
        var active = await Assert.ThrowsAsync<LocalArchiveException>(() => store.EditAsync(pending, _ => true));
        Assert.Equal(LocalArchiveFailure.ActiveInstallation, active.Failure);
        var reference = await Assert.ThrowsAsync<LocalArchiveException>(() => store.EditAsync(pending with { LibraryReference = _ => true }, _ => false));
        Assert.Equal(LocalArchiveFailure.AssignmentReferenced, reference.Failure);
        var failing = new LocalArchiveStore(root.RootPath, store.ArchiveFolder, beforeManifestPublish: () => throw new IOException("fixture"));
        var failure = await Assert.ThrowsAsync<LocalArchiveException>(() => failing.EditAsync(pending, _ => false));
        Assert.Equal(LocalArchiveFailure.CannotSave, failure.Failure);
        var unchanged = (await Existing(root).CatalogAsync())!;
        Assert.Equal(stamp, unchanged.Stamp);
        Assert.Null(Edit(unchanged, source.Product, source.Package).GameLink);
        Assert.Equal(associated, Edit(unchanged, target.Product, target.Package).GameLink);
    }

    private static LocalArchivePackageEdit Link(LocalArchiveCatalog catalog, LocalArchiveImportResult source, LocalArchiveGameLink? game)
    {
        var edit = Edit(catalog, source.Product, source.Package);
        return edit with
        {
            GameLink = game,
            MainChoice = new(null, false, LocalArchiveMainChoice.Resolve(catalog.Manifest, game, null, false, edit.OriginalProduct, source.Package))
        };
    }
}
