using System.Collections.ObjectModel;
using System.Net;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopGogStoreAuditTests
{
    [Theory]
    [InlineData(GogInstallPlatform.Linux, "fixture.sh", "foreign.sh")]
    [InlineData(GogInstallPlatform.Windows, "fixture.exe", "foreign.exe")]
    public async Task StarterDetection_OnlyAcceptsMatchingApiOrLocalProduct(GogInstallPlatform platform,
        string expectedName, string foreignName)
    {
        using var temp = new TemporaryDirectory();
        using var handler = new GogResponses();
        using var fixture = await CreateFixtureAsync(temp, handler);
        var foreign = temp.CreateFile(foreignName);
        var expected = temp.CreateFile(expectedName);
        temp.CreateFile("goggame-1902.info", PlayTask(Path.GetFileName(foreign), "1902", ["--foreign"]));
        if (platform == GogInstallPlatform.Linux)
            temp.CreateFile("start.sh");
        var item = new MediaItem(Path.GetFileNameWithoutExtension(foreignName));

        Assert.Null(await fixture.Desktop.DetectGogLaunchInfoAsync(item, temp.RootPath, "1901", platform));

        handler.PlayTasks = PlayTask(expectedName, null, ["--from-api"]);
        var fromApi = await fixture.Desktop.DetectGogLaunchInfoAsync(item, temp.RootPath, "1901", platform);
        Assert.Equal(expected, fromApi?.ExecutablePath);
        Assert.Equal("--from-api", fromApi?.LaunchArguments);

        temp.CreateFile("goggame-1901.info", PlayTask(expectedName, "1901", ["--from-local"]));
        var fromLocal = await fixture.Desktop.DetectGogLaunchInfoAsync(item, temp.RootPath, "1901", platform);
        Assert.Equal(expected, fromLocal?.ExecutablePath);
        Assert.Equal("--from-local", fromLocal?.LaunchArguments);
    }

    [Theory]
    [InlineData("game fixture.sh")]
    [InlineData("start.sh")]
    public async Task NativeLaunch_PlayTaskArgumentsReachRealProgramAfterInstallHandoff(string fileName)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        using var handler = new GogResponses();
        using var fixture = await CreateFixtureAsync(temp, handler);
        var executable = temp.CreateFile(fileName, """
            #!/bin/sh
            [ "$#" -eq 6 ] || exit 71
            [ "$1" = 'two words' ] && [ "$2" = 'a"b' ] && [ -z "$3" ] &&
                [ "$4" = ' space then slash \' ] && [ "$5" = '$&;{file}' ] &&
                [ "$6" = ' ' ] || exit 72
            printf 'six exact arguments received\n' > native-arguments.log
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        temp.CreateFile("goggame-1901.info", PlayTask(fileName, "1901",
            ["two words", "a\"b", "", " space then slash \\", "$&;{file}", " "]));
        var item = new MediaItem("GOG launch fixture");
        var launch = await fixture.Desktop.DetectGogLaunchInfoAsync(item, temp.RootPath, "1901", GogInstallPlatform.Linux);
        Assert.NotNull(launch);
        var request = new GogInstallDialogViewModel.GogInstallDialogResult(temp.RootPath, GogInstallPlatform.Linux,
            null, GogWindowsInstallerPreference.AutoPrefer64, false, false, false, false);
        Assert.True(fixture.Desktop.ApplyDetectedGogLaunchConfiguration(item, "1901", request, launch, false));
        Assert.Equal(executable, Assert.Single(item.Files).Path);

        var launcher = new LauncherService(temp.RootPath, new AppSettings(), new LaunchLogService(temp.GetPath("launch-logs")));
        var result = await launcher.LaunchAsync(item, recordStatistics: false);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal("six exact arguments received", Assert.Single(File.ReadAllLines(temp.GetPath("native-arguments.log"))));
    }

    [Fact]
    public async Task DlcSaveFailure_AppliedInstallerRunsOnceWhileSaveAndOtherDlcsCanBeRetried()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        using var handler = new GogResponses();
        var saveAttempts = 0;
        using var fixture = await CreateFixtureAsync(temp, handler,
            () => Task.FromResult(++saveAttempts > 2));
        var (item, installedPath) = CreateInstalledItem(temp);
        fixture.Category.Items.Add(item);
        var stages = Path.Combine(installedPath, ".retromind-gog-installers", "dlc");
        var settings = new DownloadSettings { KeepGogInstallers = false };
        GogDlcCatalogEntry[]? originallySelected = null;
        var progress = new ProcessLogViewModel("Audit", newestFirst: true);
        using var dialog = new GogDlcDialogViewModel(fixture.Installer, "123", GogInstallPlatform.Linux,
            installAsync: (selected, _, ct) =>
            {
                originallySelected ??= selected.ToArray();
                return fixture.Desktop.InstallGogDlcsAsync(item, selected, null!, ct, settings, progress);
            });
        fixture.Desktop.ConnectDlcSaveStatus(dialog, item);
        await dialog.LoadAsync();
        dialog.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(2, dialog.SelectedCount);

        await dialog.InstallSelectedCommand.ExecuteAsync(null);

        Assert.True(dialog.IsSavePending, dialog.StatusMessage);
        Assert.Equal(1, saveAttempts);
        Assert.Equal(1, InstallerRuns("456"));
        Assert.Equal(0, InstallerRuns("457"));
        Assert.Equal("456", Assert.Single(item.GogDlcInstallations!).ProductId);
        Assert.False(item.GogDlcInstallations![0].Incomplete);
        Assert.Equal(1, dialog.SelectedCount);
        Assert.False(dialog.InstallSelectedCommand.CanExecute(null));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(stages, "456"), "*.sh", SearchOption.AllDirectories));

        dialog.Dispose();
        using var reopened = new GogDlcDialogViewModel(fixture.Installer, "123", GogInstallPlatform.Linux,
            item.GogDlcInstallations, (selected, _, ct) =>
                fixture.Desktop.InstallGogDlcsAsync(item, selected, null!, ct, settings, progress));
        fixture.Desktop.ConnectDlcSaveStatus(reopened, item);
        await reopened.LoadAsync();
        Assert.True(reopened.IsSavePending);
        var savedDlc = Assert.Single(reopened.FilteredDlcs, entry => entry.ProductId == "456");
        Assert.True(savedDlc.IsInstalled);
        Assert.False(savedDlc.IsSelected);

        await reopened.RetrySaveCommand.ExecuteAsync(null);
        Assert.True(reopened.IsSavePending);
        Assert.Equal(2, saveAttempts);
        await reopened.RetrySaveCommand.ExecuteAsync(null);
        Assert.False(reopened.IsSavePending);
        Assert.Equal(3, saveAttempts);
        Assert.Equal(1, InstallerRuns("456"));
        Assert.False(Directory.Exists(Path.Combine(stages, "456")) &&
            Directory.EnumerateFiles(Path.Combine(stages, "456"), "*.sh", SearchOption.AllDirectories).Any());

        reopened.SelectAllFilteredCommand.Execute(null);
        await reopened.InstallSelectedCommand.ExecuteAsync(null);
        Assert.True(item.GogDlcInstallations!.Single(state => state.ProductId == "457").Incomplete);
        Assert.Equal(1, InstallerRuns("457"));
        temp.CreateFile("Library/Games/fixture/allow-457");
        reopened.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(1, reopened.SelectedCount);
        await reopened.InstallSelectedCommand.ExecuteAsync(null);
        Assert.False(item.GogDlcInstallations!.Single(state => state.ProductId == "457").Incomplete);
        Assert.Equal(2, InstallerRuns("457"));

        var stale = originallySelected!.Single(entry => entry.ProductId == "456");
        var applied = await fixture.Desktop.InstallGogDlcsAsync(item, [stale], null!, default, settings, progress);
        Assert.Contains("456", applied.InstalledProductIds);
        Assert.Equal(1, InstallerRuns("456"));

        // A main-game reinstall explicitly reapplies DLC even if its own installer revision is current.
        var reapplied = await fixture.Desktop.InstallGogDlcsAsync(item, [stale], null!, default, settings, progress,
            reapplyInstalled: true);
        Assert.Contains("456", reapplied.InstalledProductIds);
        Assert.Equal(2, InstallerRuns("456"));

        int InstallerRuns(string productId)
        {
            var log = Path.Combine(installedPath, $"{productId}.runs");
            return File.Exists(log) ? File.ReadAllLines(log).Length : 0;
        }
    }

    [Fact]
    public async Task DlcSaveFailure_AfterPartialSecondInstallerKeepsFirstAppliedAndSecondRetryable()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        using var handler = new GogResponses();
        var saves = 0;
        using var fixture = await CreateFixtureAsync(temp, handler, () => Task.FromResult(++saves != 2));
        var (item, installPath) = CreateInstalledItem(temp);
        fixture.Category.Items.Add(item);
        var progress = new ProcessLogViewModel("Audit", newestFirst: true);
        using var dialog = new GogDlcDialogViewModel(fixture.Installer, "123", GogInstallPlatform.Linux,
            installAsync: (selected, _, ct) => fixture.Desktop.InstallGogDlcsAsync(item, selected, null!, ct,
                new DownloadSettings { KeepGogInstallers = false }, progress));
        fixture.Desktop.ConnectDlcSaveStatus(dialog, item);
        await dialog.LoadAsync();
        dialog.SelectAllFilteredCommand.Execute(null);

        await dialog.InstallSelectedCommand.ExecuteAsync(null);

        Assert.True(dialog.IsSavePending, dialog.StatusMessage);
        Assert.Collection(item.GogDlcInstallations!,
            state => { Assert.Equal("456", state.ProductId); Assert.False(state.Incomplete); },
            state => { Assert.Equal("457", state.ProductId); Assert.True(state.Incomplete); });
        await dialog.RetrySaveCommand.ExecuteAsync(null);
        Assert.False(dialog.IsSavePending);
        Assert.Single(File.ReadAllLines(Path.Combine(installPath, "456.runs")));
        Assert.Single(File.ReadAllLines(Path.Combine(installPath, "457.runs")));
        dialog.SelectAllFilteredCommand.Execute(null);
        Assert.Equal("457", Assert.Single(dialog.FilteredDlcs, entry => entry.IsSelected).ProductId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BackgroundSaveReleasesOnlyTheOriginalUnusedDlcStaging(bool usedAgain, bool archivePending)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Fixture.AppImage")));
        using var handler = new GogResponses();
        var saves = 0;
        using var fixture = await CreateFixtureAsync(temp, handler, () => Task.FromResult(++saves > 1));
        var (item, path) = CreateInstalledItem(temp);
        fixture.Category.Items.Add(item);
        var progress = new ProcessLogViewModel("Audit", newestFirst: true);
        var settings = new DownloadSettings { KeepGogInstallers = false };
        using (var dialog = new GogDlcDialogViewModel(fixture.Installer, "123", GogInstallPlatform.Linux,
                   installAsync: (selected, _, ct) => fixture.Desktop.InstallGogDlcsAsync(item, selected,
                       null!, ct, settings, progress)))
        {
            fixture.Desktop.ConnectDlcSaveStatus(dialog, item);
            await dialog.LoadAsync();
            Assert.Single(dialog.FilteredDlcs, entry => entry.ProductId == "456").IsSelected = true;
            await dialog.InstallSelectedCommand.ExecuteAsync(null);
            Assert.True(dialog.IsSavePending);
        }

        var stage = Assert.Single(Directory.EnumerateFiles(Path.Combine(path, ".retromind-gog-installers", "dlc"),
            "*.sh", SearchOption.AllDirectories));
        var directory = Path.GetDirectoryName(stage)!;
        // A new staging owner is enough to revoke the old cleanup right even when it uses the same inode.
        var activeUse = usedAgain ? GogInstallerStagingUse.Begin(directory) : null;
        if (archivePending)
            GogInstallerPayload.RememberArchiveRetry(directory, new string('A', 64));

        item.Title = "Another change before save";
        Assert.True(await fixture.Workspace.SaveStoreMetadata());
        Assert.False(fixture.Workspace.StorePersistence.IsDlcSavePending(item));
        Assert.Equal(usedAgain || archivePending, File.Exists(stage));
        Assert.Single(File.ReadAllLines(Path.Combine(path, "456.runs")));
        GC.KeepAlive(activeUse);
    }

    [Fact]
    public async Task BaseInstallerCompletesOnceAndItsStagingSurvivesUntilTheLaterSave()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Fixture.AppImage")));
        using var handler = new GogResponses();
        var attempts = 0;
        using var fixture = await CreateFixtureAsync(temp, handler, () => Task.FromResult(++attempts > 1));
        var gameId = "456";
        var installPath = temp.CreateDirectory("Library", "Games", "main-fixture");
        var item = new MediaItem("GOG base fixture")
        {
            CustomFields =
            {
                [CustomFieldKeyHelper.StoreProviderId] = "gog",
                [CustomFieldKeyHelper.StoreGameId] = gameId
            }
        };
        fixture.Category.Items.Add(item);
        var package = await fixture.Installer.ResolveInstallerPackageAsync(gameId, GogInstallPlatform.Linux, default);
        Assert.NotNull(package);
        var staging = Path.Combine(installPath, ".retromind-gog-installers", "base");
        var result = await fixture.InstallerWorkflow.RunAsync(new GogInstallerWorkflowRequest(
            item, gameId, installPath, GogInstallPlatform.Linux, package, staging,
            GogWindowsInstallerPreference.AutoPrefer64, CreateDesktopShortcut: false,
            CreateStartMenuShortcuts: false, CleanInstall: false, UseTemporaryLinuxDestination: false,
            RequireLinuxPayloadChange: false, TrackBaseGameInstallation: true), _ => { });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.StagingUse);
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = "linux";
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = GogInstallerFingerprint.NormalizeVersion(package.Version)!;
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledInstallerSignature] = GogInstallerFingerprint.BuildSignature(package);
        Assert.False(await fixture.Desktop.SaveGogInstallationAsync(item, package, null,
            release: () => result.StagingUse.Release()));
        Assert.NotNull(StoreInstallationReceipt.Read(item));
        Assert.True(Directory.Exists(staging));
        Assert.True(await fixture.Workspace.SaveStoreMetadata());
        Assert.False(Directory.Exists(staging));
        Assert.Single(File.ReadAllLines(Path.Combine(installPath, "456.runs")));
    }

    private static (MediaItem Item, string InstallPath) CreateInstalledItem(TemporaryDirectory temp)
    {
        var installPath = temp.CreateDirectory("Library", "Games", "fixture");
        var item = new MediaItem("GOG DLC fixture")
        {
            CustomFields =
            {
                [CustomFieldKeyHelper.StoreProviderId] = "gog",
                [CustomFieldKeyHelper.StoreGameId] = "123",
                [CustomFieldKeyHelper.StoreInstallPath] = installPath,
                [CustomFieldKeyHelper.StoreInstallPlatform] = "linux"
            },
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = temp.CreateFile("Library/Games/fixture/game.sh") }]
        };
        GogInstallDirectorySafety.WriteMarker(installPath, item);
        return (item, installPath);
    }

    private static string PlayTask(string fileName, string? id, string[] arguments) =>
        JsonSerializer.Serialize(new
        {
            gameId = id,
            playTasks = new[] { new { type = "FileTask", path = fileName, arguments, isPrimary = true } }
        });

    private static async Task<GogFixture> CreateFixtureAsync(
        TemporaryDirectory temp, GogResponses handler, Func<Task<bool>>? save = null)
    {
        var http = new HttpClient(handler, disposeHandler: false);
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(new SecretKey("retromind:gog", "default"), "fixture");
        var settings = new AppSettings();
        var auth = new GogAuthService(secrets, new GogOAuthClient(http), new GogPkceService(), new RecordingErrorService());
        var provider = new GogProvider(auth, new GogLibraryService(auth, http));
        Assert.True(await provider.TryRefreshSessionAsync());
        var category = new MediaNode("Fixture");
        var roots = new ObservableCollection<MediaNode> { category };
        var version = 0;
        var workspace = new DesktopStoreWorkspace(settings, () => null, () => null, () => roots,
            () => false, () => false, _ => { }, item => category.Items.Contains(item) ? category : null,
            _ => null, save ?? (() => Task.FromResult(true)),
            () => version++, () => version++, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask,
            GetLibraryVersion: () => version);
        var desktopWorkspace = workspace with
        {
            SaveStoreMetadataAsync = async () =>
            {
                if (!await workspace.SaveLibraryAsync())
                    return false;
                var snapshot = new MediaDataService().CreateSnapshot(roots);
                workspace.StorePersistence.Confirm(version, snapshot.Single().Items, workspace.FindParentNode);
                return true;
            }
        };
        var installer = new GogInstallService(auth, http, http);
        var library = temp.CreateDirectory("Library");
        var installWorkflow = new GogInstallerWorkflowService(installer,
            new GogInstallerExecutionService(new GogInstallerProcessService(), library),
            new ProtonPrefixRelocationService(library, settings), temp.GetPath("installer-logs"));
        var desktop = new DesktopGogWorkflow(desktopWorkspace, provider, provider, installer,
            new GogLaunchDetectionService(), installWorkflow);
        return new GogFixture(http, desktop, installer, category, desktopWorkspace, installWorkflow);
    }

    private sealed record GogFixture(HttpClient Http, DesktopGogWorkflow Desktop, GogInstallService Installer,
        MediaNode Category, DesktopStoreWorkspace Workspace, GogInstallerWorkflowService InstallerWorkflow) : IDisposable
    {
        public void Dispose() => Http.Dispose();
    }

    private sealed class GogResponses : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _installers = new()
        {
            ["456"] = SetupScript("456"),
            ["457"] = SetupScript("457")
        };

        internal string? PlayTasks { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/account/gameDetails/1901.json" && PlayTasks == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path is "/456.sh" or "/457.sh")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_installers[path[1..4]])
                });
            var json = path switch
            {
                "/token" => """{"access_token":"fixture","refresh_token":"fixture","user_id":"fixture","expires_in":3600}""",
                "/account/gameDetails/1901.json" => PlayTasks!,
                "/products/123" => JsonSerializer.Serialize(new { expanded_dlcs = new[] { Product("456"), Product("457") } }),
                "/products/456" => JsonSerializer.Serialize(Product("456")),
                "/products/457" => JsonSerializer.Serialize(Product("457")),
                "/user/data/games" => """{"owned":[456,457]}""",
                "/installer/456" => """{"downlink":"https://files.invalid/456.sh"}""",
                "/installer/457" => """{"downlink":"https://files.invalid/457.sh"}""",
                _ => throw new InvalidOperationException($"Unexpected fixture path {path}.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }

        private object Product(string id) => new
        {
            id,
            title = $"Fixture DLC {id}",
            downloads = new
            {
                installers = new[]
                {
                    new
                    {
                        os = "linux", version = "1.0", files = new[]
                        {
                            new { size = _installers[id].Length, downlink = $"https://api.gog.com/installer/{id}" }
                        }
                    }
                }
            }
        };

        private static byte[] SetupScript(string id) => Encoding.UTF8.GetBytes($$"""
            #!/bin/sh
            destination=
            while [ "$#" -gt 0 ]; do
                if [ "$1" = "--destination" ]; then
                    shift
                    destination="$1"
                fi
                shift
            done
            [ -d "$destination" ] || exit 9
            printf 'run\n' >> "$destination/{{id}}.runs"
            if [ '{{id}}' = 457 ] && [ ! -f "$destination/allow-457" ]; then
                printf 'partial' > "$destination/{{id}}.data"
                exit 17
            fi
            printf 'complete' > "$destination/{{id}}.data"
            """);
    }
}
