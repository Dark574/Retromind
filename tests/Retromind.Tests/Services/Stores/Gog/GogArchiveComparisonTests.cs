using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using Context = Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests.Context;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveComparisonTests(ITestOutputHelper output)
{
    [Fact]
    public async Task IncompleteGroupStillMakesTheArchivedVariantAmbiguous()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        var main = api.Group("windows", "en", "selected", "1.0",
            api.Part("setup.exe", "game"), api.Part("setup-1.bin", "part one"));
        api.AddProduct("123", "Game", [], main);
        var setup = await AdoptWindows(root, api);
        api.AddProduct("123", "Game", [], main,
            api.Group("windows", " EN ", "incomplete", "2.0", new { id = "other", size = 4 }));
        api.RequestPaths.Clear();

        var comparison = Assert.Single((await Compare(api, setup)).Variants);

        output.WriteLine(JsonSerializer.Serialize(new
        {
            comparison.Language, comparison.Platform, comparison.Status, api.RequestPaths
        }));
        Assert.Equal("en", comparison.Language);
        Assert.Equal(GogInstallPlatform.Windows, comparison.Platform);
        Assert.Equal(GogArchiveUpdateStatus.Ambiguous, comparison.Status);
        Assert.Equal(["/account/getFilteredProducts", "/user/data/games", "/products/123"], api.RequestPaths);
    }

    [Theory]
    [InlineData("md5", GogArchiveUpdateStatus.UpdateAvailable)]
    [InlineData("label", GogArchiveUpdateStatus.Current)]
    [InlineData("reorder", GogArchiveUpdateStatus.Current)]
    [InlineData("ids-and-urls", GogArchiveUpdateStatus.Current)]
    [InlineData("added", GogArchiveUpdateStatus.UpdateAvailable)]
    [InlineData("removed", GogArchiveUpdateStatus.UpdateAvailable)]
    [InlineData("renamed", GogArchiveUpdateStatus.UpdateAvailable)]
    [InlineData("missing-checksum", GogArchiveUpdateStatus.Unverifiable)]
    [InlineData("possible", GogArchiveUpdateStatus.PossibleChange)]
    [InlineData("ambiguous", GogArchiveUpdateStatus.Ambiguous)]
    [InlineData("variant-removed", GogArchiveUpdateStatus.NotOffered)]
    [InlineData("empty-offer", GogArchiveUpdateStatus.NotOffered)]
    [InlineData("missing-language", GogArchiveUpdateStatus.Unverifiable)]
    [InlineData("missing-platform", GogArchiveUpdateStatus.Unverifiable)]
    [InlineData("conflicting-count", GogArchiveUpdateStatus.Unverifiable)]
    [InlineData("no-installer-list", GogArchiveUpdateStatus.Unverifiable)]
    public async Task ComparesCompleteUnorderedNamesSizesAndDigestsWithinTheExactVariant(string change, object expectedStatus)
    {
        var expected = (GogArchiveUpdateStatus)expectedStatus;
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        var oldExe = api.Part("setup.exe", "game");
        var oldBin = api.Part("setup-1.bin", "part one");
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "g1", "1.0", oldExe, oldBin));
        var setup = await AdoptWindows(root, api);
        var currentExe = api.Part("setup.exe", change is "md5" or "possible" ? "next" : "game");
        var currentBin = api.Part(change == "renamed" ? "renamed.bin" : "setup-1.bin", "part one",
            checksum: change is not ("missing-checksum" or "possible"));
        object[] files = change switch
        {
            "added" => [currentExe, currentBin, api.Part("setup-2.bin", "part two")],
            "removed" => [currentExe],
            "reorder" => [oldBin, oldExe],
            "label" => [oldExe, oldBin],
            _ => [currentExe, currentBin]
        };
        var lang = change switch { "variant-removed" => "de", "missing-language" => "", _ => "en" };
        var platform = change == "missing-platform" ? "" : "windows";
        var group = api.Group(platform, lang, change == "ids-and-urls" ? "g2" : "g1", change == "label" ? "2025.9" : "1.0", files);
        if (change == "conflicting-count")
            group = new { os = platform, language = lang, id = "g1", files, count = 3 };
        api.AddProduct("123", "Game", [], change switch
        {
            "empty-offer" => [],
            "ambiguous" => [group, api.Group("windows", "en", "competitor", "1.1", currentExe)],
            _ => [group]
        });
        if (change == "no-installer-list")
            api.Responses["/products/123"] = () => Json("""{"id":"123","downloads":{}}""");

        var result = await Compare(api, setup);
        var comparison = Assert.Single(result.Variants);
        Assert.Equal(expected, comparison.Status);
        Assert.Equal("en", comparison.Language);
        Assert.Equal(GogInstallPlatform.Windows, comparison.Platform);
        if (expected == GogArchiveUpdateStatus.UpdateAvailable)
        {
            var plan = Assert.IsType<GogArchiveUpdatePlan>(comparison.Plan);
            Assert.Equal(GogArchivePlanKind.ReplaceDifferentPackage, plan.Kind);
            Assert.Single(plan.GenerationIds);
            Assert.Equal(files.Length, plan.Offer.Files.Length);
            Assert.All(plan.Offer.Files, part => Assert.Equal(32, part.Md5?.Length));
        }
        else
            Assert.Null(comparison.Plan);
        if (change == "label")
            Assert.Equal("2025.9", comparison.CurrentVersion);
        if (change is "ambiguous" or "variant-removed" or "empty-offer")
            Assert.Equal(0, result.Metrics.DownlinkRequests);
    }

    [Fact]
    public async Task ACurrentGenerationSuppressesTheUpdateAndDlcAndIdenticalLanguagesRemainIndependent()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123", "124", "125"], ["123", "125"]);
        var original = api.Part("setup.exe", "old!");
        var updated = api.Part("setup.exe", "new!");
        var extra = api.Part("dlc.exe", "extra");
        root.CreateFile("archive/Game/Older/setup.exe", "old!");
        root.CreateFile("archive/Game/Latest/setup.exe", "new!");
        root.CreateFile("archive/Game/dlc.exe", "extra");
        api.AddProduct("123", "Game", ["124"], api.Group("windows", "en", "en", "1", original));
        api.AddProduct("124", "DLC", [], api.Group("windows", "en", "extras", "1", extra));
        api.AddProduct("125", "New purchase", [], api.Group("windows", "en", "offer", "1", api.Part("new.exe", "new")));
        var setup = await Prepare(root, api, new("123", "Game", "Game"), new("124", "DLC", "Game", "123"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var english = api.Group("windows", "en", "en", "1", updated);
        var german = api.Group("windows", "de", "de", "1", updated);
        // Establish each receipt from a provider response that identifies its language unambiguously.
        api.AddProduct("123", "Game", ["124"], english);
        Saved(await Adopt(api, setup));
        api.AddProduct("123", "Game", ["124"], german);
        Saved(await Adopt(api, setup));
        api.AddProduct("123", "Game", ["124"], english, german);
        var replacement = api.Part("dlc.exe", "other");
        api.AddProduct("124", "DLC", [], api.Group("windows", "en", "extras", "1", replacement));

        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Single(overview.Directories);
        Assert.Equal(4, overview.ReceiptReads);
        Assert.Equal(2, overview.Receipts.Count(receipt => receipt.Assignment.ProductId == "123" && receipt.Language == "en"));
        var result = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        Assert.Equal(GogArchiveComparisonStatus.Complete, result.Status);
        Assert.Equal(2, result.Variants.Count(row => row.ProductId == "123" && row.Status == GogArchiveUpdateStatus.Current));
        var dlc = Assert.Single(result.Variants, row => row.ProductId == "124");
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, dlc.Status);
        Assert.Equal("123", dlc.Plan!.BaseProductId);
        Assert.Equal("Game", dlc.Plan.RelativeDirectory);
        Assert.Equal(2, result.Metrics.ProductRequests);
        Assert.Equal(2, result.Metrics.DownlinkRequests); // The two languages share one metadata resolution.
        Assert.Equal(2, result.Metrics.ChecksumRequests);
        Assert.Contains(result.AccountProducts, product => product.Id == "125" && product.Title == "New purchase");
        Assert.DoesNotContain(result.Variants, row => row.ProductId == "125");

        var selected = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview, extraProductId: "125");
        var newOffer = Assert.Single(selected.Variants, row => row.ProductId == "125");
        Assert.Equal(GogArchiveUpdateStatus.OfferWithoutReceipt, newOffer.Status);
        Assert.Equal(GogArchivePlanKind.ArchiveCurrentOffer, newOffer.Plan!.Kind);
        Assert.Null(newOffer.Plan.RelativeDirectory);
        Assert.Equal(2, overview.Manifest.Assignments.Length);
    }

    [Fact]
    public async Task EmptyOfflineOverviewAndManualOrHistoricalRecordsHaveDistinctStatuses()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123", "124"], ["123", "124"]);
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        var empty = await store.LoadOverviewAsync(settings);
        Assert.Equal(GogArchiveManifestStatus.Missing, empty.Manifest.Status);
        Assert.Empty(empty.Receipts);
        Assert.Empty(empty.Directories);
        var loggedOut = await api.Inventory.CompareArchiveAsync(store, settings, empty);
        Assert.Equal(GogArchiveComparisonStatus.SignInRequired, loggedOut.Status);
        Assert.Equal(0, api.MetadataRequests);

        const string historical = "ancient";
        var legacyRevision = new string('A', 64);
        var legacy = new GogInstallerPayload(1, legacyRevision,
            [new("setup.sh", historical.Length, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(historical))))]);
        root.CreateFile("archive/Old/setup.sh", historical);
        root.CreateFile($"archive/Old/.retromind-gog-123-linux-{legacyRevision}", string.Empty);
        root.CreateFile($"archive/Old/.retromind-gog-payload-v1-{legacyRevision}.json", JsonSerializer.Serialize(legacy));
        root.CreateDirectory("archive/Manual");
        api.AddProduct("123", "Old", [], api.Group("linux", "en", "current", "1", api.Part("setup.sh", "new")));
        api.AddProduct("124", "Manual", [], api.Group("windows", "en", "current", "1", api.Part("setup.exe", "new")));
        var setup = await Prepare(root, api, new("123", "Old", "Old"), new("124", "Manual", "Manual"),
            new("125", "Unowned", "Manual", "124"));
        var scan = await api.Inventory.ScanAsync(setup.Settings);
        var package = Assert.Single(scan.Directories.Single(dir => dir.RelativePath == "Old").Packages,
            item => item.Evidence == GogArchiveEvidence.Historical);
        var historicalReceipt = Saved(await Adopt(api, setup, new("Old", package)));
        await api.Auth.SignOutAsync(forgetPersistentToken: false);

        var requests = api.MetadataRequests;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(requests, api.MetadataRequests);
        Assert.Equal(3, vm.OverviewProducts.Count);
        Assert.All(vm.OverviewProducts.SelectMany(row => row.Variants), row => Assert.Equal(GogArchiveUpdateStatus.Unchecked, row.Status));
        vm.TitleSearch = "manual";
        Assert.Equal(2, vm.OverviewProducts.Count);
        vm.TitleSearch = "old";
        Assert.Equal("123", Assert.Single(vm.OverviewProducts).Id);
        var details = Assert.Single(vm.SelectedOverviewGeneration!.Files);
        Assert.Equal(GogArchiveReceiptEvidence.Historical, vm.SelectedOverviewGeneration.Receipt!.Evidence);
        Assert.Equal("setup.sh", details.Name);
        Assert.Equal(historicalReceipt.Files[0].Sha256, details.Sha256);
        Assert.Null(vm.SelectedOverviewGeneration.TotalSize);
        Assert.Equal(GogArchivePresenceState.Complete, Assert.Single(vm.InstallerPresence["123"]).State);

        await api.SignInAsync();
        var result = await Compare(api, setup);
        Assert.Equal(GogArchiveUpdateStatus.NotInAccount, Assert.Single(result.Variants, row => row.ProductId == "125").Status);
        var old = Assert.Single(result.Variants, row => row.ProductId == "123");
        Assert.Equal(GogArchiveUpdateStatus.OfferWithoutReceipt, old.Status);
        Assert.Equal(historicalReceipt.GenerationId, Assert.Single(old.Plan!.GenerationIds));
        Assert.False(vm.InstallerPresence.HasCompleteOffer(old.Plan));
        Assert.Equal(GogArchiveUpdateStatus.OfferWithoutReceipt, Assert.Single(result.Variants, row => row.ProductId == "124").Status);
    }

    [Fact]
    public async Task OverviewKeepsProblemsAndRejectsReceiptsFromAnEarlierOrConflictingAssignment()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123", "124"], ["123"]);
        api.AddProduct("123", "Game", ["124"], api.Group("windows", "en", "main", "1", api.Part("setup.exe", "game")));
        api.AddProduct("124", "DLC", [], api.Group("windows", "en", "main", "1", api.Part("extra.exe", "dlc")));
        root.CreateFile("archive/Game/setup.exe", "game");
        root.CreateFile("archive/Game/extra.exe", "dlc");
        root.CreateDirectory("archive/Corrected");
        var setup = await Prepare(root, api, new("123", "Game", "Game"), new("124", "DLC", "Game", "123"));
        var initially = await Adopt(api, setup);
        var receipt = Assert.Single(initially.Items, item => item.Receipt?.Assignment.ProductId == "123").Receipt!;
        var receiptJson = await File.ReadAllTextAsync(root.GetPath("archive", "Game", receipt.FileName));
        const string prefix = GogArchivePackageReceipt.Prefix;
        root.CreateFile($"archive/Game/{prefix}damaged.json", "{");
        root.CreateFile($"archive/Game/{prefix}future.json", """{"schemaVersion":87}""");
        root.CreateFile($"archive/Game/{prefix}foreign.json", receiptJson.Replace(receipt.ArchiveId, Guid.NewGuid().ToString("N")));
        root.CreateFile($"archive/Game/{prefix}conflicting.json", receiptJson);
        var corrected = await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot,
            new("124", "DLC", "Corrected", "123"));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(6, overview.ReceiptReads);
        Assert.Equal("123", Assert.Single(overview.Receipts).Assignment.ProductId);
        Assert.Equal(new[] { GogArchiveReceiptProblem.Damaged, GogArchiveReceiptProblem.UnsupportedVersion,
            GogArchiveReceiptProblem.ForeignArchive, GogArchiveReceiptProblem.Conflicting, GogArchiveReceiptProblem.PreviousAssignment },
            overview.Issues.Select(issue => issue.Problem).Order().ToArray());

        var removed = await setup.Store.RemoveAsync(setup.Settings, corrected, "124");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, removed.Status);
        Assert.Contains((await setup.Store.LoadOverviewAsync(setup.Settings)).Issues,
            issue => issue is { Problem: GogArchiveReceiptProblem.PreviousAssignment, ProductId: "124" });
        Directory.Move(root.GetPath("archive"), root.GetPath("moved"));
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing, (await setup.Store.LoadOverviewAsync(setup.Settings)).Manifest.Status);
        root.CreateDirectory("archive");
        Assert.Equal(GogArchiveManifestStatus.VolumeDifferent, (await setup.Store.LoadOverviewAsync(setup.Settings)).Manifest.Status);
    }

    [Theory]
    [InlineData("/account/getFilteredProducts", 401, GogArchiveComparisonStatus.AccessDenied)]
    [InlineData("/user/data/games", 403, GogArchiveComparisonStatus.AccessDenied)]
    [InlineData("/products/123", 403, GogArchiveComparisonStatus.AccessDenied)]
    [InlineData("/products/123", 404, GogArchiveComparisonStatus.Partial)]
    [InlineData("/products/123", 503, GogArchiveComparisonStatus.Partial)]
    [InlineData("/checksum/1", 503, GogArchiveComparisonStatus.Partial)]
    public async Task MissingPermissionsAndFailedMetadataAreNeverReportedAsRemoved(string endpoint, int status,
        object expectedStatus)
    {
        var expected = (GogArchiveComparisonStatus)expectedStatus;
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "group", "1", api.Part("setup.exe", "game"),
            api.Part("setup-1.bin", "part one")));
        var setup = await AdoptWindows(root, api);
        api.Failures[endpoint] = (HttpStatusCode)status;
        var result = await Compare(api, setup);
        Assert.Equal(expected, result.Status);
        Assert.All(result.Variants, row => Assert.Equal(GogArchiveUpdateStatus.Unverifiable, row.Status));
    }

    [Theory]
    [InlineData("/account/getFilteredProducts")]
    [InlineData("/user/data/games")]
    [InlineData("/products/123")]
    [InlineData("/downlink/1")]
    [InlineData("/checksum/1")]
    public async Task RateLimitWithRetryAfterStopsWorkAndSuppressesAnotherImmediateRun(string endpoint)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "group", "1", api.Part("setup.exe", "game"),
            api.Part("setup-1.bin", "part one")));
        var setup = await AdoptWindows(root, api);
        api.Responses[endpoint] = () => new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) }
        };
        var result = await Compare(api, setup);
        Assert.Equal(GogArchiveComparisonStatus.RateLimited, result.Status);
        Assert.True(result.RetryAt > DateTimeOffset.UtcNow);
        Assert.Equal(endpoint, api.RequestPaths[^1]);
        Assert.Empty(result.Variants);
        var again = await Compare(api, setup);
        Assert.Equal(GogArchiveComparisonStatus.RateLimited, again.Status);
        Assert.Equal(result.RetryAt, again.RetryAt);
        Assert.Equal(0, again.Metrics.Requests);
    }

    [Theory]
    [InlineData("downlink")]
    [InlineData("checksum")]
    public async Task TheMetadataReaderDoesNotFollowInstallerRedirectsOrConsumeBinaryBodies(string endpoint)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "group", "1", api.Part("setup.exe", "game"),
            api.Part("setup-1.bin", "part one")));
        var setup = await AdoptWindows(root, api);
        api.Responses[$"/{endpoint}/1"] = () => new(endpoint == "downlink" ? HttpStatusCode.Redirect : HttpStatusCode.OK)
        {
            Headers = { Location = new Uri("https://cdn.example.invalid/files/1/setup.exe") },
            Content = new InstallerBody()
        };
        var result = await Compare(api, setup);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, Assert.Single(result.Variants).Status);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AdoptionAndUpdateComparisonUseTheChecksumSizeForRoundedOffers()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        var content = new string('a', 1_014_992);
        root.CreateFile("archive/Game/setup.exe", content);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup.exe", content, catalogSize: 1_048_576)));
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));

        var receipt = Saved(await Adopt(api, setup));
        var result = await Compare(api, setup);

        var part = Assert.Single(receipt.Files);
        Assert.Equal(1_014_992, part.Size);
        Assert.Equal(1_014_992, part.ProviderSize);
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(result.Variants).Status);
    }

    [Theory]
    [InlineData("windows", "setup.exe", 320, 1_048_576L, 1_014_992L)]
    [InlineData("windows", "setup-1.bin", 43_370, 4_293_918_720L, 4_294_967_294L)]
    [InlineData("windows", "setup-2.bin", 19_308, 1_917_845_504L, 1_918_100_000L)]
    [InlineData("linux", "setup.sh", 62_049, 6_204_424_192L, 6_205_000_000L)]
    [InlineData("linux", "setup_large.sh", 183_256, 18_083_741_696L, 18_084_487_137L)]
    public async Task AcceptsLiveSizedXmlChecksumWithGogBinaryMediaType(string platform, string name,
        int documentSize, long catalogSize, long exactSize)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        root.CreateDirectory("archive/Game");
        api.AddProduct("123", "Game", [], api.Group(platform, "en", "en1", "1",
            api.Part(name, "fixture", catalogSize: catalogSize)));
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        var checksumPath = $"/checksums/{name}.xml";
        const string md5 = "41BEBE5F3C4183F0B88F4DAE4D7B5B1D";
        var header = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><file name=\"{name}\" md5=\"{md5}\" total_size=\"{exactSize}\">";
        const string footer = "</file>";
        var xml = header + new string(' ', documentSize - header.Length - footer.Length) + footer;
        api.Responses["/downlink/1"] = () => MetadataDownlink(name, checksumPath);
        api.Responses[checksumPath] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(xml, Encoding.UTF8, "binary/octet-stream")
        };

        var result = await Compare(api, setup);

        var row = Assert.Single(result.Variants);
        Assert.Equal(GogArchiveUpdateStatus.OfferWithoutReceipt, row.Status);
        var part = Assert.Single(row.Plan!.Offer.Files);
        Assert.Equal(name, part.Name);
        Assert.Equal(exactSize, part.Size);
        Assert.Equal(md5, part.Md5);
        Assert.Equal(1, result.Metrics.ChecksumRequests);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/checksums/other.exe.xml", 320, 1_048_576L)]
    [InlineData("/checksums/setup.exe.xml", GogInstallService.MaxChecksumMetadataBytes + 1, 18_083_741_696L)]
    [InlineData("/checksums/setup.exe.xml", 320, 320L)]
    public async Task LeavesBinaryContentUnreadOutsideTheChecksumDocumentGuards(
        string checksumPath, int documentSize, long catalogSize)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        root.CreateDirectory("archive/Game");
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup.exe", "fixture", catalogSize: catalogSize)));
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        api.Responses["/downlink/1"] = () => MetadataDownlink("setup.exe", checksumPath);
        api.Responses[checksumPath] = () => new(HttpStatusCode.OK)
        {
            Content = new InstallerBody("binary/octet-stream", documentSize)
        };

        var result = await Compare(api, setup);

        var row = Assert.Single(result.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, row.Status);
        Assert.Null(row.Plan);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("range")]
    [InlineData("disposition")]
    [InlineData("encoding")]
    [InlineData("unknown-length")]
    [InlineData("other-mime")]
    public async Task LargerChecksumAllowanceDoesNotReadAmbiguousBinaryResponses(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        root.CreateDirectory("archive/Game");
        api.AddProduct("123", "Game", [], api.Group("linux", "en", "group", "1",
            api.Part("setup.sh", "fixture", catalogSize: 18_083_741_696L)));
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        const string checksumPath = "/checksums/setup.sh.xml";
        api.Responses["/downlink/1"] = () => MetadataDownlink("setup.sh", checksumPath);
        api.Responses[checksumPath] = () =>
        {
            var response = new HttpResponseMessage(scenario == "redirect" ? HttpStatusCode.Redirect : HttpStatusCode.OK)
            {
                Content = new InstallerBody(scenario == "other-mime" ? "application/octet-stream" : "binary/octet-stream",
                    scenario == "unknown-length" ? null : 183_256)
            };
            switch (scenario)
            {
                case "redirect": response.Headers.Location = new Uri("https://cdn.example.invalid/files/setup.sh"); break;
                case "range": response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 183_255, 18_083_741_696L); break;
                case "disposition": response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment"); break;
                case "encoding": response.Content.Headers.ContentEncoding.Add("gzip"); break;
            }
            return response;
        };
        var result = await Compare(api, setup);
        var row = Assert.Single(result.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, row.Status);
        Assert.Null(row.Plan);
        Assert.True(row.Problem?.IsFailure);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CatalogSizeDoesNotReplaceMissingExactSizeInUpdateComparison()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "group", "1", api.Part("setup.exe", "game"),
            api.Part("setup-1.bin", "part one")));
        var setup = await AdoptWindows(root, api);
        var md5 = Convert.ToHexString(MD5.HashData("game"u8));
        api.Responses["/checksum/1"] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"<file md5=\"{md5}\"/>", Encoding.UTF8, "application/xml")
        };

        var result = await Compare(api, setup);

        var variant = Assert.Single(result.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, variant.Status);
        Assert.Null(variant.Plan);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("manifest")]
    [InlineData("receipt")]
    [InlineData("cancellation")]
    public async Task ChangedSnapshotsAndCancellationNeverPublishAnOutdatedComparison(string change)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "group", "1", api.Part("setup.exe", "game"),
            api.Part("setup-1.bin", "part one")));
        var setup = await AdoptWindows(root, api);
        using var cancel = new CancellationTokenSource();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeRequest = async (path, ct) =>
        {
            if (path == "/checksum/1")
            {
                reached.SetResult();
                await release.Task.WaitAsync(ct);
            }
        };
        var compare = Compare(api, setup, cancel.Token);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (change)
            {
                case "account":
                    await api.Auth.SignOutAsync(forgetPersistentToken: true);
                    await api.SignInAsync("other");
                    break;
                case "manifest":
                    root.CreateDirectory("archive/Corrected");
                    await GogArchiveManifestTests.Save(setup.Store, setup.Settings, setup.Snapshot, new("123", null, "Corrected"));
                    break;
                case "receipt":
                    var path = Assert.Single(ReceiptPaths(root));
                    var mtime = File.GetLastWriteTimeUtc(path);
                    var body = await File.ReadAllTextAsync(path);
                    await File.WriteAllTextAsync(path, body.Replace("\n", "\t", StringComparison.Ordinal));
                    File.SetLastWriteTimeUtc(path, mtime);
                    break;
                case "cancellation":
                    cancel.Cancel();
                    break;
            }
        }
        finally { release.TrySetResult(); }
        if (change == "cancellation")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compare);
            Assert.Equal("/checksum/1", api.RequestPaths[^1]);
            return;
        }

        var result = await compare;
        Assert.Equal(change == "account" ? GogArchiveComparisonStatus.AccountChanged : GogArchiveComparisonStatus.ArchiveChanged,
            result.Status);
        Assert.Empty(result.Variants);
        Assert.Empty(result.AccountProducts);
    }

    [Fact]
    public async Task DesktopReportsProgressAndAllowsCancellationDuringASequentialRequest()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        api.AddProduct("123", "Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup.exe", "game"), api.Part("setup-1.bin", "part one")));
        var setup = await AdoptWindows(root, api);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);

        var pendingRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeRequest = async (path, ct) =>
        {
            if (path == "/checksum/1")
            {
                pendingRequest.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };
        var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(vm.OverviewStatus) && vm.OverviewStatus.Contains(" / ", StringComparison.Ordinal))
                progress.TrySetResult();
        };

        var product = Assert.Single(vm.ArchiveRows);
        Assert.True(vm.CompareProductInstallers.CanExecute(product));
        var comparison = vm.CompareProductInstallers.ExecuteAsync(product);
        await Task.WhenAll(pendingRequest.Task, progress.Task).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.IsTargetLocked);
        Assert.False(vm.CompareProductInstallers.CanExecute(product));
        Assert.True(vm.Cancel.CanExecute(null));
        vm.Cancel.Execute(null);
        await comparison.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(vm.IsTargetLocked);
        Assert.False(vm.Cancel.CanExecute(null));
        Assert.Equal("/checksum/1", api.RequestPaths[^1]);
        Assert.DoesNotContain(vm.OverviewProducts.SelectMany(row => row.Variants),
            row => row.Status == GogArchiveUpdateStatus.UpdateAvailable);
    }

    [Fact]
    public async Task MeasuredOverviewAndNetworkComparisonDoNotReadOrChangeAnyPayload()
    {
        using var root = new TemporaryDirectory();
        const int baseCount = 96, dlcCount = 32;
        var bases = Enumerable.Range(1000, baseCount).Select(value => value.ToString()).ToArray();
        var dlcs = Enumerable.Range(2000, dlcCount).Select(value => value.ToString()).ToArray();
        using var api = new Api([.. bases, .. dlcs], bases);
        var assignments = new List<GogArchiveAssignment>();
        var payloads = new List<string>();
        foreach (var (id, index) in bases.Select((id, index) => (id, index)))
        {
            var folder = $"Game {id}";
            var windows = api.Group("windows", "en", "main", "1", api.Part($"{id}.exe", id),
                api.Part($"{id}.bin", new string('a', 8192)));
            payloads.Add(root.CreateFile($"archive/{folder}/{id}.exe", id));
            payloads.Add(root.CreateFile($"archive/{folder}/{id}.bin", new string('a', 8192)));
            payloads.Add(root.CreateFile($"archive/{folder}/MOD.exe", "user content"));
            assignments.Add(new(id, folder, folder));
            if (index >= dlcCount)
            {
                api.AddProduct(id, folder, [], windows);
                continue;
            }
            var dlc = dlcs[index];
            var linux = api.Group("linux", "de", "native", "1", api.Part($"{id}.sh", "native"));
            api.AddProduct(id, folder, [dlc], windows, linux);
            api.AddProduct(dlc, $"DLC {dlc}", [], api.Group("windows", "en", "extra", "1", api.Part($"{dlc}.exe", "extra")));
            payloads.Add(root.CreateFile($"archive/{folder}/{id}.sh", "native"));
            payloads.Add(root.CreateFile($"archive/{folder}/{dlc}.exe", "extra"));
            assignments.Add(new(dlc, $"DLC {dlc}", folder, id));
        }
        var setup = await Prepare(root, api, assignments.ToArray());
        var adopted = await Adopt(api, setup);
        Assert.Equal(160, adopted.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var before = SnapshotEverything(root);
        var requests = api.MetadataRequests;
        var baseline = GC.GetTotalMemory(forceFullCollection: false);
        var highest = baseline;
        var clock = Stopwatch.StartNew();
        using var monitor = new GogArchiveManifestTests.OpenMonitor(payloads);
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var readTime = clock.Elapsed;
        Assert.False(monitor.HasActivity());
        Assert.Equal(requests, api.MetadataRequests);
        Assert.Equal(128, overview.Manifest.Assignments.Length);
        Assert.Equal(96, overview.Directories.Count);
        Assert.Equal(160, overview.ReceiptReads);
        highest = Math.Max(highest, GC.GetTotalMemory(forceFullCollection: false));
        var progress = new InlineProgress<GogArchiveComparisonProgress>(_ => highest = Math.Max(highest, GC.GetTotalMemory(false)));
        var result = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview, progress: progress);
        clock.Stop();
        Assert.False(monitor.HasActivity());
        Assert.Equal(GogArchiveComparisonStatus.Complete, result.Status);
        Assert.Equal(160, result.Variants.Count);
        Assert.All(result.Variants, item => Assert.Equal(GogArchiveUpdateStatus.Current, item.Status));
        Assert.Equal(new[] { 1, 1, 128, 256, 256 }, new[] { result.Metrics.LibraryRequests, result.Metrics.OwnershipRequests,
            result.Metrics.ProductRequests, result.Metrics.DownlinkRequests, result.Metrics.ChecksumRequests });
        Assert.Equal(result.Metrics.Requests, api.MetadataRequests - requests);
        using (File.OpenRead(payloads[0])) { }
        Assert.True(monitor.HasActivity());
        Assert.Equal(before, SnapshotEverything(root));
        output.WriteLine($"128 products; 160 variants and generations; 160 receipt reads from 96 folders; zero payload opens/hash passes/bytes; " +
            $"{result.Metrics.Requests} GOG metadata requests; overview {readTime.TotalMilliseconds:F2} ms, " +
            $"comparison {result.Metrics.Elapsed.TotalMilliseconds:F2} ms, total {clock.Elapsed.TotalMilliseconds:F2} ms; " +
            $"sampled managed memory baseline={baseline} peak={highest}");
    }

    [Fact]
    public async Task PrivateMount_OverviewComparisonRejectsReplacedArchiveDuringRequests()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        var target = root.CreateDirectory("archive");
        var original = root.CreateDirectory("original");
        var replacement = root.CreateDirectory("replacement");
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, target);
        var replaced = false;
        try
        {
            api.AddProduct("123", "Game", [], api.Group("windows", "en", "group", "1", api.Part("setup.exe", "game"),
                api.Part("setup-1.bin", "part one")));
            var setup = await AdoptWindows(root, api);
            api.BeforeRequest = (path, _) =>
            {
                if (path == "/checksum/1")
                {
                    GogArchiveManifestTests.MountCommand("mount", "--bind", replacement, target);
                    replaced = true;
                }
                return Task.CompletedTask;
            };
            var result = await Compare(api, setup);
            Assert.True(replaced);
            Assert.Equal(GogArchiveComparisonStatus.ArchiveChanged, result.Status);
            Assert.Empty(result.Variants);
            Assert.Empty(Directory.GetFileSystemEntries(replacement));
        }
        finally
        {
            if (replaced)
                GogArchiveManifestTests.MountCommand("umount", target);
            GogArchiveManifestTests.MountCommand("umount", target);
        }
    }

    private static async Task<Context> AdoptWindows(TemporaryDirectory root, Api api)
    {
        root.CreateFile("archive/Game/setup.exe", "game");
        root.CreateFile("archive/Game/setup-1.bin", "part one");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        Saved(await Adopt(api, setup));
        return setup;
    }

    private static async Task<GogArchiveComparison> Compare(Api api, Context setup, CancellationToken ct = default)
    {
        var read = await setup.Store.LoadOverviewAsync(setup.Settings, ct);
        return await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, read, ct: ct);
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage MetadataDownlink(string name, string checksumPath) =>
        Json(JsonSerializer.Serialize(new
        {
            downlink = "https://cdn.example.invalid/files/" + name,
            checksum = "https://cdn.example.invalid" + checksumPath + "?signature=synthetic-fixture"
        }));

    private static string[] SnapshotEverything(TemporaryDirectory root)
    {
        var archive = root.GetPath("archive");
        return Directory.EnumerateFiles(archive, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(archive, path) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .Order(StringComparer.Ordinal).ToArray();
    }

    private sealed class InstallerBody : HttpContent
    {
        private readonly long? _length;

        internal InstallerBody(string mediaType = "application/octet-stream", long? length = 1024)
        {
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            _length = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new Xunit.Sdk.XunitException("The metadata comparison tried to read an installer response body.");
        protected override bool TryComputeLength(out long length)
        {
            length = _length.GetValueOrDefault();
            return _length.HasValue;
        }
    }
}
