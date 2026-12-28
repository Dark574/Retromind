using System.Net;
using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Scrapers;
using Retromind.Tests.TestInfrastructure;
using SkiaSharp;

namespace Retromind.Tests.Services;

public sealed class ScrapedAssetImporterTests
{
    [Fact]
    public async Task PackagingValidatesOriginalBytesAndDeduplicatesAcrossRepeatedImports()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var image = MakePng(SKColors.OrangeRed);
        using var handler = new RecordingHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath == "/bad" ? new StringContent("<html>invalid</html>") :
                new ByteArrayContent(image)
        });
        using var client = new HttpClient(handler);
        var errors = new RecordingErrorService();
        var importer = new ScrapedAssetImporter(client, new FileManagementService(AppPaths.LibraryRoot, errors), errors);
        var item = new MediaItem("Fixture") { Id = "12345678-fixture" };
        var settings = new ScraperImportSettings { ImportBox3D = true, ImportCoverSpine = true, ImportCoverBack = true };
        var result = new ScraperSearchResult
        {
            Box3DUrl = "https://images.example/file.jpg",
            CoverSpineUrl = "https://images.example/bad?token=fixture-only",
            CoverBackUrl = "https://images.example/download.php"
        };
        var failures = new List<string>();
        var outcome = await importer.ImportAsync(item, result, ["Games"], settings, true, onImageError: failures.Add);
        Assert.True(outcome.Changed);
        Assert.Single(failures);
        Assert.DoesNotContain("fixture-only", failures[0]);
        Assert.Equal(new[] { AssetType.Box3D, AssetType.CoverBack }, item.Assets.Select(asset => asset.Type));
        Assert.All(item.Assets, asset => Assert.EndsWith(".png", asset.RelativePath));
        Assert.Equal(image, File.ReadAllBytes(item.Assets[0].AbsolutePath));
        Assert.True(SearchQueryMatcher.Create("missing:cover").Matches(item));
        var ids = item.Assets.Select(asset => asset.Id).ToArray();

        result.CoverSpineUrl = null;
        result.Box3DUrl = "https://images.example/another-url.webp";
        Assert.False((await importer.ImportAsync(item, result, ["Games"], settings, true)).Changed);
        Assert.Equal(5, handler.RequestCount);
        Assert.Equal(ids, item.Assets.Select(asset => asset.Id));
    }

    [Fact]
    public async Task FailedLibraryWriteLeavesOnlyPreviouslyAssignedBytesAndReferences()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var errors = new RecordingErrorService();
        var fileService = new FileManagementService(AppPaths.LibraryRoot, errors);
        var data = new MediaDataService();
        byte[] image = MakePng(SKColors.Turquoise);
        using var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(image) });
        using var client = new HttpClient(handler);
        var importer = new ScrapedAssetImporter(client, fileService, errors);
        var item = new MediaItem("Fixture")
        {
            Id = "12345678-fixture", Description = "Original", ShelfPackaging = new("dvd", null, .17),
            DismissedPackagingPaths = ["Library/Games/CoverBack/suppressed.png"]
        };
        const string legacy = "Library/Games/Cover/Fixture__12345678_Cover_01.png";
        temp.CreateFile(legacy, "shared");
        var front = new MediaAsset { Type = AssetType.Cover, RelativePath = legacy };
        item.Assets.Add(front);
        var second = new MediaItem("Other") { Assets = [new MediaAsset { Type = AssetType.Cover, RelativePath = legacy }] };
        var roots = new ObservableCollection<MediaNode> { new("Games") { Items = [item, second] } };
        var tracker = new LibraryChangeTracker(data, (_, _) => { });
        var result = new ScraperSearchResult { Description = "Imported", Box3DUrl = "https://images.example/box" };
        var settings = new ScraperImportSettings { ImportBox3D = true, ExistingDataMode = ScraperExistingDataMode.OverwriteAlways };
        await UiThreadHelper.InvokeAsync(() => tracker.Initialize(roots));
        try
        {
            await data.SaveJsonAsync(data.Serialize(roots));
            var file = temp.GetPath("retromind_tree.json");
            var previous = File.ReadAllBytes(file);
            var tempPath = temp.CreateDirectory("retromind_tree.tmp");
            try
            {
                await Assert.ThrowsAnyAsync<Exception>(() => import()).WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally { Directory.Delete(tempPath); }
            Assert.Equal(previous, File.ReadAllBytes(file));
            Assert.Same(front, Assert.Single(item.Assets));
            Assert.Equal("Original", item.Description);
            Assert.Single(Directory.EnumerateFiles(AppPaths.LibraryRoot, "*", SearchOption.AllDirectories));
            var saved = Assert.Single((await data.LoadAsync()).Single().Items, row => row.Id == item.Id);
            Assert.DoesNotContain(fileService.ScanItemAssets(saved, ["Games"]), asset => asset.Type == AssetType.Box3D);
            Assert.True((await import()).Changed);
            Assert.Equal("Imported", item.Description);
            Assert.Same(front, item.Assets[0]);
            Assert.Equal(AssetType.Box3D, item.Assets[1].Type);
            Assert.Single(item.DismissedPackagingPaths!);
            Assert.Equal("shared", File.ReadAllText(temp.GetPath(legacy)));
        }
        finally { await UiThreadHelper.InvokeAsync(tracker.StopTracking); }

        Task<(bool Changed, string? DocumentImportError)> import() => importer.ImportAsync(item, result, ["Games"], settings, false,
            persist: (assets, _) => tracker.CommitShelfEditAsync(() =>
                new(new Dictionary<MediaItem, ShelfPackaging?>(), Scrape: new(item, assets, result, settings))));
    }

    [Fact]
    public async Task PendingCopyNeverBecomesAnUnassignedStartupMatch()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var files = new FileManagementService(AppPaths.LibraryRoot, new RecordingErrorService());
        var item = new MediaItem("Fixture") { Id = "12345678-fixture" };
        var source = temp.CreateFile("original.png");
        using var transaction = await files.PrepareAssetTransactionAsync(item, ["Games"],
            [new(source, AssetType.Box3D), new(source, AssetType.Cover)], [], protectScrapedPaths: true);
        Assert.All(transaction.ImportedAssets, asset => Assert.True(File.Exists(asset.AbsolutePath)));
        var restarted = new FileManagementService(AppPaths.LibraryRoot, new RecordingErrorService());
        Assert.Empty(restarted.ScanItemAssets(item, ["Games"]));
        item.Assets.Add(transaction.ImportedAssets.Single(asset => asset.Type == AssetType.Cover));
        Assert.Equal(item.Assets[0].Id, Assert.Single(restarted.ScanItemAssets(item, ["Games"])).Id);
        item.Assets.Clear();
        transaction.Rollback();
        Assert.Empty(Directory.EnumerateFiles(AppPaths.LibraryRoot, "*", SearchOption.AllDirectories));
    }

    private static byte[] MakePng(SKColor color)
    {
        using var image = new SKBitmap(32, 24);
        image.Erase(color);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    [Fact]
    public async Task ImportAsync_SavesOriginalArtworkEvenWhenASmallerPreviewIsCached()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        using var source = new SKBitmap(640, 320);
        using var encoded = source.Encode(SKEncodedImageFormat.Png, 100);
        var original = encoded.ToArray();
        var url = $"https://images.example/{Guid.NewGuid()}.png";
        using var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(original)
        });
        using var client = new HttpClient(handler);
        var errors = new RecordingErrorService();
        using var preview = await AsyncImageHelper.AcquireBitmapAsync(url, 100, false, default, client, errors);
        Assert.NotNull(preview);
        Assert.Equal(100, preview.Bitmap.PixelSize.Width);
        var importer = new ScrapedAssetImporter(client, new FileManagementService(AppPaths.LibraryRoot, errors), errors);
        var item = new MediaItem("Fixture");
        try
        {
            var outcome = await importer.ImportAsync(item, new ScraperSearchResult { CoverUrl = url },
                ["Games"], new ScraperImportSettings { ImportCover = true }, false);

            Assert.True(outcome.Changed);
            var asset = Assert.Single(item.Assets);
            Assert.Equal(original, await File.ReadAllBytesAsync(asset.AbsolutePath));
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            AsyncImageHelper.InvalidateCache(url);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ImportAsync_RejectsOversizedArtworkAndVideo(bool video, bool advertiseLength)
    {
        using var temp = new TemporaryDirectory();
        var errors = new RecordingErrorService();
        var limit = video ? ScrapedAssetImporter.MaxVideoBytes : AsyncImageHelper.MaximumHttpImageBytes;
        var type = video ? AssetType.Video : AssetType.Cover;
        using var handler = new RecordingHttpHandler(_ =>
        {
            HttpContent content = advertiseLength
                ? new ByteArrayContent([1])
                : new StreamContent(new NonSeekableStream(new byte[limit + 1]));
            if (advertiseLength)
                content.Headers.ContentLength = limit + 1;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var client = new HttpClient(handler);
        var importer = new ScrapedAssetImporter(client, new FileManagementService(temp.RootPath, errors), errors);
        var result = new ScraperSearchResult
        {
            CoverUrl = $"https://images.example/{Guid.NewGuid()}.png",
            VideoUrl = "https://images.example/fixture.mp4"
        };
        var item = new MediaItem("Fixture");
        var failures = new List<AssetType>();

        var outcome = await importer.ImportAsync(item, result, ["Games"],
            new ScraperImportSettings { ImportCover = !video, ImportVideo = video }, false, failures.Add);

        Assert.False(outcome.Changed);
        Assert.Empty(item.Assets);
        Assert.Equal(type, Assert.Single(failures));
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData("disabled", 0)]
    [InlineData("no-url", 0)]
    [InlineData("existing", 0)]
    [InlineData("existing-append", 1)]
    [InlineData("download-failure", 1)]
    public async Task ImportAsync_ReportsActualFailureSeparatelyFromPolicySkips(string mode, int expectedFailures)
    {
        using var temp = new TemporaryDirectory();
        var errors = new RecordingErrorService();
        using var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var client = new HttpClient(handler);
        var importer = new ScrapedAssetImporter(client, new FileManagementService(temp.RootPath, errors), errors);
        var item = new MediaItem("Fixture");
        if (mode is "existing" or "existing-append")
            item.Assets.Add(new MediaAsset { Type = AssetType.Cover });
        var result = new ScraperSearchResult
        {
            CoverUrl = mode == "no-url" ? null : "https://images.example/fixture.png"
        };
        var settings = new ScraperImportSettings { ImportCover = mode != "disabled" };
        var failed = new List<AssetType>();

        var outcome = await importer.ImportAsync(
            item, result, ["Games"], settings, appendAssetsWhenTypeExists: mode == "existing-append",
            onAssetImportFailed: failed.Add);

        Assert.False(outcome.Changed);
        Assert.Null(outcome.DocumentImportError);
        Assert.Equal(expectedFailures, handler.RequestCount);
        Assert.Equal(expectedFailures, failed.Count);
        Assert.All(failed, type => Assert.Equal(AssetType.Cover, type));
    }

    [Fact]
    public async Task ImportAsync_ContinuesAfterDocumentFailureAndSkipsDuplicatePdfContents()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var errors = new RecordingErrorService { ThrowOnReport = true };
        const string pdf = "%PDF-1.4\nFixture\n%%EOF\n";
        using var handler = new RecordingHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath == "/invalid"
                ? "<html>private-response</html>"
                : pdf)
        });
        using var client = new HttpClient(handler);
        var importer = new ScrapedAssetImporter(client, new FileManagementService(AppPaths.LibraryRoot, errors), errors);
        var item = new MediaItem("Fixture");
        var result = new ScraperSearchResult
        {
            Documents =
            [
                new ScraperDocument { Url = "https://example.test/invalid?password=private-token" },
                new ScraperDocument { Url = "https://example.test/manual.pdf", Title = "Manual" },
                new ScraperDocument { Url = "https://example.test/duplicate.pdf", Title = "Other title" }
            ]
        };

        var outcome = await importer.ImportAsync(
            item, result, ["Games"], new ScraperImportSettings { ImportManuals = true }, appendAssetsWhenTypeExists: false);

        Assert.True(outcome.Changed);
        Assert.NotNull(outcome.DocumentImportError);
        Assert.Equal(3, handler.RequestCount);
        var asset = Assert.Single(item.Assets);
        Assert.Equal(AssetType.Manual, asset.Type);
        Assert.False(Path.IsPathRooted(asset.RelativePath));
        Assert.Equal(pdf, await File.ReadAllTextAsync(asset.AbsolutePath));
        var report = Assert.Single(errors.Reports);
        Assert.Equal("Scraper.DocumentImportFailed", report.Code);
        Assert.Equal(ErrorSeverity.Warning, report.Severity);
        Assert.Equal(nameof(ScrapedAssetImporter), report.Component);
        Assert.Null(report.Exception);
        Assert.NotNull(report.Context);
        Assert.Equal("NotPdf", report.Context["FailureReason"]);
        Assert.DoesNotContain("private-", string.Join(" ", report.Context.Values));
        Assert.Null(Assert.Single(errors.Notifications));
    }

    [Theory]
    [InlineData("NotPdf")]
    [InlineData("SizeLimitExceeded")]
    [InlineData("IncompleteDownload")]
    public void DocumentFailureDescriptionIsSpecificAndSafe(string reason)
    {
        var error = new ScrapedDocumentDownloadException(reason, 200);
        var generic = ScrapedAssetImporter.DescribeDocumentImportFailure(new IOException("password=private-secret"));
        var message = ScrapedAssetImporter.DescribeDocumentImportFailure(error);

        Assert.NotEqual(generic, message);
        Assert.DoesNotContain("private-secret", generic);
        Assert.DoesNotContain("private-secret", ScrapedAssetImporter.DescribeDocumentImportFailure(
            new HttpRequestException("password=private-secret", null, HttpStatusCode.Forbidden)));
    }

    private sealed class RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
