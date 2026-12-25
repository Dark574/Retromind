using System.Net;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task F28K01_APreviouslySavedIncompleteOfferCannotAuthorizeRetirement()
    {
        using var fixture = new Fixture(recordChecks: true);
        var old = await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        await fixture.Publish("11", "2.0", "replacement", [old], platform: GogInstallPlatform.Linux);
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var target = GogArchiveTarget.Capture(fixture.Settings);
        var time = DateTimeOffset.UtcNow;
        var offer = new GogArchiveOffer(old.Platform, old.Language!, old.GroupId!, "unconfirmed",
            [new(old.Files[0].RelativePath, old.Files[0].Size, null)]);
        fixture.Checks.RecordOffers(target, overview.CheckBinding!, "1",
            [new("11", old.Platform, old.Language, old.GroupId, "unconfirmed", old.PackageRevision, "legacy",
                [old.GenerationId], old.GenerationId, GogArchiveUpdateStatus.Current, time, time, Offer: offer)]);
        var restored = Assert.Single(new GogArchiveCheckStore(fixture.Root.RootPath).ReadOffers(target, new HashSet<string> { "11" }));
        Assert.Null(restored.SucceededAt);
        Assert.Null(restored.Revision);
        Assert.Equal(GogArchiveApiEndpoint.Checksum, restored.CheckProblem?.Endpoint);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));
    }

    [Fact]
    public async Task F28K02_ACompleteSuccessorOfferAloneClearsTheDurableRollbackProtection()
    {
        using var fixture = new Fixture(recordChecks: true);
        var first = await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        await fixture.Publish("11", "2.0", "replacement", [first], platform: GogInstallPlatform.Linux);
        using var api = new Api(["11"], ["11"], checkStore: fixture.Checks);
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        await Observe("1.0", "original");
        await Observe("3.0", "a different complete offer");
        var restarted = new GogArchiveManifestStore(checks: new(fixture.Root.RootPath));
        await restarted.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(first)));
        await Observe("2.0", "replacement");
        restarted = new GogArchiveManifestStore(checks: new(fixture.Root.RootPath));
        await restarted.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.False(File.Exists(fixture.PartPath(first)));

        async Task Observe(string version, string contents)
        {
            api.AddProduct("11", "Game", [], api.Group("linux", "en", "fixture-group", version, api.Part("setup.sh", contents)));
            await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11", onlySelected: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28K03_RecentLibraryOfferCannotReplaceAChangedArchiveFileList(bool sameCount)
    {
        using var fixture = new Fixture();
        await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        using var api = new Api(["11"], ["11"]);
        var old = api.Part("setup.sh", "original", fileId: "file-1");
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "fixture-group", "1.0", old));
        await api.SignInAsync();
        Assert.NotNull(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Linux, "en", default));
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var checks = api.ChecksumsRequested;
        var unchanged = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11");
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(unchanged.Variants).Status);
        Assert.Equal(checks, api.ChecksumsRequested);

        var newPart = api.Part(sameCount ? "setup.sh" : "data.bin", "new part", fileId: "file-2");
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "fixture-group", "1.0",
            sameCount ? [newPart] : [newPart, old]));
        var changed = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11");
        var row = Assert.Single(changed.Variants);
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, row.Status);
        Assert.Equal(sameCount ? 1 : 2, row.ObservedOffer?.Files.Length);
        Assert.True(api.ChecksumsRequested > checks);
        var afterArchiveCheck = api.ChecksumsRequested;
        var current = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Linux, "en", default));
        Assert.Equal(sameCount ? 1 : 2, current.Files.Count);
        Assert.Equal(afterArchiveCheck, api.ChecksumsRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28K03_ReorderingCanReuseButMissingFileIdentityRequiresANewCheck(bool missingId)
    {
        using var fixture = new Fixture();
        await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        using var api = new Api(["11"], ["11"]);
        var first = api.Part("setup.sh", "original", fileId: "first");
        var second = api.Part("data.bin", "extra part", fileId: "second");
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "fixture-group", "1.0", first, second));
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.NotNull(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Linux, "en", default));
        var checks = api.ChecksumsRequested;
        var raw = System.Text.Json.JsonSerializer.SerializeToElement(second);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "fixture-group", "1.0", missingId
            ? new { downlink = raw.GetProperty("downlink").GetString(), size = raw.GetProperty("size").GetInt64() }
            : second, first));
        var result = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11");
        if (missingId)
            Assert.True(api.ChecksumsRequested > checks || Assert.Single(result.Variants).ObservedOffer == null);
        else
        {
            Assert.Equal(checks, api.ChecksumsRequested);
            Assert.Equal(2, Assert.Single(result.Variants).ObservedOffer?.Files.Length);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28K01_RestrictedPickerDoesNotReplaceTheLastCompleteObservation(bool earlierRollback)
    {
        using var fixture = new Fixture(recordChecks: true);
        var previous = await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        var replacement = await fixture.Publish("11", "2.0", "replacement", [previous], platform: GogInstallPlatform.Linux);
        var inUse = new GogArchiveManifestStore(checks: fixture.Checks, installerDirectoryInUse: (_, _) => true);
        await inUse.RunCleanupAsync(fixture.Settings, [], () => true);
        using var api = new Api(["11"], ["11"], checkStore: fixture.Checks);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "fixture-group", "1.0",
            api.Part("setup.sh", "original")));
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        if (earlierRollback)
        {
            var rollback = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11", onlySelected: true);
            Assert.Equal(previous.GenerationId, Assert.Single(rollback.Variants).MatchingGeneration);
        }

        api.Responses["/checksum/1"] = () => new(HttpStatusCode.NotFound);
        var incomplete = await api.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview,
            "11", onlySelected: true, includeCurrentDownload: true);
        Assert.Equal(GogArchivePlanKind.RestrictedArchiveOffer, Assert.Single(incomplete.Variants).Plan?.Kind);

        var observations = fixture.Checks.ReadOffers(GogArchiveTarget.Capture(fixture.Settings), new HashSet<string> { "11" });
        var row = Assert.Single(observations);
        Assert.NotEqual(row.AttemptedAt, row.SucceededAt);
        Assert.Equal(earlierRollback ? previous.GenerationId : null, row.MatchingGeneration);
        Assert.Equal(earlierRollback, row.SucceededAt >= replacement.VerifiedUtc);
        if (earlierRollback)
        {
            var restarted = new GogArchiveManifestStore(checks: new(fixture.Root.RootPath));
            await restarted.RunCleanupAsync(fixture.Settings, [], () => true);
            Assert.True(File.Exists(Path.Combine(fixture.Archive, previous.SourceDirectory, previous.Files[0].RelativePath)));
        }
    }

    [Theory]
    [InlineData("account")]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("interrupted")]
    [InlineData("whole-cache")]
    public async Task F28K02_RollbackProtectsTheExactPackageWhenTheDisplayCacheChanges(string interruption)
    {
        using var fixture = new Fixture(recordChecks: true);
        var first = await fixture.Publish("11", "1.0", "original", platform: GogInstallPlatform.Linux);
        await fixture.Publish("11", "2.0", "replacement", [first], platform: GogInstallPlatform.Linux);
        var control = await fixture.Publish("12", "1.0", "control old", platform: GogInstallPlatform.Linux);
        await fixture.Publish("12", "2.0", "control new", [control], platform: GogInstallPlatform.Linux);
        await fixture.Publish("22", "5.0", "other", platform: GogInstallPlatform.Linux);
        using var primary = new Api(["11"], ["11"], checkStore: fixture.Checks);
        primary.AddProduct("11", "Game", [], primary.Group("linux", "en", "fixture-group", "1.0",
            primary.Part("setup.sh", "original")));
        await primary.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var result = await primary.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "11", onlySelected: true);
        Assert.Equal(first.GenerationId, Assert.Single(result.Variants).MatchingGeneration);
        var display = Assert.Single(Directory.GetFiles(fixture.Root.GetPath("State", "GogArchiveChecks"), "products-0.json",
            SearchOption.AllDirectories));
        if (interruption is "missing" or "corrupt" or "whole-cache")
        {
            if (interruption == "missing") File.Delete(display);
            else if (interruption == "whole-cache") Directory.Delete(fixture.Root.GetPath("State", "GogArchiveChecks"), true);
            else File.WriteAllText(display, "fixture invalid JSON");
        }
        else
        {
            var cache = interruption == "interrupted" ? new GogArchiveCheckStore(fixture.Root.RootPath,
                beforePublish: () => throw new IOException("fixture interrupted display publication")) : fixture.Checks;
            using var secondary = new Api(["22"], ["22"], checkStore: cache);
            secondary.AddProduct("22", "Other", [], secondary.Group("linux", "en", "fixture-group", "5.0",
                secondary.Part("setup.sh", "other")));
            await secondary.SignInAsync("other");
            // Product 22 uses the same bucket as 11. It must not read account 1's offer.
            var target = GogArchiveTarget.Capture(fixture.Settings);
            await secondary.Inventory.CompareArchiveAsync(fixture.Store, fixture.Settings, overview, "22", onlySelected: true);
            var otherAccount = secondary.Inventory.ArchiveAccount(secondary.Inventory.ComparisonAccountGeneration);
            Assert.NotNull(otherAccount);
            Assert.Empty(cache.ReadOffers(target, new HashSet<string> { "11" }, account: otherAccount));
        }
        var restarted = new GogArchiveManifestStore(checks: new(fixture.Root.RootPath));
        await restarted.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.False(File.Exists(Path.Combine(fixture.Archive, control.SourceDirectory, control.Files[0].RelativePath)));
        Assert.True(File.Exists(Path.Combine(fixture.Archive, first.SourceDirectory, first.Files[0].RelativePath)));
    }
}
