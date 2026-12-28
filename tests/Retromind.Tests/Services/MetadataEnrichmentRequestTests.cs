using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Tests.Services;

public sealed class MetadataEnrichmentRequestTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void PackagingDefaultsAreOffAndEachOptionRoundTrips(bool box, bool spine, bool back)
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<ScraperImportSettings>("""{"ImportLogo":true}""")!;
        Assert.All(new[] { old, new ScraperImportSettings() }, settings =>
        {
            Assert.False(settings.ImportBox3D || settings.ImportCoverSpine || settings.ImportCoverBack);
            Assert.True(settings.ImportLogo);
        });
        old.ImportBox3D = box;
        old.ImportCoverSpine = spine;
        old.ImportCoverBack = back;
        var settings = System.Text.Json.JsonSerializer.Deserialize<ScraperImportSettings>(
            System.Text.Json.JsonSerializer.Serialize(old))!;
        var item = new MediaItem("Fixture") { Description = "Complete", Developer = "Complete",
            Publisher = "Complete", Platform = "Complete", Genre = "Complete" };
        var request = MetadataEnrichmentRequest.ForBulk(item, settings);
        Assert.Equal(box, request.Box3D);
        Assert.Equal(spine, request.CoverSpine);
        Assert.Equal(back, request.CoverBack);
        item.Assets.Add(new MediaAsset { Type = AssetType.Box3D });
        request = MetadataEnrichmentRequest.ForBulk(item, settings);
        Assert.False(request.Box3D);
        Assert.Equal(spine, request.CoverSpine);
        Assert.Equal(back, request.CoverBack);
        settings.AppendAssetsDuringBulkScrape = true;
        Assert.Equal(box, MetadataEnrichmentRequest.ForBulk(item, settings).Box3D);
    }

    [Fact]
    public void ForBulk_OnlyMissing_ExcludesDisabledAndExistingData()
    {
        var item = new MediaItem
        {
            Developer = "Existing developer"
        };
        item.Assets.Add(new MediaAsset { Type = AssetType.Cover, RelativePath = "cover.jpg" });
        item.Assets.Add(new MediaAsset { Type = AssetType.Video, RelativePath = "video.mp4" });
        var settings = DisabledSettings();
        settings.ImportDeveloper = true;
        settings.ImportGenre = true;
        settings.ImportCover = true;
        settings.ImportLogo = true;
        settings.ImportVideo = true;

        var request = MetadataEnrichmentRequest.ForBulk(item, settings);

        Assert.False(request.Developer);
        Assert.True(request.Genre);
        Assert.False(request.Cover);
        Assert.True(request.Logo);
        Assert.False(request.Video);
    }

    [Fact]
    public void ForBulk_OverwriteAndAppend_IncludesExistingData()
    {
        var item = new MediaItem
        {
            Developer = "Existing developer"
        };
        item.Assets.Add(new MediaAsset { Type = AssetType.Cover, RelativePath = "cover.jpg" });
        item.Assets.Add(new MediaAsset { Type = AssetType.Video, RelativePath = "video.mp4" });
        var settings = DisabledSettings();
        settings.ExistingDataMode = ScraperExistingDataMode.OverwriteAlways;
        settings.AppendAssetsDuringBulkScrape = true;
        settings.ImportDeveloper = true;
        settings.ImportCover = true;
        settings.ImportVideo = true;

        var request = MetadataEnrichmentRequest.ForBulk(item, settings);

        Assert.True(request.Developer);
        Assert.True(request.Cover);
        Assert.True(request.Video);
    }

    private static ScraperImportSettings DisabledSettings() => new()
    {
        ImportDescription = false,
        ImportReleaseDate = false,
        ImportRating = false,
        ImportDeveloper = false,
        ImportGenre = false,
        ImportPlatform = false,
        ImportPublisher = false,
        ImportSeries = false,
        ImportReleaseType = false,
        ImportSortTitle = false,
        ImportPlayMode = false,
        ImportMaxPlayers = false,
        ImportSource = false,
        ImportCustomFields = false,
        ImportCover = false,
        ImportWallpaper = false,
        ImportScreenshot = false,
        ImportLogo = false,
        ImportVideo = false,
        ImportMarquee = false,
        ImportBezel = false,
        ImportControlPanel = false
    };
}
