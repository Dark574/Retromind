using System.Diagnostics;
using System.Collections.Concurrent;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallerExecutionServiceTests
{
    [Fact]
    public async Task RunLinuxAsync_InstallsThroughSafeTemporaryDestinationAndPreservesExecutableMode()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("My Game (Test)");
        var stagingPath = temporaryDirectory.CreateDirectory("staging");
        var installerPath = CreateInstallerScript(
            stagingPath,
            """
            #!/bin/sh
            destination=""
            while [ "$#" -gt 0 ]; do
              if [ "$1" = "--destination" ]; then
                shift
                destination="$1"
              fi
              shift
            done
            [ -n "$destination" ] || exit 9
            mkdir -p "$destination"
            stat -c '%a' "$destination" > "$destination/temporary-directory-mode.txt"
            printf 'game' > "$destination/game.x86_64"
            """);
        var package = new GogDownloadedInstallerPackage(stagingPath, installerPath, [installerPath]);
        var output = new ConcurrentQueue<string>();
        var service = CreateService(temporaryDirectory.RootPath);

        var result = await service.RunLinuxAsync(
            new GogLinuxInstallerExecutionRequest("123", installPath, package, true, true),
            output.Enqueue);

        var installedExecutable = Path.Combine(installPath, "game.x86_64");
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(installedExecutable));
        Assert.Contains(output, line => line.StartsWith("Installer destination (temporary):", StringComparison.Ordinal));
        Assert.Contains("Promoting install from temporary path", string.Join('\n', output));
        Assert.Equal(
            "700",
            File.ReadAllText(Path.Combine(installPath, "temporary-directory-mode.txt")).Trim());
        Assert.True((File.GetUnixFileMode(installedExecutable) & UnixFileMode.UserExecute) != 0);
    }

    [Fact]
    public async Task RunLinuxAsync_ExtractFallbackUsesPrivateDirectoryAndDoesNotFollowCleanupLinks()
    {
        using var externalDirectory = new TemporaryDirectory();
        var externalSentinel = externalDirectory.CreateFile("keep.txt", "keep");
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("fallback-game");
        var stagingPath = temporaryDirectory.CreateDirectory("staging");
        var installerPath = CreateInstallerScript(
            stagingPath,
            $$"""
            #!/bin/sh
            extract=0
            target=""
            while [ "$#" -gt 0 ]; do
              if [ "$1" = "--noexec" ]; then
                extract=1
              elif [ "$1" = "--target" ]; then
                shift
                target="$1"
              fi
              shift
            done
            [ "$extract" -eq 1 ] || exit 1
            [ -n "$target" ] || exit 9
            ln -s "{{externalDirectory.RootPath}}" "$target/external-link"
            cat > "$target/startmojo.sh" <<'MOJO'
            #!/bin/sh
            destination=""
            while [ "$#" -gt 0 ]; do
              if [ "$1" = "--destination" ]; then
                shift
                destination="$1"
              fi
              shift
            done
            [ -n "$destination" ] || exit 9
            mkdir -p "$destination"
            pwd > "$destination/extraction-root.txt"
            stat -c '%a' . > "$destination/extraction-mode.txt"
            printf 'game' > "$destination/game.x86_64"
            MOJO
            """);
        var package = new GogDownloadedInstallerPackage(stagingPath, installerPath, [installerPath]);
        var output = new ConcurrentQueue<string>();
        var service = CreateService(temporaryDirectory.RootPath);

        var result = await service.RunLinuxAsync(
            new GogLinuxInstallerExecutionRequest("fallback", installPath, package, false, true),
            output.Enqueue);

        Assert.True(result.Success, result.ErrorMessage);
        var extractionRoot = File.ReadAllText(Path.Combine(installPath, "extraction-root.txt")).Trim();
        Assert.StartsWith("retromind-gog-extract-", Path.GetFileName(extractionRoot), StringComparison.Ordinal);
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
            Path.GetDirectoryName(extractionRoot));
        Assert.Equal("700", File.ReadAllText(Path.Combine(installPath, "extraction-mode.txt")).Trim());
        Assert.False(Directory.Exists(extractionRoot));
        Assert.True(File.Exists(externalSentinel));
        Assert.Contains("Fallback: extract mode", string.Join('\n', output));
    }

    [Fact]
    public async Task RunLinuxAsync_ShellSensitiveExistingDestinationUsesPrivateTemporaryAlias()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("Alias Game");
        var stagingPath = temporaryDirectory.CreateDirectory("staging");
        var installerPath = CreateInstallerScript(
            stagingPath,
            """
            #!/bin/sh
            destination=""
            while [ "$#" -gt 0 ]; do
              if [ "$1" = "--destination" ]; then
                shift
                destination="$1"
              fi
              shift
            done
            [ -n "$destination" ] || exit 9
            alias_root="$(dirname "$destination")"
            printf '%s' "$alias_root" > "$destination/alias-root.txt"
            stat -c '%a' "$alias_root" > "$destination/alias-mode.txt"
            printf 'game' > "$destination/game.x86_64"
            """);
        var package = new GogDownloadedInstallerPackage(stagingPath, installerPath, [installerPath]);
        var service = CreateService(temporaryDirectory.RootPath);

        var result = await service.RunLinuxAsync(
            new GogLinuxInstallerExecutionRequest("alias", installPath, package, false, true),
            _ => { });

        Assert.True(result.Success, result.ErrorMessage);
        var aliasRoot = File.ReadAllText(Path.Combine(installPath, "alias-root.txt"));
        Assert.StartsWith("retromind-gog-target-", Path.GetFileName(aliasRoot), StringComparison.Ordinal);
        Assert.Equal("700", File.ReadAllText(Path.Combine(installPath, "alias-mode.txt")).Trim());
        Assert.False(Directory.Exists(aliasRoot));
        Assert.True(File.Exists(Path.Combine(installPath, "game.x86_64")));
    }

    [Fact]
    public async Task RunLinuxAsync_RejectsSuccessfulProcessWithoutChangedPayloadWhenRequired()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("unchanged-game");
        var stagingPath = temporaryDirectory.CreateDirectory("staging");
        var installerPath = CreateInstallerScript(stagingPath, "#!/bin/sh\nexit 0\n");
        var package = new GogDownloadedInstallerPackage(stagingPath, installerPath, [installerPath]);
        var service = CreateService(temporaryDirectory.RootPath);

        var result = await service.RunLinuxAsync(
            new GogLinuxInstallerExecutionRequest("456", installPath, package, true, true),
            _ => { });

        Assert.False(result.Success);
        Assert.Contains("without changing game files", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunLinuxAsync_RejectsDestinationReplacementAndLeavesTemporaryPayload(bool replaceDirectory)
    {
        using var root = new TemporaryDirectory();
        var target = root.CreateDirectory("Game (special & space)");
        var outside = root.CreateFile("outside/data/game.dat", "original");
        var staging = root.CreateDirectory("staging");
        var installer = CreateInstallerScript(staging, """
            #!/bin/sh
            while [ "$1" != "--destination" ]; do shift; done
            mkdir -p "$2/data"
            printf 'new payload' > "$2/data/game.dat"
            """);
        if (!replaceDirectory)
            Directory.CreateSymbolicLink(Path.Combine(target, "data"), Path.GetDirectoryName(outside)!);
        string? temporary = null;
        try
        {
            var result = await CreateService(root.RootPath).RunLinuxAsync(new GogLinuxInstallerExecutionRequest("123", target,
                new GogDownloadedInstallerPackage(staging, installer, [installer]), true, false), line =>
                {
                    const string prefix = "Installer destination (temporary): ";
                    if (line.StartsWith(prefix, StringComparison.Ordinal)) temporary = line[prefix.Length..];
                    if (replaceDirectory && line.StartsWith("Promoting install", StringComparison.Ordinal))
                    {
                        Directory.Move(target, root.GetPath("original-game"));
                        Directory.CreateDirectory(target);
                    }
                });

            Assert.False(result.Success);
            Assert.NotNull(temporary);
            Assert.True(File.Exists(Path.Combine(temporary, "data/game.dat")));
            Assert.Equal("original", File.ReadAllText(outside));
            Assert.True(File.Exists(installer));
            if (replaceDirectory) Assert.Empty(Directory.GetFileSystemEntries(target));
        }
        finally
        {
            if (temporary != null)
                GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(temporary);
        }
    }

    [Fact]
    public async Task RunLinuxAsync_RejectsReplacementOfItsPrivateAliasBeforeLaunchingTheInstaller()
    {
        using var root = new TemporaryDirectory();
        var target = root.CreateDirectory("Alias Game");
        var outside = root.CreateDirectory("outside");
        var staging = root.CreateDirectory("staging");
        var installer = CreateInstallerScript(staging, """
            #!/bin/sh
            while [ "$1" != "--destination" ]; do shift; done
            printf 'started' > "$2/started"
            """);
        string? alias = null;
        try
        {
            var result = await CreateService(root.RootPath).RunLinuxAsync(new GogLinuxInstallerExecutionRequest("123", target,
                new GogDownloadedInstallerPackage(staging, installer, [installer]), false, false), line =>
                {
                    const string prefix = "Installer destination (safe alias): ";
                    if (!line.StartsWith(prefix, StringComparison.Ordinal)) return;
                    alias = line[prefix.Length..];
                    File.Delete(alias);
                    Directory.CreateSymbolicLink(alias, outside);
                });

            Assert.False(result.Success);
            Assert.Contains("alias changed", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(target));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.Equal(outside, new DirectoryInfo(alias!).LinkTarget);
        }
        finally
        {
            if (alias != null) GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(Path.GetDirectoryName(alias)!);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunWindowsAsync_PreparesRequiredDrivesBeforeWineAndReusesIncompletePrefix(
        bool incompletePrefix, bool nested)
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("windows-game");
        var stagingPath = temporaryDirectory.CreateDirectory("windows-staging");
        var installerPath = Path.Combine(stagingPath, "setup_game_x64.exe");
        File.WriteAllText(installerPath, "installer");
        var compatRoot = Path.Combine(temporaryDirectory.RootPath, "Library", "Prefixes", "gog_789_Test_Game");
        var prefixPath = nested || !incompletePrefix ? Path.Combine(compatRoot, "pfx") : compatRoot;
        if (incompletePrefix)
        {
            var dosdevices = Directory.CreateDirectory(Path.Combine(prefixPath, "dosdevices")).FullName;
            File.CreateSymbolicLink(Path.Combine(dosdevices, "r:"), "../../../Games");
            File.WriteAllText(Path.Combine(prefixPath, "keep.txt"), "existing prefix data");
        }
        var winePath = CreateExecutableScript(
            stagingPath,
            "fake-wine.sh",
            $"""
            #!/bin/sh
            printf 'Windows prefix: %s\n' "$WINEPREFIX"
            printf 'Wine user: %s\n' "$USER"
            printf 'C mapping before Wine: %s\n' "$(readlink "$WINEPREFIX/dosdevices/c:")"
            printf 'Z mapping before Wine: %s\n' "$(readlink "$WINEPREFIX/dosdevices/z:")"
            [ -d "$WINEPREFIX/dosdevices/c:" ] && echo 'C drive accessible before Wine'
            mkdir -p '{installPath}'
            printf 'installed' > '{Path.Combine(installPath, "game.exe")}'
            printf '%s\n' "$@"
            """);
        var package = new GogDownloadedInstallerPackage(stagingPath, installerPath, [installerPath]);
        var output = new ConcurrentQueue<string>();
        var service = CreateService(temporaryDirectory.RootPath);

        var result = await service.RunWindowsAsync(
            new GogWindowsInstallerExecutionRequest(
                "789",
                "Test: Game",
                incompletePrefix ? Path.Combine("Prefixes", "gog_789_Test_Game") : null,
                installPath,
                winePath,
                package,
                GogWindowsInstallerPreference.AutoPrefer64,
                true,
                true),
            output.Enqueue);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains($"Windows prefix: {prefixPath}", output);
        if (nested || !incompletePrefix)
            Assert.False(Directory.Exists(Path.Combine(compatRoot, "drive_c")));
        if (!incompletePrefix)
        {
            Assert.Contains("Wine user: steamuser", output);
            Assert.True(Directory.Exists(Path.Combine(prefixPath, "drive_c", "users", "steamuser", "Pictures")));
        }
        Assert.Contains("C mapping before Wine: ../drive_c", output);
        Assert.Contains("Z mapping before Wine: /", output);
        Assert.Contains("C drive accessible before Wine", output);
        if (incompletePrefix)
            Assert.Equal("existing prefix data", File.ReadAllText(Path.Combine(prefixPath, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(installPath, "game.exe")));
        Assert.True(Directory.Exists(
            Path.Combine(temporaryDirectory.RootPath, "Library", "Prefixes", "gog_789_Test_Game")));
        Assert.NotNull(new DirectoryInfo(Path.Combine(prefixPath, "dosdevices", "r:")).LinkTarget);
        Assert.Contains("/DIR=Z:\\", string.Join('\n', output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunWindowsAsync_LongInstallerPathUsesShortAliasForExeAndBin()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("windows-game");
        var staging = temp.CreateDirectory("windows-staging", new string('a', 100), new string('b', 100));
        var installerPath = Path.Combine(staging, "setup_long_gog_game_(12345).exe");
        var companionPath = Path.ChangeExtension(installerPath, ".bin");
        File.WriteAllText(installerPath, "installer");
        File.WriteAllText(companionPath, "companion");
        Assert.True(GogInstallerExecutionService.ToWineWindowsAbsolutePath(installerPath).Length >= 260);
        var wine = CreateExecutableScript(temp.RootPath, "fake-wine.sh", $"""
            #!/bin/sh
            [ -f "$1" ] && [ -f "$(dirname "$1")/setup_long_gog_game_(12345).bin" ] || exit 10
            [ -f './setup_long_gog_game_(12345).bin' ] || exit 11
            printf 'Installer argument: %s\n' "$1"
            printf 'installed' > '{Path.Combine(installPath, "game.exe")}'
            """);
        var package = new GogDownloadedInstallerPackage(staging, installerPath, [installerPath, companionPath]);
        var output = new ConcurrentQueue<string>();

        var result = await CreateService(temp.RootPath).RunWindowsAsync(new("123", "Game", null,
            installPath, wine, package, GogWindowsInstallerPreference.AutoPrefer64, false, false), output.Enqueue);

        Assert.True(result.Success, result.ErrorMessage);
        const string prefix = "Installer argument: ";
        var launchPath = Assert.Single(output, line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        Assert.True(GogInstallerExecutionService.ToWineWindowsAbsolutePath(launchPath).Length < 260);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(launchPath))));
        Assert.True(File.Exists(installerPath));
        Assert.True(File.Exists(companionPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunWindowsAsync_PreservesInvalidExistingMappingAndDoesNotStartWine(bool danglingLink)
    {
        using var temp = new TemporaryDirectory();
        var prefix = temp.CreateDirectory("Library", "Prefixes", "existing");
        var dosdevices = Directory.CreateDirectory(Path.Combine(prefix, "dosdevices")).FullName;
        var mapping = Path.Combine(dosdevices, "c:");
        if (danglingLink) File.CreateSymbolicLink(mapping, "../missing-drive");
        else File.WriteAllText(mapping, "keep this file");
        var staging = temp.CreateDirectory("staging");
        var installer = temp.CreateFile("staging/setup.exe");
        var started = temp.GetPath("wine-started");
        var wine = CreateExecutableScript(staging, "wine", $"#!/bin/sh\ntouch '{started}'\n");

        var result = await CreateService(temp.RootPath).RunWindowsAsync(
            new GogWindowsInstallerExecutionRequest("123", "Game", Path.Combine("Prefixes", "existing"),
                temp.GetPath("game"), wine, new GogDownloadedInstallerPackage(staging, installer, [installer]),
                GogWindowsInstallerPreference.AutoPrefer64, true, true), _ => { });

        Assert.False(result.Success);
        Assert.Contains("C: and Z:", result.ErrorMessage);
        Assert.False(File.Exists(started));
        if (danglingLink) Assert.Equal("../missing-drive", new FileInfo(mapping).LinkTarget);
        else Assert.Equal("keep this file", File.ReadAllText(mapping));
        Assert.True(File.Exists(installer));
    }

    [Fact]
    public async Task RunWindowsAsync_PreservesValidUserDriveMapping()
    {
        using var temp = new TemporaryDirectory();
        var prefix = temp.CreateDirectory("Library", "Prefixes", "existing");
        var userDrive = Directory.CreateDirectory(Path.Combine(prefix, "custom-drive")).FullName;
        var dosdevices = Directory.CreateDirectory(Path.Combine(prefix, "dosdevices")).FullName;
        File.CreateSymbolicLink(Path.Combine(dosdevices, "c:"), "../custom-drive");
        var staging = temp.CreateDirectory("staging");
        var installer = temp.CreateFile("staging/setup.exe");
        var install = temp.CreateDirectory("game");
        var wine = CreateExecutableScript(staging, "wine", $"#!/bin/sh\nprintf installed > '{Path.Combine(install, "game.exe")}'\n");

        var result = await CreateService(temp.RootPath).RunWindowsAsync(
            new GogWindowsInstallerExecutionRequest("123", "Game", prefix, install, wine,
                new GogDownloadedInstallerPackage(staging, installer, [installer]),
                GogWindowsInstallerPreference.AutoPrefer64, true, true), _ => { });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("../custom-drive", new FileInfo(Path.Combine(dosdevices, "c:")).LinkTarget);
        Assert.True(Directory.Exists(userDrive));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunWindowsAsync_CancellationStopsAttributedInstallerWithoutKillingTheSharedServer(bool launcherExits)
    {
        using var temp = new TemporaryDirectory();
        var staging = temp.CreateDirectory("staging");
        var installer = temp.CreateFile("staging/setup.exe");
        var prefix = temp.GetPath("Library/Prefixes/Shared");
        var stoppedPrefix = temp.GetPath("stopped-prefix.txt");
        var detachedPidFile = temp.GetPath("detached-pid.txt");
        var wine = CreateExecutableScript(staging, "wine", $"""
            #!/bin/sh
            setsid /bin/sh -c 'printf "%s" "$$" > "$2"; while :; do :; done' fixture "$1" '{detachedPidFile}' &
            while [ ! -s '{detachedPidFile}' ]; do sleep 0.02; done
            echo installer-ready
            {(launcherExits ? "exit 0" : "exec sleep 30")}
            """);
        CreateExecutableScript(staging, "wineserver", $"#!/bin/sh\nprintf stopped > '{stoppedPrefix}'\n");
        var service = CreateService(temp.RootPath);
        var selectedPrefix = service.ResolveWindowsPrefix("cancel", "Game", prefix).ResolvedWindowsPrefix;
        Assert.NotNull(selectedPrefix);
        var sharedStartInfo = new ProcessStartInfo("/bin/sleep", "30");
        sharedStartInfo.Environment["WINEPREFIX"] = selectedPrefix;
        using var shared = Process.Start(sharedStartInfo)!;
        using var cancellation = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new ConcurrentQueue<string>();
        var execution = service.RunWindowsAsync(
            new GogWindowsInstallerExecutionRequest("cancel", "Game", prefix, temp.GetPath("game"), wine,
                new GogDownloadedInstallerPackage(staging, installer, [installer]),
                GogWindowsInstallerPreference.AutoPrefer64, true, true), line =>
            {
                output.Enqueue(line);
                if (line == "installer-ready") ready.TrySetResult();
            }, cancellation.Token);

        Process? detached = null;
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            detached = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(detachedPidFile)));
            if (launcherExits)
                await Task.Delay(150);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.False(File.Exists(stoppedPrefix));
            Assert.False(shared.HasExited);
            Assert.Contains(output, line => line == $"Windows prefix root: {selectedPrefix}");
            var statusFile = $"/proc/{detached.Id}/stat";
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && IsRunning(statusFile)) await Task.Delay(10);
            Assert.False(IsRunning(statusFile));
            Assert.Contains(output, line => line.Contains("Detached processes", StringComparison.Ordinal));
            Assert.Single(output, line => line.StartsWith("[Windows installer] Attempt", StringComparison.Ordinal));
            Assert.True(File.Exists(installer));
        }
        finally
        {
            cancellation.Cancel();
            if (!shared.HasExited) shared.Kill();
            if (detached is { HasExited: false } && IsRunning($"/proc/{detached.Id}/stat")) detached.Kill();
            detached?.Dispose();
        }

        static bool IsRunning(string statPath)
        {
            try
            {
                var stat = File.ReadAllText(statPath);
                return stat[stat.LastIndexOf(')') + 2] != 'Z';
            }
            catch (DirectoryNotFoundException) { return false; }
            catch (FileNotFoundException) { return false; }
            // procfs can also return ESRCH when the process disappears during the read.
            catch (IOException) when (!File.Exists(statPath)) { return false; }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunWindowsAsync_FailureOrCancellationPreservesExistingWineExports(bool cancel)
    {
        using var root = new TemporaryDirectory();
        var data = root.CreateDirectory("xdg");
        using var environment = new EnvironmentVariableScope(("XDG_DATA_HOME", data));
        var menu = root.CreateDirectory("xdg/applications/wine");
        var existing = root.CreateFile("xdg/applications/wine/Existing.desktop", "older shortcut");
        var newExport = Path.Combine(menu, "New.desktop");
        var staging = root.CreateDirectory("staging");
        var installer = root.CreateFile("staging/setup.exe");
        var game = root.CreateFile("game/my game.exe", "existing game");
        var wine = CreateExecutableScript(staging, "wine", $"""
            #!/bin/sh
            printf '[Desktop Entry]\nExec=env "WINEPREFIX=%s" wine "%s"\n' "$WINEPREFIX" '{game}' > '{existing}'
            cp '{existing}' '{newExport}'
            echo export-ready
            {(cancel ? "exec sleep 30" : "exit 5")}
            """);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var result = CreateService(root.RootPath).RunWindowsAsync(new("123", "Game", null,
            Path.GetDirectoryName(game)!, wine, new(staging, installer, [installer]),
            GogWindowsInstallerPreference.AutoPrefer64, CreateDesktopShortcut: true, CreateStartMenuShortcuts: false),
            line => { if (line == "export-ready") ready.TrySetResult(); }, cancellation.Token);

        if (cancel)
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result.WaitAsync(TimeSpan.FromSeconds(8)));
        }
        else
        {
            Assert.False((await result.WaitAsync(TimeSpan.FromSeconds(8))).Success);
        }

        Assert.False(File.Exists(newExport));
        Assert.Contains(game, await File.ReadAllTextAsync(existing), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWindowsInstallerEntryCandidates_PutsRequestedArchitectureFirst()
    {
        var package = new GogDownloadedInstallerPackage(
            "/staging",
            "/staging/setup_game_x64.exe",
            ["/staging/setup_game_x64.exe", "/staging/setup_game_x86.exe", "/staging/data.bin"]);

        var prefer32 = GogInstallerExecutionService.BuildWindowsInstallerEntryCandidates(
            package,
            GogWindowsInstallerPreference.Prefer32);
        var prefer64 = GogInstallerExecutionService.BuildWindowsInstallerEntryCandidates(
            package,
            GogWindowsInstallerPreference.Prefer64);

        Assert.EndsWith("setup_game_x86.exe", prefer32[0], StringComparison.Ordinal);
        Assert.EndsWith("setup_game_x64.exe", prefer64[0], StringComparison.Ordinal);
        Assert.DoesNotContain(prefer64, path => path.EndsWith(".bin", StringComparison.Ordinal));
    }

    [Fact]
    public void ToWineWindowsAbsolutePath_MapsLinuxPathToWineZDrive()
    {
        Assert.Equal(
            @"Z:\mnt\games\My Game",
            GogInstallerExecutionService.ToWineWindowsAbsolutePath("/mnt/games/My Game"));
    }

    [Theory]
    [InlineData("/games/SimpleGame", false)]
    [InlineData("/games/My Game", true)]
    [InlineData("/games/Game (64-bit)", true)]
    [InlineData("/games/Game$HOME", true)]
    public void HasShellSensitivePathCharacters_ClassifiesInstallerDestinations(string path, bool expected)
    {
        Assert.Equal(expected, GogInstallerExecutionService.HasShellSensitivePathCharacters(path));
    }

    private static string CreateInstallerScript(string stagingPath, string script)
    {
        return CreateExecutableScript(stagingPath, "installer.sh", script);
    }

    private static string CreateExecutableScript(string directory, string fileName, string script)
    {
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, script);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return path;
    }

    private static GogInstallerExecutionService CreateService(string rootPath)
        => new(new GogInstallerProcessService(), Path.Combine(rootPath, "Library"));
}
