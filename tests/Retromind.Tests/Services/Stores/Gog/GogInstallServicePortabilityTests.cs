using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallServicePortabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uninstall_PreservesAnotherGamesSaveInAnEnvironmentOverride(bool referenceAddedAfterConfirmation)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root.RootPath);
        const string relativeInstall = "Library/Games/GOG/Game A";
        var installPath = root.CreateDirectory(relativeInstall);
        var otherInstallPath = root.CreateDirectory("Library/Games/Game B");
        var prefixPath = root.GetPath("Library/Prefixes/Shared");
        var item = CreateInstalledItem(relativeInstall);
        item.PrefixPath = "Prefixes/Shared";
        ManagedPrefixFixture.Create(prefixPath, AppPaths.LibraryRoot, item.Id);
        var save = root.CreateFile("Library/Prefixes/Shared/pfx/drive_c/users/test/Saved Games/game-b.sav", "save B");
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        var other = new MediaItem("Game B")
        {
            MediaType = MediaType.Emulator,
            LauncherPath = "wine",
            EnvironmentOverrides = new() { ["WINEPREFIX"] = prefixPath }
        };
        var settings = new AppSettings();
        var (_, prefix) = LauncherService.PrepareNativeOrEmulatorStartInfo(other, null, null,
            Path.Combine(otherInstallPath, "game.exe"), other.EnvironmentOverrides, new LaunchEnvironmentService(),
            new WinePrefixService(AppPaths.LibraryRoot, settings), preview: true);
        Assert.Equal(prefixPath, prefix?.ResolvedWindowsPrefix);
        Assert.True(File.Exists(save));

        var node = new MediaNode { Items = referenceAddedAfterConfirmation ? [item] : [item, other] };
        ObservableCollection<MediaNode> roots = [node];
        var preserveAtConfirmation = new StorePrefixUsage(prefixPath, true, settings).IsUsedByAnotherItem(roots, item);
        Assert.Equal(!referenceAddedAfterConfirmation, preserveAtConfirmation);
        await CreateInstallService().UninstallGogGameAsync(item, deletePrefix: !preserveAtConfirmation,
            preserveReferencedPath: (path, separatePrefix) =>
            {
                if (!separatePrefix && referenceAddedAfterConfirmation)
                    node.Items.Add(other);
                return Task.FromResult(new StorePrefixUsage(path, separatePrefix, settings).IsUsedByAnotherItem(roots, item));
            });

        Assert.False(Directory.Exists(installPath));
        Assert.True(Directory.Exists(otherInstallPath));
        Assert.True(File.Exists(save));
        Assert.Equal("Prefixes/Shared", item.PrefixPath);
    }

    [Fact]
    public async Task Uninstall_DoesNotRemoveGameFolderContainingAnotherGamesPrefix()
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root.RootPath);
        const string relativeInstall = "Library/Games/GOG/Game A";
        var installPath = root.CreateDirectory(relativeInstall);
        var save = root.CreateFile(relativeInstall + "/shared-prefix/save.dat", "owned by game B");
        var item = CreateInstalledItem(relativeInstall);
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        var other = new MediaItem("Game B")
        {
            LauncherPath = "wine",
            EnvironmentOverrides = new() { ["WINEPREFIX"] = Path.Combine(installPath, "shared-prefix") }
        };
        ObservableCollection<MediaNode> roots = [new MediaNode { Items = [item, other] }];

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateInstallService().UninstallGogGameAsync(item,
            preserveReferencedPath: (path, separatePrefix) =>
                Task.FromResult(new StorePrefixUsage(path, separatePrefix, new AppSettings()).IsUsedByAnotherItem(roots, item))));

        Assert.True(File.Exists(save));
        Assert.True(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Theory]
    [InlineData("Prefixes/Slash Game//")]
    [InlineData("Prefixes/Slash Game/pfx//")]
    public async Task Uninstall_RelativeOwnedPrefixWithTrailingSeparators_DeletesCanonicalPrefix(string storedPrefix)
    {
        using var portableRoot = new TemporaryDirectory();
        var installPath = portableRoot.CreateDirectory("Library", "Games", "GOG", "Slash Game");
        var prefixPath = portableRoot.GetPath("Library", "Prefixes", "Slash Game");
        var item = CreateInstalledItem(Path.Combine("Library", "Games", "GOG", "Slash Game"));
        item.PrefixPath = storedPrefix;
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            ManagedPrefixFixture.Create(prefixPath, AppPaths.LibraryRoot, item.Id);
            portableRoot.CreateFile("Library/Prefixes/Slash Game/prefix-state.txt", "delete with prefix");
            await CreateInstallService().UninstallGogGameAsync(item,
                preserveReferencedPath: (_, _) => Task.FromResult(false));
        }

        Assert.False(Directory.Exists(installPath));
        Assert.False(Directory.Exists(prefixPath));
        Assert.Null(item.PrefixPath);
    }

    [Fact]
    public async Task Uninstall_ExternalPrefixWithTrailingSeparators_PreservesPrefixAndMetadata()
    {
        using var portableRoot = new TemporaryDirectory();
        using var externalRoot = new TemporaryDirectory();
        var installPath = portableRoot.CreateDirectory("Library", "Games", "GOG", "External Prefix Game");
        var externalPrefix = externalRoot.CreateDirectory("prefix");
        var externalSentinel = externalRoot.CreateFile("prefix/must-remain.txt", "external prefix data");
        var item = CreateInstalledItem(
            Path.Combine("Library", "Games", "GOG", "External Prefix Game"));
        item.PrefixPath = externalPrefix + "//";
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            await CreateInstallService().UninstallGogGameAsync(item);
        }

        Assert.False(Directory.Exists(installPath));
        Assert.True(Directory.Exists(externalPrefix));
        Assert.True(File.Exists(externalSentinel));
        Assert.Equal(externalPrefix + "//", item.PrefixPath);
    }

    [Fact]
    public async Task Uninstall_WhenPrefixDeletionIsDisabled_PreservesPrefixAndMetadata()
    {
        using var portableRoot = new TemporaryDirectory();
        var installPath = portableRoot.CreateDirectory("Library", "Games", "GOG", "Shared Prefix Game");
        var prefixPath = portableRoot.CreateDirectory("Library", "Prefixes", "Shared Prefix");
        var prefixSentinel = portableRoot.CreateFile(
            "Library/Prefixes/Shared Prefix/must-remain.txt",
            "shared prefix data");
        var item = CreateInstalledItem(Path.Combine("Library", "Games", "GOG", "Shared Prefix Game"));
        item.PrefixPath = "Prefixes/Shared Prefix";
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            await CreateInstallService().UninstallGogGameAsync(item, deletePrefix: false);
        }

        Assert.False(Directory.Exists(installPath));
        Assert.True(Directory.Exists(prefixPath));
        Assert.True(File.Exists(prefixSentinel));
        Assert.Equal("Prefixes/Shared Prefix", item.PrefixPath);
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Theory]
    [InlineData("Prefixes")]
    [InlineData("Games")]
    public async Task Uninstall_SharedLibraryRootWithTrailingSeparators_PreservesDirectory(
        string sharedDirectoryName)
    {
        using var portableRoot = new TemporaryDirectory();
        var installPath = portableRoot.CreateDirectory("Library", "Games", "GOG", "Shared Prefix Game");
        var sharedDirectory = portableRoot.CreateDirectory("Library", sharedDirectoryName);
        var otherPrefixSentinel = portableRoot.CreateFile(
            Path.Combine("Library", sharedDirectoryName, "Other Game", "must-remain.txt"),
            "other prefix data");
        var item = CreateInstalledItem(
            Path.Combine("Library", "Games", "GOG", "Shared Prefix Game"));
        item.PrefixPath = sharedDirectoryName + "//";
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            await CreateInstallService().UninstallGogGameAsync(item);
        }

        Assert.False(Directory.Exists(installPath));
        Assert.True(Directory.Exists(sharedDirectory));
        Assert.True(File.Exists(otherPrefixSentinel));
        Assert.Equal(sharedDirectoryName + "//", item.PrefixPath);
    }

    [Fact]
    public async Task Uninstall_RelativeInstallPathAfterMove_DeletesOnlyCurrentPortableRoot()
    {
        using var firstRoot = new TemporaryDirectory();
        using var secondRoot = new TemporaryDirectory();
        var relativeInstallPath = Path.Combine("Library", "Games", "GOG", "Portable Game");
        var item = CreateInstalledItem(relativeInstallPath);
        var firstInstallPath = firstRoot.CreateDirectory("Library", "Games", "GOG", "Portable Game");
        var secondInstallPath = secondRoot.CreateDirectory("Library", "Games", "GOG", "Portable Game");
        GogInstallDirectorySafety.WriteMarker(firstInstallPath, item);
        GogInstallDirectorySafety.WriteMarker(secondInstallPath, item);
        var oldRootSentinel = firstRoot.CreateFile(
            Path.Combine("Library", "Games", "GOG", "Portable Game", "old-root.txt"),
            "must remain");
        secondRoot.CreateFile(
            Path.Combine("Library", "Games", "GOG", "Portable Game", "current-root.txt"));

        using (UseDataRoot(secondRoot.RootPath))
        {
            var service = CreateInstallService();

            await service.UninstallGogGameAsync(item);
        }

        Assert.False(Directory.Exists(secondInstallPath));
        Assert.True(File.Exists(oldRootSentinel));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreDlcUpdateAvailable));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreUpdateRetryAfterUtc));
        Assert.Equal(MediaType.Native, item.MediaType);
        Assert.Null(item.EmulatorId);
        Assert.Null(item.LauncherPath);
        Assert.Null(item.LauncherArgs);
        Assert.Null(item.RunnerVersionId);
        Assert.Null(item.GogDlcInstallations);
    }

    [Fact]
    public async Task Uninstall_UnownedDirectory_PreservesDlcInstallationState()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("unowned-install");
        var sentinelPath = temp.CreateFile("unowned-install/game.bin", "keep");
        var item = CreateInstalledItem(installPath);
        var service = CreateInstallService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UninstallGogGameAsync(item));

        Assert.True(File.Exists(sentinelPath));
        Assert.Single(item.GogDlcInstallations!);
    }

    [Fact]
    public async Task Uninstall_AbsoluteOwnedDirectoryWithoutSymlinks_RemainsSupported()
    {
        using var externalRoot = new TemporaryDirectory();
        var installPath = externalRoot.CreateDirectory("absolute-install");
        var item = CreateInstalledItem(installPath);
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        externalRoot.CreateFile("absolute-install/game.bin", "installed game");

        await CreateInstallService().UninstallGogGameAsync(item);

        Assert.False(Directory.Exists(installPath));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Fact]
    public async Task Uninstall_AncestorDirectorySymlink_RefusesAndPreservesExternalInstall()
    {
        using var portableRoot = new TemporaryDirectory();
        using var externalRoot = new TemporaryDirectory();
        var libraryRoot = portableRoot.CreateDirectory("Library");
        var externalInstall = externalRoot.CreateDirectory("game");
        var externalSentinel = externalRoot.CreateFile("game/must-remain.txt", "external data");
        var linkPath = Path.Combine(libraryRoot, "external-link");
        Directory.CreateSymbolicLink(linkPath, externalRoot.RootPath);
        var item = CreateInstalledItem(Path.Combine("Library", "external-link", "game"));
        GogInstallDirectorySafety.WriteMarker(externalInstall, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            var service = CreateInstallService();

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.UninstallGogGameAsync(item));
        }

        Assert.True(File.Exists(externalSentinel));
        Assert.True(Directory.Exists(externalInstall));
        Assert.True(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Fact]
    public async Task Uninstall_NestedDirectorySymlink_DeletesOnlyLinkAndPreservesExternalTarget()
    {
        using var portableRoot = new TemporaryDirectory();
        using var externalRoot = new TemporaryDirectory();
        var installPath = portableRoot.CreateDirectory("Library", "Games", "GOG", "Linked Game");
        var externalSentinel = externalRoot.CreateFile("must-remain.txt", "external data");
        var nestedLink = Path.Combine(installPath, "external-link");
        Directory.CreateSymbolicLink(nestedLink, externalRoot.RootPath);
        var item = CreateInstalledItem(Path.Combine("Library", "Games", "GOG", "Linked Game"));
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            await CreateInstallService().UninstallGogGameAsync(item);
        }

        Assert.False(Directory.Exists(installPath));
        Assert.True(File.Exists(externalSentinel));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Fact]
    public async Task Uninstall_PrefixAncestorSymlink_SkipsPrefixAndPreservesMetadata()
    {
        using var portableRoot = new TemporaryDirectory();
        using var externalRoot = new TemporaryDirectory();
        var libraryRoot = portableRoot.CreateDirectory("Library");
        var installPath = portableRoot.CreateDirectory("Library", "Games", "GOG", "Prefix Game");
        var externalPrefix = externalRoot.CreateDirectory("prefix");
        var externalSentinel = externalRoot.CreateFile("prefix/must-remain.txt", "external prefix data");
        var linkPath = Path.Combine(libraryRoot, "prefix-link");
        Directory.CreateSymbolicLink(linkPath, externalRoot.RootPath);
        var item = CreateInstalledItem(Path.Combine("Library", "Games", "GOG", "Prefix Game"));
        item.PrefixPath = Path.Combine("prefix-link", "prefix");
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        using (UseDataRoot(portableRoot.RootPath))
        {
            await CreateInstallService().UninstallGogGameAsync(item);
        }

        Assert.False(Directory.Exists(installPath));
        Assert.True(Directory.Exists(externalPrefix));
        Assert.True(File.Exists(externalSentinel));
        Assert.Equal(Path.Combine("prefix-link", "prefix"), item.PrefixPath);
    }

    [Theory]
    [InlineData("Personal Media", false)]
    [InlineData("Prefixes/Legacy", true)]
    public async Task Uninstall_PreservesOrdinaryDirectoryAndLegacyV2WithoutOwner(string storedPrefix, bool legacyV2)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root.RootPath);
        var installPath = root.CreateDirectory("Library/Games/Game");
        var item = CreateInstalledItem(installPath);
        item.PrefixPath = storedPrefix;
        var prefix = root.GetPath("Library", storedPrefix);
        if (legacyV2)
        {
            ManagedPrefixFixture.Create(prefix, AppPaths.LibraryRoot, ownerId: null);
            ManagedPrefixFixture.Create(prefix, AppPaths.LibraryRoot, item.Id);
        }
        var keep = root.CreateFile($"Library/{storedPrefix}/keep.dat");
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        await CreateInstallService().UninstallGogGameAsync(item,
            preserveReferencedPath: (_, _) => Task.FromResult(false));

        Assert.False(Directory.Exists(installPath));
        Assert.True(File.Exists(keep));
        Assert.Equal(storedPrefix, item.PrefixPath);
        Assert.False(File.Exists(Path.Combine(prefix, WinePrefixService.PrefixDeletionOwnerMarker)));
    }

    [Fact]
    public async Task Uninstall_MissingInstallationPreservesPrefixAndRecoveryMetadata()
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root.RootPath);
        var item = CreateInstalledItem(root.GetPath("offline-volume/Game"));
        item.PrefixPath = "Prefixes/Available";
        var prefix = root.GetPath("Library/Prefixes/Available");
        ManagedPrefixFixture.Create(prefix, AppPaths.LibraryRoot, item.Id);
        var save = root.CreateFile("Library/Prefixes/Available/pfx/save.dat");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => CreateInstallService().UninstallGogGameAsync(item,
            preserveReferencedPath: (_, _) => Task.FromResult(false)));

        Assert.True(File.Exists(save));
        Assert.Equal("Prefixes/Available", item.PrefixPath);
        Assert.True(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
        Assert.Single(item.GogDlcInstallations!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uninstall_PartialRemovalRetainsIncompleteOwnershipAndCanRetry(bool failAtRootRemoval)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root.RootPath);
        var path = root.CreateDirectory("Library/Games/Game");
        var item = CreateInstalledItem(path);
        var launch = root.CreateFile("Library/Games/Game/game.exe", "game");
        item.Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = launch }];
        var save = root.CreateFile("Library/Games/Game/other/child.dat", "child");
        GogInstallDirectorySafety.WriteMarker(path, item);
        var service = CreateInstallService();
        var forbidden = failAtRootRemoval ? Path.GetDirectoryName(path)! : Path.GetDirectoryName(save)!;
        var mode = File.GetUnixFileMode(forbidden);
        File.SetUnixFileMode(forbidden, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var partial = await service.UninstallGogGameAsync(item);

            Assert.False(partial.GameRemoved);
            Assert.NotNull(partial.ErrorMessage);
            Assert.True(GogInstallDirectorySafety.IsIncomplete(path, item));
            Assert.False(GogMediaItemStateHelper.IsInstalled(item));
            Assert.Contains(CustomFieldKeyHelper.StoreInstallPath, item.CustomFields.Keys);
            if (failAtRootRemoval) Assert.False(File.Exists(save));
            else Assert.True(File.Exists(save));
        }
        finally { File.SetUnixFileMode(forbidden, mode); }

        var retried = await service.UninstallGogGameAsync(item);

        Assert.True(retried.GameRemoved);
        Assert.False(Directory.Exists(path));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uninstall_ReportsGameRemovedWhenPrefixCleanupFailsOrIsCancelled(bool cancel)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root.RootPath);
        var path = root.CreateDirectory("Library/Games/Game");
        var item = CreateInstalledItem(path);
        item.PrefixPath = "Prefixes/Owned";
        GogInstallDirectorySafety.WriteMarker(path, item);
        var prefix = root.GetPath("Library/Prefixes/Owned");
        ManagedPrefixFixture.Create(prefix, AppPaths.LibraryRoot, item.Id);
        var save = root.CreateFile("Library/Prefixes/Owned/pfx/drive_c/private/save.dat");
        var directory = Path.GetDirectoryName(save)!;
        var mode = File.GetUnixFileMode(directory);
        if (!cancel) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var result = await CreateInstallService().UninstallGogGameAsync(item, cancellation.Token,
                preserveReferencedPath: (_, prefixCheck) =>
                {
                    if (cancel && prefixCheck) cancellation.Cancel();
                    return Task.FromResult(false);
                });

            Assert.True(result.GameRemoved);
            Assert.True(result.PrefixPreserved);
            Assert.Equal(cancel, result.Cancelled);
            Assert.NotNull(result.ErrorMessage);
            Assert.False(Directory.Exists(path));
            Assert.Equal("Prefixes/Owned", item.PrefixPath);
            Assert.True(File.Exists(save));
            Assert.Null(item.GogDlcInstallations);
            Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
        }
        finally { File.SetUnixFileMode(directory, mode); }
    }

    private static MediaItem CreateInstalledItem(string storedInstallPath)
    {
        var item = new MediaItem
        {
            Id = "portable-item",
            Title = "Portable Game",
            GogDlcInstallations =
            [
                new GogDlcInstallationState
                {
                    ProductId = "dlc-id",
                    Title = "Portable Expansion",
                    Platform = "windows"
                }
            ]
        };
        item.CustomFields["Store.ProviderId"] = "gog";
        item.CustomFields["Store.GameId"] = "portable-game-id";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = storedInstallPath;
        item.CustomFields[CustomFieldKeyHelper.StoreDlcUpdateAvailable] = "true";
        item.CustomFields[CustomFieldKeyHelper.StoreUpdateRetryAfterUtc] = "2026-09-01T00:00:00Z";
        item.MediaType = MediaType.Emulator;
        item.EmulatorId = "stale-emulator";
        item.LauncherPath = "umu-run";
        item.LauncherArgs = "{file}";
        item.RunnerVersionId = "proton-runner";
        return item;
    }

    private static GogInstallService CreateInstallService()
    {
        var oauthHttpClient = new HttpClient();
        var providerHttpClient = new HttpClient();
        var authService = new GogAuthService(
            new InMemorySecretStore(),
            new GogOAuthClient(oauthHttpClient),
            new GogPkceService(), new RecordingErrorService());
        return new GogInstallService(authService, providerHttpClient);
    }

    private static EnvironmentVariableScope UseDataRoot(string rootPath)
        => new(
            ("APPIMAGE", Path.Combine(rootPath, "Retromind.AppImage")),
            ("APPDIR", null));
}
