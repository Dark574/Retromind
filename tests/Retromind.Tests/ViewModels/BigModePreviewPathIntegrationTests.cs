using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;

namespace Retromind.Tests.ViewModels;

public sealed class BigModePreviewPathIntegrationTests(ITestOutputHelper output)
{
    private const string Category = "Library/category.mp4";
    private const string Own = "Library/own.mp4";
    private const string Game = "Library/game.rom";
    private const string Sibling = "Library/game.mkv";

    private static MediaAsset Video(string path) => new() { Type = AssetType.Video, RelativePath = path };
    private static MediaFileRef Launch(string path) => new() { Kind = MediaFileKind.LibraryRelative, Path = path };
    private static string? Resolve(BigModeNavigationFixture f) => f.Vm.ResolvePreviewVideoPath();

    private static MediaNode Library() => new("Arcade")
    {
        VideoFallbackEnabled = true, Assets = [Video(Category)],
        Items = [new MediaItem("One") { Assets = [Video(Own)] }, new MediaItem("Two")]
    };

    [Theory]
    [InlineData("category-appears")]
    [InlineData("category-removed")]
    [InlineData("item-appears")]
    [InlineData("item-removed")]
    [InlineData("sibling-removed")]
    [InlineData("higher-priority-item")]
    [InlineData("higher-priority-sibling")]
    [InlineData("launch-removed")]
    [InlineData("same-path-replacement")]
    public Task FileChangesAreRecheckedWhenPlaybackSettles(string change) =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var root = Library();
            var category = temp.GetPath(Category);
            var own = temp.GetPath(Own);
            var sibling = temp.GetPath(Sibling);
            if (change != "category-appears") temp.CreateFile(Category);
            if (change is "item-removed" or "same-path-replacement") temp.CreateFile(Own);
            if (change.Contains("sibling") || change is "higher-priority-item" or "launch-removed")
            {
                root.Items[0].Files = [Launch(Game)];
                temp.CreateFile(Game);
                temp.CreateFile(Sibling);
            }
            using var f = new BigModeNavigationFixture([root]);
            var probes = new List<string>();
            f.Vm.PreviewFileExistsOverride = path => { probes.Add(path); return File.Exists(path); };
            f.Vm.CanShowVideo = true;
            f.Vm.InvalidatePreviewCaches();
            f.Session.ActivateSelected();
            var initial = Resolve(f);
            Assert.Equal(change switch
            {
                "category-appears" => null,
                "category-removed" or "item-appears" => category,
                "item-removed" or "same-path-replacement" => own,
                _ => sibling
            }, initial);
            probes.Clear();
            switch (change)
            {
                case "category-appears": temp.CreateFile(Category); break;
                case "category-removed": File.Delete(category); break;
                case "item-removed": File.Delete(own); break;
                case "sibling-removed": File.Delete(sibling); break;
                case "launch-removed": File.Delete(temp.GetPath(Game)); break;
                case "higher-priority-sibling": temp.CreateFile("Library/game.mp4"); break;
                case "same-path-replacement": File.Move(temp.CreateFile("Library/new.mp4", "new"), own, true); break;
                default: temp.CreateFile(Own); break;
            }
            Assert.Equal(initial, Resolve(f));
            f.Vm.GetPreviewPresentationState();
            Assert.Empty(probes);
            f.Call("OnPreviewDebounceTimerTick", null, EventArgs.Empty);
            var settled = Resolve(f);
            var checkedAtSettle = probes.ToArray();
            f.Session.TrySelect(1);
            f.Session.TrySelect(0);
            var revisit = Resolve(f);
            f.Call("OnPreviewDebounceTimerTick", null, EventArgs.Empty);
            var afterReturn = Resolve(f);
            f.Vm.InvalidatePreviewCaches();
            var refreshed = Resolve(f);
            var expected = change switch
            {
                "category-removed" => null,
                "item-appears" or "higher-priority-item" or "same-path-replacement" => own,
                "higher-priority-sibling" => temp.GetPath("Library/game.mp4"),
                _ => category
            };
            output.WriteLine($"change={change} initial={Path.GetFileName(initial)} settled={Path.GetFileName(settled)} " +
                $"revisit={Path.GetFileName(revisit)} final={Path.GetFileName(afterReturn)} explicit={Path.GetFileName(refreshed)} " +
                $"probes={string.Join(",", checkedAtSettle.Select(Path.GetFileName))}");
            Assert.Equal(expected, refreshed);
            Assert.Equal(expected, settled);
            Assert.Equal(expected, afterReturn);
            if (change == "same-path-replacement") Assert.Contains(own, checkedAtSettle);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MissingCategoryDoesNotSurviveNavigationOrScrollRelease(bool scrolling) =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var root = Library();
            using var f = new BigModeNavigationFixture([root]);
            f.Vm.CanShowVideo = true;
            f.Session.ActivateSelected();
            Assert.Null(Resolve(f));
            if (scrolling) f.Vm.NotifyKeyboardScrollStart();
            else f.Session.TrySelect(1);
            var expected = temp.CreateFile(Category);
            Assert.Null(Resolve(f));
            if (scrolling) f.Vm.NotifyKeyboardScrollEnd();
            else f.Session.TrySelect(0);
            Assert.Equal(expected, Resolve(f));
        });

    [Fact]
    public Task ReleasingScrollRechecksAPreviouslyFoundVideo() =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var category = temp.CreateFile(Category);
            var own = temp.CreateFile(Own);
            using var f = new BigModeNavigationFixture([Library()]);
            f.Vm.CanShowVideo = true;
            f.Session.ActivateSelected();
            Assert.Equal(own, Resolve(f));
            f.Vm.NotifyKeyboardScrollStart();
            File.Delete(own);
            Assert.Equal(own, Resolve(f));
            f.Vm.NotifyKeyboardScrollEnd();
            Assert.Equal(category, Resolve(f));
        });

    [Theory]
    [InlineData("media", "own.mp4")]
    [InlineData("video", "game.MP4")]
    [InlineData("sibling", "game.mkv")]
    [InlineData("fallback", "category.mp4")]
    [InlineData("none", null)]
    public Task SourceOrderAndProbeSequence(string source, string? expected) =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var root = Library();
            var primary = source == "video" ? "Library/game.MP4" : Game;
            root.Items[0].Files = [Launch(primary)];
            root.VideoFallbackEnabled = source != "none";
            using var f = new BigModeNavigationFixture([root]);
            var probes = new List<string>();
            f.Vm.PreviewFileExistsOverride = path =>
            {
                probes.Add(Path.GetFileName(path));
                return Path.GetFileName(path) == expected || path == temp.GetPath(primary);
            };
            f.Vm.InvalidatePreviewCaches();
            f.Session.ActivateSelected();
            Assert.Equal(expected, Path.GetFileName(Resolve(f)));
            var first = probes.ToArray();
            Assert.Equal(expected, Path.GetFileName(Resolve(f)));
            Assert.Equal(first, probes);
            Assert.Equal(source switch
            {
                "media" => 1,
                "video" => 2,
                "sibling" => 4,
                "fallback" => 12,
                _ => 11
            }, probes.Count);
            output.WriteLine($"source={source} path={expected} probes={string.Join(",", probes)}");
            Assert.Equal(primary, root.Items[0].Files[0].Path);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ClearDropsBothCachesAndOptionallyStopsThePlayer(bool stop) =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var root = Library();
            var own = temp.CreateFile(Own);
            var category = temp.CreateFile(Category);
            using var f = new BigModeNavigationFixture([root]);
            f.Session.ActivateSelected();
            Assert.Equal(own, Resolve(f));
            f.Session.TrySelect(1);
            Assert.Equal(category, Resolve(f));
            f.SeedPreview(category);
            File.Delete(own);
            File.Delete(category);
            f.Vm.InvalidatePreviewCaches(stop);
            Assert.Equal(!stop, f.Vm.MainVideoIsPlaying);
            Assert.Equal(!stop, f.Vm.IsVideoVisible);
            Assert.Null(Resolve(f));
            f.Session.TrySelect(0);
            Assert.Null(Resolve(f));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NotifiedChangesRespectTheSelectedAndPreviouslyVisitedOwner(bool away) =>
        AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var root = Library();
            var first = root.Items[0];
            var own = temp.CreateFile(Own);
            var category = temp.CreateFile(Category);
            var changed = temp.CreateFile("Library/changed.mp4");
            var sibling = temp.CreateFile(Sibling);
            temp.CreateFile(Game);
            using var f = new BigModeNavigationFixture([root, new MediaNode("Other")]);
            f.Session.ActivateSelected();
            Assert.Equal(own, Resolve(f));
            void Edit(Action edit, string? expected)
            {
                if (away) f.Session.TrySelect(1);
                edit();
                dispatcher.RunJobs();
                if (away) f.Session.TrySelect(0);
                Assert.Equal(expected, Resolve(f));
            }
            Edit(() => first.Assets = [Video("Library/changed.mp4")], changed);
            Edit(() => first.Assets = [], category);
            Edit(() => first.Files = [Launch(Game)], sibling);
            Edit(() => first.Files = [], category);
            Edit(() => root.VideoFallbackEnabled = false, null);
            Edit(() => root.VideoFallbackEnabled = true, category);
            Edit(() => root.Assets = [Video(Own)], own);
            if (away)
            {
                f.Session.Back();
                Assert.Equal(own, Resolve(f));
                f.Session.TrySelect(1);
                root.Assets = [Video(Category)];
                dispatcher.RunJobs();
                f.Session.TrySelect(0);
                Assert.Equal(category, Resolve(f));
            }
        });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task StartupScanDeterminesTheActualItemAndFallbackAssignments(bool shared, bool fallback) =>
        AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var scanner = new FileManagementService(temp.CreateDirectory("Library"), new RecordingErrorService());
            const string managed = "Library/Arcade/Video/Borealis__87654321_Video_01.mp4";
            var category = temp.CreateFile(Category, "440");
            var expected = shared ? category : temp.CreateFile(managed, "440");
            var b = new MediaItem("Borealis") { Id = "87654321-0000-4000-8000-000000000002",
                Assets = [Video(shared ? Category : managed)] };
            var node = new MediaNode("Arcade") { VideoFallbackEnabled = fallback,
                Assets = [Video(Category)], Items = [b, new MediaItem("Atlas")] };
            ObservableCollection<MediaNode> roots = [node];
            using var f = new BigModeNavigationFixture(roots);
            f.Session.ActivateSelected();
            Assert.Equal(expected, Resolve(f));
            var snapshot = StartupAssetScanSnapshot.Capture(roots, node, default)!;
            var rows = scanner.ScanItemsAssets(snapshot.Items, item => item.Prefix, snapshot.NodePath);
            snapshot.ApplyBatch(roots, rows, 0, default);
            dispatcher.RunJobs();
            Assert.Equal(shared ? null : managed, b.GetPrimaryAssetPath(AssetType.Video));
            Assert.Equal(Category, node.GetPrimaryAssetPath(AssetType.Video));
            Assert.Equal(shared && !fallback ? null : expected, Resolve(f));
            f.Session.TrySelect(1);
            Assert.Equal(fallback ? category : null, Resolve(f));
            f.Session.TrySelect(0);
            Assert.Equal(shared && !fallback ? null : expected, Resolve(f));
        });

    [Fact]
    public async Task HomeAndSearchKeepTheItemsSourceInsteadOfTheOpenCategory()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var owner = Library();
            owner.Items[1].IsFavorite = true;
            var other = new MediaNode("Other")
            {
                VideoFallbackEnabled = true, Assets = [Video(Own)], Items = [new MediaItem("Elsewhere")]
            };
            var sourceVideo = temp.CreateFile(Category);
            var otherVideo = temp.CreateFile(Own);
            using var f = new BigModeNavigationFixture([other, owner], home: true,
                settings: new AppSettings { EnableBigModeHomeScreen = true });
            f.Vm.CanShowVideo = true;
            Assert.Equal(otherVideo, Resolve(f));
            f.Session.ActivateSelected();
            Assert.Equal(otherVideo, Resolve(f));

            await f.CallAsync("ToggleHomeAsync");
            var entry = f.Vm.HomeSections.SelectMany(s => s.Entries).First(e => ReferenceEquals(e.Item, owner.Items[1]));
            var section = f.Vm.HomeSections.First(s => s.Entries.Contains(entry));
            section.SelectedEntry = entry;
            Assert.Same(owner, f.Vm.SelectedHomeEntry!.SourceNode);
            Assert.Equal(sourceVideo, Resolve(f));
            await f.CallAsync("ToggleHomeAsync");
            Assert.Equal(otherVideo, Resolve(f));

            var probes = 0;
            f.Vm.PreviewFileExistsOverride = path => { probes++; return File.Exists(path); };
            f.Vm.OpenSearch();
            var search = f.Vm.Search!;
            if (search.CurrentCategoryOnly) search.ToggleScope();
            search.SearchText = "Two";
            await search.PendingSearch;
            Assert.Single(search.Results);
            Assert.Equal(0, probes);
            Assert.Equal(otherVideo, Resolve(f));
            Assert.True(await f.Vm.ActivateSearchResultAsync(launch: false));
            Assert.Same(owner.Items[1], f.Vm.SelectedItem);
            Assert.Same(owner, f.Vm.ThemeContextNode);
            Assert.Equal(sourceVideo, Resolve(f));
        });
    }
}
