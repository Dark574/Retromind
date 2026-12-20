using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveStoredChecksTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LargeArchiveRestoresLocalResultsAndKeeps861IndependentProducts()
    {
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(10000, 862).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        using var api = new Api(["10000", "10001", "10002"], ["10000", "10001", "10002"]);
        api.AddProduct("10000", "Game", ["10001"], api.Group("linux", "de", "native", "1", api.Part("setup_old.sh", "old native")),
            api.Group("windows", "en", "win", "2", api.Part("setup.exe", "game"), api.Part("setup-1.bin", "data")));
        api.AddProduct("10001", "DLC", [], api.Group("linux", "de", "addon", "2", api.Part("dlc.sh", "addon")));
        api.AddProduct("10002", "Other", []);
        var oldScript = root.CreateFile("archive/Game/setup_old.sh", "old native");
        var executable = root.CreateFile("archive/Game/setup.exe", "game");
        var part = root.CreateFile("archive/Game/setup-1.bin", "data");
        var dlc = root.CreateFile("archive/Game/dlc.sh", "addon");
        var unverified = root.CreateFile("archive/Other/setup_old.sh", "old");
        var isolated = root.CreateFile("archive/Product 10861/setup_local.sh", "unknown");
        var setup = await Prepare(root, api, new("10000", "Game", "Game"), new("10001", "DLC", "Game", "10000"),
            new("10002", "Other", "Other"));
        Assert.Equal(3, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        api.AddProduct("10000", "Game", ["10001"], api.Group("linux", "de", "native", "2", api.Part("game.sh", "native")),
            api.Group("windows", "en", "win", "2", api.Part("setup.exe", "game"), api.Part("setup-1.bin", "data")));
        var script = root.CreateFile("archive/Game/game.sh", "native");
        var current = await setup.Store.LoadAsync(setup.Settings);
        Assert.Contains((await Adopt(api, setup with { Snapshot = current })).Items, item =>
            item is { Status: GogArchiveAdoptionStatus.Saved, Receipt.Platform: GogInstallPlatform.Linux } &&
            item.Receipt!.Files.Any(file => file.RelativePath == "game.sh"));
        var versions = (await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts;
        var old = Assert.Single(versions, receipt => receipt.Files.Any(file => file.RelativePath == "setup_old.sh"));
        var native = Assert.Single(versions, receipt => receipt.Files.Any(file => file.RelativePath == "game.sh"));
        MakeOlderReceipt(old, 2);
        MakeOlderReceipt(native, 3);
        var existing = (await setup.Store.LoadAsync(setup.Settings)).Document!;
        var additional = ids.Skip(3).Select(id =>
        {
            var name = "Product " + id;
            root.CreateDirectory("archive", name);
            return new GogArchiveAssignment(id, name, name);
        }).ToArray();
        WriteManifest(root, existing with { Assignments = [.. existing.Assignments, .. additional] });

        var baselineStart = Stopwatch.StartNew();
        var overview = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        Assert.Equal(862, overview.Overview.Manifest.Assignments.Length);
        Assert.Contains(overview.Overview.Receipts, receipt => receipt.SchemaVersion == GogArchivePackageReceipt.CurrentSchema);
        Assert.Contains(overview.Overview.Receipts, receipt => receipt.SchemaVersion == GogArchivePackageReceipt.CurrentSchema && receipt.Files.Any(part => !part.RecordedFileIdentity.HasMode));
        var baseline = baselineStart.Elapsed;
        var store = new GogArchiveCheckStore(root.RootPath);
        var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"), store);
        await health.CheckArchiveAsync(setup.Settings, default);
        var offers = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview.Overview);
        var target = GogArchiveTarget.Capture(setup.Settings);
        store.RecordOffers(target, overview.Overview.CheckBinding!, api.Inventory.ArchiveAccount(offers.AccountGeneration)!,
            new GogArchiveOfferBasis(overview.Overview).Create(offers.Variants, DateTimeOffset.UtcNow));
        var content = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings,
            Assert.Single(overview.Overview.Receipts, receipt => receipt.GenerationId == native.GenerationId), null, default);
        await store.RecordContentAsync(target, content.CheckBinding!, content.Observations);

        // The previous development build writes version 1 without a filesystem binding. Simulate a later boot
        // using actual stored observations from all three check types.
        foreach (var file in Directory.EnumerateFiles(root.GetPath("State", "GogArchiveChecks"), "*.json", SearchOption.AllDirectories))
        {
            var json = JsonNode.Parse(File.ReadAllText(file))!;
            var data = json["data"]!;
            var bindings = new[] { data["observation"]?["binding"], data["offerBinding"], data["contentBinding"] };
            foreach (var binding in bindings.OfType<JsonObject>())
            {
                binding["boot"] = Guid.NewGuid().ToString("N");
                binding.Remove("fileSystem");
            }
            File.WriteAllText(file, json.ToJsonString());
        }

        var requestCount = api.MetadataRequests;
        var readStart = Stopwatch.StartNew();
        GogArchiveLocalDisplay restored;
        using (var beforeChange = new GogArchiveManifestTests.OpenMonitor([oldScript, script, executable, part, dlc, unverified, isolated]))
        {
            restored = await Read(root, setup, overview);
            Assert.False(beforeChange.HasActivity());
        }
        Assert.Equal(862, restored.Checked.Count);
        Assert.Empty(restored.Stale);
        var restoredIn = readStart.Elapsed;
        File.WriteAllText(isolated, "changed candidate with another size");
        using var monitor = new GogArchiveManifestTests.OpenMonitor([oldScript, script, executable, part, dlc, unverified, isolated]);
        var modified = await Read(root, setup, await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default));
        Assert.Equal(861, modified.Checked.Count);
        Assert.Equal(["10861"], modified.Stale);
        Assert.Contains(modified.Findings, finding => finding.Path == "Other/setup_old.sh");
        Assert.DoesNotContain(modified.Findings, finding => finding.Path == "Product 10861/setup_local.sh");
        Assert.False(monitor.HasActivity());
        Assert.Equal(requestCount, api.MetadataRequests);
        var bytes = Directory.EnumerateFiles(root.GetPath("State", "GogArchiveChecks"), "*.json", SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length);
        output.WriteLine($"862 products · baseline overview {baseline.TotalMilliseconds:F1} ms · store read and revalidation {restoredIn.TotalMilliseconds:F1} ms · {bytes:N0} bytes · zero installer opens and HTTP requests · 861 unaffected");
        using (var withoutCache = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
                   () => Task.FromResult<string?>(null), _ => Task.FromResult(false), setup.Store))
        using (var withCache = Inventory(root, api, setup))
        {
            var elapsed = Stopwatch.StartNew();
            await withoutCache.LoadAssignments.ExecuteAsync(null);
            var before = elapsed.Elapsed;
            elapsed.Restart();
            await withCache.LoadAssignments.ExecuteAsync(null);
            output.WriteLine($"Window model load · without profile evidence {before.TotalMilliseconds:F1} ms · with evidence {elapsed.Elapsed.TotalMilliseconds:F1} ms");
            Assert.False(monitor.HasActivity());
            Assert.Equal(requestCount, api.MetadataRequests);
        }
        var priorState = await store.ReadAsync(target, default);
        var currentNative = Assert.Single(priorState.Shards.SelectMany(shard => shard.Offers),
            row => row.ProductId == "10000" && row.Platform == GogInstallPlatform.Linux);
        Assert.Equal(native.GenerationId, currentNative.MatchingGeneration);
        File.Delete(oldScript);
        File.Delete(root.GetPath("archive", old.Assignment.RelativePath, old.FileName));
        var afterRemoval = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        Assert.True(new GogArchiveOfferBasis(afterRemoval.Overview).IsCurrent(currentNative, afterRemoval.InstallerPresence));
        using (var model = Inventory(root, api, setup))
        {
            await model.LoadAssignments.ExecuteAsync(null);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"), model.OverviewProducts
                .Single(row => row.Id == "10000").InstallerSets.Single(set => set.Receipt?.GenerationId == native.GenerationId).ContentCheck);
        }

        void MakeOlderReceipt(GogArchivePackageReceipt receipt, int schema)
        {
            var file = root.GetPath("archive", receipt.Assignment.RelativePath, receipt.FileName);
            var json = JsonNode.Parse(File.ReadAllText(file))!;
            json["schemaVersion"] = GogArchivePackageReceipt.CurrentSchema;
            json["files"]![0]!["fileIdentity"]!["mode"] = null;
            File.WriteAllText(file, json.ToJsonString());
        }
    }

    [Fact]
    public async Task IndividualAndFullIntegrityKeepExactGenerationEvidenceAndPreferNewFailure()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", [], api.Group("linux", "de", "linux", "1", api.Part("game.sh", "linux")),
            api.Group("windows", "en", "windows", "1", api.Part("setup.exe", "game"), api.Part("setup-1.bin", "data")));
        var linux = root.CreateFile("archive/Game/game.sh", "linux");
        var exe = root.CreateFile("archive/Game/setup.exe", "game");
        var bin = root.CreateFile("archive/Game/setup-1.bin", "data");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var receipts = (await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts;
        var windows = Assert.Single(receipts, row => row.Platform == GogInstallPlatform.Windows);
        var store = new GogArchiveCheckStore(root.RootPath);
        var target = GogArchiveTarget.Capture(setup.Settings);
        var one = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings, windows, null, default);
        await store.RecordContentAsync(target, one.CheckBinding!, one.Observations);
        var confirmed = Assert.Single((await new GogArchiveCheckStore(root.RootPath).ReadAsync(target, default))
            .Shards.SelectMany(shard => shard.Content));
        Assert.Equal(2, confirmed.Parts.Length);
        Assert.All(confirmed.Parts, part => Assert.Equal(GogArchiveIntegrityFinding.Match, part.Finding));

        var partialStore = new GogArchiveCheckStore(root.GetPath("partial-profile"));
        await partialStore.RecordContentAsync(target, one.CheckBinding!,
            [confirmed with { Status = GogArchiveIntegrityStatus.Incomplete, SucceededAt = null }]);
        using (var partialModel = new GogArchiveInventoryViewModel(
            new GogArchiveInventory(api.Auth, api.Library, api.Installer) { CheckStore = partialStore },
            () => setup.Settings, () => Task.FromResult<string?>(null), _ => Task.FromResult(false), setup.Store))
        {
            await partialModel.LoadAssignments.ExecuteAsync(null);
            partialModel.SelectedOverviewGeneration = partialModel.SelectedInstallerSets.Single(set => set.Key == windows.GenerationId);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Status.Incomplete", "Incomplete"), partialModel.SelectedContentStatus);
            Assert.DoesNotContain(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"), partialModel.SelectedContentStatus);
        }

        var full = await setup.Store.CheckIntegrityAsync(setup.Settings, new HashSet<string>(), null, default);
        await store.RecordContentAsync(target, full.CheckBinding!, full.Observations);
        File.WriteAllText(bin, "fail");
        var failure = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings, windows, null, default);
        await store.RecordContentAsync(target, failure.CheckBinding!, failure.Observations);
        var restored = (await new GogArchiveCheckStore(root.RootPath).ReadAsync(target, default))
            .Shards.SelectMany(shard => shard.Content).ToArray();
        var changed = Assert.Single(restored, row => row.Generation == windows.GenerationId);
        Assert.NotNull(changed.SucceededAt);
        Assert.True(changed.AttemptedAt > changed.SucceededAt);
        Assert.Contains(changed.Parts, file => file.Finding == GogArchiveIntegrityFinding.Damaged);
        Assert.All(Assert.Single(restored, row => row.Generation != windows.GenerationId).Parts,
            file => Assert.Equal(GogArchiveIntegrityFinding.Match, file.Finding));

        using var monitor = new GogArchiveManifestTests.OpenMonitor([linux, exe, bin]);
        using var model = Inventory(root, api, setup);
        await model.LoadAssignments.ExecuteAsync(null);
        var row = Assert.Single(model.OverviewProducts);
        var selected = Assert.Single(row.InstallerSets, set => set.Receipt?.GenerationId == windows.GenerationId);
        Assert.Contains(GogArchiveStrings.Get("Integrity.File.Damaged", "Damaged"), selected.ContentCheck);
        Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"),
            Assert.Single(row.InstallerSets, set => set.Receipt?.GenerationId != windows.GenerationId).ContentCheck);
        Assert.False(model.CanCheckCleanup);
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task BrokenOrInterruptedProfileWritesDoNotBlockTheArchive()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], []);
        root.CreateDirectory("archive", "Game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var target = GogArchiveTarget.Capture(setup.Settings);
        var store = new GogArchiveCheckStore(root.RootPath);
        Assert.Null((await store.ReadAsync(target, default)).Local);
        var check = setup.Store.CheckLocalInventory(setup.Settings, default, captureObservation: true);
        store.RecordLocal(check);
        var errors = new RecordingErrorService();
        var checkpoint = new GogArchiveCheckStore(root.RootPath, () => throw new IOException("injected before rename"), errors);
        checkpoint.RecordLocal(check with { CheckedAt = check.CheckedAt.AddHours(1), Status = GogArchiveLocalStatus.Unavailable });
        Assert.Equal("GogArchiveChecks.Write", Assert.Single(errors.Reports).Code);
        var file = Assert.Single(Directory.GetFiles(root.GetPath("State", "GogArchiveChecks"), "local.json", SearchOption.AllDirectories));
        Assert.Equal(check.CheckedAt, (await store.ReadAsync(target, default)).Local!.AttemptedAt);
        File.WriteAllText(file, "{");
        Assert.Null((await checkpoint.ReadAsync(target, default)).Local);
        Assert.Contains(errors.Reports, report => report.Code == "GogArchiveChecks.Read");
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.True(overview.CanCompare);
        Assert.Single(overview.Manifest.Assignments);
        store.RecordLocal(check);
        Assert.NotNull((await store.ReadAsync(target, default)).Local);

        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(file)!, "products-0.json"));
        var reporting = new GogArchiveCheckStore(root.RootPath, errors: errors);
        reporting.RecordOffers(target, overview.CheckBinding!, "test-account", [Offer("11"), Offer("12")]);
        var unaffected = Assert.Single((await reporting.ReadAsync(target, default)).Shards.SelectMany(shard => shard.Offers));
        Assert.Equal("12", unaffected.ProductId);
        Assert.Contains(errors.Reports, report => report.Code == "GogArchiveChecks.Write" && report.Message.Contains("products-0"));

        GogArchiveOfferObservation Offer(string product) => new(product, null, null, null, null, null, "basis", [], null,
            GogArchiveUpdateStatus.NotOffered, check.CheckedAt, check.CheckedAt);
    }

    [Fact]
    public async Task OfferEvidenceKeepsIndependentPlatformAndChangesForDifferentAccount()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", [], api.Group("linux", "de", "native", "1", api.Part("game.sh", "linux")),
            api.Group("windows", "en", "win", "1", api.Part("setup.exe", "windows")));
        root.CreateFile("archive/Game/game.sh", "linux");
        root.CreateFile("archive/Game/setup.exe", "windows");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var overview = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        var result = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview.Overview);
        var store = new GogArchiveCheckStore(root.RootPath);
        var account = api.Inventory.ArchiveAccount(result.AccountGeneration)!;
        store.RecordOffers(GogArchiveTarget.Capture(setup.Settings), overview.Overview.CheckBinding!, account,
            new GogArchiveOfferBasis(overview.Overview).Create(result.Variants, DateTimeOffset.UtcNow));
        var count = api.MetadataRequests;

        using (var first = Inventory(root, api, setup))
        {
            await first.LoadAssignments.ExecuteAsync(null);
            Assert.All(Assert.Single(first.OverviewProducts).Variants, row => Assert.Equal(GogArchiveUpdateStatus.Current, row.Status));
        }
        File.WriteAllText(root.GetPath("archive/Game/setup.exe"), "changed");
        using (var second = Inventory(root, api, setup))
        {
            await second.LoadAssignments.ExecuteAsync(null);
            var variants = Assert.Single(second.OverviewProducts).Variants;
            Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(variants, row => row.Platform == GogInstallPlatform.Linux).Status);
            Assert.Equal(GogArchiveUpdateStatus.Stale, Assert.Single(variants, row => row.Platform == GogInstallPlatform.Windows).Status);
        }
        await api.Auth.SignOutAsync(forgetPersistentToken: true);
        using (var offline = Inventory(root, api, setup))
        {
            await offline.LoadAssignments.ExecuteAsync(null);
            Assert.All(Assert.Single(offline.OverviewProducts).Variants, row =>
            {
                Assert.Equal(GogArchiveUpdateStatus.Stale, row.Status);
                Assert.Contains(GogArchiveStrings.Get("Presentation.HistoricalCheck", "Historical"), row.Details);
                Assert.Contains(GogArchiveStrings.Get("OverviewOfferVersion", "GOG offers {0}").Replace("{0}", "1"), row.Details);
            });
        }
        await api.SignInAsync("other");
        using var other = Inventory(root, api, setup);
        await other.LoadAssignments.ExecuteAsync(null);
        Assert.All(Assert.Single(other.OverviewProducts).Variants, row => Assert.Equal(GogArchiveUpdateStatus.Stale, row.Status));
        Assert.Equal(count, api.MetadataRequests);
    }

    [Fact]
    public async Task PartialComparisonAndRateLimitKeepUnrelatedResultsAndDoNotRequestAgain()
    {
        using var root = new TemporaryDirectory();
        var store = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11", "22"], ["11", "22"], checkStore: store);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "first", "1", api.Part("setup.sh", "first")));
        api.AddProduct("22", "Other", [], api.Group("windows", "en", "other", "1", api.Part("setup.exe", "other")));
        root.CreateFile("archive/Game/setup.sh", "first");
        root.CreateFile("archive/Other/setup.exe", "other");
        var setup = await Prepare(root, api, new("11", "Game", "Game"), new("22", "Other", "Other"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        Assert.Equal(GogArchiveComparisonStatus.Complete, (await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview)).Status);
        var target = GogArchiveTarget.Capture(setup.Settings);
        var before = (await store.ReadAsync(target, default)).Shards.SelectMany(shard => shard.Offers).ToArray();

        api.Responses["/products/22"] = () => new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) }
        };
        var limited = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        Assert.Equal(GogArchiveComparisonStatus.RateLimited, limited.Status);
        var count = api.MetadataRequests;
        Assert.Equal(limited.RetryAt, (await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview)).RetryAt);
        var after = (await store.ReadAsync(target, default)).Shards.SelectMany(shard => shard.Offers).ToArray();
        Assert.Equal(Assert.Single(before, row => row.ProductId == "11").AttemptedAt,
            Assert.Single(after, row => row.ProductId == "11").AttemptedAt);
        Assert.Contains(after, row => row.ProductId == "22" && row.Status == GogArchiveUpdateStatus.Unverifiable);
        using var model = Inventory(root, api, setup);
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(model.OverviewProducts.Single(row => row.Id == "11").Variants).Status);
        var failed = Assert.Single(model.OverviewProducts.Single(row => row.Id == "22").Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, failed.Status);
        Assert.Contains(GogArchiveStrings.Get("OverviewOfferVersion", "GOG offers {0}").Replace("{0}", "1"), failed.Details);
        Assert.Equal(count, api.MetadataRequests);
    }

    [Fact]
    public async Task ExpiredOfferKeepsItsOutcomeAndTimestampAndOtherRowsSurviveANewBinding()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22"], ["11", "22"]);
        api.AddProduct("11", "First", [], api.Group("linux", "en", "first", "1", api.Part("setup.sh", "first")));
        api.AddProduct("22", "Second", [], api.Group("linux", "en", "second", "2", api.Part("setup.sh", "second")));
        root.CreateFile("archive/First/setup.sh", "first");
        root.CreateFile("archive/Second/setup.sh", "second");
        var setup = await Prepare(root, api, new("11", "First", "First"), new("22", "Second", "Second"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        var requests = api.MetadataRequests;
        var target = GogArchiveTarget.Capture(setup.Settings);
        var store = new GogArchiveCheckStore(root.RootPath);
        var current = overview.CheckBinding!;
        var previousBoot = current with { Boot = Guid.NewGuid().ToString("N") };
        var account = api.Inventory.ArchiveAccount(comparison.AccountGeneration)!;
        var basis = new GogArchiveOfferBasis(overview);
        var old = basis.Create(comparison.Variants, DateTimeOffset.UtcNow.AddDays(-8)).ToArray();
        store.RecordOffers(target, previousBoot, account, old);
        // 11 and 22 hash into the same result document.
        store.RecordOffers(target, current, account, basis.Create(comparison.Variants.Where(row => row.ProductId == "11"), DateTimeOffset.UtcNow));
        var state = await store.ReadAsync(target, default);
        var shard = Assert.Single(state.Shards);
        Assert.Equal(previousBoot, Assert.Single(shard.Offers, row => row.ProductId == "22").Binding);

        using var model = Inventory(root, api, setup);
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(model.OverviewProducts.Single(row => row.Id == "11").Variants).Status);
        var stale = Assert.Single(model.OverviewProducts.Single(row => row.Id == "22").Variants);
        Assert.Equal(GogArchiveUpdateStatus.Stale, stale.Status);
        Assert.Contains(GogArchiveStrings.Get("OverviewOfferVersion", "GOG offers {0}").Replace("{0}", "2"), stale.Details);
        Assert.Contains(Assert.Single(old, row => row.ProductId == "22").AttemptedAt.ToLocalTime().ToString("g"), stale.Details);
        Assert.Equal(requests, api.MetadataRequests);
    }

    [Fact]
    public async Task PrivateMount_RemountRestoresDisplayAndMissingMediaKeepsOnlyHistory()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "linux", "1", api.Part("setup.sh", "native")));
        var pathToInstaller = root.CreateFile("archive/Game/setup.sh", "native");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Single((await Adopt(api, setup)).Items, item => item.Status == GogArchiveAdoptionStatus.Saved);
        var state = new GogArchiveCheckStore(root.RootPath);
        state.RecordLocal(setup.Store.CheckLocalInventory(setup.Settings, default, captureObservation: true));
        var path = root.GetPath("archive");
        var baseline = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        var receipt = Assert.Single(baseline.Overview.Receipts);
        var target = GogArchiveTarget.Capture(setup.Settings);
        var offers = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, baseline.Overview);
        state.RecordOffers(target, baseline.Overview.CheckBinding!, api.Inventory.ArchiveAccount(offers.AccountGeneration)!,
            new GogArchiveOfferBasis(baseline.Overview).Create(offers.Variants, DateTimeOffset.UtcNow));
        var content = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings, receipt, null, default);
        await state.RecordContentAsync(target, content.CheckBinding!, content.Observations);
        GogArchiveManifestTests.MountCommand("mount", "--bind", path, path);
        try
        {
            var after = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
            Assert.True(after.Overview.CanCompare);
            Assert.Equal(baseline.Overview.CheckBinding!.Boot, after.Overview.CheckBinding!.Boot);
            Assert.NotEqual(baseline.Overview.CheckBinding, after.Overview.CheckBinding);
            using var monitor = new GogArchiveManifestTests.OpenMonitor([pathToInstaller]);
            Assert.Equal(["11"], (await Read(root, setup, after)).Checked);
            using var model = Inventory(root, api, setup);
            await model.LoadAssignments.ExecuteAsync(null);
            var game = Assert.Single(model.OverviewProducts);
            Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(game.Variants).Status);
            var installer = Assert.Single(game.InstallerSets);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"), installer.ContentCheck);
            Assert.Empty(model.SelectedInstallerCleanup);
            Assert.True(installer.HasCleanupDetails);
            Assert.False(monitor.HasActivity());
        }
        finally { GogArchiveManifestTests.MountCommand("umount", path); }
        Assert.Equal(["11"], (await Read(root, setup, baseline)).Checked);
        Directory.Move(path, root.GetPath("removed-volume"));
        var unavailable = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        var history = await Read(root, setup, unavailable);
        Assert.Empty(history.Checked);
        Assert.True(history.Historical);
        Assert.NotNull(history.History.CompletedAt);

        Directory.CreateDirectory(path);
        File.Copy(root.GetPath("removed-volume", GogArchiveVolume.MarkerName), root.GetPath("archive", GogArchiveVolume.MarkerName));
        File.Copy(root.GetPath("removed-volume", GogArchiveManifest.FileName), root.GetPath("archive", GogArchiveManifest.FileName));
        var replacement = await setup.Store.PreviewReviewedCleanupAsync(setup.Settings, default);
        Assert.True(replacement.Overview.CanCompare);
        var foreign = await Read(root, setup, replacement);
        Assert.True(foreign.Historical);
        Assert.Empty(foreign.Checked);
        Assert.Empty(foreign.Findings);
    }

    private static async Task<GogArchiveLocalDisplay> Read(TemporaryDirectory root, Context setup, GogArchiveCleanupPreview overview)
    {
        var store = new GogArchiveCheckStore(root.RootPath);
        var state = await store.ReadAsync(GogArchiveTarget.Capture(setup.Settings), default);
        return (await setup.Store.ReadLocalCheckDisplayAsync(setup.Settings, overview.Overview,
            overview.InstallerPresence, state.Local, default))!;
    }

    private static GogArchiveInventoryViewModel Inventory(TemporaryDirectory root, Api api, Context setup)
    {
        var inventory = new GogArchiveInventory(api.Auth, api.Library, api.Installer)
        {
            CheckStore = new GogArchiveCheckStore(root.RootPath)
        };
        return new(inventory, () => setup.Settings, () => Task.FromResult<string?>(null), _ => Task.FromResult(false), setup.Store);
    }

    private static void WriteManifest(TemporaryDirectory root, GogArchiveManifest manifest) =>
        File.WriteAllText(root.GetPath("archive", GogArchiveManifest.FileName),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
}
