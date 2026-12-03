using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores;

public sealed class StoreDirectoryDeletionSafetyTests
{
    [Fact]
    public void IdentifiesBindMountBelowTargetEvenWithTheSameDevice()
    {
        string[] mounts =
        [
            "22 21 8:16 / / rw - ext4 /dev/example rw",
            "34 22 8:16 /some-data /games/Other rw - ext4 /dev/example rw",
            "35 22 8:16 /some-data /games/This\\040Game/data rw - ext4 /dev/example rw",
            "36 22 8:16 /some-data /games/This\\040Game2 rw - ext4 /dev/example rw"
        ];

        Assert.Equal("/games/This Game/data",
            StoreDirectoryDeletionHelper.FindMountedEntry("/games/This Game", includeRoot: false, mounts));
        Assert.Null(StoreDirectoryDeletionHelper.FindMountedEntry("/games/This Game2", includeRoot: false, mounts));
        Assert.Equal("/games/This Game2",
            StoreDirectoryDeletionHelper.FindMountedEntry("/games/This Game2", includeRoot: true, mounts));
    }

    [Fact]
    public void RejectsDeletionWhenTargetWasReplacedAfterCapture()
    {
        using var root = new TemporaryDirectory();
        var original = root.CreateDirectory("game");
        var identity = StoreMutationSafety.CaptureInstallDirectory(original, removeRoot: true);
        Directory.Move(original, root.GetPath("moved"));
        var replacement = root.CreateFile("game/must-remain.dat");

        Assert.Throws<IOException>(() => StoreDirectoryDeletionHelper.DeleteDirectoryTree(identity, default));
        Assert.True(File.Exists(replacement));
        Assert.True(Directory.Exists(root.GetPath("moved")));
    }

    [Fact]
    public void FindsTheRealProcMountWithoutTouchingIt()
    {
        var root = LinuxFileSystemHelper.ReadEntryIdentity("/")!.Value;
        var proc = LinuxFileSystemHelper.ReadEntryIdentity("/proc")!.Value;

        Assert.NotEqual(root.MountId, proc.MountId);
        Assert.Throws<IOException>(() => StoreDirectoryDeletionHelper.RequireNoMountedEntries("/proc", includeRoot: true));
    }
}
