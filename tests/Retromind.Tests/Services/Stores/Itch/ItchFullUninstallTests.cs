using System.Collections.ObjectModel;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchFullUninstallTests
{
    private const string GamePath = "games/Game";
    private const string PrefixPath = "Library/Prefixes/itchio_101";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CompleteRemovalDeletesUserFilesAndOnlyTheExplicitlySelectedPrefix(bool legacy, bool deletePrefix)
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var item = ItchUninstallTests.Item(receipt);
        var target = ItchUpdateTarget.Capture(item)!;
        var path = root.GetPath(GamePath);
        if (legacy)
        {
            root.CreateFile(GamePath + "/" + ItchPackageExtractor.ReceiptName,
                JsonSerializer.Serialize(receipt with { Version = 0, FilesSha256 = null }));
            File.Delete(root.GetPath(GamePath + "/" + ItchOriginalFiles.Name));
        }
        root.CreateFile(GamePath + "/saves/saved.dat", "save");
        root.CreateFile(GamePath + "/mods/custom.dat", "mod");
        root.CreateFile(GamePath + "/settings.ini", "local changes");
        var externalSave = root.CreateFile("outside/host-save.dat", "external save");
        var archive = root.GetPath("original.zip");
        File.CreateSymbolicLink(root.GetPath(GamePath + "/remote-saves"), root.GetPath("outside"));
        var prefix = CreatePrefix(root, item.Id);
        var plan = Plan(root, target, deletePrefix ? prefix : null);
        Assert.True(File.Exists(root.GetPath(GamePath + "/saves/saved.dat")));
        Assert.False(ItchUninstall.IsPending(root.RootPath, target));

        ItchUninstall.Confirm(root.RootPath, plan);
        var removed = ItchUninstall.Execute(root.RootPath, path, plan);
        Assert.False(removed.Leftovers);
        Assert.False(removed.PrefixLeftovers);
        Assert.False(Directory.Exists(path));
        Assert.Equal(!deletePrefix, Directory.Exists(prefix.Path));
        Assert.Equal("external save", File.ReadAllText(externalSave));
        Assert.True(File.Exists(archive));
        ItchUninstall.Release(root.RootPath, target);
        Assert.False(ItchUninstall.IsPending(root.RootPath, target));
    }

    [Fact]
    public async Task DefaultGameFileRemovalCanRemoveAnExplicitlySelectedPrefix()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(ItchUninstallTests.Item(receipt))!;
        var prefix = CreatePrefix(root, receipt.Item);
        var path = root.GetPath(GamePath);
        var save = root.CreateFile(GamePath + "/save.txt", "keep");
        var plan = ItchUninstall.Preview(root.RootPath, target, path, [])! with
        {
            Prefix = ItchUninstall.PreviewWholeTree(prefix, PrefixPath, target, entireGame: false)
        };
        ItchUninstall.Confirm(root.RootPath, plan);

        Assert.True(ItchUninstall.Execute(root.RootPath, path, plan).Leftovers);
        Assert.Equal("keep", File.ReadAllText(save));
        Assert.False(File.Exists(root.GetPath(GamePath + "/game.sh")));
        Assert.False(Directory.Exists(prefix.Path));
    }

    [Fact]
    public async Task CompleteRemovalProtectsARecognizedManualArchiveInTheGameFolder()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var path = root.GetPath(GamePath);
        var input = root.GetPath(GamePath + "/backup-of-original.zip");
        File.Copy(root.GetPath("original.zip"), input);
        var target = ItchUpdateTarget.Capture(ItchUninstallTests.Item(receipt))!;
        var plan = Plan(root, target);
        ItchUninstall.Confirm(root.RootPath, plan);

        Assert.True(ItchUninstall.Execute(root.RootPath, path, plan).Leftovers);
        Assert.True(File.Exists(input));
        Assert.False(File.Exists(root.GetPath(GamePath + "/game.sh")));
    }

    [Fact]
    public async Task CompleteRemovalNeedsAMatchingGameReceiptAndDirectPath()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(ItchUninstallTests.Item(receipt))!;
        var path = root.GetPath(GamePath);
        var marker = root.GetPath(GamePath + "/" + ItchPackageExtractor.ReceiptName);
        File.WriteAllText(marker, JsonSerializer.Serialize(receipt with { Item = "another-item" }));
        Assert.Throws<ItchException>(() => ItchUninstall.CaptureWholeGame(root.RootPath, target, path));
        File.WriteAllText(marker, JsonSerializer.Serialize(receipt));
        Directory.CreateSymbolicLink(root.GetPath("wrong-location"), path);
        Assert.Throws<ItchException>(() => ItchUninstall.CaptureWholeGame(root.RootPath, target, root.GetPath("wrong-location")));
        root.CreateDirectory(GamePath + "/pfx/drive_c");
        Assert.Throws<ItchException>(() => ItchUninstall.CaptureWholeGame(root.RootPath, target, path));
        Assert.True(File.Exists(root.GetPath(GamePath + "/game.sh")));
    }

    [Fact]
    public async Task ChangedEntriesAndNewFilesAreKeptByCompleteRemoval()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(ItchUninstallTests.Item(receipt))!;
        var save = root.CreateFile(GamePath + "/save.dat", "original state");
        var plan = Plan(root, target);
        ItchUninstall.Confirm(root.RootPath, plan);
        File.WriteAllText(save, "new state");
        var newFile = root.CreateFile(GamePath + "/late.dat", "late");

        Assert.True(ItchUninstall.Execute(root.RootPath, root.GetPath(GamePath), plan).Leftovers);
        Assert.Equal("new state", File.ReadAllText(save));
        Assert.Equal("late", File.ReadAllText(newFile));
        Assert.False(File.Exists(root.GetPath(GamePath + "/game.sh")));
    }

    [Fact]
    public async Task PrefixRemovalResumesAfterGameRemovalWithoutReopeningTheGameFolder()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(ItchUninstallTests.Item(receipt))!;
        var prefix = CreatePrefix(root, receipt.Item);
        var path = root.GetPath(GamePath);
        var plan = Plan(root, target, prefix);
        ItchUninstall.Confirm(root.RootPath, plan);
        Assert.Throws<IOException>(() => ItchUninstall.Execute(root.RootPath, path, plan, afterMove: () =>
        {
            if (!Directory.Exists(path))
                throw new IOException("Interrupted after moving a prefix entry.");
        }));
        Assert.False(Directory.Exists(path));
        Assert.True(Directory.Exists(prefix.Path));

        var resumed = ItchUninstall.ReadPlan(root.RootPath, target)!;
        Assert.False(ItchUninstall.Execute(root.RootPath, path, resumed).PrefixLeftovers);
        Assert.False(Directory.Exists(prefix.Path));
    }

    [Fact]
    public async Task ReplacedPrefixAndOwnershipMarkerAreRejectedWhenConfirmedPlanRuns()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(ItchUninstallTests.Item(receipt))!;
        var prefix = CreatePrefix(root, receipt.Item);
        var plan = Plan(root, target, prefix);
        ItchUninstall.Confirm(root.RootPath, plan);
        Directory.Move(prefix.Path, root.GetPath("old-prefix"));
        CreatePrefix(root, receipt.Item);

        Assert.Throws<ItchException>(() => ItchUninstall.Execute(root.RootPath, root.GetPath(GamePath), plan));
        Assert.True(File.Exists(Path.Combine(prefix.Path, WinePrefixService.PrefixDeletionOwnerMarker)));
        Assert.True(File.Exists(Path.Combine(root.GetPath("old-prefix"), WinePrefixService.PrefixDeletionOwnerMarker)));
        Assert.True(File.Exists(root.GetPath(GamePath + "/game.sh")));
    }

    [Fact]
    public async Task SharedGameDirectoryAndPrefixAreDetectedByTheCommonReferenceCheck()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("test.AppImage")), ("APPDIR", null));
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var item = ItchUninstallTests.Item(receipt);
        var prefix = CreatePrefix(root, receipt.Item);
        var path = root.GetPath(GamePath);
        item.PrefixPath = prefix.Path;
        Assert.NotNull(StoreMutationSafety.FindOwnedPrefix(item, path, deletePrefix: true));
        Assert.Null(StoreMutationSafety.FindOwnedPrefix(item, path, deletePrefix: false));
        var other = new MediaItem("Other game") { PrefixPath = prefix.Path };
        other.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = path;

        var settings = new AppSettings();
        var roots = new ObservableCollection<MediaNode> { new("Library") { Items = [item, other] } };
        var snapshot = StorePrefixUsage.Capture(roots, item, settings);
        Assert.True(new StorePrefixUsage(prefix.Path, separatePrefix: true, settings).IsUsed(snapshot));
        Assert.Single(new StorePrefixUsage(path, separatePrefix: false, settings).FindSharedInstallGames(snapshot)!);
        File.WriteAllText(Path.Combine(prefix.Path, WinePrefixService.PrefixDeletionOwnerMarker), other.Id);
        Assert.Null(StoreMutationSafety.FindOwnedPrefix(item, path, deletePrefix: true));
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity CreatePrefix(TemporaryDirectory root, string item)
    {
        var prefix = root.CreateDirectory(PrefixPath + "/pfx/dosdevices");
        root.CreateDirectory(PrefixPath + "/pfx/drive_c");
        root.CreateFile(PrefixPath + "/pfx/drive_c/saves/game.dat", "prefix save");
        root.CreateFile(PrefixPath + "/.retromind-prefix-v2", "");
        root.CreateFile(PrefixPath + "/" + WinePrefixService.PrefixDeletionOwnerMarker, item);
        File.CreateSymbolicLink(Path.Combine(prefix, "c:"), "../drive_c");
        File.CreateSymbolicLink(Path.Combine(prefix, "z:"), "/");
        return StoreDirectoryDeletionHelper.CaptureDirectory(root.GetPath(PrefixPath));
    }

    private static ItchRemovalPlan Plan(TemporaryDirectory root, ItchUpdateTarget target,
        StoreDirectoryDeletionHelper.DirectoryIdentity? prefix = null)
    {
        var directory = ItchUninstall.CaptureWholeGame(root.RootPath, target, root.GetPath(GamePath));
        return new(target, null, null, Guid.NewGuid(), [], [], [],
            WholeGame: ItchUninstall.PreviewWholeTree(directory, target.StoredPath, target, entireGame: true),
            Prefix: prefix is { } owned ? ItchUninstall.PreviewWholeTree(owned, PrefixPath, target, entireGame: false) : null);
    }
}
