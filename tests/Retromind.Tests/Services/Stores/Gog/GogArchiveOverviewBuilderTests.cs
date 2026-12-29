using Retromind.Helpers;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;
using static Retromind.Services.Stores.Gog.GogArchiveUpdateStatus;
using Columns = Retromind.ViewModels.GogArchiveInventoryViewModel.ImportColumnLayout;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveOverviewBuilderTests
{
    private static readonly DateTimeOffset CheckedAt = new(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private const string ArchiveId = "archive-fixture";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullProjectionBuildsFamilyVariantsAndCanPrepareDetachedRows(bool prepareRows)
    {
        var parent = new GogArchiveAssignment("11", "Atlas", "Atlas");
        var child = new GogArchiveAssignment("12", "Expansion", "Atlas", "11");
        var single = new GogArchiveAssignment("33", "Beacon", "Beacon");
        var overview = Overview([single, child, parent],
            [Receipt(parent, "parent", "en"), Receipt(child, "child", "de"), Receipt(single, "single", "fr")]);
        var input = Source(overview) with
        {
            Comparisons = [new("11", GogInstallPlatform.Linux, "en", Current) { MatchingGeneration = "parent" },
                new("12", GogInstallPlatform.Linux, "de", UpdateAvailable, "2")],
            LocalFindings = [new(GogArchiveLocalFindingKind.MissingInstaller, "Beacon/single.sh", single)]
        };

        var columns = new Columns();
        var gameColumns = new Columns();
        var projection = GogArchiveOverviewBuilder.Build(input, columns, gameColumns, prepareRows, CancellationToken.None);
        Assert.Equal(new[] { "11", "12", "33" }, projection.Products.Select(row => row.Id));
        Assert.Equal(new[] { "11", "12" }, projection.Families["11"].OrderBy(row => row.Id).Select(row => row.Id));
        Assert.Equal(new[] { "en", "de", "fr" }, projection.Languages);
        Assert.Equal(1, projection.KnownUpdates);
        Assert.Equal(1, projection.AffectedProducts);
        Assert.True(projection.HasKnownStatus);
        Assert.True(projection.HasComparedOffers);
        Assert.Equal("parent", Assert.Single(projection.Products[0].Variants).PreferredGeneration);
        Assert.Null(projection.Products[0].TableRow);
        Assert.Null(projection.Products[1].TableRow);
        var standalone = projection.Products[2];
        Assert.Equal(GameArchiveLocalState.Incomplete, projection.LocalStates[standalone]);
        if (prepareRows)
        {
            var prepared = Assert.IsType<GogArchiveInventoryViewModel.ArchiveTableRow>(standalone.TableRow);
            Assert.Same(standalone, prepared.Product);
            Assert.Same(columns, prepared.Columns);
            Assert.Same(gameColumns, prepared.GameRow(gameColumns).Columns);
        }
        else Assert.Null(standalone.TableRow);
    }

    [Fact]
    public void PartialProjectionKeepsFindingsAndReusesRowsWithoutPopulatingTheirCaches()
    {
        var first = new GogArchiveAssignment("11", "Atlas", "Atlas");
        var second = new GogArchiveAssignment("22", "Beacon", "Beacon");
        var input = Source(Overview([first, second], [Receipt(first, "first", "en"), Receipt(second, "second", "de")])) with
        {
            LocalFindings = [new(GogArchiveLocalFindingKind.ChangedInstaller, "Beacon/second.sh", second)]
        };
        var columns = new Columns();
        var old = GogArchiveOverviewBuilder.Build(input, columns, columns, false, CancellationToken.None);
        var current = input with { Comparisons = [new("11", GogInstallPlatform.Linux, "en", UpdateAvailable, "2")] };
        var partial = GogArchiveOverviewBuilder.Build(current with
        {
            ChangedProducts = new HashSet<string> { "11" }, PreviousProducts = old.Products,
            PreviousFindings = old.Findings!.ByProduct
        }, columns, columns, true, CancellationToken.None);
        var full = GogArchiveOverviewBuilder.Build(current, columns, columns, true, CancellationToken.None);

        Assert.Null(partial.Findings);
        Assert.Equal("Beacon/second.sh", Assert.Single(full.Findings!.ByProduct["22"]).Path);
        Assert.Same(old.Products[1], partial.Products[1]);
        Assert.Null(old.Products[1].TableRow);
        Assert.NotSame(old.Products[0], partial.Products[0]);
        Assert.Equal(GameArchiveLocalState.Problem, partial.LocalStates[partial.Products[1]]);
        Assert.Equal(1, partial.KnownUpdates);
        Assert.Equal(1, partial.AffectedProducts);
        Assert.Equal(new[] { "en", "de" }, partial.Languages);
        Assert.Equal(Summarize(full), Summarize(partial));

        static IEnumerable<(string Id, string Summary, GameArchiveLocalState State)> Summarize(GogArchiveOverviewBuilder.Projection projection) =>
            projection.Products.Select(row => (row.Id, row.Summary, projection.LocalStates[row]));
    }

    [Fact]
    public void PreCancelledProjectionStopsEvenWithNoProducts()
    {
        var input = Source(Overview([], []));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var columns = new Columns();
        Assert.Throws<OperationCanceledException>(() =>
            GogArchiveOverviewBuilder.Build(input, columns, columns, false, cancellation.Token));
    }

    private static GogArchiveOverviewBuilder.Source Source(GogArchiveOverview overview) => new(overview, null, [], [],
        Array.Empty<GogArchiveOverviewBuilder.StoredOffer>().ToLookup(row => row.Observation.ProductId),
        new Dictionary<(string, string), GogArchiveOverviewBuilder.StoredContent>(), [], false,
        Array.Empty<GogArchiveAdoptionItem>().ToLookup(item => item.ProductId), [], null,
        Array.Empty<GogArchiveLocalFinding>().ToLookup(finding => finding.Assignment?.ProductId));

    private static GogArchiveOverview Overview(GogArchiveAssignment[] assignments, GogArchivePackageReceipt[] receipts) => new(
        new(GogArchiveManifestStatus.Ready, ArchiveId: ArchiveId,
            Document: new(GogArchiveManifest.CurrentSchema, ArchiveId, [.. assignments])),
        receipts, [], new Dictionary<string, GogArchiveDirectoryObservation>());

    private static GogArchivePackageReceipt Receipt(GogArchiveAssignment assignment, string generation, string language) => new(
        GogArchivePackageReceipt.CurrentSchema, ArchiveId, generation, assignment, assignment.RelativePath, GogInstallPlatform.Linux,
        language, "group", "1", "revision", "payload",
        [new(generation + ".sh", 1, "digest", "provider", 1, default(LinuxFileSystemHelper.FileStamp))],
        GogArchiveReceiptEvidence.Provider, CheckedAt);
}
