using Retromind.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.LocalInstall;

public sealed class LocalMediaCopyTests
{
    [Theory]
    [InlineData("File", 1, 0)]
    [InlineData("Folder", 3, 3)]
    [InlineData("Selection", 2, 1)]
    public async Task PublishesOnlyTheConfirmedScopeAndPreservesTheOriginals(string scopeName, int files, int folders)
    {
        var scope = Enum.Parse<LocalCopyScope>(scopeName);
        using var root = new TemporaryDirectory();
        var entry = root.CreateFile("input/play.sh", "run");
        var data = root.CreateFile("input/data/levels/map", "level");
        var extra = root.CreateFile("input/manual/readme.txt", "documentation");
        File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var plan = LocalMediaCopy.Plan(entry, root.GetPath("input"), root.GetPath("library/Game"), scope,
            [root.GetPath("input", "manual")], default);

        Assert.Equal(files, plan.FileCount);
        Assert.Equal(folders, plan.DirectoryCount);
        Assert.Equal(plan.Entries.Where(item => !item.IsDirectory).Sum(item => item.Stamp.Size), plan.Bytes);
        var copied = await LocalMediaCopy.CopyAsync(plan, default);

        Assert.Equal(root.GetPath("library/Game/play.sh"), copied);
        Assert.Equal("run", File.ReadAllText(copied));
        Assert.True(File.GetUnixFileMode(copied).HasFlag(UnixFileMode.UserExecute));
        Assert.Equal(scope == LocalCopyScope.Folder, File.Exists(root.GetPath("library/Game/data/levels/map")));
        Assert.Equal(scope != LocalCopyScope.File, File.Exists(root.GetPath("library/Game/manual/readme.txt")));
        Assert.Equal("level", File.ReadAllText(data));
        Assert.Equal("documentation", File.ReadAllText(extra));
        Assert.Equal("run", File.ReadAllText(entry));
    }

    [Fact]
    public async Task MissingOrReplacedSourcesDoNotPublishAndExistingDestinationsArePreserved()
    {
        using var root = new TemporaryDirectory();
        var entry = root.CreateFile("input/play.sh", "run");
        var destination = root.GetPath("library/Game");
        var plan = LocalMediaCopy.Plan(entry, root.GetPath("input"), destination, LocalCopyScope.File, [], default);
        var existing = root.CreateFile("library/Game/user.txt", "original");
        await Assert.ThrowsAsync<IOException>(() => LocalMediaCopy.CopyAsync(plan, default));
        Assert.Equal("original", File.ReadAllText(existing));
        Assert.False(File.Exists(root.GetPath("library/Game/play.sh")));

        destination = root.GetPath("library/Safe");
        plan = LocalMediaCopy.Plan(entry, root.GetPath("input"), destination, LocalCopyScope.File, [], default);
        File.Move(entry, root.GetPath("input/previous"));
        File.WriteAllText(entry, "new");
        await Assert.ThrowsAsync<IOException>(() => LocalMediaCopy.CopyAsync(plan, default));
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.GetDirectories(root.GetPath("library"), ".retromind-local-copy-*"));
    }

    [Fact]
    public async Task LinksRecursiveTreesAndCanceledPlansAreRejectedAndSingleFilesCanUseNearbyDestinations()
    {
        using var root = new TemporaryDirectory();
        var source = root.CreateDirectory("input");
        var entry = root.CreateFile("input/game", "game");
        var external = root.CreateFile("other/secret", "external");
        File.CreateSymbolicLink(root.GetPath("input/alias"), external);
        Assert.Throws<IOException>(() => LocalMediaCopy.Plan(entry, source, root.GetPath("library/Game"), LocalCopyScope.Folder, [], default));
        Assert.Throws<IOException>(() => LocalMediaCopy.Plan(entry, source, root.GetPath("input/Game"), LocalCopyScope.Folder, [], default));
        Assert.Throws<IOException>(() => LocalMediaCopy.Plan(entry, source, root.GetPath("library/Game"), LocalCopyScope.Selection,
            [external], default));
        var safe = LocalMediaCopy.Plan(entry, source, root.GetPath("input/Game"), LocalCopyScope.File, [], default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalMediaCopy.CopyAsync(safe, new CancellationToken(true)));
        Assert.False(Directory.Exists(safe.Destination));
        Assert.Equal("game", File.ReadAllText(await LocalMediaCopy.CopyAsync(safe, default)));
        Assert.Equal("external", File.ReadAllText(external));
    }
}
