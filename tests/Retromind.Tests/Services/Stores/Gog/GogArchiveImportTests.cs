using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveImportTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, GogArchiveCatalogStatus.AccessDenied)]
    [InlineData(HttpStatusCode.Forbidden, GogArchiveCatalogStatus.AccessDenied)]
    [InlineData(HttpStatusCode.TooManyRequests, GogArchiveCatalogStatus.RateLimited)]
    public async Task ProductRestrictionStopsRequestsButKeepsSuggestionsAndSafeHttpEvidence(
        HttpStatusCode status, object expected)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        root.CreateFile("archive/First/setup_first.exe", "data");
        api.AddProduct("11", "First", [], api.Group("windows", "en", "en1", "1", api.Part("setup_first.exe", "data")));
        api.AddProduct("12", "Blocked", [], api.Group("windows", "en", "en1", "1", api.Part("blocked.exe", "data")));
        api.AddProduct("13", "Later", [], api.Group("windows", "en", "en1", "1", api.Part("later.exe", "data")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var products = new List<string>();
        api.InspectRequest = request =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/products/", StringComparison.Ordinal))
                return;
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.Equal("api.gog.com", request.RequestUri.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("fixture-token-1", request.Headers.Authorization?.Parameter);
            products.Add(request.RequestUri.AbsolutePath);
        };
        api.Responses["/products/12"] = () =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent("synthetic private body"),
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3)) }
            };
            response.Headers.TryAddWithoutValidation("RateLimit-Limit", "200");
            response.Headers.TryAddWithoutValidation("RateLimit-Remaining", "0");
            response.Headers.TryAddWithoutValidation("RateLimit-Policy", "opaque-partition-key");
            return response;
        };

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);

        Assert.Equal((GogArchiveCatalogStatus)expected, preview.CatalogStatus);
        Assert.Contains(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested && row.Products.Single().Id == "11");
        Assert.Equal(new[] { "/products/11", "/products/12" }, products);
        Assert.Equal("/products/12", api.RequestPaths[^1]);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.True(preview.HttpRestriction?.RetryAt > DateTimeOffset.UtcNow);
        var report = Assert.Single(api.InventoryErrors.Reports);
        Assert.Null(report.Exception);
        var context = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(report.Context);
        Assert.Equal("api.gog.com/products/{id}", context["Endpoint"]);
        Assert.Equal("12", context["ProductId"]);
        Assert.Equal(((int)status).ToString(), context["HttpStatus"]);
        Assert.Equal("3", context["SuccessfulResponsesBefore"]);
        Assert.Equal("1", context["SuccessfulProductResponsesBefore"]);
        Assert.Equal("True", context["BearerSent"]);
        Assert.Equal("180", context["Retry-After"]);
        Assert.Equal("200", context["RateLimit-Limit"]);
        Assert.Equal("0", context["RateLimit-Remaining"]);
        Assert.Equal("present", context["RateLimit-Policy"]);
        var serialized = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("fixture-token", serialized);
        Assert.DoesNotContain("synthetic private body", serialized);
        Assert.DoesNotContain("opaque-partition-key", serialized);
    }

    [Fact]
    public async Task InterruptedDownlinkPreservesEarlierNamesFromTheSameGroup()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Custom box/custom-name.exe", "part one");
        api.AddProduct("11", "Example Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("custom-name.exe", "part one"), api.Part("second.bin", "second")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        api.Failures["/downlink/2"] = HttpStatusCode.TooManyRequests;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);

        await vm.FindImportSuggestions.ExecuteAsync(null);

        Assert.Contains("429", vm.ImportStatus);
        Assert.Single(vm.ImportRows, row => row.Path == "Custom box" && row.Status == GogArchiveImportStatus.Suggested);
        Assert.Equal("/downlink/2", api.RequestPaths[^1]);
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);
    }

    [Fact]
    public async Task MissingProductKeepsPriorSuggestionsAndPermitsLaterProducts()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        root.CreateFile("archive/First/setup_first.exe", "first");
        root.CreateFile("archive/Last/setup_last.exe", "last");
        api.AddProduct("11", "First", [], api.Group("windows", "en", "en1", "1", api.Part("setup_first.exe", "first")));
        api.AddProduct("13", "Last", [], api.Group("windows", "en", "en1", "1", api.Part("setup_last.exe", "last")));
        api.Failures["/products/12"] = HttpStatusCode.NotFound;
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);

        Assert.Equal(GogArchiveCatalogStatus.Partial, preview.CatalogStatus);
        Assert.Equal(new[] { "11", "13" }, preview.Rows.Where(row => row.Status == GogArchiveImportStatus.Suggested)
            .Select(row => row.Products.Single().Id));
        Assert.Contains("/products/13", api.RequestPaths);
        Assert.Null(preview.HttpRestriction);
        Assert.Equal("404", Assert.Single(api.InventoryErrors.Reports).Context!["HttpStatus"]);
    }

    [Fact]
    public async Task PreviewUsesNamesAndScopedHintsWithoutOpeningAnyInstaller()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13", "14", "15", "16", "17", "18", "19", "20", "21"],
            ["11", "12", "13", "14", "15", "16", "17", "18", "19", "20", "21"]);
        Add("11", "ATOM RPG", "Atom", "setup_atom_rpg_legacy.exe", current: "setup_atom_rpg_current.exe");
        Add("12", "Batman: Arkham Asylum GOTY", "Batman I - Arkham Asylum", "setup_batman_arkham_asylum_1.exe");
        Add("13", "Battlefleet Gothic: Armada", "Battlefleet Gothic - Armada I", "a.exe");
        api.AddProduct("14", "Battlefleet Gothic: Armada II", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup_second.exe", "sequel")));
        Add("15", "Filename Game", "Custom Boxes/Generation 1", "setup_filename_game_2020.exe");
        Add("16", "Identical Title", "Identical Title", "setup_same.exe");
        api.AddProduct("17", "Identical Title", [], api.Group("windows", "en", "en1", "1", api.Part("setup_same.exe", "setup_same.exe")));
        api.AddProduct("18", "Mismatch Name", [], api.Group("windows", "en", "en1", "1", api.Part("expected.exe", "unrelated")));
        Add("19", "Other Product", "Mismatch Name", "setup_other_product.exe");
        api.AddProduct("20", "Confirmed", [], api.Group("windows", "en", "en1", "1", api.Part("confirmed.exe", "original")));
        api.AddProduct("21", "Marker Game", [], api.Group("windows", "en", "en1", "1", api.Part("provider-new.exe", "fixture")));
        root.CreateFile("archive/Previously Assigned/old.exe", "older installer");
        root.CreateFile("archive/Mystery/MOD.exe", "user file");
        root.CreateFile("archive/Former releases/old.exe", "old marker");
        root.CreateFile($"archive/Former releases/.retromind-gog-21-windows-{new string('A', 64)}", "");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("20", "Confirmed", "Previously Assigned"));
        var before = Snapshot(root);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);

        Suggest("Atom", "11");
        Suggest("Batman I - Arkham Asylum", "12");
        Suggest("Battlefleet Gothic - Armada I", "13");
        Suggest("Custom Boxes/Generation 1", "15");
        Suggest("Former releases", "21");
        Assert.Contains(preview.Rows, row => row.Path == "Identical Title" && row.Status == GogArchiveImportStatus.Ambiguous &&
            row.Products.Count == 2);
        Assert.Contains(preview.Rows, row => row.Path == "Mismatch Name" && row.Status == GogArchiveImportStatus.Conflict);
        Assert.Contains(preview.Rows, row => row.Path == "Previously Assigned" && row.Status == GogArchiveImportStatus.Confirmed);
        Assert.Contains(preview.Rows, row => row.Path == "Mystery" && row.Status == GogArchiveImportStatus.Unknown);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.Equal(0, preview.Metrics.HashPasses);
        Assert.Equal(0, preview.Metrics.BytesRead);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/checksum/", StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(root));

        void Suggest(string path, string id) => Assert.Contains(preview.Rows, row => row.Path == path &&
            row.Status == GogArchiveImportStatus.Suggested && row.Products.Single().Id == id);
        void Add(string id, string title, string folder, string file, string? current = null)
        {
            root.CreateFile($"archive/{folder}/{file}", file);
            api.AddProduct(id, title, [], api.Group("windows", "en", "en1", "1", api.Part(current ?? file, current ?? file)));
        }
    }

    [Fact]
    public async Task DesktopBulkSelectionExcludesAmbiguityAndManualChoiceCanResolveAScannedFolder()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        root.CreateFile("archive/Clear/setup_clear.exe", "clear");
        root.CreateFile("archive/Shared/setup_shared.exe", "shared");
        api.AddProduct("11", "Clear", [], api.Group("windows", "en", "same", "1", api.Part("setup_clear.exe", "clear")));
        api.AddProduct("12", "Shared", [], api.Group("windows", "en", "same", "1", api.Part("setup_shared.exe", "shared")));
        api.AddProduct("13", "Shared", [], api.Group("windows", "en", "same", "1", api.Part("setup_shared.exe", "shared")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var confirm = false;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(confirm), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        vm.SelectAllImportSuggestions.Execute(null);
        Assert.Single(vm.ImportRows, row => row.Chosen);
        var ambiguous = Assert.Single(vm.ImportRows, row => row.Status == GogArchiveImportStatus.Ambiguous);
        Assert.False(ambiguous.CanChoose);
        await vm.SaveImportAssignments.ExecuteAsync(null);
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);

        confirm = true;
        await vm.SaveImportAssignments.ExecuteAsync(null);
        Assert.Equal("11", Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).ProductId);
        vm.SelectedImportRow = ambiguous;
        vm.ImportProductInput = "12";
        vm.UseImportChoice.Execute(null);
        Assert.True(ambiguous.Chosen);
        await vm.SaveImportAssignments.ExecuteAsync(null);
        Assert.Equal(new[] { "11", "12" }, (await setup.Store.LoadAsync(setup.Settings)).Assignments.Select(entry => entry.ProductId));
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
    }

    [Fact]
    public async Task AdoptionKeepsDlcAndOnlyThePresentLanguageAndSkipsClearlyDifferentFiles()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13", "14"], ["11", "13", "14"]);
        const string german = "german fixture";
        root.CreateFile("archive/Game/Older/setup_de.exe", german);
        root.CreateFile("archive/Game/Older/setup_de-1.bin", "part one");
        root.CreateFile("archive/Game/setup_dlc.exe", "addon");
        root.CreateFile("archive/Game/MOD.exe", "protected mod");
        root.CreateFile("archive/Older Game/setup_old.exe", "wrong size");
        root.CreateFile("archive/Older Game/setup_old-1.bin", "matching size");
        root.CreateFile("archive/Linux/setup_linux.sh", "native linux");
        api.AddProduct("11", "Game", ["12"],
            new[] { "de", "en", "es", "fr", "it", "pl" }.Select(language => api.Group("windows", language, "same", "1",
                api.Part($"setup_{language}.exe", german, fileId: "installer0"),
                api.Part($"setup_{language}-1.bin", "part one", fileId: "installer1"))).ToArray());
        var md5 = Convert.ToHexString(MD5.HashData("addon"u8));
        api.AddProduct("12", "Game DLC", [], api.Group("windows", "en", "same", "1",
            api.Part("setup_dlc.exe", "addon", catalogSize: 1_048_576, fileId: "installer0")));
        api.Responses["/downlink/13"] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                downlink = "https://cdn.example.invalid/files/setup_dlc.exe",
                checksum = "https://cdn.example.invalid/checksums/setup_dlc.exe.xml"
            }), Encoding.UTF8, "application/json")
        };
        api.Responses["/checksums/setup_dlc.exe.xml"] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"<file md5=\"{md5}\" total_size=\"5\"/>", Encoding.UTF8, "binary/octet-stream")
        };
        api.AddProduct("13", "Older Game", [], api.Group("windows", "en", "same", "new", api.Part("setup_old.exe", "new"),
            api.Part("setup_old-1.bin", "matching size")));
        api.AddProduct("14", "Linux", [], api.Group("linux", "en", "same", "1", api.Part("setup_linux.sh", "native linux")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.Contains(preview.Rows, row => row.Path == "Game" && row.Status == GogArchiveImportStatus.Suggested &&
            row.Products.Single() is { Id: "12", BaseProductId: "11" });
        var before = Snapshot(root);
        var saved = await SaveSuggestions(api, setup, preview);

        var result = await Verify(api, setup, saved);

        var receipts = result.Items.Where(item => item.Status == GogArchiveAdoptionStatus.Saved).Select(item => item.Receipt!).ToArray();
        Assert.Equal(new[] { "11", "12", "14" }, receipts.Select(receipt => receipt.Assignment.ProductId).Order());
        Assert.Equal("de", Assert.Single(receipts, receipt => receipt.Assignment.ProductId == "11").Language);
        Assert.Equal("Game/Older", Assert.Single(receipts, receipt => receipt.Assignment.ProductId == "11").SourceDirectory);
        Assert.Contains(result.Items, item => item.ProductId == "13" && item.Evidence == GogArchiveEvidence.DifferentFromCurrent &&
            item.Status == GogArchiveAdoptionStatus.Rejected);
        Assert.Equal(4, result.Metrics!.HashPasses);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task ImportBatchRejectsStaleManifestAccountAndDirectoryWithoutOverwriting()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        root.CreateFile("archive/First/setup_first.exe", "first");
        root.CreateFile("archive/Second/setup_second.exe", "second");
        api.AddProduct("11", "First", [], api.Group("windows", "en", "one", "1", api.Part("setup_first.exe", "first")));
        api.AddProduct("12", "Second", [], api.Group("windows", "en", "one", "1", api.Part("setup_second.exe", "second")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var selection = Choices(preview);
        Assert.Equal(2, selection.Length);
        await api.Auth.SignOutAsync(forgetPersistentToken: true);
        var oldAccount = await setup.Store.AddImportAssignmentsAsync(setup.Settings, preview.Manifest, selection,
            () => ReferenceEquals(preview.AccountGeneration, api.Auth.CatalogAccountGeneration), CancellationToken.None);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, oldAccount.Status);
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);

        await api.SignInAsync("other");
        var revised = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Directory.Move(root.GetPath("archive/Second"), root.GetPath("archive/Old Second"));
        root.CreateDirectory("archive/Second");
        var rebound = await setup.Store.AddImportAssignmentsAsync(setup.Settings, revised.Manifest, Choices(revised),
            () => true, CancellationToken.None);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, rebound.Status);
        var concurrent = await setup.Store.SaveAsync(setup.Settings, revised.Manifest, new("11", "First", "First"));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, concurrent.Status);
        var stale = await setup.Store.AddImportAssignmentsAsync(setup.Settings, revised.Manifest, Choices(revised),
            () => true, CancellationToken.None);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, stale.Status);
        Assert.Equal("11", Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).ProductId);
    }

    [Fact]
    public async Task CancellationPreservesPublishedSetsAndRestartReusesReceipts()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        var contents = new string('a', 256 * 1024);
        root.CreateFile("archive/A/set-a.sh", contents);
        root.CreateFile("archive/B/set-b.sh", contents);
        api.AddProduct("11", "A", [], api.Group("linux", "en", "same", "one", api.Part("set-a.sh", contents)));
        api.AddProduct("12", "B", [], api.Group("linux", "en", "same", "one", api.Part("set-b.sh", contents)));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        using var cancelPreview = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
            new ProgressSink<GogArchiveInventoryProgress>(progress =>
            {
                if (progress.Phase == GogArchiveScanPhase.Catalog)
                    cancelPreview.Cancel();
            }), cancelPreview.Token));
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var saved = await SaveSuggestions(api, setup, preview);
        using var cancel = new CancellationTokenSource();
        var interrupted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, saved, null,
            progress: new ProgressSink<GogArchiveAdoptionItem>(item =>
            {
                if (item.Status == GogArchiveAdoptionStatus.Saved)
                    cancel.Cancel();
            }), ct: cancel.Token, importProducts: SetOf(saved));
        Assert.True(interrupted.Cancelled);
        var originalReceipt = Assert.Single(interrupted.Items).Receipt;
        var restartedStore = new GogArchiveManifestStore();
        var reloaded = await restartedStore.LoadAsync(setup.Settings);

        var resumed = await api.Inventory.AdoptAsync(restartedStore, setup.Settings, reloaded, null, importProducts: SetOf(reloaded));

        Assert.Equal(2, reloaded.Assignments.Length);
        Assert.Equal(originalReceipt!.GenerationId, Assert.Single(resumed.Items,
            item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded).Receipt!.GenerationId);
        Assert.Single(resumed.Items, item => item.Status == GogArchiveAdoptionStatus.Saved);
        Assert.Equal(1, resumed.Metrics!.HashPasses);
        // Keep the older recorded generation even when the provider publishes a same-sized replacement.
        api.AddProduct("11", "A", [], api.Group("linux", "en", "same", "two", api.Part("set-a.sh", new string('b', contents.Length))));
        var repeated = await api.Inventory.AdoptAsync(restartedStore, setup.Settings, reloaded, null, importProducts: SetOf(reloaded));
        Assert.Equal(0, repeated.Metrics!.HashPasses);
        Assert.Equal(2, repeated.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded));
    }

    [Fact]
    public async Task HistoricalReceiptRequiresExplicitOptInAndIsPublishedInOnePass()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string bytes = "historical set";
        var revision = new string('A', 64);
        root.CreateFile("archive/Legacy/setup-legacy.sh", bytes);
        root.CreateFile("archive/Legacy/MOD.bin", "user data");
        root.CreateFile($"archive/Legacy/.retromind-gog-11-linux-{revision}", "");
        var payload = new GogInstallerPayload(1, revision,
            [new("setup-legacy.sh", bytes.Length, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bytes))))]);
        root.CreateFile($"archive/Legacy/.retromind-gog-payload-v1-{revision}.json", JsonSerializer.Serialize(payload));
        api.AddProduct("11", "Legacy", [], api.Group("linux", "en", "en1", "current",
            api.Part("setup-current.sh", "different", checksum: false)));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var snapshot = await SaveSuggestions(api, setup, preview);
        var before = Snapshot(root);

        var skipped = await Verify(api, setup, snapshot);
        Assert.All(skipped.Items, item => Assert.Null(item.Receipt));
        Assert.Equal(0, skipped.Metrics!.HashPasses);
        var adopted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, snapshot, null,
            importProducts: SetOf(snapshot), includeHistorical: true);

        var receipt = GogArchiveAdoptionTests.Saved(adopted);
        Assert.Equal(GogArchiveReceiptEvidence.Historical, receipt.Evidence);
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, receipt.Management);
        Assert.Null(receipt.Language);
        Assert.Equal(1, adopted.Metrics!.HashPasses);
        Assert.Equal(bytes.Length, adopted.Metrics.BytesRead);
        var resumed = await Verify(api, setup, snapshot);
        Assert.Single(resumed.Items, item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded);
        Assert.Equal(0, resumed.Metrics!.HashPasses);
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task PrivateMount_ImportBatchLeavesAReplacementMediumUntouched()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;

        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var original = root.CreateDirectory("original");
        var replacement = root.CreateDirectory("replacement");
        var target = root.CreateDirectory("target");
        root.CreateFile("original/Game/setup_game.exe", "game");
        root.CreateFile("replacement/Game/setup_game.exe", "other");
        api.AddProduct("11", "Game", [], api.Group("windows", "en", "en1", "1", api.Part("setup_game.exe", "game")));
        await api.SignInAsync();
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, target);
        var replaced = false;
        try
        {
            var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = target });
            var store = new GogArchiveManifestStore();
            var preview = await api.Inventory.PreviewImportAsync(store, settings);
            Assert.Single(Choices(preview));
            File.Copy(Path.Combine(original, GogArchiveVolume.MarkerName), Path.Combine(replacement, GogArchiveVolume.MarkerName));
            GogArchiveManifestTests.MountCommand("mount", "--bind", replacement, target);
            replaced = true;

            var result = await store.AddImportAssignmentsAsync(settings, preview.Manifest, Choices(preview), () => true,
                CancellationToken.None);

            Assert.NotEqual(GogArchiveManifestWriteStatus.Saved, result.Status);
            Assert.False(File.Exists(Path.Combine(replacement, GogArchiveManifest.FileName)));
            Assert.False(File.Exists(Path.Combine(replacement, GogArchiveManifest.LeaseName)));
            Assert.False(File.Exists(Path.Combine(original, GogArchiveManifest.FileName)));
            Assert.Equal("other", File.ReadAllText(Path.Combine(replacement, "Game/setup_game.exe")));
        }
        finally
        {
            if (replaced)
                GogArchiveManifestTests.MountCommand("umount", target);
            GogArchiveManifestTests.MountCommand("umount", target);
        }
        output.WriteLine("Executed private bind-mount replacement during the import commit.");
    }

    [Fact]
    public async Task UnregisteredCollectionMeasuresPreviewAdoptionAndContinuationIndependently()
    {
        const int known = 300, ambiguous = 30, unknown = 50;
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(1000, known + 2 * ambiguous).Select(id => id.ToString()).ToArray();
        using var api = new Api(ids, ids);
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        long payloadBytes = 0;
        var payloadFiles = 0;
        for (var i = 0; i < known; i++)
        {
            var id = ids[i];
            var title = $"Fixture game {id}";
            var folder = i % 2 == 0 ? title : $"My games/Box {i}";
            expected.Add(folder, id);
            var ext = i % 3 == 0 ? ".sh" : ".exe";
            var name = $"setup_fixture_game_{id}_1{ext}";
            var part = new string('a', 240 + i);
            var parts = new List<object> { api.Part(name, part, fileId: "installer0") };
            Write(name, part);
            if (i % 5 == 0 && ext == ".exe")
            {
                var bin = new string('b', 4096 + i);
                var binName = $"setup_fixture_game_{id}_1-1.bin";
                parts.Add(api.Part(binName, bin, fileId: "installer1"));
                Write(binName, bin);
            }
            api.AddProduct(id, title, [], api.Group(ext == ".sh" ? "linux" : "windows", "en", "en1", "1", parts.ToArray()));
            root.CreateFile($"archive/{folder}/MOD.exe", "user mod");
            root.CreateFile($"archive/{folder}/MOD.bin", "user mod binary");
            root.CreateFile($"archive/{folder}/Notes.txt", "user notes");
            void Write(string file, string body)
            {
                root.CreateFile($"archive/{folder}/{file}", body);
                payloadFiles++;
                payloadBytes += body.Length;
            }
        }
        for (var i = 0; i < ambiguous; i++)
        {
            var name = $"Duplicate {i}";
            var file = $"setup_duplicate_{i}.exe";
            root.CreateFile($"archive/{name}/{file}", file);
            for (var j = 0; j < 2; j++)
                api.AddProduct(ids[known + i * 2 + j], name, [], api.Group("windows", "en", "en1", "1", api.Part(file, file)));
        }
        for (var i = 0; i < unknown; i++)
            root.CreateFile($"archive/Unknown {i}/other.exe", "unknown bytes");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var original = Snapshot(root);
        Assert.Equal(GogArchiveManifestStatus.Missing, setup.Snapshot.Status);
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        long peak = baseline;
        var measure = new ProgressSink<GogArchiveInventoryProgress>(_ => peak = Math.Max(peak, GC.GetTotalMemory(false)));

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, measure);
        var suggested = preview.Rows.Where(row => row.Status == GogArchiveImportStatus.Suggested).ToArray();
        Assert.Equal(known, suggested.Length);
        Assert.Equal(ambiguous, preview.Rows.Count(row => row.Status == GogArchiveImportStatus.Ambiguous));
        Assert.Equal(unknown, preview.Rows.Count(row => row.Status == GogArchiveImportStatus.Unknown));
        Assert.All(suggested, row => Assert.Equal(expected[row.Path], Assert.Single(row.Products).Id));
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.Equal(0, preview.Metrics.HashPasses);
        Assert.Equal(0, preview.Metrics.BytesRead);
        Assert.Equal(original, Snapshot(root));
        Log("preview", preview.Metrics, $"products={preview.Products.Count}; proposals={known + ambiguous + unknown}; clear={known}; ambiguous={ambiguous}; unknown={unknown}; correct={known}; wrong=0");

        peak = baseline = GC.GetTotalMemory(forceFullCollection: true);
        var saved = await SaveSuggestions(api, setup, preview);
        var adopted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, saved, null, measure, importProducts: SetOf(saved));
        Assert.Equal(known, adopted.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        Assert.Equal(payloadFiles, adopted.Metrics!.InstallerOpens);
        Assert.Equal(payloadFiles, adopted.Metrics.HashPasses);
        Assert.Equal(payloadBytes, adopted.Metrics.BytesRead);
        Log("adopt", adopted.Metrics, $"products={known}; receipts={known}");

        peak = baseline = GC.GetTotalMemory(forceFullCollection: true);
        var restart = new GogArchiveManifestStore();
        var reloaded = await restart.LoadAsync(setup.Settings);
        var resumed = await api.Inventory.AdoptAsync(restart, setup.Settings, reloaded, null, measure, importProducts: SetOf(reloaded));
        Assert.Equal(known, resumed.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded));
        Assert.Equal(0, resumed.Metrics!.InstallerOpens);
        Assert.Equal(0, resumed.Metrics.HashPasses);
        Assert.Equal(0, resumed.Metrics.BytesRead);
        Assert.Equal(original, Snapshot(root));
        Log("resume", resumed.Metrics, $"products={known}; kept receipts={known}");

        void Log(string phase, GogArchiveInventoryMetrics metrics, string detail) =>
            output.WriteLine($"{phase} {detail}; {metrics}; managed baseline={baseline}; sampled managed peak={Math.Max(peak, GC.GetTotalMemory(false))}");
    }

    private static GogArchiveImportChoice[] Choices(GogArchiveImportPreview preview) => preview.Rows
        .Where(row => row.Status == GogArchiveImportStatus.Suggested).Select(row =>
        {
            var product = row.Products.Single();
            return new GogArchiveImportChoice(new(product.Id, product.Title, row.Path, product.BaseProductId), preview.Directories[row.Path]);
        }).ToArray();

    private static async Task<GogArchiveManifestSnapshot> SaveSuggestions(Api api, GogArchiveAdoptionTests.Context setup, GogArchiveImportPreview preview)
    {
        var result = await setup.Store.AddImportAssignmentsAsync(setup.Settings, preview.Manifest, Choices(preview),
            () => ReferenceEquals(preview.AccountGeneration, api.Auth.CatalogAccountGeneration), CancellationToken.None);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
        return result.Snapshot!;
    }

    private static Task<GogArchiveAdoptionResult> Verify(Api api, GogArchiveAdoptionTests.Context setup, GogArchiveManifestSnapshot snapshot) =>
        api.Inventory.AdoptAsync(setup.Store, setup.Settings, snapshot, null, importProducts: SetOf(snapshot));

    private static HashSet<string> SetOf(GogArchiveManifestSnapshot snapshot) =>
        snapshot.Assignments.Select(entry => entry.ProductId).ToHashSet(StringComparer.Ordinal);

    private static string[] Snapshot(TemporaryDirectory root) => Directory.GetFiles(root.GetPath("archive"), "*", SearchOption.AllDirectories)
        .Where(path => !Path.GetFileName(path).StartsWith(".retromind-", StringComparison.Ordinal))
        .Select(path => Path.GetRelativePath(root.RootPath, path) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
        .Order(StringComparer.Ordinal).ToArray();

    private sealed class ProgressSink<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
