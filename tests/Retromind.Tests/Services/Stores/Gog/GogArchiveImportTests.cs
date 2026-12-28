using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;
using Xunit.Abstractions;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveImportTests(ITestOutputHelper output)
{
    private const GogArchiveImportAction Review = GogArchiveImportAction.Review;
    private const GogArchiveImportAction Continue = GogArchiveImportAction.Continue;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeAfterStartupAcceptsRestoredLoginAndOnlyStopsForADifferentRefreshedAccount(bool accountChanges)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string name = "setup_example_game.sh";
        root.CreateFile("archive/Example Game/" + name, "fixture");
        api.AddProduct("11", "Example Game", [], api.Group("linux", "en", "one", "1", api.Part(name, "fixture")));
        await api.StoreRefreshTokenAsync();
        var refreshes = 0;
        api.TokenResponse = () =>
        {
            var first = ++refreshes == 1;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    access_token = first ? "initial-access" : "rotated-access",
                    refresh_token = first ? "initial-refresh" : "rotated-refresh",
                    user_id = first ? "1" : accountChanges ? "2" : " 1 ",
                    expires_in = first ? 20 : 3600
                }), Encoding.UTF8, "application/json")
            };
        };
        string? productToken = null;
        api.InspectRequest = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/products/11")
                productToken = request.Headers.Authorization?.Parameter;
        };
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Example Game", "Example Game"));
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), store);
        await vm.LoadAssignments.ExecuteAsync(null);

        await vm.ResumeImport.ExecuteAsync(null);

        Assert.Equal(2, refreshes);
        var diagnostics = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportVerificationRun").Context!;
        if (accountChanges)
        {
            Assert.Equal("Interrupted", diagnostics["Outcome"]);
            Assert.Equal("AccountChanged", diagnostics["CatalogStatus"]);
            Assert.Null(productToken);
            Assert.Null(vm.LastImportVerification);
            Assert.Contains(GogArchiveStrings.Get("Catalog.AccountChanged", "The GOG account changed."), vm.ImportStatus);
            Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
            Assert.Equal("0", diagnostics["InstallerBytesRead"]);
        }
        else
        {
            Assert.Equal("Completed", diagnostics["Outcome"]);
            Assert.Equal("rotated-access", productToken);
            var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
            Assert.Equal(name, Assert.Single(report.Rows, row => row.Successful).Installer);
            Assert.Same(api.Auth.CatalogAccountGeneration, report.Account);
            Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
        }
    }

    [Fact]
    public async Task UnmatchedMultipartInstallerReportsAllLocalPartsWithoutReadingOrTakingOverTheSet()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string entry = "setup_example_game_2.31a_(85116)";
        var files = new[] { entry + ".exe" }.Concat(Enumerable.Range(1, 27).Select(part => $"{entry}-{part}.bin")).ToArray();
        foreach (var file in files.Append("user-data.bin"))
            root.CreateFile("archive/Example Game/" + file, "fixture");
        api.AddProduct("11", "Example Game", [],
            api.Group("windows", "en", "latest", "2.51", api.Part("setup_example_game_2.51.exe", "new")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Example Game", "Example Game",
            InstallerSets: [new("Example Game", files[0])]));
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);

        await vm.ResumeImport.ExecuteAsync(null);

        var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
        var row = Assert.Single(report.VisibleRows);
        Assert.Equal(files.Order(StringComparer.Ordinal), row.Installer.Split(Environment.NewLine).Order(StringComparer.Ordinal));
        Assert.Contains(GogArchiveStrings.Get("AdoptionIssue.NoMatchingOffer", "No installer set in the current GOG offer matches this assignment."),
            row.Finding);
        Assert.Contains("2.51", row.Finding);
        var diagnostics = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportVerificationRun").Context!;
        Assert.Equal("0", diagnostics["InstallerBytesRead"]);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameLocalSetAcrossTenLanguagesProducesOneResultAndKeepsASeparateInstaller(bool sharedLinks)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string folder = "Metro Example";
        const string newer = "setup_metro_example_3.0.0.19.exe";
        string[] oldFiles = ["setup_metro_example_2.0.0.2.exe", "setup_metro_example_2.0.0.2-1.bin", "setup_metro_example_2.0.0.2-2.bin"];
        foreach (var name in oldFiles.Append(newer))
            root.CreateFile($"archive/{folder}/{name}", name);
        root.CreateFile($"archive/{folder}/setup_metro_example_3.0.0.19-1.bin", "local extra file without evidence");
        string[] languages = ["cz", "de", "es", "fr", "hu", "it", "nl", "pl", "ru", "uk"];
        var common = sharedLinks ? oldFiles.Select(name => api.Part(name, name)).ToArray() : null;
        var offers = languages.Select(language => api.Group("windows", language, language, "(gog-2)",
                common ?? oldFiles.Select(name => api.Part(name, name)).ToArray()))
            .Append(api.Group("windows", "en", "en", "3.0.0.19", api.Part(newer, newer))).ToArray();
        api.AddProduct("11", folder, [], offers);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("11", folder, folder, InstallerSets: [new(folder, oldFiles[0]), new(folder, newer)]));
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);

        await vm.ResumeImport.ExecuteAsync(null);

        var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
        Assert.Equal(2, report.Rows.Count);
        var problem = Assert.Single(report.VisibleRows);
        Assert.Equal(GogArchiveStrings.Get("Adoption.Rejected", "Not taken over"), problem.Status);
        Assert.Equal(oldFiles, problem.Installer.Split(Environment.NewLine));
        Assert.Contains(GogArchiveStrings.Get("AdoptionIssue.AmbiguousVariants", "Multiple GOG variants match the same verified files."), problem.Finding);
        Assert.Contains(string.Join(", ", languages), problem.Finding);
        Assert.Contains(string.Format(GogArchiveStrings.Get("Import.Results.NewerOffer", "GOG offers a newer installer ({0})."),
            "Windows · en · 3.0.0.19"), problem.Finding);
        Assert.Equal(newer, Assert.Single(report.Rows, item => item.Successful).Installer);
        var receipt = Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts);
        Assert.Equal(newer, Assert.Single(receipt.Files).RelativePath);
        var diagnostics = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportVerificationRun").Context!;
        Assert.Equal("1", diagnostics["SetsRejected"]);
        Assert.Equal("1", diagnostics["SetsSaved"]);
        Assert.Equal("4", diagnostics["HashPasses"]);
        Assert.Equal("4", diagnostics["InstallerOpens"]);
        Assert.Single(api.ProductsRequested);
        Assert.Equal(sharedLinks ? 4 : 31, api.DownlinksRequested);
        Assert.Equal(api.DownlinksRequested, api.ChecksumsRequested);
    }

    [Fact]
    public async Task UnmatchedBoundSetsInOneFolderAreReportedSeparatelyEvenWhenAnotherSetWasRecorded()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        string[] installers = ["setup_game_1.0.exe", "setup_game_2.0.exe", "setup_game_3.0.exe"];
        foreach (var name in installers)
            root.CreateFile("archive/Game/" + name, name);
        // An opaque label is displayed as provider metadata, but cannot establish a newer version.
        api.AddProduct("11", "Game", [], api.Group("windows", "en", "one", "(gog-2)", api.Part(installers[2], installers[2])));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game",
            InstallerSets: installers.Select(name => new GogArchiveInstallerReference("Game", name)).ToImmutableArray()));
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);

        await vm.ResumeImport.ExecuteAsync(null);

        var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
        Assert.Equal(installers[..2], report.VisibleRows.Select(item => item.Installer));
        Assert.Equal(installers[2], Assert.Single(report.Rows, item => item.Successful).Installer);
        Assert.All(report.VisibleRows, item => Assert.Equal(
            GogArchiveStrings.Get("AdoptionIssue.NoMatchingOffer", "No installer set in the current GOG offer matches this assignment."),
            item.Finding));
        Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts);
    }

    [Theory]
    [InlineData("Cook Serve Delicious I", "Cook, Serve, Delicious!", "Cook, Serve, Delicious! 3?!", "setup_cook_serve_delicious_3.21.014_(18578).exe")]
    [InlineData("Legend of Grimrock I", "Legend of Grimrock", "Legend of Grimrock 2", "gog_legend_of_grimrock_2.1.0.5.sh")]
    [InlineData("Red Faction I", "Red Faction", "Red Faction 2", "setup_red_faction_2.0.0.7.exe")]
    [InlineData("Freespace I", "Freespace", "Freespace 2", "setup_freespace_2.0.0.7.exe")]
    [InlineData("Dishonored II", "Dishonored 2", "Dishonored", "setup_dishonored_2_1.77.9_(36134).exe")]
    [InlineData("Breathedge", "Breathedge", null, "setup_breathedge_1.1.0.0_(64bit)_(69884).exe")]
    [InlineData("Against the Storm", "Against the Storm", null, "setup_against_the_storm_1.11.5r_(95023).exe")]
    [InlineData("Front Mission - 1st Remake", "FRONT MISSION 1st: Remake", null, "setup_front_mission_1st_remake_16_(64bit)_(79906).exe")]
    [InlineData("Wasteland II - Director's Cut", "Wasteland 2 Director's Cut", null, "gog_wasteland_2_director_s_cut_2.3.0.5.sh")]
    [InlineData("Deadlight - Director's Cut", "Deadlight: Director’s Cut", null, "setup_deadlight_directors_cut_gog-2(cs)_(19167).exe")]
    [InlineData("Civilization III Complete", "Civilization 3 Complete", "Civilization IV Complete", "setup_civilization3_complete_2.0.0.7.exe")]
    public async Task StructuredInstallerNamesCorroborateTheExactProduct(string folder, string title, string? otherTitle, string installer)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        root.CreateFile($"archive/{folder}/{installer}", "fixture");
        api.AddProduct("11", title, []);
        if (otherTitle != null)
            api.AddProduct("12", otherTitle, []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);

        Assert.Contains(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested && row.Products.Single().Id == "11");
        Assert.DoesNotContain(preview.Rows.SelectMany(row => row.Products), product => product.Id == "12");
        Assert.Equal(0, preview.Metrics.BytesRead);
        Assert.Equal(2, preview.HttpResponses);
    }

    [Theory]
    [InlineData("Freespace I", "Freespace 2", null, "setup_freespace_2.0.0.7.exe")]
    [InlineData("Story", "Story", "Story II", "gog_story_2_1_26995.sh")]
    [InlineData("Story II", "Story II", "Story 2", "setup_story_2_1.0_(1234).exe")]
    [InlineData("Story", "Story", "Story XII Deluxe", "setup_story_12_(64bit)_(1234).exe")]
    public async Task IncompleteOrConflictingTitleEvidenceDoesNotEnterBulkSelection(string folder, string title, string? competingTitle,
        string installer)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        root.CreateFile($"archive/{folder}/{installer}", "fixture");
        api.AddProduct("11", title, []);
        if (competingTitle != null)
            api.AddProduct("12", competingTitle, []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);

        Assert.Single(preview.Rows);
        Assert.DoesNotContain(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested);
        if (competingTitle == null)
            Assert.Empty(preview.Rows.Single().Products);
    }

    [Theory]
    [InlineData("BattleTech", "BATTLETECH", "battletech_1_9_1_686r_36568.sh", "battletech_flashpoint_1_9_1_686r_36568.sh", "Flashpoint")]
    [InlineData("Battlefleet Gothic - Armada I", "Battlefleet Gothic: Armada", "setup_battlefleet_gothic_armada_1.0.12_(64bit)_(41732).exe",
        "setup_battlefleet_gothic_armada_-_space_marines_1.0.12_(64bit)_(41732).exe", "Space Marines")]
    [InlineData("Punch Club II", "Punch Club 2: Fast Forward", "setup_punch_club_2_fast_forward_1.107_(85933).exe",
        "setup_punch_club_2_iron_fist_1.107_(85933).exe", "Iron Fist DLC")]
    public async Task ExpandedDlcNamesIdentifyOnlyPresentOwnedCompanions(string folder, string title, string installer, string dlc,
        string dlcTitle)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13"], ["11"]);
        root.CreateFile($"archive/{folder}/{installer}", "fixture");
        root.CreateFile($"archive/{folder}/{dlc}", "extra");
        api.AddProduct("11", title, []);
        api.Responses["/products/11"] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = "11", title, downloads = new { installers = Array.Empty<object>() },
                expanded_dlcs = new[] { new { id = "12", title = dlcTitle }, new { id = "13", title = "Other DLC" } }
            }), Encoding.UTF8, "application/json")
        };
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var checkpoint = root.GetPath("profile/preview.json");

        var quick = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.DoesNotContain(quick.Rows.SelectMany(row => row.Products), product => product.Id == "12");
        var reviewed = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review, checkpointFile: checkpoint);

        Assert.Equal(new[] { "/account/getFilteredProducts", "/user/data/games", "/products/11" }, api.RequestPaths);
        Assert.DoesNotContain(reviewed.Rows, row => row.Status == GogArchiveImportStatus.Conflict);
        Assert.DoesNotContain(reviewed.Rows, row => row.Reason == GogArchiveImportReason.AdditionalInstaller);
        Assert.Contains(reviewed.Rows, row => row.Path == folder && row.Products.Single() is { Id: "12", BaseProductId: "11" });
        Assert.DoesNotContain(reviewed.Rows.SelectMany(row => row.Products), product => product.Id == "13");
        Assert.Equal(0, reviewed.Metrics.InstallerOpens);
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);
    }

    [Fact]
    public async Task RegisteredBaseFindsOwnedDlcsInTheSameReviewAndKeepsConflictsOpen()
    {
        using var root = new TemporaryDirectory();
        const string folder = "Arcadia Archive";
        const string baseFile = "setup_arcadia_1.2_(85664).exe";
        using var api = new Api(["11", "12", "13", "15", "16", "17", "18", "21", "99"], ["11", "17", "99"]);
        api.AddProduct("11", "Arcadia", []);
        api.AddProduct("13", "Arcadia - The Pits", []);
        api.AddProduct("15", "Arcadia - Caves", []);
        api.AddProduct("16", "Arcadia - Expansion: Caves", []);
        api.AddProduct("17", "Arcadia Standalone", []);
        api.AddProduct("18", "Arcadia - Year One", []);
        api.AddProduct("99", "Unrelated product", []);
        api.Responses["/products/11"] = () => DlcFamily("11", "Arcadia",
            ("12", "Arcadia: Ragnarök"), ("13", null), ("14", "Arcadia - Unowned"),
            ("15", "Arcadia - Caves"), ("16", "Arcadia - Expansion: Caves"), ("18", "Arcadia - Year One"));

        var files = new Dictionary<string, string?>
        {
            ["setup_arcadia_ragnarok_1.2_(85664).exe"] = "12",
            ["setup_arcadia_the_pits_1.2_(85664).exe"] = "13",
            ["setup_arcadia_unowned_1.2_(85664).exe"] = null,
            ["setup_arcadia_caves_1.2_(85664).exe"] = null,
            ["setup_arcadia_standalone_1.2_(85664).exe"] = null,
            ["setup_arcadia_year_one_1.2_(85664).exe"] = null,
            ["setup_arcadia_ragnarok_deluxe_1.2_(85664).exe"] = null,
            ["start.sh"] = null
        };
        var local = files.Keys.Append(baseFile).Concat(["Independent/setup_independent_1.2.exe",
            "Independent/setup_arcadia_ragnarok_1.2_(85664).exe"]).Select(file => root.CreateFile($"archive/{folder}/{file}", "local fixture")).ToArray();
        root.CreateDirectory("archive", "Already Assigned");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new("11", "Arcadia", folder, InstallerSets: [new(folder, baseFile)]),
            new("18", "Arcadia - Year One", "Already Assigned", "11"),
            new("21", "Independent Expansion", folder + "/Independent", "99",
                InstallerSets: [new(folder + "/Independent", "setup_independent_1.2.exe")]));
        var manifest = File.ReadAllText(GogArchiveManifestTests.Primary(root));
        var checkpoint = root.GetPath("profile/import.json");
        using var monitor = new GogArchiveManifestTests.OpenMonitor(local);

        var before = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Empty(DlcSuggestions(before));
        Assert.DoesNotContain("/products/11", api.RequestPaths);
        var requestsBefore = api.RequestPaths.Count;
        var reviewed = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review, checkpointFile: checkpoint);
        var suggestions = DlcSuggestions(reviewed);
        var expected = files.Where(pair => pair.Value != null).Select(pair => (pair.Key, pair.Value!)).Order().ToArray();
        var falseSuggestions = suggestions.Except(expected).ToArray();
        Assert.Empty(falseSuggestions);
        Assert.Equal(expected, suggestions);
        Assert.Contains(reviewed.Rows, row => row.Status == GogArchiveImportStatus.Confirmed && row.Installer?.Reference.FileName == baseFile);
        Assert.Contains(reviewed.Rows, row => row.Reason == GogArchiveImportReason.ExistingAssignment &&
            row.Installer?.Reference.FileName == "setup_arcadia_year_one_1.2_(85664).exe");
        var duplicate = Assert.Single(reviewed.Rows, row => row.Installer?.Reference.FileName == "setup_arcadia_caves_1.2_(85664).exe");
        Assert.Equal(GogArchiveImportStatus.Ambiguous, duplicate.Status);
        Assert.Equal(new[] { "15", "16" }, duplicate.Products.Select(product => product.Id).Order());
        Assert.DoesNotContain(api.RequestPaths, path => path is "/products/14" or "/products/18" or "/products/99" || path.StartsWith("/downlink/"));
        Assert.Single(api.RequestPaths, path => path == "/products/11");
        Assert.Single(api.RequestPaths, path => path == "/products/13");
        Assert.Equal(0, reviewed.Metrics.InstallerOpens);
        output.WriteLine($"Registered DLC replay · suggestions {DlcSuggestions(before).Length} → {suggestions.Length} · manual {files.Count} → {files.Count - suggestions.Length} · review requests {api.RequestPaths.Count - requestsBefore} · false suggestions {falseSuggestions.Length}");

        using var restarted = new Api(["11", "12", "13", "15", "16", "17", "18", "21", "99"], ["11", "17", "99"]);
        await restarted.SignInAsync();
        var warm = await restarted.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review, checkpointFile: checkpoint);
        Assert.Equal(expected, DlcSuggestions(warm));
        Assert.Empty(restarted.RequestPaths);
        Assert.False(monitor.HasActivity());
        Assert.Equal(manifest, File.ReadAllText(GogArchiveManifestTests.Primary(root)));

        static (string File, string Id)[] DlcSuggestions(GogArchiveImportPreview preview) => preview.Rows
            .Where(row => row.Status == GogArchiveImportStatus.Suggested && row.Products.Single().BaseProductId != null)
            .Select(row => (row.Installer!.Reference.FileName, row.Products.Single().Id)).Order().ToArray();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RegisteredDlcReviewStopsAtTheFirstRestrictionAndKeepsDiscoveredTitles(HttpStatusCode status)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "21", "31"], ["11", "21", "31"]);
        var assignments = new[] { (Id: "11", Title: "Arcadia"), (Id: "21", Title: "Labyrinth"), (Id: "31", Title: "Ruins") }
            .Select(family =>
            {
                root.CreateFile($"archive/{family.Title}/setup_base_1.0.exe", "base fixture");
                root.CreateFile($"archive/{family.Title}/setup_{family.Title.ToLowerInvariant()}_expedition_1.1.exe", "extra fixture");
                api.AddProduct(family.Id, family.Title, []);
                return new GogArchiveAssignment(family.Id, family.Title, family.Title,
                    InstallerSets: [new(family.Title, "setup_base_1.0.exe")]);
            }).ToArray();
        api.Responses["/products/11"] = () => DlcFamily("11", "Arcadia", ("12", "Arcadia Expedition"));
        api.Responses["/products/21"] = () =>
        {
            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
            return response;
        };
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, assignments);
        var checkpoint = root.GetPath("profile/import.json");
        var review = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review, checkpointFile: checkpoint);

        Assert.Equal(new[] { "/account/getFilteredProducts", "/user/data/games", "/products/11", "/products/21" }, api.RequestPaths);
        Assert.Equal(status, review.HttpRestriction!.Status);
        Assert.Equal(status == HttpStatusCode.TooManyRequests, review.RetryAt.HasValue);
        Assert.True(review.ReviewPaused);
        Assert.Equal("12", Assert.Single(review.Rows, row => row.Status == GogArchiveImportStatus.Suggested).Products.Single().Id);
        Assert.Equal(0, review.Metrics.InstallerOpens);
    }

    private static HttpResponseMessage DlcFamily(string id, string title, params (string Id, string? Title)[] dlcs) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            id, title, expanded_dlcs = dlcs.Select(dlc => new { id = dlc.Id, title = dlc.Title }),
            downloads = new { installers = Array.Empty<object>() }
        }), Encoding.UTF8, "application/json")
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByteIdenticalRenamedInstallersAreRejectedBeforeHashing(bool multipart)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Game/renamed.exe", "identical exe");
        var parts = new List<object> { api.Part("setup_game.exe", "identical exe") };
        if (multipart)
        {
            root.CreateFile("archive/Game/renamed-1.bin", "identical part");
            parts.Add(api.Part("setup_game-1.bin", "identical part"));
        }
        api.AddProduct("11", "Game", [], api.Group("windows", "en", "en1", "1", parts.ToArray()));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var snapshot = Snapshot(root);

        var result = await Verify(api, setup, setup.Snapshot);

        Assert.Contains(api.RequestPaths, path => path.StartsWith("/checksum/", StringComparison.Ordinal));
        Assert.Single(result.Items, item => item.Status == GogArchiveAdoptionStatus.Rejected);
        Assert.Equal(0, result.Metrics!.HashPasses);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        Assert.Equal(snapshot, Snapshot(root));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task CheckpointRestoresSuccessfulNamesAndContinuesOnlyPendingCases(HttpStatusCode status)
    {
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(100, 40).Select(id => id.ToString()).ToArray();
        using var first = new Api(ids, ids);
        foreach (var id in ids)
            root.CreateFile($"archive/Game {id}/download-{id}.exe", id);
        Configure(first);
        var setup = await GogArchiveAdoptionTests.Prepare(root, first);
        var checkpoint = root.GetPath("profile/preview.json");
        first.Responses["/downlink/40"] = () => new HttpResponseMessage(status)
        {
            Headers = { RetryAfter = status == HttpStatusCode.TooManyRequests ?
                new RetryConditionHeaderValue(TimeSpan.FromMinutes(10)) : null },
            Content = new StringContent("PRIVATE-DOWNLINK-RESPONSE")
        };
        var stopped = await first.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
            work: Review, checkpointFile: checkpoint);
        Assert.True(stopped.ReviewPaused);
        Assert.Equal("139", stopped.BlockedProduct);
        Assert.Equal(39, stopped.Rows.Count(row => row.Status == GogArchiveImportStatus.Suggested));
        Assert.Equal("/downlink/40", first.RequestPaths[^1]);
        var text = File.ReadAllText(checkpoint);
        Assert.DoesNotContain("fixture-token", text);
        Assert.DoesNotContain("https://", text);
        Assert.DoesNotContain("PRIVATE-DOWNLINK-RESPONSE", text);

        using var restarted = new Api(ids, ids);
        Configure(restarted);
        await restarted.SignInAsync();
        if (status == HttpStatusCode.TooManyRequests)
        {
            using var signedOut = new Api(ids, ids);
            Assert.False(signedOut.Inventory.DiscardImportCheckpoint(checkpoint, setup.Settings.GogArchiveDirectory));
            Assert.True(File.Exists(checkpoint));
            var stillBlocked = await restarted.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
                work: Continue, checkpointFile: checkpoint);
            Assert.True(stillBlocked.RetryAt > DateTimeOffset.UtcNow);
            Assert.Empty(restarted.RequestPaths);
        }

        if (status == HttpStatusCode.TooManyRequests)
        {
            var editable = JsonNode.Parse(text)!;
            editable["RetryAt"] = DateTimeOffset.UtcNow.AddMinutes(-1);
            File.WriteAllText(checkpoint, editable.ToJsonString());
        }
        using var resumedApi = new Api(ids, ids);
        Configure(resumedApi);
        await resumedApi.SignInAsync();
        var resumed = await resumedApi.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
            work: Continue, checkpointFile: checkpoint);
        Assert.False(resumed.ReviewPaused);
        Assert.Equal(new[] { "/products/139", "/downlink/40" }, resumedApi.RequestPaths);
        Assert.Equal(40, resumed.Rows.Count(row => row.Status == GogArchiveImportStatus.Suggested));
        Assert.Equal(0, resumed.Metrics.InstallerOpens);
        Assert.False(File.Exists(checkpoint));
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);

        void Configure(Api api)
        {
            foreach (var id in ids)
                api.AddProduct(id, $"Game {id}", [], api.Group("windows", "en", "en1", "1", api.Part($"download-{id}.exe", id)));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task DeniedLibraryRequestStopsBeforeOwnershipAndRestoresAccessStatus(HttpStatusCode status)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Example/setup_example.exe", "data");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var checkpoint = root.GetPath("profile/preview.json");
        api.Failures["/account/getFilteredProducts"] = status;
        var stopped = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Equal(GogArchiveCatalogStatus.AccessDenied, stopped.CatalogStatus);
        Assert.Equal(new[] { "/account/getFilteredProducts" }, api.RequestPaths);
        Assert.Equal(status, stopped.HttpRestriction!.Status);
        if (status == HttpStatusCode.Unauthorized)
        {
            var stillUnauthorized = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
                work: Continue, checkpointFile: checkpoint);
            Assert.Equal(GogArchiveCatalogStatus.AccessDenied, stillUnauthorized.CatalogStatus);
            Assert.Single(api.RequestPaths);
        }

        using var restarted = new Api(["11"], ["11"]);
        await restarted.SignInAsync();
        var pending = await restarted.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Equal(GogArchiveCatalogStatus.AccessDenied, pending.CatalogStatus);
        Assert.True(pending.ReviewPaused);
        Assert.Empty(restarted.RequestPaths);
    }

    [Fact]
    public async Task CorruptStaleAndForeignCheckpointsDoNotSupplyConfirmationEvidence()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("archive/Example/installer.exe", "data");
        var checkpoint = root.GetPath("profile/preview.json");
        using var original = ApiFor("11");
        var setup = await GogArchiveAdoptionTests.Prepare(root, original);
        var first = await original.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review, checkpointFile: checkpoint);
        Assert.Equal(GogArchiveImportStatus.Suggested, Assert.Single(first.Rows).Status);
        // A completed review removes its checkpoint. The next preview records its in-memory metadata.
        await original.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        var serialized = File.ReadAllText(checkpoint);
        using var other = ApiFor("22");
        await other.SignInAsync("other");
        var accountChanged = await other.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Equal("22", Assert.Single(Assert.Single(accountChanged.Rows).Products).Id);
        Assert.DoesNotContain(accountChanged.Rows, row => row.Status == GogArchiveImportStatus.Suggested);

        File.WriteAllText(checkpoint, serialized);
        root.CreateFile("copy/Example/installer.exe", "data");
        using var replacement = ApiFor("11");
        await replacement.SignInAsync();
        var differentRoot = await replacement.Inventory.PreviewImportAsync(setup.Store,
            new DownloadSettings { GogArchiveDirectory = root.GetPath("copy") }, checkpointFile: checkpoint);
        Assert.Equal(GogArchiveImportStatus.Provisional, Assert.Single(differentRoot.Rows).Status);
        Assert.False(File.Exists(root.GetPath("copy/" + GogArchiveVolume.MarkerName)));

        var edited = JsonNode.Parse(serialized)!;
        edited["Products"]!["11"]!["FetchedAt"] = DateTimeOffset.UtcNow.AddDays(-2);
        using var stale = ApiFor("11");
        await stale.SignInAsync();
        File.WriteAllText(checkpoint, edited.ToJsonString());
        var preview = await stale.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Equal(GogArchiveImportStatus.Provisional, Assert.Single(preview.Rows).Status);
        Assert.Empty(stale.RequestPaths);

        File.WriteAllText(checkpoint, "{ invalid");
        using var corrupt = ApiFor("11");
        await corrupt.SignInAsync();
        var rebuilt = await corrupt.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Equal(GogArchiveImportStatus.Provisional, Assert.Single(rebuilt.Rows).Status);
        Assert.Equal(2, rebuilt.HttpResponses);

        static Api ApiFor(string id)
        {
            var fixture = new Api([id], [id]);
            fixture.AddProduct(id, "Example", [], fixture.Group("windows", "en", "en1", "1", fixture.Part("installer.exe", "data")));
            return fixture;
        }
    }

    [Fact]
    public async Task PreviewKeepsSequelAndEditionHintsOutOfBulkSelection()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13", "14"], ["11", "12", "13", "14"]);
        root.CreateFile("archive/Story/setup_story_2.exe", "another game");
        root.CreateFile("archive/Adventure/setup_adventure_goty.exe", "other edition");
        api.AddProduct("11", "Story", []);
        api.AddProduct("12", "Story II", []);
        api.AddProduct("13", "Adventure", []);
        api.AddProduct("14", "Adventure GOTY", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);

        var result = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);

        Assert.Equal(2, result.Rows.Count);
        Assert.DoesNotContain(result.Rows, row => row.Status is GogArchiveImportStatus.Suggested or GogArchiveImportStatus.Conflict);
        Assert.Contains(result.Rows, row => row.Path == "Story" && row.Reason == GogArchiveImportReason.FamilyUnclear);
        Assert.Equal(2, result.HttpResponses);
    }

    [Fact]
    public async Task GlobalReviewIncludesLegacyLeftOpenRowsAndStillLimitsRequestsByPlatformAndLanguage()
    {
        using var root = new TemporaryDirectory();
        root.CreateFile("archive/Box A/setup_first_(de).exe", "first");
        root.CreateFile("archive/Box B/setup_second.exe", "second");
        var checkpoint = root.GetPath("profile/preview.json");
        using var api = PrepareApi();
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.All(preview.Rows, row => Assert.Equal(GogArchiveImportStatus.Provisional, row.Status));
        var legacy = JsonNode.Parse(File.ReadAllText(checkpoint))!;
        legacy["LeftOpen"] = new JsonArray(JsonValue.Create("Box A"));
        var leftOpen = Assert.Single(legacy["Rows"]!.AsArray(), row => row!["Path"]!.GetValue<string>() == "Box A")!;
        leftOpen["Status"] = (int)GogArchiveImportStatus.NotAssessed;
        leftOpen["Reason"] = 9;
        File.WriteAllText(checkpoint, legacy.ToJsonString());

        using var restarted = PrepareApi();
        await restarted.SignInAsync();
        var reviewed = await restarted.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
            work: Review, checkpointFile: checkpoint);

        Assert.Equal(new[] { "/products/11", "/downlink/3", "/products/12", "/downlink/4" }, restarted.RequestPaths);
        Assert.Equal(4, reviewed.HttpResponses);
        Assert.Contains(reviewed.Rows, row => row.Path == "Box A" && row.Status == GogArchiveImportStatus.Suggested);
        Assert.Contains(reviewed.Rows, row => row.Path == "Box B" && row.Status == GogArchiveImportStatus.Suggested);
        Assert.Equal(0, reviewed.Metrics.InstallerOpens);
        Assert.False(File.Exists(checkpoint));

        static Api PrepareApi()
        {
            var fixture = new Api(["11", "12"], ["11", "12"]);
            fixture.AddProduct("11", "First", [],
                fixture.Group("windows", "en", "en", "1", fixture.Part("setup_first_(en).exe", "first", catalogSize: 1_048_576)),
                fixture.Group("linux", "de", "linux", "1", fixture.Part("setup_first_(de).sh", "first", catalogSize: 1_048_576)),
                fixture.Group("windows", "de", "de", "1", fixture.Part("setup_first_(de).exe", "first", catalogSize: 1_048_576)));
            fixture.AddProduct("12", "Second", [], fixture.Group("windows", "en", "en", "1", fixture.Part("setup_second.exe", "second")));
            return fixture;
        }
    }
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, GogArchiveCatalogStatus.AccessDenied)]
    [InlineData(HttpStatusCode.Forbidden, GogArchiveCatalogStatus.AccessDenied)]
    [InlineData(HttpStatusCode.TooManyRequests, GogArchiveCatalogStatus.RateLimited)]
    public async Task ProductRestrictionStopsRequestsButKeepsSuggestionsAndSafeHttpEvidence(
        HttpStatusCode status, object expected)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        root.CreateFile("archive/First boxes/setup_first.exe", "data");
        root.CreateFile("archive/Blocked/blocked-demo.exe", "data");
        root.CreateFile("archive/Unlabelled/custom.exe", "data");
        root.CreateFile("archive/Later/later-demo.exe", "data");
        root.CreateFile($"archive/Outside account/.retromind-gog-99-windows-{new string('A', 64)}", "");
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
            response.Headers.TryAddWithoutValidation("RateLimit", "\"private\";r=0;t=180;pk=\"private partition\"");
            return response;
        };

        await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/products/", StringComparison.Ordinal));
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review);

        Assert.Equal((GogArchiveCatalogStatus)expected, preview.CatalogStatus);
        Assert.Contains(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested && row.Products.Single().Id == "11");
        Assert.Contains(preview.Rows, row => row.Path == "Blocked" && row.Status == GogArchiveImportStatus.NotAssessed &&
            row.Products.Single().Id == "12");
        Assert.Contains(preview.Rows, row => row.Path == "Unlabelled" && row.Status == GogArchiveImportStatus.NotAssessed &&
            row.Products.Count == 0);
        Assert.Contains(preview.Rows, row => row.Path == "Outside account" && row.Status == GogArchiveImportStatus.Unknown);
        Assert.Equal(new[] { "/products/11", "/products/12" }, products);
        Assert.Equal("/products/12", api.RequestPaths[^1]);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.True(preview.HttpRestriction?.RetryAt > DateTimeOffset.UtcNow);
        var report = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportHttpFailure");
        Assert.Null(report.Exception);
        var context = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(report.Context);
        Assert.Equal("api.gog.com/products/{id}", context["Endpoint"]);
        Assert.Equal("12", context["ProductId"]);
        Assert.Equal(((int)status).ToString(), context["HttpStatus"]);
        Assert.Equal("2", context["SuccessfulResponsesBefore"]);
        Assert.Equal("0", context["SuccessfulLibraryResponsesBefore"]);
        Assert.Equal("0", context["SuccessfulOwnershipResponsesBefore"]);
        Assert.Equal("1", context["SuccessfulProductResponsesBefore"]);
        Assert.Equal("1", context["SuccessfulDownlinkResponsesBefore"]);
        Assert.Equal("True", context["BearerSent"]);
        Assert.Equal("180", context["Retry-After"]);
        Assert.Equal("200", context["RateLimit-Limit"]);
        Assert.Equal("0", context["RateLimit-Remaining"]);
        Assert.Equal("present", context["RateLimit-Policy"]);
        Assert.Equal("r=0; t=180", context["RateLimit"]);
        var run = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportPreviewRun" && entry.Context!["Phase"] == "Review");
        Assert.Equal(report.CorrelationId, run.CorrelationId);
        Assert.Equal("3", run.Context!["HttpResponses"]);
        Assert.Equal("1", run.Context["RowsSuggested"]);
        Assert.Equal("1", run.Context["RowsUnknown"]);
        Assert.Equal("3", run.Context["RowsNotAssessed"]);
        Assert.Contains(preview.Rows, row => row.Path == "Later" && row.Reason == GogArchiveImportReason.Interrupted);
        Assert.Equal("0", run.Context["InstallerBytesRead"]);
        Assert.True(long.Parse(run.Context["ElapsedMilliseconds"]) >= 0);
        var serialized = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("fixture-token", serialized);
        Assert.DoesNotContain("synthetic private body", serialized);
        Assert.DoesNotContain("opaque-partition-key", serialized);
        Assert.DoesNotContain("private partition", serialized);
    }

    [Fact]
    public async Task InterruptedDownlinkPreservesEarlierNamesFromTheSameGroup()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Example Game/custom-name.exe", "part one");
        root.CreateFile("archive/Example Game/second.bin", "second");
        api.AddProduct("11", "Example Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("custom-name.exe", "part one"), api.Part("second.bin", "second")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        api.Failures["/downlink/2"] = HttpStatusCode.TooManyRequests;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);

        await vm.FindImportSuggestions.ExecuteAsync(null);
        await vm.ReviewOpenImports.ExecuteAsync(null);

        Assert.Contains("429", vm.ImportStatus);
        Assert.Single(vm.ImportRows, row => row.Path == "Example Game" && row.Status == GogArchiveImportStatus.Suggested);
        Assert.Equal("/downlink/2", api.RequestPaths[^1]);
        var run = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportPreviewRun" && entry.Context!["Phase"] == "Review");
        Assert.Equal("1", run.Context!["SuccessfulDownlinkResponses"]);
        Assert.Equal("0", run.Context["SuccessfulChecksumResponses"]);
        Assert.Equal(GogArchiveManifestStatus.Missing, (await setup.Store.LoadAsync(setup.Settings)).Status);
    }

    [Fact]
    public async Task MissingProductKeepsPriorSuggestionsAndPermitsLaterProducts()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        root.CreateFile("archive/First boxes/setup_first.exe", "first");
        root.CreateFile("archive/Last boxes/setup_last.exe", "last");
        root.CreateFile("archive/Missing/demo.exe", "missing");
        api.AddProduct("11", "First", [], api.Group("windows", "en", "en1", "1", api.Part("setup_first.exe", "first")));
        api.AddProduct("13", "Last", [], api.Group("windows", "en", "en1", "1", api.Part("setup_last.exe", "last")));
        api.AddProduct("12", "Missing", []);
        api.Failures["/products/12"] = HttpStatusCode.NotFound;
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review);

        Assert.Equal(GogArchiveCatalogStatus.Partial, preview.CatalogStatus);
        Assert.Equal(new[] { "11", "13" }, preview.Rows.Where(row => row.Status == GogArchiveImportStatus.Suggested)
            .Select(row => row.Products.Single().Id).Order());
        Assert.Contains("/products/13", api.RequestPaths);
        Assert.Null(preview.HttpRestriction);
        Assert.Equal("404", Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportHttpFailure")
            .Context!["HttpStatus"]);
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

        Assert.DoesNotContain(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested);
        Provisional("Atom", "11");
        Provisional("Batman I - Arkham Asylum", "12");
        Provisional("Battlefleet Gothic - Armada I", "13");
        Provisional("Custom Boxes/Generation 1", "15");
        Provisional("Former releases", "21");
        Assert.Contains(preview.Rows, row => row.Path == "Identical Title" && row.Status == GogArchiveImportStatus.Ambiguous &&
            row.Products.Count == 2);
        Assert.Contains(preview.Rows, row => row.Path == "Mismatch Name" && row.Reason == GogArchiveImportReason.FamilyUnclear);
        Assert.Contains(preview.Rows, row => row.Path == "Previously Assigned" && row.Status == GogArchiveImportStatus.Confirmed);
        Assert.Contains(preview.Rows, row => row.Path == "Mystery" && row.Status == GogArchiveImportStatus.NotAssessed);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.Equal(0, preview.Metrics.HashPasses);
        Assert.Equal(0, preview.Metrics.BytesRead);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/checksum/", StringComparison.Ordinal));
        Assert.Equal(before, Snapshot(root));

        void Provisional(string path, string id) => Assert.Contains(preview.Rows, row => row.Path == path &&
            row.Status == GogArchiveImportStatus.Provisional && row.Products.Single().Id == id);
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
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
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
    public async Task OpenFilterHidesSavedAssignmentsButVerificationStillIncludesThem()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12"], ["11", "12"]);
        root.CreateFile("archive/Previously Assigned/setup_previously_assigned.sh", "registered");
        root.CreateFile("archive/Example Game/setup_example_game.sh", "new");
        api.AddProduct("11", "Previously Assigned", [],
            api.Group("linux", "en", "one", "1", api.Part("setup_previously_assigned.sh", "registered")));
        api.AddProduct("12", "Example Game", [],
            api.Group("linux", "en", "two", "1", api.Part("setup_example_game.sh", "new")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("11", "Previously Assigned", "Previously Assigned"));
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        var open = vm.ImportFilter;
        var suggested = Assert.Single(vm.ImportRows);
        Assert.Equal(GogArchiveImportStatus.Suggested, suggested.Status);
        Assert.Equal("12", suggested.Choice?.Id);

        vm.ImportFilter = Assert.Single(vm.ImportFilters, filter => filter.Key == nameof(GogArchiveImportStatus.Confirmed));
        Assert.Equal("11", Assert.Single(vm.ImportRows).Choice?.Id);
        vm.ImportFilter = open;
        vm.SelectedImportRow = suggested;
        vm.SelectAllImportSuggestions.Execute(null);
        await vm.SaveImportAssignments.ExecuteAsync(null);
        Assert.Empty(vm.ImportRows);
        Assert.Null(vm.SelectedImportRow);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        Assert.False(vm.SaveAndVerifyImport.CanExecute(null));
        Assert.True(vm.CanOpenImportActions);

        vm.ImportFilter = Assert.Single(vm.ImportFilters, filter => filter.Key == null);
        Assert.Equal(2, vm.ImportRows.Count(row => row.Status == GogArchiveImportStatus.Confirmed));
        vm.ImportFilter = open;
        Assert.True(vm.ResumeImport.CanExecute(null));
        await vm.ResumeImport.ExecuteAsync(null);
        Assert.Empty(vm.ImportRows);
        Assert.Equal(2, (await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts.Count);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task SaveAndVerifyOnlyAdoptsTheSelectedSetAndResumeDoesNotReadItsPayloadAgain(bool equalSize, int expectedDownlinks)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        const string pending = "setup_example_game_1.0_(12345).sh";
        const string selected = "setup_example_game_2.0_(23456).sh";
        var selectedBytes = equalSize ? "other" : "newer installer";
        root.CreateFile("archive/Example Game/" + pending, "older");
        root.CreateFile("archive/Example Game/" + selected, selectedBytes);
        api.AddProduct("11", "Example Game", [],
            api.Group("linux", "en", "one", "1.0", api.Part(pending, "older")),
            api.Group("linux", "en", "two", "2.0", api.Part(selected, selectedBytes)));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var confirmations = 0;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ =>
            {
                confirmations++;
                return Task.FromResult(true);
            }, setup.Store);
        await vm.FindImportSuggestions.ExecuteAsync(null);

        await Choose(pending);
        await vm.SaveImportAssignments.ExecuteAsync(null);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));

        await Choose(selected);
        Assert.True(vm.SaveAndVerifyImport.CanExecute(null));
        await vm.SaveAndVerifyImport.ExecuteAsync(null);
        Assert.Equal(2, confirmations);
        Assert.Empty(vm.ImportRows);
        Assert.True(vm.CanOpenImportActions);
        var afterSave = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(2, Assert.Single(afterSave.Manifest.Assignments).BoundInstallers.Length);
        var receipt = Assert.Single(afterSave.Receipts);
        Assert.Equal(selected, Assert.Single(receipt.Files).RelativePath);
        Assert.Null(receipt.CleanupConsent);
        Assert.Empty(receipt.Replaces);

        var requestCount = api.RequestPaths.Count;
        using var monitor = new GogArchiveManifestTests.OpenMonitor([root.GetPath("archive", "Example Game", selected)]);
        await vm.ResumeImport.ExecuteAsync(null);
        Assert.False(monitor.HasActivity());
        Assert.Equal(expectedDownlinks, api.RequestPaths.Skip(requestCount).Count(path => path.StartsWith("/downlink/", StringComparison.Ordinal)));
        Assert.Single(api.RequestPaths.Skip(requestCount), path => path.StartsWith("/checksum/", StringComparison.Ordinal));
        var resumed = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(2, resumed.Receipts.Count);
        Assert.Contains(resumed.Receipts, current => current.GenerationId == receipt.GenerationId);
        var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
        Assert.True(report.ShowEmpty);
        Assert.Equal(pending, Assert.Single(report.Rows).Installer);
        Assert.DoesNotContain(nameof(GogArchiveAdoptionStatus.AlreadyRecorded), report.BuildReport());

        async Task Choose(string name)
        {
            vm.SelectedImportRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == name);
            vm.OpenImportPicker.Execute(null);
            vm.ImportProductInput = "11";
            vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions, item => item.Product.Id == "11");
            if (vm.ResolveImportDlcs.ExecutionTask is { } lookup)
                await lookup;
            vm.UseImportChoice.Execute(null);
            Assert.True(vm.SelectedImportRow!.Chosen);
        }
    }

    [Theory]
    [InlineData("WindowClosing")]
    [InlineData("ViewModelDisposed")]
    [InlineData("Other")]
    [InlineData(null)]
    public async Task SaveAndVerifyPreservesTheAssignmentWhenVerificationIsCancelledOrFails(string? cancellationReason)
    {
        var cancel = cancellationReason != null;
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        root.CreateFile("archive/Example Game/setup_example_game.sh", "bad!");
        api.AddProduct("11", "Example Game", [], api.Group("linux", "en", "one", "1", api.Part("setup_example_game.sh", "good")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        Assert.Single(vm.ImportRows).Chosen = true;

        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeRequest = async (path, ct) =>
        {
            if (path == "/products/11")
            {
                requested.TrySetResult();
                if (cancel)
                    await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var operation = vm.SaveAndVerifyImport.ExecuteAsync(null);
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("11", Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).ProductId);
            switch (cancellationReason)
            {
                case "WindowClosing":
                    Assert.Same(operation, Assert.Single(vm.CancelImportWorkForClose()));
                    break;
                case "ViewModelDisposed":
                    vm.Dispose();
                    break;
                case "Other":
                    vm.SaveAndVerifyImport.Cancel();
                    break;
            }
        }
        finally
        {
            if (cancel)
                vm.SaveAndVerifyImport.Cancel();
            await operation;
        }
        Assert.Equal("11", Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).ProductId);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        Assert.Empty(vm.ImportRows);
        var diagnostics = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportVerificationRun").Context!;
        if (cancel)
        {
            Assert.Equal(cancellationReason, diagnostics["CancellationReason"]);
            Assert.DoesNotContain("LastInstallerFile", diagnostics.Keys);
        }
        else
            Assert.DoesNotContain("CancellationReason", diagnostics.Keys);
        if (cancellationReason == "ViewModelDisposed")
        {
            Assert.Null(vm.LastImportVerification);
            return;
        }
        Assert.True(vm.CanOpenImportActions);
        var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
        if (cancel)
            Assert.Contains(GogArchiveStrings.Get("Import.Results.Cancelled", "Verification cancelled"), report.Summary);
        else
        {
            var row = Assert.Single(report.VisibleRows);
            Assert.Equal("Example Game", row.Product);
            Assert.Equal("setup_example_game.sh", row.Installer);
            Assert.Contains(GogArchiveStrings.Get("Part.Different", "Checksum differs"), row.Finding);
        }
    }

    [Fact]
    public async Task SaveAndVerifyReturnsToArchiveAfterCancellationWithAPublishedReceipt()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12"], ["11", "12"]);
        root.CreateFile("archive/Alpha Game/setup_alpha_game.sh", "first");
        root.CreateFile("archive/Beta Game/setup_beta_game.sh", "second");
        api.AddProduct("11", "Alpha Game", [], api.Group("linux", "en", "one", "1", api.Part("setup_alpha_game.sh", "first")));
        api.AddProduct("12", "Beta Game", [], api.Group("linux", "en", "two", "1", api.Part("setup_beta_game.sh", "second")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var readyToPublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publications = 0;
        var timeout = TimeSpan.FromSeconds(10);
        var store = new GogArchiveManifestStore((phase, target) =>
        {
            if (phase != GogArchiveManifestCheckpoint.BeforeRename ||
                !target.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal) ||
                Interlocked.Increment(ref publications) != 2)
                return;
            readyToPublish.SetResult();
            allowPublication.Task.WaitAsync(timeout).GetAwaiter().GetResult();
        });

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
                _ => Task.FromResult(true), store);
            vm.OpenLocalImport.Execute(null);
            await vm.FindImportSuggestions.ExecuteAsync(null).WaitAsync(timeout);
            Assert.Equal(2, vm.ImportRows.Count);
            vm.SelectAllImportSuggestions.Execute(null);

            var operation = vm.SaveAndVerifyImport.ExecuteAsync(null);
            try
            {
                await readyToPublish.Task.WaitAsync(timeout);
                Assert.Single(GogArchiveAdoptionTests.ReceiptPaths(root));
                Assert.True(vm.IsImportPage);
                Assert.True(vm.IsTargetLocked);
                Assert.True(vm.Cancel.CanExecute(null));
                vm.Cancel.Execute(null);
            }
            finally
            {
                vm.SaveAndVerifyImport.Cancel();
                allowPublication.TrySetResult();
                await operation.WaitAsync(timeout);
            }

            var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
            Assert.Contains(GogArchiveStrings.Get("Import.Results.Cancelled", "Verification cancelled"), report.Summary);
            var published = Assert.Single(report.Rows, row => row.Successful);
            var diagnostics = Assert.Single(api.InventoryErrors.Reports, entry => entry.Code == "GogArchive.ImportVerificationRun").Context!;
            Assert.Equal("CancelButton", diagnostics["CancellationReason"]);
            Assert.Equal("Beta Game", diagnostics["LastInstallerDirectory"]);
            Assert.Equal("setup_beta_game.sh", diagnostics["LastInstallerFile"]);
            Assert.False(vm.IsTargetLocked);
            Assert.False(vm.Cancel.CanExecute(null));

            vm.BackToArchive.Execute(null);
            await Assert.IsAssignableFrom<Task>(vm.LoadAssignments.ExecutionTask).WaitAsync(timeout);
            Assert.True(vm.IsArchiveHome);
            Assert.False(vm.IsTargetLocked);
            Assert.Equal(2, vm.RegisteredArchiveProducts);
            Assert.Same(report, vm.LastImportVerification);

            var overview = await store.LoadOverviewAsync(setup.Settings).WaitAsync(timeout);
            var receipt = Assert.Single(overview.Receipts);
            Assert.Equal(published.Installer, Assert.Single(receipt.Files).RelativePath);
            Assert.True(vm.ResumeImport.CanExecute(null));
            await vm.ResumeImport.ExecuteAsync(null).WaitAsync(timeout);

            var resumed = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
            Assert.NotEqual(published.Installer, Assert.Single(resumed.Rows).Installer);
            Assert.Equal(2, GogArchiveAdoptionTests.ReceiptPaths(root).Length);
        }).WaitAsync(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task DetectedExecutablesAppearByDefaultAndRespectTheStatusFilter()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "13"], ["11", "13"]);
        const string installer = "setup_archive_game_1.2_(1234).ExE";
        const string storedInstaller = "INSTALL.EXE";
        var unassigned = new[] { "buck1.exe", "BUCK2.EXE", "BuCk3.eXe", "INSTALL.EXE" };
        foreach (var name in unassigned)
            root.CreateFile($"archive/Misc/{name}", name);
        root.CreateFile($"archive/Archive Game/{installer}", "GOG installer");
        root.CreateFile($"archive/Saved Game/{storedInstaller}", "manually assigned installer");
        api.AddProduct("11", "Archive Game", []);
        api.AddProduct("13", "Saved Game", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new GogArchiveAssignment("13", "Saved Game", "Saved Game", InstallerSets: [new("Saved Game", storedInstaller)]));
        var before = Snapshot(root);
        var manifest = File.ReadAllText(GogArchiveManifestTests.Primary(root));
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("Filtering must not ask to save."), setup.Store);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        var open = vm.ImportFilter;
        var namedInstaller = Assert.Single(vm.ImportRows, row => row.Status == GogArchiveImportStatus.Suggested);
        Assert.Equal(installer, namedInstaller.LocalFileName);
        Assert.DoesNotContain(vm.ImportRows, row => row.Status == GogArchiveImportStatus.Confirmed);
        var genericRows = vm.ImportRows.Where(row => row.Status == GogArchiveImportStatus.NotAssessed).ToArray();
        Assert.Equal(unassigned.Order(), genericRows.Select(row => row.LocalFileName).Order());
        Assert.All(genericRows, row => Assert.True(row.CanIgnore));

        var requests = api.RequestPaths.ToArray();
        var scans = api.InventoryErrors.Reports.Count();
        vm.ImportFilter = Assert.Single(vm.ImportFilters, filter => filter.Key == nameof(GogArchiveImportStatus.NotAssessed));
        Assert.Equal(genericRows, vm.ImportRows);
        vm.ImportFilter = Assert.Single(vm.ImportFilters, filter => filter.Key == nameof(GogArchiveImportStatus.Confirmed));
        Assert.Equal("13", Assert.Single(vm.ImportRows).PreviousProductId);
        vm.ImportFilter = open;
        Assert.Contains(namedInstaller, vm.ImportRows);
        Assert.All(genericRows, row => Assert.Contains(row, vm.ImportRows));
        Assert.Equal(requests, api.RequestPaths);
        Assert.Equal(scans, api.InventoryErrors.Reports.Count());
        Assert.Equal(manifest, File.ReadAllText(GogArchiveManifestTests.Primary(root)));
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public async Task SharedFolderShowsActualSetsAndSupportsIndependentManualChanges()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        const string main = "setup_game_1.0_(1234).exe";
        const string part = "setup_game_1.0_(1234)-1.bin";
        const string extra = "setup_game_mystery_extra_1.0_(1234).exe";
        root.CreateFile($"archive/Game/{main}", "main fixture");
        root.CreateFile($"archive/Game/{part}", "part fixture");
        root.CreateFile($"archive/Game/{extra}", "extra fixture");
        api.AddProduct("11", "Game", ["12"], api.Group("windows", "en", "en1", "current",
            api.Part("provider-current-name.exe", "unrelated")));
        api.AddProduct("12", "Special Bonus Chapter", []);
        api.AddProduct("13", "A different product", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var before = Snapshot(root);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);

        await vm.FindImportSuggestions.ExecuteAsync(null);
        var baseRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == main);
        var extraRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == extra);
        Assert.Equal(2, vm.ImportRows.Count);
        Assert.Equal(new[] { main, part }, baseRow.Installer!.Files);
        Assert.Contains(part, baseRow.LocalFiles);
        Assert.Empty(extraRow.Candidates);
        Assert.DoesNotContain(vm.ImportRows, row => row.LocalInstaller.Contains("provider-current-name"));
        Assert.Equal(before, Snapshot(root));
        var previewRun = api.InventoryErrors.Reports.Last().Context!;
        Assert.Equal("0", previewRun["InstallerOpens"]);
        Assert.Equal("0", previewRun["InstallerBytesRead"]);

        var requests = api.RequestPaths.ToArray();
        await Pick(baseRow, "game", "11");
        await Pick(extraRow, "bon chap", "12");
        await vm.SaveImportAssignments.ExecuteAsync(null);
        var stored = await setup.Store.LoadAsync(setup.Settings);
        Assert.Equal(main, Assert.Single(stored.Assignments.Single(item => item.ProductId == "11").BoundInstallers).FileName);
        Assert.Equal(extra, Assert.Single(stored.Assignments.Single(item => item.ProductId == "12").BoundInstallers).FileName);
        Assert.Empty(vm.ImportRows);
        var open = vm.ImportFilter;
        vm.ImportFilter = Assert.Single(vm.ImportFilters, filter => filter.Key == null);

        var assignedExtra = Assert.Single(vm.ImportRows, row => row.LocalFileName == extra);
        await Pick(assignedExtra, "different 13", "13");
        await vm.SaveImportAssignments.ExecuteAsync(null);
        stored = await setup.Store.LoadAsync(setup.Settings);
        Assert.Equal(new[] { "11", "13" }, stored.Assignments.Select(item => item.ProductId));
        Assert.Equal(extra, Assert.Single(stored.Assignments[1].BoundInstallers).FileName);

        vm.SelectedImportRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == extra);
        vm.RemoveImportChoice.Execute(null);
        await vm.SaveImportAssignments.ExecuteAsync(null);
        vm.ImportFilter = open;
        Assert.Equal(extra, Assert.Single(vm.ImportRows).LocalFileName);
        Assert.Equal(main, Assert.Single(Assert.Single((await setup.Store.LoadAsync(setup.Settings)).Assignments).BoundInstallers).FileName);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        Assert.Equal(requests.Concat(["/products/11", "/products/13"]), api.RequestPaths);
        Assert.Equal(before, Snapshot(root));

        async Task Pick(GogArchiveInventoryViewModel.ImportRow row, string query, string id)
        {
            vm.SelectedImportRow = row;
            Assert.True(vm.OpenImportPicker.CanExecute(null));
            vm.OpenImportPicker.Execute(null);
            vm.ImportProductInput = query;
            vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions, item => item.Product.Id == id);
            if (vm.ResolveImportDlcs.ExecutionTask is { } lookup)
                await lookup;
            Assert.True(vm.UseImportChoice.CanExecute(null));
            vm.UseImportChoice.Execute(null);
            Assert.True(row.Chosen);
        }
    }

    [Theory]
    [InlineData("gog_master_of_orion_2.0.0.2.sh", "Master of Orion Classic", "Master of Orion")]
    [InlineData("beholder_2_1_1_13306_25983.sh", "Beholder 2", "Beholder")]
    [InlineData("steamworld_heist_2_1_26995.sh", "SteamWorld Heist", "SteamWorld Heist II")]
    [InlineData("train_valley_2_1_9_5_94068.sh", "Train Valley 2", "Train Valley")]
    [InlineData("hand_of_fate_2_1_9_10_86498.sh", "Hand of Fate 2", "Hand of Fate")]
    public async Task CompetingFilenameTitlesRequireIndependentEvidence(string installer, string actual, string competitor)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        api.AddProduct("11", actual, []);
        api.AddProduct("12", competitor, []);
        const string folder = "Unsorted";
        var path = root.CreateFile($"archive/{folder}/{installer}", "local fixture");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([path]);

        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var unresolved = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == installer);
        Assert.Equal(GogArchiveImportStatus.Ambiguous, unresolved.Status);
        Assert.Equal(new[] { "11", "12" }, unresolved.Products.Select(product => product.Id).Order());

        var saved = new GogArchiveAssignment("11", actual, folder, InstallerSets: [new(folder, installer)]);
        await GogArchiveManifestTests.Save(setup.Store, setup.Settings, preview.Manifest, saved);
        var assigned = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var confirmed = Assert.Single(assigned.Rows, row => row.Installer?.Reference.FileName == installer);
        Assert.Equal(GogArchiveImportStatus.Confirmed, confirmed.Status);
        Assert.Equal("11", Assert.Single(confirmed.Products).Id);
        Assert.Equal(saved, Assert.Single(assigned.Manifest.Assignments));
        Assert.Equal(0, preview.Metrics.InstallerOpens + assigned.Metrics.InstallerOpens);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/products/") || path.StartsWith("/downlink/"));
        Assert.False(monitor.HasActivity());
    }

    [Theory]
    [InlineData("Unsorted", "setup_fallout_2_linux_1.2.3_(64bit)_(85664).exe", "fallout 2", "122")]
    [InlineData("Unsorted", "fallout_2_1_342_84153.sh", "fallout 2", "121,122")]
    [InlineData("Fallout II", "Launcher.exe", "fallout 2", "122")]
    [InlineData("Unsorted", "setup_mystery_game_1.2_(85664).exe", "mystery game", null)]
    [InlineData("Unsorted", "setup_anno_1800_(85664).exe", "anno 1800", null)]
    public async Task ProductPickerPrefillsFiltersAndSelectsTheEditableSearchText(string directory, string installer,
        string expectedQuery, string? expectedProduct)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["121", "122", "123"], ["121", "122", "123"]);
        api.AddProduct("121", "Fallout", []);
        api.AddProduct("122", "Fallout II", []);
        api.AddProduct("123", "Other Game", []);
        root.CreateFile($"archive/{directory}/{installer}", "fixture");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var timeout = TimeSpan.FromSeconds(10);

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var opened = new TaskCompletionSource<GogArchiveImportProductView>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var windows = new ManagedTestWindows(window =>
            {
                if (window is GogArchiveImportProductView picker)
                    opened.TrySetResult(picker);
            });
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
                _ => throw new InvalidOperationException("Opening the picker must not ask to save."), setup.Store);
            var archive = new GogArchiveInventoryView { DataContext = vm };
            archive.Show(windows.Owner);
            await vm.FindImportSuggestions.ExecuteAsync(null).WaitAsync(timeout);
            vm.SelectedImportRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == installer);
            var requests = api.RequestPaths.ToArray();

            Assert.True(vm.OpenImportPicker.CanExecute(null));
            vm.OpenImportPicker.Execute(null);
            var dialog = await opened.Task.WaitAsync(timeout);
            var search = dialog.FindControl<TextBox>("ProductSearch")!;
            Assert.Equal(expectedQuery, vm.ImportProductInput);
            Assert.Equal(expectedQuery, search.Text);
            Assert.Equal(expectedQuery, search.SelectedText);
            if (expectedProduct == null)
                Assert.Empty(vm.ImportProductOptions);
            else
                Assert.Equal(expectedProduct.Split(','), vm.ImportProductOptions.Select(option => option.Product.Id).Order());
            Assert.Null(vm.SelectedImportProduct);
            Assert.False(vm.UseImportChoice.CanExecute(null));
            Assert.False(vm.SelectedImportRow.IsManual);

            search.SelectedText = "Other Game";
            Assert.Equal("Other Game", vm.ImportProductInput);
            Assert.Equal("123", Assert.Single(vm.ImportProductOptions).Product.Id);
            Assert.Null(vm.SelectedImportProduct);
            Assert.False(vm.UseImportChoice.CanExecute(null));
            Assert.Equal(requests, api.RequestPaths);
            dialog.Close();
            archive.Close();
        }).WaitAsync(TimeSpan.FromSeconds(25));
        Assert.Empty((await setup.Store.LoadAsync(setup.Settings)).Assignments);
    }

    [Fact]
    public async Task ReadOnlyPickerLoadsAllMissingTitlesForTheSelectedDlcFamily()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12", "13"], ["11"]);
        root.CreateFile("archive/Game/setup_game_1.0_(1234).exe", "game");
        root.CreateFile("archive/Game/setup_game_extra_1.0_(1234).exe", "extra");
        api.AddProduct("11", "Game", ["12", "13"]);
        api.AddProduct("12", "Extra Story", []);
        api.AddProduct("13", "Other DLC", []);
        await api.SignInAsync();
        var settings = new DownloadSettings { GogArchiveDirectory = root.GetPath("archive") };
        var store = new GogArchiveManifestStore();
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("The read-only picker must not ask to save."), store);

        var before = Snapshot(root);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        await vm.ReviewOpenImports.ExecuteAsync(null);
        vm.SelectedImportRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == "setup_game_extra_1.0_(1234).exe");
        Assert.Empty(vm.SelectedImportRow.Candidates);
        var requests = api.RequestPaths.ToArray();

        vm.OpenImportPicker.Execute(null);
        vm.ImportProductInput = "game 12";
        vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions);
        Assert.Equal("11", vm.SelectedImportProduct.Product.BaseProductId);
        Assert.Equal(requests, api.RequestPaths);
        Assert.True(vm.SelectedImportProduct.NeedsTitle);
        Assert.False(vm.ResolveImportTitle.CanExecute(null));
        Assert.False(vm.SelectedImportRow.Chosen);
        Assert.False(vm.CanResolveImportDlcs);
        vm.ImportProductInput = "game";
        vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions, item => item.Product.Id == "11");
        await vm.ResolveImportDlcs.ExecutionTask!;
        Assert.Equal(requests.Concat(["/products/12", "/products/13"]), api.RequestPaths);
        Assert.Equal("Extra Story", Assert.Single(vm.ImportProductOptions, item => item.Product.Id == "12").Product.Title);
        Assert.Equal("11", vm.SelectedImportProduct!.Product.Id);
        Assert.False(vm.ResolveImportDlcs.CanExecute(null));
        vm.ImportProductInput = "Other DLC";
        Assert.Equal("13", Assert.Single(vm.ImportProductOptions).Product.Id);
        vm.ImportProductInput = "Extra Story";
        vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions);
        vm.UseImportChoice.Execute(null);
        Assert.True(vm.SelectedImportRow.Chosen);
        Assert.Equal("Extra Story", vm.SelectedImportRow.Products);
        Assert.False(vm.SaveImportAssignments.CanExecute(null));
        vm.RemoveImportChoice.Execute(null);
        Assert.False(vm.SelectedImportRow.Chosen);
        Assert.False(File.Exists(root.GetPath("archive/" + GogArchiveManifest.FileName)));
        Assert.False(File.Exists(root.GetPath("archive/" + GogArchiveVolume.MarkerName)));
        Assert.Equal(before, Snapshot(root));
    }

    [Theory]
    [InlineData("Chained Echoes", "Ashes of Elrant", "chained_echoes_ashes_of_elrant_1_342_84153.sh", "missing")]
    [InlineData("Chained Echoes", "Ashes of Elrant", "chained_echoes_ashes_of_elrant_1_342_84153.sh", "expanded")]
    [InlineData("BATTLETECH", "Flashpoint", "battletech_flashpoint_1_9_1_686r_36568.sh", "legacy")]
    [InlineData("BATTLETECH", "Flashpoint", "battletech_flashpoint_1_9_1_686r_36568.sh", "idsOnly")]
    [InlineData("BATTLETECH", "Flashpoint", "battletech_flashpoint_1_9_1_686r_36568.sh", "empty")]
    [InlineData("Battlefleet Gothic: Armada", "Space Marines", "setup_battlefleet_gothic_armada_-_space_marines_1.0.12_(64bit)_(41732).exe", "expanded")]
    public async Task ManualDlcPickerReusesCatalogAndFetchesOnlyTheSelectedBaseGame(string baseTitle, string dlcTitle,
        string installer, string cache)
    {
        const string baseId = "121";
        const string ownedDlc = "122";
        const string unownedDlc = "123";
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var seed = NewApi();
        var folder = baseTitle.Replace(':', ' ');
        root.CreateFile($"archive/{folder}/{installer}", "fixture");
        var setup = await GogArchiveAdoptionTests.Prepare(root, seed, new GogArchiveAssignment(baseId, baseTitle, folder));
        var checkpoint = root.GetPath("profile/import.json");
        await seed.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        var savedCache = GogArchiveImportCheckpoint.Load(checkpoint)!;
        if (cache != "missing")
        {
            savedCache.Products[baseId] = new(baseTitle, null, [ownedDlc, unownedDlc], [], DateTimeOffset.UtcNow,
                DlcTitles: cache switch
                {
                    "expanded" => new Dictionary<string, string> { [ownedDlc] = dlcTitle, [unownedDlc] = "Unowned Extra" },
                    "empty" => new Dictionary<string, string>(),
                    _ => null
                });
            savedCache.Save(checkpoint);
        }

        using var api = NewApi();
        await api.SignInAsync();
        api.InspectRequest = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/products/" + baseId)
            {
                Assert.Contains("expanded_dlcs", request.RequestUri.Query);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme, ignoreCase: true);
            }
        };
        var baseline = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Empty(api.RequestPaths);
        Assert.Equal(0, baseline.Metrics.InstallerOpens);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(true), setup.Store);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        vm.SelectedImportRow = Assert.Single(vm.ImportRows, row => row.LocalFileName == installer);
        if (cache != "expanded")
        {
            Assert.Equal(GogArchiveImportStatus.NotAssessed, vm.SelectedImportRow.Status);
            Assert.Empty(vm.SelectedImportRow.Candidates);
        }
        vm.OpenImportPicker.Execute(null);
        if (cache == "expanded")
        {
            Assert.Equal(GogArchiveImportNames.Title(dlcTitle), vm.ImportProductInput);
            Assert.Equal(ownedDlc, Assert.Single(vm.ImportProductOptions).Product.Id);
        }
        Assert.Null(vm.SelectedImportProduct);
        Assert.False(vm.UseImportChoice.CanExecute(null));
        vm.ImportProductInput = baseTitle;
        Assert.Empty(api.RequestPaths);
        vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions, item => item.Product.Id == baseId);
        if (cache != "expanded")
            await vm.ResolveImportDlcs.ExecutionTask!;
        else
            Assert.Null(vm.ResolveImportDlcs.ExecutionTask);

        Assert.Equal(new[] { baseId, ownedDlc }, vm.ImportProductOptions.Select(item => item.Product.Id));
        Assert.False(vm.ResolveImportDlcs.CanExecute(null));
        vm.ImportProductInput = dlcTitle;
        var option = Assert.Single(vm.ImportProductOptions);
        Assert.Equal(ownedDlc, option.Product.Id);
        Assert.Equal(baseId, option.Product.BaseProductId);
        Assert.True(option.IsDlc);
        Assert.False(vm.SelectedImportRow.Chosen);

        vm.ImportProductInput = unownedDlc;
        Assert.Empty(vm.ImportProductOptions);
        vm.ImportProductInput = ownedDlc;
        vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions);
        vm.UseImportChoice.Execute(null);
        await vm.SaveImportAssignments.ExecuteAsync(null);

        var manifest = await setup.Store.LoadAsync(setup.Settings);
        Assert.Equal(new[] { baseId, ownedDlc }, manifest.Assignments.Select(assignment => assignment.ProductId));
        var assignment = manifest.Assignments[1];
        Assert.Equal(baseId, assignment.BaseProductId);
        Assert.Equal(folder, assignment.RelativePath);
        Assert.Equal(installer, Assert.Single(assignment.BoundInstallers).FileName);
        Assert.Empty(manifest.Assignments[0].BoundInstallers);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        string[] expected = cache switch
        {
            "expanded" => [],
            "empty" => ["/products/" + ownedDlc],
            "idsOnly" => ["/products/" + baseId, "/products/" + ownedDlc],
            _ => ["/products/" + baseId]
        };
        Assert.Equal(expected, api.RequestPaths);
        Assert.Equal(0, api.DownlinksRequested);
        Assert.Equal(0, api.ChecksumsRequested);

        Api NewApi()
        {
            var fixture = new Api([baseId, ownedDlc], [baseId]);
            fixture.AddProduct(baseId, baseTitle, []);
            fixture.AddProduct(ownedDlc, dlcTitle, []);
            fixture.Responses["/products/" + baseId] = () => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = baseId, title = baseTitle, downloads = new { installers = Array.Empty<object>() },
                    expanded_dlcs = new[] { new { id = ownedDlc, title = cache == "idsOnly" ? null : dlcTitle },
                        new { id = unownedDlc, title = (string?)"Unowned Extra" } }
                }), Encoding.UTF8, "application/json")
            };
            return fixture;
        }
    }

    [Fact]
    public async Task DlcPickerKeepsTheLatestExplicitSelectionAndReusesInFlightAndCachedResults()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12", "21", "22", "31"], ["11", "21", "31"]);
        root.CreateFile("archive/Unknown/setup_unknown.exe", "fixture");
        api.AddProduct("11", "First Game", ["12"]);
        api.AddProduct("12", "First Expansion", []);
        api.AddProduct("21", "Second Game", ["22"]);
        api.AddProduct("22", "Second Expansion", []);
        api.AddProduct("31", "Third Game", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeRequest = async (path, ct) =>
        {
            if (path == "/products/11")
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            if (path == "/products/21")
            {
                nextStarted.TrySetResult();
                await releaseNext.Task.WaitAsync(ct);
            }
        };
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("The product picker must not ask to save."), setup.Store);
        await vm.FindImportSuggestions.ExecuteAsync(null);
        var baseline = api.RequestPaths.ToArray();
        vm.SelectedImportRow = Assert.Single(vm.ImportRows);
        vm.OpenImportPicker.Execute(null);
        vm.ImportProductInput = "game";
        Assert.Null(vm.SelectedImportProduct);
        Assert.Equal(baseline, api.RequestPaths);

        try
        {
            Pick("11");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var operation = vm.ResolveImportDlcs.ExecutionTask!;
            Assert.True(vm.IsDlcLookupRunning);
            Assert.False(vm.IsTargetLocked);
            Assert.False(vm.CanResolveImportDlcs);

            Pick("31");
            Pick("11");
            Pick("21");
            vm.ImportProductInput = "Second Game";
            Assert.Same(operation, vm.ResolveImportDlcs.ExecutionTask);
            Assert.Equal(baseline.Append("/products/11"), api.RequestPaths);
            release.TrySetResult();

            await nextStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Second Game", vm.ImportProductInput);
            Assert.Equal("21", vm.SelectedImportProduct!.Product.Id);
            Assert.DoesNotContain(vm.ImportProductOptions, item => item.Product.Id == "12");
            releaseNext.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            releaseNext.TrySetResult();
        }

        Assert.False(vm.IsDlcLookupRunning);
        Assert.Equal("Second Game", vm.ImportProductInput);
        Assert.Equal(new[] { "21", "22" }, vm.ImportProductOptions.Select(item => item.Product.Id));
        Assert.False(vm.SelectedImportRow.Chosen);
        vm.ImportProductInput = "game";
        Pick("11");
        Pick("21");
        Assert.Equal(baseline.Concat(["/products/11", "/products/12", "/products/21", "/products/22"]), api.RequestPaths);
        Assert.Empty((await setup.Store.LoadAsync(setup.Settings)).Assignments);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));

        void Pick(string id) => vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions, option => option.Product.Id == id);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task DlcPickerOnlyRetriesAnIncompleteLookupOnRequest(HttpStatusCode failure)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12", "13"], ["11"]);
        root.CreateFile("archive/Game/setup_game_expansion_1.0_(1234).exe", "fixture");
        api.AddProduct("11", "Game", ["12", "13"]);
        api.AddProduct("12", "First Expansion", []);
        api.AddProduct("13", "Second Expansion", []);
        api.Responses["/products/13"] = () =>
        {
            var response = new HttpResponseMessage(failure);
            if (failure == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return response;
        };
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("The product picker must not ask to save."), setup.Store);

        await vm.FindImportSuggestions.ExecuteAsync(null);
        var baseline = api.RequestPaths.ToArray();
        vm.SelectedImportRow = Assert.Single(vm.ImportRows);
        vm.OpenImportPicker.Execute(null);
        vm.ImportProductInput = "game";
        Assert.Empty(api.RequestPaths.Skip(baseline.Length));
        Assert.False(vm.CanResolveImportDlcs);
        PickBase();
        await vm.ResolveImportDlcs.ExecutionTask!;
        var attempted = baseline.Concat(["/products/11", "/products/12", "/products/13"]).ToArray();
        Assert.Equal(attempted, api.RequestPaths);
        Assert.True(vm.CanResolveImportDlcs);
        Assert.True(vm.HasDlcLookupStatus);
        Assert.Equal("First Expansion", Assert.Single(vm.ImportProductOptions, item => item.Product.Id == "12").Product.Title);

        vm.ImportProductInput = "First Expansion";
        Assert.Single(vm.ImportProductOptions);
        vm.ImportProductInput = "game";
        PickBase();
        Assert.Equal(attempted, api.RequestPaths);
        api.Responses.Remove("/products/13");
        Assert.True(vm.ResolveImportDlcs.CanExecute(null));
        await vm.ResolveImportDlcs.ExecuteAsync(null);

        if (failure == HttpStatusCode.TooManyRequests)
        {
            Assert.Equal(attempted, api.RequestPaths);
            Assert.True(vm.CanResolveImportDlcs);
        }
        else
        {
            Assert.Equal(attempted.Append("/products/13"), api.RequestPaths);
            Assert.False(vm.CanResolveImportDlcs);
            Assert.Equal("Second Expansion", Assert.Single(vm.ImportProductOptions, item => item.Product.Id == "13").Product.Title);
        }
        Assert.False(vm.SelectedImportRow.Chosen);
        Assert.Empty((await setup.Store.LoadAsync(setup.Settings)).Assignments);

        void PickBase() => vm.SelectedImportProduct = Assert.Single(vm.ImportProductOptions, item => item.Product.Id == "11");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task DlcTitleLookupSavesPartialResultsAndRespectsOwnershipAndProviderRestrictions(HttpStatusCode failure)
    {
        const string baseId = "1482783682";
        const string preNamed = "1158431875";
        const string firstMissing = "1314028793";
        const string failing = "1489389825";
        const string lastMissing = "1733220395";
        const string unowned = "1895718372";
        const string otherGame = "2000000001";
        const string otherDlc = "2000000002";
        using var root = new TemporaryDirectory();
        using var api = NewApi();
        root.CreateFile("archive/BATTLETECH/battletech_flashpoint_1_9_1_686r_36568.sh", "fixture");
        root.CreateFile("archive/Other Game/custom.exe", "fixture");
        var before = Snapshot(root);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var checkpoint = root.GetPath("profile/import.json");
        await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        var cached = GogArchiveImportCheckpoint.Load(checkpoint)!;
        cached.Products[baseId] = new("BATTLETECH", null, [preNamed, firstMissing, failing, lastMissing, unowned], [],
            DateTimeOffset.UtcNow, DlcTitles: new Dictionary<string, string> { [preNamed] = "Expanded DLC" }, DlcLookupCompleted: true);
        cached.Products[otherGame] = new("Other Game", null, [otherDlc], [], DateTimeOffset.UtcNow);
        cached.Save(checkpoint);

        using var active = NewApi();
        await active.SignInAsync();
        active.Responses["/products/" + failing] = () =>
        {
            var response = new HttpResponseMessage(failure);
            if (failure == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return response;
        };
        var preview = await active.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        var product = Assert.Single(preview.Products, item => item.Id == baseId);
        Assert.DoesNotContain(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested &&
            row.Products.Any(item => item.BaseProductId == baseId));
        Assert.Empty(active.RequestPaths);
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        var (catalog, status) = await active.Inventory.ResolveImportProductAsync(preview, product, loadDlcs: true,
            setup.Settings.GogArchiveDirectory!, checkpoint, CancellationToken.None);

        Assert.NotNull(catalog);
        var reportsRestriction = failure != HttpStatusCode.NotFound;
        string[] expected = reportsRestriction ? ["/products/" + firstMissing, "/products/" + failing]
            : ["/products/" + firstMissing, "/products/" + failing, "/products/" + lastMissing];
        Assert.Equal(expected, active.RequestPaths);
        Assert.Equal(failure switch
        {
            HttpStatusCode.NotFound => GogArchiveCatalogStatus.Partial,
            HttpStatusCode.TooManyRequests => GogArchiveCatalogStatus.RateLimited,
            _ => GogArchiveCatalogStatus.AccessDenied
        }, status);
        Assert.Equal("Expanded DLC", Assert.Single(catalog.Products, item => item.Id == preNamed).Title);
        Assert.Equal("First resolved title", Assert.Single(catalog.Products, item => item.Id == firstMissing).Title);
        Assert.False(Assert.Single(catalog.Products, item => item.Id == failing).HasKnownTitle);
        Assert.Equal(!reportsRestriction, Assert.Single(catalog.Products, item => item.Id == lastMissing).HasKnownTitle);
        Assert.DoesNotContain(catalog.Products, item => item.Id == unowned);
        Assert.False(Assert.Single(catalog.Products, item => item.Id == otherDlc).HasKnownTitle);
        Assert.Equal(before, Snapshot(root));

        using var reopened = NewApi();
        await reopened.SignInAsync();
        var afterRestart = await reopened.Inventory.PreviewImportAsync(setup.Store, setup.Settings, checkpointFile: checkpoint);
        Assert.Equal("First resolved title", Assert.Single(afterRestart.Products, item => item.Id == firstMissing).Title);
        Assert.Equal(reportsRestriction, afterRestart.ReviewPaused);
        if (failure == HttpStatusCode.TooManyRequests)
            Assert.True(afterRestart.RetryAt > DateTimeOffset.UtcNow);
        if (failure == HttpStatusCode.Forbidden)
        {
            var resumed = await reopened.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
                work: Continue, checkpointFile: checkpoint);
            Assert.False(resumed.ReviewPaused);
            Assert.Empty(reopened.RequestPaths);
            reopened.AddProduct(failing, "Previously blocked title", []);
            var (complete, completedStatus) = await reopened.Inventory.ResolveImportProductAsync(resumed, product,
                loadDlcs: true, setup.Settings.GogArchiveDirectory!, checkpoint, CancellationToken.None);
            Assert.Equal(GogArchiveCatalogStatus.Available, completedStatus);
            Assert.NotNull(complete);
            Assert.All(complete.Products.Where(item => item.BaseProductId == baseId), item => Assert.True(item.HasKnownTitle));
            Assert.Equal(new[] { "/products/" + failing, "/products/" + lastMissing }, reopened.RequestPaths);
        }
        else
            Assert.Empty(reopened.RequestPaths);

        Api NewApi()
        {
            var fixture = new Api([baseId, preNamed, firstMissing, failing, lastMissing, otherGame, otherDlc], [baseId, otherGame]);
            fixture.AddProduct(baseId, "BATTLETECH", []);
            fixture.AddProduct(firstMissing, "First resolved title", []);
            fixture.AddProduct(lastMissing, "Last resolved title", []);
            fixture.AddProduct(otherGame, "Other Game", []);
            return fixture;
        }
    }

    [Fact]
    public async Task SetScopeDoesNotAuthorizeAnotherVariantAndRejectsReplacingTheSelectedLocalFile()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string main = "setup_game_1.0_(1234).exe";
        const string another = "setup_game_2.0_(4321).exe";
        var firstFile = root.CreateFile($"archive/Game/{main}", "one");
        root.CreateFile($"archive/Game/{another}", "two");
        api.AddProduct("11", "Game", [], api.Group("windows", "en", "first", "1",
                api.Part(main, "one")), api.Group("windows", "en", "second", "2", api.Part(another, "two")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings);
        var row = Assert.Single(preview.Rows, item => item.Installer?.Reference.FileName == main);
        var assignment = new GogArchiveAssignment("11", "Game", "Game");

        var saved = await setup.Store.AddImportAssignmentsAsync(setup.Settings, preview.Manifest,
            [new(assignment, preview.Directories["Game"], row.Installer)], () => true, CancellationToken.None);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));
        var adoption = await Verify(api, setup, saved.Snapshot!);
        Assert.Equal(main, Assert.Single(GogArchiveAdoptionTests.Saved(adoption).Files).RelativePath);
        Assert.Equal(1, adoption.Metrics!.HashPasses);

        File.Move(firstFile, firstFile + ".old");
        root.CreateFile($"archive/Game/{main}", "new");
        var stale = await setup.Store.AddImportAssignmentsAsync(setup.Settings, saved.Snapshot!,
            [new(assignment, preview.Directories["Game"], row.Installer, PreviousProductId: "11")],
            () => true, CancellationToken.None);
        Assert.Equal(GogArchiveManifestWriteStatus.Stale, stale.Status);
    }

    [Fact]
    public async Task AdoptionKeepsDlcAndOnlyThePresentLanguageAndSkipsClearlyDifferentFiles()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12", "13", "14"], ["11", "13", "14"]);
        const string german = "german fixture";
        root.CreateFile("archive/Game/Older/setup_(de).exe", german);
        root.CreateFile($"archive/Game/.retromind-gog-12-windows-{new string('A', 64)}", "");
        root.CreateFile("archive/Game/Older/setup_de-1.bin", "part one");
        root.CreateFile("archive/Game/setup_game_dlc.exe", "addon");
        root.CreateFile("archive/Game/MOD.exe", "protected mod");
        root.CreateFile("archive/Older Game/setup_old.exe", "wrong size");
        root.CreateFile("archive/Older Game/setup_old-1.bin", "matching size");
        root.CreateFile("archive/Linux/setup_linux.sh", "native linux");
        api.AddProduct("11", "Game", ["12"],
            new[] { "de", "en", "es", "fr", "it", "pl" }.Select(language => api.Group("windows", language, "same", "1",
                api.Part($"setup_({language}).exe", german, fileId: "installer0"),
                api.Part($"setup_{language}-1.bin", "part one", fileId: "installer1"))).ToArray());
        var md5 = Convert.ToHexString(MD5.HashData("addon"u8));
        api.AddProduct("12", "Game DLC", [], api.Group("windows", "en", "same", "1",
            api.Part("setup_game_dlc.exe", "addon", catalogSize: 1_048_576, fileId: "installer0")));
        api.Responses["/downlink/13"] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                downlink = "https://cdn.example.invalid/files/setup_game_dlc.exe",
                checksum = "https://cdn.example.invalid/checksums/setup_game_dlc.exe.xml"
            }), Encoding.UTF8, "application/json")
        };
        api.Responses["/checksums/setup_game_dlc.exe.xml"] = () => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"<file md5=\"{md5}\" total_size=\"5\"/>", Encoding.UTF8, "binary/octet-stream")
        };
        api.AddProduct("13", "Older Game", [], api.Group("windows", "en", "same", "new", api.Part("setup_old.exe", "new"),
            api.Part("setup_old-1.bin", "matching size")));
        api.AddProduct("14", "Linux", [], api.Group("linux", "en", "same", "1", api.Part("setup_linux.sh", "native linux")));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Review);
        Assert.Contains(preview.Rows, row => row.Path == "Game" && row.Status == GogArchiveImportStatus.Suggested &&
            row.Products.Single() is { Id: "12", BaseProductId: "11" });
        var baseSet = Assert.Single(preview.Rows, row => row.Status == GogArchiveImportStatus.Suggested && row.Products[0].Id == "11");
        Assert.Equal(["setup_(de).exe", "setup_de-1.bin"], baseSet.Installer!.Files);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExplicitDlcSetsVerifyIndependentlyInASharedFolder(bool onlyDlcs, bool withConflicts)
    {
        using var root = new TemporaryDirectory();
        const string folder = "Example Game";
        const string baseId = "11";
        const string otherBaseId = "12";
        const string main = "setup_example_game_10.0.6.01_(85664).exe";
        var dlcs = Enumerable.Range(20, 10).Select(number => new GogArchiveAssignment(number.ToString(),
            $"Expansion {number}", folder, baseId,
            InstallerSets: [new(folder, $"setup_example_game_expansion_{number}_10.0.6.01_(85664).exe")])).ToArray();
        var dlcIds = dlcs.Select(dlc => dlc.ProductId).ToArray();
        using var api = new Api(dlcIds.Prepend(baseId).Append(otherBaseId).ToArray(), [baseId, otherBaseId]);
        root.CreateFile($"archive/{folder}/{main}", "main installer");
        api.AddProduct(baseId, "Example Game", dlcIds,
            api.Group("windows", "en", "game", "10.0.6.01", api.Part(main, "main installer")));
        foreach (var dlc in dlcs)
        {
            var file = dlc.BoundInstallers[0].FileName;
            var content = dlc.ProductTitle!;
            root.CreateFile($"archive/{folder}/{file}", withConflicts && dlc == dlcs[0] ? new string('x', content.Length) : content);
            // Like the real Order of Battle catalogue, DLC detail responses do not name their parent.
            var parts = new List<object> { api.Part(file, content) };
            if (withConflicts && dlc == dlcs[2])
                parts.Add(api.Part(dlcs[3].BoundInstallers[0].FileName, dlcs[3].ProductTitle!));
            var groups = new List<object> { api.Group("windows", "en", "en", "10.0.6.01", parts.ToArray()) };
            if (withConflicts && dlc == dlcs[1])
                groups.Add(api.Group("windows", "de", "de", "10.0.6.01", api.Part(file, content)));
            api.AddProduct(dlc.ProductId, content, [], groups.ToArray());
        }
        if (withConflicts)
        {
            var dlc = dlcs[4];
            var group = api.Group("windows", "en", "en", "10.0.6.01", api.Part(dlc.BoundInstallers[0].FileName, dlc.ProductTitle!));
            api.Responses[$"/products/{dlc.ProductId}"] = () => ProductResponse(dlc, group, otherBaseId);
        }

        var baseAssignment = new GogArchiveAssignment(baseId, "Example Game", folder, InstallerSets: [new(folder, main)]);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api, [baseAssignment, .. dlcs]);
        GogArchivePackageReceipt? existingBase = null;
        if (onlyDlcs)
            existingBase = GogArchiveAdoptionTests.Saved(await api.Inventory.AdoptAsync(setup.Store, setup.Settings,
                setup.Snapshot, null, importProducts: new HashSet<string> { baseId }));

        var before = Snapshot(root);
        var existingRequests = api.RequestPaths.Count;
        var selected = onlyDlcs ? dlcs : [baseAssignment, .. dlcs];
        var references = selected.ToLookup(assignment => assignment.ProductId,
            assignment => (GogArchiveInstallerReference?)assignment.BoundInstallers[0]);
        var result = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, setup.Snapshot, null,
            importProducts: references.Select(group => group.Key).ToHashSet(StringComparer.Ordinal), importInstallers: references);

        Assert.False(result.Cancelled);
        Assert.Equal(selected.Select(assignment => "/products/" + assignment.ProductId).Order(), api.RequestPaths.Skip(existingRequests)
            .Where(path => path.StartsWith("/products/", StringComparison.Ordinal)).Order());
        Assert.Equal(selected.Select(assignment => assignment.ProductId).Order(), result.Items.Select(item => item.ProductId).Order());
        if (!withConflicts)
            Assert.Equal(selected.Length, result.Metrics!.HashPasses);
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(before, Snapshot(root));
        Assert.Equal(setup.Snapshot.Assignments.ToArray(), overview.Manifest.Assignments.ToArray());
        Assert.Empty(overview.Issues);
        if (existingBase != null)
            Assert.Equal(existingBase.GenerationId, Assert.Single(overview.Receipts, receipt => receipt.Assignment.ProductId == baseId).GenerationId);
        var rejected = withConflicts ? new[] { dlcIds[0], dlcIds[1], dlcIds[2], dlcIds[4] } : [];
        foreach (var assignment in selected.Where(assignment => !rejected.Contains(assignment.ProductId)))
        {
            var item = Assert.Single(result.Items, item => item.ProductId == assignment.ProductId);
            Assert.Equal(GogArchiveAdoptionStatus.Saved, item.Status);
            Assert.Equal(assignment.BoundInstallers[0].FileName, Assert.Single(item.Receipt!.Files).RelativePath);
            Assert.Equal(assignment, item.Receipt.Assignment);
        }

        if (withConflicts)
        {
            var checksum = Assert.Single(result.Items, item => item.ProductId == dlcIds[0]);
            Assert.Equal(GogArchiveAdoptionStatus.Rejected, checksum.Status);
            Assert.Equal(GogArchiveAdoptionIssue.None, checksum.Issue);
            var part = Assert.Single(checksum.PartIssues!);
            Assert.Equal(GogArchivePartStatus.Different, part.Status);
            Assert.Equal(dlcs[0].BoundInstallers[0].FileName, part.Name);
            Assert.Contains(GogArchiveStrings.Get("Part.Different", "Checksum differs"), GogArchiveImportResultsViewModel.DescribeFindings(checksum));

            var variants = Assert.Single(result.Items, item => item.ProductId == dlcIds[1]);
            Assert.Equal(GogArchiveAdoptionStatus.Rejected, variants.Status);
            Assert.Equal(GogArchiveAdoptionIssue.AmbiguousVariants, variants.Issue);
            Assert.Equal(2, variants.Variants.Count);

            var conflict = Assert.Single(result.Items, item => item.ProductId == dlcIds[2]);
            Assert.Equal(GogArchiveAdoptionStatus.Rejected, conflict.Status);
            var parentConflict = Assert.Single(result.Items, item => item.ProductId == dlcIds[4]);
            Assert.Equal(GogArchiveAdoptionStatus.Rejected, parentConflict.Status);
            Assert.Equal(GogArchiveAdoptionIssue.Ambiguous, parentConflict.Issue);
            Assert.DoesNotContain(overview.Receipts, receipt => rejected.Contains(receipt.Assignment.ProductId));
        }

        static HttpResponseMessage ProductResponse(GogArchiveAssignment dlc, object group, string baseProductId) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = dlc.ProductId, title = dlc.ProductTitle, base_product = new { id = baseProductId },
                downloads = new { installers = new[] { group } }
            }), Encoding.UTF8, "application/json")
        };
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
        root.CreateFile("archive/A/setup_a.sh", contents);
        root.CreateFile("archive/B/setup_b.sh", contents);
        api.AddProduct("11", "A", [], api.Group("linux", "en", "same", "one", api.Part("setup_a.sh", contents)));
        api.AddProduct("12", "B", [], api.Group("linux", "en", "same", "one", api.Part("setup_b.sh", contents)));
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        using var cancelPreview = new CancellationTokenSource();
        var cancelled = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings,
            new ProgressSink<GogArchiveInventoryProgress>(progress =>
            {
                if (progress.Phase == GogArchiveScanPhase.Catalog)
                    cancelPreview.Cancel();
            }), cancelPreview.Token);
        Assert.True(cancelled.Cancelled);
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, work: Continue);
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
        api.AddProduct("11", "A", [], api.Group("linux", "en", "same", "two", api.Part("setup_a.sh", new string('b', contents.Length))));
        var repeated = await api.Inventory.AdoptAsync(restartedStore, setup.Settings, reloaded, null, importProducts: SetOf(reloaded));
        Assert.Equal(0, repeated.Metrics!.HashPasses);
        Assert.Equal(2, repeated.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded));
    }

    [Fact]
    public async Task HistoricalAdoptionChecksProvenSetOnceAndReusesItsReceipt()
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
    public async Task VerifyAndTakeOverIncludesProvenHistoricalSetsAndProtectsUnverifiedInstallers()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11", "12", "13"], ["11", "12", "13"]);
        AddHistorical("11", "Legacy", "good", "good", 'A');
        AddHistorical("12", "Altered", "good", "edit", 'B');
        root.CreateFile("archive/Unknown/setup-unknown.sh", "unknown");
        root.CreateFile("archive/Legacy/MOD.bin", "user data");
        api.AddProduct("11", "Legacy", []);
        api.AddProduct("12", "Altered", []);
        api.AddProduct("13", "Unknown", []);
        var setup = await GogArchiveAdoptionTests.Prepare(root, api,
            new("11", "Legacy", "Legacy"), new("12", "Altered", "Altered"), new("13", "Unknown", "Unknown"));
        var sources = Snapshot(root);
        var approved = false;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(approved), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        model.OpenLocalImport.Execute(null);
        Assert.True(model.ResumeImport.CanExecute(null));
        await model.ResumeImport.ExecuteAsync(null);
        Assert.Empty(GogArchiveAdoptionTests.ReceiptPaths(root));

        approved = true;
        await model.ResumeImport.ExecuteAsync(null);
        var receipt = Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts);
        Assert.Equal("11", receipt.Assignment.ProductId);
        Assert.Equal(GogArchiveReceiptEvidence.Historical, receipt.Evidence);
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, receipt.Management);
        Assert.Null(receipt.CleanupConsent);
        Assert.Null(receipt.Cleanup);
        Assert.Empty(receipt.Replaces);
        Assert.Equal(sources, Snapshot(root));
        var report = Assert.IsType<GogArchiveImportResultsViewModel>(model.LastImportVerification);
        Assert.Equal(2, report.VisibleRows.Count);
        Assert.DoesNotContain(report.VisibleRows, row => row.Product == "Legacy");
        Assert.Contains(GogArchiveStrings.Get("Evidence.IncompleteOrDamaged", "IncompleteOrDamaged"),
            Assert.Single(report.VisibleRows, row => row.Product == "Altered").Finding);
        Assert.Contains(GogArchiveStrings.Get("AdoptionIssue.NoMatchingOffer", "NoMatchingOffer"),
            Assert.Single(report.VisibleRows, row => row.Product == "Unknown").Finding);

        report.SelectedFilter = Assert.Single(report.Filters, filter => filter.Successful == null);
        Assert.Equal(3, report.VisibleRows.Count);
        report.SelectedFilter = Assert.Single(report.Filters, filter => filter.Successful == true);
        var successful = Assert.Single(report.VisibleRows);
        Assert.Equal("Legacy", successful.Product);
        Assert.Equal("setup-legacy.sh", successful.Installer);
        Assert.Contains(GogArchiveStrings.Get("Evidence.Historical", "Historical"), successful.Finding);
        var copied = report.BuildReport();
        Assert.Contains("Altered", copied);
        Assert.Contains("setup-legacy.sh", copied);
        Assert.DoesNotContain("GOG 11", copied);

        await model.FindImportSuggestions.ExecuteAsync(null);
        Assert.Same(report, model.LastImportVerification);

        void AddHistorical(string id, string folder, string documented, string contents, char revisionDigit)
        {
            const string fileName = "setup-legacy.sh";
            var revision = new string(revisionDigit, 64);
            var path = "archive/" + folder;
            root.CreateFile($"{path}/{fileName}", contents);
            root.CreateFile($"{path}/.retromind-gog-{id}-linux-{revision}", "");
            var payload = new GogInstallerPayload(1, revision,
                [new(fileName, documented.Length, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(documented))))]);
            root.CreateFile($"{path}/.retromind-gog-payload-v1-{revision}.json", JsonSerializer.Serialize(payload));
        }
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
    public async Task PrivateMount_ReadOnlyPreviewUsesProfileCheckpointWithoutCreatingAMarker()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;

        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var archive = root.CreateDirectory("archive");
        root.CreateFile("archive/Example/installer.exe", "data");
        root.CreateFile("archive/Example/MOD.bin", "user bytes");
        var target = root.CreateDirectory("mount");
        var checkpoint = root.GetPath("profile/preview.json");
        api.AddProduct("11", "Example", [], api.Group("windows", "en", "en1", "1", api.Part("installer.exe", "data")));
        await api.SignInAsync();
        GogArchiveManifestTests.MountCommand("mount", "--bind", archive, target);
        try
        {
            GogArchiveManifestTests.MountCommand("mount", "-o", "remount,bind,ro", target);
            var before = Snapshot(root);
            var settings = new DownloadSettings { GogArchiveDirectory = target };
            var preview = await api.Inventory.PreviewImportAsync(new GogArchiveManifestStore(), settings, checkpointFile: checkpoint);
            Assert.Equal(GogArchiveReadStatus.Available, preview.ReadStatus);
            Assert.True(File.Exists(checkpoint));
            Assert.Equal(2, preview.Rows.Count);
            Assert.Equal(GogArchiveImportStatus.Provisional,
                Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == "installer.exe").Status);
            var extra = Assert.Single(preview.Rows, row => row.Installer?.Reference.FileName == "MOD.bin");
            Assert.Equal(GogArchiveImportReason.AdditionalInstallerPart, extra.Reason);
            Assert.Empty(extra.Products);
            Assert.Equal(0, preview.Metrics.BytesRead);
            Assert.Equal(before, Snapshot(root));
            Assert.False(File.Exists(Path.Combine(archive, GogArchiveVolume.MarkerName)));
            Assert.False(File.Exists(Path.Combine(archive, GogArchiveManifest.FileName)));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", target); }
    }

    [Fact]
    public async Task ResumeQueriesOnlyTenPendingSetsAcrossFourHundredAssignments()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        const int archived = 392;
        const string main = "setup_fixture_1.0.sh";
        const string newer = "setup_fixture_2.0.sh";
        var ids = Enumerable.Range(1000, 400).Select(id => id.ToString()).ToArray();
        using var api = new Api(ids, ids);
        var assignments = ids.Select(id => new GogArchiveAssignment(id, $"Fixture {id}", id,
            InstallerSets: id == ids[1] ? [] : id == ids[0] ? [new(id, main), new(id, newer)] : [new(id, main)])).ToImmutableArray();
        var files = new List<string>();
        foreach (var id in ids)
        {
            files.Add(root.CreateFile($"archive/{id}/{main}", $"installer {id}"));
            api.AddProduct(id, $"Fixture {id}", [], api.Group("linux", "en", "original", "1.0", api.Part(main, $"installer {id}")));
        }
        // This product is adopted from a published flat marker and V1 payload as a restricted V6 receipt.
        var historicalId = ids[2];
        var revision = new string('A', 64);
        var bytes = Encoding.UTF8.GetBytes($"installer {historicalId}");
        root.CreateFile($"archive/{historicalId}/.retromind-gog-{historicalId}-linux-{revision}", string.Empty);
        root.CreateFile($"archive/{historicalId}/.retromind-gog-payload-v1-{revision}.json", JsonSerializer.Serialize(
            new GogInstallerPayload(1, revision, [new(main, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)))])));
        api.AddProduct(historicalId, $"Fixture {historicalId}", []);

        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var manifest = new GogArchiveManifest(GogArchiveManifest.CurrentSchema,
            GogArchiveVolume.Validate(setup.Settings).ArchiveId!, assignments);
        root.CreateFile("archive/" + GogArchiveManifest.FileName,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var saved = await setup.Store.LoadAsync(setup.Settings);
        var initial = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, saved, null,
            importProducts: ids.Take(archived).ToHashSet(StringComparer.Ordinal), includeHistorical: true);
        Assert.Equal(archived, initial.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        Assert.Equal(GogArchiveReceiptEvidence.Historical, initial.Items.Single(item => item.ProductId == historicalId).Receipt!.Evidence);

        var added = root.CreateFile($"archive/{ids[0]}/{newer}", "separate new generation with a different size");
        File.WriteAllText(files[1], "replacement bytes");
        api.AddProduct(ids[0], $"Fixture {ids[0]}", [],
            api.Group("linux", "en", "original", "1.0", api.Part(main, $"installer {ids[0]}")),
            api.Group("linux", "en", "newer", "2.0", api.Part(newer, "separate new generation with a different size")));
        api.AddProduct(ids[1], $"Fixture {ids[1]}", [], api.Group("linux", "en", "replacement", "1.1", api.Part(main, "replacement bytes")));

        var prompts = new List<string>();
        var before = api.RequestPaths.Count;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), prompt =>
            {
                Assert.Equal(before, api.RequestPaths.Count);
                prompts.Add(prompt);
                return Task.FromResult(true);
            }, setup.Store);
        await vm.LoadAssignments.ExecuteAsync(null);
        using (var monitor = new GogArchiveManifestTests.OpenMonitor(files.Take(archived).Where(file => file != files[1])))
        {
            await vm.ResumeImport.ExecuteAsync(null);
            Assert.False(monitor.HasActivity());
        }
        var prompt = Assert.Single(prompts);
        Assert.Contains("(10)", prompt);
        Assert.Contains($"{ids[0]}/{newer}", prompt);
        Assert.DoesNotContain($"{ids[0]}/{main}", prompt);
        Assert.DoesNotContain($"{historicalId}/{main}", prompt);
        var report = Assert.IsType<GogArchiveImportResultsViewModel>(vm.LastImportVerification);
        Assert.Equal(10, report.Rows.Count(row => row.Successful));
        Assert.Equal(ids.Take(2).Concat(ids.Skip(archived)).Select(id => "/products/" + id).Order(),
            api.RequestPaths.Skip(before).Where(path => path.StartsWith("/products/", StringComparison.Ordinal)).Order());
        Assert.Equal(10, api.RequestPaths.Skip(before).Count(path => path.StartsWith("/downlink/", StringComparison.Ordinal)));
        Assert.Equal(10, api.RequestPaths.Skip(before).Count(path => path.StartsWith("/checksum/", StringComparison.Ordinal)));
        var run = api.InventoryErrors.Reports.Last(entry => entry.Code == "GogArchive.ImportVerificationRun").Context!;
        Assert.Equal("10", run["InstallerOpens"]);
        Assert.Equal("10", run["HashPasses"]);
        Assert.Equal(400, (await setup.Store.LoadAsync(setup.Settings)).Assignments.Length);

        before = api.RequestPaths.Count;
        using var idle = new GogArchiveManifestTests.OpenMonitor(files.Append(added));
        await vm.ResumeImport.ExecuteAsync(null);
        Assert.False(idle.HasActivity());
        Assert.Equal(before, api.RequestPaths.Count);
        Assert.Single(prompts);
        Assert.Equal(GogArchiveStrings.Get("Import.NoPending", "No installer verifications are pending."), vm.ImportStatus);
        Assert.Equal(402, (await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts.Count);
    }

    [Fact]
    public async Task UnregisteredCollectionMeasuresPreviewAdoptionAndContinuationIndependently()
    {
        const int known = 300, ambiguous = 30, unknown = 50, unrelated = 2640;
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(1000, known + 2 * ambiguous + unrelated).Select(id => id.ToString()).ToArray();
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
        foreach (var id in ids.Skip(known + 2 * ambiguous))
            api.AddProduct(id, $"Unrelated game {id}", []);
        for (var i = 0; i < unknown; i++)
            root.CreateFile($"archive/Unknown {i}/other.exe", "unknown bytes");
        var setup = await GogArchiveAdoptionTests.Prepare(root, api);
        var original = Snapshot(root);
        Assert.Equal(GogArchiveManifestStatus.Missing, setup.Snapshot.Status);
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        long peak = baseline;
        var measure = new ProgressSink<GogArchiveInventoryProgress>(_ => peak = Math.Max(peak, GC.GetTotalMemory(false)));

        var first = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, measure);
        Assert.Equal(known / 2, first.Rows.Count(row => row.Status == GogArchiveImportStatus.Suggested));
        Assert.Equal(known / 2, first.Rows.Count(row => row.Status == GogArchiveImportStatus.Provisional));
        Assert.Equal(2, first.HttpResponses);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/products/", StringComparison.Ordinal));
        Log("quick-preview", first.Metrics, $"suggested={known / 2}; products={first.Products.Count}; productRequests=0; downlinks=0");
        var preview = await api.Inventory.PreviewImportAsync(setup.Store, setup.Settings, measure, work: Review);
        LogHttp("review");
        var suggested = preview.Rows.Where(row => row.Status == GogArchiveImportStatus.Suggested).ToArray();
        Assert.Equal(known, suggested.Length);
        Assert.Equal(ambiguous, preview.Rows.Count(row => row.Status == GogArchiveImportStatus.Ambiguous));
        Assert.Equal(unknown + known, preview.Rows.Count(row => row.Status == GogArchiveImportStatus.NotAssessed));
        Assert.Equal(known, preview.Rows.Count(row => row is { Products.Count: 0, ReviewProductId: null } &&
            row.Installer?.Reference.FileName == "MOD.exe"));
        Assert.All(suggested, row => Assert.Equal(expected[row.Path], Assert.Single(row.Products).Id));
        Assert.Equal(0, preview.Metrics.InstallerOpens);
        Assert.Equal(0, preview.Metrics.HashPasses);
        Assert.Equal(0, preview.Metrics.BytesRead);
        Assert.Equal(original, Snapshot(root));
        Log("review", preview.Metrics, $"products={preview.Products.Count}; proposals={preview.Rows.Count}; clear={known}; ambiguous={ambiguous}; notAssessed={unknown + known}; correct={known}; wrong=0");

        peak = baseline = GC.GetTotalMemory(forceFullCollection: true);
        var saved = await SaveSuggestions(api, setup, preview);
        var adopted = await api.Inventory.AdoptAsync(setup.Store, setup.Settings, saved, null, measure, importProducts: SetOf(saved));
        LogHttp("verification");
        Assert.Equal(known, adopted.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        Assert.Equal(payloadFiles, adopted.Metrics!.InstallerOpens);
        Assert.Equal(payloadFiles, adopted.Metrics.HashPasses);
        Assert.Equal(payloadBytes, adopted.Metrics.BytesRead);
        Log("adopt", adopted.Metrics, $"products={known}; receipts={known}");

        peak = baseline = GC.GetTotalMemory(forceFullCollection: true);
        var restart = new GogArchiveManifestStore();
        var reloaded = await restart.LoadAsync(setup.Settings);
        var resumed = await api.Inventory.AdoptAsync(restart, setup.Settings, reloaded, null, measure, importProducts: SetOf(reloaded));
        LogHttp("verification-restart");
        Assert.Equal(known, resumed.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded));
        Assert.Equal(0, resumed.Metrics!.InstallerOpens);
        Assert.Equal(0, resumed.Metrics.HashPasses);
        Assert.Equal(0, resumed.Metrics.BytesRead);
        Assert.Equal(original, Snapshot(root));
        Log("resume", resumed.Metrics, $"products={known}; kept receipts={known}");

        void Log(string phase, GogArchiveInventoryMetrics metrics, string detail) =>
            output.WriteLine($"{phase} {detail}; {metrics}; managed baseline={baseline}; sampled managed peak={Math.Max(peak, GC.GetTotalMemory(false))}");
        void LogHttp(string label)
        {
            var context = api.InventoryErrors.Reports.Last().Context!;
            var counts = Enum.GetValues<GogArchiveApiEndpoint>().Select(endpoint =>
                $"{endpoint}={context[$"Successful{endpoint}Responses"]}");
            output.WriteLine($"{label} HTTP: {string.Join(", ", counts)}; total={context["HttpResponses"]}");
        }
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
