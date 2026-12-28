using Retromind.Helpers;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Helpers;

public sealed class AppPathsThemeSyncTests
{
    [Fact]
    public void EnsurePortableThemeDirectory_UpdatesThroughValidatedSwap()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "old theme", includeLegacyFile: true);
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), "new shipped theme content");
        File.Delete(Path.Combine(shippedDir, "legacy.txt"));
        File.WriteAllText(Path.Combine(shippedDir, "new.txt"), "new asset");

        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        Assert.Equal("new shipped theme content", File.ReadAllText(Path.Combine(targetDir, "theme.axaml")));
        Assert.False(File.Exists(Path.Combine(targetDir, "legacy.txt")));
        Assert.True(File.Exists(Path.Combine(targetDir, "new.txt")));
        var paths = AppPaths.GetThemeUpdatePaths(targetDir);
        Assert.False(Directory.Exists(paths.TransactionDirectory));
    }

    [Fact]
    public void EnsurePortableThemeDirectory_WhenStagingCannotBeCreated_KeepsInstalledTheme()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "old theme");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);
        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), "new shipped theme content");

        var paths = AppPaths.GetThemeUpdatePaths(targetDir);
        Directory.CreateDirectory(paths.TransactionDirectory);
        File.WriteAllText(paths.StagingDirectory, "blocks staging directory creation");

        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        Assert.Equal("old theme", File.ReadAllText(Path.Combine(targetDir, "theme.axaml")));
    }

    [Fact]
    public void EnsurePortableThemeDirectory_WhenFirstInstallStagingFails_DoesNotPublishPartialTheme()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "shipped theme");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        var paths = AppPaths.GetThemeUpdatePaths(targetDir);
        Directory.CreateDirectory(paths.TransactionDirectory);
        File.WriteAllText(paths.StagingDirectory, "blocks staging directory creation");

        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        Assert.False(Directory.Exists(targetDir));
    }

    [Fact]
    public void EnsurePortableThemeDirectory_RecoversInterruptedSwapBeforeSyncing()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "installed theme");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        var paths = AppPaths.GetThemeUpdatePaths(targetDir);
        Directory.CreateDirectory(paths.TransactionDirectory);
        Directory.Move(targetDir, paths.BackupDirectory);
        Directory.CreateDirectory(paths.StagingDirectory);
        File.WriteAllText(Path.Combine(paths.StagingDirectory, "theme.axaml"), "partial update");

        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        Assert.Equal("installed theme", File.ReadAllText(Path.Combine(targetDir, "theme.axaml")));
        Assert.False(Directory.Exists(paths.TransactionDirectory));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("backup")]
    [InlineData("staging")]
    public void EnsurePortableThemeDirectory_PreservesTargetsOfLinkedTransactionDirectories(string which)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shipped = CreateShippedTheme(temp, "shipped theme");
        var target = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableThemeDirectory(shipped, target);
        var outside = temp.CreateFile("outside/theme.axaml", "external layout");
        var transaction = AppPaths.GetThemeUpdatePaths(target);
        var link = which switch
        {
            "root" => Path.GetDirectoryName(transaction.TransactionDirectory)!,
            "backup" => transaction.BackupDirectory,
            _ => transaction.StagingDirectory
        };
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(outside)!);
        File.WriteAllText(Path.Combine(shipped, "theme.axaml"), "updated layout");

        AppPaths.EnsurePortableThemeDirectory(shipped, target);

        Assert.Equal("external layout", File.ReadAllText(outside));
        Assert.Equal("shipped theme", File.ReadAllText(Path.Combine(target, "theme.axaml")));
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }

    [Fact]
    public void EnsurePortableThemeDirectory_PreservesUserModifiedTheme()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "old theme");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        File.WriteAllText(Path.Combine(targetDir, "theme.axaml"), "user customization");
        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), "new shipped theme content");

        AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);

        Assert.Equal("user customization", File.ReadAllText(Path.Combine(targetDir, "theme.axaml")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ArtworkSyncPreservesEditsEvenWhenMetadataMatches(bool changeImage, bool oldManifest)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shipped = temp.CreateDirectory("Shipped", "Themes", "Arcade");
        var target = Path.Combine(AppPaths.ThemesRoot, "Arcade");
        File.WriteAllText(Path.Combine(shipped, "theme.axaml"), "stock");
        File.WriteAllText(Path.Combine(shipped, "cabinet.png"), "image");
        AppPaths.EnsurePortableThemeDirectory(shipped, target);

        if (oldManifest)
        {
            var manifest = Path.Combine(target, ".retromind-theme.json");
            var content = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            Assert.True(content.Remove("InstalledContentHash"));
            File.WriteAllText(manifest, content.ToJsonString());
        }

        var modified = Path.Combine(target, changeImage ? "cabinet.png" : "theme.axaml");
        var timestamp = File.GetLastWriteTimeUtc(modified);
        File.WriteAllText(modified, "edits");
        File.SetLastWriteTimeUtc(modified, timestamp);
        File.WriteAllText(Path.Combine(shipped, "theme.axaml"), "updated layout");
        File.Move(Path.Combine(shipped, "cabinet.png"), Path.Combine(shipped, "cabinet.webp"));

        AppPaths.EnsurePortableThemeDirectory(shipped, target);

        Assert.Equal("edits", File.ReadAllText(modified));
        Assert.True(File.Exists(Path.Combine(target, "cabinet.png")));
        Assert.False(File.Exists(Path.Combine(target, "cabinet.webp")));
    }

    [Fact]
    public void DefaultThemeSync_UsesContentsEvenWhenTimestampsChange()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "stock theme");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableDefaultTheme(shippedDir, targetDir);
        var layout = Path.Combine(targetDir, "theme.axaml");
        File.SetLastWriteTimeUtc(layout, DateTime.UnixEpoch);
        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), "updated theme");

        AppPaths.EnsurePortableDefaultTheme(shippedDir, targetDir);

        Assert.Equal("updated theme", File.ReadAllText(layout));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{broken")]
    [InlineData("legacy")]
    [InlineData("managed")]
    public void DefaultThemeSync_PreservesCustomLayoutWithSameFileMetadata(string? manifest)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "stock!");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        if (manifest == "legacy")
            AppPaths.EnsurePortableThemeDirectory(shippedDir, targetDir);
        else
            AppPaths.EnsurePortableDefaultTheme(shippedDir, targetDir);

        var manifestPath = Path.Combine(targetDir, ".retromind-theme.json");
        if (manifest == null)
            File.Delete(manifestPath);
        else if (manifest == "{broken")
            File.WriteAllText(manifestPath, manifest);
        var layout = Path.Combine(targetDir, "theme.axaml");
        var installedTime = File.GetLastWriteTimeUtc(layout);
        File.WriteAllText(layout, "custom");
        File.SetLastWriteTimeUtc(layout, installedTime);
        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), "updated theme");

        AppPaths.EnsurePortableDefaultTheme(shippedDir, targetDir);

        Assert.Equal("custom", File.ReadAllText(layout));
    }

    [Fact]
    public void DefaultThemeSync_PreservesLocalAssetsBesideTheLayout()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shippedDir = CreateShippedTheme(temp, "stock layout");
        var targetDir = Path.Combine(AppPaths.ThemesRoot, "Default");
        AppPaths.EnsurePortableDefaultTheme(shippedDir, targetDir);
        var localAsset = temp.CreateFile("Themes/Default/Art/custom.png", "local");
        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), "updated theme");

        AppPaths.EnsurePortableDefaultTheme(shippedDir, targetDir);

        Assert.Equal("stock layout", File.ReadAllText(Path.Combine(targetDir, "theme.axaml")));
        Assert.Equal("local", File.ReadAllText(localAsset));
    }

    [Fact]
    public void SystemHostSync_UpdatesManagedRootWithoutReplacingCustomSubtheme()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var shipped = temp.CreateDirectory("Shipped", "System");
        var target = Path.Combine(AppPaths.ThemesRoot, "System");
        File.WriteAllText(Path.Combine(shipped, "theme.axaml"), "first system navigator");
        AppPaths.EnsurePortableSystemHost(shipped, target);
        var custom = temp.CreateFile("Themes/System/C64/theme.axaml", "custom C64");
        File.WriteAllText(Path.Combine(shipped, "theme.axaml"), "second system navigator");

        AppPaths.EnsurePortableSystemHost(shipped, target);

        Assert.Equal("second system navigator", File.ReadAllText(Path.Combine(target, "theme.axaml")));
        Assert.Equal("custom C64", File.ReadAllText(custom));

        File.WriteAllText(Path.Combine(target, "theme.axaml"), "custom system navigator");
        AppPaths.EnsurePortableSystemHost(shipped, target);
        Assert.Equal("custom system navigator", File.ReadAllText(Path.Combine(target, "theme.axaml")));
    }

    [Fact]
    public void SystemResourceSync_RestoresMissingPackBesideLocallyEditedPack()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        temp.CreateFile("Shipped/SystemResources/First/system.json", "first pack");
        temp.CreateFile("Shipped/SystemResources/Second/system.json", "second pack");
        AppPaths.EnsureShippedSystemResources(temp.GetPath("Shipped"));
        var first = temp.GetPath("Themes", "SystemResources", "First", "system.json");
        var second = temp.GetPath("Themes", "SystemResources", "Second", "system.json");
        File.WriteAllText(first, "local edits");
        Directory.Move(Path.GetDirectoryName(second)!, temp.GetPath("Missing"));

        AppPaths.EnsureShippedSystemResources(temp.GetPath("Shipped"));

        Assert.Equal("local edits", File.ReadAllText(first));
        Assert.Equal("second pack", File.ReadAllText(second));
    }

    private static string CreateShippedTheme(
        TemporaryDirectory temp,
        string themeContent,
        bool includeLegacyFile = false)
    {
        var shippedDir = temp.CreateDirectory("Shipped", "Default");
        File.WriteAllText(Path.Combine(shippedDir, "theme.axaml"), themeContent);
        if (includeLegacyFile)
            File.WriteAllText(Path.Combine(shippedDir, "legacy.txt"), "legacy asset");

        return shippedDir;
    }

    private static EnvironmentVariableScope UseDataRoot(string rootPath)
        => new(
            ("APPIMAGE", Path.Combine(rootPath, "Retromind.AppImage")),
            ("APPDIR", null));
}
