using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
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
