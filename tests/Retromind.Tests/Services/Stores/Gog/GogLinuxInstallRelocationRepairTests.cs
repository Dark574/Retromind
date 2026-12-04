using System.Runtime.InteropServices;
using System.Xml;
using Retromind.Services.Stores;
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
    [InlineData(false)]
    [InlineData(true)]
    public void RepairFromManifest_AcceptsLiteralAmpersandsInMojoSetupLabels(bool relocated)
    {
        using var root = new TemporaryDirectory();
        var installRoot = root.CreateDirectory("game");
        var previousRoot = relocated ? root.GetPath("previous game") : installRoot;
        const string manifest = """
            <product name="Grüße aus 東京 &amp; Köln" desc="Love & Sex: Second Base" root="{0}">
              <!-- <option name="A&B" /> -->
              <component><option name='A&B &lt; &quot; &#38; &#x26; &apos;' /></component>
              <info><![CDATA[<option name="A&B" />]]></info>
            </product>
            """;
        var xmlPath = root.CreateFile("game/.mojosetup/manifest/Test.xml", string.Format(manifest, previousRoot));
        var luaPath = root.CreateFile("game/.mojosetup/manifest/Test.lua", $"return {{ root = \"{previousRoot}\" }}");

        var changed = GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot);

        Assert.Equal(relocated ? 2 : 0, changed);
        Assert.Equal(string.Format(manifest, installRoot), File.ReadAllText(xmlPath));
        Assert.Equal($"return {{ root = \"{installRoot}\" }}", File.ReadAllText(luaPath));
    }

    [Theory]
    [InlineData("M&#xFC;nchen&#38;東京", "A&amp;B")]
    [InlineData("M&#xFC;nchen&#38;東京", "A&B")]
    [InlineData("München&東京", "A&amp;B")]
    public void RepairInstallerOutput_RelocatesPathsAndPreservesUnicodeAndEntities(string stagingAttribute, string label)
    {
        using var root = new TemporaryDirectory();
        const string stagingName = "München&東京";
        const string destinationName = "Köln & Łódź";
        var staging = root.CreateDirectory(stagingName);
        var destination = root.CreateDirectory(destinationName);
        var encodedStaging = staging.Replace(stagingName, stagingAttribute, StringComparison.Ordinal);
        var stagingFileReference = stagingAttribute == stagingName
            ? staging.Replace("&", "&amp;", StringComparison.Ordinal)
            : encodedStaging;
        var encodedDestination = destination.Replace(destinationName, "Köln &amp; Łódź", StringComparison.Ordinal);
        const string manifest = """
            <product name="Grüße &amp; Spaß &lt; &quot; &#x1F3AE;" root='{0}'>
              <option name='{1}'><file>{2}/bücher&#46;dat</file></option>
            </product>
            """;
        var xmlPath = root.CreateFile($"{stagingName}/.mojosetup/manifest/Test.xml",
            string.Format(manifest, encodedStaging, label, stagingFileReference));
        var luaPath = root.CreateFile($"{stagingName}/.mojosetup/manifest/Test.lua", $"return {{ root = \"{staging}\" }}");
        var source = StoreMutationSafety.CaptureInstallDirectory(staging, removeRoot: false);

        var changed = GogLinuxInstallRelocationRepair.RepairInstallerOutput(source, destination, staging, CancellationToken.None);
        var repeated = GogLinuxInstallRelocationRepair.RepairInstallerOutput(source, destination, staging, CancellationToken.None);

        Assert.Equal(2, changed);
        Assert.Equal(0, repeated);
        Assert.Equal(string.Format(manifest, encodedDestination, label, encodedDestination), File.ReadAllText(xmlPath));
        Assert.Equal($"return {{ root = \"{destination}\" }}", File.ReadAllText(luaPath));
    }

    [Theory]
    [InlineData("""<option></product>""")]
    [InlineData("""<option>A&B</option></product>""")]
    [InlineData("""<option name="&undefined;" /></product>""")]
    [InlineData("""<option name="&#0;" /></product>""")]
    public void RepairFromManifest_RejectsOtherMalformedXml(string tail)
    {
        using var root = new TemporaryDirectory();
        var installRoot = root.CreateDirectory("game");
        var manifest = """<product desc="A&B" root="/old/game">""" + tail;
        var path = root.CreateFile("game/.mojosetup/manifest/Test.xml", manifest);

        var error = Assert.Throws<IOException>(() => GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot));

        Assert.IsType<XmlException>(error.InnerException);
        Assert.Equal(manifest, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("""<!DOCTYPE product>""", "A&amp;B", "")]
    [InlineData("""<!DOCTYPE product [<!ENTITY label "value">]>""", "A&B", "&label;")]
    [InlineData("""<!DOCTYPE product SYSTEM "urn:retromind:mojosetup-test">""", "A&B", "")]
    [InlineData("""<!DOCTYPE product [<!ENTITY label SYSTEM "urn:retromind:mojosetup-test">]>""", "A&B", "&label;")]
    public void RepairFromManifest_ProhibitsDocumentTypeDeclarations(string declaration, string label, string content)
    {
        using var root = new TemporaryDirectory();
        var installRoot = root.CreateDirectory("game");
        var manifest = declaration + $"""<product desc="{label}" root="/old/game">{content}</product>""";
        var path = root.CreateFile("game/.mojosetup/manifest/Test.xml", manifest);

        var error = Assert.Throws<IOException>(() => GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot));

        Assert.IsType<XmlException>(error.InnerException);
        Assert.Equal(manifest, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("relative/game")]
    [InlineData("/")]
    public void RepairFromManifest_RejectsInvalidRootAfterReadingLiteralAmpersands(string productRoot)
    {
        using var root = new TemporaryDirectory();
        var installRoot = root.CreateDirectory("game");
        var manifest = $"""<product desc="A&B" root="{productRoot}" />""";
        var path = root.CreateFile("game/.mojosetup/manifest/Test.xml", manifest);

        Assert.Throws<IOException>(() => GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot));

        Assert.Equal(manifest, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairFromManifest_RejectsConflictingRootsAfterReadingLiteralAmpersands(bool conflictBetweenFiles)
    {
        using var root = new TemporaryDirectory();
        var installRoot = root.CreateDirectory("game");
        var manifest = conflictBetweenFiles
            ? """<product desc="A&B" root="/old/game" />"""
            : """<product desc="A&B" root="/old/game"><product root="/other/game" /></product>""";
        var lua = conflictBetweenFiles ? """return { root = "/other/game" }""" : """return { root = "/old/game" }""";
        var xmlPath = root.CreateFile("game/.mojosetup/manifest/Test.xml", manifest);
        var luaPath = root.CreateFile("game/.mojosetup/manifest/Test.lua", lua);

        Assert.Throws<IOException>(() => GogLinuxInstallRelocationRepair.RepairFromManifest(installRoot));

        Assert.Equal(manifest, File.ReadAllText(xmlPath));
        Assert.Equal(lua, File.ReadAllText(luaPath));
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
