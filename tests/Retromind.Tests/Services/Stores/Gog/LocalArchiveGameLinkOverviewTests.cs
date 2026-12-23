using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.LocalInstall;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F28G_LibraryPackageLinkFollowsTheExplicitStoreIdentity()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "gog", platform: GogInstallPlatform.Linux);
        var (itch, settings, folder) = SetUpItch(fixture);
        WriteItchManifest(folder, settings, [WriteItchPackage(folder, 11, "Game 11", "linux", "1.0")]);
        var local = new LocalArchiveStore(fixture.Root.RootPath, fixture.Root.CreateDirectory("local"));
        await local.PrepareFolderAsync();
        var library = new MediaNode("Library");
        var game = new MediaItem { Id = "stable-item", Title = "Game 11" };
        library.Items.Add(game);
        var other = new MediaItem { Id = "unrelated-item", Title = game.Title };
        library.Items.Add(other);
        var link = LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, game.Id)!;
        var source = LocalGameInstallerTests.MakePe(fixture.Root, "local/Patch/setup.exe");
        var patch = await local.ImportAsync(new(await local.InspectAsync(source), [], null, "Expansion",
            LocalArchivePackageType.Patch, "Expansion", "1.0", null, true, link));
        // The three concurrent archive loads publish their projections on the UI dispatcher.
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: itch);
            vm.ConfigureGameLinks(() => LocalArchiveGameChoices.Library([library], new AppSettings()));
            vm.ConfigureLocalArchive(() => local, (_, _) => Task.FromResult<LocalArchiveEditResult?>(null), null, _ => Task.CompletedTask);
            await vm.ReloadGameArchive.ExecuteAsync(null);
            Select(GameArchiveSource.Gog);
            Assert.Empty(vm.LinkedLocalPackages);
            game.CustomFields = StoreLinkChangeService.BuildChangedFields(game.CustomFields, StoreProviderIds.Gog, "11");
            vm.RefreshLibraryGameLinks();
            Assert.Equal(patch.Package, Assert.Single(vm.LinkedLocalPackages).Key.Package);
            other.CustomFields = StoreLinkChangeService.BuildChangedFields(other.CustomFields, StoreProviderIds.Gog, "11");
            var secondPath = LocalGameInstallerTests.MakePe(fixture.Root, "local/Second/setup.exe");
            var second = await local.ImportAsync(new(await local.InspectAsync(secondPath), [], null, "Second patch", LocalArchivePackageType.Patch,
                "Second patch", "1.0", null, true, LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, other.Id)));
            var directPath = LocalGameInstallerTests.MakePe(fixture.Root, "local/Direct/setup.exe");
            var direct = await local.ImportAsync(new(await local.InspectAsync(directPath), [], null, "Direct patch", LocalArchivePackageType.Patch,
                "Direct patch", "1.0", null, true, LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Gog,
                    Guid.ParseExact((await fixture.Store.LoadAsync(settings)).ArchiveId!, "N"), "11")));
            vm.RefreshLibraryGameLinks();
            await vm.LoadLocalArchiveAsync();
            Assert.Equal(new[] { patch.Package, second.Package, direct.Package }.Order(), vm.LinkedLocalPackages.Select(row => row.Key.Package).Order());
            game.CustomFields = StoreLinkChangeService.BuildChangedFields(game.CustomFields, StoreProviderIds.Itch, "11");
            vm.RefreshLibraryGameLinks();
            Assert.Equal(new[] { second.Package, direct.Package }.Order(), vm.LinkedLocalPackages.Select(row => row.Key.Package).Order());
            other.CustomFields = new();
            vm.RefreshLibraryGameLinks();
            Assert.Equal(direct.Package, Assert.Single(vm.LinkedLocalPackages).Key.Package);
            Select(GameArchiveSource.Itch);
            Assert.Equal(patch.Package, Assert.Single(vm.LinkedLocalPackages).Key.Package);
            game.CustomFields = StoreLinkChangeService.BuildChangedFields(game.CustomFields, StoreProviderIds.Epic, "11");
            vm.RefreshLibraryGameLinks();
            Assert.Empty(vm.LinkedLocalPackages);
            game.CustomFields = new();
            vm.RefreshLibraryGameLinks();
            Assert.Empty(vm.LinkedLocalPackages);
            Assert.Equal(link, (await local.CatalogAsync())!.Index.Products[patch.Product].Packages.Single().GameLink);
            Assert.Empty(api.RequestPaths);

            void Select(GameArchiveSource provider) => vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Source == provider);
        });
    }

    [Fact]
    public async Task F28G_ManualItchLinksFollowTheirExplicitProductAndAssociationAcrossReconnect()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (itch, settings, folder) = SetUpItch(fixture);
        var product = Guid.NewGuid().ToString("N");
        var receipt = WriteItchPackage(folder, 22, "Manual game", "linux", "1.0") with { Product = product, GameId = null, UploadId = null };
        File.WriteAllText(Path.Combine(folder, ".retromind-itch-archive.json"),
            System.Text.Json.JsonSerializer.Serialize(new ItchArchiveManifest(ItchArchiveStore.ManifestVersion, settings.ItchArchiveIdentity!.Value, [receipt])));
        var local = new LocalArchiveStore(fixture.Root.RootPath, fixture.Root.CreateDirectory("local"));
        await local.PrepareFolderAsync();
        var library = new MediaNode("Library");
        var own = new MediaItem { Id = "manual-install", Title = "Manual game", CustomFields = new()
            { [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch, [CustomFieldKeyHelper.StoreItchArchiveProduct] = product } };
        var associated = new MediaItem { Id = "provider-install", Title = own.Title, CustomFields = new()
            { [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch, [CustomFieldKeyHelper.StoreGameId] = "22" } };
        library.Items.Add(own);
        library.Items.Add(associated);
        var manualPatch = await Register("manual", LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, own.Id)!);
        var directPatch = await Register("direct", LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Itch, settings.ItchArchiveIdentity, product)!);
        var providerPatch = await Register("provider", LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, associated.Id)!);
        var manifestPath = Path.Combine(local.ArchiveFolder, LocalArchiveManifest.MetadataDirectory, LocalArchiveStore.ManifestName);
        var original = File.ReadAllBytes(manifestPath);
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: itch);
            vm.ConfigureGameLinks(() => LocalArchiveGameChoices.Library([library], new AppSettings()));
            vm.ConfigureLocalArchive(() => local, (_, _) => Task.FromResult<LocalArchiveEditResult?>(null), null, _ => Task.CompletedTask);
            await vm.ReloadGameArchive.ExecuteAsync(null);
            Select(product);
            Assert.Equal(new[] { manualPatch.Package, directPatch.Package }.Order(), vm.LinkedLocalPackages.Select(row => row.Key.Package).Order());

            itch.SetAssociation(settings, Assert.Single(itch.List(settings)), new(22), confirmMerge: false);
            await vm.RefreshItchArchiveAsync();
            Select("22");
            Assert.Equal(new[] { manualPatch.Package, directPatch.Package, providerPatch.Package }.Order(),
                vm.LinkedLocalPackages.Select(row => row.Key.Package).Order());
            vm.OpenLinkedLocalPackage.Execute(vm.LinkedLocalPackages.Single(row => row.Key.Package == directPatch.Package));
            Assert.DoesNotContain(LocalArchiveStrings.Get("LinkUnavailable"), vm.SelectedLocalGameLink);
            Directory.Move(folder, folder + "-offline");
            await vm.RefreshItchArchiveAsync();
            Assert.Contains(LocalArchiveStrings.Get("LinkUnavailable"), vm.SelectedLocalGameLink);
            Directory.Move(folder + "-offline", folder);
            await vm.RefreshItchArchiveAsync();
            Select("22");
            Assert.Equal(3, vm.LinkedLocalPackages.Count);
            itch.SetAssociation(settings, Assert.Single(itch.List(settings)), new(null), confirmMerge: false);
            await vm.RefreshItchArchiveAsync();
            Select(product);
            Assert.Equal(new[] { manualPatch.Package, directPatch.Package }.Order(), vm.LinkedLocalPackages.Select(row => row.Key.Package).Order());
            Assert.Equal(original, File.ReadAllBytes(manifestPath));
            Assert.Equal(receipt, Assert.Single(itch.List(settings)).Receipt);
            Assert.Empty(api.RequestPaths);

            void Select(string id) => vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key == new GameArchiveProductKey(GameArchiveSource.Itch, id));
        });

        async Task<LocalArchiveImportResult> Register(string name, LocalArchiveGameLink link)
        {
            var file = LocalGameInstallerTests.MakePe(fixture.Root, $"local/{name}/setup.exe");
            return await local.ImportAsync(new(await local.InspectAsync(file), [], null, name, LocalArchivePackageType.Patch, name,
                "1.0", null, true, link));
        }
    }

    [Fact]
    public async Task F15c1_ArchiveGameLinksUseAllLoadedProvidersAndKeepTheirReceipts()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var generation = await fixture.Publish("11", "1.0", "linux", platform: GogInstallPlatform.Linux);
        var (itch, settings, folder) = SetUpItch(fixture);
        var itchPackage = WriteItchPackage(folder, 11, "Game 11", "linux", "1.0");
        WriteItchManifest(folder, settings, [itchPackage]);
        var receiptPath = ReceiptPath(fixture, generation);
        var gogReceipt = File.ReadAllBytes(receiptPath);
        var itchManifestPath = Path.Combine(folder, ".retromind-itch-archive.json");
        var itchManifest = File.ReadAllBytes(itchManifestPath);
        var local = new LocalArchiveStore(fixture.Root.RootPath, fixture.Root.CreateDirectory("local"));
        await local.PrepareFolderAsync();
        var library = new MediaNode("Library games");
        library.Items.Add(new MediaItem { Id = "stable-item", Title = "Game 11" });
        var scans = 0;
        var edits = 0;
        var game = await Register("Main", "Game 11", LocalArchivePackageType.MainGame);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: itch);
        vm.ConfigureGameLinks(() =>
        {
            scans++;
            return LocalArchiveGameChoices.Library([library], new AppSettings());
        });
        vm.ConfigureLocalArchive(() => local, async (_, edit) =>
        {
            edits++;
            return await local.EditAsync(edit with { GameLink = null }, _ => false);
        }, null, _ => Task.CompletedTask);
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.RefreshItchArchiveAsync();
        await vm.LoadLocalArchiveAsync();
        var choices = vm.GameLinkChoices((await local.CatalogAsync())!.Manifest);
        Assert.Equal(4, choices.Count);
        Assert.Equal(4, choices.Select(choice => choice.Link.Key.Kind).Distinct().Count());
        Assert.Equal(4, choices.Select(choice => choice.Details).Distinct().Count());
        var gog = choices.Single(choice => choice.Link.Key.Kind == LocalArchiveGameKind.Gog);
        var other = choices.Single(choice => choice.Link.Key.Kind == LocalArchiveGameKind.Itch);
        var localGame = choices.Single(choice => choice.Link.Key.Kind == LocalArchiveGameKind.Local);
        var patch = await Register("Patch", "Arcanum Community Patch", LocalArchivePackageType.Patch, gog.Link);
        var expansion = await Register("Expansion", "Expansion", LocalArchivePackageType.Expansion, gog.Link);
        var otherPatch = await Register("ItchPatch", "Itch patch", LocalArchivePackageType.Patch, other.Link);
        var localPatch = await Register("LocalPatch", "Local patch", LocalArchivePackageType.Patch, localGame.Link);
        await vm.LoadLocalArchiveAsync();
        var originalScans = scans;
        vm.ArchiveSourceFilter = vm.ArchiveSourceOptions.Single(option => option.Key == "Gog");
        vm.TitleSearch = "Game 11";
        Assert.Equal(4, vm.GameLinkChoices((await local.CatalogAsync())!.Manifest)
            .Count(choice => choice.Title == "Game 11"));
        Assert.Equal(originalScans, scans);
        Assert.Equal(2, vm.LinkedLocalPackages.Count);
        Assert.True(vm.HasLinkedLocalPackages);
        var patchRow = vm.LinkedLocalPackages.Single(row => row.Key.Package == patch.Package);
        vm.OpenLinkedLocalPackage.Execute(patchRow);
        Assert.Equal(patch.Package, vm.SelectedLocalPackage?.Key.Package);
        Assert.Contains("GOG", vm.SelectedLocalGameLink);
        await vm.EditLocalPackage!.ExecuteAsync(null);
        Assert.Equal(1, edits);
        Assert.Equal(LocalArchiveStrings.Get("LinkNone"), vm.SelectedLocalGameLink);
        vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Source == GameArchiveSource.Gog);
        Assert.Equal(expansion.Package, Assert.Single(vm.LinkedLocalPackages).Key.Package);
        vm.OpenLinkedLocalPackage.Execute(Assert.Single(vm.LinkedLocalPackages));
        Assert.Equal(expansion.Package, vm.SelectedLocalPackage?.Key.Package);
        vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Source == GameArchiveSource.Itch);
        Assert.Equal(otherPatch.Package, Assert.Single(vm.LinkedLocalPackages).Key.Package);
        vm.OpenLinkedLocalPackage.Execute(Assert.Single(vm.LinkedLocalPackages));
        Assert.Equal(otherPatch.Package, vm.SelectedLocalPackage?.Key.Package);
        vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key == new GameArchiveProductKey(GameArchiveSource.Local, game.Product.ToString("N")));
        Assert.Equal(localPatch.Package, Assert.Single(vm.LinkedLocalPackages).Key.Package);
        var localRow = Assert.Single(vm.LinkedLocalPackages);
        var compatiblePlatform = vm.OverviewPlatformOptions.Single(option => option.Key == localRow.Platform);
        vm.PlatformFilter = compatiblePlatform;
        vm.OpenLinkedLocalPackage.Execute(localRow);
        Assert.Equal(localPatch.Package, vm.SelectedLocalPackage?.Key.Package);
        Assert.Same(compatiblePlatform, vm.PlatformFilter);
        vm.PlatformFilter = null;
        vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Id == patch.Product.ToString("N"));
        Assert.False(vm.HasLinkedLocalPackages);

        Directory.Move(folder, folder + "-offline");
        await vm.RefreshItchArchiveAsync();
        vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Id == otherPatch.Product.ToString("N"));
        Assert.Contains(LocalArchiveStrings.Get("LinkUnavailable"), vm.SelectedLocalGameLink);
        Directory.Move(folder + "-offline", folder);
        await vm.RefreshItchArchiveAsync();
        Assert.Contains("itch.io", vm.SelectedLocalGameLink);
        Assert.DoesNotContain(LocalArchiveStrings.Get("LinkUnavailable"), vm.SelectedLocalGameLink);
        Assert.Equal(gogReceipt, File.ReadAllBytes(receiptPath));
        Assert.Equal(itchManifest, File.ReadAllBytes(itchManifestPath));
        Assert.Empty(api.RequestPaths);
        Assert.Equal(5, (await local.CatalogAsync())!.Manifest.Products.Length);

        async Task<LocalArchiveImportResult> Register(string directory, string title,
            LocalArchivePackageType type, LocalArchiveGameLink? link = null)
        {
            var path = LocalGameInstallerTests.MakePe(fixture.Root, $"local/{directory}/setup.exe");
            return await local.ImportAsync(new(await local.InspectAsync(path), [], null, title,
                type, title, "1.0", null, true, link));
        }
    }
}
