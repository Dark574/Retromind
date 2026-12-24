using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.Services.Stores.Itch;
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
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Theory]
    [InlineData("new")]
    [InlineData("existing")]
    [InlineData("separate")]
    [InlineData("two-versions")]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("save")]
    [InlineData("prepared")]
    [InlineData("started")]
    [InlineData("finished")]
    [InlineData("windows")]
    [InlineData("windows-missing")]
    [InlineData("family-native")]
    [InlineData("windows-family")]
    [InlineData("mixed")]
    public async Task LocalArchiveRunsTheSelectedMainGameAndReconcilesAcrossProcesses(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var settings = new AppSettings { Downloads = new DownloadSettings
        {
            LimitToTimeWindow = true, AutomaticUpdates = AutomaticUpdateMode.Disabled
        }};
        if (scenario == "mixed")
            await AddStoreFixtures(root, settings);
        if (scenario.StartsWith("windows", StringComparison.Ordinal))
        {
            var wine = root.CreateFile("runners/wine", $$"""
                #!/bin/sh
                set -eu
                if [ "$(basename "$1")" = patch.exe ]; then
                    test "$1" = "$PWD/patch.exe"
                    test "$WINEPREFIX" = "$(cat {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("family-prefix"))}})"
                    test -f {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Library/Games/New/start.exe"))}}
                    test -f {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("retromind_tree.json"))}}
                    printf '%s\n' patch >> {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("offline-starts"))}}
                    printf patched > {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Library/Games/New/patched"))}}
                    exit 0
                fi
                test "$1" = "$PWD/setup.exe"
                test "$(cat ./setup-1.bin)" = part1
                test "$(cat ./setup-2.bin)" = part2
                test "$(cat ./setup-3.bin)" = part3
                test -d "$WINEPREFIX/drive_c"
                mkdir -p "$WINEPREFIX/drive_c/windows"
                printf 'WINE REGISTRY Version 2\n' > "$WINEPREFIX/system.reg"
                printf 'WINE REGISTRY Version 2\n' > "$WINEPREFIX/user.reg"
                printf '%s' "$WINEPREFIX" > {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("family-prefix"))}}
                cp "$1" "$2/start.exe"
                printf '%s\n' 1.0 >> {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("offline-starts"))}}
                """);
            File.SetUnixFileMode(wine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            settings.Emulators.Add(new() { Id = "fake-wine", Name = "Synthetic Wine", Path = wine });
        }
        root.CreateFile("offline-settings.json", JsonSerializer.Serialize(settings));
        var node = new MediaNode("Games") { Id = "games" };
        if (scenario is "existing" or "separate")
        {
            var launch = root.CreateFile("Library/Games/Existing/start.sh", "#!/bin/sh\nexit 0\n");
            var directory = Path.GetDirectoryName(launch)!;
            var item = new MediaItem { Id = "existing", Title = "Equal title", Description = "Manual metadata",
                WorkingDirectory = directory, MediaType = MediaType.Native, LauncherArgs = "--manual",
                Files = [new() { Path = launch, Kind = MediaFileKind.Absolute }] };
            item.CustomFields[CustomFieldKeyHelper.LocalInstallDirectory] = directory;
            node.Items.Add(item);
        }
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize([node]));
        var store = new LocalArchiveStore(root.RootPath);
        var calls = root.GetPath("offline-starts");
        var stop = scenario == "started" ? "kill -KILL \"$2\"\n" : "";
        var first = root.CreateFile("Spielearchiv/Lokal/old/setup.sh", $$"""
            #!/bin/sh
            set -eu
            printf '%s\n' 1.0 >> {{LaunchCommandLineHelper.QuoteIfNeeded(calls)}}
            printf '#!/bin/sh\nexit 0\n' > "$1/start.sh"
            chmod +x "$1/start.sh"
            {{stop}}
            """);
        var second = root.CreateFile("Spielearchiv/Lokal/new/setup.sh", scenario == "two-versions" ? $$"""
            #!/bin/sh
            set -eu
            printf '%s\n' 1.2 >> {{LaunchCommandLineHelper.QuoteIfNeeded(calls)}}
            printf '#!/bin/sh\nexit 0\n' > "$1/start.sh"
            chmod +x "$1/start.sh"
            """ : "#!/bin/sh\nexit 90\n");
        var unknown = root.CreateFile("Spielearchiv/Lokal/unknown/setup.sh", "#!/bin/sh\nexit 91\n");
        var patch = root.CreateFile("Spielearchiv/Lokal/patch/setup.sh", scenario == "family-native" ? $$"""
            #!/bin/sh
            set -eu
            test -f {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Library/Games/New/start.sh"))}}
            grep -Fq 'Local.ArchiveInstallReceipt' {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("retromind_tree.json"))}}
            printf '%s\n' patch >> {{LaunchCommandLineHelper.QuoteIfNeeded(calls)}}
            printf patched > {{LaunchCommandLineHelper.QuoteIfNeeded(root.GetPath("Library/Games/New/patched"))}}
            """ : "#!/bin/sh\nexit 92\n");
        if (scenario.StartsWith("windows", StringComparison.Ordinal))
        {
            File.Delete(first);
            first = LocalGameInstallerTests.MakePe(root, "Spielearchiv/Lokal/old/setup.exe");
            for (var index = 1; index <= 3; index++)
                root.CreateFile($"Spielearchiv/Lokal/old/setup-{index}.bin", $"part{index}");
            if (scenario == "windows-family")
            {
                File.Delete(patch);
                patch = LocalGameInstallerTests.MakePe(root, "Spielearchiv/Lokal/patch/patch.exe");
            }
        }
        var older = await Add(first, null, LocalArchivePackageType.MainGame, "Main game", "1.0");
        var newer = await Add(second, older.Product, LocalArchivePackageType.MainGame, "Main game", "1.2");
        await Add(unknown, older.Product, LocalArchivePackageType.MainGame, "Native edition", null);
        await Add(patch, older.Product, LocalArchivePackageType.Patch, "Findable patch", "Patch A");
        if (scenario == "mixed")
            await Add(root.CreateFile("Spielearchiv/Lokal/other/setup.sh", "#!/bin/sh\nexit 93\n"), null,
                LocalArchivePackageType.MainGame, "Reassign this main installer", null, title: "Main source");

        await Child(scenario, scenario switch { "prepared" => 76, "save" => 77, "started" => 137, "finished" => 78, _ => 0 });
        if (scenario is "missing" or "changed" or "windows-missing" or "mixed")
        {
            Assert.False(File.Exists(calls));
            Assert.False(Directory.Exists(root.GetPath("Library/Games/New")));
            return;
        }
        if (scenario == "two-versions")
        {
            await Child("second-version", 0);
            Assert.Equal(["1.0", "1.2"], File.ReadAllLines(calls));
            var installedVersions = Assert.Single(await library.LoadAsync()).Items.OrderBy(item =>
                item.CustomFields[CustomFieldKeyHelper.LocalArchiveVersion]).ToArray();
            Assert.Equal(2, installedVersions.Length);
            Assert.All(installedVersions, item => Assert.Equal(older.Product.ToString("N"),
                StoreInstallationReceipt.ReadLocalArchive(item)?.StoreGameId));
            Assert.Equal(older.Package.ToString("N"), installedVersions[0].CustomFields[CustomFieldKeyHelper.LocalArchivePackage]);
            Assert.Equal(newer.Package.ToString("N"), installedVersions[1].CustomFields[CustomFieldKeyHelper.LocalArchivePackage]);
            Assert.NotEqual(installedVersions[0].Id, installedVersions[1].Id);
            Assert.NotEqual(installedVersions[0].WorkingDirectory, installedVersions[1].WorkingDirectory);
            Assert.True(File.Exists(root.GetPath("Library/Games/New/start.sh")));
            Assert.True(File.Exists(root.GetPath("Library/Games/Second/start.sh")));
            return;
        }
        if (scenario == "save")
            Directory.Delete(root.GetPath("retromind_tree.tmp"));
        await Child(scenario switch { "prepared" => "resume-prepared", "started" => "resume-uncertain",
            "finished" => "resume-finished", "save" => "resume-save", _ => "verify" }, 0);

        Assert.Equal(scenario is "family-native" or "windows-family" ? ["1.0", "patch"] : new[] { "1.0" }, File.ReadAllLines(calls));
        if (scenario is "family-native" or "windows-family")
            Assert.Equal("patched", File.ReadAllText(root.GetPath("Library/Games/New/patched")));
        var current = Assert.Single(await library.LoadAsync());
        if (scenario == "started")
        {
            Assert.Empty(current.Items);
            return;
        }
        var installed = Assert.Single(current.Items, item => item.CustomFields.ContainsKey(CustomFieldKeyHelper.LocalArchivePackage));
        Assert.Equal(older.Product.ToString("N"), StoreInstallationReceipt.ReadLocalArchive(installed)?.StoreGameId);
        Assert.Equal(older.Package.ToString("N"), installed.CustomFields[CustomFieldKeyHelper.LocalArchivePackage]);
        Assert.Equal("1.0", installed.CustomFields[CustomFieldKeyHelper.LocalArchiveVersion]);
        Assert.Null(StoreProviderBadgeHelper.GetProviderId(installed));
        if (scenario == "existing")
        {
            Assert.Equal("existing", installed.Id);
            Assert.Equal("Manual metadata", installed.Description);
            Assert.Equal("--manual", installed.LauncherArgs);
        }
        Assert.Equal(scenario == "separate" ? 2 : 1, current.Items.Count);
        Assert.All(new[] { first, second, unknown, patch }, path => Assert.True(File.Exists(path)));

        async Task<LocalArchiveImportResult> Add(string path, Guid? product, LocalArchivePackageType type, string name, string? version,
            string title = "Equal title")
        {
            var selection = await store.InspectAsync(path);
            return await store.ImportAsync(new(selection, selection.Candidates.Select(part => part.File).ToArray(),
                product, title, type, name, version, "Deutsch", true));
        }

        async Task Child(string mode, int expected)
        {
            var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { WorkingDirectory = root.RootPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { GetType().Assembly.Location, "--desktop-offline-archive-probe", root.RootPath, mode })
                command.ArgumentList.Add(argument);
            var (code, output, error) = await CometProbeProgram.RunProcessAsync(command, TimeSpan.FromSeconds(40));
            Assert.True(code == expected, $"Expected {expected}, got {code}\n{output}\n{error}");
            Console.Write(output);
        }
    }

    internal static async Task<int> RunDesktopOfflineArchiveProbeAsync(string path, string scenario)
    {
        var root = new TemporaryDirectory(path);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var denied = new DeniedFamilyRequests();
        using var http = new HttpClient(denied);
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(root.GetPath("offline-settings.json")))!;
        using var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService(), authenticated: false,
            queueCheckpoint: stage =>
            {
                if (scenario == "prepared" && stage == DownloadQueueCheckpoint.Synced &&
                    ReadStoredJob(root).LocalArchive?.Phase == LocalArchiveInstallPhase.Ready)
                    Environment.Exit(76);
            });
        var manager = provider.GetRequiredService<DownloadManagerService>();
        var archiveWindow = new TaskCompletionSource<GogArchiveInventoryViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editWindow = new TaskCompletionSource<LocalArchiveImportViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wantedVersion = scenario == "second-version" ? "1.2" : "1.0";
        ManagedTestWindows? windows = null;
        MainWindowViewModel? vm = null;
        var resume = scenario.StartsWith("resume-", StringComparison.Ordinal) || scenario == "verify";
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
                            targets.SelectedIndex = scenario == "existing" ? 1 : 0;
                            Confirm(window);
                            return;
                        }
                        switch (window.DataContext)
                        {
                            case DownloadManagerViewModel downloads:
                                downloads.ShowGameArchive.Execute(null);
                                break;
                            case GogArchiveInventoryViewModel archive:
                                archiveWindow.TrySetResult(archive);
                                break;
                            case LocalArchiveImportViewModel editor:
                                editWindow.TrySetResult(editor);
                                break;
                            case LocalMediaSetupViewModel setup:
                                if (scenario != "existing")
                                    setup.Destination = root.GetPath(scenario == "second-version" ? "Library/Games/Second" : "Library/Games/New");
                                setup.Arguments = LaunchCommandLineHelper.QuoteIfNeeded(setup.Destination) + " " + Environment.ProcessId;
                                if (scenario.StartsWith("windows", StringComparison.Ordinal))
                                    setup.Runner = Assert.Single(setup.Runners, runner => runner.ProfileId == "fake-wine");
                                if (scenario is "family-native" or "windows-family")
                                {
                                    Assert.Empty(setup.LocalFamily!.Selected);
                                    setup.LocalFamily.All.Execute(null);
                                    Assert.Single(setup.LocalFamily.Selected);
                                }
                                if (scenario == "windows-missing")
                                    File.Delete(root.GetPath("Spielearchiv/Lokal/old/setup-2.bin"));
                                var file = root.GetPath("Spielearchiv/Lokal/old/setup.sh");
                                if (scenario == "missing")
                                    File.Delete(file);
                                if (scenario == "changed")
                                {
                                    var time = File.GetLastWriteTimeUtc(file);
                                    File.WriteAllText(file, File.ReadAllText(file).Replace("1.0", "1.1", StringComparison.Ordinal));
                                    File.SetLastWriteTimeUtc(file, time);
                                }
                                Confirm(window);
                                break;
                            case LocalInstallFinishViewModel finish:
                                Assert.Contains(finish.Candidates, candidate => candidate.Path.EndsWith(
                                    scenario.StartsWith("windows", StringComparison.Ordinal) ? "start.exe" : "start.sh", StringComparison.Ordinal));
                                if (scenario == "finished") Environment.Exit(78);
                                if (scenario == "save") root.CreateDirectory("retromind_tree.tmp");
                                window.Close(true);
                                break;
                            case string when window is ConfirmView:
                                window.Close(true);
                                break;
                            case string message when window is InfoView:
                                if (scenario is "family-native" or "windows-family") Console.WriteLine(message);
                                window.Close();
                                break;
                        }
                    }
                    catch (Exception ex) { failure.TrySetException(ex); window.Close(); }
                });
                windows.AttachDesktopLifetime();
                vm = provider.GetRequiredService<MainWindowViewModel>();
                await vm.LoadData();
                if (!resume)
                {
                    if (scenario == "mixed") vm.OpenGameArchiveCommand.Execute(null);
                    else vm.OpenDownloadsCommand.Execute(null);
                }
            });

            if (!resume)
            {
                var model = await archiveWindow.Task.WaitAsync(Timeout);
                await Wait(() => model.GameArchiveRows.Count(row => row.Key.Source == GameArchiveSource.Local) == (scenario == "mixed" ? 2 : 1));
                if (scenario == "mixed")
                {
                    await Wait(() => model.GameArchiveRows.Count(row => row.Title == "Equal title") == 3);
                    await UiThreadHelper.InvokeAsync(() =>
                    {
                        model.TitleSearch = "Equal title";
                        Assert.Equal(3, model.GameArchiveRows.Count);
                        foreach (var source in Enum.GetValues<GameArchiveSource>())
                        {
                            model.ArchiveSourceFilter = model.ArchiveSourceOptions.Single(filter => filter.Key == source.ToString());
                            model.SelectedGameArchiveRow = Assert.Single(model.GameArchiveRows);
                            Assert.Equal(source == GameArchiveSource.Itch, model.ShowItchDetails);
                            Assert.Equal(source == GameArchiveSource.Local, model.ShowLocalDetails);
                            Assert.Equal(source == GameArchiveSource.Gog, model.ShowGogDetails);
                        }
                        model.ArchiveSourceFilter = model.ArchiveSourceOptions[0];
                        var physical = root.GetPath("Spielearchiv", "Lokal");
                        Directory.Move(physical, physical + "-removed");
                    });
                    await Wait(() => !model.LocalArchiveConnected);
                    await UiThreadHelper.InvokeAsync(() =>
                    {
                        Assert.Equal(3, model.GameArchiveRows.Count);
                        Assert.True(model.ShowLocalDetails);
                        Assert.True(model.SelectedGameArchiveRow!.Historical);
                        Assert.False(model.VerifyLocalPackage!.CanExecute(null));
                        Assert.False(model.EditLocalPackage!.CanExecute(null));
                        var physical = root.GetPath("Spielearchiv", "Lokal");
                        Directory.Move(physical + "-removed", physical);
                    });
                    await Wait(() => model.LocalArchiveConnected);
                    await UiThreadHelper.InvokeAsync(async () =>
                    {
                        model.TitleSearch = "";
                        model.ArchiveSourceFilter = model.ArchiveSourceOptions.Single(filter => filter.Key == "Local");
                        Assert.Equal(2, model.GameArchiveRows.Count);
                        model.SelectedGameArchiveRow = model.GameArchiveRows.Single(row => row.Title == "Main source");
                        var before = model.ArchiveSummary;
                        var summaryChanged = false;
                        model.PropertyChanged += (_, args) => summaryChanged |= args.PropertyName == nameof(model.ArchiveSummary);
                        var edit = model.EditLocalPackage!.ExecuteAsync(null);
                        var form = await editWindow.Task.WaitAsync(Timeout);
                        // Explicit technical regrouping remains available for main games.
                        // Additional packages use their independent game association.
                        Assert.True(form.ShowProductChoice);
                        Assert.True(form.ShowVariantName);
                        form.Product = form.Products.Single(product => product.Label == "Equal title");
                        Assert.False(form.ShowTitle);
                        await form.Import.ExecuteAsync(null);
                        await edit;
                        Assert.True(summaryChanged);
                        Assert.NotEqual(before, model.ArchiveSummary);
                        Assert.Equal("Equal title", Assert.Single(model.GameArchiveRows).Title);
                        Assert.Contains(model.SelectedLocalPackages, row => row.Name == "Reassign this main installer");
                    });
                    Assert.Equal(0, denied.Count);
                    return 0;
                }
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    model.ArchiveSourceFilter = model.ArchiveSourceOptions.Single(filter => filter?.Key == "Local");
                    model.TitleSearch = "Findable patch";
                    model.SelectedGameArchiveRow = Assert.Single(model.GameArchiveRows);
                    Assert.Equal(4, model.SelectedLocalPackages.Count);
                    var patch = Assert.Single(model.SelectedLocalPackages, row => row.IsMainGame == false);
                    model.SelectedLocalPackage = patch;
                    Assert.False(model.InstallLocalPackage!.CanExecute(null));
                    model.SelectedLocalPackage = Assert.Single(model.SelectedLocalPackages, row => row.Version == wantedVersion);
                    Assert.True(model.InstallLocalPackage.CanExecute(null));
                    await model.InstallLocalPackage.ExecuteAsync(null);
                });
            }
            else if (scenario is "resume-save" or "resume-finished")
            {
                var pending = Assert.Single(manager.Snapshot()).Job;
                Assert.Equal(scenario == "resume-save" ? LocalArchiveInstallPhase.SavePending : LocalArchiveInstallPhase.ChooseStart,
                    pending.LocalArchive?.Phase);
                Assert.True(manager.IsLocalArchivePackageInUse(pending.LocalArchive!.Source!.Key));
                Assert.True(manager.ContinueLocalArchive(pending.Id, end: false));
            }
            else if (scenario == "resume-uncertain")
            {
                var interrupted = Assert.Single(manager.Snapshot()).Job;
                Assert.Equal(LocalArchiveInstallPhase.Uncertain, interrupted.LocalArchive?.Phase);
                Assert.False(manager.ContinueLocalArchive(interrupted.Id, end: false));
                Assert.True(manager.IsLocalArchivePackageInUse(interrupted.LocalArchive!.Source!.Key));
                Assert.True(manager.ContinueLocalArchive(interrupted.Id, end: true));
                Assert.Equal(0, denied.Count);
                return 0;
            }

            var expected = scenario is "missing" or "changed" or "save" or "windows-missing" ? DownloadState.RepairRequired : DownloadState.Completed;
            DownloadJob? Current() => manager.Snapshot().Select(row => row.Job)
                .SingleOrDefault(job => job.LocalArchive?.InstalledVersion == wantedVersion);
            await Wait(() => Current()?.State == expected);
            var job = Assert.IsType<DownloadJob>(Current());
            Assert.Equal(wantedVersion, job.LocalArchive?.InstalledVersion);
            Assert.Equal(expected == DownloadState.Completed ? DownloadReason.None : scenario switch
            {
                "save" => DownloadReason.SavePending, "missing" or "windows-missing" => DownloadReason.LocalSourceUnavailable, _ => DownloadReason.LocalSourceChanged
            }, job.Reason);
            Assert.Equal(0, denied.Count);
            if (scenario is "family-native" or "windows-family")
                Assert.Equal(LocalArchiveInstallPhase.Applied, Assert.Single(job.LocalArchive!.Family!).Phase);
            var starts = root.GetPath("offline-starts");
            Console.WriteLine($"Local archive {scenario}: {job.State}/{job.Reason}, provider requests={denied.Count}, installer starts=" +
                (File.Exists(starts) ? File.ReadAllLines(starts).Length : 0));
            if (scenario == "save") Environment.Exit(77);
            return 0;
        }
        finally
        {
            if (vm != null)
            {
                await UiThreadHelper.InvokeAsync(vm.PrepareAndFlushForCloseAsync);
                await vm.CleanupAsync();
            }
            if (windows != null) await UiThreadHelper.InvokeAsync(windows.Dispose);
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
                    throw new TimeoutException($"{scenario}: {string.Join(", ", manager.Snapshot().Select(row => $"{row.Job.State}/{row.Job.Reason}"))}");
                }
            }
        }

        static void Confirm(Window window) => Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.IsDefault)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    internal static async Task AddStoreFixtures(TemporaryDirectory root, AppSettings settings)
    {
        root.CreateDirectory("GOG archive", "Equal title");
        var selection = GogArchiveVolume.Confirm(new DownloadSettings
        {
            GogArchiveDirectory = "GOG archive", LimitToTimeWindow = true, AutomaticUpdates = AutomaticUpdateMode.Disabled
        });
        var manifest = new GogArchiveManifestStore();
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await manifest.SaveAsync(selection,
            await manifest.LoadAsync(selection), new("123", "Equal title", "Equal title", null))).Status);
        var (store, itchSettings, target) = ItchArchiveStoreTests.Configure(root, root.CreateDirectory("itch archive"));
        selection = selection with
        {
            ItchArchiveDirectory = itchSettings.ItchArchiveDirectory,
            ItchArchiveIdentity = itchSettings.ItchArchiveIdentity,
            ItchArchiveInode = itchSettings.ItchArchiveInode,
            ItchArchiveFileSystem = itchSettings.ItchArchiveFileSystem
        };
        var path = ItchArchiveStoreTests.CreateZip(root.GetPath("itch archive"), "example", "game.zip");
        var plan = ItchArchiveStoreTests.ImportPlan(root, target, path);
        var job = ItchArchiveStoreTests.Order(plan with { Archive = plan.Archive! with { Title = "Equal title" } });
        using var input = job.Itch!.LocalSource!.Open(root.RootPath);
        var package = await input.HashAsync(null, null, default);
        await store.PublishAsync(job, input, package, selection, default);
        settings.Downloads = selection;
    }

}
