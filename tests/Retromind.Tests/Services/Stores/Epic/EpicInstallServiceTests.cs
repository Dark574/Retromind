using System.Runtime.InteropServices;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Stores.Epic;
using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Epic;

public sealed class EpicInstallServiceTests
{
    [Theory]
    [InlineData("symlink")]
    [InlineData("dangling")]
    [InlineData("hardlink")]
    public void LinkedOwnershipMarkerCannotBeUsedOrOverwritten(string kind)
    {
        using var root = new TemporaryDirectory();
        var path = root.CreateDirectory("game");
        var item = CreateEpicItem();
        var service = CreateService();
        service.WriteMarker(path, item);
        var marker = Path.Combine(path, EpicInstallService.MarkerFileName);
        var external = root.GetPath("outside-marker.json");
        File.Move(marker, external);
        var original = File.ReadAllText(external);
        if (kind == "hardlink") Assert.Equal(0, MakeHardLink(external, marker));
        else File.CreateSymbolicLink(marker, kind == "dangling" ? root.GetPath("unavailable") : external);

        Assert.False(service.AssessDirectory(path, item).IsAllowed);
        Assert.Throws<InvalidOperationException>(() => service.WriteMarker(path, item));
        Assert.Equal(original, File.ReadAllText(external));
        Assert.False(File.Exists(root.GetPath("unavailable")));
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeHardLink(string original, string link);
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AssessDirectory_RejectsInvalidPaths(string? installPath)
    {
        var assessment = CreateService().AssessDirectory(installPath, CreateEpicItem());

        Assert.Equal(EpicInstallDirectoryStatus.InvalidPath, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/usr")]
    [InlineData("/usr/local/share")]
    [InlineData("/etc")]
    [InlineData("/var/lib")]
    public void AssessDirectory_RejectsDangerousLinuxPaths(string installPath)
    {
        var assessment = CreateService().AssessDirectory(installPath, CreateEpicItem());

        Assert.Equal(EpicInstallDirectoryStatus.DangerousPath, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void AssessDirectory_RejectsUserHome()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrWhiteSpace(home));

        var assessment = CreateService().AssessDirectory(home, CreateEpicItem());

        Assert.Equal(EpicInstallDirectoryStatus.DangerousPath, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Theory]
    [MemberData(nameof(RetromindRootPaths))]
    public void AssessDirectory_RejectsRetromindRoots(string installPath)
    {
        var assessment = CreateService().AssessDirectory(installPath, CreateEpicItem());

        Assert.Equal(EpicInstallDirectoryStatus.DangerousPath, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void AssessDirectory_AllowsNewAndEmptyDirectories()
    {
        using var temp = new TemporaryDirectory();
        var service = CreateService();
        var item = CreateEpicItem();
        var emptyPath = temp.CreateDirectory("empty");

        var missing = service.AssessDirectory(temp.GetPath("new-game"), item);
        var empty = service.AssessDirectory(emptyPath, item);

        Assert.Equal(EpicInstallDirectoryStatus.NewDirectory, missing.Status);
        Assert.True(missing.IsAllowed);
        Assert.Equal(EpicInstallDirectoryStatus.EmptyDirectory, empty.Status);
        Assert.True(empty.IsAllowed);
    }

    [Fact]
    public void AssessDirectory_RejectsNonEmptyDirectoryWithoutMatchingMarker()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("existing-game");
        File.WriteAllText(Path.Combine(installPath, "unrelated.txt"), "keep me");
        var service = CreateService();

        var assessment = service.AssessDirectory(installPath, CreateEpicItem());

        Assert.Equal(EpicInstallDirectoryStatus.UnownedDirectory, assessment.Status);
        Assert.False(assessment.IsAllowed);
    }

    [Fact]
    public void WriteMarker_AllowsSameItemToResumePartialInstallation()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.GetPath("partial-game");
        var service = CreateService();
        var item = CreateEpicItem();

        service.WriteMarker(installPath, item);
        File.WriteAllText(Path.Combine(installPath, "partial.chunk"), "partial");
        var assessment = service.AssessDirectory(installPath, item);

        Assert.Equal(EpicInstallDirectoryStatus.OwnedDirectory, assessment.Status);
        Assert.True(assessment.IsAllowed);
    }

    [Fact]
    public void WriteMarker_RejectsDirectoryThatChangedAfterAssessment()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("changed-game");
        var service = CreateService();
        var item = CreateEpicItem();
        var initialAssessment = service.AssessDirectory(installPath, item);
        Assert.Equal(EpicInstallDirectoryStatus.EmptyDirectory, initialAssessment.Status);

        File.WriteAllText(Path.Combine(installPath, "foreign-file.txt"), "not managed by Retromind");

        Assert.Throws<InvalidOperationException>(() => service.WriteMarker(installPath, item));
        Assert.False(File.Exists(Path.Combine(installPath, ".retromind-install.json")));
    }

    [Fact]
    public async Task InstallAsync_RechecksDirectoryOwnershipBeforeCallingLegendary()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("changed-before-install");
        var runner = new QueueProcessRunner();
        var service = CreateService(runner);
        var item = CreateEpicItem();
        service.WriteMarker(installPath, item);
        File.Delete(Path.Combine(installPath, ".retromind-install.json"));
        File.WriteAllText(Path.Combine(installPath, "foreign-file.txt"), "not managed by Retromind");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallAsync(item, installPath, outputReceived: null));

        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task UninstallAsync_RemovesLegendaryRegistrationAndOwnedInstallDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = "1.0";
        item.Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = Path.Combine(installPath, "Game.exe") }];
        item.MediaType = MediaType.Emulator;
        item.EmulatorId = "old-emulator";
        item.LauncherPath = "umu-run";
        item.LauncherArgs = "{file}";
        item.WorkingDirectory = installPath;
        item.RunnerVersionId = "proton-test";
        var runner = new LegendaryUninstallBackend(temp, installPath);
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        var result = await service.UninstallAsync(item);

        Assert.False(Directory.Exists(installPath));
        Assert.False(result.PrefixPreserved);
        Assert.Null(result.PreservedInstallDirectory);
        Assert.Equal(StoreProviderIds.Epic, item.CustomFields[CustomFieldKeyHelper.StoreProviderId]);
        Assert.Equal("ExampleGame", item.CustomFields[CustomFieldKeyHelper.StoreGameId]);
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstalledVersion));
        Assert.Empty(item.Files);
        Assert.Equal(MediaType.Command, item.MediaType);
        Assert.Null(item.EmulatorId);
        Assert.Null(item.LauncherPath);
        Assert.Null(item.LauncherArgs);
        Assert.Null(item.WorkingDirectory);
        Assert.Null(item.RunnerVersionId);
        Assert.Equal("ExampleGame", Assert.Single(runner.UninstallAttempts));
        Assert.False(runner.Installed.Any());
        Assert.True(result.BackendComplete);
    }

    [Fact]
    public async Task UninstallAsync_PreservesFilesLeftBehindByLegendary()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        var runner = new LegendaryUninstallBackend(temp, installPath);
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);
        var userFile = Path.Combine(installPath, "custom-mod.dat");
        File.WriteAllText(userFile, "keep me");

        var result = await service.UninstallAsync(item);

        Assert.Equal(installPath, result.PreservedInstallDirectory);
        Assert.True(Directory.Exists(installPath));
        Assert.True(File.Exists(userFile));
        Assert.False(File.Exists(Path.Combine(installPath, ".retromind-install.json")));
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UninstallAsync_DeletesPrefixUnlessItMustBePreserved(
        bool deletePrefix,
        bool expectedPrefixExists)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")),
            ("APPDIR", null));
        var installPath = temp.CreateDirectory("Library", "Games", "Epic", "Example Game");
        var prefixPath = temp.GetPath("Library", "Prefixes", "epic_ExampleGame");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] =
            Path.GetRelativePath(AppPaths.DataRoot, installPath);
        item.PrefixPath = Path.GetRelativePath(AppPaths.LibraryRoot, prefixPath);
        ManagedPrefixFixture.Create(prefixPath, AppPaths.LibraryRoot, item.Id);
        var runner = new LegendaryUninstallBackend(temp, installPath);
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        var result = await service.UninstallAsync(item, deletePrefix,
            preserveReferencedPrefix: _ => Task.FromResult(false));

        Assert.Equal(expectedPrefixExists, Directory.Exists(prefixPath));
        Assert.Equal(expectedPrefixExists, result.PrefixPreserved);
        Assert.Equal(expectedPrefixExists ? Path.GetRelativePath(AppPaths.LibraryRoot, prefixPath) : null, item.PrefixPath);
    }

    [Fact]
    public async Task UninstallAsync_PreservesUnsafePrefixPathAndMetadata()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")),
            ("APPDIR", null));
        var installPath = temp.CreateDirectory("Library", "Games", "Epic", "Example Game");
        var externalPrefixPath = temp.CreateDirectory("external-prefix");
        File.WriteAllText(Path.Combine(externalPrefixPath, "prefix.dat"), "prefix data");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] =
            Path.GetRelativePath(AppPaths.DataRoot, installPath);
        item.PrefixPath = externalPrefixPath;
        var runner = new LegendaryUninstallBackend(temp, installPath);
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        var result = await service.UninstallAsync(item);

        Assert.True(result.PrefixPreserved);
        Assert.True(Directory.Exists(externalPrefixPath));
        Assert.Equal(externalPrefixPath, item.PrefixPath);
    }

    [Fact]
    public async Task UninstallAsync_DeletesNestedPrefixLinkWithoutTouchingExternalTarget()
    {
        using var external = new TemporaryDirectory();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")),
            ("APPDIR", null));
        var installPath = temp.CreateDirectory("Library", "Games", "Epic", "Example Game");
        var prefixPath = temp.GetPath("Library", "Prefixes", "epic_ExampleGame");
        var externalSentinel = external.CreateFile("must-remain.txt", "external prefix data");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] =
            Path.GetRelativePath(AppPaths.DataRoot, installPath);
        item.PrefixPath = Path.GetRelativePath(AppPaths.LibraryRoot, prefixPath);
        ManagedPrefixFixture.Create(prefixPath, AppPaths.LibraryRoot, item.Id);
        Directory.CreateSymbolicLink(Path.Combine(prefixPath, "external-link"), external.RootPath);
        var service = CreateService(new LegendaryUninstallBackend(temp, installPath));
        service.WriteMarker(installPath, item);

        var result = await service.UninstallAsync(item, preserveReferencedPrefix: _ => Task.FromResult(false));

        Assert.False(result.PrefixPreserved);
        Assert.False(Directory.Exists(prefixPath));
        Assert.True(File.Exists(externalSentinel));
        Assert.Null(item.PrefixPath);
    }

    [Fact]
    public async Task UninstallAsync_PreservesPrefixBehindSymbolicLinkAncestor()
    {
        using var external = new TemporaryDirectory();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")),
            ("APPDIR", null));
        var installPath = temp.CreateDirectory("Library", "Games", "Epic", "Example Game");
        var externalPrefix = external.CreateDirectory("prefix");
        var externalSentinel = external.CreateFile("prefix/must-remain.txt", "external prefix data");
        var prefixLink = Path.Combine(AppPaths.LibraryRoot, "prefix-link");
        Directory.CreateSymbolicLink(prefixLink, external.RootPath);
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] =
            Path.GetRelativePath(AppPaths.DataRoot, installPath);
        item.PrefixPath = Path.Combine("prefix-link", "prefix");
        var service = CreateService(new LegendaryUninstallBackend(temp, installPath));
        service.WriteMarker(installPath, item);

        var result = await service.UninstallAsync(item);

        Assert.True(result.PrefixPreserved);
        Assert.True(Directory.Exists(externalPrefix));
        Assert.True(File.Exists(externalSentinel));
        Assert.Equal(Path.Combine("prefix-link", "prefix"), item.PrefixPath);
    }

    [Fact]
    public async Task UninstallAsync_RejectsPrefixWhoseAncestorChangedAfterValidation()
    {
        using var external = new TemporaryDirectory();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")),
            ("APPDIR", null));
        var installPath = temp.CreateDirectory("Library", "Games", "Epic", "Example Game");
        var prefixParent = temp.CreateDirectory("Library", "Prefixes");
        var prefixPath = temp.GetPath("Library", "Prefixes", "epic_ExampleGame");
        var externalPrefix = external.CreateDirectory("epic_ExampleGame");
        var externalSentinel = external.CreateFile(
            "epic_ExampleGame/must-remain.txt",
            "external prefix data");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] =
            Path.GetRelativePath(AppPaths.DataRoot, installPath);
        item.PrefixPath = Path.GetRelativePath(AppPaths.LibraryRoot, prefixPath);
        ManagedPrefixFixture.Create(prefixPath, AppPaths.LibraryRoot, item.Id);
        var changed = false;
        var runner = new LegendaryUninstallBackend(temp, installPath);
        runner.CommandReceived = _ =>
        {
            if (changed)
                return;

            changed = true;
            Directory.Delete(prefixPath, recursive: true);
            Directory.Delete(prefixParent, recursive: false);
            Directory.CreateSymbolicLink(prefixParent, external.RootPath);
        };
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        var result = await service.UninstallAsync(item, preserveReferencedPrefix: _ => Task.FromResult(false));

        Assert.True(result.CleanupFailed);
        Assert.True(result.PrefixPreserved);
        Assert.False(item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallPath));
        Assert.True(Directory.Exists(externalPrefix));
        Assert.True(File.Exists(externalSentinel));
        Assert.NotNull(item.PrefixPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstallDlcAsync_UsesOnlyTheRegisteredOwnedMainGameDirectory(bool correctBasePath)
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        var installedDlcJson = $$"""
            [
              {
                "app_name": "ExampleDlc",
                "title": "Example DLC",
                "install_path": {{System.Text.Json.JsonSerializer.Serialize(installPath)}},
                "executable": "",
                "version": "2.0",
                "platform": "Windows",
                "install_size": 2048,
                "is_dlc": true
              }
            ]
            """;
        var basePath = correctBasePath ? installPath : temp.CreateDirectory("different-game");
        var baseRegistration = $$"""
            [{"app_name":"ExampleGame","install_path":{{System.Text.Json.JsonSerializer.Serialize(basePath)}},
              "version":"1.0","platform":"Windows","is_dlc":false}]
            """;
        var runner = new QueueProcessRunner(
            new LegendaryCliResult(0, CreateDlcCatalogJson(), string.Empty),
            new LegendaryCliResult(0, "[]", string.Empty),
            new LegendaryCliResult(0, baseRegistration, string.Empty),
            new LegendaryCliResult(0, string.Empty, string.Empty),
            new LegendaryCliResult(0, installedDlcJson, string.Empty));
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        if (!correctBasePath)
        {
            await Assert.ThrowsAsync<LegendaryCliException>(() => service.InstallDlcAsync(item, "ExampleDlc"));
            Assert.DoesNotContain(runner.Commands, command => command.Arguments.Contains("install"));
            return;
        }

        var installed = await service.InstallDlcAsync(item, "ExampleDlc");

        Assert.Equal("ExampleDlc", installed.AppName);
        Assert.Equal(installPath, installed.InstallPath);
        Assert.True(Directory.Exists(installPath));
        Assert.Collection(
            runner.Commands,
            command => Assert.Equal(["list", "--json"], command.Arguments),
            command => Assert.Equal(["list-installed", "--json"], command.Arguments),
            command => Assert.Equal(["list-installed", "--json"], command.Arguments),
            command =>
            {
                Assert.True(command.UseExactAppConfiguration);
                Assert.Equal(
                [
                    "--yes", "install", "ExampleDlc",
                    "--base-path", temp.RootPath,
                    "--game-folder", "installed-game",
                    "--platform", "Windows",
                    "--skip-sdl", "--skip-dlcs"
                ],
                command.Arguments);
            },
            command => Assert.Equal(["list-installed", "--json"], command.Arguments));
    }

    [Fact]
    public async Task UninstallDlcAsync_PreservesTheSharedMainGameDirectory()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        var runner = new LegendaryUninstallBackend(temp, installPath, withDlc: true);
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);
        var gameFile = Path.Combine(installPath, "main-game.dat");
        File.WriteAllText(gameFile, "keep main game");

        var result = await service.UninstallDlcAsync(item, "ExampleDlc");

        Assert.True(result.BackendComplete);
        Assert.True(File.Exists(gameFile));
        Assert.Equal("ExampleDlc", Assert.Single(runner.UninstallAttempts));
        Assert.Equal("ExampleGame", Assert.Single(runner.Installed));
    }

    [Fact]
    public async Task DlcOperations_RejectTheMainGameAppName()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        var runner = new QueueProcessRunner();
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => service.UninstallDlcAsync(item, "ExampleGame"));

        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task DlcOperations_RejectAnAppThatDoesNotBelongToTheMainGame()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        var runner = new QueueProcessRunner(
            new LegendaryCliResult(0, CreateDlcCatalogJson(), string.Empty),
            new LegendaryCliResult(0, "[]", string.Empty));
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.InstallDlcAsync(item, "DifferentGame"));

        Assert.Contains("is not a DLC", exception.Message, StringComparison.Ordinal);
        Assert.Collection(
            runner.Commands,
            command => Assert.Equal(["list", "--json"], command.Arguments),
            command => Assert.Equal(["list-installed", "--json"], command.Arguments));
    }

    [Fact]
    public async Task UninstallAsync_UnregistersLocalDlcsBeforeTheMainGameWithoutAnOnlineCatalog()
    {
        using var temp = new TemporaryDirectory();
        var installPath = temp.CreateDirectory("installed-game");
        var item = CreateEpicItem();
        item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = installPath;
        var runner = new LegendaryUninstallBackend(temp, installPath, withDlc: true);
        var service = CreateService(runner);
        service.WriteMarker(installPath, item);
        temp.CreateFile("installed-game/managed-game.dat");
        temp.CreateFile("installed-game/managed-dlc.dat");

        var result = await service.UninstallAsync(item);

        Assert.True(result.BackendComplete);
        Assert.Equal(new[] { "ExampleDlc", "ExampleGame" }, runner.UninstallAttempts);
        Assert.Equal(1, result.RemovedDlcCount);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments[0] == "list");
        Assert.False(Directory.Exists(installPath));
    }

    private static string CreateDlcCatalogJson() => """
        [
          {
            "app_name": "ExampleGame",
            "app_title": "Example Game",
            "asset_infos": { "Windows": { "build_version": "1.0" } },
            "dlcs": [
              {
                "app_name": "ExampleDlc",
                "app_title": "Example DLC",
                "metadata": { "mainGameItem": { "releaseInfo": [{ "appId": "ExampleGame" }] } },
                "asset_infos": { "Windows": { "build_version": "2.0" } }
              }
            ]
          }
        ]
        """;

    public static TheoryData<string> RetromindRootPaths => new()
    {
        AppPaths.DataRoot,
        AppPaths.LibraryRoot
    };

    private static EpicInstallService CreateService() =>
        new(new LegendaryCliClient(new UnusedProcessRunner()), new RecordingErrorService());

    private static EpicInstallService CreateService(ILegendaryCliProcessRunner runner) =>
        new(new LegendaryCliClient(runner), new RecordingErrorService());

    private static MediaItem CreateEpicItem() => new("Example Game")
    {
        CustomFields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Epic,
            [CustomFieldKeyHelper.StoreGameId] = "ExampleGame"
        }
    };

    private sealed class UnusedProcessRunner : ILegendaryCliProcessRunner
    {
        public Task<LegendaryCliResult> RunAsync(
            LegendaryCliCommand command,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("No Legendary command expected.");
    }

    private sealed class QueueProcessRunner(params LegendaryCliResult[] results) : ILegendaryCliProcessRunner
    {
        private readonly Queue<LegendaryCliResult> _results = new(results);

        internal List<LegendaryCliCommand> Commands { get; } = [];
        internal Action<LegendaryCliCommand>? CommandReceived { get; set; }

        public Task<LegendaryCliResult> RunAsync(
            LegendaryCliCommand command,
            CancellationToken ct = default)
        {
            Commands.Add(command);
            CommandReceived?.Invoke(command);
            return Task.FromResult(_results.Dequeue());
        }
    }
}
