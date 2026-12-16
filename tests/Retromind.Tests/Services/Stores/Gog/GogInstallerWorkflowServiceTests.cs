using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogInstallerWorkflowServiceTests
{
    private static GogInstallerDownloadFile VerifiedInstallerFile(string url, string path)
    {
        var bytes = File.ReadAllBytes(path);
        return new GogInstallerDownloadFile(url, Path.GetFileName(path), bytes.Length)
        {
            Checksum = new GogDownloadChecksum(bytes.Length,
                Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)))
        };
    }

    [Theory]
    [InlineData("recovered", true, true, 2)]
    [InlineData("partial", false, null, 2)]
    [InlineData("failed-with-existing", false, null, 2)]
    [InlineData("reinstall", true, true, 1)]
    [InlineData("stale-reinstall", false, null, 2)]
    [InlineData("no-manifest", true, false, 1)]
    [InlineData("invalid-manifest", true, false, 1)]
    [InlineData("validation-disabled", true, null, 1)]
    [InlineData("native-inno", true, true, 1)]
    [InlineData("inno-multilingual", true, true, 1)]
    [InlineData("inno-missing-recovered", true, true, 2)]
    [InlineData("inno-damaged-recovered", true, true, 2)]
    [InlineData("inno-unconfirmed-missing", true, false, 1)]
    public async Task WindowsInstall_ValidatesFilesFromTheSelectedPackage(
        string scenario, bool success, bool? verified, int attempts)
    {
        using var temp = new TemporaryDirectory();
        var bin = temp.CreateDirectory("bin");
        using var environment = new EnvironmentVariableScope(("PATH", bin), ("RETROMIND_GOG_VERIFY_MD5", null));
        var install = temp.CreateDirectory("Game");
        var staging = temp.CreateDirectory(".retromind-gog-installers", "123", "windows");
        var setup = Path.Combine(staging, "setup.exe");
        var part = Path.Combine(staging, "setup-1.bin");
        const string manifestName = "goggame-123.hashdb";
        var hashDb = temp.GetPath(manifestName);
        var installedHashDb = Path.Combine(install, manifestName);
        var game = Path.Combine(install, "game.exe");
        var air = Path.Combine(install, "Adobe AIR.dll");
        File.WriteAllText(setup, "fixture");
        var innoFallback = scenario.StartsWith("inno-", StringComparison.Ordinal);
        if (scenario != "native-inno" && !innoFallback)
            File.WriteAllBytes(part, "Rar!\x1a\x07\0"u8.ToArray());
        File.WriteAllBytes(hashDb, scenario == "invalid-manifest" ? [0] :
            innoFallback ? GogPackageHashDbTests.BuildHashDb(manifestName) :
            scenario == "native-inno"
                ? GogPackageHashDbTests.BuildHashDb(manifestName, ("game.exe", "game"), ("Adobe AIR.dll", "air"))
                : GogPackageHashDbTests.BuildHashDb(manifestName, ("/game.exe", "game"), ("/Adobe AIR.dll", "air")));
        var size = new FileInfo(hashDb).Length;
        var archiveReader = temp.CreateFile("bin/7z", $$"""
            #!/bin/sh
            case "$1" in
              l)
                [ "$6" = '{{part}}' ] || exit 5
                /usr/bin/cat <<'INVENTORY'
            Path = game/game.exe
            Folder = -
            Size = 4

            Path = game/Adobe AIR.dll
            Folder = -
            Size = 3

            Path = game/{{manifestName}}
            Folder = -
            Size = {{size}}
            INVENTORY
                ;;
              x)
                [ "$5" = '{{part}}' ] || exit 5
                /usr/bin/cat '{{hashDb}}'
                ;;
              *) exit 5 ;;
            esac
            """);
        var wine = temp.CreateFile("bin/wine", $$"""
            #!/bin/sh
            silent=no
            for arg do
                case "$arg" in
                    /LOG=Z:*) log=$(printf '%s' "${arg#/LOG=Z:}" | /usr/bin/tr '\\' '/') ;;
                    /DIR=*) destination=${arg#/DIR=} ;;
                    /SILENT) silent=yes ;;
                esac
            done
            case '{{scenario}}' in
                failed-with-existing) exit 1 ;;
                reinstall|stale-reinstall) ;;
                *)
                    printf game > '{{game}}'
                    if [ '{{scenario}}' = native-inno ] || { [ '{{scenario}}' = recovered ] && [ "$silent" = no ]; }; then
                        printf air > '{{air}}'
                        /usr/bin/cp '{{hashDb}}' '{{installedHashDb}}'
                    fi
                    ;;
            esac
            : > "$log"
            case '{{scenario}}' in
                inno-*)
                    printf '2026-11-25 09:28:12.732   -- File entry --\n' >> "$log"
                    printf '2026-11-25 09:28:12.732   Dest filename: %s\\game.exe\n' "$destination" >> "$log"
                    printf '2026-11-25 09:28:12.732   Successfully installed the file.\n' >> "$log"
                    ;;
            esac
            case '{{scenario}}' in
                inno-multilingual) printf air > '{{air}}' ;;
                inno-missing-recovered|inno-damaged-recovered)
                    printf '2026-11-25 09:28:12.732   -- File entry --\n' >> "$log"
                    printf '2026-11-25 09:28:12.732   Dest filename: %s\\Adobe AIR.dll\n' "$destination" >> "$log"
                    printf '2026-11-25 09:28:12.732   Successfully installed the file.\n' >> "$log"
                    if [ "$silent" = no ]; then
                        printf air > '{{air}}'
                    elif [ '{{scenario}}' = inno-damaged-recovered ]; then
                        printf bad > '{{air}}'
                    fi
                    ;;
            esac
            printf '2026-11-25 09:29:12.732   Installation process succeeded.\n' >> "$log"
            printf '2026-11-25 09:29:12.758   Log closed.\n' >> "$log"
            """);
        foreach (var script in new[] { wine, archiveReader })
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (scenario == "native-inno")
        {
            var innoextract = temp.CreateFile("bin/innoextract", $$"""
                #!/bin/sh
                while [ "$#" -gt 0 ]; do
                    case "$1" in
                        --list-languages) exit 0 ;;
                        --list-sizes) printf 'app/content with spaces/en/\n4 game.exe\n3 Adobe AIR.dll\n{{size}} {{manifestName}}\n'; exit ;;
                        --output-dir) /usr/bin/cp '{{hashDb}}' "$2/{{manifestName}}"; exit ;;
                    esac
                    shift
                done
                exit 6
                """);
            File.SetUnixFileMode(innoextract, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (innoFallback)
        {
            var innoextract = temp.CreateFile("bin/innoextract", $$"""
                #!/bin/sh
                language=
                dump=no
                checksums=no
                omit_temp=no
                action=
                while [ "$#" -gt 0 ]; do
                    case "$1" in
                        --list-languages) printf 'de-DE German\nen-US English\nes-ES Spanish\nfr-FR French\npl-PL Polish\nru-RU Russian\n'; exit ;;
                        --language) language="$2"; shift ;;
                        --dump) dump=yes ;;
                        --list-checksums) checksums=yes ;;
                        --exclude-temp) omit_temp=yes ;;
                        --list-sizes) action=list ;;
                        --output-dir) /usr/bin/cp '{{hashDb}}' "$2/{{manifestName}}"; exit ;;
                    esac
                    shift
                done
                [ -n "$language" ] && [ "$action" = list ] && [ "$omit_temp" = yes ] || exit 2
                if [ "$checksums" = yes ] && [ "$dump" = yes ]; then
                    /usr/bin/cat <<'LIST'
                4 MD5 c8d46d341bea4fd5bff866a65ff8aea9 {app}\game.exe
                3 MD5 3c4588116394d2164657875b7430907e {app}\Adobe AIR.dll
                4 MD5 c8d46d341bea4fd5bff866a65ff8aea9 {tmp}\helper.exe
                4 MD5 c8d46d341bea4fd5bff866a65ff8aea9 {commonappdata}\GOG.com\uninstall.dll
                LIST
                else
                    printf '4 game.exe\n3 Adobe AIR.dll\n{{size}} {{manifestName}}\n'
                fi
                """);
            File.SetUnixFileMode(innoextract, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var save = temp.CreateFile("Game/save.dat", "existing save");
        if (scenario is "reinstall" or "stale-reinstall" or "failed-with-existing")
        {
            File.WriteAllText(game, "game");
            File.WriteAllText(air, scenario == "stale-reinstall" ? "bad" : "air");
            File.Copy(hashDb, installedHashDb);
        }

        var item = new MediaItem("Game") { Files = [new() { Path = game }] };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = install;
        GogInstallDirectorySafety.WriteMarker(install, item);
        var packagePaths = scenario is "no-manifest" or "native-inno" || innoFallback ? new[] { setup } : [setup, part];
        var package = new GogInstallerPackage("123", GogInstallPlatform.Windows, "Game", "1",
            packagePaths.Select(path => VerifiedInstallerFile($"https://invalid.example/{Path.GetFileName(path)}", path))
                .ToArray());
        var output = new ConcurrentQueue<string>();

        var result = await CreateService(temp.RootPath).RunAsync(new(item, "123", install, GogInstallPlatform.Windows,
            package, staging, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, false,
            TrackBaseGameInstallation: true, ValidatePackageFiles: scenario != "validation-disabled"), output.Enqueue);

        Assert.True(result.Success == success, string.Join('\n', output));
        Assert.Equal(verified, result.PackageFilesVerified);
        Assert.Equal(attempts, output.Count(line => line.StartsWith("[Windows installer] Attempt ", StringComparison.Ordinal)));
        Assert.Equal("existing save", File.ReadAllText(save));
        // Only the successful UI flow may publish the final install marker.
        Assert.True(GogInstallDirectorySafety.IsIncomplete(install, item));
        if (!success)
            Assert.Equal(GogInstallerWorkflowFailureStage.Execution, result.FailureStage);
        if (scenario is "recovered" or "partial")
            Assert.Contains(output, line => line.Contains("Required package file is missing", StringComparison.Ordinal) &&
                line.Contains("Adobe AIR.dll", StringComparison.Ordinal));
        if (scenario == "stale-reinstall")
            Assert.Contains("wrong MD5", result.ErrorMessage);
        if (scenario == "inno-missing-recovered")
            Assert.Contains(output, line => line.Contains("Required package file is missing: 'Adobe AIR.dll'."));
        if (scenario == "inno-damaged-recovered")
            Assert.Contains(output, line => line.Contains("Required package file has the wrong size or checksum: 'Adobe AIR.dll'."));
        if (innoFallback && verified == true)
            Assert.Contains(output, line => line.Contains("Inno-Dateiliste: Checked 2 of 2; direct matches 2"));
        if (verified == false)
            Assert.Contains("[Package files] Installation completed. File integrity was not verified.", output);
        if (scenario == "no-manifest")
            Assert.Contains("[Package files] innoextract is not available in PATH.", output);
    }

    [Theory]
    [InlineData("GE-Proton")]
    [InlineData("Valve Proton")]
    public async Task WindowsInstall_UsesSystemWineAndSharesPortableProfileWithSelectedProton(string runnerName)
    {
        using var temp = new TemporaryDirectory();
        var bin = temp.CreateDirectory("bin");
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("PATH", bin), ("USER", "linux-user"));
        var library = temp.CreateDirectory("Library");
        var install = temp.CreateDirectory("Library", "Games", "Game");
        var staging = temp.CreateDirectory("staging");
        var installer = temp.CreateFile("staging/setup.exe", "fixture");
        var runnerRoot = temp.CreateDirectory(runnerName);
        var wine = temp.CreateFile("bin/wine", """
            #!/bin/sh
            [ "$USER" = steamuser ] || exit 2
            [ -d "$WINEPREFIX/dosdevices/c:" ] && [ -d "$WINEPREFIX/dosdevices/z:" ] || exit 3
            printf 'save' > "$WINEPREFIX/drive_c/users/steamuser/Documents/setup-save"
            printf 'installed' > "$WINEPREFIX/dosdevices/r:/Game/game.exe"
            printf 'installer used system wine\n'
            """);
        var umu = temp.CreateFile("bin/umu-run", """
            #!/bin/sh
            [ "$USER" = linux-user ] || exit 2
            [ -d "$PROTONPATH" ] || exit 3
            [ "$WINEPREFIX" = "$STEAM_COMPAT_DATA_PATH" ] || exit 4
            [ -f "$WINEPREFIX/pfx/drive_c/users/steamuser/Documents/setup-save" ] || exit 5
            [ -f "$WINEPREFIX/pfx/dosdevices/r:/Game/game.exe" ] || exit 6
            printf 'runner saw installer profile\n'
            exit 23
            """);
        foreach (var script in new[] { wine, umu })
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var item = new MediaItem("Game")
        {
            MediaType = MediaType.Emulator,
            LauncherPath = umu,
            PrefixPath = Path.Combine("Prefixes", "Game"),
            RunnerVersionId = runnerName,
            Files = [new() { Path = Path.Combine(install, "game.exe") }]
        };
        var package = new GogInstallerPackage("123", GogInstallPlatform.Windows, "Game", "1",
            [VerifiedInstallerFile("https://invalid.example/setup.exe", installer)]);
        var output = new ConcurrentQueue<string>();

        var result = await CreateService(temp.RootPath).RunAsync(new(item, "123", install, GogInstallPlatform.Windows,
            package, staging, GogWindowsInstallerPreference.AutoPrefer64, true, true, false, false, false),
            output.Enqueue);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("installer used system wine", output);
        Assert.Equal(runnerName, item.RunnerVersionId);
        var launcher = new LauncherService(library, new AppSettings(), new LaunchLogService(temp.GetPath("launch-logs")));
        var launch = await launcher.LaunchAsync(item, environmentOverrides: new Dictionary<string, string>
        {
            ["PROTONPATH"] = runnerRoot
        }, recordStatistics: false);

        Assert.Equal(23, launch.ExitCode);
        Assert.Contains("runner saw installer profile", launch.ConsoleOutput);
        Assert.Equal(runnerName, item.RunnerVersionId);
    }

    [Theory]
    [InlineData("success", null)]
    [InlineData("signal", "code 139")]
    [InlineData("error", "code 4")]
    [InlineData("truncated-log", "log does not confirm")]
    [InlineData("wine-crash", "crashed (exit code 0)")]
    [InlineData("fallback-success", null)]
    [InlineData("fallback-no-change", "did not place or update files")]
    public async Task WindowsInstall_RequiresSuccessfulSetupAndRetainsLogs(string scenario, string? expectedError)
    {
        using var temp = new TemporaryDirectory();
        var bin = temp.CreateDirectory("bin");
        using var environment = new EnvironmentVariableScope(("PATH", bin));
        var install = temp.CreateDirectory("Game");
        var staging = temp.CreateDirectory(".retromind-gog-installers", "123", "windows");
        var installer = Path.Combine(staging, "setup.exe");
        File.WriteAllText(installer, "fixture");
        var save = temp.CreateFile("Game/save.dat", "existing save");
        var partial = temp.GetPath("Game/game.exe");
        var wine = temp.CreateFile("bin/wine", $$"""
            #!/bin/sh
            ulimit -c 0
            silent=no
            for arg do
                case "$arg" in
                    /LOG=Z:*) log=$(printf '%s' "${arg#/LOG=Z:}" | /usr/bin/tr '\\' '/') ;;
                    /SILENT) silent=yes ;;
                esac
            done
            printf 'Wine setup stderr (%s)\n' "$silent" >&2
            if [ '{{scenario}}' != fallback-no-change ] || [ "$silent" = yes ]; then
                printf 'partial payload (%s)' "$silent" > '{{partial}}'
            fi
            printf '2026-11-25 08:27:00.000   Starting the installation process.\n' > "$log"
            case '{{scenario}}' in
                signal) kill -s SEGV "$$" ;;
                error) exit 4 ;;
                truncated-log) exit 0 ;;
                wine-crash) echo 'wine: Unhandled page fault on read access' >&2; exit 0 ;;
                fallback-*) [ "$silent" = no ] || exit 4 ;;
            esac
            printf '2026-11-25 08:27:02.000   Installation process succeeded.\n' >> "$log"
            printf '2026-11-25 08:27:02.001   Log closed.\n' >> "$log"
            """);
        File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var item = new MediaItem("Game") { Files = [new() { Path = partial }] };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = install;
        GogInstallDirectorySafety.WriteMarker(install, item);
        var package = new GogInstallerPackage("123", GogInstallPlatform.Windows, "Game", "1",
            [VerifiedInstallerFile("https://invalid.example/setup.exe", installer)]);
        var output = new ConcurrentQueue<string>();

        var result = await CreateService(temp.RootPath).RunAsync(new(item, "123", install, GogInstallPlatform.Windows,
            package, staging, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, false,
            TrackBaseGameInstallation: true), output.Enqueue);

        Assert.Equal(expectedError == null, result.Success);
        var fallbackExpected = scenario != "success";
        Assert.Equal(fallbackExpected, output.Any(line => line.Contains("Starting interactive fallback", StringComparison.Ordinal)));
        Assert.Contains("Wine setup stderr (yes)", output);
        Assert.Equal("existing save", File.ReadAllText(save));
        var lastWriter = fallbackExpected && scenario != "fallback-no-change" ? "no" : "yes";
        Assert.Equal($"partial payload ({lastWriter})", File.ReadAllText(partial));
        Assert.Equal(GogInstallDirectoryStatus.OwnedDirectory,
            GogInstallDirectorySafety.Assess(install, item, rejectSymbolicLinks: true).Status);
        Assert.True(GogInstallDirectorySafety.IsIncomplete(install, item));
        Assert.False(GogMediaItemStateHelper.IsInstalled(item));
        Assert.True(GogMediaItemStateHelper.ShouldOfferInstall(item));
        if (expectedError == null)
        {
            // The library workflow writes the final marker after resolving the executable.
            GogInstallDirectorySafety.WriteMarker(install, item);
            Assert.True(GogMediaItemStateHelper.IsInstalled(item));
        }
        else
        {
            Assert.Equal(GogInstallerWorkflowFailureStage.Execution, result.FailureStage);
            Assert.Contains(expectedError, result.ErrorMessage);
            Assert.Contains("may contain an incomplete installation", result.ErrorMessage);
        }

        Assert.Equal(GogStagingCleanupStatus.Protected,
            GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(result.DownloadedPackage!.StagingDirectory).Status);
        Assert.True(File.Exists(installer));
        var logDirectory = Assert.Single(Directory.GetDirectories(temp.GetPath("installer-logs")));
        var logs = Directory.GetFiles(logDirectory, "inno-setup-*.log");
        Assert.Equal(fallbackExpected ? 2 : 1, logs.Length);
        Assert.All(logs, path => Assert.Contains("Starting the installation process.", File.ReadAllText(path)));
        if (expectedError != null)
            Assert.Contains(expectedError, File.ReadAllText(Path.Combine(logDirectory, "retromind-install.log")));
        Assert.Contains("Wine setup stderr (yes)", File.ReadAllText(Path.Combine(logDirectory, "retromind-install.log")));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task RunAsync_ReusesDownloadAndHandlesSelectedArchive(bool keepInstaller, bool archiveBlocked, bool unassignedArchive)
    {
        using var temporaryDirectory = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temporaryDirectory.GetPath("Retromind.AppImage")));
        var installPath = temporaryDirectory.CreateDirectory("Library", "Games", "Workflow Game");
        var stagingPath = temporaryDirectory.CreateDirectory(
            "Library",
            "Games",
            "Workflow Game",
            ".retromind-gog-installers",
            "123",
            "linux");
        var installerPath = CreateInstallerScript(stagingPath);
        var package = new GogInstallerPackage(
            "123",
            GogInstallPlatform.Linux,
            "Workflow installer",
            "1.0",
            [VerifiedInstallerFile("https://invalid.example/installer.sh", installerPath)]);
        var item = new MediaItem { Id = "workflow-item", Title = "Workflow Game" };
        var output = new ConcurrentQueue<string>();
        var service = CreateService(temporaryDirectory.RootPath);
        var settings = new DownloadSettings
        {
            KeepGogInstallers = keepInstaller,
            GogArchiveDirectory = archiveBlocked ? temporaryDirectory.GetPath("blocked-archive") : null
        };
        if (settings.GogArchiveDirectory is { } blockedPath)
            File.WriteAllText(blockedPath, "keep");
        if (unassignedArchive)
        {
            temporaryDirectory.CreateFile("Offline/Older title/installer.sh", "historical original");
            settings = GogArchiveVolume.Confirm(settings with { GogArchiveDirectory = "Offline" });
        }

        var result = await service.RunAsync(
            new GogInstallerWorkflowRequest(
                item,
                "123",
                installPath,
                GogInstallPlatform.Linux,
                package,
                stagingPath,
                GogWindowsInstallerPreference.AutoPrefer64,
                CreateDesktopShortcut: false,
                CreateStartMenuShortcuts: false,
                CleanInstall: false,
                UseTemporaryLinuxDestination: true,
                RequireLinuxPayloadChange: true,
                DownloadSettings: settings),
            output.Enqueue);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.DownloadedPackage);
        Assert.True(File.Exists(Path.Combine(installPath, "game.x86_64")));
        Assert.Single(Directory.GetFiles(temporaryDirectory.GetPath("installer-logs"),
            "retromind-install.log", SearchOption.AllDirectories));
        Assert.Contains(output, line => line.Contains("Validating 1/1", StringComparison.Ordinal));
        Assert.Contains(output, line => line.StartsWith("Detailed log file:", StringComparison.Ordinal));
        Assert.Equal(archiveBlocked || unassignedArchive, result.ArchivePending);
        if (unassignedArchive)
        {
            Assert.True(File.Exists(installerPath));
            Assert.Single(Directory.GetDirectories(temporaryDirectory.GetPath("Offline")));
            Assert.Equal("historical original", File.ReadAllText(temporaryDirectory.GetPath("Offline/Older title/installer.sh")));
            return;
        }
        if (archiveBlocked)
        {
            Assert.True(File.Exists(installerPath));
            Assert.Equal("keep", File.ReadAllText(settings.GogArchiveDirectory!));
            return;
        }

        var archive = GogInstallerArchive.GetPackageDirectory(settings, package, "123", item.Title);
        var archivedFile = Path.Combine(archive, Path.GetFileName(installerPath));
        Assert.Equal(keepInstaller, File.Exists(archivedFile));
        if (keepInstaller)
        {
            Assert.Equal(File.ReadAllText(installerPath), File.ReadAllText(archivedFile));
            Assert.Equal(GogStagingCleanupStatus.Protected, result.StagingUse!.Release().Status);
            Assert.True(File.Exists(installerPath));
            Assert.True(File.Exists(archivedFile));
            Assert.False(File.Exists(Path.Combine(archive, "retromind-install.log")));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ArchiveRecoveryAndInstallationUseDifferentPayloadIntents(bool dlc, bool providerVerified)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("Library", "Games", "Game");
        var item = new MediaItem("Game");
        var gameExe = Path.Combine(target, "main-game.x86_64");
        File.WriteAllText(gameExe, "existing base game");
        SetOwnedLaunch(item, target, gameExe);
        var fixture = CreateInstallerScript(root.CreateDirectory("fixture"));
        var resultName = dlc ? "dlc-data.bin" : "game.x86_64";
        var script = File.ReadAllText(fixture).Replace("game.x86_64", resultName, StringComparison.Ordinal)
            .Replace("printf 'game'", "printf 'ZZZ'", StringComparison.Ordinal);
        // Equal sizes and metadata still permit distinct representations when GOG has no hash.
        byte[] Variant(char value) => Encoding.UTF8.GetBytes(script.Replace("ZZZ", value.ToString(), StringComparison.Ordinal));
        var handler = new ReplacementInstallerHandler(Variant('A'));
        using var client = new HttpClient(handler);
        var service = CreateService(root.RootPath, client);
        var file = new GogInstallerDownloadFile("https://cdn.invalid/setup.sh", "setup.sh", handler.Payload.Length)
        {
            Checksum = providerVerified ? new GogDownloadChecksum(handler.Payload.Length,
                Convert.ToHexString(System.Security.Cryptography.MD5.HashData(handler.Payload))) : null
        };
        var package = new GogInstallerPackage(dlc ? "456" : "123", GogInstallPlatform.Linux,
            dlc ? "DLC" : "Main game", "1.0", [file]);
        var staging = Path.Combine(target, ".retromind-gog-installers", package.GameId, "linux",
            GogInstallerArchive.GetRevision(package));
        var unavailable = new DownloadSettings { KeepGogInstallers = true, GogArchiveDirectory = "Offline" };
        var request = new GogInstallerWorkflowRequest(item, "123", target, GogInstallPlatform.Linux, package,
            staging, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, false,
            DownloadSettings: unavailable);
        var first = await service.RunAsync(request, _ => { });
        Assert.True(first.Success, first.ErrorMessage);
        Assert.True(first.ArchivePending);
        var oldestFile = first.DownloadedPackage!.EntryFilePath;
        var oldestPayload = first.DownloadedPackage.LocalPayload?.Revision ?? GogInstallerArchive.GetRevision(package);
        Assert.Equal("A", File.ReadAllText(Path.Combine(target, resultName)));
        Assert.Equal(oldestPayload, GogInstallerPayload.ReadArchiveRetryRevision(staging));
        Assert.Equal(1, handler.Requests);
        Assert.Equal(GogStagingCleanupStatus.Retained,
            GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(staging).Status);

        if (!providerVerified)
        {
            handler.Payload = Variant('B');
            // Installing the explicitly selected prepared payload still executes its own verified snapshot.
            var explicitInstall = await service.RunAsync(request with
            {
                RequireCachedPayload = true,
                PreparedPayloadRevision = oldestPayload
            }, _ => { });
            Assert.True(explicitInstall.Success, explicitInstall.ErrorMessage);
            Assert.Equal("A", File.ReadAllText(Path.Combine(target, resultName)));
            Assert.Equal(1, handler.Requests);

            handler.Reject = true;
            var failed = await service.RunAsync(request, _ => { });
            Assert.False(failed.Success);
            Assert.Equal(GogInstallerWorkflowFailureStage.Download, failed.FailureStage);
            Assert.Equal(Variant('A'), File.ReadAllBytes(oldestFile));
            Assert.Equal(oldestPayload, GogInstallerPayload.ReadArchiveRetryRevision(staging));
            handler.Reject = false;
        }

        var second = await service.RunAsync(request, _ => { });
        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal(providerVerified ? "A" : "B", File.ReadAllText(Path.Combine(target, resultName)));
        Assert.Equal(providerVerified ? 1 : 3, handler.Requests);
        Assert.Equal(Variant('A'), File.ReadAllBytes(oldestFile));
        Assert.Equal(providerVerified, second.DownloadedPackage!.EntryFilePath == oldestFile);

        if (!providerVerified)
        {
            handler.Payload = Variant('C');
            var third = await service.RunAsync(request, _ => { });
            Assert.True(third.Success, third.ErrorMessage);
            Assert.Equal("C", File.ReadAllText(Path.Combine(target, resultName)));
            Assert.NotEqual(oldestFile, third.DownloadedPackage!.EntryFilePath);
            Assert.Equal(Variant('B'), File.ReadAllBytes(second.DownloadedPackage.EntryFilePath));
        }

        var confirmed = GogArchiveVolume.Confirm(unavailable);
        var archiveStore = new GogArchiveManifestStore();
        if (dlc)
        {
            root.CreateDirectory("Offline", "Individually named game");
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await archiveStore.SaveAsync(confirmed,
                await archiveStore.LoadAsync(confirmed), new("123", "Game", "Individually named game"))).Status);
        }
        var transfers = handler.Requests;
        Assert.True(GogInstallerWorkflowService.HasPendingArchives(staging));
        var archived = await service.RetryPendingArchivesAsync(package, staging, target, "123", "Game",
            confirmed, CancellationToken.None);
        Assert.Equal(providerVerified ? 1 : 3, archived);
        Assert.False(GogInstallerWorkflowService.HasPendingArchives(staging));
        Assert.Equal(transfers, handler.Requests);
        Assert.Equal(providerVerified ? "A" : "C", File.ReadAllText(Path.Combine(target, resultName)));
        var overview = await archiveStore.LoadOverviewAsync(confirmed);
        Assert.All(overview.Receipts, receipt =>
        {
            Assert.Equal(package.GameId, receipt.Assignment.ProductId);
            Assert.Equal(dlc ? "123" : null, receipt.Assignment.BaseProductId);
            if (dlc)
                Assert.Equal("Individually named game", receipt.Assignment.RelativePath);
        });
        var archivedContent = overview.Receipts
            .Select(receipt => File.ReadAllText(root.GetPath("Offline", receipt.SourceDirectory, "setup.sh")))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(providerVerified ? [Encoding.UTF8.GetString(Variant('A'))]
            : new[] { Variant('A'), Variant('B'), Variant('C') }.Select(Encoding.UTF8.GetString).Order(StringComparer.Ordinal),
            archivedContent);
    }

    private sealed class ReplacementInstallerHandler(byte[] payload) : HttpMessageHandler
    {
        internal byte[] Payload { get; set; } = payload;
        internal bool Reject { get; set; }
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(Reject ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DlcUpdateAndReapplicationRecordTheirPredecessorAndRespectCleanupConsent(bool cleanup, bool reapply)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var executable = temp.CreateFile("Library/Games/Game/game.x86_64", "base game");
        var installPath = Path.GetDirectoryName(executable)!;
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, installPath, executable);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        if (cleanup)
            settings = GogArchiveVolume.Validate(settings).AllowFutureCleanup(settings);
        temp.CreateDirectory("Offline", "Game");
        var store = new GogArchiveManifestStore();
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await store.SaveAsync(settings, await store.LoadAsync(settings),
            new("123", "Game", "Game"))).Status);
        var service = CreateService(temp.RootPath);
        var authorization = GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid());
        var installed = await InstallDlcAsync("1", null);
        if (reapply)
            File.Delete(Path.Combine(installPath, "addon.dat"));
        var updated = await InstallDlcAsync("2", installed);
        var receipts = (await store.LoadOverviewAsync(settings)).Receipts;
        var previous = Assert.Single(receipts, receipt => receipt.PackageRevision == installed);
        var replacement = Assert.Single(receipts, receipt => receipt.PackageRevision == updated);
        Assert.Equal("456", replacement.Assignment.ProductId);
        Assert.Equal("123", replacement.Assignment.BaseProductId);
        Assert.Equal(GogArchivePredecessor.From(previous), Assert.Single(replacement.Replaces));
        Assert.Equal(authorization?.Consent, replacement.CleanupConsent);
        Assert.Equal("installed 2", File.ReadAllText(Path.Combine(installPath, "addon.dat")));
        Assert.Equal("base game", File.ReadAllText(executable));
        var archivePath = temp.GetPath("Offline");
        var superseded = Path.Combine(archivePath, previous.SourceDirectory, previous.Files.Single().RelativePath);
        await store.RunCleanupAsync(settings, [], () => true);
        Assert.True(File.Exists(superseded));
        if (authorization != null)
        {
            Assert.False(await store.CompleteInstallCleanupAsync(settings, authorization, "123", updated));
            Assert.True(await store.CompleteInstallCleanupAsync(settings, authorization, "456", updated));
            Assert.Equal(GogArchiveCleanupRun.Finished, await new GogArchiveManifestStore().RunCleanupAsync(settings, [], () => true));
            Assert.False(File.Exists(superseded));
            Assert.True(File.Exists(Path.Combine(archivePath, replacement.SourceDirectory, replacement.Files.Single().RelativePath)));
        }

        async Task<string> InstallDlcAsync(string version, string? prior)
        {
            var request = PrepareRequest(item, installPath, dlc: true, stagingSuffix: version);
            var path = Path.Combine(request.StagingDirectory, "installer.sh");
            File.WriteAllText(path, File.ReadAllText(path).Replace("printf 'installed'", $"printf 'installed {version}'"));
            var package = request.InstallerPackage with
            {
                Version = version, ProductTitle = "Expansion", BaseProductId = "123", GroupId = "linux-en",
                Language = "en", Files = [VerifiedInstallerFile("https://invalid.example/installer.sh", path)]
            };
            var result = await service.RunAsync(request with
            {
                InstallerPackage = package, DownloadSettings = settings, InstalledArchiveRevision = prior,
                ArchiveInstallAuthorization = authorization
            }, _ => { });
            Assert.True(result.Success, result.ErrorMessage);
            Assert.False(result.ArchivePending);
            return GogInstallerArchive.GetRevision(package);
        }
    }

    [Fact]
    public async Task RunAsync_ManualMainGameAndDlcShareArchiveFolder()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var installPath = temp.CreateDirectory("Library", "Games", "Manual Game");
        var item = new MediaItem("Manual Game");
        var settings = new DownloadSettings { KeepGogInstallers = true };
        var service = CreateService(temp.RootPath);
        foreach (var dlc in new[] { false, true })
        {
            var staging = temp.CreateDirectory(dlc ? "dlc-staging" : "main-staging");
            var source = CreateInstallerScript(staging);
            if (dlc)
            {
                var renamed = Path.Combine(staging, "dlc.sh");
                File.Move(source, renamed);
                source = renamed;
                File.WriteAllText(source, File.ReadAllText(source).Replace("game.x86_64", "dlc-data.bin"));
            }
            var package = new GogInstallerPackage(dlc ? "456" : "123", GogInstallPlatform.Linux,
                dlc ? "DLC" : "Game", "1", [VerifiedInstallerFile("https://invalid.example/installer", source)]);
            var result = await service.RunAsync(new GogInstallerWorkflowRequest(item, "123", installPath,
                GogInstallPlatform.Linux, package, staging, GogWindowsInstallerPreference.AutoPrefer64,
                false, false, false, UseTemporaryLinuxDestination: !dlc, RequireLinuxPayloadChange: true,
                DownloadSettings: settings), _ => { });
            Assert.True(result.Success, result.ErrorMessage);
            Assert.False(result.ArchivePending);
            if (!dlc)
                SetOwnedLaunch(item, installPath, Path.Combine(installPath, "game.x86_64"));
            GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(staging);
        }
        var archive = Assert.Single(Directory.GetDirectories(GogInstallerArchive.DefaultRoot));
        Assert.Contains("Manual_Game", Path.GetFileName(archive));
        Assert.Equal(["dlc.sh", "installer.sh"], Directory.GetFiles(archive)
            .Select(Path.GetFileName).Where(name => !name!.StartsWith('.')).Order());
        Assert.Empty(Directory.GetDirectories(archive));
        Assert.True(File.Exists(Path.Combine(installPath, "game.x86_64")));
        Assert.True(File.Exists(Path.Combine(installPath, "dlc-data.bin")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CleanInstallChecksForSharedPrefixesAndPreservesNestedStaging(bool sharedPrefix)
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("Library", "Games", "Clean Workflow Game");
        var stagingPath = temporaryDirectory.CreateDirectory(
            "Library",
            "Games",
            "Clean Workflow Game",
            ".retromind-gog-installers",
            "456",
            "linux");
        var oldPayloadPath = Path.Combine(installPath, "old-payload.bin");
        File.WriteAllText(oldPayloadPath, "old");
        var installerPath = CreateInstallerScript(stagingPath);
        var package = new GogInstallerPackage(
            "456",
            GogInstallPlatform.Linux,
            "Clean workflow installer",
            "2.0",
            [VerifiedInstallerFile("https://invalid.example/installer.sh", installerPath)]);
        var item = new MediaItem { Id = "clean-workflow-item", Title = "Clean Workflow Game" };
        item.CustomFields["Store.ProviderId"] = "gog";
        item.CustomFields["Store.GameId"] = "456";
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        var service = CreateService(temporaryDirectory.RootPath);
        var other = new MediaItem("Other game") { LauncherPath = "wine" };
        var save = Path.Combine(installPath, "windows-prefix", "save.dat");
        if (sharedPrefix)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(save)!);
            File.WriteAllText(save, "keep");
            other.EnvironmentOverrides["WINEPREFIX"] = Path.GetDirectoryName(save)!;
        }
        ObservableCollection<MediaNode> roots = [new MediaNode { Items = [item, other] }];

        var result = await service.RunAsync(
            new GogInstallerWorkflowRequest(
                item,
                "456",
                installPath,
                GogInstallPlatform.Linux,
                package,
                stagingPath,
                GogWindowsInstallerPreference.AutoPrefer64,
                CreateDesktopShortcut: false,
                CreateStartMenuShortcuts: false,
                CleanInstall: true,
                UseTemporaryLinuxDestination: true,
                RequireLinuxPayloadChange: true,
                IsInstallDirectoryReferenced: path => Task.FromResult(
                    new StorePrefixUsage(path, false, new AppSettings()).IsUsedByAnotherItem(roots, item))),
            _ => { });

        Assert.Equal(!sharedPrefix, result.Success);
        Assert.Equal(sharedPrefix, File.Exists(oldPayloadPath));
        Assert.Equal(sharedPrefix, File.Exists(save));
        Assert.True(File.Exists(installerPath));
        Assert.Equal(!sharedPrefix, File.Exists(Path.Combine(installPath, "game.x86_64")));
    }

    [Fact]
    public async Task RunAsync_CleanWindowsInstallDoesNotDeleteTheConfirmedPrefix()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("PATH", temp.CreateDirectory("no-runners")));
        var install = temp.CreateDirectory("Library", "Games", "Game");
        var prefix = temp.CreateDirectory("Library", "Games", "Game", "prefix");
        var save = temp.CreateFile("Library/Games/Game/prefix/drive_c/save.dat", "keep");
        var oldGame = temp.CreateFile("Library/Games/Game/game.exe");
        var staging = temp.CreateDirectory("staging");
        var installer = temp.CreateFile("staging/setup.exe", "installer");
        var item = new MediaItem("Game") { Id = "game-item" };
        item.CustomFields["Store.ProviderId"] = "gog";
        item.CustomFields["Store.GameId"] = "123";
        GogInstallDirectorySafety.WriteMarker(install, item);
        var package = new GogInstallerPackage("123", GogInstallPlatform.Windows, "Game", "1",
            [VerifiedInstallerFile("https://invalid.example/setup.exe", installer)]);
        var selected = WinePrefixService.ResolveExplicitOverride(WinePrefixRuntime.Wine,
            new Dictionary<string, string> { ["WINEPREFIX"] = prefix }, out var specified);
        Assert.True(specified);
        Assert.NotNull(selected);

        var result = await CreateService(temp.RootPath).RunAsync(new GogInstallerWorkflowRequest(item, "123",
            install, GogInstallPlatform.Windows, package, staging, GogWindowsInstallerPreference.AutoPrefer64,
            false, false, CleanInstall: true, UseTemporaryLinuxDestination: false,
            RequireLinuxPayloadChange: false, ResolvedPrefix: selected), _ => { });

        Assert.False(result.Success);
        Assert.Contains("clean installation would delete it", result.ErrorMessage);
        Assert.Equal("keep", await File.ReadAllTextAsync(save));
        Assert.True(File.Exists(oldGame));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CleanWindowsInstallWaitsForInstallerPreflight(bool invalidWineMapping)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        var install = temp.CreateDirectory("Library", "Games", "Game");
        var windowsPrefix = temp.CreateDirectory("Library", "Prefixes", "fixture");
        var oldGame = temp.CreateFile("Library/Games/Game/old.exe");
        var staging = temp.CreateDirectory("Library", "Games", "Game", ".retromind-gog-installers", "123", "windows");
        var installer = temp.CreateFile("Library/Games/Game/.retromind-gog-installers/123/windows/setup.exe", "installer");
        var wine = temp.CreateFile("fake-path/wine", $"""
            #!/bin/sh
            [ ! -e '{oldGame}' ] || exit 12
            printf 'installed' > '{Path.Combine(install, "new.exe")}'
            """);
        File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var environment = new EnvironmentVariableScope(("PATH", Path.GetDirectoryName(wine)));
        if (invalidWineMapping)
            temp.CreateFile("Library/Prefixes/fixture/dosdevices/z:", "existing invalid mapping");
        var selected = WinePrefixService.ResolveExplicitOverride(WinePrefixRuntime.Wine,
            new Dictionary<string, string> { ["WINEPREFIX"] = windowsPrefix }, out _);
        var item = new MediaItem("Game") { Id = "game-item" };
        item.CustomFields["Store.ProviderId"] = "gog";
        item.CustomFields["Store.GameId"] = "123";
        GogInstallDirectorySafety.WriteMarker(install, item);
        var package = new GogInstallerPackage("123", GogInstallPlatform.Windows, "Game", "1",
            [VerifiedInstallerFile("https://invalid.example/setup.exe", installer)]);

        var result = await CreateService(temp.RootPath).RunAsync(new GogInstallerWorkflowRequest(item, "123",
            install, GogInstallPlatform.Windows, package, staging, GogWindowsInstallerPreference.AutoPrefer64,
            false, false, CleanInstall: true, UseTemporaryLinuxDestination: false,
            RequireLinuxPayloadChange: false, ResolvedPrefix: selected), _ => { });

        Assert.Equal(!invalidWineMapping, result.Success);
        Assert.Equal(invalidWineMapping, File.Exists(oldGame));
        Assert.Equal(!invalidWineMapping, File.Exists(Path.Combine(install, "new.exe")));
        Assert.True(File.Exists(installer));
        if (invalidWineMapping)
        {
            Assert.False(result.PayloadMayBeIncomplete);
            Assert.False(GogInstallDirectorySafety.IsIncomplete(install, item));
        }
    }

    [Fact]
    public async Task RunAsync_CancelledDownloadReturnsCancelledStage()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var installPath = temporaryDirectory.CreateDirectory("Library", "Games", "Cancelled Workflow Game");
        var stagingPath = Path.Combine(installPath, ".retromind-gog-installers", "789", "linux");
        var package = new GogInstallerPackage(
            "789",
            GogInstallPlatform.Linux,
            "Cancelled workflow installer",
            "1.0",
            [new GogInstallerDownloadFile("https://invalid.example/installer.sh", "installer.sh", 10)]);
        var item = new MediaItem { Id = "cancelled-workflow-item", Title = "Cancelled Workflow Game" };
        var service = CreateService(temporaryDirectory.RootPath);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await service.RunAsync(
            new GogInstallerWorkflowRequest(
                item,
                "789",
                installPath,
                GogInstallPlatform.Linux,
                package,
                stagingPath,
                GogWindowsInstallerPreference.AutoPrefer64,
                CreateDesktopShortcut: false,
                CreateStartMenuShortcuts: false,
                CleanInstall: false,
                UseTemporaryLinuxDestination: true,
                RequireLinuxPayloadChange: true),
            _ => { },
            cancellation.Token);

        Assert.False(result.Success);
        Assert.Equal(GogInstallerWorkflowFailureStage.Cancelled, result.FailureStage);
    }

    [Fact]
    public void DeleteStagingDirectoryBestEffort_OnLinuxRejectsDifferentlyCasedMarker()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var stagingPath = temporaryDirectory.CreateDirectory(
            "game",
            ".RETROMIND-GOG-INSTALLERS",
            "123");

        GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(stagingPath);

        Assert.True(Directory.Exists(stagingPath));
    }

    [Fact]
    public void DeleteStagingDirectoryBestEffort_DistinguishesProtectedAndMissingStaging()
    {
        using var temp = new TemporaryDirectory();
        var staging = temp.CreateDirectory("game/.retromind-gog-installers/revision");
        temp.CreateFile("game/.retromind-gog-installers/revision/setup.sh");
        Assert.Equal(GogStagingCleanupStatus.Protected, GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(staging).Status);
        Assert.Equal(GogStagingCleanupStatus.Missing, GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(staging + "-missing").Status);

        var sentinel = temp.CreateFile("external/keep.dat", "keep");
        var link = staging + "-link";
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(sentinel)!);
        var failed = GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(link);
        Assert.Equal(GogStagingCleanupStatus.Protected, failed.Status);
        Assert.Equal(link, failed.Path);
        Assert.Equal("keep", File.ReadAllText(sentinel));
        Assert.NotEqual(Retromind.ViewModels.DesktopGogWorkflow.FormatStagingCleanup(new(staging, GogStagingCleanupStatus.Removed)),
            Retromind.ViewModels.DesktopGogWorkflow.FormatStagingCleanup(failed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ManualUpdateAndCleanReinstallReuseTheQueuedInstaller(bool cleanInstall)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var installPath = temp.CreateDirectory("Library", "Games", "Queued Game");
        var source = CreateInstallerScript(temp.CreateDirectory("source"));
        var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Queued Game", "2.0",
            [VerifiedInstallerFile("https://invalid.example/installer.sh", source)]);
        var cache = Directory.CreateDirectory(GogInstallerArchive.GetStagingDirectory(package)).FullName;
        File.Copy(source, Path.Combine(cache, "installer.sh"));
        var staging = Path.Combine(installPath, ".retromind-gog-installers", "123", "linux");
        var oldFile = Path.Combine(installPath, "old-game.bin");
        File.WriteAllText(oldFile, "old");
        using var client = new HttpClient(new RejectDownloadsHandler());
        var service = CreateService(temp.RootPath, client);
        var item = new MediaItem("Queued Game") { Id = "queued-game" };
        item.CustomFields["Store.ProviderId"] = "gog";
        item.CustomFields["Store.GameId"] = "123";
        GogInstallDirectorySafety.WriteMarker(installPath, item);

        var result = await service.RunAsync(new GogInstallerWorkflowRequest(
                item, "123", installPath,
                GogInstallPlatform.Linux, package, staging, GogWindowsInstallerPreference.AutoPrefer64,
                false, false, cleanInstall, UseTemporaryLinuxDestination: true, RequireLinuxPayloadChange: true),
            _ => { });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(installPath, "game.x86_64")));
        Assert.Equal(!cleanInstall, File.Exists(oldFile));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(result.DownloadedPackage!.EntryFilePath));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ManualGameInstallOnlyReleasesThePreviousInstallerAfterSuccess(bool clean, bool success)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var executable = temp.CreateFile("Library/Games/Game/game.x86_64", "base game");
        var installPath = Path.GetDirectoryName(executable)!;
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, installPath, executable);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var volume = GogArchiveVolume.Validate(settings);
        settings = volume.AllowFutureCleanup(settings);
        var authorization = GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid())!;
        var store = new GogArchiveManifestStore();
        var service = CreateService(temp.RootPath);
        var installed = await Run("1.0", null, cleanInstall: false, installerSucceeds: true);
        var installing = await Run("2.0", installed, clean, success);
        var overview = await store.LoadOverviewAsync(settings);
        var previous = Assert.Single(overview.Receipts, item => item.PackageRevision == installed);
        var replacement = Assert.Single(overview.Receipts, item => item.PackageRevision == installing);
        var oldPath = Path.Combine(volume.Root, previous.SourceDirectory, previous.Files.Single().RelativePath);
        Assert.Equal(new GogArchiveInstallCleanup(authorization.Operation), replacement.InstallCleanup);
        await store.RunCleanupAsync(settings, [], () => true);
        Assert.True(File.Exists(oldPath));

        if (success)
            Assert.True(await store.CompleteInstallCleanupAsync(settings, authorization, "123", installing));
        await new GogArchiveManifestStore().RunCleanupAsync(settings, [], () => true);
        Assert.Equal(!success, File.Exists(oldPath));
        Assert.True(File.Exists(Path.Combine(volume.Root, replacement.SourceDirectory, replacement.Files.Single().RelativePath)));

        async Task<string> Run(string version, string? prior, bool cleanInstall, bool installerSucceeds)
        {
            var request = PrepareRequest(item, installPath, clean: cleanInstall, stagingSuffix: version);
            var path = Path.Combine(request.StagingDirectory, "installer.sh");
            File.WriteAllText(path, installerSucceeds
                ? File.ReadAllText(path).Replace("printf 'installed'", $"printf 'installed {version}'")
                : "#!/bin/sh\nexit 16\n");
            var package = request.InstallerPackage with
            {
                Version = version, GroupId = "linux-en", Language = "en",
                Files = [VerifiedInstallerFile("https://invalid.example/installer.sh", path)]
            };
            var result = await service.RunAsync(request with
            {
                InstallerPackage = package, DownloadSettings = settings, InstalledArchiveRevision = prior,
                ArchiveInstallAuthorization = authorization
            }, _ => { });
            Assert.Equal(installerSucceeds, result.Success);
            Assert.False(result.ArchivePending);
            return GogInstallerArchive.GetRevision(package);
        }
    }

    [Fact]
    public async Task InstalledGameKeepsItsInstallerWhenArchiveSyncFailsAndRetriesWithoutReinstalling()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("Library", "Games", "Game");
        var staging = root.CreateDirectory("Library", "Games", "Game", ".retromind-gog-installers", "123", "linux");
        var source = CreateInstallerScript(root.CreateDirectory("fixture"));
        var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Game", "1.0",
            [VerifiedInstallerFile("https://unused.invalid/installer.sh", source)]);
        var settings = new DownloadSettings { KeepGogInstallers = true };
        using var http = new HttpClient(new ReplacementInstallerHandler(File.ReadAllBytes(source)));
        var interrupted = CreateService(root.RootPath, http, checkpoint: (stage, _) =>
        {
            if (stage == GogArchivePublicationStep.SyncDirectory)
                throw new IOException("Simulated archive directory sync failure.");
        });
        var result = await interrupted.RunAsync(new(new MediaItem("Game"), "123", target, GogInstallPlatform.Linux,
            package, staging, GogWindowsInstallerPreference.AutoPrefer64, false, false, false,
            UseTemporaryLinuxDestination: true, RequireLinuxPayloadChange: true, DownloadSettings: settings), _ => { });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ArchivePending);
        Assert.True(File.Exists(Path.Combine(target, "game.x86_64")));
        Assert.Equal(GogInstallerArchive.GetRevision(package), GogInstallerPayload.ReadArchiveRetryRevision(staging));
        Assert.Equal(GogStagingCleanupStatus.Retained, result.StagingUse!.Release().Status);
        Assert.True(File.Exists(result.DownloadedPackage!.EntryFilePath));
        var installed = Path.Combine(target, "game.x86_64");
        var stamp = LinuxFileSystemHelper.ReadEntryIdentity(installed);
        var restarted = CreateService(root.RootPath);
        Assert.Equal(1, await restarted.RetryPendingArchivesAsync(package, staging, target, "123", "Game", settings, default));
        Assert.False(Directory.Exists(staging));
        Assert.Equal(stamp, LinuxFileSystemHelper.ReadEntryIdentity(installed));
        var archive = GogInstallerArchive.GetPackageDirectory(settings, package);
        Assert.True(GogInstallerArchive.HasFlatPackageMarker(archive, package));
        Assert.True(File.Exists(Path.Combine(archive, Path.GetFileName(source))));
    }

    [Fact]
    public async Task PausedQueue_InstallsCachedBaseGameAndDownloadsItsDlcWhileOtherJobsStayHeld()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var installPath = temp.CreateDirectory("Library", "Games", "Game");
        var item = new MediaItem("Game");
        var source = CreateInstallerScript(temp.CreateDirectory("source"));
        var package = new GogInstallerPackage("123", GogInstallPlatform.Linux, "Game", "1.0",
            [VerifiedInstallerFile("https://invalid.example/installer.sh", source)]);
        var cache = Directory.CreateDirectory(GogInstallerArchive.GetStagingDirectory(package)).FullName;
        File.Copy(source, Path.Combine(cache, "installer.sh"));
        var dlcBytes = Encoding.UTF8.GetBytes(File.ReadAllText(source).Replace("game.x86_64", "dlc-data.bin"));
        var dlc = new GogInstallerPackage("456", GogInstallPlatform.Linux, "DLC", "1.0",
            [new GogInstallerDownloadFile("https://invalid.example/dlc.sh", "dlc.sh", dlcBytes.Length)]);
        var handler = new DlcDownloadHandler(dlcBytes);
        using var client = new HttpClient(handler);
        var service = CreateService(temp.RootPath, client);
        var revision = GogInstallerArchive.GetRevision(package);
        var settings = new DownloadSettings { KeepGogInstallers = true };
        var install = new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Gog, DownloadKind.Update,
            revision, false, false, false, DownloadState.InstallationPending, PayloadReady: true, PayloadRevision: revision);
        var waiting = install with
        {
            Id = Guid.NewGuid(), ItemId = "other-game", State = DownloadState.Paused,
            PayloadReady = false, PayloadRevision = null
        };
        var path = temp.GetPath("downloads.json");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([install, waiting]);
        }
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(path, errors, TimeProvider.System);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Changed += () =>
        {
            if (manager.Snapshot().Any(row => row.Job.Id == install.Id && row.Job.State is
                    DownloadState.Completed or DownloadState.Failed or DownloadState.RepairRequired))
                settled.TrySetResult();
        };
        GogInstallerWorkflowResult? baseResult = null;
        GogInstallerWorkflowResult? dlcResult = null;
        manager.Start(new(), async (work, ct) =>
        {
            Assert.Equal(install.Id, work.Job.Id);
            Assert.True(work.BeginInstallation());
            baseResult = await service.RunAsync(new GogInstallerWorkflowRequest(
                    item, "123", installPath, GogInstallPlatform.Linux, package,
                    Path.Combine(installPath, ".retromind-gog-installers", "123", "linux"),
                    GogWindowsInstallerPreference.AutoPrefer64, false, false, false,
                    UseTemporaryLinuxDestination: true, RequireLinuxPayloadChange: true, RequireCachedPayload: true,
                    DownloadSettings: settings),
                _ => { }, ct);
            Assert.True(baseResult.Success, baseResult.ErrorMessage);
            SetOwnedLaunch(item, installPath, Path.Combine(installPath, "game.x86_64"));

            // Automatic DLC reapplication belongs to the explicit install operation, not a new queue job.
            dlcResult = await service.RunAsync(new GogInstallerWorkflowRequest(
                item, "123", installPath, GogInstallPlatform.Linux, dlc,
                Path.Combine(installPath, ".retromind-gog-installers", "dlc", "456", "linux"),
                GogWindowsInstallerPreference.AutoPrefer64, false, false, false,
                UseTemporaryLinuxDestination: false, RequireLinuxPayloadChange: true, DownloadSettings: settings),
                _ => { }, ct);
            Assert.True(dlcResult.Success, dlcResult.ErrorMessage);
            Assert.True(manager.IsQueuePaused);
            return new DownloadOutcome(DownloadState.Completed);
        });
        try
        {
            manager.ToggleQueuePause();
            Assert.True(manager.Change(waiting.Id, DownloadAction.Resume));
            Assert.True(manager.Change(install.Id, DownloadAction.Install));
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        Assert.True(baseResult?.Success, baseResult?.ErrorMessage);
        Assert.True(dlcResult?.Success, dlcResult?.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(installPath, "game.x86_64")));
        Assert.True(File.Exists(Path.Combine(installPath, "dlc-data.bin")));
        var archive = GogInstallerArchive.GetPackageDirectory(settings, package, "123", item.Title);
        Assert.Equal(["dlc.sh", "installer.sh"], Directory.GetFiles(archive)
            .Select(Path.GetFileName).Where(name => !name!.StartsWith('.')).Order());
        Assert.Empty(Directory.GetDirectories(archive));
        Assert.Single(Directory.GetDirectories(GogInstallerArchive.DefaultRoot));
        Assert.Equal(1, handler.Requests);
        Assert.True(manager.IsQueuePaused);
        Assert.Equal(DownloadState.Completed, manager.Snapshot()[0].Job.State);
        Assert.Equal(DownloadState.Queued, manager.Snapshot()[1].Job.State);
        Assert.Empty(errors.Reports);
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("portable")]
    [InlineData("missing-marker")]
    [InlineData("foreign-marker")]
    [InlineData("incomplete-base")]
    [InlineData("conflicting-launch")]
    [InlineData("shared")]
    [InlineData("changed-after-download")]
    public async Task DlcRequiresTheSameOwnedLaunchDirectoryBeforeAndAfterDownload(string outcome)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var path = root.CreateDirectory("Library/Games/Portable Game");
        var main = root.CreateFile("Library/Games/Portable Game/game.x86_64", "original payload");
        var manifest = root.CreateFile("Library/Games/Portable Game/.mojosetup/manifest/product.xml",
            "<product root=\"/old/portable/Portable Game\" />");
        var item = new MediaItem("Portable Game") { Id = "selected" };
        SetOwnedLaunch(item, path, main, portable: outcome == "portable", incomplete: outcome == "incomplete-base",
            markerOwner: outcome == "foreign-marker" ? "someone-else" : null);
        if (outcome == "missing-marker") File.Delete(Path.Combine(path, GogInstallDirectorySafety.MarkerFileName));
        if (outcome == "conflicting-launch") item.Files[0].Path = root.CreateFile("old-location/game.x86_64");

        var request = PrepareRequest(item, path, dlc: true) with
        {
            IsInstallDirectoryReferenced = _ => Task.FromResult(outcome == "shared")
        };
        var logs = new List<string>();
        var original = File.ReadAllText(manifest);
        var result = await CreateService(root.RootPath).RunAsync(request, line =>
        {
            logs.Add(line);
            if (outcome == "changed-after-download" && line == "[Install] Starting installer execution...")
                item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = root.CreateDirectory("other-location");
        });

        var expected = outcome is "owned" or "portable";
        Assert.Equal(expected, result.Success);
        Assert.Equal(expected, File.Exists(Path.Combine(path, "addon.dat")));
        Assert.Equal(expected, logs.Any(line => line.StartsWith("[Linux installer] Attempt", StringComparison.Ordinal)));
        Assert.Equal("original payload", File.ReadAllText(main));
        if (expected) Assert.Contains(path, File.ReadAllText(manifest), StringComparison.Ordinal);
        else Assert.Equal(original, File.ReadAllText(manifest));
    }

    [Theory]
    [InlineData("mojo-directory")]
    [InlineData("manifest-directory")]
    [InlineData("manifest-file")]
    [InlineData("damaged-manifest")]
    public async Task DlcStopsBeforeInstallerWhenMojoSetupCannotBeSafelyRepaired(string kind)
    {
        using var root = new TemporaryDirectory();
        var path = root.CreateDirectory("game");
        var main = root.CreateFile("game/game.x86_64", "main");
        const string original = "<product root=\"/old/game\" />";
        var other = root.CreateFile("other/manifest/product.xml", original);
        var mojo = Path.Combine(path, ".mojosetup");
        var manifestDirectory = Path.Combine(mojo, "manifest");
        if (kind == "mojo-directory")
            Directory.CreateSymbolicLink(mojo, root.GetPath("other"));
        else if (kind == "manifest-directory")
        {
            Directory.CreateDirectory(mojo);
            Directory.CreateSymbolicLink(manifestDirectory, root.GetPath("other/manifest"));
        }
        else
        {
            Directory.CreateDirectory(manifestDirectory);
            root.CreateFile("game/.mojosetup/manifest/valid.xml", original);
            if (kind == "manifest-file")
                File.CreateSymbolicLink(Path.Combine(manifestDirectory, "product.xml"), other);
            else
                root.CreateFile("game/.mojosetup/manifest/product.xml", "<product root=\"/old/game\"");
        }
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, path, main);
        var request = PrepareRequest(item, path, dlc: true);

        var result = await CreateService(root.RootPath).RunAsync(request, _ => { });

        Assert.False(result.Success);
        Assert.False(result.PayloadMayBeIncomplete);
        Assert.False(File.Exists(Path.Combine(path, "addon.dat")));
        Assert.Equal(original, File.ReadAllText(other));
        if (kind == "damaged-manifest")
            Assert.Equal(original, File.ReadAllText(Path.Combine(manifestDirectory, "valid.xml")));
        Assert.True(File.Exists(Path.Combine(request.StagingDirectory, "installer.sh")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanCancellationLeavesActiveStagingAndSupportsRetry(bool cancelDuringCleanup)
    {
        using var root = new TemporaryDirectory();
        var path = root.CreateDirectory("game");
        var main = root.CreateFile("game/game.x86_64", "old game");
        root.CreateFile("game/old1.bin", "old");
        root.CreateFile("game/old2.bin", "old");
        var earlierInstaller = root.CreateFile("game/.retromind-gog-installers/old-revision/setup.sh", "unknown revision");
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, path, main);
        var request = PrepareRequest(item, path, clean: true);
        using var cancellation = new CancellationTokenSource();
        var service = CreateService(root.RootPath);
        var phases = new List<string>();

        var stopped = await service.RunAsync(request, line =>
        {
            phases.Add(line);
            if (line.StartsWith(cancelDuringCleanup ? "[Clean install] Removed" : "Clean install requested", StringComparison.Ordinal))
                cancellation.Cancel();
        }, cancellation.Token);

        Assert.Equal(GogInstallerWorkflowFailureStage.Cancelled, stopped.FailureStage);
        Assert.Equal(cancelDuringCleanup, GogInstallDirectorySafety.IsIncomplete(path, item));
        Assert.Equal(!cancelDuringCleanup, GogMediaItemStateHelper.IsInstalled(item));
        Assert.Equal(cancelDuringCleanup ? 1 : 0, phases.Count(line => line.StartsWith("[Clean install] Removed", StringComparison.Ordinal)));
        Assert.DoesNotContain(phases, line => line.StartsWith("[Linux installer] Attempt", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(request.StagingDirectory, "installer.sh")));
        Assert.InRange(Directory.GetFiles(path).Length, 3, 4);

        var resumed = await service.RunAsync(request, _ => { });

        Assert.True(resumed.Success, resumed.ErrorMessage);
        Assert.Equal("installed", File.ReadAllText(main));
        Assert.False(File.Exists(Path.Combine(path, "old1.bin")));
        Assert.True(File.Exists(Path.Combine(request.StagingDirectory, "installer.sh")));
        Assert.Equal("unknown revision", File.ReadAllText(earlierInstaller));
        Assert.True(GogInstallDirectorySafety.IsIncomplete(path, item)); // UI finalizes after launch detection.
    }

    [Fact]
    public async Task CleanInstall_RejectsOverlapWithConfiguredOfflineArchive()
    {
        using var root = new TemporaryDirectory();
        var game = root.CreateDirectory("game");
        var main = root.CreateFile("game/game.x86_64", "game");
        var archive = root.CreateFile("game/archived/setup.sh", "offline installer");
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, game, main);
        var request = PrepareRequest(item, game, clean: true) with
        {
            DownloadSettings = new DownloadSettings { GogArchiveDirectory = Path.GetDirectoryName(archive) }
        };

        var result = await CreateService(root.RootPath).RunAsync(request, _ => { });

        Assert.False(result.Success);
        Assert.Contains("overlap", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("offline installer", File.ReadAllText(archive));
        Assert.True(File.Exists(main));
        Assert.False(GogInstallDirectorySafety.IsIncomplete(game, item));
    }

    [Fact]
    public async Task FailedCrossFilesystemTransferKeepsBaseGameIncompleteAndPreservesInstallerForRetry()
    {
        using var root = new TemporaryDirectory();
        var temporaryFilesystem = Directory.CreateDirectory(Path.Combine("/dev/shm", $"retromind-gog-test-{Guid.NewGuid():N}")).FullName;
        using var tempPath = new EnvironmentVariableScope(("TMPDIR", temporaryFilesystem));
        string? temporary = null;
        try
        {
            var path = root.CreateDirectory("Game on other drive");
            var main = Path.Combine(path, "a-game.x86_64");
            File.WriteAllText(main, "old main");
            var original = Path.Combine(path, "z-pack.dat");
            File.WriteAllText(original, "old pack");
            var item = new MediaItem("Game");
            SetOwnedLaunch(item, path, main);
            var request = PrepareRequest(item, path);
            var installer = Path.Combine(request.StagingDirectory, "installer.sh");
            File.WriteAllText(installer, """
                #!/bin/sh
                while [ "$1" != "--destination" ]; do shift; done
                printf 'new main' > "$2/a-game.x86_64"
                printf 'new pack' > "$2/z-pack.dat"
                if [ ! -e retry ]; then chmod 000 "$2/z-pack.dat"; fi
                """);
            request = request with { InstallerPackage = request.InstallerPackage with
                { Files = [VerifiedInstallerFile("https://invalid.example/installer.sh", installer)] } };
            var service = CreateService(root.RootPath);

            var failed = await service.RunAsync(request, line =>
            {
                const string prefix = "Installer destination (temporary): ";
                if (line.StartsWith(prefix, StringComparison.Ordinal)) temporary = line[prefix.Length..];
            });

            Assert.False(failed.Success);
            Assert.True(failed.PayloadMayBeIncomplete, failed.ErrorMessage);
            Assert.True(GogInstallDirectorySafety.IsIncomplete(path, item));
            Assert.False(GogMediaItemStateHelper.IsInstalled(item));
            Assert.Equal("new main", File.ReadAllText(main));
            Assert.Equal("old pack", File.ReadAllText(original));
            Assert.True(File.Exists(installer));
            Assert.True(File.Exists(Path.Combine(temporary!, "z-pack.dat")));

            File.WriteAllText(Path.Combine(request.StagingDirectory, "retry"), "retry now");
            var resumed = await service.RunAsync(request, _ => { });

            Assert.True(resumed.Success, resumed.ErrorMessage);
            Assert.Equal("new pack", File.ReadAllText(original));
            Assert.True(File.Exists(installer));
        }
        finally
        {
            if (temporary != null && Directory.Exists(temporary))
                GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(temporary);
            Directory.Delete(temporaryFilesystem, recursive: true);
        }
    }

    [Theory]
    [InlineData("package", 0)]
    [InlineData("fallback", 1)]
    [InlineData("reference", 0)]
    [InlineData("marker", 0)]
    [InlineData("missing", 0)]
    [InlineData("dlc", 0)]
    [InlineData("cancel", 0)]
    [InlineData("mapping", 0)]
    public async Task WindowsInstallerRechecksDestinationBeforeEachProcess(string scenario, int expectedStarts)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("PATH", root.CreateDirectory("bin")), ("APPDIR", null));
        using var cancellation = new CancellationTokenSource();
        var target = root.CreateDirectory("game");
        var prefix = root.CreateDirectory("prefix");
        var moved = root.GetPath("moved");
        var staging = root.CreateDirectory(".retromind-gog-installers", "windows");
        var installer = root.CreateFile(".retromind-gog-installers/windows/setup.exe", "fixture");
        var launch = root.CreateFile("game/main.exe", "old game");
        var starts = root.GetPath("starts");
        var item = new MediaItem("Game") { PrefixPath = prefix };
        SetOwnedLaunch(item, target, launch);
        var dlc = scenario == "dlc";
        var package = new GogInstallerPackage(dlc ? "456" : "123", GogInstallPlatform.Windows, "Test", "1",
            [VerifiedInstallerFile("https://invalid.example/setup.exe", installer)]);
        var wine = root.CreateFile("bin/wine", $$"""
            #!/bin/sh
            echo started >> '{{starts}}'
            printf partial > '{{root.GetPath("game/partial.exe")}}'
            exit 4
            """);
        var inno = root.CreateFile("bin/innoextract", $$"""
            #!/bin/sh
            if [ '{{scenario}}' = package ] && [ ! -d '{{moved}}' ]; then
                /usr/bin/mv '{{target}}' '{{moved}}'
                /usr/bin/mkdir '{{target}}'
            fi
            exit 1
            """);
        foreach (var script in new[] { wine, inno })
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var shared = false;
        var result = await CreateService(root.RootPath).RunAsync(new(item, "123", target, GogInstallPlatform.Windows,
            package, staging, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false, false,
            TrackBaseGameInstallation: !dlc, ValidatePackageFiles: scenario == "package",
            IsInstallDirectoryReferenced: _ => Task.FromResult(shared)), line =>
        {
            if (scenario == "fallback" && line.StartsWith("[Windows installer] Attempt 2/", StringComparison.Ordinal))
            {
                Directory.Move(target, moved);
                Directory.CreateDirectory(target);
            }
            if (!line.StartsWith("[Windows installer] Attempt 1/", StringComparison.Ordinal))
                return;
            switch (scenario)
            {
                case "reference": shared = true; break;
                case "marker": File.Delete(Path.Combine(target, GogInstallDirectorySafety.MarkerFileName)); break;
                case "missing": Directory.Move(target, moved); break;
                case "dlc": File.Move(launch, root.GetPath("original-main.exe")); break;
                case "cancel": cancellation.Cancel(); break;
                case "mapping":
                    var mapping = Path.Combine(prefix, "dosdevices", "z:");
                    File.Delete(mapping);
                    Directory.CreateSymbolicLink(mapping, root.CreateDirectory("another-drive"));
                    break;
            }
        }, cancellation.Token);

        Assert.False(result.Success);
        Assert.Equal(scenario == "cancel" ? GogInstallerWorkflowFailureStage.Cancelled :
            GogInstallerWorkflowFailureStage.Execution, result.FailureStage);
        Assert.Equal(expectedStarts, File.Exists(starts) ? File.ReadAllLines(starts).Length : 0);
        Assert.Equal(expectedStarts != 0, result.PayloadMayBeIncomplete);
        Assert.True(File.Exists(installer));
        if (scenario is "package" or "missing" or "fallback")
            Assert.Equal("old game", File.ReadAllText(Path.Combine(moved, "main.exe")));
        if (scenario == "fallback")
            Assert.True(GogInstallDirectorySafety.IsIncomplete(moved, item));
    }

    [Theory]
    [InlineData("moved", true)]
    [InlineData("current", true)]
    [InlineData("conflicting old", false)]
    [InlineData("unexpected new", false)]
    public async Task LinuxUpdateValidatesOldAndNewManifestsBeforePublishingPayload(string scenario, bool success)
    {
        using var root = new TemporaryDirectory();
        var oldRoot = root.CreateDirectory("original");
        var currentRoot = root.GetPath("new location");
        const string relative = "Library/Native Game & DLC";
        var original = Directory.CreateDirectory(Path.Combine(oldRoot, relative)).FullName;
        var target = Path.Combine(currentRoot, relative);
        var item = new MediaItem("Game")
        {
            GogDlcInstallations = [new() { ProductId = "456" }, new() { ProductId = "789" }]
        };
        var main = root.CreateFile("original/Library/Native Game & DLC/game.x86_64", "original payload");
        using (new EnvironmentVariableScope(("APPIMAGE", Path.Combine(oldRoot, "Retromind.AppImage"))))
            SetOwnedLaunch(item, original, main, portable: true);
        var manifestDirectory = Directory.CreateDirectory(Path.Combine(original, ".mojosetup", "manifest"));
        var firstRoot = scenario == "current" ? target : original;
        var secondRoot = scenario == "conflicting old" ? root.GetPath("unrelated") : firstRoot;
        var first = new System.Xml.Linq.XElement("product", new System.Xml.Linq.XAttribute("root", firstRoot));
        first.Save(Path.Combine(manifestDirectory.FullName, "first-dlc.xml"));
        new System.Xml.Linq.XElement("product", new System.Xml.Linq.XAttribute("root", secondRoot))
            .Save(Path.Combine(manifestDirectory.FullName, "second-dlc.xml"));
        Directory.Move(oldRoot, currentRoot);

        using var env = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(currentRoot, "Retromind.AppImage")));
        var request = PrepareRequest(item, target);
        var installer = Path.Combine(request.StagingDirectory, "installer.sh");
        await File.AppendAllTextAsync(installer, scenario == "unexpected new"
            ? "\nmkdir -p \"$destination/.mojosetup/manifest\"\nprintf '<product root=\"/unrelated/install\" />' > \"$destination/.mojosetup/manifest/main.xml\"\n"
            : "\nmkdir -p \"$destination/.mojosetup/manifest\"\nprintf '<product root=\"%s\" />' \"$destination\" > \"$destination/.mojosetup/manifest/main.xml\"\n");
        request = request with { InstallerPackage = request.InstallerPackage with
            { Files = [VerifiedInstallerFile("https://invalid.example/installer.sh", installer)] } };
        var service = CreateService(currentRoot);
        string? temporary = null;
        try
        {
            var result = await service.RunAsync(request, line =>
            {
                const string temporaryPrefix = "Installer destination (temporary): ";
                if (line.StartsWith(temporaryPrefix, StringComparison.Ordinal)) temporary = line[temporaryPrefix.Length..];
            });
            Assert.Equal(success, result.Success);
            Assert.Equal(success ? "installed" : "original payload", File.ReadAllText(Path.Combine(target, "game.x86_64")));
            Assert.False(Directory.Exists(oldRoot));
            Assert.True(File.Exists(installer));
            if (!success)
            {
                Assert.False(File.Exists(Path.Combine(target, ".mojosetup/manifest/main.xml")));
                Assert.Equal(scenario == "unexpected new", result.PayloadMayBeIncomplete);
                return;
            }

            var manifests = Directory.GetFiles(Path.Combine(target, ".mojosetup", "manifest"), "*.xml");
            Assert.Equal(3, manifests.Length);
            Assert.All(manifests, file => Assert.Equal(target, (string?)System.Xml.Linq.XElement.Load(file).Attribute("root")));
            GogInstallDirectorySafety.WriteMarker(target, item);
            var dlc = await service.RunAsync(PrepareRequest(item, target, dlc: true), _ => { });
            Assert.True(dlc.Success, dlc.ErrorMessage);
            Assert.Equal("installed", File.ReadAllText(Path.Combine(target, "addon.dat")));
            Assert.Equal(relative + "/game.x86_64", item.Files.Single().Path);
        }
        finally
        {
            if (temporary != null && Directory.Exists(temporary))
                GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(temporary);
        }
    }

    [Fact]
    public async Task LinuxPreparedUpdateLogsBrokenManifestAndRetriesWithLiteralAmpersandsInFilePaths()
    {
        using var root = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("Library", "Spiele", "Natives Spiel in Köln");
        var payload = root.CreateFile("Library/Spiele/Natives Spiel in Köln/game.x86_64", "original payload");
        var item = new MediaItem("Game");
        SetOwnedLaunch(item, target, payload);
        var partialManifest = $"""<product root="{target}"><file>game/bücher&karten.png</file>""";
        var manifest = root.CreateFile("Library/Spiele/Natives Spiel in Köln/.mojosetup/manifest/game.xml",
            partialManifest);
        var request = PrepareRequest(item, target);
        var installer = Path.Combine(request.StagingDirectory, "installer.sh");
        await File.AppendAllTextAsync(installer, """

            mkdir -p "$destination/.mojosetup/manifest"
            printf '<product root="%s"><file>game/Neue Bücher&Karten.png</file></product>' "$destination" > "$destination/.mojosetup/manifest/game.xml"
            """);
        var prepared = request.InstallerPackage with
        {
            Files = [VerifiedInstallerFile("https://invalid.example/installer.sh", installer)]
        };
        request = request with
        {
            InstallerPackage = prepared,
            RequireCachedPayload = true,
            PreparedPayloadRevision = GogInstallerArchive.GetRevision(prepared)
        };
        var installerBytes = File.ReadAllBytes(installer);
        var service = CreateService(root.RootPath);
        var logs = new List<string>();
        try
        {
            var failure = await service.RunAsync(request, logs.Add);

            Assert.False(failure.Success);
            Assert.False(failure.PayloadMayBeIncomplete);
            Assert.Contains("Invalid MojoSetup product manifest", failure.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal("original payload", File.ReadAllText(payload));
            Assert.Equal(partialManifest, File.ReadAllText(manifest));
            Assert.Equal(installerBytes, File.ReadAllBytes(installer));
            Assert.True(GogInstallDirectorySafety.IsIncomplete(target, item));
            Assert.DoesNotContain(logs, line => line.StartsWith("[Linux installer] Attempt", StringComparison.Ordinal));
            var logPath = Assert.Single(Directory.GetFiles(root.GetPath("installer-logs"), "retromind-install.log",
                SearchOption.AllDirectories));
            var log = File.ReadAllText(logPath);
            Assert.Matches(@"\[MojoSetup\] XmlException: .+ Line 1, position \d+\.", log);

            File.WriteAllText(manifest, partialManifest + "</product>");
            var retry = await service.RunAsync(request, logs.Add);

            Assert.True(retry.Success, retry.ErrorMessage);
            Assert.Equal("installed", File.ReadAllText(payload));
            Assert.Equal($"""<product root="{target}"><file>game/Neue Bücher&Karten.png</file></product>""",
                File.ReadAllText(manifest));
            Assert.Equal(installerBytes, File.ReadAllBytes(installer));
            Assert.NotNull(retry.InstallDirectory);
        }
        finally
        {
            const string temporaryPrefix = "Installer destination (temporary): ";
            foreach (var line in logs.Where(line => line.StartsWith(temporaryPrefix, StringComparison.Ordinal)))
            {
                var path = line[temporaryPrefix.Length..];
                if (Directory.Exists(path))
                    GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(path);
            }
        }
    }

    private static GogInstallerWorkflowRequest PrepareRequest(MediaItem item,
        string path, bool dlc = false, bool clean = false, string? stagingSuffix = null)
    {
        var name = dlc ? "dlc" : "base";
        var staging = Directory.CreateDirectory(Path.Combine(path, ".retromind-gog-installers",
            stagingSuffix == null ? name : name + "-" + stagingSuffix)).FullName;
        var installer = CreateInstallerScript(staging);
        var script = File.ReadAllText(installer).Replace("printf 'game'", "printf 'installed'", StringComparison.Ordinal);
        File.WriteAllText(installer, dlc ? script.Replace("game.x86_64", "addon.dat", StringComparison.Ordinal) : script);
        var package = new GogInstallerPackage(dlc ? "456" : "123", GogInstallPlatform.Linux, "Fixture", "1.0",
            [VerifiedInstallerFile("https://invalid.example/installer.sh", installer)]);
        return new GogInstallerWorkflowRequest(item, "123", path, GogInstallPlatform.Linux, package, staging,
            GogWindowsInstallerPreference.AutoPrefer64, false, false, CleanInstall: clean, UseTemporaryLinuxDestination: !dlc,
            RequireLinuxPayloadChange: true, TrackBaseGameInstallation: !dlc);
    }

    private static void SetOwnedLaunch(MediaItem item, string path, string executable, bool portable = false,
        bool incomplete = false, string? markerOwner = null)
    {
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = GogInstallPathHelper.ToStoredPath(path, portable);
        item.Files = [new MediaFileRef
        {
            Kind = portable ? MediaFileKind.LibraryRelative : MediaFileKind.Absolute,
            Path = portable ? Path.GetRelativePath(AppPaths.DataRoot, executable) : executable
        }];
        var owner = item;
        if (markerOwner != null)
            owner = new MediaItem("Other Game") { Id = markerOwner, CustomFields = item.CustomFields };
        GogInstallDirectorySafety.WriteMarker(path, owner, incomplete);
    }

    private sealed class DlcDownloadHandler(byte[] installer) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/dlc.sh", request.RequestUri!.AbsolutePath);
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer) });
        }
    }

    private sealed class RejectDownloadsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("The queued installer must be reused without network transfers.");
    }

    private static string CreateInstallerScript(string stagingPath)
    {
        var path = Path.Combine(stagingPath, "installer.sh");
        File.WriteAllText(
            path,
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
            printf 'game' > "$destination/game.x86_64"
            """);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return path;
    }

    private static GogInstallerWorkflowService CreateService(string rootPath, HttpClient? downloads = null,
        Action<GogArchivePublicationStep, string>? checkpoint = null)
    {
        var installService = new GogInstallService(
            new GogAuthService(
                new InMemorySecretStore(),
                new GogOAuthClient(new HttpClient()),
                new GogPkceService(), new RecordingErrorService()),
            new HttpClient(),
            downloadHttpClient: downloads ?? new HttpClient(new RejectDownloadsHandler()));
        installService.ArchivePublicationCheckpoint = checkpoint;
        var executionService = new GogInstallerExecutionService(
            new GogInstallerProcessService(),
            Path.Combine(rootPath, "Library"));
        return new GogInstallerWorkflowService(
            installService,
            executionService,
            new ProtonPrefixRelocationService(
                Path.Combine(rootPath, "Library"),
                new AppSettings()),
            Path.Combine(rootPath, "installer-logs"));
    }
}
