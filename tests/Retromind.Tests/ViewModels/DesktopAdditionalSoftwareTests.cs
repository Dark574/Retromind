using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Theory]
    [InlineData("linux")]
    [InlineData("archive")]
    [InlineData("picker")]
    [InlineData("picker-linked")]
    [InlineData("copy")]
    [InlineData("archive-write")]
    [InlineData("windows")]
    [InlineData("windows-proton")]
    [InlineData("windows-umu")]
    [InlineData("windows-runner-version-changed")]
    [InlineData("windows-two")]
    [InlineData("windows-linked")]
    [InlineData("windows-shared")]
    [InlineData("windows-gap")]
    [InlineData("gog")]
    [InlineData("failed")]
    [InlineData("failed-end")]
    [InlineData("cancel")]
    [InlineData("prefix-missing")]
    [InlineData("prefix-changed")]
    [InlineData("runner-missing")]
    [InlineData("target-missing")]
    [InlineData("file-changed")]
    [InlineData("archive-medium")]
    [InlineData("archive-tampered")]
    [InlineData("game-running")]
    [InlineData("crash")]
    public async Task AdditionalSoftwareUsesTheConfirmedGameAndNeverRegistersAPatchAsAGame(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = new AppSettings { Downloads = new DownloadSettings
        {
            LimitToTimeWindow = true, AutomaticUpdates = AutomaticUpdateMode.Disabled,
            GameplayDownloads = GameplayDownloadMode.Continue
        }};
        var windows = scenario.StartsWith("windows", StringComparison.Ordinal) || scenario.StartsWith("prefix", StringComparison.Ordinal) ||
            scenario == "runner-missing";
        var archived = IsAdditionalArchiveScenario(scenario) || scenario is "picker" or "picker-linked";
        var node = new MediaNode("Test software") { Id = "games" };
        var calls = root.GetPath("patch-starts");
        var target = scenario is "windows-two" or "windows-linked" ? "Second" : "First";
        var path = archived ? "Spielearchiv/Lokal/Patches" : "External";
        var prefix = root.GetPath("Library/Prefixes", target);
        var proton = scenario == "windows-proton";
        var umu = scenario == "windows-umu";
        var versionChanged = scenario == "windows-runner-version-changed";
        var actualPrefix = proton || umu ? Path.Combine(prefix, "pfx") : prefix;
        string installer;
        if (windows)
        {
            installer = LocalGameInstallerTests.MakePe(root, path + "/setup.exe");
            for (var index = 1; index <= 3; index++)
                if (scenario != "windows-gap" || index != 2)
                    root.CreateFile($"{path}/setup-{index}.bin", $"part{index}");
            LocalGameInstallerTests.MakePe(root, path + "/another.exe");
            root.CreateFile(path + "/another-1.bin", "independent installer");
            var executableName = proton ? "proton" : umu ? "umu-run" : "wine";
            var wine = root.CreateFile("Runner/" + executableName, $$"""
                #!/bin/sh
                set -eu
                {{(proton ? "test \"$1\" = run; shift" : "")}}
                if [ "$1" = --game-only ]; then
                    test "$#" = 2
                    test "$2" = {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Library/Games", target, "game.exe"))}}
                    printf played > {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("regular-start"))}}
                    exit 0
                fi
                test "$#" = 2
                test "$1" = "$PWD/setup.exe"
                test "$WINEPREFIX" = {{LaunchCommandLineHelper.QuoteIfNeeded(umu ? prefix : actualPrefix)}}
                test -f {{LaunchCommandLineHelper.QuoteIfNeeded(Path.Combine(actualPrefix, "own-prefix"))}}
                {{(proton || umu ? "test \"$STEAM_COMPAT_DATA_PATH\" = " + LaunchCommandLineHelper.QuoteIfNeeded(prefix) : "")}}
                {{(umu ? "test \"$GAMEID\" = umu-default; test \"$PROTONPATH\" = " + LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Proton")) : "")}}
                {{(versionChanged ? "test \"$WINE\" = " + LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Runner/Version/wine")) : "")}}
                test "$WINEDLLOVERRIDES" = patch=n
                test "$RETRO_TEST_VALUE" = game-context
                test -z "$(printenv EXAMPLE_TOKEN || :)"
                test "$(cat ./setup-1.bin)" = part1
                test "$(cat ./setup-2.bin)" = part2
                test "$(cat ./setup-3.bin)" = part3
                printf '%s\n' windows >> {{LaunchCommandLineHelper.QuoteIfNeeded(calls)}}
                printf installed > "$2/patched"
                printf installed > {{LaunchCommandLineHelper.QuoteIfNeeded(Path.Combine(actualPrefix, "patched"))}}
                """);
            File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            settings.Emulators.Add(new() { Id = "wine", Name = "Synthetic Wine", Path = wine, UsesWinePrefix = true });
            if (umu)
            {
                var tool = LocalGameInstallerTests.CreateUmuProton(root);
                settings.RunnerVersions.Add(new() { Id = "local-runner", Name = "Synthetic Proton", Kind = RunnerVersionKind.Proton, Path = tool });
                var runtime = "RuntimeData/umu/steamrt3";
                root.CreateFile(runtime + "/.installed.ok", "ok\n");
                root.CreateFile(runtime + "/VERSIONS.txt");
                var runtimeExe = root.CreateFile(runtime + "/umu", "#!/bin/sh\nexit 0\n");
                File.SetUnixFileMode(runtimeExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                root.CreateDirectory(runtime + "/pressure-vessel");
                root.CreateDirectory(runtime + "/sniper_platform_test/files");
            }
            if (versionChanged)
            {
                var version = root.CreateFile("Runner/Version/wine", "#!/bin/sh\nexit 0\n");
                File.SetUnixFileMode(version, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                settings.RunnerVersions.Add(new() { Id = "local-runner", Name = "Synthetic Wine version", Kind = RunnerVersionKind.Wine, Path = version });
            }
        }
        else
        {
            var action = scenario switch
            {
                "failed" or "failed-end" => $"test ! -e {LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("fail"))} || exit 23",
                "cancel" => "while :; do sleep 0.1; done",
                "crash" => "kill -KILL \"$2\"\nsleep 1",
                "linux" => "sleep 3",
                "archive-write" or "copy" => "printf log > \"$(dirname \"$0\")/installer.log\"\nprintf '\\n# changed by installer\\n' >> \"$0\"",
                _ => "sleep 0.3"
            };
            installer = root.CreateFile(path + "/patch.run", $$"""
                #!/bin/sh
                set -eu
                test "$#" = 2
                printf '%s\n' native >> {{LaunchCommandLineHelper.QuoteIfNeeded(calls)}}
                printf installed > "$1/patched"
                {{action}}
                """);
            if (scenario is "failed" or "failed-end") root.CreateFile("fail", "fail first attempt");
        }

        Guid? product = null;
        if (archived)
        {
            var archive = new LocalArchiveStore(root.RootPath);
            var selection = await archive.InspectAsync(installer);
            var gameLink = scenario is "windows-linked" or "picker-linked"
                ? LocalArchiveGameLink.TryCreate(LocalArchiveGameKind.Library, null, target, "Game") : null;
            var registered = await archive.ImportAsync(new(selection, selection.Candidates.Select(part => part.File).ToArray(),
                null, "Game", LocalArchivePackageType.Patch, "Community patch", "Patch 4.1", "en", true, gameLink));
            product = scenario == "picker-linked" ? null : registered.Product;
            if (scenario is "picker" or "picker-linked")
            {
                var other = root.CreateFile("Spielearchiv/Lokal/Other/patch.run", File.ReadAllText(installer));
                var inspected = await archive.InspectAsync(other);
                await archive.ImportAsync(new(inspected, [], null, "Other game", LocalArchivePackageType.Expansion,
                    "Other patch", null, "en", true));
            }
        }
        node.Items.Add(CreateItem("First"));
        if (scenario is "windows-two" or "windows-linked" or "windows-shared")
        {
            var second = CreateItem("Second");
            if (scenario == "windows-shared") second.PrefixPath = "Prefixes/First";
            node.Items.Add(second);
        }
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize([node]));
        root.CreateFile("additional-settings.json", JsonSerializer.Serialize(settings));
        root.CreateFile("additional-source", installer);
        var original = File.ReadAllBytes(installer);
        await Child(scenario, scenario == "crash" ? 137 : 0);
        if (scenario == "crash")
        {
            await Task.Delay(1500);
            await Child("resume-crash", 0);
        }
        if (scenario == "failed-end") await Child("resume-ended", 0);
        var returned = Assert.Single(await library.LoadAsync()).Items;
        Assert.Equal(node.Items.Count, returned.Count);
        foreach (var before in node.Items)
        {
            var after = Assert.Single(returned, item => item.Id == before.Id);
            Assert.Equal(before.Files[0].Path, after.Files[0].Path);
            Assert.Equal(before.LauncherArgs, after.LauncherArgs);
            Assert.Equal(before.PrefixPath, after.PrefixPath);
            Assert.Equal(before.Title, after.Title);
            Assert.Equal(before.Description, after.Description);
            Assert.Equal(before.CustomFields, after.CustomFields);
            Assert.Equal(JsonSerializer.Serialize(before.GogDlcInstallations), JsonSerializer.Serialize(after.GogDlcInstallations));
            Assert.Equal(before.PlayCount, after.PlayCount);
            Assert.Equal(before.TotalPlayTime, after.TotalPlayTime);
            Assert.Equal(before.LastPlayed, after.LastPlayed);
        }
        var count = IsBlockedAdditionalScenario(scenario) || scenario == "archive-tampered" ? 0 : scenario == "failed" ? 2 : 1;
        Assert.Equal(count, File.Exists(calls) ? File.ReadAllLines(calls).Length : 0);
        Assert.Equal(count > 0, File.Exists(root.GetPath("Library/Games", target, "patched")));
        if (scenario == "windows") Assert.True(File.Exists(root.GetPath("regular-start")));
        if (scenario is "windows-two" or "windows-linked")
        {
            Assert.False(File.Exists(root.GetPath("Library/Games/First/patched")));
            Assert.False(File.Exists(root.GetPath("Library/Prefixes/First/patched")));
            Assert.True(File.Exists(root.GetPath("Library/Prefixes/Second/patched")));
        }
        if (scenario is "copy" or "archive" or "picker" or "picker-linked" or "gog" or "windows-two" or "windows-linked")
        {
            Assert.Equal(original, File.ReadAllBytes(installer));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(installer)!, "installer.log")));
        }
        if (scenario == "copy")
            Assert.Empty(Directory.GetDirectories(root.GetPath("State/LocalInstallerWork")));
        if (scenario == "archive-write")
        {
            Assert.NotEqual(original, File.ReadAllBytes(installer));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(installer)!, "installer.log")));
        }

        MediaItem CreateItem(string name)
        {
            var launch = windows ? LocalGameInstallerTests.MakePe(root, "Library/Games/" + name + "/game.exe")
                : root.CreateFile("Library/Games/" + name + "/game.sh", "#!/bin/sh\nexit 0\n");
            var item = new MediaItem
            {
                Id = name, Title = "Game", Description = "Manual metadata", MediaType = windows ? MediaType.Emulator : MediaType.Native,
                Files = [new() { Path = launch, Kind = MediaFileKind.Absolute }], WorkingDirectory = Path.GetDirectoryName(launch),
                LauncherArgs = "--game-only {file}", PlayCount = 5, TotalPlayTime = TimeSpan.FromMinutes(123),
                LastPlayed = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EnvironmentOverrides = new() { ["WINEDLLOVERRIDES"] = "patch=n", ["RETRO_TEST_VALUE"] = "game-context",
                    ["EXAMPLE_TOKEN"] = "fixture-only" }
            };
            item.CustomFields[CustomFieldKeyHelper.LocalInstallDirectory] = item.WorkingDirectory!;
            if (product != null)
                item.CustomFields[CustomFieldKeyHelper.LocalArchiveProduct] = LocalArchiveInstallPlan.ProductKey(product.Value);
            if (scenario == "gog")
            {
                item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
                item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "123";
                item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = item.WorkingDirectory!;
                item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = "linux";
                item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = "1.0";
                item.GogDlcInstallations = [new() { ProductId = "456", Title = "DLC", Platform = "linux", InstalledVersion = "1.0" }];
                GogInstallDirectorySafety.WriteMarker(item.WorkingDirectory!, item);
            }
            if (windows)
            {
                item.EmulatorId = "wine";
                item.PrefixPath = "Prefixes/" + name;
                // Empty overrides use the inherited launcher, as in the media editor.
                item.LauncherPath = "";
                if (proton) item.LauncherArgs = "run {file} --game-only";
                if (umu || versionChanged) item.RunnerVersionId = "local-runner";
                if (umu) item.EnvironmentOverrides["UMU_FOLDERS_PATH"] = root.GetPath("RuntimeData");
                if (scenario != "prefix-missing")
                {
                    var tree = "Library/Prefixes/" + name + (proton || umu ? "/pfx" : "");
                    root.CreateDirectory(tree + "/drive_c/windows");
                    root.CreateFile(tree + "/system.reg", "registry");
                    root.CreateFile(tree + "/user.reg", "registry");
                    root.CreateFile(tree + "/own-prefix", name);
                    var devices = root.CreateDirectory(tree + "/dosdevices");
                    File.CreateSymbolicLink(Path.Combine(devices, "z:"), "/");
                }
            }
            return item;
        }

        async Task Child(string mode, int expected)
        {
            var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { GetType().Assembly.Location, "--desktop-additional-probe", root.RootPath, mode })
                command.ArgumentList.Add(argument);
            var (code, output, error) = await CometProbeProgram.RunProcessAsync(command, TimeSpan.FromSeconds(45));
            Assert.True(code == expected, $"Expected {expected}, got {code}\n{output}\n{error}");
            Console.Write(output);
        }
    }

    private static bool IsAdditionalArchiveScenario(string scenario) =>
        scenario is "archive" or "copy" or "archive-write" or "windows-two" or "windows-linked" or "archive-medium" or "archive-tampered" or "gog";

    private static bool IsBlockedAdditionalScenario(string scenario) =>
        scenario is "windows-gap" or "prefix-missing" or "prefix-changed" or "runner-missing" or "target-missing"
            or "file-changed" or "archive-medium" or "game-running" or "windows-shared" or "windows-runner-version-changed";

    internal static async Task<int> RunDesktopAdditionalProbeAsync(string path, string scenario)
    {
        var root = new TemporaryDirectory(path);
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var denied = new DeniedFamilyRequests();
        using var http = new HttpClient(denied);
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(root.GetPath("additional-settings.json")))!;
        using var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService(), authenticated: false);
        var manager = provider.GetRequiredService<DownloadManagerService>();
        var archiveWindow = new TaskCompletionSource<GogArchiveInventoryViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = File.ReadAllText(root.GetPath("additional-source"));
        var calls = root.GetPath("patch-starts");
        var target = scenario is "windows-two" or "windows-linked" ? "Second" : "First";
        var archived = IsAdditionalArchiveScenario(scenario);
        ManagedTestWindows? windows = null;
        MainWindowViewModel? vm = null;
        IDisposable? playing = null;
        var notices = new List<string>();
        try
        {
            await UiThreadHelper.InvokeAsync(async () =>
            {
                windows = new ManagedTestWindows(window =>
                {
                    try
                    {
                        if (window.GetType() == typeof(Window) && window.Content is StackPanel stack &&
                            stack.Children.OfType<ListBox>().FirstOrDefault() is { } targets)
                        {
                            if (scenario == "windows-linked")
                            {
                                Assert.Equal(2, targets.ItemCount);
                                var selected = Assert.IsType<ListBoxItem>(targets.SelectedItem);
                                Assert.Equal("Second", Assert.IsType<ItchChoiceDialog.Choice<MediaItem>>(selected.Tag).Value.Id);
                            }
                            else targets.SelectedIndex = scenario == "windows-two" ? 1 : 0;
                            Confirm(window);
                            return;
                        }
                        switch (window.DataContext)
                        {
                            case DownloadManagerViewModel downloads: downloads.ShowGameArchive.Execute(null); break;
                            case GogArchiveInventoryViewModel archive: archiveWindow.TrySetResult(archive); break;
                            case LocalAdditionalPackagePickerViewModel picker:
                                _ = AwaitPackage(picker, window);
                                break;
                            case LocalMediaSetupViewModel setup:
                                Assert.True(setup.IsGeneralAdditional);
                                Assert.Empty(setup.Arguments);
                                Assert.Equal(root.GetPath("Library/Games", target), setup.Destination);
                                setup.Arguments = LaunchCommandLineHelper.QuoteIfNeeded(setup.Destination) +
                                    (setup.ShowsWindows ? "" : " " + Environment.ProcessId);
                                setup.MakeWorkingCopy = scenario == "copy";
                                Confirm(window);
                                if (scenario == "prefix-changed")
                                    Directory.Move(root.GetPath("Library/Prefixes/First"), root.GetPath("Library/Prefixes/Old"));
                                if (scenario == "runner-missing")
                                    File.Delete(root.GetPath("Runner/wine"));
                                if (scenario == "windows-runner-version-changed")
                                    File.AppendAllText(root.GetPath("Runner/Version/wine"), "\n# different runner version");
                                if (scenario == "target-missing")
                                    Directory.Move(setup.Destination, setup.Destination + "-old");
                                if (scenario == "file-changed")
                                    File.AppendAllText(source, "\n# changed");
                                if (scenario == "archive-medium")
                                    Directory.Move(root.GetPath("Spielearchiv/Lokal"), root.GetPath("Spielearchiv/Removed"));
                                if (scenario == "archive-tampered")
                                    File.AppendAllText(source, "\n# changed after selection");
                                break;
                            case LocalInstallFinishViewModel:
                                throw new InvalidOperationException("Additional software must never enter game registration.");
                            case ProcessLogViewModel log when scenario == "cancel":
                                _ = CancelAfterStart(log);
                                break;
                            case string message when window is InfoView:
                                notices.Add(message);
                                window.Close();
                                break;
                            case string when window is ConfirmView:
                                window.Close(true);
                                break;
                        }
                    }
                    catch (Exception ex) { failure.TrySetException(ex); window.Close(); }
                });
                windows.AttachDesktopLifetime();
                vm = provider.GetRequiredService<MainWindowViewModel>();
                await vm.LoadData();
                if (archived)
                {
                    if (scenario == "archive") vm.OpenGameArchiveCommand.Execute(null);
                    else vm.OpenDownloadsCommand.Execute(null);
                }
            });

            if (scenario == "resume-crash")
            {
                var job = Assert.Single(manager.Snapshot()).Job;
                Assert.Equal(LocalArchiveInstallPhase.Uncertain, job.LocalArchive?.Phase);
                Assert.False(manager.ContinueLocalArchive(job.Id, end: false));
                Assert.True(manager.IsLocalAdditionalReserved(job.ItemId));
                Assert.True(manager.ContinueLocalArchive(job.Id, end: true));
                Assert.False(manager.IsLocalAdditionalReserved(job.ItemId));
                Assert.Equal(0, denied.Count);
                return 0;
            }
            if (scenario == "resume-ended")
            {
                var job = Assert.Single(manager.Snapshot()).Job;
                Assert.Equal(DownloadState.Cancelled, job.State);
                Assert.Equal(LocalArchiveInstallPhase.Failed, job.LocalArchive?.Phase);
                Assert.Equal(23, job.LocalArchive?.ExitCode);
                Assert.False(manager.IsLocalAdditionalReserved(job.ItemId));
                Assert.Equal(0, denied.Count);
                return 0;
            }

            var item = vm!.RootItems.Single().Items.Single(item => item.Id == target);
            if (scenario == "game-running")
                playing = manager.BeginGameplaySession(item.Id, selected: false);
            if (scenario is "windows-two" or "windows-linked")
                playing = manager.BeginGameplaySession("First", selected: false);
            if (archived)
            {
                var model = await archiveWindow.Task.WaitAsync(Timeout);
                await Wait(() => model.GameArchiveRows.Any(row => row.Key.Source == GameArchiveSource.Local));
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    model.SelectedGameArchiveRow = model.GameArchiveRows.Single(row => row.Key.Source == GameArchiveSource.Local);
                    Assert.True(model.ShowLocalAdditional);
                    Assert.False(model.InstallLocalPackage!.CanExecute(null));
                    Assert.True(model.InstallLocalAdditional!.CanExecute(null));
                    await model.InstallLocalAdditional.ExecuteAsync(null);
                });
            }
            else if (scenario is "picker" or "picker-linked")
                await UiThreadHelper.InvokeAsync(() => vm.InstallAdditionalSoftwareCommand.ExecuteAsync(item));
            else
                await UiThreadHelper.InvokeAsync(() => vm.InstallAdditionalFileAsync(windows!.Owner, item, source));

            if (failure.Task.IsCompleted) await failure.Task;
            if (IsBlockedAdditionalScenario(scenario))
            {
                Assert.Empty(manager.Snapshot());
                Assert.NotEmpty(notices);
                Assert.False(File.Exists(calls));
                Assert.Equal(0, denied.Count);
                return 0;
            }
            var expected = scenario is "failed" or "failed-end" or "cancel" or "archive-write" or "archive-tampered" ? DownloadState.RepairRequired : DownloadState.Completed;
            await Wait(() => manager.Snapshot().SingleOrDefault().Job?.State == expected);
            var completed = Assert.Single(manager.Snapshot()).Job;
            Assert.True(completed.LocalArchive!.Additional);
            if (completed.LocalArchive.Source is { } archivedPackage)
                Assert.Equal(expected != DownloadState.Completed, manager.IsLocalArchivePackageInUse(archivedPackage.Key));
            Assert.Null(completed.PendingInstallation);
            Assert.Null(completed.LocalArchive.Start);
            Assert.Equal(expected != DownloadState.Completed, manager.IsLocalAdditionalReserved(item.Id));
            if (scenario is "failed" or "failed-end")
            {
                Assert.Equal(LocalArchiveInstallPhase.Failed, completed.LocalArchive.Phase);
                Assert.Equal(23, completed.LocalArchive.ExitCode);
                if (scenario == "failed-end")
                {
                    Assert.True(manager.ContinueLocalArchive(completed.Id, end: true));
                    Assert.False(manager.IsLocalAdditionalReserved(item.Id));
                }
                else
                {
                    File.Delete(root.GetPath("fail"));
                    Assert.True(manager.ContinueLocalArchive(completed.Id, end: false));
                    await Wait(() => manager.Snapshot().Single().Job.State == DownloadState.Completed);
                }
            }
            else if (scenario == "cancel" || scenario == "archive-write")
            {
                Assert.Equal(LocalArchiveInstallPhase.Uncertain, completed.LocalArchive.Phase);
                Assert.False(manager.ContinueLocalArchive(completed.Id, end: false));
                Assert.True(manager.ContinueLocalArchive(completed.Id, end: true));
            }
            else if (scenario == "archive-tampered")
            {
                Assert.Equal(LocalArchiveInstallPhase.Ready, completed.LocalArchive.Phase);
                Assert.Equal(DownloadReason.LocalSourceChanged, completed.Reason);
                Assert.False(File.Exists(calls));
            }
            else Assert.Equal(LocalArchiveInstallPhase.Applied, completed.LocalArchive.Phase);
            if (scenario == "windows")
            {
                await UiThreadHelper.InvokeAsync(() => vm.TestPlayMediaCommand.ExecuteAsync(item));
                Assert.True(File.Exists(root.GetPath("regular-start")));
            }
            Assert.Equal(0, denied.Count);
            Console.WriteLine($"Additional {scenario}: {completed.State}/{completed.Reason}, provider requests={denied.Count}, starts=" +
                (File.Exists(calls) ? File.ReadAllLines(calls).Length : 0));
            return 0;
        }
        finally
        {
            playing?.Dispose();
            if (vm != null)
            {
                await UiThreadHelper.InvokeAsync(vm.PrepareAndFlushForCloseAsync);
                await vm.CleanupAsync();
            }
            if (windows != null) await UiThreadHelper.InvokeAsync(windows.Dispose);
        }

        async Task AwaitPackage(LocalAdditionalPackagePickerViewModel picker, Window window)
        {
            try
            {
                await Wait(() => picker.Ready);
                Assert.Equal("Community patch", picker.Selected!.Name);
                Assert.Single(picker.Rows);
                picker.AllPackages = true;
                picker.Search = "Other game";
                await Wait(() => picker.Ready);
                Assert.Equal("Other patch", picker.Selected!.Name);
                Confirm(window);
            }
            catch (Exception ex) { failure.TrySetException(ex); window.Close(); }
        }

        async Task CancelAfterStart(ProcessLogViewModel log)
        {
            try
            {
                await Wait(() => File.Exists(calls));
                log.CancelCommand.Execute(null);
            }
            catch (Exception ex) { failure.TrySetException(ex); }
        }

        async Task Wait(Func<bool> ready)
        {
            using var timeout = new CancellationTokenSource(Timeout);
            while (!ready())
            {
                if (failure.Task.IsCompleted) await failure.Task;
                try { await Task.Delay(20, timeout.Token); }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"{scenario}: {string.Join(", ", manager.Snapshot().Select(row => $"{row.Job.State}/{row.Job.Reason}"))} " +
                        string.Join(Environment.NewLine, notices));
                }
            }
        }

        static void Confirm(Window window) => Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.IsDefault)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
