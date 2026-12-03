using System.Net.Sockets;
using System.Runtime.InteropServices;
using Retromind.Helpers;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallerFileTypeTests
{
    [Theory]
    [InlineData("fifo")]
    [InlineData("socket")]
    [InlineData("broken-link")]
    [InlineData("directory")]
    public void ArchiveAndQueueRejectUnexpectedEntriesAndReleaseTheLease(string type)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var sandbox = new TemporaryDirectory();
        var path = sandbox.GetPath("downloads.json");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        switch (type)
        {
            case "fifo":
                Assert.Equal(0, MakeFifo(path, 384));
                break;
            case "socket":
                socket.Bind(new UnixDomainSocketEndPoint(path));
                break;
            case "broken-link":
                File.CreateSymbolicLink(path, sandbox.GetPath("missing"));
                break;
            case "directory":
                Directory.CreateDirectory(path);
                break;
        }
        var original = Assert.IsType<LinuxFileSystemHelper.EntryIdentity>(LinuxFileSystemHelper.ReadEntryIdentity(path));
        Assert.False(original.IsRegularFile);
        Assert.Throws<IOException>(() => GogInstallerArchive.EnsureSafeFile(path));

        using var store = new DownloadQueueStore(path);
        Assert.Throws<IOException>(() => store.Load());
        Assert.Throws<InvalidOperationException>(() => store.Save([]));
        Assert.Equal(original, LinuxFileSystemHelper.ReadEntryIdentity(path));

        // A second initialization must get past the lease and report the same unsafe entry.
        using var second = new DownloadQueueStore(path);
        var failure = Assert.Throws<IOException>(() => second.Load());
        Assert.Contains("not a regular file", failure.Message);
    }

    [Fact]
    public void QueueRejectsFifoLeaseWithoutCreatingOrReplacingQueueData()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var sandbox = new TemporaryDirectory();
        var path = sandbox.GetPath("downloads.json");
        var leasePath = path + ".lock";
        Assert.Equal(0, MakeFifo(leasePath, 384));
        var original = LinuxFileSystemHelper.ReadEntryIdentity(leasePath);
        using var store = new DownloadQueueStore(path);
        Assert.Throws<IOException>(() => store.Load());
        Assert.Equal(original, LinuxFileSystemHelper.ReadEntryIdentity(leasePath));
        Assert.Null(LinuxFileSystemHelper.ReadEntryIdentity(path));
    }

    [Fact]
    public void QueueRejectsInvalidJsonAndDoesNotSaveOverItOrKeepTheLease()
    {
        using var sandbox = new TemporaryDirectory();
        var path = sandbox.GetPath("downloads.json");
        File.WriteAllText(path, "{{");
        using var store = new DownloadQueueStore(path);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => store.Load());
        Assert.Throws<InvalidOperationException>(() => store.Save([]));
        Assert.Equal("{{", File.ReadAllText(path));

        File.WriteAllText(path, "[]");
        using var second = new DownloadQueueStore(path);
        Assert.Empty(second.Load().Jobs);
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);
}
