using System.Runtime.InteropServices;
using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogLinuxInstallTransferTests
{
    [Theory]
    [InlineData("target-directory")]
    [InlineData("target-file")]
    [InlineData("source-directory")]
    [InlineData("source-dangling")]
    [InlineData("source-chain")]
    [InlineData("source-fifo")]
    public async Task UnsafeEntriesStopPublicationAndLeaveTheOutsideFileAlone(string kind)
    {
        using var root = new TemporaryDirectory();
        var source = root.CreateDirectory("source");
        var target = root.CreateDirectory("game");
        var outside = root.CreateFile("outside/data.dat", "keep outside");
        root.CreateFile("source/first.dat", "publish only when safe");
        switch (kind)
        {
            case "target-directory":
                root.CreateFile("source/data/data.dat", "new payload");
                Directory.CreateSymbolicLink(Path.Combine(target, "data"), Path.GetDirectoryName(outside)!);
                break;
            case "target-file":
                root.CreateFile("source/data.dat", "new payload");
                File.CreateSymbolicLink(Path.Combine(target, "data.dat"), outside);
                break;
            case "source-directory":
                Directory.CreateSymbolicLink(Path.Combine(source, "different"), Path.GetDirectoryName(outside)!);
                break;
            case "source-dangling":
                Directory.CreateSymbolicLink(Path.Combine(source, "missing-link"), "not-present");
                break;
            case "source-chain":
                Directory.CreateSymbolicLink(Path.Combine(source, "first-link"), "second-link");
                Directory.CreateSymbolicLink(Path.Combine(source, "second-link"), "../outside");
                break;
            case "source-fifo":
                Assert.Equal(0, MakeFifo(Path.Combine(source, "pipe"), 0x180));
                break;
        }

        await Assert.ThrowsAsync<IOException>(() => Transfer(source, target));

        Assert.False(File.Exists(Path.Combine(target, "first.dat")));
        Assert.True(File.Exists(Path.Combine(source, "first.dat")));
        Assert.Equal("keep outside", File.ReadAllText(outside));
    }

    [Fact]
    public async Task ValidRelativeFileAndDirectoryLinksArePublishedWithoutFollowingThem()
    {
        using var root = new TemporaryDirectory();
        var source = root.CreateDirectory("source");
        var target = root.CreateDirectory("game (with spaces & symbols)");
        var original = root.CreateFile("source/lib/libexample.so.1.0", "payload");
        File.SetUnixFileMode(original, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.CreateSymbolicLink(Path.Combine(source, "lib", "libexample.so.1"), "libexample.so.1.0");
        File.CreateSymbolicLink(Path.Combine(source, "lib", "libexample.so"), "libexample.so.1");
        Directory.CreateSymbolicLink(Path.Combine(source, "current"), "lib");

        await Transfer(source, target);

        var link = Path.Combine(target, "current", "libexample.so");
        Assert.Equal("libexample.so.1", new FileInfo(link).LinkTarget);
        Assert.Equal("payload", File.ReadAllText(link));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(link));
        Assert.Empty(Directory.GetFileSystemEntries(source));
    }

    [Fact]
    public async Task CrossFilesystemCopyReplacesTheHardLinkEntryWithoutRewritingItsOutsideInode()
    {
        using var root = new TemporaryDirectory();
        var work = CreateSharedMemoryFixture();
        try
        {
            var source = root.CreateDirectory("source");
            var target = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            var outside = Path.Combine(work, "outside.dat");
            File.WriteAllText(outside, "outside");
            var destination = Path.Combine(target, "start.sh");
            Assert.Equal(0, Link(outside, destination));
            var payload = root.CreateFile("source/start.sh", "new executable");
            var expectedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(payload, expectedMode);
            Assert.NotEqual(LinuxFileSystemHelper.ReadEntryIdentity(source)?.MountId, LinuxFileSystemHelper.ReadEntryIdentity(target)?.MountId);

            await Transfer(source, target);

            Assert.Equal("new executable", File.ReadAllText(destination));
            Assert.Equal(expectedMode, File.GetUnixFileMode(destination));
            Assert.Equal("outside", File.ReadAllText(outside));
            Assert.NotEqual(LinuxFileSystemHelper.ReadEntryIdentity(outside), LinuxFileSystemHelper.ReadEntryIdentity(destination));
            Assert.False(File.Exists(payload));
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    [Fact]
    public async Task CrossFilesystemCopyErrorAfterOnePublicationLeavesPendingSourceAndOldDestination()
    {
        using var root = new TemporaryDirectory();
        var work = CreateSharedMemoryFixture();
        var source = root.CreateDirectory("source");
        var first = root.CreateFile("source/a.dat", "new first");
        var second = root.CreateFile("source/z.dat", "new second");
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            var oldSecond = Path.Combine(target, "z.dat");
            File.WriteAllText(oldSecond, "old second");
            File.SetUnixFileMode(second, UnixFileMode.None);
            Assert.NotEqual(LinuxFileSystemHelper.ReadEntryIdentity(source)?.MountId, LinuxFileSystemHelper.ReadEntryIdentity(target)?.MountId);

            var error = await Assert.ThrowsAsync<IOException>(() => Transfer(source, target));

            Assert.Contains("z.dat", error.Message, StringComparison.Ordinal);
            Assert.Equal("new first", File.ReadAllText(Path.Combine(target, "a.dat")));
            Assert.False(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.Equal("old second", File.ReadAllText(oldSecond));
            Assert.Equal(2, Directory.GetFileSystemEntries(target).Length);
        }
        finally
        {
            File.SetUnixFileMode(second, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task TransferCancellationAfterPublicationLeavesUntransferredFiles()
    {
        using var root = new TemporaryDirectory();
        var work = CreateSharedMemoryFixture();
        try
        {
            var source = root.CreateDirectory("source");
            root.CreateFile("source/a.dat", "first");
            for (var index = 0; index < 512; index++)
                root.CreateFile($"source/z{index:D3}.dat", "pending");
            var target = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            using var cancellation = new CancellationTokenSource();
            using var watcher = new FileSystemWatcher(target) { NotifyFilter = NotifyFilters.FileName };
            watcher.Renamed += (_, args) => { if (args.Name == "a.dat") cancellation.Cancel(); };
            watcher.Created += (_, args) => { if (args.Name == "a.dat") cancellation.Cancel(); };
            watcher.EnableRaisingEvents = true;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transfer(source, target, cancellation.Token));

            Assert.True(File.Exists(Path.Combine(target, "a.dat")));
            Assert.True(File.Exists(Path.Combine(source, "z511.dat")));
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static Task Transfer(string source, string destination, CancellationToken ct = default) =>
        GogLinuxInstallTransfer.MoveDirectoryContentsOverwrite(StoreDirectoryDeletionHelper.CaptureDirectory(source),
            StoreDirectoryDeletionHelper.CaptureDirectory(destination), ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferTracksItsOwnUnlinksAcrossMultipleSourceAndTargetNames(bool crossFilesystem)
    {
        using var root = new TemporaryDirectory();
        var targetParent = crossFilesystem ? CreateSharedMemoryFixture() : root.CreateDirectory("second");
        try
        {
            var source = root.CreateDirectory("source");
            var target = Directory.CreateDirectory(Path.Combine(targetParent, "game")).FullName;
            var outsideSource = root.CreateFile("outside/source.dat", "new payload");
            var outsideTarget = Path.Combine(targetParent, "outside-target.dat");
            File.WriteAllText(outsideTarget, "unrelated target inode");
            foreach (var name in new[] { "a.dat", "b.dat" })
            {
                Assert.Equal(0, Link(outsideSource, Path.Combine(source, name)));
                Assert.Equal(0, Link(outsideTarget, Path.Combine(target, name)));
            }
            if (!crossFilesystem)
            {
                Assert.Equal(0, Link(outsideSource, Path.Combine(target, "c.dat")));
                File.WriteAllText(Path.Combine(source, "c.dat"), "replacement for source inode's target alias");
            }

            await Transfer(source, target);

            Assert.Empty(Directory.GetFileSystemEntries(source));
            Assert.Equal("new payload", File.ReadAllText(outsideSource));
            Assert.Equal("unrelated target inode", File.ReadAllText(outsideTarget));
            foreach (var name in new[] { "a.dat", "b.dat" })
            {
                Assert.Equal("new payload", File.ReadAllText(Path.Combine(target, name)));
                Assert.NotEqual(LinuxFileSystemHelper.ReadEntryIdentity(outsideSource), LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(target, name)));
            }
        }
        finally { if (crossFilesystem) Directory.Delete(targetParent, recursive: true); }
    }

    [Fact]
    public void ExpectedUnlinkDoesNotHideAnExternalHardlinkCountChange()
    {
        using var root = new TemporaryDirectory();
        var path = root.CreateDirectory("source");
        var first = root.CreateFile("source/first.dat", "payload");
        var second = root.GetPath("source/second.dat");
        Assert.Equal(0, Link(first, second));
        var tree = GogLinuxInstallTree.Inspect(StoreDirectoryDeletionHelper.CaptureDirectory(path), CancellationToken.None);
        var changes = new GogLinuxInstallTree.HardLinkChanges();
        tree.TrackHardLinkChanges(changes);

        File.Delete(first);
        changes.RecordUnlink(tree.Get("first.dat"));
        tree.Verify("second.dat", tree.Get("second.dat"));

        Assert.Equal(0, Link(second, root.GetPath("unplanned.dat")));
        Assert.Throws<IOException>(() => tree.Verify("second.dat", tree.Get("second.dat")));
    }

    private static string CreateSharedMemoryFixture() =>
        Directory.CreateDirectory(Path.Combine("/dev/shm", $"retromind-gog-test-{Guid.NewGuid():N}")).FullName;

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string original, string link);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);
}
