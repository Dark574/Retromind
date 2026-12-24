using System.Buffers.Binary;
using System.Text.Json;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchLaunchTargetTests
{
    [Fact]
    public void F28J01_BrowserChoicesPreferAnIndexAndRespectExplicitActionsAndDocumentation()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("Game/INDEX.HTML", "<!doctype html><html><script></script></html>");
        root.CreateFile("Other/Play ä.htm", "<!doctype html><html><canvas></canvas></html>");
        root.CreateFile("docs/index.html", "<html><script></script></html>");
        root.CreateFile("Manual.html", "<html><script></script></html>");
        root.CreateFile("Not.html", "Not HTML");
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(root.RootPath);
        var options = ItchLaunchTarget.Find(directory, ItchPlatform.Browser);
        Assert.Equal(["Game/INDEX.HTML", "Other/Play ä.htm"], options.Select(option => option.Path));
        Assert.Null(ItchLaunchTarget.AutomaticChoice(options));

        root.CreateFile(".itch.toml", """
            [[actions]]
            path = "Other/Play ä.htm"
            platform = "html"
            name = "play"
            [[actions]]
            path = "https://example.invalid"
            platform = "html"
            """);
        options = ItchLaunchTarget.Find(directory, ItchPlatform.Browser);
        Assert.Equal("Other/Play ä.htm", ItchLaunchTarget.AutomaticChoice(options)?.Path);
    }

    [Fact]
    public void F28J01_NativeExecutableIsNotDisplacedByHtmlManualAndMixedGamesRequireAChoice()
    {
        using var root = new TemporaryDirectory();
        Pe(root.GetPath("Game.exe"));
        root.CreateFile("Manual.html", "<html><script></script></html>");
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(root.RootPath);
        var native = ItchLaunchTarget.AutomaticChoice(ItchLaunchTarget.Find(directory, "windows", includeBrowser: true));
        Assert.Equal(ItchExecutableKind.Windows, native?.Kind);
        root.CreateFile("Alternative.html", "<html><canvas></canvas></html>");
        Assert.Null(ItchLaunchTarget.AutomaticChoice(ItchLaunchTarget.Find(directory, "windows", includeBrowser: true)));
    }

    [Theory]
    [InlineData("html", false, true)]
    [InlineData("default", true, true)]
    [InlineData("documentation", true, false)]
    [InlineData("default", false, false)]
    public void F28J01_ProviderHtmlOffersRequireAppropriateMetadata(string type, bool browserGame, bool supported)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { id = 42, storage = "hosted", filename = "game.zip", type }));
        var upload = ItchUpload.Parse(json.RootElement, browserGame);
        Assert.Equal(supported, upload.CanTransfer);
        Assert.Equal(supported, upload.MatchesPlatform(ItchPlatform.Browser));
        Assert.False(upload.Linux);
        Assert.False(upload.Windows);
    }

    [Fact]
    public void DwarfFortressPrefersTheScriptThatSuppliesItsLibraryPath()
    {
        using var temp = new TemporaryDirectory();
        Elf(temp.GetPath("dwarfort"));
        // Models the call and runtime setup visible in Dwarf Fortress issue 13323.
        temp.CreateFile("run_df", """
            #!/bin/sh
            DF_DIR=$(dirname "$0")
            cd "$DF_DIR"
            LD_LIBRARY_PATH="${LD_LIBRARY_PATH:+$LD_LIBRARY_PATH:}${DF_DIR}" ./dwarfort "$@"
            """);
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);

        var targets = ItchLaunchTarget.Find(root, "linux");
        Assert.Equal(["run_df", "dwarfort"], targets.Select(target => target.Path));
        Assert.Equal(ItchExecutableKind.Script, targets[0].Kind);
        Assert.Equal("dwarfort", targets[0].Wraps);
        Assert.Equal("run_df", ItchLaunchTarget.AutomaticChoice(targets)?.Path);
        Assert.Equal("", targets[0].Directory);
    }

    [Fact]
    public void LaunchersWithUnclearBehaviorDoNotRunDuringDetection()
    {
        using var temp = new TemporaryDirectory();
        var bin = temp.CreateDirectory("bin");
        Elf(Path.Combine(bin, "game"));
        temp.CreateFile("launcher", """
            #!/bin/sh
            touch detection-ran
            export LD_LIBRARY_PATH="./lib"
            exec ./bin/game "$@"
            """);
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var targets = ItchLaunchTarget.Find(root, "linux");
        Assert.Equal("bin/game", targets[0].Path);
        Assert.Equal("bin", targets[0].Directory);
        Assert.Null(Assert.Single(targets, target => target.Path == "launcher").Wraps);
        Assert.Null(ItchLaunchTarget.AutomaticChoice(targets));
        Assert.False(File.Exists(temp.GetPath("detection-ran")));
    }

    [Fact]
    public void TwoIndependentGamesRemainSelectableWithAnExplainedRecommendation()
    {
        using var temp = new TemporaryDirectory();
        Elf(temp.GetPath("game"));
        Elf(temp.GetPath("alternate"));
        temp.CreateFile("start.sh", "#!/bin/sh\nexport LD_LIBRARY_PATH='./lib'\nexec ./game \"$@\"\n");
        var result = ItchLaunchTarget.Find(StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath), "linux");
        Assert.Equal(3, result.Count);
        Assert.Null(ItchLaunchTarget.AutomaticChoice(result));
        Assert.Equal("start.sh", result[0].Path);
        Assert.Equal("game", result[0].Wraps);
        var text = DesktopItchWorkflow.DescribeLaunchTarget(result[0], recommended: true);
        Assert.Contains("start.sh", text);
        Assert.Contains("game", text);
        Assert.NotEmpty(DesktopItchWorkflow.DescribeLaunchTarget(result[1], recommended: false));
    }

    [Fact]
    public void ManifestKeepsArgumentsAndWorkingDirectoryWithoutAuthorizingUnsafeActions()
    {
        using var temp = new TemporaryDirectory();
        var bin = temp.CreateDirectory("bin");
        temp.CreateDirectory("assets");
        Elf(Path.Combine(bin, "game"));
        Elf(Path.Combine(bin, "isolated"));
        Elf(Path.Combine(bin, "extra"));
        temp.CreateFile(".itch.toml", """
            [[actions]] # declared launcher
            name = 'play'
            path = './bin/game'
            platform = 'linux'
            workingDirectory = './assets'
            args = [
                '--profile',
                "local # test", # kept verbatim
            ]
            [[actions]]
            name = "isolated"
            path = "bin/isolated"
            sandbox = true # requires sandbox
            [[actions]]
            path = "../outside"
            [[actions]]
            path = "bin/extra"
            platform = "windows"
            """);
        var result = ItchLaunchTarget.Find(StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath), "linux");
        Assert.DoesNotContain(result, target => target.Path == "bin/isolated");
        Assert.Contains(result, target => target.Path == "bin/extra" && !target.Declared);
        var game = ItchLaunchTarget.AutomaticChoice(result);
        Assert.NotNull(game);
        Assert.Equal("bin/game", game.Path);
        Assert.Equal("assets", game.Directory);
        Assert.Equal(["--profile", "local # test"], game.Arguments);
    }

    [Fact]
    public void WindowsTargetsUseValidatedMetadataAndKeepHelpersBelowTheGame()
    {
        using var temp = new TemporaryDirectory();
        Pe(temp.GetPath("Game.exe"));
        Pe(temp.GetPath("Other.exe"));
        Pe(temp.GetPath("UnityCrashHandler64.exe"));
        Pe(temp.GetPath("setup.exe"));
        temp.CreateFile("fake.exe", "not an executable");
        using var upload = JsonDocument.Parse("""
            {"launchTargets":[{"path":"Game.exe","flavor":"windows","size":96},
              {"path":"fake.exe","flavor":"windows"},{"path":"../escape.exe","flavor":"windows"}]}
            """);
        var result = ItchLaunchTarget.Find(StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath),
            "windows", ItchLaunchHint.Parse(upload.RootElement));
        Assert.Equal(["Game.exe", "Other.exe", "UnityCrashHandler64.exe", "setup.exe"], result.Select(target => target.Path));
        Assert.Equal(ItchExecutableKind.Windows, result[0].Kind);
        Assert.True(result[0].InProviderAnalysis);
        Assert.True(result[2].Helper);
        Assert.True(result[3].Blocked);
        Assert.Null(ItchLaunchTarget.AutomaticChoice(result));
    }

    [Fact]
    public void LaunchHintsFitInTheBoundedPackageReceipt()
    {
        using var temp = new TemporaryDirectory();
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var folder = new string('ä', 180);
        var entries = Enumerable.Range(1, 128).Select(index => new { path = $"{folder}/{folder}-{index}", flavor = "linux" });
        using var upload = JsonDocument.Parse(JsonSerializer.Serialize(new { launchTargets = entries }));
        var hints = ItchLaunchHint.Parse(upload.RootElement);
        Assert.NotNull(hints);
        Assert.InRange(hints.Length, 1, 127);
        var path = temp.GetPath("package.json");
        ItchPackageTransfer.WriteRecord(root, path, new ItchLocalPackage(1, new string('A', 64), hints));
        Assert.Equal(hints, ItchInstallation.ReadPackage(root)?.LaunchTargets);
    }

    private static void Elf(string path)
    {
        var header = new byte[64];
        "\u007fELF"u8.CopyTo(header);
        header[4] = 2;
        header[5] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(16), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(18), 62);
        File.WriteAllBytes(path, header);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void Pe(string path)
    {
        var header = new byte[96];
        "MZ"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(60), 64);
        "PE\0\0"u8.CopyTo(header.AsSpan(64));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(68), 0x8664);
        File.WriteAllBytes(path, header);
    }
}
