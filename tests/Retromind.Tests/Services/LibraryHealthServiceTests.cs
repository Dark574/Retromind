using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class LibraryHealthServiceTests
{
    [Theory]
    [InlineData(AssetType.Box3D)]
    [InlineData(AssetType.CoverSpine)]
    [InlineData(AssetType.CoverBack)]
    public async Task PackagingFindingsAreUniqueReadOnlyAndRespectProtectedOwners(AssetType type)
    {
        using var temp = new TemporaryDirectory();
        var library = temp.CreateDirectory("Library");
        var service = new LibraryHealthService(temp.RootPath, library);
        var first = new MediaItem("Original") { Id = "12345678-first" };
        var second = new MediaItem("Original") { Id = "12345678-second", IsProtected = true };
        var other = new MediaItem("Other");
        var category = new MediaNode("Games") { Items = [first, second, other] };
        var ambiguous = temp.CreateFile($"Library/Games/{type}/Original__12345678_{type}_01.png", "candidate");
        var mismatch = temp.CreateFile($"Library/Games/{type}/Unknown__12345678_Cover_01.png", "mismatch");
        var reverseMismatch = temp.CreateFile($"Library/Games/Cover/Unknown__12345678_{type}_01.png", "mismatch");
        var orphan = temp.CreateFile($"Library/Games/{type}/unmatched.png", "orphan");
        var shared = temp.CreateFile($"Library/Games/{type}/shared.png", "same bytes");
        var missing = temp.GetPath($"Library/Games/{type}/missing.png");
        temp.CreateFile($"Library/Games/{type}/.retromind-asset-example.tmp");
        var relativeShared = Path.GetRelativePath(temp.RootPath, shared);
        first.Assets.Add(new MediaAsset { Type = type, RelativePath = relativeShared });
        second.Assets.Add(new MediaAsset { Type = type, RelativePath = shared });
        other.Assets.Add(new MediaAsset { Type = type, RelativePath = missing });
        other.Assets.Add(new MediaAsset { Type = type, RelativePath = missing });
        other.Assets.Add(new MediaAsset { Type = type, RelativePath = missing });
        var savedIds = category.Items.SelectMany(item => item.Assets.Select(asset => asset.Id)).ToArray();

        var report = await service.ScanAsync([category]);
        var finding = Assert.Single(report.Issues, issue => issue.Location == ambiguous);
        Assert.Equal(LibraryHealthIssueReason.AmbiguousPackagingImage, finding.Reason);
        Assert.Equal(type, finding.PackagingType);
        Assert.Equal(new[] { first.Id, second.Id }, finding.Candidates.Select(owner => owner.Id));
        Assert.All(finding.Candidates, owner => Assert.Equal("Games", owner.NodePath));
        Assert.Equal(LibraryHealthIssueReason.PackagingTypeMismatch,
            Assert.Single(report.Issues, issue => issue.Location == mismatch).Reason);
        Assert.Equal(LibraryHealthIssueReason.PackagingTypeMismatch,
            Assert.Single(report.Issues, issue => issue.Location == reverseMismatch).Reason);
        Assert.Equal(LibraryHealthIssueReason.OrphanedAssetFile,
            Assert.Single(report.Issues, issue => issue.Location == orphan).Reason);
        Assert.Equal(2, report.Issues.Count(issue => issue.Location == missing));
        Assert.DoesNotContain(report.Issues, issue => issue.Location == shared || issue.Location.EndsWith(".tmp"));
        Assert.Equal(savedIds, category.Items.SelectMany(item => item.Assets.Select(asset => asset.Id)));
        Assert.Equal("same bytes", File.ReadAllText(shared));
        Assert.False(File.Exists(missing));

        report = await service.ScanAsync([category], filterProtected: true);
        finding = Assert.Single(report.Issues, issue => issue.Location == ambiguous);
        Assert.True(finding.HasProtectedCandidates);
        Assert.Equal(first.Id, Assert.Single(finding.Candidates).Id);

        first.Assets.Add(new MediaAsset { Type = type, RelativePath = Path.GetRelativePath(temp.RootPath, ambiguous) });
        report = await service.ScanAsync([category]);
        Assert.DoesNotContain(report.Issues, issue => issue.Location == ambiguous);
    }

    [Fact]
    public async Task ScanAsync_ReportsMissingAndOrphanedAssetsWithoutChangingLibrary()
    {
        using var temp = new TemporaryDirectory();
        var dataRoot = temp.RootPath;
        var libraryRoot = temp.CreateDirectory("Library");
        var coverFolder = temp.CreateDirectory("Library", "Games", "Cover");
        var existingCover = temp.CreateFile("Library/Games/Cover/Existing_Cover_01.png");
        var orphanedCover = temp.CreateFile("Library/Games/Cover/Orphaned_Cover_01.png", "orphan");
        var missingCover = Path.Combine(coverFolder, "Missing_Cover_01.png");
        var item = new MediaItem("Test game")
        {
            Assets =
            [
                new MediaAsset { Type = AssetType.Cover, RelativePath = Path.GetRelativePath(dataRoot, existingCover) },
                new MediaAsset { Type = AssetType.Cover, RelativePath = Path.GetRelativePath(dataRoot, missingCover) }
            ]
        };
        var root = new MediaNode("Games") { Items = [item] };
        var service = new LibraryHealthService(dataRoot, libraryRoot);

        var report = await service.ScanAsync([root]);

        Assert.Contains(report.Issues, issue =>
            issue.Reason == LibraryHealthIssueReason.AssetFileMissing && issue.Location == missingCover);
        Assert.Contains(report.Issues, issue =>
            issue.Reason == LibraryHealthIssueReason.OrphanedAssetFile && issue.Location == orphanedCover);
        Assert.DoesNotContain(report.Issues, issue =>
            issue.Reason == LibraryHealthIssueReason.OrphanedAssetFile && issue.Location == existingCover);
        Assert.Equal(2, item.Assets.Count);
    }

    [Fact]
    public async Task ScanAsync_DoesNotTreatSharedAssetAsOrphaned()
    {
        using var temp = new TemporaryDirectory();
        var dataRoot = temp.RootPath;
        var libraryRoot = temp.CreateDirectory("Library");
        var sharedCover = temp.CreateFile("Library/Games/Cover/Shared_Cover_01.png");
        var relative = Path.GetRelativePath(dataRoot, sharedCover);
        var root = new MediaNode("Games")
        {
            Items =
            [
                new MediaItem("One") { Assets = [new MediaAsset { Type = AssetType.Cover, RelativePath = relative }] },
                new MediaItem("Two") { Assets = [new MediaAsset { Type = AssetType.Cover, RelativePath = relative }] }
            ]
        };

        var report = await new LibraryHealthService(dataRoot, libraryRoot).ScanAsync([root]);

        Assert.DoesNotContain(report.Issues, issue => issue.Kind == LibraryHealthIssueKind.OrphanedAsset);
    }

    [Fact]
    public async Task ScanAsync_ReportsMissingLaunchFilesAndDuplicateIds()
    {
        using var temp = new TemporaryDirectory();
        var dataRoot = temp.RootPath;
        var libraryRoot = temp.CreateDirectory("Library");
        var duplicateId = Guid.NewGuid().ToString();
        var root = new MediaNode("Games")
        {
            Items =
            [
                new MediaItem("One")
                {
                    Id = duplicateId,
                    Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = temp.GetPath("missing.rom") }]
                },
                new MediaItem("Two") { Id = duplicateId }
            ]
        };

        var report = await new LibraryHealthService(dataRoot, libraryRoot).ScanAsync([root]);

        Assert.Contains(report.Issues, issue => issue.Reason == LibraryHealthIssueReason.LaunchFileMissing);
        Assert.Contains(report.Issues, issue => issue.Reason == LibraryHealthIssueReason.DuplicateItemId);
    }

    [Theory]
    [InlineData("steam")]
    [InlineData("heroic")]
    [InlineData("flatpak")]
    public async Task ScanAsync_AcceptsPathResolvedCommandTargets(string command)
    {
        using var temp = new TemporaryDirectory();
        var libraryRoot = temp.CreateDirectory("Library");
        var item = new MediaItem("Delegated game")
        {
            MediaType = MediaType.Command,
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = command }]
        };
        var root = new MediaNode("Games") { Items = [item] };

        var report = await new LibraryHealthService(temp.RootPath, libraryRoot).ScanAsync([root]);

        Assert.DoesNotContain(report.Issues, issue =>
            issue.Reason is LibraryHealthIssueReason.InvalidLaunchPath or
                LibraryHealthIssueReason.LaunchFileMissing);
    }

    [Fact]
    public async Task ScanAsync_AcceptsLegacySteamCommandStoredAsNativeItem()
    {
        using var temp = new TemporaryDirectory();
        var libraryRoot = temp.CreateDirectory("Library");
        var item = new MediaItem("Legacy Steam game")
        {
            MediaType = MediaType.Native,
            LauncherArgs = "steam://rungameid/123",
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = "steam" }]
        };
        var root = new MediaNode("Steam") { Items = [item] };

        var report = await new LibraryHealthService(temp.RootPath, libraryRoot).ScanAsync([root]);

        Assert.DoesNotContain(report.Issues, issue =>
            issue.Reason is LibraryHealthIssueReason.InvalidLaunchPath or
                LibraryHealthIssueReason.LaunchFileMissing);
    }

    [Fact]
    public async Task ScanAsync_DoesNotAcceptBareRelativeNativeFileAsCommand()
    {
        using var temp = new TemporaryDirectory();
        var libraryRoot = temp.CreateDirectory("Library");
        var item = new MediaItem("Broken native item")
        {
            MediaType = MediaType.Native,
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = "missing.rom" }]
        };
        var root = new MediaNode("Games") { Items = [item] };

        var report = await new LibraryHealthService(temp.RootPath, libraryRoot).ScanAsync([root]);

        Assert.Contains(report.Issues, issue => issue.Reason == LibraryHealthIssueReason.InvalidLaunchPath);
    }
}
