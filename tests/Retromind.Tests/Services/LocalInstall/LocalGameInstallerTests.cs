using System.Buffers.Binary;
using System.Diagnostics;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.Services.LocalInstall;

public sealed class LocalGameInstallerTests
{
    [Fact]
    public async Task RunsNativeInstallerInPlaceWithoutChangingItsModeAndSuggestsPlayableFile()
    {
        using var root = new TemporaryDirectory();
        var installerPath = root.CreateFile("source/installer.sh", """
            #!/bin/sh
            # Makeself fixture
            set -eu
            test -f adjacent.dat
            printf '#!/bin/sh\nprintf launch > launched.ok\n' > "$1/play.sh"
            printf '#!/bin/sh\nexit 0\n' > "$1/setup-uninstall.sh"
            chmod +x "$1/play.sh" "$1/setup-uninstall.sh"
            """);
        root.CreateFile("source/adjacent.dat", "kept");
        var mode = File.GetUnixFileMode(installerPath);
        var bytes = File.ReadAllBytes(installerPath);
        var source = LocalInstallerSource.Inspect(installerPath)!;
        Assert.True(source.RecommendInstall);
        var destination = root.GetPath("disk/Game with spaces");
        var service = new LocalGameInstaller(root.GetPath("Library"));

        await service.RunAsync(new(source, LocalInstallPlatform.Linux, destination,
            LaunchCommandLineHelper.QuoteIfNeeded(destination), null), _ => { }, default);

        var targets = LocalGameInstaller.FindLaunchTargets(destination, LocalInstallPlatform.Linux, default);
        var target = Assert.Single(targets, candidate => !candidate.Helper);
        Assert.Equal("play.sh", target.Path);
        Assert.True(File.Exists(root.GetPath("source/adjacent.dat")));
        Assert.Equal(mode, File.GetUnixFileMode(installerPath));
        Assert.Equal(bytes, File.ReadAllBytes(installerPath));
        var item = new MediaItem { MediaType = MediaType.Native, WorkingDirectory = destination,
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = Path.Combine(destination, target.Path), Index = 1 }] };
        var launcher = new LauncherService(root.GetPath("Library"), new AppSettings(), new LaunchLogService(root.GetPath("logs")));
        var started = await launcher.LaunchAsync(item, recordStatistics: false);
        Assert.True(started.IsStarted);
        Assert.Equal("launch", File.ReadAllText(Path.Combine(destination, "launched.ok")));
        Assert.Equal(0, item.PlayCount);
    }

    [Fact]
    public async Task WindowsSetupUsesTheRealFreeGamesDriveAndKeepsMultipartSourceAndTheExistingPrefixForAnAddon()
    {
        using var root = new TemporaryDirectory();
        var library = root.CreateDirectory("Library");
        var source = MakePe(root, "Setup/setup.exe");
        var bin = root.CreateFile("Setup/setup-1.bin", "data");
        var wine = root.CreateFile("runner/wine", """
            #!/bin/sh
            set -eu
            test "$1" = "$PWD/setup.exe"
            test "$(cat ./setup-1.bin)" = data
            test "$#" = 2
            printf '%s' "$2" >> "$WINEPREFIX/invoked.txt"
            """);
        File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Existing prefixes keep occupied drive letters, particularly the preferred R:.
        var prefix = root.CreateDirectory("Library/Prefixes/game");
        root.CreateDirectory("Library/Prefixes/game/drive_c");
        var devices = root.CreateDirectory("Library/Prefixes/game/dosdevices");
        File.CreateSymbolicLink(Path.Combine(devices, "r:"), root.CreateDirectory("Reserved"));
        var exe = LocalMediaSetupView.MultipartEntry([source, bin]);
        Assert.NotNull(exe);
        Assert.True(exe.RecommendInstall);
        var service = new LocalGameInstaller(library);
        var runner = new LocalInstallRunner("Test Wine", WinePrefixRuntime.Wine, wine);
        var target = root.GetPath("Library/Games/PC Games/Game");
        var windows = service.PreviewWindowsTarget(runner, prefix, target, null);
        Assert.Equal(@"Q:\PC Games\Game", windows);
        Assert.Null(service.PreviewWindowsTarget(runner, prefix, root.GetPath("Library/Games/Invalid: folder"), null));

        var request = new LocalInstallRequest(exe, LocalInstallPlatform.Windows, target,
            LaunchCommandLineHelper.QuoteIfNeeded("one argument"), null, runner, prefix, windows);
        await service.RunAsync(request, _ => { }, default);
        var patch = request with { AdditionalSoftware = true, Arguments = "patch", Prefix = "",
            Environment = new Dictionary<string, string> { ["WINEPREFIX"] = prefix },
            ConfirmedDirectory = StoreDirectoryDeletionHelper.CaptureDirectory(target) };
        patch = patch with { ExistingPrefixIdentity = service.CaptureExistingPrefix(runner, patch.Prefix, patch.Environment) };
        await service.RunAsync(patch, _ => { }, default);

        Directory.Move(devices, devices + "-old");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => service.RunAsync(patch, _ => { }, default));
        Assert.False(Directory.Exists(devices));
        Directory.CreateDirectory(devices);
        await Assert.ThrowsAsync<IOException>(() => service.RunAsync(patch, _ => { }, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(devices));
        Assert.Equal("one argumentpatch", File.ReadAllText(Path.Combine(prefix, "invoked.txt")));
        Assert.Equal(root.GetPath("Reserved"), new DirectoryInfo(Path.Combine(devices + "-old", "r:")).LinkTarget);
        Assert.Equal("data", File.ReadAllText(bin));
    }

    [Fact]
    public async Task UmuSetupStartsDirectlyInTheSameNetworkNamespaceWithTheSelectedLocalProton()
    {
        using var root = new TemporaryDirectory();
        var source = LocalInstallerSource.Inspect(MakePe(root, "Setup/setup.exe"))!;
        var library = root.CreateDirectory("Library");
        var proton = CreateUmuProton(root);
        var data = root.CreateDirectory("Runtime Data");
        var runtime = Path.Combine("Runtime Data", "umu", "steamrt3");
        root.CreateFile(Path.Combine(runtime, ".installed.ok"), "ok\n");
        root.CreateFile(Path.Combine(runtime, "VERSIONS.txt"));
        MakeExecutable(root, Path.Combine(runtime, "umu"), "#!/bin/sh\nexit 0\n");
        root.CreateDirectory(runtime, "pressure-vessel");
        root.CreateDirectory(runtime, "sniper_platform_test", "files");

        var ns = new FileInfo("/proc/self/ns/net").LinkTarget;
        var fakeUmu = MakeExecutable(root, "tools/umu-run", """
            #!/bin/sh
            set -eu
            test "$(readlink /proc/self/ns/net)" = "$EXPECTED_NETWORK"
            test "$1" = "$PWD/setup.exe"
            test "$2" = "user option"
            test "$#" = 2
            test "$PROTONPATH" = "$EXPECTED_PROTON"
            test "$GAMEID" = umu-default
            test -z "$STORE$UMU_NO_PROTON$UMU_NO_RUNTIME$RUNTIMEPATH"
            test "$UMU_RUNTIME_UPDATE" = 0
            test "$UMU_HTTP_RETRIES" = 0
            test "$UMU_HTTP_TIMEOUT" = 1
            printf 'setup ran'
            """);

        var runner = new LocalInstallRunner("Test UMU", WinePrefixRuntime.Umu, fakeUmu, ProtonPath: proton);
        var prefix = root.GetPath("Library/Prefixes/game");
        var target = root.GetPath("Library/Games/Game");
        var service = new LocalGameInstaller(library);
        var windows = service.PreviewWindowsTarget(runner, prefix, target, null);
        var log = new List<string>();
        await service.RunAsync(new(source, LocalInstallPlatform.Windows, target, "\"user option\"", null, runner, prefix, windows,
            new Dictionary<string, string>
            {
                ["EXPECTED_NETWORK"] = ns!,
                ["EXPECTED_PROTON"] = proton,
                ["UMU_FOLDERS_PATH"] = data,
                ["XDG_DATA_HOME"] = root.GetPath("Unused XDG data"),
                ["PROTONPATH"] = "GE-Proton",
                ["STORE"] = "gog",
                ["UMU_NO_PROTON"] = "1",
                ["UMU_NO_RUNTIME"] = "1",
                ["RUNTIMEPATH"] = "steamrt2"
            }), log.Add, default);
        Assert.Contains("setup ran", log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UmuSetupWithMissingDependenciesNeverStartsTheRunnerOrPreparesTheDestination(bool hasProton)
    {
        using var root = new TemporaryDirectory();
        var source = LocalInstallerSource.Inspect(MakePe(root, "Setup/setup.exe"))!;
        var launcher = MakeExecutable(root, "tools/umu-run", "#!/bin/sh\nprintf launched > was-invoked\n");
        var runner = new LocalInstallRunner("Test UMU", WinePrefixRuntime.Umu, launcher,
            ProtonPath: hasProton ? CreateUmuProton(root) : "GE-Proton");
        var prefix = root.GetPath("Library/Prefixes/game");
        var destination = root.GetPath("Library/Games/Game");
        var service = new LocalGameInstaller(root.GetPath("Library"));

        var failure = await Assert.ThrowsAsync<IOException>(() => service.RunAsync(new(source, LocalInstallPlatform.Windows,
            destination, "", null, runner, prefix, null,
            new Dictionary<string, string> { ["UMU_FOLDERS_PATH"] = root.GetPath("Unprepared data") }), _ => { }, default));
        Assert.Contains(hasProton ? "steamrt3" : "Proton", failure.Message);
        Assert.False(File.Exists(root.GetPath("Setup/was-invoked")));
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(prefix));
    }

    [Fact]
    public void UmuTestLaunchUsesTheSamePreflightWithTheEffectiveXdgDataDirectory()
    {
        using var root = new TemporaryDirectory();
        var proton = CreateUmuProton(root);
        var startInfo = new ProcessStartInfo { WorkingDirectory = root.RootPath };
        var profile = new EmulatorConfig
        {
            XdgMode = EmulatorConfig.XdgOverrideMode.Custom,
            XdgDataPath = root.GetPath("Profile data")
        };
        new LaunchEnvironmentService().PrepareNativeOrEmulator(startInfo, new MediaItem(), profile, null);
        startInfo.Environment.Remove("UMU_FOLDERS_PATH");
        startInfo.Environment.Remove("container");
        var runtime = Path.Combine("Profile data", "umu", "steamrt3");
        root.CreateFile(Path.Combine(runtime, "VERSIONS.txt"));
        MakeExecutable(root, Path.Combine(runtime, "umu"), "#!/bin/sh\nexit 0\n");
        root.CreateDirectory(runtime, "pressure-vessel");
        root.CreateDirectory(runtime, "sniper_platform_test", "files");

        Assert.Contains("steamrt3", Assert.Throws<IOException>(() => LocalUmuEnvironment.Prepare(startInfo, proton)).Message);
        root.CreateFile(Path.Combine(runtime, ".installed.ok"), "ok\n");
        Assert.Equal(proton, LocalUmuEnvironment.Prepare(startInfo, proton)["PROTONPATH"]);
    }

    [Fact]
    public async Task NonzeroExitCancellationAndUnavailableRunnerNeverCountAsSuccess()
    {
        using var root = new TemporaryDirectory();
        var target = root.GetPath("empty");
        var failing = LocalInstallerSource.Inspect(root.CreateFile("setup/fail.sh", "#!/bin/sh\nexit 42\n"))!;
        var service = new LocalGameInstaller(root.GetPath("Library"));
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            service.RunAsync(new(failing, LocalInstallPlatform.Linux, target, "", null), _ => { }, default));
        Assert.Contains("42", failure.Message);
        var script = LocalInstallerSource.Inspect(root.CreateFile("setup/wait.sh", "#!/bin/sh\nprintf 'started\\n'\nsleep 30\n"))!;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RunAsync(new(script, LocalInstallPlatform.Linux, target, "", null),
                line => { if (line == "started") stop.Cancel(); }, stop.Token));

        var exe = LocalInstallerSource.Inspect(MakePe(root, "setup/setup.exe"))!;
        var destination = root.GetPath("missing-runner");
        var missing = new LocalInstallRunner("Missing", WinePrefixRuntime.Wine, root.GetPath("no-wine"));
        await Assert.ThrowsAsync<IOException>(() =>
            service.RunAsync(new(exe, LocalInstallPlatform.Windows, destination, "", null, missing,
                root.GetPath("Library/Prefixes/game"), @"Z:\missing"), _ => { }, default));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task DoesNotRunOverAnOccupiedOrReplacedDestination()
    {
        using var root = new TemporaryDirectory();
        var entry = root.CreateFile("occupied/save.txt", "keep");
        var script = LocalInstallerSource.Inspect(root.CreateFile("setup/install.sh", "#!/bin/sh\nexit 13\n"))!;
        var service = new LocalGameInstaller(root.GetPath("Library"));
        var destination = root.GetPath("occupied");
        var request = new LocalInstallRequest(script, LocalInstallPlatform.Linux, destination, "", null);
        var error = await Assert.ThrowsAsync<IOException>(() => service.RunAsync(request, _ => { }, default));
        Assert.DoesNotContain("13", error.Message);
        var confirmation = StoreDirectoryDeletionHelper.CaptureDirectory(destination);
        Directory.Move(destination, root.GetPath("before"));
        var replaced = root.CreateFile("occupied/foreign.txt", "foreign");
        await Assert.ThrowsAsync<IOException>(() =>
            service.RunAsync(request with { AdditionalSoftware = true, ConfirmedDirectory = confirmation }, _ => { }, default));
        Assert.Equal("foreign", File.ReadAllText(replaced));
        Assert.Equal("keep", File.ReadAllText(root.GetPath("before", Path.GetFileName(entry))));
    }

    [Fact]
    public void OrdinaryMediaStayInDirectModeAndUnfamiliarExecutablesDoNotSuggestInstallation()
    {
        using var root = new TemporaryDirectory();
        var node = new MediaNode { Name = "Library" };
        var library = root.CreateDirectory("Library");
        var model = new LocalMediaSetupViewModel(library, [new(node, node.Name)], node, [], new(library));
        foreach (var name in new[] { "film.mp4", "book.epub", "comic.cbz", "rom.zip", "unrecognized.exe" })
        {
            var path = root.CreateFile(name, "data");
            var detected = LocalInstallerSource.Inspect(path);
            Assert.Null(detected);
            model.SetSource(path, detected);
            Assert.False(model.IsInstalling);
            Assert.False(model.ShowsUse);
            Assert.False(model.ShowsCopyOptions);
        }
        var game = MakePe(root, "Game.exe");
        model.SetSource(game, LocalInstallerSource.Inspect(game));
        Assert.True(model.ShowsUse);
        Assert.False(model.IsInstalling);
        model.Use = model.Uses.Single(use => use.Install);
        Assert.True(model.IsInstalling);
        Assert.Throws<IOException>(() => model.GetInstallRequest());
    }

    [Fact]
    public async Task LocalInstallationAccessDefersTheQueueAndCannotOverlapTheTargetsGameSession()
    {
        using var root = new TemporaryDirectory();
        var manager = new DownloadManagerService(root.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        using (manager.BeginGameplaySession("current-game", selected: false))
            Assert.Null(manager.TryBeginExclusiveInstallAccess("current-game"));
        var access = Assert.IsAssignableFrom<IDisposable>(manager.TryBeginExclusiveInstallAccess(null));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(new DownloadSettings(), (_, _) =>
        {
            started.TrySetResult();
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            Assert.Null(manager.TryBeginExclusiveInstallAccess(null));
            Assert.True(manager.Enqueue("other", DownloadStore.Gog, DownloadKind.Update));
            Assert.Equal(DownloadState.Queued, Assert.Single(manager.Snapshot()).Job.State);
            access.Dispose();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    internal static string MakePe(TemporaryDirectory root, string name)
    {
        var path = root.CreateFile(name, "");
        Span<byte> header = stackalloc byte[128];
        header.Clear();
        "MZ"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[60..], 64);
        "PE\0\0"u8.CopyTo(header[64..]);
        BinaryPrimitives.WriteUInt16LittleEndian(header[68..], 0x8664);
        File.WriteAllBytes(path, header.ToArray());
        return path;
    }

    internal static string CreateUmuProton(TemporaryDirectory root)
    {
        root.CreateFile("Proton/toolmanifest.vdf", """
            "manifest"
            {
                "version" "2"
                "commandline" "/proton %verb%"
                "require_tool_appid" "1628350"
            }
            """);
        foreach (var executable in new[] { "proton", "files/bin/wine", "files/bin/wineserver" })
            MakeExecutable(root, "Proton/" + executable, "#!/bin/sh\nexit 0\n");
        return root.GetPath("Proton");
    }

    private static string MakeExecutable(TemporaryDirectory root, string relative, string script)
    {
        var path = root.CreateFile(relative, script);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
