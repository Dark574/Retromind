using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class PackagingAssetReconciliationTests
{
    [Theory]
    [InlineData(AssetType.Box3D)]
    [InlineData(AssetType.CoverSpine)]
    [InlineData(AssetType.CoverBack)]
    public void AddsOnlyUnusedImagesInNumberOrderAndKeepsExistingAssignments(AssetType type)
    {
        using var profile = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", profile.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var scanner = new FileManagementService(profile.CreateDirectory("Library"), new RecordingErrorService());
        var first = new MediaItem("Original") { Id = "12345678-first" };
        var other = new MediaItem("Other");
        var node = new MediaNode("Games") { Items = [first] };
        ObservableCollection<MediaNode> roots = [node, new MediaNode("Elsewhere") { Items = [other] }];
        string PathFor(string suffix) => $"Library/Games/{type}/Original__12345678_{type}_{suffix}";

        var shared = new MediaAsset { Type = type, RelativePath = PathFor("01.png") };
        var alternateReference = new MediaAsset { Type = type, RelativePath = profile.GetPath(PathFor("01.png")) };
        var missing = new MediaAsset { Type = type, RelativePath = PathFor("11.png") };
        var manual = new MediaAsset { Type = type, RelativePath = $"Library/Games/{type}/Manual.png" };
        other.Assets.Add(alternateReference);
        first.Assets.Add(missing);
        first.Assets.Add(manual);
        first.SetActiveAsset(type, manual.RelativePath);
        var dismissed = PathFor("03.png");
        first.DismissedPackagingPaths = [dismissed];
        foreach (var path in new[] { shared.RelativePath, manual.RelativePath, dismissed, PathFor("10.png"),
                     PathFor("2.png"), PathFor("02.webp"), PathFor("04.svg"), PathFor("05.png.tmp") })
            profile.CreateFile(path);

        Assert.True(Reconcile());
        Assert.Same(missing, first.Assets[0]);
        Assert.Same(manual, first.Assets[1]);
        Assert.Same(alternateReference, Assert.Single(other.Assets));
        Assert.Equal(manual.RelativePath, first.GetPrimaryAssetPath(type));
        Assert.Equal(new[] { PathFor("02.webp"), PathFor("2.png"), PathFor("10.png") },
            first.Assets.Skip(2).Select(asset => asset.RelativePath));
        Assert.All(first.Assets, asset => Assert.False(Path.IsPathRooted(asset.RelativePath)));
        var ids = first.Assets.Select(asset => asset.Id).ToArray();

        profile.CreateFile(missing.RelativePath);
        Assert.False(Reconcile());
        Assert.Equal(ids, first.Assets.Select(asset => asset.Id));

        bool Reconcile()
        {
            var library = StartupAssetScanSnapshot.CaptureLibrary(roots, default);
            var captured = library[0];
            var scope = StartupAssetScanSnapshot.CreatePackagingScope(scanner, library, null, [], default);
            var scanned = scanner.ScanItemsAssets(captured.Items, item => item.Prefix, captured.NodePath,
                packagingScope: scope, getDismissedPaths: item => item.DismissedPaths);
            Assert.True(StartupAssetScanSnapshot.IsLibraryCurrent(roots, library));
            return captured.ApplyBatch(roots, scanned, 0, default, acceptPackaging: true);
        }
    }

    [Fact]
    public void NewImportsMatchAgainstExistingAndPendingCandidatesInTheEntireDestination()
    {
        using var profile = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", profile.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var scanner = new FileManagementService(profile.CreateDirectory("Library"), new RecordingErrorService());
        var existing = new MediaItem("Original") { Id = "12345678-existing" };
        var incoming = new MediaItem("Original") { Id = "12345678-incoming" };
        var another = new MediaItem("Original") { Id = "87654321-incoming" };
        var pendingTwin = new MediaItem("Original") { Id = "87654321-twin" };
        var unique = new MediaItem("Original") { Id = "11223344-unique" };
        var node = new MediaNode("Games") { Items = [existing] };
        ObservableCollection<MediaNode> roots = [node];
        foreach (var id in new[] { "12345678", "87654321", "11223344" })
            profile.CreateFile($"Library/Games/Box3D/Original__{id}_Box3D_01.png");

        var library = StartupAssetScanSnapshot.CaptureLibrary(roots, default);
        var target = library[0];
        var candidates = new[] { incoming, another, pendingTwin, unique }
            .Select(item => new StartupAssetScanSnapshot.ItemSnapshot(item)).ToArray();
        var scope = StartupAssetScanSnapshot.CreatePackagingScope(scanner, library, target, candidates, default);
        var scan = scanner.ScanItemsAssets(candidates, item => item.Prefix, target.NodePath, packagingScope: scope);

        Assert.All(scan.Take(3), row => Assert.Empty(row.Assets));
        var asset = Assert.Single(scan[3].Assets);
        Assert.Equal("Library/Games/Box3D/Original__11223344_Box3D_01.png", asset.RelativePath);
        Assert.Empty(existing.Assets);
        Assert.True(StartupAssetScanSnapshot.IsLibraryCurrent(roots, library));
        existing.Assets.Add(new MediaAsset { Type = AssetType.Cover, RelativePath = asset.RelativePath });
        Assert.False(StartupAssetScanSnapshot.IsLibraryCurrent(roots, library));
    }

    [Fact]
    public void SkipsSymlinkedFilesAndFoldersAndLeavesAnOpenDraftAlone()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var profile = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", profile.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var scanner = new FileManagementService(profile.CreateDirectory("Library"), new RecordingErrorService());
        var item = new MediaItem("Original") { Id = "12345678-first" };
        var node = new MediaNode("Games") { Items = [item] };
        ObservableCollection<MediaNode> roots = [node];
        const string original = "Library/Games/Box3D/Original__12345678_Box3D_01.png";
        profile.CreateFile(original);
        File.CreateSymbolicLink(profile.GetPath("Library/Games/Box3D/Original__12345678_Box3D_02.png"), profile.GetPath(original));
        profile.CreateFile("Elsewhere/Original__12345678_CoverSpine_01.png");
        Directory.CreateSymbolicLink(profile.GetPath("Library/Games/CoverSpine"), profile.GetPath("Elsewhere"));

        var library = StartupAssetScanSnapshot.CaptureLibrary(roots, default);
        var capture = library[0];
        var scope = StartupAssetScanSnapshot.CreatePackagingScope(scanner, library, null, [], default);
        var scanned = scanner.ScanItemsAssets(capture.Items, i => i.Prefix, capture.NodePath, packagingScope: scope);
        Assert.Equal(original, Assert.Single(scanned[0].Assets).RelativePath);
        Assert.False(capture.ApplyBatch(roots, scanned, 0, default, acceptPackaging: true, editing: item));
        Assert.Empty(item.Assets);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            capture.ApplyBatch(roots, scanned, 0, cancellation.Token, acceptPackaging: true));
        Assert.Empty(item.Assets);
    }
}
