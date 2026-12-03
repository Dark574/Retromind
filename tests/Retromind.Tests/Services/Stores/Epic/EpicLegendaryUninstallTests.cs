using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Epic;
using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Epic;

public sealed class EpicLegendaryUninstallTests
{
    [Theory]
    [InlineData("overlap", true)]
    [InlineData("already missing", true)]
    [InlineData("present before step", false)]
    [InlineData("outside manifest", false)]
    [InlineData("mixed diagnostics", false)]
    [InlineData("unknown diagnostic", false)]
    public async Task MissingFileDiagnosticMustMatchAnAlreadyAbsentManifestPath(string scenario, bool complete)
    {
        using var root = new TemporaryDirectory();
        using var env = UseDataRoot(root);
        var install = root.CreateDirectory("Library/Games/Game");
        var reportedPath = scenario == "outside manifest" ? "unrelated.dat" : "shared.dat";
        var diagnostic = $"[LFS Utils] ERROR: Failed deleting file {reportedPath} with FileNotFoundError(2, 'No such file or directory')";
        if (scenario == "mixed diagnostics")
            diagnostic += "\n[LFS Utils] ERROR: Failed deleting file managed-game.dat with PermissionError(13, 'Permission denied')";
        if (scenario == "unknown diagnostic")
            diagnostic += "\n[Core] WARNING: Unrecognized backend problem";
        diagnostic += $"\n[Core] ERROR: Deleting \"{install}\" failed, please remove manually.";
        var backend = new LegendaryUninstallBackend(root, install) { MainUninstallOutput = diagnostic };
        var (service, item) = Prepare(backend, install);
        backend.WriteManifest("ExampleGame", "shared.dat", "managed-game.dat");
        if (scenario == "overlap")
            backend.Add("ExampleDlc", install, isDlc: true, "shared.dat");
        if (scenario is "overlap" or "present before step")
            root.CreateFile("Library/Games/Game/shared.dat", "shared bytes");
        root.CreateFile("Library/Games/Game/managed-game.dat");
        var mod = root.CreateFile("Library/Games/Game/mod.dat", "keep");
        var result = await service.UninstallAsync(item, deletePrefix: false);

        Assert.Equal(complete, result.BackendComplete);
        Assert.Equal(!complete, result.BackendFailed);
        Assert.Equal(LegendaryRegistrationState.Removed, result.Registration);
        Assert.Equal(EpicUninstallFiles.Removed, result.Files);
        Assert.Equal("keep", File.ReadAllText(mod));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangedOrUnavailableRegisteredPathBlocksEntirePlan(bool dlc, bool oldFilesRemain)
    {
        using var root = new TemporaryDirectory();
        using var env = UseDataRoot(root);
        var install = root.CreateDirectory("Library/Games/Game");
        var old = root.GetPath("older-location/Game");
        if (oldFilesRemain)
            root.CreateFile("older-location/Game/managed-game.dat");
        var backend = new LegendaryUninstallBackend(root, install, withDlc: true);
        backend.ChangeInstallPath(dlc ? "ExampleDlc" : "ExampleGame", old);
        var (service, item) = Prepare(backend, install);
        var keep = root.CreateFile("Library/Games/Game/managed-game.dat");

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallAsync(item));

        Assert.Contains(old, error.Message);
        Assert.Contains(install, error.Message);
        Assert.Empty(backend.UninstallAttempts);
        Assert.True(File.Exists(keep));
        Assert.Equal(oldFilesRemain, File.Exists(Path.Combine(old, "managed-game.dat")));
        Assert.True(EpicMediaItemStateHelper.CanUninstall(item));
    }

    [Theory]
    [InlineData("external")]
    [InlineData("dangling")]
    [InlineData("chain")]
    public async Task LinkedEntriesBlockManifestDeletionWithoutChangingTheLinks(string kind)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var outside = root.CreateFile("outside/keep.dat");
        var target = kind switch
        {
            "dangling" => root.GetPath("missing"),
            "chain" => root.GetPath("intermediate"),
            _ => Path.GetDirectoryName(outside)!
        };
        if (kind == "chain")
            Directory.CreateSymbolicLink(target, Path.GetDirectoryName(outside)!);
        var link = Path.Combine(install, "data");
        var backend = new LegendaryUninstallBackend(root, install);
        var (service, item) = Prepare(backend, install);
        Directory.CreateSymbolicLink(link, target);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallAsync(item));

        Assert.Empty(backend.UninstallAttempts);
        Assert.Equal(target, new DirectoryInfo(link).LinkTarget);
        Assert.True(File.Exists(outside));
    }

    [Theory]
    [InlineData("../outside.dat")]
    [InlineData("sub/../game.dat")]
    [InlineData("/absolute.dat")]
    [InlineData("./game.dat")]
    [InlineData("sub\\game.dat")]
    [InlineData(".retromind-install.json")]
    public async Task UntrustedManifestNamesNeverReachTheBackendUninstall(string name)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var backend = new LegendaryUninstallBackend(root, install, withDlc: true);
        backend.WriteManifest("ExampleGame", name);
        var (service, item) = Prepare(backend, install);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallAsync(item));

        Assert.Empty(backend.UninstallAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RechecksRegisteredLocationAndManifestBeforeAnyUninstall(bool manifestChanged)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var backend = new LegendaryUninstallBackend(root, install);
        var (service, item) = Prepare(backend, install);
        if (!manifestChanged)
        {
            backend.CommandReceived = command =>
            {
                if (command.Arguments[0] == "list-files")
                    backend.ChangeInstallPath("ExampleGame", root.GetPath("alternate"));
            };
        }

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallAsync(item,
            preserveReferencedInstall: _ =>
            {
                if (manifestChanged)
                    backend.WriteManifest("ExampleGame", "different.dat");
                return Task.FromResult(false);
            }));

        Assert.Empty(backend.UninstallAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeregistrationDoesNotHideManagedFilesLeftOnDisk(bool outputReportsFailure)
    {
        using var root = new TemporaryDirectory();
        using var env = UseDataRoot(root);
        var install = root.CreateDirectory("Library/Games/Game");
        var backend = new LegendaryUninstallBackend(root, install)
        {
            KeepMainFiles = true,
            MainUninstallOutput = outputReportsFailure ? "[LFS Utils] ERROR: Failed deleting file managed-game.dat" : null
        };
        var (service, item) = Prepare(backend, install);
        var leftover = root.CreateFile("Library/Games/Game/MANAGED-GAME.DAT");
        var prefix = root.GetPath("Library/Prefixes/Owned");
        ManagedPrefixFixture.Create(prefix, AppPaths.LibraryRoot, item.Id);
        item.PrefixPath = "Prefixes/Owned";
        var saves = 0;

        var (result, saved) = await DesktopEpicWorkflow.UninstallEpicAndPersistAsync(service, item, true,
            () => { saves++; return Task.FromResult(true); }, preserveReferencedPrefix: _ => Task.FromResult(false));

        Assert.True(saved);
        Assert.Equal(1, saves);
        Assert.Equal(LegendaryRegistrationState.Removed, result.Registration);
        Assert.Equal(EpicUninstallFiles.Remaining, result.Files);
        Assert.False(result.BackendComplete);
        Assert.False(EpicMediaItemStateHelper.CanUninstall(item));
        Assert.Equal(install, item.CustomFields[CustomFieldKeyHelper.StoreUninstallRemainingInstallPath]);
        Assert.True(File.Exists(leftover));
        Assert.True(Directory.Exists(prefix));
        Assert.True(result.PrefixPreserved);
    }

    [Fact]
    public async Task SubsequentDlcFailureStopsBeforeMainGameButRecordsVerifiedDlcRemoval()
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var backend = new LegendaryUninstallBackend(root, install, withDlc: true) { FailDlc = "SecondDlc" };
        backend.Add("SecondDlc", install, isDlc: true, "second.dat");
        var (service, item) = Prepare(backend, install);
        root.CreateFile("game/managed-dlc.dat");
        var main = root.CreateFile("game/managed-game.dat");

        var result = await service.UninstallAsync(item);

        Assert.Equal(["ExampleDlc", "SecondDlc"], backend.UninstallAttempts);
        Assert.Equal(1, result.RemovedDlcCount);
        Assert.True(result.BackendFailed);
        Assert.Equal(LegendaryRegistrationState.StillRegistered, result.Registration);
        Assert.False(File.Exists(root.GetPath("game/managed-dlc.dat")));
        Assert.True(File.Exists(main));
        Assert.True(EpicMediaItemStateHelper.CanUninstall(item));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CancellationUsesIndependentRegistrationQuery(bool verificationUnavailable, bool interruptCommand)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        using var userCancellation = new CancellationTokenSource();
        var backend = new LegendaryUninstallBackend(root, install)
        {
            FailVerification = verificationUnavailable,
            InterruptCommand = interruptCommand,
            AfterCommand = userCancellation.Cancel
        };
        var (service, item) = Prepare(backend, install);
        var saves = 0;

        var (result, _) = await DesktopEpicWorkflow.UninstallEpicAndPersistAsync(service, item, true,
            () => { saves++; return Task.FromResult(true); }, ct: userCancellation.Token);

        Assert.True(result.BackendCancelled);
        Assert.Equal(interruptCommand, result.InterruptedDuringCommand);
        Assert.Equal(verificationUnavailable ? LegendaryRegistrationState.Unknown : LegendaryRegistrationState.Removed,
            result.Registration);
        Assert.Equal(verificationUnavailable ? 0 : 1, saves);
        Assert.Equal(verificationUnavailable, EpicMediaItemStateHelper.CanUninstall(item));
        Assert.True(Directory.Exists(install));
        Assert.True(File.Exists(Path.Combine(install, EpicInstallService.MarkerFileName)));
        Assert.True(item.CustomFields.ContainsKey(verificationUnavailable
            ? CustomFieldKeyHelper.StoreInstallPath : CustomFieldKeyHelper.StoreUninstallRemainingInstallPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedVersionOrMisleadingEmptyRegistryBlocksFiles(bool inconsistentRegistry)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var backend = new LegendaryUninstallBackend(root, install)
        {
            Version = inconsistentRegistry ? "0.21.1" : "0.21.0",
            ReturnFalseEmptyRegistration = inconsistentRegistry
        };
        var (service, item) = Prepare(backend, install);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallAsync(item));

        Assert.Empty(backend.UninstallAttempts);
        Assert.True(EpicMediaItemStateHelper.CanUninstall(item));
    }

    [Fact]
    public async Task SingleDlcWithSharedManifestFileIsBlocked()
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var backend = new LegendaryUninstallBackend(root, install, withDlc: true);
        backend.WriteManifest("ExampleDlc", "MANAGED-GAME.dat");
        var (service, item) = Prepare(backend, install);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallDlcAsync(item, "ExampleDlc"));

        Assert.Empty(backend.UninstallAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImplicitDlcWithInconsistentRegistrationFlagBlocksMainUninstall(bool metadataMissing)
    {
        using var root = new TemporaryDirectory();
        var install = root.CreateDirectory("game");
        var backend = new LegendaryUninstallBackend(root, install, withDlc: true);
        backend.ChangeDlcFlag("ExampleDlc", isDlc: false);
        if (metadataMissing)
            File.Delete(Path.Combine(backend.ConfigDirectory, "metadata", "ExampleDlc.json"));
        var (service, item) = Prepare(backend, install);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.UninstallAsync(item));

        Assert.Empty(backend.UninstallAttempts);
        Assert.True(EpicMediaItemStateHelper.CanUninstall(item));
    }

    private static (EpicInstallService Service, MediaItem Item) Prepare(LegendaryUninstallBackend backend, string install)
    {
        var item = new MediaItem("Example Game")
        {
            CustomFields = new()
            {
                [CustomFieldKeyHelper.StoreProviderId] = "epic",
                [CustomFieldKeyHelper.StoreGameId] = "ExampleGame",
                [CustomFieldKeyHelper.StoreInstallPath] = install
            }
        };
        var service = new EpicInstallService(new LegendaryCliClient(backend), new RecordingErrorService());
        service.WriteMarker(install, item);
        return (service, item);
    }

    private static EnvironmentVariableScope UseDataRoot(TemporaryDirectory root) =>
        new(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
}
