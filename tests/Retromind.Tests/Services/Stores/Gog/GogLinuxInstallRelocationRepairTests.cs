using System.Runtime.InteropServices;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogLinuxInstallRelocationRepairTests
{
    [Fact]
    public void RepairFromManifest_RewritesMovedMojoSetupPaths()
    {
        using var temp = new TemporaryDirectory();
        var installRoot = temp.CreateDirectory("Library", "Games", "PC Games", "Test Game");
        var manifestDirectory = Directory.CreateDirectory(
            Path.Combine(installRoot, ".mojosetup", "manifest")).FullName;
        var oldRoot = "/tmp/retromind-gog-install/game/install-old";
        var xmlPath = Path.Combine(manifestDirectory, "Test.xml");
        var luaPath = Path.Combine(manifestDirectory, "Test.lua");
        var desktopPath = Path.Combine(installRoot, ".mojosetup", "Test.desktop");
        File.WriteAllText(xmlPath, $"<product name=\"Test\" root=\"{oldRoot}\" />");
        File.WriteAllText(luaPath, $"return {{ root = \"{oldRoot}\" }}");
        File.WriteAllText(desktopPath, $"Exec=\"{oldRoot}/start.sh\"");

        var changed = GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot);

        Assert.Equal(3, changed);
        Assert.Contains(installRoot, File.ReadAllText(xmlPath), StringComparison.Ordinal);
        Assert.Contains(installRoot, File.ReadAllText(luaPath), StringComparison.Ordinal);
        Assert.Contains(installRoot, File.ReadAllText(desktopPath), StringComparison.Ordinal);
        Assert.DoesNotContain(oldRoot, File.ReadAllText(xmlPath), StringComparison.Ordinal);
    }

    [Fact]
    public void RepairFromManifest_CurrentRootLeavesFilesUnchanged()
    {
        using var temp = new TemporaryDirectory();
        var installRoot = temp.CreateDirectory("installed-game");
        var manifestDirectory = Directory.CreateDirectory(
            Path.Combine(installRoot, ".mojosetup", "manifest")).FullName;
        var xmlPath = Path.Combine(manifestDirectory, "Test.xml");
        var original = $"<product name=\"Test\" root=\"{installRoot}\" />";
        File.WriteAllText(xmlPath, original);

        var changed = GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot);

        Assert.Equal(0, changed);
        Assert.Equal(original, File.ReadAllText(xmlPath));
    }

    [Theory]
    [InlineData("internal-link")]
    [InlineData("broken-link")]
    [InlineData("hard-link")]
    [InlineData("fifo")]
    public void RepairFromManifestRejectsUnsafeEntriesEvenWithinTheInstallation(string kind)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        const string original = "<product root=\"/old/game\" />";
        var safe = root.CreateFile("game/.mojosetup/manifest/valid.xml", original);
        var other = root.CreateFile("game/shared/product.xml", original);
        var path = Path.Combine(Path.GetDirectoryName(safe)!, "unsafe.xml");
        switch (kind)
        {
            case "internal-link": File.CreateSymbolicLink(path, "../../shared/product.xml"); break;
            case "broken-link": File.CreateSymbolicLink(path, "missing.xml"); break;
            case "hard-link": Assert.Equal(0, Link(other, path)); break;
            case "fifo": Assert.Equal(0, MakeFifo(path, 0x180)); break;
        }

        Assert.Throws<IOException>(() => GogLinuxInstallRelocationRepair.RepairFromManifest(install));

        Assert.Equal(original, File.ReadAllText(safe));
        Assert.Equal(original, File.ReadAllText(other));
    }

    [Fact]
    public void FailedAtomicMetadataPublicationLeavesOriginalAndCanBeRetried()
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game & special");
        const string original = "<product root=\"/old/game\" />";
        var manifest = root.CreateFile("game & special/.mojosetup/manifest/manifest.xml", original);
        var directory = Path.GetDirectoryName(manifest)!;
        var originalMode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => GogLinuxInstallRelocationRepair.RepairFromManifest(install));
            Assert.Equal(original, File.ReadAllText(manifest));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { File.SetUnixFileMode(directory, originalMode); }

        Assert.Equal(1, GogLinuxInstallRelocationRepair.RepairFromManifest(install));
        Assert.Contains("game &amp; special", File.ReadAllText(manifest), StringComparison.Ordinal);
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string original, string link);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);
}
