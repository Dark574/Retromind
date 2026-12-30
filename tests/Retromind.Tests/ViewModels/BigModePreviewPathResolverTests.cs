using Retromind.Models;
using Retromind.Services.BigMode;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.ViewModels;

public sealed class BigModePreviewPathResolverTests : IDisposable
{
    private readonly TemporaryDirectory _root = new();
    private readonly EnvironmentVariableScope _environment;
    private readonly List<string> _probes = [];
    private readonly BigModePreviewPathResolver _paths = new();

    public BigModePreviewPathResolverTests()
    {
        _environment = new EnvironmentVariableScope(("APPIMAGE", _root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        _paths.FileExistsOverride = path => { _probes.Add(path); return File.Exists(path); };
    }

    private static MediaAsset Video(string path) => new() { Type = AssetType.Video, RelativePath = path };
    private static MediaNode Owner(string path) => new("Category") { Assets = [Video(path)], VideoFallbackEnabled = true };

    [Fact]
    public void FallbackBelongsToTheSourceAndNeverToTheMediaCache()
    {
        var item = new MediaItem("Shared");
        var one = Owner("Library/one.mp4");
        var two = Owner("Library/two.mp4");
        var a = _root.CreateFile("Library/one.mp4");
        var b = _root.CreateFile("Library/two.mp4");
        Assert.Equal(a, _paths.Resolve(item, one, true));
        Assert.Equal(b, _paths.Resolve(item, two, true));
        Assert.Null(_paths.Resolve(item, null, true));
        Assert.Equal(a, _paths.Resolve(item, one, true));
        Assert.Equal([a, b], _probes);
        one.VideoFallbackEnabled = false;
        _paths.InvalidateSelection();
        Assert.Null(_paths.Resolve(item, one, true));
        Assert.Equal(a, _paths.Resolve(null, one, false));
        Assert.Null(_paths.Resolve(null, one, true));
    }

    [Fact]
    public void MissingItemAndFallbackAreSharedOnlyWithinThisSelection()
    {
        var item = new MediaItem("Item") { Assets = [Video("Library/missing.mp4")] };
        var owner = Owner("Library/node.mp4");
        var fallback = _root.CreateFile("Library/node.mp4");
        Assert.Equal(fallback, _paths.Resolve(item, owner, true));
        var own = _root.CreateFile("Library/missing.mp4");
        Assert.Equal(fallback, _paths.Resolve(item, owner, true));
        Assert.Equal([own, fallback], _probes);
        _paths.InvalidateSelection();
        Assert.Equal(own, _paths.Resolve(item, owner, true));
        Assert.Equal([own, fallback, own], _probes);
    }

    [Fact]
    public void VideoLaunchIsLocalAndNotAStoredAsset()
    {
        using var external = new TemporaryDirectory();
        var video = external.CreateFile("game.MkV");
        var item = new MediaItem("Item") { Files = [new() { Kind = MediaFileKind.Absolute, Path = video }] };
        Assert.Equal(video, _paths.Resolve(item, null, true));
        _paths.InvalidateSelection();
        Assert.Equal(video, _paths.Resolve(item, null, true));
        Assert.Equal([video, video], _probes);
        Assert.Empty(item.Assets);
        Assert.Equal(video, item.Files[0].Path);
    }

    [Fact]
    public void InvalidPortablePathsAndNonLocalLaunchDoNotReachFileProbe()
    {
        var item = new MediaItem("Item") { Assets = [Video("../outside.mp4")],
            Files = [new() { Kind = MediaFileKind.LibraryRelative, Path = "../outside.rom" }] };
        var node = Owner("../outside.mkv");
        Assert.Null(_paths.Resolve(item, node, true));
        item.Files = [new() { Kind = MediaFileKind.Absolute, Path = "https://example.invalid/video.mp4" }];
        Assert.Null(_paths.Resolve(item, null, true));
        Assert.Empty(_probes);
    }

    [Fact]
    public void NeighborsAreProbedInOrderOnlyForAnExistingPrimary()
    {
        var item = new MediaItem("Game") { Files = [new() { Kind = MediaFileKind.LibraryRelative, Path = "Library/game.iso" }] };
        var video = _root.CreateFile("Library/game.mpeg");
        var primary = _root.GetPath("Library/game.iso");
        Assert.Null(_paths.Resolve(item, null, true));
        Assert.Equal([primary], _probes);
        _probes.Clear();
        _root.CreateFile("Library/game.iso");
        _paths.InvalidateSelection();
        Assert.Equal(video, _paths.Resolve(item, null, true));
        Assert.Equal(new[] { ".iso", ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".mpg", ".mpeg" },
            _probes.Select(Path.GetExtension));
        Assert.Equal("Library/game.iso", item.Files[0].Path);
    }

    [Theory]
    [InlineData(true, 10000)]
    [InlineData(false, 2000)]
    public void PositiveCacheClearsOnTheNextMissBeyondItsSoftLimit(bool media, int limit)
    {
        const string relative = "Library/video.mp4";
        var file = _root.CreateFile(relative);
        var item = new MediaItem("First") { Assets = [Video(relative)] };
        var node = Owner(relative);
        string? First() => media ? _paths.Resolve(item, null, true) : _paths.Resolve(null, node, false);
        string? Another() => media
            ? _paths.Resolve(new MediaItem("Other") { Assets = [Video(relative)] }, null, true)
            : _paths.Resolve(null, Owner(relative), false);

        Assert.Equal(file, First());
        for (var i = 0; i < limit; i++) Assert.Equal(file, Another());
        Assert.Equal(file, First());
        Assert.Equal(limit + 1, _probes.Count);
        Assert.Equal(file, Another());
        Assert.Equal(file, First());
        Assert.Equal(limit + 3, _probes.Count);
    }

    [Fact]
    public void InvalidatingOneOwnerPreservesOtherVisitedEntries()
    {
        var a = Owner("Library/a.mp4");
        var b = Owner("Library/b.mp4");
        var one = _root.CreateFile("Library/a.mp4");
        var two = _root.CreateFile("Library/b.mp4");
        var item = new MediaItem("Game") { Assets = [Video("Library/a.mp4")] };
        Assert.Equal(one, _paths.Resolve(item, b, true));
        Assert.Equal(one, _paths.Resolve(null, a, false));
        Assert.Equal(two, _paths.Resolve(null, b, false));
        _paths.Invalidate(a);
        _paths.InvalidateSelection();
        _probes.Clear();
        Assert.Equal(one, _paths.Resolve(item, b, true));
        Assert.Equal(two, _paths.Resolve(null, b, false));
        Assert.Empty(_probes);
        Assert.Equal(one, _paths.Resolve(null, a, false));
        Assert.Equal([one], _probes);
        _paths.Invalidate(item);
        Assert.Equal(one, _paths.Resolve(item, a, true));
        Assert.Equal([one, one], _probes);
    }

    [Fact]
    public void RefreshRechecksOnlyTheSelectedSourcesAndEvictsRemovedPaths()
    {
        var item = new MediaItem("Game") { Assets = [Video("Library/item.mp4")] };
        var owner = Owner("Library/category.mp4");
        var other = Owner("Library/other.mp4");
        var own = _root.CreateFile("Library/item.mp4");
        var category = _root.CreateFile("Library/category.mp4");
        var unrelated = _root.CreateFile("Library/other.mp4");
        Assert.Equal(unrelated, _paths.Resolve(null, other, false));
        Assert.Equal(category, _paths.Resolve(null, owner, false));
        Assert.Equal(own, _paths.Resolve(item, owner, true));
        _probes.Clear();

        File.Delete(own);
        File.Delete(category);
        Assert.Equal(own, _paths.Resolve(item, owner, true));
        Assert.Null(_paths.Resolve(item, owner, true, refresh: true));
        Assert.Null(_paths.Resolve(item, owner, true));
        Assert.Equal(unrelated, _paths.Resolve(null, other, false));
        Assert.Equal([own, category], _probes);
        _root.CreateFile("Library/category.mp4");
        Assert.Equal(category, _paths.Resolve(item, owner, true));
        Assert.Equal([own, category, own, category], _probes);
        owner.Assets.Clear();
        _paths.Invalidate(owner);
        Assert.Null(_paths.Resolve(item, owner, true));
        item.Assets = [Video("Library/other.mp4")];
        _paths.Invalidate(item);
        Assert.Equal(unrelated, _paths.Resolve(item, owner, true));
        _paths.ClearPaths();
        File.Delete(unrelated);
        Assert.Null(_paths.Resolve(item, owner, true));
    }

    public void Dispose()
    {
        _environment.Dispose();
        _root.Dispose();
    }
}
