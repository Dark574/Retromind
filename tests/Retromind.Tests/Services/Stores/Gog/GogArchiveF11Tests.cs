using System.Globalization;
using System.Net;
using System.Net.Http;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveF11Tests
{
    [Theory]
    [InlineData("network", GogArchiveCheckIssue.Network)]
    [InlineData("timeout", GogArchiveCheckIssue.Timeout)]
    [InlineData("json", GogArchiveCheckIssue.InvalidMetadata)]
    [InlineData("incomplete", GogArchiveCheckIssue.IncompleteMetadata)]
    [InlineData("http", GogArchiveCheckIssue.HttpError)]
    [InlineData("auth", GogArchiveCheckIssue.SignInRequired)]
    [InlineData("limit", GogArchiveCheckIssue.RateLimited)]
    public async Task InterruptedOrInvalidProductRequestRetainsItsCauseAndPriorSuccess(string scenario, object expectedIssue)
    {
        var expected = (GogArchiveCheckIssue)expectedIssue;
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11"], ["11"], checkStore: checks);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", "game")));
        root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Single((await Adopt(api, setup)).Items, item => item.Status == GogArchiveAdoptionStatus.Saved);
        var store = new GogArchiveManifestStore(checks: checks);
        var overview = await store.LoadOverviewAsync(setup.Settings);
        var target = GogArchiveTarget.Capture(setup.Settings);
        var counts = new DesktopDownloadWorkflow.ArchiveUpdateCounts();
        await Run();
        Assert.Equal(1, counts.Successful);
        var saved = Assert.Single(checks.ReadOffers(target, new HashSet<string> { "11" }));
        Assert.NotNull(saved.SucceededAt);
        var path = "/products/11";
        switch (scenario)
        {
            case "network": api.BeforeRequest = (p, _) => p == path ? Task.FromException(new HttpRequestException("private URL")) : Task.CompletedTask; break;
            case "timeout": api.BeforeRequest = (p, _) => p == path ? Task.FromException(new TaskCanceledException("private URL")) : Task.CompletedTask; break;
            case "json": api.Responses[path] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{", System.Text.Encoding.UTF8, "application/json") }; break;
            case "incomplete": api.Responses[path] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"11\"}", System.Text.Encoding.UTF8, "application/json") }; break;
            case "http": api.Failures[path] = HttpStatusCode.BadGateway; break;
            case "auth": api.Failures[path] = HttpStatusCode.Unauthorized; break;
            case "limit": api.Failures[path] = HttpStatusCode.TooManyRequests; break;
        }
        counts = new();
        await Run();
        Assert.Equal(1, counts.Processed);
        Assert.Equal(1, counts.Failed);
        Assert.Equal(0, counts.NotComparable);
        var restored = Assert.Single(new GogArchiveCheckStore(root.RootPath).ReadOffers(target, new HashSet<string> { "11" }));
        Assert.Equal(expected, restored.CheckProblem?.Issue);
        Assert.Equal(GogArchiveApiEndpoint.Product, restored.CheckProblem?.Endpoint);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
        await model.LoadAssignments.ExecuteAsync(null);
        var displayed = Assert.Single(Assert.Single(model.OverviewProducts).Variants);
        Assert.Equal(GogArchiveUpdateStatus.Current, displayed.Status);
        Assert.True(displayed.HasProviderError);

        api.BeforeRequest = null;
        api.Responses.Clear();
        api.Failures.Clear();
        counts = new();
        await Run();
        await model.RefreshArchiveOffersAsync(new HashSet<string> { "11" });
        Assert.Equal(1, counts.Successful);
        Assert.False(Assert.Single(Assert.Single(model.OverviewProducts).Variants).HasProviderError);

        Task<GogArchiveComparison> Run() => api.Inventory.CompareArchiveAsync(store, setup.Settings, overview,
            productCompared: product => { counts.Record(product.Variants); return Task.CompletedTask; });
    }

    [Fact]
    public async Task AFamilyOf31AndUnverifiedLocalBindingHaveIndependentResultsAndFilters()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        var family = Enumerable.Range(100, 31).Select(id => id.ToString()).ToArray();
        using var api = new Api([.. family, "999"], ["100", "999"], checkStore: checks);
        foreach (var id in family)
        {
            api.AddProduct(id, "Product " + id, id == "100" ? family[1..] : [],
                api.Group("linux", "en", "one", "4.6.2", api.Part(id + ".sh", id)));
            root.CreateFile("archive/Family/" + id + ".sh", id);
        }
        api.AddProduct("999", "Local only", []);
        root.CreateFile("archive/Local/setup_local.sh", "unknown");
        var setup = await Prepare(root, api, [.. family.Select(id => new GogArchiveAssignment(id, "Product " + id, "Family",
            id == "100" ? null : "100")), new GogArchiveAssignment("999", "Local only", "Local", InstallerSets: [new("Local", "setup_local.sh")])]);
        Assert.Equal(31, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var store = new GogArchiveManifestStore(checks: checks);
        var overview = await store.LoadOverviewAsync(setup.Settings);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
        await model.LoadAssignments.ExecuteAsync(null);
        var counts = new DesktopDownloadWorkflow.ArchiveUpdateCounts();
        var requests = api.RequestPaths.Count;
        api.AddProduct("100", "Product 100", family[1..], api.Group("linux", "en", "one", "4.6.2",
            api.Part("100.sh", "100", checksum: false)));
        await Run();
        Assert.Equal(32, counts.Processed);
        Assert.Equal(30, counts.Successful);
        Assert.Equal(1, counts.Failed);
        Assert.Equal(1, counts.NotComparable);
        Assert.DoesNotContain("/products/999", api.RequestPaths.Skip(requests));
        await model.RefreshArchiveOffersAsync();
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "MetadataError");
        Assert.Equal("100", Assert.Single(model.OverviewProducts).Id);
        Assert.Contains(GogArchiveStrings.DescribeCheckProblem(new(GogArchiveCheckIssue.MissingChecksumLink)),
            Assert.Single(model.OverviewProducts.Single().Variants).CheckSummary);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "NotComparable");
        Assert.Equal("999", Assert.Single(model.OverviewProducts).Id);
        Assert.True(Assert.Single(model.OverviewProducts.Single().Variants).HasNoComparisonBasis);

        counts = new();
        api.AddProduct("100", "Product 100", family[1..], api.Group("linux", "en", "one", "4.6.2", api.Part("100.sh", "100")));
        api.AddProduct("101", "Product 101", [], api.Group("linux", "en", "one", "4.6.3", api.Part("101.sh", "updated")));
        api.AddProduct("102", "Product 102", [], api.Group("linux", "en", "one", "4.6.2", api.Part("102.sh", "102", checksum: false)));
        await Run();
        Assert.Equal(30, counts.Successful);
        Assert.Equal(1, counts.Found);
        Assert.Equal(1, counts.Failed);
        await model.RefreshArchiveOffersAsync();
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "MetadataError");
        Assert.Equal("102", Assert.Single(model.OverviewProducts).Id);
        model.StatusFilter = model.OverviewStatusOptions.Single(option => option.Key == "UpdateAvailable");
        Assert.Equal("101", Assert.Single(model.OverviewProducts).Id);

        Task<GogArchiveComparison> Run() => api.Inventory.CompareArchiveAsync(store, setup.Settings, overview,
            productCompared: product => { counts.Record(product.Variants); return Task.CompletedTask; });
    }

    [Theory]
    [InlineData("de-DE", "1 Prüfung fehlgeschlagen", "2 Prüfungen fehlgeschlagen", "1 Variantenupdate gefunden")]
    [InlineData("en-US", "1 check failed", "2 checks failed", "1 variant update found")]
    public void CountUsesExclusiveProductOutcomesAndLocalizedVariantAndJobCounts(string culture, string one, string two, string found)
    {
        var original = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo(culture);
            var counts = new DesktopDownloadWorkflow.ArchiveUpdateCounts();
            var fail = new GogArchiveVariantComparison("11", GogInstallPlatform.Linux, "en", GogArchiveUpdateStatus.Unverifiable)
                { Problem = new(GogArchiveCheckIssue.Network) };
            var update = new GogArchiveVariantComparison("11", GogInstallPlatform.Windows, "en", GogArchiveUpdateStatus.UpdateAvailable);
            counts.Record([fail, update, update]);
            counts.Record([fail]);
            Assert.Equal(1, counts.Processed);
            Assert.Equal(1, counts.Found);
            Assert.Equal(1, counts.Failed);
            Assert.Contains(one, counts.Describe(1, false));
            Assert.Contains(found, counts.Describe(1, false));
            counts.Record([fail with { ProductId = "22" }]);
            Assert.Contains(two, counts.Describe(3, false));
            Assert.Equal(2, counts.Processed);
        }
        finally { Strings.Culture = original; }
    }
}
