using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveFolderActionsTests
{
    [Fact]
    public async Task FolderOpenReportsOpenerFailureAndDistinguishesAnUnavailableDirectory()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], [], signedIn: false);
        const string relative = "Game #1";
        var folder = root.CreateDirectory("archive", relative);
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Game", relative));
        var opened = new List<string>();
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store, openFolder: (path, _) =>
            {
                opened.Add(path);
                return Task.FromResult(false);
            });
        await vm.LoadAssignments.ExecuteAsync(null);
        var row = Assert.Single(vm.ArchiveRows);
        await vm.OpenProductFolder.ExecuteAsync(row);
        Assert.Equal(folder, Assert.Single(opened));
        Assert.Contains(folder, vm.OverviewStatus);

        Directory.Delete(folder);
        await vm.OpenProductFolder.ExecuteAsync(row);
        Assert.Single(opened);
        Assert.Equal(Retromind.Resources.GogArchiveStrings.Get("OpenArchiveFolderUnavailable", ""),
            vm.OverviewStatus);
    }

    [Fact]
    public async Task FolderChangeKeepsBindingsInsideNewFolderAndCanBeUndoneWithoutChangingReceipts()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22"], ["11"]);
        const string main = "setup_game.sh";
        const string oldDlc = "setup_expansion_1.0.sh";
        const string newDlc = "setup_expansion_2.0.sh";
        var files = new[]
        {
            root.CreateFile("archive/Game/" + main, "main"),
            root.CreateFile("archive/Game/" + oldDlc, "first"),
            root.CreateFile("archive/Game/Expansion/" + newDlc, "second")
        };
        api.AddProduct("11", "Game", ["22"], api.Group("linux", "en", "base", "1", api.Part(main, "main")));
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "dlc", "1", api.Part(oldDlc, "first")));
        GogArchiveAssignment parent = new("11", "Game", "Game", InstallerSets: [new("Game", main)]);
        GogArchiveAssignment child = new("22", "Expansion", "Game", "11",
            [new("Game", oldDlc), new("Game/Expansion", newDlc)]);
        var setup = await Prepare(root, api, parent, child);
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var receipts = ReceiptPaths(root);
        Assert.Equal(2, receipts.Length);
        var unchanged = files.Concat(receipts).ToDictionary(path => path, File.ReadAllBytes);
        var primary = GogArchiveManifestTests.Primary(root);
        var original = File.ReadAllBytes(primary);
        var requests = api.RequestPaths.Count;
        var prompts = new List<string>();
        var confirmed = false;
        var destination = root.CreateDirectory("outside the archive");
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(destination),
            message =>
            {
                prompts.Add(message);
                return Task.FromResult(confirmed);
            }, setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.ToggleDlcGroup.Execute(vm.ArchiveRows.Single(row => row.Product.Id == "11"));
        var dlc = vm.ArchiveRows.Single(row => row.Product.Id == "22");
        await vm.ChangeProductFolder.ExecuteAsync(dlc);
        Assert.Empty(prompts);
        Assert.Equal(Retromind.Resources.GogArchiveStrings.Get("AssignmentOutsideArchive", ""), vm.OverviewStatus);
        Assert.Equal(original, File.ReadAllBytes(primary));

        destination = root.GetPath("archive", "Game", "Expansion");
        await vm.ChangeProductFolder.ExecuteAsync(dlc);
        Assert.Contains("Expansion", Assert.Single(prompts));
        Assert.Contains("1", prompts[0]);
        Assert.Equal(original, File.ReadAllBytes(primary));

        confirmed = true;
        await vm.ChangeProductFolder.ExecuteAsync(dlc);
        var changed = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(parent, changed.Manifest.Assignments.Single(entry => entry.ProductId == "11"));
        var moved = changed.Manifest.Assignments.Single(entry => entry.ProductId == "22");
        Assert.Equal("Game/Expansion", moved.RelativePath);
        Assert.Equal(new("Game/Expansion", newDlc), Assert.Single(moved.BoundInstallers));
        Assert.Equal("11", Assert.Single(changed.Receipts).Assignment.ProductId);
        Assert.Equal(requests, api.RequestPaths.Count);

        await vm.OpenRecovery.ExecuteAsync(null);
        Assert.True(vm.RestoreManifest.CanExecute(null));
        await vm.RestoreManifest.ExecuteAsync(null);
        var restored = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(parent, restored.Manifest.Assignments.Single(entry => entry.ProductId == "11"));
        Assert.Equal(child, restored.Manifest.Assignments.Single(entry => entry.ProductId == "22"));
        Assert.Equal(2, restored.Receipts.Count);
        Assert.Equal(original, File.ReadAllBytes(primary));
        Assert.All(unchanged, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
    }

    [Fact]
    public async Task RestorationOfAValidManifestRejectsAReplacementOfTheReviewedBackup()
    {
        using var root = new TemporaryDirectory();
        root.CreateDirectory("archive", "Game");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var first = await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "First", "Game"));
        var second = await GogArchiveManifestTests.Save(store, settings, first, new("11", "Second", "Game"));
        var previous = await store.ReadPreviousManifestAsync(settings, second);
        Assert.NotNull(previous);
        var primary = GogArchiveManifestTests.Primary(root);
        var backup = GogArchiveManifestTests.Backup(root);
        File.Delete(backup);
        File.Copy(primary, backup);

        Assert.Equal(GogArchiveManifestWriteStatus.Stale, (await store.RestoreAsync(settings, second, previous)).Status);
        Assert.Equal("Second", Assert.Single((await store.LoadAsync(settings)).Assignments).ProductTitle);
    }

    [Fact]
    public async Task CompareUsesOnlyTheContextProductForPendingVerificationAndLaterOfferLookup()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "22", "33"], ["11", "33"]);
        const string main = "setup_game.sh";
        const string dlc = "setup_game_expansion.sh";
        root.CreateFile("archive/Game/" + main, "game");
        root.CreateFile("archive/Game/" + dlc, "expansion");
        root.CreateFile("archive/Decoy/setup_other.sh", "other");
        api.AddProduct("11", "Game", ["22"], api.Group("linux", "en", "base", "1", api.Part(main, "game")));
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "dlc", "1", api.Part(dlc, "expansion")));
        api.AddProduct("33", "Decoy", [], api.Group("linux", "en", "other", "1", api.Part("setup_other.sh", "other")));
        var setup = await Prepare(root, api, new("11", "Game", "Game", InstallerSets: [new("Game", main)]),
            new("22", "Expansion", "Game", "11", [new("Game", dlc)]), new("33", "Decoy", "Decoy"));
        var prompts = new List<string>();
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), message =>
            {
                prompts.Add(message);
                return Task.FromResult(true);
            }, setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.ToggleDlcGroup.Execute(vm.ArchiveRows.Single(row => row.Product.Id == "11"));
        vm.SelectedArchiveRow = vm.ArchiveRows.Single(row => row.Product.Id == "33");
        await vm.CompareProductInstallers.ExecuteAsync(vm.ArchiveRows.Single(row => row.Product.Id == "22"));
        var confirmation = Assert.Single(prompts);
        Assert.Contains(dlc, confirmation);
        Assert.DoesNotContain(main, confirmation);
        Assert.DoesNotContain("setup_other.sh", confirmation);
        Assert.Equal("22", Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts).Assignment.ProductId);
        Assert.DoesNotContain("/products/33", api.RequestPaths);

        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SelectedArchiveTab = 0;
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "dlc-new", "2", api.Part(dlc, "replacement")));
        api.RequestPaths.Clear();
        var recorded = Assert.Single(ReceiptPaths(root));
        var saved = File.ReadAllBytes(recorded);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([root.GetPath("archive", "Game", dlc)]);
        await vm.CompareProductInstallers.ExecuteAsync(vm.ArchiveRows.Single(row => row.Product.Id == "22"));
        Assert.True(vm.IsArchiveHome);
        Assert.Single(prompts);
        Assert.Contains("/products/22", api.RequestPaths);
        Assert.DoesNotContain("/products/33", api.RequestPaths);
        Assert.False(monitor.HasActivity());
        Assert.Equal(saved, File.ReadAllBytes(recorded));
    }

    [Fact]
    public async Task RemovingADlcRequiresConfirmationAndPreservesTheOtherAssignmentsAndFiles()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22", "23"], ["11"]);
        var oldInstaller = root.CreateFile("archive/Game/set1.sh", "first");
        var newInstaller = root.CreateFile("archive/Game/set2.sh", "second");
        api.AddProduct("11", "Game", ["22", "23"]);
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "one", "1", api.Part("set1.sh", "first")));
        api.AddProduct("23", "Another DLC", []);
        GogArchiveAssignment main = new("11", "Game", "Game");
        GogArchiveAssignment dlc = new("22", "Expansion", "Game", "11", [new("Game", "set1.sh"), new("Game", "set2.sh")]);
        GogArchiveAssignment sibling = new("23", "Another DLC", "Game", "11");
        var setup = await Prepare(root, api, main, dlc, sibling);
        Saved(await Adopt(api, setup));
        var receipt = Assert.Single(ReceiptPaths(root));
        var document = File.ReadAllBytes(receipt);
        var original = File.ReadAllBytes(GogArchiveManifestTests.Primary(root));
        var requests = api.RequestPaths.Count;
        var result = false;
        var prompts = new List<string>();
        string? download = null, opened = null;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), message =>
            {
                prompts.Add(message);
                return Task.FromResult(result);
            }, setup.Store, downloadInstaller: (id, _) => download = id, openFolder: (path, _) =>
            {
                opened = path;
                return Task.FromResult(true);
            });
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.ToggleDlcGroup.Execute(vm.ArchiveRows.Single(row => row.Product.Id == "11"));
        vm.SelectedArchiveRow = vm.ArchiveRows.Single(row => row.Product.Id == "23");
        var row = vm.ArchiveRows.Single(item => item.Product.Id == "22");
        vm.DownloadProductInstaller.Execute(row);
        await vm.OpenProductFolder.ExecuteAsync(row);
        Assert.Equal("22", download);
        Assert.Equal(root.GetPath("archive", "Game"), opened);

        await vm.RemoveProductAssignment.ExecuteAsync(row);
        Assert.Contains("Expansion", Assert.Single(prompts));
        Assert.Equal(original, File.ReadAllBytes(GogArchiveManifestTests.Primary(root)));
        result = true;
        await vm.RemoveProductAssignment.ExecuteAsync(row);
        var after = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(new[] { main, sibling }, after.Manifest.Assignments.ToArray());
        Assert.Empty(after.Receipts);
        Assert.Equal(document, File.ReadAllBytes(receipt));
        Assert.Equal("first", File.ReadAllText(oldInstaller));
        Assert.Equal("second", File.ReadAllText(newInstaller));
        Assert.Equal(requests, api.RequestPaths.Count);
    }
}
