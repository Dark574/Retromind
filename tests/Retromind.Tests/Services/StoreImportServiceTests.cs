using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services;

public sealed class StoreImportServiceTests
{
    [Fact]
    public async Task SteamImport_ContinuesWhenADiscoveredLibraryDisappears()
    {
        using var temp = new TemporaryDirectory();
        var first = temp.CreateDirectory("first", "steamapps");
        var second = temp.CreateDirectory("second", "steamapps");
        WriteManifest(temp, "second", 78902, 78902, 4, title: "Second library game");
        var service = new StoreImportService(new AppSettings { SteamLibraryPaths = ["invalid\0path", second] });
        var discovered = new DiscoveredLibraries(path =>
        {
            if (path == first)
                Directory.Move(first, temp.GetPath("unmounted-steamapps"));
        });

        var items = await service.ImportSteamGamesAsync(first, discovered);

        Assert.Equal(first, discovered[0]);
        Assert.Contains(second, discovered);
        Assert.False(Directory.Exists(first));
        Assert.Single(items, item => item.Title == "Second library game");
    }

    [Fact]
    public async Task SteamImport_PersistsStoreIdentity()
    {
        using var temp = new TemporaryDirectory();
        var steamAppsPath = temp.CreateDirectory("library", "steamapps");
        WriteManifest(temp, "library", 123, 123, 4);
        var service = new StoreImportService(new AppSettings());

        var item = Assert.Single(
            await service.ImportSteamGamesAsync(steamAppsPath),
            candidate => candidate.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreGameId) == "123");

        Assert.Equal("steam", item.CustomFields[CustomFieldKeyHelper.StoreProviderId]);
        Assert.Equal("123", item.CustomFields[CustomFieldKeyHelper.StoreGameId]);
    }

    [Theory]
    [InlineData(4, true, true)]
    [InlineData(4 | 2 | 256, true, true)]
    [InlineData(4 | 1048576, true, true)]
    [InlineData(1, true, false)]
    [InlineData(2 | 1024, true, false)]
    [InlineData(4 | 1, true, false)]
    [InlineData(4 | 32, true, false)]
    [InlineData(4 | 128, true, false)]
    [InlineData(4 | 2048, true, false)]
    [InlineData(4, false, false)]
    public async Task SteamImport_RequiresAnInstalledStateAndPresentDirectory(
        uint flags, bool createFolder, bool expected)
    {
        using var temp = new TemporaryDirectory();
        var first = temp.CreateDirectory("first", "steamapps");
        WriteManifest(temp, "first", 4190000001, 4190000001, flags, createFolder);

        var items = await new StoreImportService(new AppSettings()).ImportSteamGamesAsync(first);

        Assert.Equal(expected, items.Any(item => item.LauncherArgs == "steam://rungameid/4190000001"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SteamImport_LaterValidLibraryWinsAndExistingMetadataSurvives(
        bool legacyLibraryList, bool truncatedManifest)
    {
        using var temp = new TemporaryDirectory();
        const uint gameId = 4190000002;
        var first = temp.CreateDirectory("first", "steamapps");
        var second = temp.CreateDirectory("second library", "steamapps");
        var secondRoot = Path.GetDirectoryName(second);
        var library = legacyLibraryList ? $"\"{secondRoot}\"" : $$""" { "path" "{{secondRoot}}" "apps" { "4190000002" "1" } } """;
        temp.CreateFile("first/steamapps/libraryfolders.vdf",
            $$""" "libraryfolders" { "1" {{library}} "2" "{{temp.GetPath("disconnected")}}" } """);
        WriteManifest(temp, "first", gameId, gameId + 1, 4, title: "Contradictory manifest");
        WriteManifest(temp, "first", gameId + 2, gameId + 2, 1024, title: "Partial download");
        WriteManifest(temp, "second library", gameId, gameId, 4 | 2, title: "Valid \"edition\"");
        if (truncatedManifest)
            temp.CreateFile($"first/steamapps/appmanifest_{gameId}.acf", "\"AppState\" { \"appid\" \"4190000002\"");
        var discover = new List<string>();
        var service = new StoreImportService(new AppSettings());
        var imported = await service.ImportSteamGamesAsync(first, discover);
        var valid = Assert.Single(imported, item => item.LauncherArgs == $"steam://rungameid/{gameId}");
        Assert.Equal("Valid \"edition\"", valid.Title);
        Assert.DoesNotContain(imported, item => item.Title is "Contradictory manifest" or "Partial download");
        Assert.Contains(second, discover);

        if (OperatingSystem.IsLinux())
        {
            var capture = temp.CreateFile("steam fixture",
                """
                #!/bin/sh
                [ "$#" -eq 1 ] && [ "$1" = steam://rungameid/4190000002 ] || exit 73
                printf '%s\n' "$@" > "$(dirname "$0")/steam-arguments.log"
                """);
            File.SetUnixFileMode(capture, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            valid.Files[0].Path = capture;
            var launcher = new LauncherService(temp.RootPath, new AppSettings(), new LaunchLogService(temp.CreateDirectory("logs")));
            var launched = await launcher.LaunchAsync(valid, recordStatistics: false);
            Assert.Equal(LaunchOutcome.Started, launched.Outcome);
            Assert.Equal("steam://rungameid/4190000002", Assert.Single(File.ReadAllLines(temp.GetPath("steam-arguments.log"))));
        }

        valid.Title = "My Steam name";
        valid.Description = "My notes";
        valid.Assets.Add(new MediaAsset { Type = AssetType.Cover, RelativePath = "cover.png" });
        var next = await service.ImportSteamGamesAsync(first);
        Assert.Empty(MainWindowViewModel.GetNewSteamImportItems(
            next.Where(item => item.LauncherArgs == $"steam://rungameid/{gameId}"), [valid]));
        Assert.Equal("My Steam name", valid.Title);
        Assert.Equal("My notes", valid.Description);
        Assert.Equal("cover.png", Assert.Single(valid.Assets).RelativePath);

        WriteManifest(temp, "first", gameId, gameId, 4, title: "First valid copy");
        var duplicate = await service.ImportSteamGamesAsync(first);
        Assert.Equal("First valid copy", Assert.Single(duplicate, item => item.LauncherArgs == $"steam://rungameid/{gameId}").Title);
    }

    private static void WriteManifest(TemporaryDirectory temp, string library, uint fileId, uint appId, uint flags,
        bool createFolder = true, string title = "Fixture")
    {
        if (createFolder)
            temp.CreateDirectory(library, "steamapps", "common", fileId.ToString());
        temp.CreateFile($"{library}/steamapps/appmanifest_{fileId}.acf",
            $$"""
            // Steam KeyValues
            "AppState" {
              "UserConfig" { "appid" "999" "installdir" "ignored" }
              "appid" "{{appId}}" "name" "{{title.Replace("\"", "\\\"")}}"
              "StateFlags" "{{flags}}" "installdir" "{{fileId}}"
            }
            """);
    }

    private sealed class DiscoveredLibraries(Action<string> onDiscovered) : Collection<string>
    {
        protected override void InsertItem(int index, string item)
        {
            base.InsertItem(index, item);
            onDiscovered(item);
        }
    }
}
