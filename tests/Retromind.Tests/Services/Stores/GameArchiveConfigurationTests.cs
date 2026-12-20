using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores;

public sealed class GameArchiveConfigurationTests
{
    [Fact]
    public void DirectAccessDependsOnConfigurationRatherThanAutomaticArchivingOrConnection()
    {
        using var temp = new TemporaryDirectory();
        var empty = new DownloadSettings();
        Assert.False(GameArchiveConfiguration.IsConfigured(empty, temp.RootPath));
        Assert.False(GameArchiveConfiguration.IsConfigured(empty with { KeepGogInstallers = true }, temp.RootPath));
        foreach (var settings in new[]
        {
            empty with { GameArchiveRoot = "Missing" },
            empty with { GogArchiveDirectory = "Missing" },
            empty with { GogArchiveIdentity = "historic" },
            empty with { ItchArchiveDirectory = "Missing" },
            empty with { ItchArchiveIdentity = Guid.NewGuid() },
            empty with { LocalArchiveIdentity = Guid.NewGuid() }
        })
            Assert.True(GameArchiveConfiguration.IsConfigured(settings, temp.RootPath));
        Assert.False(Directory.Exists(temp.GetPath("Missing")));

        temp.CreateDirectory("GogOfflineInstallers");
        Assert.True(GameArchiveConfiguration.IsConfigured(empty, temp.RootPath));
        Directory.Delete(temp.GetPath("GogOfflineInstallers"));
        temp.CreateFile(LocalArchiveStore.ProfileBindingName, "historical binding");
        Assert.True(GameArchiveConfiguration.IsConfigured(empty, temp.RootPath));
    }

    [Fact]
    public async Task SinglePortableRootPreservesProviderIdentitiesAndForeignFilesAfterRestart()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var path = temp.GetPath("Meine Spiele 世界");
        var settings = new DownloadSettings();
        Assert.Equal(GameArchiveConnection.Unconfigured, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.False(Directory.Exists(path));
        var foreign = temp.CreateFile("Meine Spiele 世界/README.txt", "keep me");
        var installer = temp.CreateFile("Meine Spiele 世界/GOG/Adventure/setup.sh", "original");
        settings = GameArchiveConfiguration.Confirm(settings, path, temp.RootPath, portable: true);
        Assert.Equal("Meine Spiele 世界", settings.GameArchiveRoot);
        Assert.Null(settings.GogArchiveDirectory);
        Assert.Null(settings.ItchArchiveDirectory);
        Assert.Equal(GameArchiveConnection.Available, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.False(File.Exists(temp.GetPath(LocalArchiveStore.ProfileBindingName)));
        var target = GogArchiveTarget.Capture(settings);
        Assert.Equal(target, GogArchiveTarget.Capture(target.ToSelection()));
        var persisted = JsonSerializer.Serialize(settings);
        settings = JsonSerializer.Deserialize<DownloadSettings>(persisted)!;
        Assert.Equal(target, GogArchiveTarget.Capture(settings));
        Assert.Equal(settings.GogArchiveIdentity, GameArchiveConfiguration.Confirm(settings, path, temp.RootPath, true).GogArchiveIdentity);
        var afterCancel = GameArchiveConfiguration.Confirm(new(), path, temp.RootPath, true);
        Assert.Equal(settings.GogArchiveIdentity, afterCancel.GogArchiveIdentity);
        Assert.Equal(settings.ItchArchiveIdentity, afterCancel.ItchArchiveIdentity);
        Assert.Equal(settings.LocalArchiveIdentity, afterCancel.LocalArchiveIdentity);
        var volume = GogArchiveVolume.Validate(settings);
        Assert.Equal(temp.GetPath("Meine Spiele 世界/GOG"), volume.Root);
        var itch = new ItchArchiveStore(temp.RootPath);
        Assert.Equal(settings.ItchArchiveIdentity, itch.Current(settings).Id);
        Assert.Empty(itch.Browse(settings).Packages);
        var local = new LocalArchiveStore(temp.RootPath, sharedSettings: settings);
        Assert.Equal(settings.LocalArchiveIdentity, (await local.BrowseAsync())!.Archive);
        Assert.Equal("keep me", File.ReadAllText(foreign));
        Assert.Equal("original", File.ReadAllText(installer));
        Assert.Equal(GameArchiveConnection.Different,
            Assert.Throws<GameArchiveConfigurationException>(() => GameArchiveConfiguration.Confirm(settings, "Other", temp.RootPath, true)).Connection);
        Assert.False(Directory.Exists(temp.GetPath("Other")));
    }

    [Fact]
    public async Task MissingAndSubstitutedRootCannotBeRecreatedOrRead()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = GameArchiveConfiguration.Confirm(new(), "Archive", temp.RootPath, true);
        Directory.Move(temp.GetPath("Archive"), temp.GetPath("Disconnected"));
        Assert.Equal(GameArchiveConnection.Missing, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.True(GameArchiveConfiguration.IsConfigured(settings with { KeepGogInstallers = false }, temp.RootPath));
        Assert.Throws<GogArchiveVolumeException>(() => GogArchiveVolume.Validate(settings));
        Assert.Throws<ItchException>(() => new ItchArchiveStore(temp.RootPath).Current(settings));
        await Assert.ThrowsAsync<LocalArchiveException>(() => new LocalArchiveStore(temp.RootPath, sharedSettings: settings).PrepareFolderAsync());
        Assert.False(Directory.Exists(temp.GetPath("Archive")));
        temp.CreateDirectory("Archive");
        Assert.Equal(GameArchiveConnection.Different, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.Empty(Directory.GetFileSystemEntries(temp.GetPath("Archive")));
        Directory.Delete(temp.GetPath("Archive"));
        Directory.Move(temp.GetPath("Disconnected"), temp.GetPath("Archive"));
        Assert.Equal(GameArchiveConnection.Available, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.Equal(settings.LocalArchiveIdentity, (await new LocalArchiveStore(temp.RootPath, sharedSettings: settings).BrowseAsync())!.Archive);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("link")]
    [InlineData("escape")]
    [InlineData("library")]
    public void InvalidPathsCannotInitializeProviders(string kind)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var path = "Archive";
        switch (kind)
        {
            case "file": temp.CreateFile("Archive/GOG", "foreign"); break;
            case "link":
                temp.CreateDirectory("Archive");
                Directory.CreateSymbolicLink(temp.GetPath("Archive/GOG"), temp.CreateDirectory("Other"));
                break;
            case "escape": path = "../Archive"; break;
            case "library": path = "Library/Archive"; break;
        }
        Assert.ThrowsAny<IOException>(() => GameArchiveConfiguration.Confirm(new(), path, temp.RootPath, true));
        Assert.False(Directory.Exists(temp.GetPath("Archive/itch.io")));
        Assert.False(Directory.Exists(temp.GetPath("Archive/Lokal")));
    }

    [Fact]
    public void LegacySelectionAndConsentRemainBoundAndBlockSilentMigration()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var old = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "PC Installer", KeepGogInstallers = true });
        old = GogArchiveVolume.Validate(old).AllowFutureCleanup(old);
        var target = GogArchiveTarget.Capture(old);
        Assert.Equal(GameArchiveConnection.Legacy, GameArchiveConfiguration.Observe(old, temp.RootPath));
        Assert.Equal(GameArchiveConnection.Legacy,
            Assert.Throws<GameArchiveConfigurationException>(() => GameArchiveConfiguration.Confirm(old, "New", temp.RootPath, true)).Connection);
        Assert.False(Directory.Exists(temp.GetPath("New")));
        Assert.Equal(target, GogArchiveTarget.Capture(old));
        Assert.True(GogArchiveVolume.Validate(old).HasCleanupConsent(old));
    }

    [Fact]
    public async Task PortableProfileRenameRetainsTheRelativeRootAndConsent()
    {
        using var temp = new TemporaryDirectory();
        var profile = temp.CreateDirectory("Profile");
        DownloadSettings settings;
        using (new EnvironmentVariableScope(("APPIMAGE", Path.Combine(profile, "Retromind.AppImage")), ("APPDIR", null)))
        {
            settings = GameArchiveConfiguration.Confirm(new(), "Spielearchiv", profile, true);
            settings = GogArchiveVolume.Validate(settings).AllowFutureCleanup(settings);
        }
        var moved = temp.GetPath("Moved Profile");
        Directory.Move(profile, moved);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(moved, "Retromind.AppImage")), ("APPDIR", null));
        Assert.Equal(GameArchiveConnection.Available, GameArchiveConfiguration.Observe(settings, moved));
        Assert.True(GogArchiveVolume.Validate(settings).HasCleanupConsent(settings));
        Assert.Equal(settings.ItchArchiveIdentity, new ItchArchiveStore(moved).Current(settings).Id);
        Assert.Equal(settings.LocalArchiveIdentity, (await new LocalArchiveStore(moved, sharedSettings: settings).BrowseAsync())!.Archive);
    }

    [Fact]
    public async Task ExplicitReconnectionAtNewPathPreservesOnlyTheOriginalArchive()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = GameArchiveConfiguration.Confirm(new(), "Archive", temp.RootPath, true);
        settings = GogArchiveVolume.Validate(settings).AllowFutureCleanup(settings);
        var old = temp.GetPath("Archive");
        var moved = temp.GetPath("Moved Archive");
        var foreign = temp.CreateDirectory("Other Archive");
        temp.CreateFile("Archive/GOG/installer.sh", "original");
        Directory.Move(old, moved);
        Assert.Equal(GameArchiveConnection.Missing, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.Throws<GameArchiveConfigurationException>(() => GameArchiveConfiguration.Confirm(settings, foreign, temp.RootPath, true));
        Assert.Empty(Directory.GetFileSystemEntries(foreign));
        // Even a complete copy of all three providers does not have the root identity.
        foreach (var directory in Directory.EnumerateDirectories(moved, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(foreign, Path.GetRelativePath(moved, directory)));
        foreach (var file in Directory.EnumerateFiles(moved, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(foreign, Path.GetRelativePath(moved, file)));
        Assert.Throws<GameArchiveConfigurationException>(() => GameArchiveConfiguration.Confirm(settings, foreign, temp.RootPath, true));
        var marker = Path.Combine(moved, DownloadSettings.GogArchiveFolder, GogArchiveVolume.MarkerName);
        var token = File.ReadAllText(marker);
        File.WriteAllText(marker, Guid.NewGuid().ToString("N"));
        Assert.Throws<GogArchiveVolumeException>(() => GameArchiveConfiguration.Confirm(settings, moved, temp.RootPath, true));
        File.WriteAllText(marker, token);
        var confirmed = GameArchiveConfiguration.Confirm(settings, moved, temp.RootPath, true);
        var restarted = JsonSerializer.Deserialize<DownloadSettings>(JsonSerializer.Serialize(confirmed))!;
        Assert.Equal("Moved Archive", restarted.GameArchiveRoot);
        Assert.Equal(settings.GameArchivePosition, restarted.GameArchivePosition);
        Assert.Equal(GameArchiveConnection.Available, GameArchiveConfiguration.Observe(restarted, temp.RootPath));
        Assert.Equal(settings.GogArchiveIdentity, restarted.GogArchiveIdentity);
        Assert.Equal(settings.ItchArchiveIdentity, new ItchArchiveStore(temp.RootPath).Current(restarted).Id);
        Assert.Equal(settings.LocalArchiveIdentity, (await new LocalArchiveStore(temp.RootPath, sharedSettings: restarted).BrowseAsync())!.Archive);
        Assert.Null(restarted.ConfirmedGogCleanupConsent);
        Assert.False(GogArchiveVolume.Validate(restarted).HasCleanupConsent(restarted));
        Assert.Equal("original", File.ReadAllText(Path.Combine(moved, "GOG", "installer.sh")));
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void PrivateMountDistinguishesDisconnectedAndForeignMediaAndRecognizesExtRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var medium = temp.CreateDirectory("Medium");
        var mount = temp.CreateDirectory("Mount");
        temp.CreateDirectory("Mount/Archive");
        GogArchiveManifestTests.MountCommand("mount", "--bind", medium, mount);
        DownloadSettings settings;
        try { settings = GameArchiveConfiguration.Confirm(new(), "Mount/Archive", temp.RootPath, true); }
        finally { GogArchiveManifestTests.MountCommand("umount", mount); }
        Assert.Equal(GameArchiveConnection.Missing, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        Assert.Empty(Directory.GetFileSystemEntries(temp.GetPath("Mount/Archive")));
        var foreign = temp.CreateDirectory("Foreign/Archive");
        GogArchiveManifestTests.MountCommand("mount", "--bind", Path.GetDirectoryName(foreign)!, mount);
        try { Assert.Equal(GameArchiveConnection.Different, GameArchiveConfiguration.Observe(settings, temp.RootPath)); }
        finally { GogArchiveManifestTests.MountCommand("umount", mount); }
        GogArchiveManifestTests.MountCommand("mount", "--bind", medium, mount);
        try
        {
            if (settings.GameArchivePosition!.StartsWith("E"))
            {
                Assert.Equal(GameArchiveConnection.Available, GameArchiveConfiguration.Observe(settings, temp.RootPath));
                Assert.Equal(settings.ItchArchiveIdentity, new ItchArchiveStore(temp.RootPath).Current(settings).Id);
            }
            else Assert.Equal(GameArchiveConnection.Different, GameArchiveConfiguration.Observe(settings, temp.RootPath));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", mount); }
    }

    [Fact]
    public void PrivateMountOriginalArchiveReconnectedAtDifferentMountPoint()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var medium = temp.CreateDirectory("Medium");
        var first = temp.CreateDirectory("First Mount");
        var second = temp.CreateDirectory("Second Mount");
        GogArchiveManifestTests.MountCommand("mount", "--bind", medium, first);
        DownloadSettings settings;
        try { settings = GameArchiveConfiguration.Confirm(new(), Path.Combine(first, "Archive"), temp.RootPath, false); }
        finally { GogArchiveManifestTests.MountCommand("umount", first); }
        GogArchiveManifestTests.MountCommand("mount", "--bind", medium, second);
        try
        {
            var path = Path.Combine(second, "Archive");
            if (settings.GameArchivePosition!.StartsWith("E"))
            {
                var rebound = GameArchiveConfiguration.Confirm(settings, path, temp.RootPath, false);
                Assert.Equal(path, rebound.GameArchiveRoot);
                Assert.Equal(GameArchiveConnection.Available, GameArchiveConfiguration.Observe(rebound, temp.RootPath));
                Assert.Equal(settings.GogArchiveIdentity, rebound.GogArchiveIdentity);
                Assert.Equal(settings.ItchArchiveIdentity, new ItchArchiveStore(temp.RootPath).Current(rebound).Id);
                Assert.Equal(settings.LocalArchiveIdentity, rebound.LocalArchiveIdentity);
            }
            else
                Assert.Throws<GameArchiveConfigurationException>(() => GameArchiveConfiguration.Confirm(settings, path, temp.RootPath, false));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", second); }
    }

    [Fact]
    public void PrivateMountDisappearsWhileConfirmationIsOpen()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var medium = temp.CreateDirectory("Medium");
        var mount = temp.CreateDirectory("Mount");
        GogArchiveManifestTests.MountCommand("mount", "--bind", medium, mount);
        StoreDirectoryDeletionHelper.DirectoryIdentity observed;
        try { observed = GameArchiveConfiguration.CaptureSetupAnchor("Mount/Archive", temp.RootPath); }
        finally { GogArchiveManifestTests.MountCommand("umount", mount); }
        Assert.ThrowsAny<IOException>(() => GameArchiveConfiguration.Confirm(new(), "Mount/Archive", temp.RootPath, true, expectedAnchor: observed));
        Assert.False(Directory.Exists(temp.GetPath("Mount/Archive")));
        Assert.False(Directory.Exists(temp.GetPath("Medium/Archive")));
    }

    [Fact]
    public void PrivateMountProviderBindAliasIsRejectedBeforeMarkerCreation()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var gog = temp.CreateDirectory("Archive/GOG");
        var itch = temp.CreateDirectory("Archive/itch.io");
        GogArchiveManifestTests.MountCommand("mount", "--bind", gog, itch);
        try
        {
            Assert.ThrowsAny<IOException>(() => GameArchiveConfiguration.Confirm(new(), "Archive", temp.RootPath, true));
            Assert.False(File.Exists(Path.Combine(gog, GogArchiveVolume.MarkerName)));
            Assert.False(Directory.Exists(temp.GetPath("Archive/Lokal")));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", itch); }
    }
}
