using Retromind.Services.LocalArchive;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    [Theory]
    [InlineData("AlpineFaction-1.3.0_Bakeapple-setup.exe", "Alpine Faction", "1.3.0 Bakeapple")]
    [InlineData("setup_close_combat_2.0.0.1.exe", "Close Combat", "2.0.0.1")]
    [InlineData("Unofficial_Community_Patch-v2.1.exe", "Unofficial Community Patch", "2.1")]
    [InlineData("SpellForce-patch.exe", "Spell Force-patch", null)]
    [InlineData("install.sh", "Games", null)]
    public void ImportFormSuggestsReadableNamesWithoutGameSpecificRules(string file, string name, string? version)
    {
        Assert.Equal((name, version), LocalArchiveImportSuggestions.FromPath("/Games/" + file));
    }

    [Fact]
    public async Task ImportFormUsesConfirmedGogContextForPatchButNotIndependentMainGame()
    {
        using var root = new TemporaryDirectory();
        var alpine = LocalGameInstallerTests.MakePe(root, "archive/Red Faction I/AlpineFaction-1.3.0_Bakeapple-setup.exe");
        var closeCombat = LocalGameInstallerTests.MakePe(root, "archive/Close Combat II/setup_close_combat_2.0.0.1.exe");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog,
            [new("Red Faction I", [Path.GetFileName(alpine)]), new("Close Combat II", [Path.GetFileName(closeCombat)])],
            [new("11", "Red Faction", "Red Faction I"), new("12", "Close Combat II", "Close Combat II")]);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var store = TransferStore(root, settings, q, gog);
        root.CreateDirectory("Archive/Red Faction");
        root.CreateDirectory("Archive/Red Faction/Existing patch");
        Assert.Equal("Red Faction/Existing patch (2)", await store.SuggestTargetAsync("Existing patch", parentTitle: "Red Faction"));
        using var api = new Api([], [], signedIn: false);
        using var overview = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), gog, removalQueue: q.Manager);
        overview.ConfigureGameLinks(() => []);
        overview.ConfigureLocalArchive(() => store, (_, _) => Task.FromResult<LocalArchiveEditResult?>(null), null, _ => Task.CompletedTask);
        await overview.LoadAssignments.ExecuteAsync(null);
        await overview.LoadLocalArchiveAsync();
        var form = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), gameChoices: overview.GameLinkChoices,
            chooseGame: (_, _) => Task.FromResult<LocalArchiveGameChoice?>(null), suggestGame: overview.SuggestLocalGameLink);
        await form.Refresh.ExecuteAsync(null);
        await form.PrefillAsync([alpine]);
        Assert.True(form.ShowTitle);
        Assert.False(form.ShowProductChoice);
        Assert.False(form.ShowGamePicker);
        Assert.Null(form.GameLink);

        ChangeType(form, LocalArchivePackageType.Patch);
        await form.TargetSuggestionReady;
        Assert.False(form.ShowTitle);
        Assert.False(form.ShowProductChoice);
        Assert.True(form.ShowPackageName);
        Assert.True(form.ShowGamePicker);
        Assert.True(form.HasContextSuggestion);
        Assert.Equal("11", form.GameLink!.Key.Id);
        Assert.Equal("Alpine Faction", form.PackageName);
        Assert.Equal("1.3.0 Bakeapple", form.Version);
        Assert.Equal("Red Faction/Alpine Faction", form.TargetFolder);
        form.ClearGame.Execute(null);
        await form.TargetSuggestionReady;
        Assert.Null(form.GameLink);
        Assert.Equal("Alpine Faction", form.TargetFolder);
        Assert.False(form.HasContextSuggestion);
        ChangeType(form, LocalArchivePackageType.MainGame);
        ChangeType(form, LocalArchivePackageType.Patch);
        Assert.Null(form.GameLink);
        // Selecting another installer in an independent form restores suggestions,
        // while clearing the link in the existing form is an explicit choice.
        form = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), gameChoices: overview.GameLinkChoices,
            chooseGame: (_, _) => Task.FromResult<LocalArchiveGameChoice?>(null), suggestGame: overview.SuggestLocalGameLink);
        await form.Refresh.ExecuteAsync(null);
        ChangeType(form, LocalArchivePackageType.Patch);
        await form.PrefillAsync([alpine]);
        Assert.True(form.Import.CanExecute(null));
        await form.Import.ExecuteAsync(null);
        var patch = Assert.Single(form.ImportedResults);
        Assert.False(File.Exists(alpine));
        Assert.True(File.Exists(root.GetPath("Archive/Red Faction/Alpine Faction/" + Path.GetFileName(alpine))));
        await overview.RefreshImportedLocalPackagesAsync([patch]);
        await overview.RefreshTransferredGogPathsAsync(patch.MovedGogPaths!.ToHashSet(StringComparer.Ordinal));
        var row = Assert.Single(overview.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Local);
        Assert.Contains("Alpine Faction", row.DisplayTitle);
        Assert.Equal("Red Faction", row.Title);
        Assert.Equal(LocalArchivePackageType.Patch, (await store.BrowseAsync())!.Index().Products[patch.Product].Packages.Single().Type);
        Assert.Contains("Patch", row.DisplayTitle);

        ChangeType(form, LocalArchivePackageType.MainGame);
        await form.PrefillAsync([closeCombat]);
        form.Title = "Close Combat I";
        form.PackageName = "\u0001"; // hidden and unused
        await form.TargetSuggestionReady;
        Assert.Null(form.GameLink);
        Assert.False(form.ShowGamePicker);
        Assert.False(form.ShowPackageName);
        Assert.False(form.ShowProductChoice);
        Assert.Equal("Close Combat I", form.TargetFolder);
        Assert.True(form.Import.CanExecute(null));
        await form.Import.ExecuteAsync(null);
        var catalog = (await Existing(root).CatalogAsync())!;
        var main = catalog.Manifest.Products.Single(product => product.Title == "Close Combat I");
        Assert.Equal("Close Combat I", Assert.Single(main.Packages).Name);
        Assert.Null(main.Packages[0].GameLink);
        Assert.True(File.Exists(root.GetPath("Archive/Close Combat I/" + Path.GetFileName(closeCombat))));
        Assert.Empty((await gog.LoadAsync(settings)).IgnoredImports);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task ImportFormRetainsMultipartSelectionManualValuesAndExplicitLinkChoiceAcrossTypes()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var entry = LocalGameInstallerTests.MakePe(root, "Downloads/SpellForce-1.2-setup.exe");
        var bin = root.CreateFile("Downloads/SpellForce-1.2-setup-1.bin", "part");
        var extra = root.CreateFile("Downloads/readme.txt", "documentation");
        var link = LocalArchiveGameChoices.Create(LocalArchiveGameKind.Gog, Guid.NewGuid(), "11", "SpellForce", "SpellForce")!;
        var form = new LocalArchiveImportViewModel(store, multiple => Task.FromResult(multiple ? new[] { bin, extra } : new[] { entry }),
            (_, _) => Task.FromResult(false), gameChoices: _ => [link], chooseGame: (_, _) => Task.FromResult<LocalArchiveGameChoice?>(link));
        await form.Refresh.ExecuteAsync(null);
        await form.SelectInstaller.ExecuteAsync(null);
        await form.SelectParts.ExecuteAsync(null);
        ChangeType(form, LocalArchivePackageType.Patch);
        await form.ChooseGame.ExecuteAsync(null);
        await form.TargetSuggestionReady;
        var firstSuggestion = form.TargetFolder;
        form.TargetFolder = "Chosen manually";
        form.TargetFolder = firstSuggestion;
        form.PackageName = "Custom patch";
        await form.TargetSuggestionReady;
        Assert.Equal(firstSuggestion, form.TargetFolder);
        form.Version = "Community release";
        form.Language = "English";
        form.OriginHint = "Original disc";
        form.TargetFolder = "My organization/Custom folder";
        form.ConfirmedParts = true;
        var parts = form.Parts.ToArray();
        ChangeType(form, LocalArchivePackageType.MainGame);
        Assert.Null(form.GameLink);
        Assert.True(form.ConfirmedParts);
        ChangeType(form, LocalArchivePackageType.Expansion);
        Assert.Equal(link.Link, form.GameLink);
        ChangeType(form, LocalArchivePackageType.Other);
        form.ClearGame.Execute(null);
        ChangeType(form, LocalArchivePackageType.Patch);
        Assert.Null(form.GameLink);
        Assert.Equal("Custom patch", form.PackageName);
        Assert.Equal("Community release", form.Version);
        Assert.Equal("English", form.Language);
        Assert.Equal("Original disc", form.OriginHint);
        Assert.Equal("My organization/Custom folder", form.TargetFolder);
        Assert.Equal(parts, form.Parts);
        Assert.All(form.Parts, part => Assert.True(part.Selected));
        Assert.True(form.ConfirmedParts);
        form.Title = "\u0001"; // additional packages do not validate hidden title
        Assert.True(form.Import.CanExecute(null));
        await form.Import.ExecuteAsync(null);
        var result = Assert.Single(form.ImportedResults);
        var product = (await Existing(root).BrowseAsync())!.Index().Products[result.Product];
        Assert.Equal("Custom patch", product.Title);
        var package = Assert.Single(product.Packages);
        Assert.Equal("Custom patch", package.Name);
        Assert.Null(package.GameLink);
        Assert.Equal(2, package.Companions.Length);
        Assert.All(new[] { entry, bin, extra }, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task ImportFormGroupsNewAdditionalPackagesByConfirmedIdentityAndPreservesExistingKeys()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var archive = Guid.NewGuid();
        var arcanum = LocalArchiveGameChoices.Create(LocalArchiveGameKind.Gog, archive, "11", "Arcanum", "Arcanum")!;
        var sameName = LocalArchiveGameChoices.Create(LocalArchiveGameKind.Itch, archive, "11", "Arcanum", "Arcanum")!;
        var otherId = LocalArchiveGameChoices.Create(LocalArchiveGameKind.Gog, archive, "12", "Arcanum", "Other folder")!;
        var selected = arcanum;
        var choices = new[] { arcanum, sameName, otherId };
        async Task<LocalArchiveImportResult> Add(string path, LocalArchivePackageType type)
        {
            var form = new LocalArchiveImportViewModel(store, _ => Task.FromResult(new[] { path }),
                (_, _) => Task.FromResult(false), gameChoices: manifest => choices.Concat(LocalArchiveGameChoices.Local(manifest)).ToArray(),
                chooseGame: (_, _) => Task.FromResult<LocalArchiveGameChoice?>(selected));
            await form.Refresh.ExecuteAsync(null);
            ChangeType(form, type);
            await form.SelectInstaller.ExecuteAsync(null);
            await form.ChooseGame.ExecuteAsync(null);
            await form.TargetSuggestionReady;
            Assert.True(form.Import.CanExecute(null));
            await form.Import.ExecuteAsync(null);
            return Assert.Single(form.ImportedResults);
        }

        var first = await Add(Native(root, "Archive/Arcanum/Unofficial_Community_Patch.sh"), LocalArchivePackageType.Patch);
        var second = await Add(Native(root, "Downloads/Bonus.sh"), LocalArchivePackageType.Expansion);
        Assert.Equal(first.Product, second.Product);
        Assert.NotEqual(first.Package, second.Package);
        selected = sameName;
        var differentStore = await Add(Native(root, "Archive/Another/patch.sh"), LocalArchivePackageType.Patch);
        selected = otherId;
        var differentId = await Add(Native(root, "Archive/Other/patch.sh"), LocalArchivePackageType.Other);
        Assert.NotEqual(first.Product, differentStore.Product);
        Assert.NotEqual(first.Product, differentId.Product);
        Assert.NotEqual(differentStore.Product, differentId.Product);

        var main = await AddAsync(store, Native(root, "Archive/Main/game.sh"), "Local game");
        var before = (await store.CatalogAsync())!;
        selected = LocalArchiveGameChoices.Local(before.Manifest).Single(choice => choice.Link.Key.Id == main.Product.ToString("N"));
        var related = await Add(Native(root, "Archive/LocalPatch/patch.sh"), LocalArchivePackageType.Patch);
        Assert.Equal(main.Product, related.Product);
        before = (await store.CatalogAsync())!;
        var edit = Edit(before, first.Product, first.Package);
        selected = sameName;
        var editor = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), edit, before, _ => false, _ => choices,
            (_, _) => Task.FromResult<LocalArchiveGameChoice?>(selected));
        Assert.False(editor.ShowProductChoice);
        Assert.False(editor.ShowTitle);
        await editor.ChooseGame.ExecuteAsync(null);
        await editor.Import.ExecuteAsync(null);
        var after = (await Existing(root).CatalogAsync())!;
        Assert.Equal(first.Product, editor.SavedEdit!.Product);
        Assert.Equal(sameName.Link, after.Index.Products[first.Product].Packages.Single(package => package.Id == first.Package).GameLink);
        Assert.Equal(before.Manifest.Files, after.Manifest.Files);
        Assert.All(after.Manifest.Products, product => Assert.NotEmpty(product.Packages));
    }

    [Fact]
    public async Task ImportFormMainVariantCanReuseAnExistingProductAndEditItsCustomName()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        await AddAsync(store, Native(root, "Archive/Patches/patch.sh"), "Patch only", type: LocalArchivePackageType.Patch);
        var main = await AddAsync(store, Native(root, "Archive/Main/game.sh"), "Local game");
        var path = Native(root, "Archive/Variant/game.sh");
        var form = new LocalArchiveImportViewModel(store, _ => Task.FromResult(new[] { path }), (_, _) => Task.FromResult(false));
        await form.Refresh.ExecuteAsync(null);
        Assert.Equal(2, form.Products.Count);
        Assert.True(form.ShowProductChoice);
        form.Product = form.Products.Single(product => product.Id == main.Product);
        await form.SelectInstaller.ExecuteAsync(null);
        Assert.False(form.ShowTitle);
        form.ShowVariantName = true;
        form.PackageName = "Portable edition";
        ChangeType(form, LocalArchivePackageType.Patch);
        ChangeType(form, LocalArchivePackageType.MainGame);
        Assert.True(form.ShowVariantName);
        Assert.Equal("Portable edition", form.PackageName);
        Assert.Equal(main.Product, form.Product!.Id);
        await form.Import.ExecuteAsync(null);
        var result = Assert.Single(form.ImportedResults);
        Assert.Equal(main.Product, result.Product);
        var catalog = (await store.CatalogAsync())!;
        var editor = new LocalArchiveImportViewModel(store, _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => Task.FromResult(false), Edit(catalog, main.Product, result.Package), catalog, _ => false);
        Assert.True(editor.ShowVariantName);
        Assert.Equal("Portable edition", editor.PackageName);
        await editor.Import.ExecuteAsync(null);
        Assert.Equal("Portable edition", editor.SavedEdit!.Catalog.Index.Products[main.Product].Packages.Single(package => package.Id == result.Package).Name);
    }

    [Fact]
    public async Task ImportFormRejectsAmbiguousOrForeignGogContext()
    {
        using var root = new TemporaryDirectory();
        var entry = Native(root, "archive/Shared/patch.sh");
        Native(root, "archive/Shared/one.sh");
        Native(root, "archive/Shared/two.sh");
        var settings = GogArchiveManifestTests.Confirm(root);
        var gog = new GogArchiveManifestStore();
        await SeedTransferIgnores(root, settings, gog, [new("Shared", ["patch.sh"])],
            [new("11", "One", "Shared", InstallerSets: [new("Shared", "one.sh")])]);
        await using var q = new RemovalQueue(root.RootPath, settings);
        var store = TransferStore(root, settings, q, gog);
        using var api = new Api([], [], signedIn: false);
        using var overview = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), gog, removalQueue: q.Manager);
        overview.ConfigureGameLinks(() => []);
        await overview.LoadAssignments.ExecuteAsync(null);
        var selection = await store.InspectImportAsync(entry);
        Assert.Equal("11", overview.SuggestLocalGameLink(selection)!.Key.Id);
        Assert.Null(overview.SuggestLocalGameLink(selection with { Transfer = selection.Transfer! with { ArchiveId = Guid.NewGuid().ToString("N") } }));
        Assert.Null(overview.SuggestLocalGameLink(selection with { Transfer = selection.Transfer! with { Root = root.RootPath } }));
        await SeedTransferIgnores(root, settings, gog, [new("Shared", ["patch.sh"])],
            [new("11", "One", "Shared", InstallerSets: [new("Shared", "one.sh")]),
             new("12", "Two", "Shared", InstallerSets: [new("Shared", "two.sh")])]);
        await overview.LoadAssignments.ExecuteAsync(null);
        Assert.Null(overview.SuggestLocalGameLink(selection));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task ImportFormResumesGroupedTransferWithoutCreatingAnotherProduct()
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog, Guid.NewGuid(), "11", "Arcanum")!;
        var first = await store.ImportAsync(Request(await store.InspectAsync(Native(root, "Archive/First/patch.sh"))) with
            { Type = LocalArchivePackageType.Patch, Title = "Arcanum", GameLink = link }, groupAdditional: true);
        var entry = Native(root, "Downloads/second.sh");
        var interrupted = new LocalArchiveStore(root.RootPath, store.ArchiveFolder,
            transferCheckpoint: checkpoint => { if (checkpoint == LocalTransferCheckpoint.PartSaved) throw new IOException("Synthetic interruption"); });
        var request = Request(await interrupted.InspectImportAsync(entry)) with
        { Type = LocalArchivePackageType.Expansion, Title = "Arcanum", GameLink = link, TargetFolder = "Arcanum/Second" };
        await Assert.ThrowsAsync<IOException>(() => interrupted.ImportAsync(request, groupAdditional: true));
        var reopened = Existing(root);
        Assert.NotNull(await reopened.PendingTransferAsync());
        var result = await reopened.ResumeTransferAsync(null);
        Assert.Equal(first.Product, result.Product);
        Assert.Equal(2, Assert.Single((await reopened.BrowseAsync())!.Products).Packages.Length);
        Assert.Null(await reopened.PendingTransferAsync());
    }

    private static void ChangeType(LocalArchiveImportViewModel form, LocalArchivePackageType type) =>
        form.PackageType = form.PackageTypes.Single(choice => choice.Type == type);
}
