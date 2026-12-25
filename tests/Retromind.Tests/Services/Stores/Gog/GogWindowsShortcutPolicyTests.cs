using System.Diagnostics;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogWindowsShortcutPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public void ApplyInstallerEnvironment_DisablesWineMenuBuilderWhenBothOptionsAreOff()
    {
        var startInfo = new ProcessStartInfo();
        startInfo.Environment["WINEDLLOVERRIDES"] = "winhttp=n,b";

        GogWindowsShortcutPolicy.ApplyInstallerEnvironment(startInfo, false, false);

        Assert.Equal(
            "winhttp=n,b;winemenubuilder.exe=d",
            startInfo.Environment["WINEDLLOVERRIDES"]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ApplyInstallerEnvironment_KeepsWineMenuBuilderForRequestedIntegration(
        bool createDesktopShortcut,
        bool createStartMenuShortcuts)
    {
        var startInfo = new ProcessStartInfo();

        GogWindowsShortcutPolicy.ApplyInstallerEnvironment(
            startInfo,
            createDesktopShortcut,
            createStartMenuShortcuts);

        Assert.False(startInfo.Environment.ContainsKey("WINEDLLOVERRIDES"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void RemoveUnwantedExports_RequiresNewExportAndExactGameInSharedPrefix(bool desktop, bool menu)
    {
        var prefix = Path.Combine(_root, "prefix");
        var home = Path.Combine(_root, "home");
        var dataHome = Path.Combine(home, ".local", "share");
        var desktopDirectory = Path.Combine(prefix, "drive_c", "users", "tester", "Desktop");
        var menuDirectory = Path.Combine(dataHome, "applications", "wine");
        Directory.CreateDirectory(desktopDirectory);
        Directory.CreateDirectory(menuDirectory);
        var install = Directory.CreateDirectory(Path.Combine(_root, "installed game")).FullName;
        var game = Path.Combine(install, "game.exe");
        var otherGame = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "other game")).FullName, "game.exe");
        File.WriteAllText(game, "installed");
        File.WriteAllText(otherGame, "other game");
        var existing = WriteDesktopFile(menuDirectory, "Existing.desktop", prefix, otherGame);
        var existingDesktop = WriteDesktopFile(desktopDirectory, "Existing.desktop", prefix, game);
        var environment = new Dictionary<string, string?> { ["HOME"] = home, ["XDG_DATA_HOME"] = dataHome };
        var before = GogWindowsShortcutPolicy.CaptureExports(prefix, desktop, menu, environment);

        WriteDesktopFile(menuDirectory, "Existing.desktop", prefix, game);
        var newDesktop = WriteDesktopFile(desktopDirectory, "New.desktop", prefix, game);
        var newMenu = WriteDesktopFile(menuDirectory, "New.desktop", prefix, game);
        var unrelated = WriteDesktopFile(menuDirectory, "Other Game.desktop", prefix, otherGame);
        var wrongPrefix = WriteDesktopFile(desktopDirectory, "Other Prefix.desktop", prefix + "2", game);
        var ambiguous = WriteDesktopFile(menuDirectory, "Relative.desktop", prefix, "game.exe");

        var removed = GogWindowsShortcutPolicy.RemoveUnwantedExports(before, prefix, install, "/usr/bin/wine");

        Assert.Equal(1, removed);
        Assert.Equal(desktop, File.Exists(newDesktop));
        Assert.Equal(menu, File.Exists(newMenu));
        Assert.All(new[] { existing, existingDesktop, unrelated, wrongPrefix, ambiguous }, path => Assert.True(File.Exists(path)));

        // The surviving export is also pre-existing on a subsequent installer attempt.
        var retry = GogWindowsShortcutPolicy.CaptureExports(prefix, false, false, environment);
        Assert.Equal(0, GogWindowsShortcutPolicy.RemoveUnwantedExports(retry, prefix, install, "/usr/bin/wine"));
    }

    [Fact]
    public void CaptureExports_PreservesAnExternalShortcutDirectoryAliasedUnderWine()
    {
        var prefix = Directory.CreateDirectory(Path.Combine(_root, "prefix")).FullName;
        var home = Path.Combine(_root, "home");
        var dataHome = Path.Combine(home, ".local", "share");
        var applications = Directory.CreateDirectory(Path.Combine(dataHome, "applications")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(applications, "wine"), outside);
        var install = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var game = Path.Combine(install, "game.exe");
        File.WriteAllText(game, "game");
        var before = GogWindowsShortcutPolicy.CaptureExports(prefix, true, false,
            new Dictionary<string, string?> { ["HOME"] = home, ["XDG_DATA_HOME"] = dataHome });
        var shortcut = WriteDesktopFile(outside, "Export.desktop", prefix, game);
        Assert.Equal(0, GogWindowsShortcutPolicy.RemoveUnwantedExports(before, prefix, install, "/usr/bin/wine"));
        Assert.True(File.Exists(shortcut));
    }

    private static string WriteDesktopFile(string directory, string name, string prefix, string executable)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, $"[Desktop Entry]\nExec=env \"WINEPREFIX={prefix}\" wine \"{executable}\"\n");
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
