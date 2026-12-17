using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task GameArchiveProjectsBothStoresAndPreservesPackageAndDlcSelections()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "linux", platform: GogInstallPlatform.Linux, language: "en");
        await fixture.Publish("11", "2.0", "windows", language: "de");
        await fixture.Publish("12", "1.1", "dlc", parent: "11");
        var (store, settings, folder) = SetUpItch(fixture);
        var packages = new[] { WriteItchPackage(folder, 11, "Game 11", "linux", "1.0"),
            WriteItchPackage(folder, 11, "Game 11", "windows", "1.1") };
        WriteItchManifest(folder, settings, packages);
        var actions = new List<(DesktopItchWorkflow.ArchiveAction Action, Guid? Generation)>();
        var callbacks = 0;
        var opened = new List<string>();
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store,
            downloadInstaller: (_, _) => callbacks++, openFolder: (directory, _) =>
            {
                opened.Add(directory);
                return Task.FromResult(true);
            }, itchArchiveStore: store, itchArchiveAction: (action, entry) =>
            {
                actions.Add((action, entry?.Receipt.Generation));
                return Task.CompletedTask;
            });
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.RefreshItchArchiveAsync();
        Assert.Equal(2, vm.GameArchiveRows.Count);
        Assert.Equal(2, vm.GameArchiveRows.Select(row => row.Key).Distinct().Count());
        var gog = Assert.Single(vm.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Gog);
        var itchio = Assert.Single(vm.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Itch);
        Assert.Equal(gog.Title, itchio.Title);
        Assert.True(gog.Gog!.HasChildren);
        vm.SelectedGameArchiveRow = gog;
        Assert.Equal(gog.Key, vm.SelectedOverviewGeneration?.ArchiveKey.Product);
        vm.ToggleDlcGroup.Execute(gog.Gog);
        Assert.Equal(3, vm.GameArchiveRows.Count);
        vm.SelectedGameArchiveRow = itchio;
        Assert.True(vm.ShowItchDetails);
        Assert.False(vm.ShowGogDetails);
        vm.SelectedItchPackage = vm.SelectedItchPackages.Single(package => package.Platform == "Linux");
        var selected = vm.SelectedItchPackage.Key;
        await vm.InstallItchArchive.ExecuteAsync(null);
        await vm.OpenItchArchiveFolder.ExecuteAsync(null);
        await vm.ImportItchArchive.ExecuteAsync(null);
        await vm.DownloadItchArchive.ExecuteAsync(null);
        vm.DownloadInstaller.Execute(null);
        Assert.Equal(1, callbacks);
        Assert.Equal((DesktopItchWorkflow.ArchiveAction.Install, (Guid?)packages[0].Generation), actions[0]);
        Assert.Equal(DesktopItchWorkflow.ArchiveAction.Import, actions[1].Action);
        Assert.Equal(DesktopItchWorkflow.ArchiveAction.Download, actions[2].Action);
        Assert.Equal(Path.GetDirectoryName(Path.Combine(folder, packages[0].PackagePath)), Assert.Single(opened));

        var patch = WriteItchPackage(folder, 11, "Game 11", "linux", "1.2");
        WriteItchManifest(folder, settings, [.. packages, patch]);
        await vm.RefreshItchArchiveAsync(11);
        Assert.Equal(3, vm.SelectedItchPackages.Count);
        Assert.Equal(selected, vm.SelectedItchPackage?.Key);
        Assert.Equal(3, vm.GameArchiveRows.Count); // The GOG DLC group stayed open.

        vm.TitleSearch = "Game 12";
        Assert.Collection(vm.GameArchiveRows, row => Assert.True(row.Gog!.IsContext),
            row => Assert.Equal("12", row.Key.Id));
        vm.TitleSearch = "";
        vm.ArchiveSourceFilter = vm.ArchiveSourceOptions.Single(option => option.Key == "Itch");
        Assert.Equal(GameArchiveSource.Itch, Assert.Single(vm.GameArchiveRows).Key.Source);
        vm.CleanupFilter = vm.OverviewCleanupOptions.Single(option => option.Key == "Candidates");
        Assert.Empty(vm.GameArchiveRows);
        vm.CleanupFilter = null;
        vm.ArchiveSourceFilter = null;
        vm.PlatformFilter = vm.OverviewPlatformOptions.Single(option => option.Key == "Linux");
        vm.LanguageFilter = vm.OverviewLanguageOptions.Single(option => option.Key == "de");
        Assert.Empty(vm.GameArchiveRows);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task GameArchiveKeepsOtherProvidersUsableAndFlagsPreviouslySeenMetadata()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "linux", platform: GogInstallPlatform.Linux);
        await fixture.Publish("12", "1.1", "dlc", parent: "11");
        var (store, settings, folder) = SetUpItch(fixture);
        var package = WriteItchPackage(folder, 22, "Indie", "linux", "1.0");
        WriteItchManifest(folder, settings, [package]);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: store);
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.RefreshItchArchiveAsync();
        Directory.Move(folder, folder + "-offline");
        await vm.RefreshItchArchiveAsync();
        Assert.True(Assert.Single(vm.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Itch).Historical);
        Assert.NotNull(Assert.Single(vm.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Gog).Gog);

        Directory.Move(folder + "-offline", folder);
        await vm.RefreshItchArchiveAsync();
        Directory.Move(fixture.Archive, fixture.Archive + "-offline");
        await vm.LoadAssignments.ExecuteAsync(null);
        var historical = Assert.Single(vm.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Gog);
        Assert.True(historical.Historical);
        Assert.Null(historical.Gog);
        Assert.True(historical.GogGroup!.HasChildren);
        vm.ToggleDlcGroup.Execute(historical.GogGroup);
        Assert.Equal(2, vm.GameArchiveRows.Count(row => row.Key.Source == GameArchiveSource.Gog));
        vm.TitleSearch = "Game 12";
        Assert.Collection(vm.GameArchiveRows, row => Assert.True(row.Context),
            row => Assert.Equal("12", row.Key.Id));
        Assert.Equal(1, vm.MatchingGameArchiveProducts);
        vm.TitleSearch = "";
        Assert.False(Assert.Single(vm.GameArchiveRows, row => row.Key.Source == GameArchiveSource.Itch).Historical);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task OpeningGameArchiveLeavesAnInterruptedGogCleanupForExplicitReview()
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var old = await fixture.Publish("11", "1.0", "old", platform: GogInstallPlatform.Linux);
        var next = await fixture.Publish("11", "2.0", "new", [old], GogInstallPlatform.Linux);
        var interrupted = new GogArchiveManifestStore((checkpoint, _) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.CleanupUnlinked)
                throw new IOException("Simulated interruption");
        });
        await interrupted.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, next, old)], () => true);
        var path = ReceiptPath(fixture, old);
        var before = File.ReadAllBytes(path);
        var previous = Find(await fixture.Store.PreviewCleanupAsync(fixture.Settings), old).Previous;
        Assert.Equal(GogArchiveCleanupStepState.Pending, Assert.Single(previous.Cleanup!.Steps).State);
        var (store, settings, folder) = SetUpItch(fixture);
        WriteItchManifest(folder, settings, [WriteItchPackage(folder, 11, "Indie", "linux", "1.0")]);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store, itchArchiveStore: store);
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.RefreshItchArchiveAsync();
        vm.TitleSearch = "Game";
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(api.RequestPaths);
        await vm.ReviewGogCleanup.ExecuteAsync(null);
        var after = Find(await fixture.Store.PreviewCleanupAsync(fixture.Settings), old).Previous;
        Assert.Equal(GogArchiveCleanupStepState.Uncertain, Assert.Single(after.Cleanup!.Steps).State);
        Assert.True(File.Exists(fixture.PartPath(next)));
    }

    private static (ItchArchiveStore Store, DownloadSettings Settings, string Folder) SetUpItch(Fixture fixture)
    {
        var folder = fixture.Root.CreateDirectory("itch.io");
        var store = new ItchArchiveStore(fixture.Root.RootPath);
        var target = store.Configure(folder, portable: true, fixture.Settings, importExisting: true);
        return (store, fixture.Settings with { ItchArchiveDirectory = target.Path, ItchArchiveIdentity = target.Id,
            ItchArchiveInode = target.Inode, ItchArchiveFileSystem = target.FileSystem }, folder);
    }

    private static ItchArchiveReceipt WriteItchPackage(string folder, long gameId, string title, string platform, string version)
    {
        var relative = $"{gameId}/{platform}-{version}.zip";
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var contents = new StreamWriter(zip.CreateEntry("readme.txt").Open()))
            contents.Write(relative);
        var bytes = File.ReadAllBytes(path);
        return new(Guid.NewGuid(), gameId, title, gameId * 100, null, platform, relative, ItchArchiveFormat.Zip,
            bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), ItchArchiveOrigin.Manual,
            new(new(Path.GetFileName(path), null, null, version, null), null), DateTimeOffset.UtcNow, true);
    }

    private static void WriteItchManifest(string folder, DownloadSettings settings, ItchArchiveReceipt[] packages) =>
        File.WriteAllText(Path.Combine(folder, ".retromind-itch-archive.json"),
            JsonSerializer.Serialize(new ItchArchiveManifest(2, settings.ItchArchiveIdentity!.Value, packages)));
}
