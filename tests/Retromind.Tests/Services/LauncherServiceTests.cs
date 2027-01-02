using System.Reflection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Epic;
using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Gog.Playtime;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class LauncherServiceTests
{
    [Theory]
    [InlineData("native")]
    [InlineData("emulator")]
    [InlineData("wine")]
    [InlineData("proton")]
    public async Task GameplaySession_FollowsTheOwnedSuccessorAfterTheLauncherExits(string runner)
    {
        using var temp = new TemporaryDirectory();
        var executable = temp.CreateFile(runner, """
            #!/bin/sh
            /bin/sh -c 'while [ ! -e "$RETROMIND_TEST_RELEASE" ]; do /bin/sleep .05; done' >/dev/null 2>&1 &
            exit 0
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var released = temp.GetPath("release");
        var item = new MediaItem("Owned game session")
        {
            PauseDownloadsWhilePlaying = true,
            MediaType = runner == "native" ? MediaType.Native : MediaType.Emulator,
            LauncherPath = executable,
            Files = [new() { Path = temp.CreateFile(runner is "wine" or "proton" ? "game.exe" : "game.rom") }],
            EnvironmentOverrides = new() { ["RETROMIND_TEST_RELEASE"] = released }
        };
        if (runner == "wine")
            item.EnvironmentOverrides["WINEPREFIX"] = temp.CreateDirectory("wineprefix");
        if (runner == "proton")
            item.EnvironmentOverrides["STEAM_COMPAT_DATA_PATH"] = temp.CreateDirectory("compat-data");

        var rootExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processes = new LaunchProcessService(async (process, ct) =>
        {
            await process.WaitForExitAsync(ct);
            rootExited.TrySetResult();
        }, waitForSuccessors: null);
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        manager.UpdateSettings(new() { GameplayDownloads = GameplayDownloadMode.PauseForSelected });
        manager.Changed += () =>
        {
            if (manager.IsPausedForGameplay)
                paused.TrySetResult();
        };
        var launcher = CreateGameplayLauncher(temp, processes, new SteamProcessTrackingService(), manager.BeginGameplaySession);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var launch = launcher.LaunchAsync(item, recordStatistics: false, cancellationToken: timeout.Token);
        try
        {
            var first = await Task.WhenAny(rootExited.Task, launch).WaitAsync(timeout.Token);
            if (first == launch)
                Assert.Fail((await launch).ErrorMessage ?? "The launch finished before the root exit was observed.");
            await paused.Task.WaitAsync(timeout.Token);
            Assert.False(launch.IsCompleted);
            Assert.True(manager.IsPausedForGameplay);
        }
        finally
        {
            await File.WriteAllTextAsync(released, "");
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
        Assert.False(manager.IsPausedForGameplay);
        Assert.True((await launch).WasSessionTracked);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task GameplaySession_SteamStartsOnlyWhenConfirmedAndRegistersOnce(bool confirmed, bool recordStatistics)
    {
        using var temp = new TemporaryDirectory();
        var item = CreateSteamCommandItem(temp, "Steam gameplay");
        var entered = 0;
        var disposed = 0;
        var tracker = new StubSteamProcessTrackingService(TimeSpan.FromSeconds(20), report: onProcesses =>
        {
            Assert.Equal(0, entered);
            if (!confirmed)
                return;
            onProcesses!([new(100, 1)]);
            onProcesses!([new(100, 1), new(101, 2)]);
            Assert.Equal(1, entered);
            Assert.Equal(0, disposed);
        }, tracked: confirmed);
        var launcher = CreateGameplayLauncher(temp, new LaunchProcessService(), tracker, _ =>
        {
            entered++;
            return new GameplayProbe(() => disposed++);
        });

        var result = await launcher.LaunchAsync(item, recordStatistics: recordStatistics);

        Assert.Equal(1, tracker.PrepareCalls);
        Assert.Equal(1, tracker.TrackCalls);
        Assert.Equal(confirmed, result.WasSessionTracked);
        Assert.Equal(confirmed ? 1 : 0, entered);
        Assert.Equal(entered, disposed);
        Assert.Equal(recordStatistics ? 1 : 0, item.PlayCount);
        Assert.Equal(recordStatistics && confirmed ? TimeSpan.FromSeconds(20) : TimeSpan.Zero, item.TotalPlayTime);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteamWithoutAppIdIsOnlyAHandoff(bool recordStatistics)
    {
        using var temp = new TemporaryDirectory();
        var item = CreateSteamCommandItem(temp, "Steam client");
        item.CustomFields.Clear();
        item.LauncherArgs = "-silent";
        item.OverrideWatchProcess = " ";
        var tracker = new StubSteamProcessTrackingService(TimeSpan.FromSeconds(20));
        var entered = 0;
        var launcher = CreateGameplayLauncher(temp, new LaunchProcessService(), tracker, _ =>
        {
            entered++;
            return new GameplayProbe(() => { });
        });

        var result = await launcher.LaunchAsync(item, recordStatistics: recordStatistics);

        Assert.Equal(LaunchResult.Started, result);
        Assert.Equal(0, tracker.PrepareCalls);
        Assert.Equal(0, tracker.TrackCalls);
        Assert.Equal(0, entered);
        Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());
        Assert.Equal(recordStatistics ? 1 : 0, item.PlayCount);
        Assert.Equal(TimeSpan.Zero, item.TotalPlayTime);
    }

    [Fact]
    public async Task GameplaySession_FailedAndUnobservedStartsNeverRegister()
    {
        using var temp = new TemporaryDirectory();
        var entered = 0;
        var launcher = CreateGameplayLauncher(temp, new LaunchProcessService(), new SteamProcessTrackingService(), _ =>
        {
            entered++;
            return new GameplayProbe(() => { });
        });
        var missing = new MediaItem("Missing executable") { Files = [new() { Path = temp.GetPath("missing") }] };
        Assert.False((await launcher.LaunchAsync(missing, recordStatistics: false)).IsStarted);

        var delegated = temp.CreateFile("heroic", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(delegated, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var external = new MediaItem("Delegated game") { MediaType = MediaType.Command, Files = [new() { Path = delegated }] };
        Assert.True(LauncherService.IsDelegatedCommand(external));
        var result = await launcher.LaunchAsync(external, recordStatistics: false);
        Assert.True(result.IsStarted);
        Assert.False(result.WasSessionTracked);
        Assert.Equal(0, entered);
    }

    private static LauncherService CreateGameplayLauncher(TemporaryDirectory temp, LaunchProcessService processes,
        SteamProcessTrackingService steam, Func<bool, IDisposable> begin)
    {
        var settings = new AppSettings();
        var errors = new RecordingErrorService();
        return new LauncherService(temp.RootPath, settings, new LaunchLogService(temp.GetPath("logs")),
            new LaunchPlaylistService(temp.RootPath, errors), new LaunchEnvironmentService(),
            new WinePrefixService(temp.RootPath, settings), processes, new ProtonPrefixRelocationService(temp.RootPath, settings),
            steam, gogCometSessionService: null, gogPlaytimeSyncService: null, errorService: errors, beginGameplaySession: begin);
    }

    private sealed class GameplayProbe(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    [Theory]
    [InlineData("\"Retro  Games\"", "Retro  Games")]
    [InlineData("\"  Retro\tGames  \"", "  Retro\tGames  ")]
    [InlineData("\"Retro\\\"  Games\"", "Retro\"  Games")]
    [InlineData("\"Retro  Games\\\\\"", "Retro  Games\\")]
    public async Task LaunchAsync_PreservesQuotedNativeArgumentValues(string configured, string expected)
    {
        using var temp = new TemporaryDirectory();
        var executable = temp.CreateFile("argv.sh", "#!/bin/sh\nprintf '%s|[%s]|%s\\n' \"$1\" \"$2\" \"$3\"\nexit 23\n");
        var item = new MediaItem("Native game")
        {
            LauncherArgs = $" \t--profile  {configured}\t  --fullscreen ",
            Files = [new() { Path = executable }]
        };
        var launcher = new LauncherService(temp.RootPath, new AppSettings(), new LaunchLogService(temp.GetPath("logs")));

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Contains($"--profile|[{expected}]|--fullscreen", result.ConsoleOutput);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public async Task LaunchAsync_ChecksParentalProtectionAtStart(bool protectedItem, bool unlocked, bool allowed)
    {
        using var temp = new TemporaryDirectory();
        var settings = new AppSettings
        {
            ParentalLockPasswordEncrypted = "configured",
            ParentalLockUnlocked = unlocked
        };
        var path = temp.CreateFile("game.sh", "#!/bin/sh\nexit 0\n");
        var item = new MediaItem("Game") { IsProtected = protectedItem, Files = [new() { Path = path }] };
        var launcher = new LauncherService(temp.RootPath, settings, new LaunchLogService(temp.GetPath("logs")));

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(allowed, result.IsStarted);
        Assert.Equal(allowed, Directory.Exists(temp.GetPath("logs")));
    }

    [Fact]
    public async Task LaunchAsync_RechecksParentalLockAfterAsyncPreparation()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.CreateFile("game.sh", "#!/bin/sh\nexit 0\n");
        var item = CreateGogItem("GOG game", path);
        item.IsProtected = true;
        var settings = new AppSettings
        {
            EnableGogGalaxyIntegration = true,
            ParentalLockPasswordEncrypted = "configured",
            ParentalLockUnlocked = true
        };
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var comet = new StubGogCometSessionService { StartBlocker = blocker };
        var service = CreateLauncherWithComet(temp, settings, comet);
        var launch = service.LaunchAsync(item, recordStatistics: false);
        try
        {
            await comet.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            settings.ParentalLockUnlocked = false;
        }
        finally { blocker.TrySetResult(); }

        Assert.False((await launch.WaitAsync(TimeSpan.FromSeconds(5))).IsStarted);
        Assert.Equal(1, comet.Session.DisposeCalls);
        Assert.False(Directory.Exists(temp.GetPath("launch-logs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchAsync_PlaylistFailureLaunchesPrimaryAndNeverUsesStalePlaylist(bool failWriting)
    {
        using var temp = new TemporaryDirectory();
        var primary = temp.CreateFile("primary.sh", "#!/bin/sh\nprintf 'primary-fallback-ok\\n'\nexit 23\n");
        var item = new MediaItem("Multi-disc fallback")
        {
            MediaType = MediaType.Emulator,
            LauncherPath = "/bin/sh",
            LauncherArgs = "{file}",
            Files =
            [
                new() { Path = primary, Index = 1 },
                new() { Path = "/games/disc-2.chd", Index = 2 }
            ]
        };
        var playlistPath = new LaunchPlaylistService(temp.RootPath, new RecordingErrorService())
            .ResolveLaunchFilePath(item, ["Games"], true)!;
        var previousBytes = File.ReadAllBytes(playlistPath);
        var errors = new RecordingErrorService();
        var playlists = failWriting
            ? new LaunchPlaylistService(temp.RootPath, errors, (stream, _) =>
            {
                stream.WriteByte(42);
                throw new IOException("Simulated playlist write failure");
            })
            : new LaunchPlaylistService(temp.RootPath, errors);
        if (!failWriting)
            item.Files[1].Path = "";
        var launcher = new LauncherService(temp.RootPath, new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")), playlists);

        var result = await launcher.LaunchAsync(item, nodePath: ["Games"],
            usePlaylistForMultiDisc: true, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Contains("primary-fallback-ok", result.ConsoleOutput);
        Assert.Equal(previousBytes, File.ReadAllBytes(playlistPath));
        Assert.Equal("Launcher.PlaylistCreationFailed", Assert.Single(errors.Reports).Code);
        Assert.All(errors.Notifications, Assert.Null);
        var launchLog = File.ReadAllText(Directory.GetFiles(temp.GetPath("launch-logs")).Single());
        Assert.Contains(primary, launchLog);
        Assert.DoesNotContain(playlistPath, launchLog);
    }

    [Theory]
    [InlineData("steam", "steam://rungameid/123", "-silent steam://rungameid/123")]
    [InlineData("/usr/bin/steam", "steam://rungameid/123", "-silent steam://rungameid/123")]
    [InlineData("steam", "-silent steam://rungameid/123", "-silent steam://rungameid/123")]
    [InlineData("steam", "-SILENT steam://rungameid/123", "-SILENT steam://rungameid/123")]
    [InlineData("heroic", "steam://rungameid/123", "steam://rungameid/123")]
    public void BuildLinuxCommandArguments_AddsSilentOnlyToSteamGameCommands(
        string target,
        string arguments,
        string expected)
    {
        var item = new MediaItem("Steam game")
        {
            LauncherArgs = arguments
        };

        Assert.Equal(expected, LauncherService.BuildLinuxCommandArguments(item, target));
    }

    [Fact]
    public void BuildLinuxCommandArguments_DoesNotChangeUnidentifiedSteamCommand()
    {
        var item = new MediaItem("Steam client")
        {
            LauncherArgs = "-console"
        };

        Assert.Equal("-console", LauncherService.BuildLinuxCommandArguments(item, "steam"));
    }

    [Fact]
    public async Task LaunchAsync_RunsNestedWrapperWhosePathContainsSpaces()
    {
        using var temp = new TemporaryDirectory();
        var outerWrapperPath = temp.CreateFile(
            "outer-wrapper.sh",
            "#!/bin/sh\nexec \"$@\"\n");
        var innerWrapperPath = temp.CreateFile(
            Path.Combine("Inner  Wrapper", "inner-wrapper.sh"),
            "#!/bin/sh\nexec \"$@\"\n");
        var gamePath = temp.CreateFile(
            Path.Combine("Game  Files", "game.sh"),
            "#!/bin/sh\nprintf 'nested-wrapper-ok\\n'\nexit 23\n");
        foreach (var executablePath in new[] { outerWrapperPath, innerWrapperPath, gamePath })
        {
            File.SetUnixFileMode(
                executablePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var item = new MediaItem("Nested wrappers")
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = gamePath
                }
            ]
        };
        LaunchWrapper[] wrappers =
        [
            new() { Path = outerWrapperPath },
            new() { Path = innerWrapperPath }
        ];
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(
            item,
            nativeWrappers: wrappers,
            recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Contains("nested-wrapper-ok", result.ConsoleOutput);
    }

    [Fact]
    public async Task LaunchAsync_NormalizesRelativePrefixWithoutScaffoldingForUnknownRuntime()
    {
        using var temp = new TemporaryDirectory();
        var libraryRoot = temp.CreateDirectory("Library");
        var expectedPrefix = temp.GetPath("Library", "Prefixes", "Trailing Slash Game");
        var scriptPath = temp.CreateFile(
            "print-prefix.sh",
            "#!/bin/sh\nprintf 'WINEPREFIX=%s\\n' \"$WINEPREFIX\" >&2\nexit 23\n");
        var item = new MediaItem("Trailing Slash Game")
        {
            MediaType = MediaType.Native,
            PrefixPath = "Prefixes/Trailing Slash Game//",
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = scriptPath
                }
            ]
        };
        var service = new LauncherService(
            libraryRoot,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Contains($"WINEPREFIX={expectedPrefix}", result.ConsoleOutput);
        Assert.False(Directory.Exists(expectedPrefix));
    }

    [Fact]
    public async Task LaunchAsync_UsesFinalWinePrefixWithoutPreparingConfiguredOrOverridePath()
    {
        using var temp = new TemporaryDirectory();
        var library = temp.CreateDirectory("Library");
        var configured = temp.GetPath("Library", "Prefixes", "Configured");
        var effective = temp.CreateDirectory("Override");
        var profile = temp.CreateDirectory("Override", "drive_c", "users", "steamuser");
        var documents = temp.CreateDirectory("Documents");
        Directory.CreateSymbolicLink(Path.Combine(profile, "Documents"), documents);
        var wine = temp.CreateFile("wine", "#!/bin/sh\nprintf '%s' \"$WINEPREFIX\"\nexit 23\n");
        File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Override game")
        {
            LauncherPath = wine, PrefixPath = configured, MediaType = MediaType.Emulator,
            Files = [new() { Path = temp.CreateFile("game.exe") }],
            EnvironmentOverrides = new() { ["WINEPREFIX"] = effective, ["PROTONPATH"] = temp.GetPath("unused") }
        };
        var logs = new LaunchLogService(temp.GetPath("logs"));
        var launcher = new LauncherService(library, new AppSettings(), logs);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Contains(effective, result.ConsoleOutput);
        Assert.False(Directory.Exists(configured));
        Assert.False(Directory.Exists(Path.Combine(effective, "dosdevices")));
        Assert.Equal(configured, item.PrefixPath);
        var log = await logs.TryReadAsync(item.Id);
        Assert.Contains($"Windows prefix (planned): {effective}", log);
        Assert.Contains($"steamuser/Documents → {documents}", log);
    }

    [Fact]
    public async Task LaunchAsync_DirectProtonRepairsRuntimeLinksInItsActualTreeAndLeavesProfileLinksAlone()
    {
        using var temp = new TemporaryDirectory();
        var library = temp.CreateDirectory("Library");
        var root = temp.CreateDirectory("Library", "Prefixes", "Proton");
        var windows = temp.CreateDirectory("Library", "Prefixes", "Proton", "pfx", "drive_c", "windows");
        var user = temp.CreateDirectory("Library", "Prefixes", "Proton", "pfx", "drive_c", "users", "steamuser");
        var systemDll = Path.Combine(windows, "runtime.dll");
        var oldDll = temp.GetPath("old", "files", "runtime.dll");
        File.CreateSymbolicLink(systemDll, oldDll);
        var documents = Path.Combine(user, "Documents");
        var oldDocuments = temp.GetPath("old", "files", "Documents");
        Directory.CreateSymbolicLink(documents, oldDocuments);
        await File.WriteAllTextAsync(Path.Combine(root, "tracked_files"), "drive_c/windows/runtime.dll\ndrive_c/users/steamuser/Documents\n");
        await File.WriteAllTextAsync(Path.Combine(root, "version"), "11.0-100");
        var replacement = temp.CreateFile("runner/files/runtime.dll");
        temp.CreateDirectory("runner", "files", "Documents");
        temp.CreateFile("other-runner/files/runtime.dll");
        var proton = temp.CreateFile("runner/proton", "#!/bin/sh\nprintf '%s' \"$STEAM_COMPAT_DATA_PATH\"\nexit 23\n");
        File.SetUnixFileMode(proton, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Proton")
        {
            LauncherPath = proton, PrefixPath = root, MediaType = MediaType.Emulator,
            Files = [new() { Path = temp.CreateFile("game.exe") }],
            EnvironmentOverrides = new() { ["PROTONPATH"] = temp.GetPath("other-runner") }
        };
        var launcher = new LauncherService(library, new AppSettings(), new LaunchLogService(temp.GetPath("logs")));

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Contains(root, result.ConsoleOutput);
        Assert.Equal(replacement, new FileInfo(systemDll).LinkTarget);
        Assert.Equal(oldDocuments, new DirectoryInfo(documents).LinkTarget);
        Assert.False(Directory.Exists(Path.Combine(root, "drive_c")));
    }

    [Fact]
    public async Task LaunchAsync_DirectProtonCannotCreateASecondTreeBesideLegacyWineData()
    {
        using var temp = new TemporaryDirectory();
        var library = temp.CreateDirectory("Library");
        var root = temp.CreateDirectory("Library", "Prefixes", "Legacy");
        var save = temp.CreateFile("Library/Prefixes/Legacy/drive_c/save.dat", "keep");
        var proton = temp.CreateFile("proton", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(proton, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Legacy")
        {
            LauncherPath = proton, PrefixPath = root,
            Files = [new() { Path = temp.CreateFile("game.exe") }]
        };
        var logs = new LaunchLogService(temp.GetPath("logs"));
        var launcher = new LauncherService(library, new AppSettings(), logs);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.False(result.IsStarted);
        Assert.False(Directory.Exists(Path.Combine(root, "pfx")));
        Assert.Equal("keep", await File.ReadAllTextAsync(save));
        Assert.Contains($"Windows prefix (planned): {Path.Combine(root, "pfx")}", await logs.TryReadAsync(item.Id));
    }

    [Fact]
    public async Task LaunchAsync_ReturnsFailureWhenExecutableDoesNotExist()
    {
        using var temp = new TemporaryDirectory();
        var missingExecutable = temp.GetPath("missing-game-executable");
        var item = new MediaItem("Missing Game")
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = missingExecutable
                }
            ]
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.False(result.IsStarted);
        Assert.False(result.WasSessionTracked);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.Contains(missingExecutable, result.ErrorMessage);
        Assert.Equal(0, item.PlayCount);
        Assert.Null(item.LastPlayed);
    }

    [Fact]
    public async Task LaunchAsync_ReturnsCapturedOutputWhenProcessExitsEarlyWithError()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile(
            "failing-launch.sh",
            "#!/bin/sh\nprintf 'helpful launcher error\\n' >&2\ni=0\nwhile [ \"$i\" -lt 300 ]; do\n  printf 'diagnostic-line-%03d-xxxxxxxxxxxxxxxx\\n' \"$i\"\n  i=$((i + 1))\ndone\nprintf 'launcher output\\n'\nexit 23\n");
        var item = new MediaItem("Failing Launcher")
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = scriptPath
                }
            ]
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.True(result.WasSessionTracked);
        Assert.Equal(23, result.ExitCode);
        Assert.Contains("helpful launcher error", result.ConsoleOutput);
        Assert.Contains("launcher output", result.ConsoleOutput);
        Assert.True(result.ConsoleOutput!.Length <= 4100);
    }

    [Fact]
    public async Task LaunchAsync_InvalidUtf8OutputDoesNotBreakLaunchTracking()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile(
            "invalid-utf8-output.sh",
            "#!/bin/sh\nprintf '\\200\\201\\202\\377stdout-marker\\n'\nprintf '\\377\\202\\201\\200stderr-marker\\n' >&2\nexit 23\n");
        var item = new MediaItem("Invalid UTF-8 output")
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = scriptPath
                }
            ]
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.True(result.WasSessionTracked);
        Assert.Equal(23, result.ExitCode);
        Assert.Contains("stdout-marker", result.ConsoleOutput);
        Assert.Contains("stderr-marker", result.ConsoleOutput);
    }

    [Fact]
    public async Task LaunchAsync_ReportsTrackedSessionWhenProcessExitWasObserved()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("successful-launch.sh", "#!/bin/sh\nexit 0\n");
        var item = new MediaItem("Successful Launch")
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = scriptPath
                }
            ]
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.True(result.WasSessionTracked);
    }

    [Fact]
    public async Task LaunchAsync_CancelledTrackingDoesNotRecordOrReportCompletedSession()
    {
        var sleepPath = File.Exists("/usr/bin/sleep") ? "/usr/bin/sleep" : "/bin/sleep";
        using var temp = new TemporaryDirectory();
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var item = new MediaItem("Cancelled tracking")
        {
            MediaType = MediaType.Command,
            LauncherArgs = "1",
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = sleepPath
                }
            ]
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, cancellationToken: cancellationTokenSource.Token);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.False(result.WasSessionTracked);
        Assert.Equal(0, item.PlayCount);
        Assert.Equal(TimeSpan.Zero, item.TotalPlayTime);
        Assert.Null(item.LastPlayed);
    }

    [Fact]
    public async Task LaunchAsync_RecordsNonSteamHandoffAsAStartWithoutPlayTime()
    {
        using var temp = new TemporaryDirectory();
        var heroicPath = temp.CreateFile("heroic", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            heroicPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Heroic handoff")
        {
            MediaType = MediaType.Command,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = heroicPath
                }
            ],
            LauncherArgs = "heroic://launch/example"
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.False(result.WasSessionTracked);
        Assert.Equal(1, item.PlayCount);
        Assert.NotNull(item.LastPlayed);
        Assert.Equal(TimeSpan.Zero, item.TotalPlayTime);
    }

    [Theory]
    [InlineData(MediaType.Command)]
    [InlineData(MediaType.Native)]
    public async Task LaunchAsync_TracksSteamAppIdAndReportsCompletedSession(MediaType mediaType)
    {
        using var temp = new TemporaryDirectory();
        var steamPath = temp.CreateFile("steam", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            steamPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Tracked Steam game")
        {
            MediaType = mediaType,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = steamPath
                }
            ],
            LauncherArgs = "steam://rungameid/123"
        };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "steam";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        var steamTracker = new StubSteamProcessTrackingService(TimeSpan.FromSeconds(42));
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")),
            steamProcessTrackingService: steamTracker);

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.True(result.WasSessionTracked);
        Assert.Equal(1, steamTracker.PrepareCalls);
        Assert.Equal(1, steamTracker.TrackCalls);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, true)]
    [InlineData(5 * TimeSpan.TicksPerSecond, 0, true)]
    [InlineData(5 * TimeSpan.TicksPerSecond + 1, 5 * TimeSpan.TicksPerSecond + 1, true)]
    [InlineData(TimeSpan.TicksPerMinute - 1, TimeSpan.TicksPerMinute - 1, true)]
    [InlineData(TimeSpan.TicksPerMinute, TimeSpan.TicksPerMinute, true)]
    public async Task LaunchAsync_UsesMeasuredSteamDurationForLocalStatisticsAndThePlaytimeRequest(
        long durationTicks, long localPlayTimeTicks, bool publishesStatistics)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        var item = CreateSteamCommandItem(temp, "Steam duration fixture");
        var duration = TimeSpan.FromTicks(durationTicks);
        var playtime = new StubGogPlaytimeSyncService();
        var logs = new LaunchLogService(temp.GetPath("logs"));
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var launcher = new LauncherService(temp.RootPath, settings, logs,
            new LaunchPlaylistService(temp.RootPath, new RecordingErrorService()), new LaunchEnvironmentService(),
            new WinePrefixService(temp.RootPath, settings), new LaunchProcessService(),
            new ProtonPrefixRelocationService(temp.RootPath, settings), new StubSteamProcessTrackingService(duration),
            gogCometSessionService: null, gogPlaytimeSyncService: playtime);
        var statistics = new List<MediaItem>();
        launcher.StatisticsUpdated += statistics.Add;

        var result = await launcher.LaunchAsync(item);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.True(result.WasSessionTracked);
        Assert.False(result.WasStoppedByUser);
        Assert.Equal(publishesStatistics ? 1 : 0, item.PlayCount);
        Assert.Equal(publishesStatistics, item.LastPlayed.HasValue);
        Assert.Equal(publishesStatistics ? 1 : 0, statistics.Count);
        Assert.Equal(TimeSpan.FromTicks(localPlayTimeTicks), item.TotalPlayTime);
        var request = Assert.Single(playtime.Reports);
        Assert.Same(item, request.Item);
        Assert.Equal(duration, request.Duration);
        Assert.Equal(1, playtime.SyncRequests);
        Assert.Contains("Outcome: Tracked session completed", await logs.TryReadAsync(item.Id));
    }

    [Fact]
    public async Task LaunchAsync_SteamTrackingFailureReportsWarningAndPreservesLaunch()
    {
        // Arrange: Launch works but session tracking fails
        using var temp = new TemporaryDirectory();
        var item = CreateSteamCommandItem(temp, "Steam tracking failure");
        var errors = new RecordingErrorService();
        var steamTracker = new StubSteamProcessTrackingService(
            TimeSpan.Zero,
            failure: new InvalidOperationException("Simulated tracking failure"));

        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")),
            steamProcessTrackingService: steamTracker,
            errorService: errors);

        // Act: check only session tracking without statistics update
        var result = await service.LaunchAsync(item, recordStatistics: false);

        // Assert: start is working but the tracking fails
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.False(result.WasSessionTracked);

        var report = Assert.Single(errors.Reports);
        Assert.Equal("Launcher.SessionTrackingFailed", report.Code);
        Assert.Equal(ErrorSeverity.Warning, report.Severity);
        var context = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(report.Context);
        Assert.Equal(item.Id, context["ItemId"]);
        Assert.Equal("SteamAppId", context["TrackingMode"]);
        Assert.Equal("TrackSteamAppId", context["Phase"]);
        Assert.Equal(nameof(InvalidOperationException), context["ExceptionType"]);
        Assert.Null(report.Exception);
        Assert.Null(Assert.Single(errors.Notifications));
    }

    [Fact]
    public async Task LaunchAsync_StatisticsFailureReportsWarningAndPreservesTrackedSession()
    {
        AvaloniaTestDispatcher.EnsureStarted();

        using var temp = new TemporaryDirectory();
        var item = CreateSteamCommandItem(temp, "Statistics update failure");
        var errors = new RecordingErrorService();
        var steamTracker = new StubSteamProcessTrackingService(TimeSpan.FromSeconds(42));

        item.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MediaItem.LastPlayed))
                throw new InvalidOperationException("Simulated statistics failure");
        };

        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")),
            steamProcessTrackingService: steamTracker,
            errorService: errors);

        var result = await service.LaunchAsync(item);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.True(result.WasSessionTracked);

        var report = Assert.Single(errors.Reports);
        Assert.Equal("Launcher.StatisticsUpdateFailed", report.Code);
        Assert.Equal(ErrorSeverity.Warning, report.Severity);

        var context = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(report.Context);
        Assert.Equal(item.Id, context["ItemId"]);
        Assert.Equal("UpdateTrackedSession", context["Phase"]);
        Assert.Equal(nameof(InvalidOperationException), context["ExceptionType"]);
        Assert.Null(report.Exception);
        Assert.Null(Assert.Single(errors.Notifications));
    }

    [Fact]
    public async Task LaunchAsync_CancelledSteamTrackingDoesNotRecordAPartialSession()
    {
        using var temp = new TemporaryDirectory();
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var item = CreateSteamCommandItem(temp, "Cancelled Steam game");
        var errors = new RecordingErrorService();
        var steamTracker = new BlockingSteamProcessTrackingService();
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")),
            steamProcessTrackingService: steamTracker,
            errorService: errors);

        var result = await service.LaunchAsync(
            item,
            cancellationToken: cancellationTokenSource.Token);

        Assert.False(result.WasSessionTracked);
        Assert.Equal(0, item.PlayCount);
        Assert.Equal(TimeSpan.Zero, item.TotalPlayTime);
        Assert.Null(item.LastPlayed);
        Assert.Empty(errors.Reports);
    }

    [Fact]
    public async Task LaunchAsync_ManualWatchProcessTakesPriorityOverSteamAppIdTracking()
    {
        using var temp = new TemporaryDirectory();
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var item = CreateSteamCommandItem(temp, "Manually tracked Steam game");
        item.OverrideWatchProcess = "retromind-process-that-does-not-exist";
        var steamTracker = new StubSteamProcessTrackingService(TimeSpan.FromSeconds(42));
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")),
            steamProcessTrackingService: steamTracker);

        await service.LaunchAsync(item, cancellationToken: cancellationTokenSource.Token);

        Assert.Equal(0, steamTracker.PrepareCalls);
        Assert.Equal(0, steamTracker.TrackCalls);
    }

    [Fact]
    public async Task LaunchAsync_DoesNotMarkFailedSteamHandoffAsTrackedSession()
    {
        using var temp = new TemporaryDirectory();
        var steamPath = temp.CreateFile("steam", "#!/bin/sh\nexit 23\n");
        File.SetUnixFileMode(
            steamPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Failed Steam handoff")
        {
            MediaType = MediaType.Command,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = steamPath
                }
            ],
            LauncherArgs = "steam://rungameid/123"
        };
        var service = new LauncherService(
            temp.RootPath,
            new AppSettings(),
            new LaunchLogService(temp.GetPath("launch-logs")));

        var result = await service.LaunchAsync(item, recordStatistics: false);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.Equal(23, result.ExitCode);
        Assert.False(result.WasSessionTracked);
    }

    [Theory]
    [InlineData(MediaType.Command, "steam", "steam://rungameid/123")]
    [InlineData(MediaType.Native, "steam", "steam://rungameid/123")]
    [InlineData(MediaType.Command, "heroic", "epic://example")]
    [InlineData(MediaType.Command, "steam://rungameid/123", "")]
    [InlineData(MediaType.Command, "xdg-open", "heroic://example")]
    public void IsDelegatedCommand_RecognizesStoreAndProtocolHandoffs(
        MediaType mediaType,
        string target,
        string arguments)
    {
        var item = new MediaItem("Delegated command")
        {
            MediaType = mediaType,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = target
                }
            ],
            LauncherArgs = arguments
        };

        Assert.True(LauncherService.IsDelegatedCommand(item));
    }

    [Fact]
    public void IsDelegatedCommand_DoesNotClassifyRegularCommandAsHandoff()
    {
        var item = new MediaItem("Regular command")
        {
            MediaType = MediaType.Command,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = "/usr/bin/example-game"
                }
            ]
        };

        Assert.False(LauncherService.IsDelegatedCommand(item));
    }

    [Fact]
    public async Task LaunchAsync_PersistsCopyableLogAndRedactsSecrets()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile(
            "logged-launch.sh",
            "#!/bin/sh\nprintf 'launch-log-marker\\n' >&2\nexit 23\n");
        var item = new MediaItem("Logged Game")
        {
            MediaType = MediaType.Native,
            LauncherArgs = "--token command-secret --mode test",
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = scriptPath
                }
            ]
        };
        item.EnvironmentOverrides["TEST_TOKEN"] = "environment-secret";
        item.EnvironmentOverrides["DXVK_HUD"] = "fps";
        var launchLogs = new LaunchLogService(temp.GetPath("launch-logs"));
        var service = new LauncherService(temp.RootPath, new AppSettings(), launchLogs);

        var result = await service.LaunchAsync(
            item,
            environmentOverrides: item.EnvironmentOverrides,
            recordStatistics: false);
        var log = await launchLogs.TryReadAsync(item.Id);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.NotNull(log);
        Assert.Contains("Title: Logged Game", log);
        Assert.Contains($"Executable: {scriptPath}", log);
        Assert.Contains("Arguments: --token <redacted> --mode test", log);
        Assert.Contains("TEST_TOKEN=<redacted>", log);
        Assert.Contains("DXVK_HUD=fps", log);
        Assert.Contains("Exit code: 23", log);
        Assert.Contains("launch-log-marker", log);
        Assert.DoesNotContain("command-secret", log);
        Assert.DoesNotContain("environment-secret", log);
    }

    [Fact]
    public async Task LaunchAsync_RedactsSecretsFromPreparedEpicLaunchThroughoutTheSavedLog()
    {
        const string argumentSecret = "epic-exchange-secret";
        const string environmentSecret = "epic-environment-secret";
        using var temp = new TemporaryDirectory();
        var legendaryOutput = $$"""
            {
              "game_parameters": [],
              "user_parameters": [],
              "egl_parameters": [
                "-AUTH_LOGIN=unused",
                "-AUTH_PASSWORD={{argumentSecret}}",
                "-AUTH_TYPE=exchangecode",
                "-epicapp=ExampleGame"
              ],
              "environment": {
                "EPIC_AUTH_TOKEN": "{{environmentSecret}}"
              }
            }
            """;
        var epicLaunchService = new EpicLaunchService(
            new LegendaryCliClient(
                new SingleResultLegendaryProcessRunner(
                    new LegendaryCliResult(0, legendaryOutput, string.Empty))));
        var preparation = await epicLaunchService.PrepareAsync("ExampleGame");
        var scriptPath = temp.CreateFile(
            "epic-launch.sh",
            "#!/bin/sh\nprintf '%s\\n' \"$@\" >&2\nprintf 'env=%s\\n' \"$EPIC_AUTH_TOKEN\" >&2\nexit 23\n");
        var item = new MediaItem("Epic launch")
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = scriptPath
                }
            ]
        };
        var launchLogs = new LaunchLogService(temp.GetPath("launch-logs"));
        var launcher = new LauncherService(temp.RootPath, new AppSettings(), launchLogs);

        var result = await launcher.LaunchAsync(
            item,
            environmentOverrides: preparation.Environment,
            additionalLaunchArguments: preparation.Arguments,
            recordStatistics: false);
        var log = await launchLogs.TryReadAsync(item.Id);

        Assert.Equal(LaunchOutcome.ExitedEarly, result.Outcome);
        Assert.NotNull(log);
        Assert.Contains("-AUTH_PASSWORD=<redacted>", log);
        Assert.Contains("EPIC_AUTH_TOKEN=<redacted>", log);
        Assert.DoesNotContain(argumentSecret, log);
        Assert.DoesNotContain(environmentSecret, log);
    }

    [Fact]
    public async Task LaunchAsync_CompletesCometSessionForEnabledGogGame()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-game.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG game", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService();
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.True(result.IsStarted);
        Assert.Equal(1, cometService.StartCalls);
        Assert.Equal(1, cometService.Session.CompleteCalls);
        Assert.Equal(0, cometService.Session.DisposeCalls);
    }

    [Fact]
    public async Task LaunchAsync_ReturnsWhileCometCompletesInBackground()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-background-completion.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG background completion", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService();
        var completionBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        cometService.Session.CompletionBlocker = completionBlocker;
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        try
        {
            var result = await launcher
                .LaunchAsync(item, recordStatistics: false)
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(result.IsStarted);
            Assert.Equal(1, cometService.Session.CompleteCalls);
            Assert.False(completionBlocker.Task.IsCompleted);
        }
        finally
        {
            completionBlocker.TrySetResult();
            await launcher.StopPendingGogCometCompletionAsync();
        }
    }

    [Fact]
    public async Task PrepareForShutdownAsync_AllowsPendingCometToFinishWithinGracePeriod()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-shutdown-grace.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG shutdown grace", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService();
        var completionBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        cometService.Session.CompletionBlocker = completionBlocker;
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        await launcher.LaunchAsync(item, recordStatistics: false);
        var shutdownTask = launcher.PrepareForShutdownAsync(TimeSpan.FromSeconds(2));

        Assert.False(shutdownTask.IsCompleted);
        completionBlocker.SetResult();
        await shutdownTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(cometService.Session.CompletionCancellationObserved);
    }

    [Fact]
    public async Task PrepareForShutdownAsync_CancelsPendingCometAfterGracePeriod()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-shutdown-timeout.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG shutdown timeout", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService();
        cometService.Session.CompletionBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        await launcher.LaunchAsync(item, recordStatistics: false);
        await launcher
            .PrepareForShutdownAsync(TimeSpan.FromMilliseconds(50))
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(cometService.Session.CompletionCancellationObserved);
    }

    [Fact]
    public async Task PrepareForShutdownAsync_WaitsForActiveGogLaunchLocalCompletion()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-shutdown-local.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG shutdown local completion", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService
        {
            StartBlocker = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        var launchTask = launcher.LaunchAsync(item, recordStatistics: false);
        await cometService.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var shutdownTask = launcher.PrepareForShutdownAsync(TimeSpan.FromMilliseconds(200));

        Assert.False(shutdownTask.IsCompleted);
        cometService.StartBlocker.SetResult();
        await shutdownTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(launchTask.IsCompleted);
        Assert.Equal(0, cometService.Session.CompleteCalls);
        Assert.Equal(0, cometService.Session.DisposeCalls);

        launcher.ResumeAfterCancelledShutdown();
        var launch = await launchTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(launch.IsStarted);
        Assert.Equal(1, cometService.Session.CompleteCalls);
        Assert.Equal(0, cometService.Session.DisposeCalls);
    }

    public enum PreparedPrefixCase { Normal, Resume, ChangedPrefix, ParentalLock, FinalClose, Cancellation }

    [Theory]
    [InlineData("umu-run", PreparedPrefixCase.Normal)]
    [InlineData("umu-run", PreparedPrefixCase.Resume)]
    [InlineData("umu-run", PreparedPrefixCase.ChangedPrefix)]
    [InlineData("proton", PreparedPrefixCase.ChangedPrefix)]
    [InlineData("umu-run", PreparedPrefixCase.ParentalLock)]
    [InlineData("umu-run", PreparedPrefixCase.FinalClose)]
    [InlineData("umu-run", PreparedPrefixCase.Cancellation)]
    public async Task LaunchAsync_ValidatesPreparedCometStartAtTheShutdownBoundary(string runner, PreparedPrefixCase scenario)
    {
        if (!OperatingSystem.IsLinux())
            return;

        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var executable = temp.CreateFile(runner, """
            #!/bin/sh
            printf '%s\n' "$WINEPREFIX" "$STEAM_COMPAT_DATA_PATH" "$(pwd -P)" > "$1"
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var item = CreateGogItem("Prepared prefix fixture", executable);
        item.WorkingDirectory = temp.RootPath;
        item.IsProtected = scenario == PreparedPrefixCase.ParentalLock;
        var plannedPath = temp.GetPath("unused default");
        item.PrefixPath = plannedPath;

        var work = temp.CreateDirectory("work");
        var prefix = temp.CreateDirectory("work", "compat");
        var started = temp.GetPath("started");
        IReadOnlyList<LaunchWrapper>? wrappers = null;
        var useWrapper = runner == "umu-run";
        if (useWrapper)
            wrappers = [new() { Path = "/usr/bin/env", Args = "-C work WINEPREFIX=compat STEAM_COMPAT_DATA_PATH=compat {file}" }];
        else
            item.EnvironmentOverrides["STEAM_COMPAT_DATA_PATH"] = prefix;
        var pfx = Path.Combine(prefix, "pfx");
        var customTarget = temp.GetPath("custom-target");

        var settings = new AppSettings
        {
            EnableGogGalaxyIntegration = true,
            ParentalLockPasswordEncrypted = "configured",
            ParentalLockUnlocked = true
        };
        var readiness = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var comet = new StubGogCometSessionService { StartBlocker = readiness };
        var launcher = CreateLauncherWithComet(temp, settings, comet);
        var launch = launcher.LaunchAsync(item, nativeWrappers: wrappers, additionalLaunchArguments: [started],
            recordStatistics: false, cancellationToken: cancellation.Token);
        string? freshPrefixError = null;

        try
        {
            await comet.StartEntered.Task.WaitAsync(cancellation.Token);
            if (scenario != PreparedPrefixCase.Normal)
                launcher.BeginShutdown();
            readiness.SetResult();

            if (scenario != PreparedPrefixCase.Normal)
            {
                var closeDecision = typeof(LauncherService).GetField("_resumePreparedCometLaunch",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                while (closeDecision.GetValue(launcher) == null && !launch.IsCompleted)
                    await Task.Delay(10, cancellation.Token);
                Assert.False(launch.IsCompleted);
                Assert.False(File.Exists(started));

                if (scenario == PreparedPrefixCase.ChangedPrefix)
                {
                    if (useWrapper)
                    {
                        temp.CreateDirectory("custom-target");
                        Directory.CreateSymbolicLink(pfx, customTarget);
                    }
                    else
                        temp.CreateDirectory("work", "compat", "drive_c");

                    var freshStarted = temp.GetPath("fresh-started");
                    var fresh = new LauncherService(temp.GetPath("Library"), new AppSettings(),
                        new LaunchLogService(temp.GetPath("fresh-logs")));
                    var freshResult = await fresh.LaunchAsync(item, nativeWrappers: wrappers,
                        additionalLaunchArguments: [freshStarted], recordStatistics: false, cancellationToken: cancellation.Token);
                    Assert.Equal(LaunchOutcome.StartFailed, freshResult.Outcome);
                    Assert.NotEmpty(freshResult.ErrorMessage!);
                    Assert.False(File.Exists(freshStarted));
                    freshPrefixError = freshResult.ErrorMessage;
                }
                else if (scenario == PreparedPrefixCase.ParentalLock)
                {
                    settings.ParentalLockUnlocked = false;
                }

                if (scenario == PreparedPrefixCase.FinalClose)
                    await launcher.FinishCometShutdownAsync().WaitAsync(cancellation.Token);
                else if (scenario == PreparedPrefixCase.Cancellation)
                    await cancellation.CancelAsync();
                else
                    launcher.ResumeAfterCancelledShutdown();
            }

            var result = await launch.WaitAsync(TimeSpan.FromSeconds(5));
            var shouldStart = scenario is PreparedPrefixCase.Normal or PreparedPrefixCase.Resume;
            Assert.Equal(shouldStart ? LaunchOutcome.Started : LaunchOutcome.StartFailed, result.Outcome);
            Assert.Equal(shouldStart, File.Exists(started));
            Assert.Equal(shouldStart ? 1 : 0, comet.Session.CompleteCalls);
            Assert.Equal(shouldStart ? 0 : 1, comet.Session.DisposeCalls);
            Assert.False(Directory.Exists(plannedPath));
            if (shouldStart && useWrapper)
                Assert.Equal(["compat", "compat", work], await File.ReadAllLinesAsync(started));
            if (scenario == PreparedPrefixCase.ChangedPrefix)
            {
                Assert.Equal(freshPrefixError, result.ErrorMessage);
                if (useWrapper)
                    Assert.Equal(customTarget, new DirectoryInfo(pfx).LinkTarget);
                else
                    Assert.False(Directory.Exists(pfx));
            }
        }
        finally
        {
            readiness.TrySetResult();
            await cancellation.CancelAsync();
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task LaunchAsync_DoesNotStartCometWhenIntegrationIsDisabled()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-game.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG game", scriptPath);
        var cometService = new StubGogCometSessionService();
        var launcher = CreateLauncherWithComet(temp, new AppSettings(), cometService);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.True(result.IsStarted);
        Assert.Equal(0, cometService.StartCalls);
    }

    [Fact]
    public async Task LaunchAsync_CometStartupFailureDoesNotBlockGogGame()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-game.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG game", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService
        {
            StartException = new CometProcessException("Comet test failure.")
        };
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.True(result.IsStarted);
        Assert.True(result.WasSessionTracked);
        Assert.Equal(1, cometService.StartCalls);
    }

    [Fact]
    public async Task LaunchAsync_DisposesCometImmediatelyWhenGameCannotStart()
    {
        using var temp = new TemporaryDirectory();
        var item = CreateGogItem("Missing GOG game", temp.GetPath("missing-game"));
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService();
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.False(result.IsStarted);
        Assert.Equal(1, cometService.StartCalls);
        Assert.Equal(0, cometService.Session.CompleteCalls);
        Assert.Equal(1, cometService.Session.DisposeCalls);
    }

    [Fact]
    public async Task LaunchAsync_DoesNotStartCometForLegacyExternalGogCommand()
    {
        using var temp = new TemporaryDirectory();
        var heroicPath = temp.CreateFile("heroic", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            heroicPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("Delegated GOG game", heroicPath);
        item.MediaType = MediaType.Command;
        item.LauncherArgs = "heroic://launch/example";
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var cometService = new StubGogCometSessionService();
        var launcher = CreateLauncherWithComet(temp, settings, cometService);

        var result = await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.True(result.IsStarted);
        Assert.Equal(0, cometService.StartCalls);
    }

    [Fact]
    public async Task TryReportGogPlaytimeSessionAsync_ReportsCompletedTrackedSession()
    {
        using var temp = new TemporaryDirectory();
        var item = CreateGogItem("GOG playtime game", temp.GetPath("game"));
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var playtimeService = new StubGogPlaytimeSyncService();
        var launcher = CreateLauncherWithComet(
            temp,
            settings,
            new StubGogCometSessionService(),
            playtimeService);
        var startedAt = new DateTimeOffset(2026, 10, 25, 12, 30, 45, TimeSpan.Zero);
        var duration = TimeSpan.FromMinutes(12);

        await launcher.TryReportGogPlaytimeSessionAsync(item, startedAt, duration);

        var report = Assert.Single(playtimeService.Reports);
        Assert.Same(item, report.Item);
        Assert.Equal(startedAt, report.StartedAtUtc);
        Assert.Equal(duration, report.Duration);
        Assert.Equal(1, playtimeService.SyncRequests);
    }

    [Fact]
    public async Task TryReportGogPlaytimeSessionAsync_QueueFailureDoesNotEscapeOrRequestSync()
    {
        using var temp = new TemporaryDirectory();
        var playtimeService = new StubGogPlaytimeSyncService
        {
            EnqueueFailure = new GogPlaytimeQueueException(GogPlaytimeQueueFailure.Write)
        };
        var launcher = CreateLauncherWithComet(temp,
            new AppSettings { EnableGogGalaxyIntegration = true },
            new StubGogCometSessionService(), playtimeService);

        await launcher.TryReportGogPlaytimeSessionAsync(
            CreateGogItem("GOG game", temp.GetPath("game")),
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

        Assert.Single(playtimeService.Reports);
        Assert.Equal(0, playtimeService.SyncRequests);
    }

    [Fact]
    public async Task LaunchAsync_DoesNotReportGogPlaytimeForTestLaunch()
    {
        using var temp = new TemporaryDirectory();
        var scriptPath = temp.CreateFile("gog-test-launch.sh", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = CreateGogItem("GOG test launch", scriptPath);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true };
        var playtimeService = new StubGogPlaytimeSyncService();
        var launcher = CreateLauncherWithComet(
            temp,
            settings,
            new StubGogCometSessionService(),
            playtimeService);

        await launcher.LaunchAsync(item, recordStatistics: false);

        Assert.Empty(playtimeService.Reports);
        Assert.Equal(0, playtimeService.SyncRequests);
    }

    private static MediaItem CreateGogItem(string title, string launchPath)
    {
        var item = new MediaItem(title)
        {
            MediaType = MediaType.Native,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = launchPath
                }
            ]
        };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123456";
        return item;
    }

    private static LauncherService CreateLauncherWithComet(
        TemporaryDirectory temp,
        AppSettings settings,
        IGogCometSessionService cometSessionService,
        IGogPlaytimeSyncService? playtimeSyncService = null)
    {
        var libraryRoot = temp.CreateDirectory("Library");
        return new LauncherService(
            libraryRoot,
            settings,
            new LaunchLogService(temp.GetPath("launch-logs")),
            new LaunchPlaylistService(libraryRoot, new RecordingErrorService()),
            new LaunchEnvironmentService(),
            new WinePrefixService(libraryRoot, settings),
            new LaunchProcessService(),
            new ProtonPrefixRelocationService(libraryRoot, settings),
            new SteamProcessTrackingService(),
            cometSessionService,
            playtimeSyncService);
    }

    private sealed class SingleResultLegendaryProcessRunner(LegendaryCliResult result)
        : ILegendaryCliProcessRunner
    {
        public Task<LegendaryCliResult> RunAsync(
            LegendaryCliCommand command,
            CancellationToken ct = default) =>
            Task.FromResult(result);
    }

    private sealed class StubGogCometSessionService : IGogCometSessionService
    {
        internal int StartCalls { get; private set; }
        internal StubGogCometGameSession Session { get; } = new();
        internal Exception? StartException { get; init; }
        internal TaskCompletionSource? StartBlocker { get; init; }
        internal TaskCompletionSource StartEntered { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IGogCometGameSession?> TryStartAsync(
            MediaItem item, Action<CometProcessLifetime> startProcess,
            CancellationToken ct = default)
        {
            StartCalls++;
            StartEntered.TrySetResult();
            if (StartException != null)
                throw StartException;
            if (StartBlocker != null)
                await StartBlocker.Task.WaitAsync(ct);

            return Session;
        }
    }

    private sealed class StubGogCometGameSession : IGogCometGameSession
    {
        internal int CompleteCalls { get; private set; }
        internal int DisposeCalls { get; private set; }
        internal bool CompletionCancellationObserved { get; private set; }
        internal TaskCompletionSource? CompletionBlocker { get; set; }

        public async Task CompleteAsync(CancellationToken ct = default)
        {
            CompleteCalls++;
            if (CompletionBlocker != null)
            {
                try
                {
                    await CompletionBlocker.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    CompletionCancellationObserved = true;
                    throw;
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubGogPlaytimeSyncService : IGogPlaytimeSyncService
    {
        internal List<ReportCall> Reports { get; } = [];
        internal int SyncRequests { get; private set; }
        internal Exception? EnqueueFailure { get; init; }

        public Task EnqueueSessionAsync(
            MediaItem item,
            DateTimeOffset startedAtUtc,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            Reports.Add(new ReportCall(item, startedAtUtc, duration));
            if (EnqueueFailure != null)
                return Task.FromException(EnqueueFailure);
            return Task.CompletedTask;
        }

        public void RequestPendingSync() => SyncRequests++;

        public Task TrySyncPendingAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed record ReportCall(
        MediaItem Item,
        DateTimeOffset StartedAtUtc,
        TimeSpan Duration);

    private sealed class StubSteamProcessTrackingService(TimeSpan duration, Exception? failure = null,
        Action<Action<IReadOnlyCollection<SteamProcessIdentity>>?>? report = null, bool tracked = true)
        : SteamProcessTrackingService(
            "/proc",
            _ => { },
            enabled: false,
            observationDuration: TimeSpan.Zero,
            initialPollInterval: TimeSpan.Zero,
            steadyPollInterval: TimeSpan.Zero,
            quietPeriod: TimeSpan.Zero,
            candidateConfirmationDuration: TimeSpan.Zero)
    {
        internal int PrepareCalls { get; private set; }
        internal int TrackCalls { get; private set; }

        internal override SteamProcessTrackingSession? Prepare(uint appId, string? title)
        {
            PrepareCalls++;
            return new SteamProcessTrackingSession(
                1,
                appId,
                title ?? string.Empty,
                new HashSet<SteamProcessIdentity>());
        }

        internal override Task<SteamProcessTrackingResult> TrackAsync(
            SteamProcessTrackingSession? session,
            Action<IReadOnlyCollection<SteamProcessIdentity>>? onGameProcessesDetected = null,
            CancellationToken cancellationToken = default)
        {
            TrackCalls++;
            if (failure is not null)
                return Task.FromException<SteamProcessTrackingResult>(failure);
            report?.Invoke(onGameProcessesDetected);
            return Task.FromResult(new SteamProcessTrackingResult(tracked, duration));
        }
    }

    private sealed class BlockingSteamProcessTrackingService()
        : SteamProcessTrackingService(
            "/proc",
            _ => { },
            enabled: false,
            observationDuration: TimeSpan.Zero,
            initialPollInterval: TimeSpan.Zero,
            steadyPollInterval: TimeSpan.Zero,
            quietPeriod: TimeSpan.Zero,
            candidateConfirmationDuration: TimeSpan.Zero)
    {
        internal override SteamProcessTrackingSession? Prepare(uint appId, string? title)
            => new(1, appId, title ?? string.Empty, new HashSet<SteamProcessIdentity>());

        internal override async Task<SteamProcessTrackingResult> TrackAsync(
            SteamProcessTrackingSession? session,
            Action<IReadOnlyCollection<SteamProcessIdentity>>? onGameProcessesDetected = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return SteamProcessTrackingResult.NotTracked;
        }
    }

    private static MediaItem CreateSteamCommandItem(TemporaryDirectory temp, string title)
    {
        var steamPath = temp.CreateFile(
            "steam",
            "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(
            steamPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem(title)
        {
            MediaType = MediaType.Command,
            Files =
            [
                new MediaFileRef
                {
                    Kind = MediaFileKind.Absolute,
                    Path = steamPath
                }
            ],
            LauncherArgs = "steam://rungameid/123"
        };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "steam";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        return item;
    }

}
