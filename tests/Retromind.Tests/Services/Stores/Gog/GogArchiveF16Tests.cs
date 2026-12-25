using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.Stores.Gog.GogArchiveUpdateStatus;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F16MissingReceiptDiagnosisFollowsPublishedPackageAcrossRefreshAndRestart(bool observedOffer)
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], checkStore: f.Checks);
        await api.SignInAsync();
        var assignment = await F16Unproven(f, "11", "KeeperFX", "keeper.sh", observedOffer ? "installer" : "original");
        var before = await f.Store.LoadOverviewAsync(f.Settings);
        var raw = F16MissingObservation(before, assignment.ProductId, observedOffer ? F16Offer("keeper.sh", "installer") : null);
        F16Record(f, before, raw);
        f.Checks.RecordLocal(f.Store.CheckLocalInventory(f.Settings, default, captureObservation: true));
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
                _ => Task.FromResult(false), f.Store, removalQueue: q.Manager, confirmDeletion: _ => Task.FromResult(true));
            await vm.LoadAssignments.ExecuteAsync(null);
            F16Filter(vm);
            Assert.Equal("11", Assert.Single(vm.OverviewProducts).Id);
            Assert.True(Assert.Single(vm.OverviewProducts.Single().Variants).HasNoComparisonBasis);
            // The archive row also prepares its removal plan asynchronously. Its shared
            // metadata lease must be released before this synthetic publisher starts.
            await vm.RemovalReady;

            var receipt = observedOffer
                ? await f.Publish("11", "1.4.0", "installer", platform: GogInstallPlatform.Linux,
                    group: "fixture-group", installerFileName: "keeper.sh")
                : await f.AdoptInPlace(version: "1.4.0", productId: "11", title: "KeeperFX",
                    folder: assignment.RelativePath, installer: "keeper.sh", explicitBinding: true);
            // Use the ordinary publication-triggered refresh, including the archived directory scope.
            vm.ArchivePublished(await f.Destination("11"));
            await DrainArchiveLoads(vm);
            if (observedOffer)
            {
                // Publication protects an independently existing unverified source.
                // Only its confirmed removal may retire the remaining finding.
                var variants = Assert.Single(vm.OverviewProducts).Variants;
                Assert.False(Assert.Single(variants, v => v.Language == "en").HasNoComparisonBasis);
                Assert.True(Assert.Single(variants, v => v.Language == null).HasNoComparisonBasis);
                vm.SelectedOverviewGeneration = Assert.Single(vm.SelectedInstallerSets, s => s.Reference != null);
                await vm.RemovalReady;
                Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
                await vm.RemoveReviewedInstaller.ExecuteAsync(null);
                await vm.RemovalReady;
            }
            Assert.Empty(vm.OverviewProducts);
            Assert.Empty(vm.GameArchiveRows);
            Assert.Equal(0, vm.MatchingGameArchiveProducts);
            Assert.True(vm.GameArchiveEmpty);
            Assert.Null(vm.SelectedGameArchiveRow);
            vm.StatusFilter = null;
            var variant = Assert.Single(Assert.Single(vm.OverviewProducts).Variants);
            Assert.Equal(observedOffer ? Current : Unchecked, variant.Status);
            Assert.False(variant.HasNoComparisonBasis);
            Assert.DoesNotContain("MissingReceipt", variant.Details);
            Assert.Equal(receipt.GenerationId, vm.SelectedOverviewGeneration?.Key);

            // The late result still refers to the same previous lack of proof.
            F16Record(f, before, raw with { AttemptedAt = DateTimeOffset.UtcNow });
            await vm.RefreshArchiveOffersAsync(new HashSet<string> { "11" });
            F16Filter(vm);
            Assert.Empty(vm.OverviewProducts);
        });
        using var reopened = CreateRefreshModel(f, api);
        await reopened.LoadAssignments.ExecuteAsync(null);
        F16Filter(reopened);
        Assert.Empty(reopened.OverviewProducts);
        Assert.Empty(api.RequestPaths);
        Assert.Contains(f.Checks.ReadOffers(GogArchiveTarget.Capture(f.Settings), new HashSet<string> { "11" }),
            row => row.Problem?.Issue == GogArchiveCheckIssue.MissingReceipt);

        using var otherAccount = new Api([], [], checkStore: f.Checks);
        await otherAccount.SignInAsync("other");
        using var otherView = CreateRefreshModel(f, otherAccount);
        await otherView.LoadAssignments.ExecuteAsync(null);
        var otherVariant = Assert.Single(Assert.Single(otherView.OverviewProducts).Variants);
        Assert.Equal(Unchecked, otherVariant.Status);
        Assert.DoesNotContain("GOG offers", otherVariant.Details);
    }

    [Fact]
    public async Task F16MixedVariantsRetainTheRealMissingReceiptAndRemoveOnlyItsOwnFilterHit()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], checkStore: f.Checks);
        await api.SignInAsync();
        var windows = await f.Publish("11", "1.2.1", "windows", installerFileName: "setup_windows.exe", binParts: 0);
        var reference = await BindUnverified(f, windows.Assignment, "old-linux.sh");
        var overview = await f.Store.LoadOverviewAsync(f.Settings);
        var offer = F16Offer("setup_windows.exe", "windows", GogInstallPlatform.Windows, "1.2.1");
        F16Record(f, overview, F16Success(overview, "11", offer));
        F16Record(f, overview, F16MissingObservation(overview, "11", null) with { AttemptedAt = DateTimeOffset.UtcNow });
        f.Checks.RecordLocal(f.Store.CheckLocalInventory(f.Settings, default, captureObservation: true));
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(false), f.Store, removalQueue: q.Manager, confirmDeletion: _ => Task.FromResult(true));
        await vm.LoadAssignments.ExecuteAsync(null);
        var row = Assert.Single(vm.OverviewProducts);
        Assert.Equal(2, row.Variants.Count);
        Assert.True(Assert.Single(row.Variants, v => v.Platform == GogInstallPlatform.Linux).HasNoComparisonBasis);
        var current = Assert.Single(row.Variants, v => v.Platform == GogInstallPlatform.Windows);
        Assert.Equal(Current, current.Status);
        Assert.False(current.HasNoComparisonBasis);
        F16Filter(vm);
        Assert.Equal(reference, Assert.Single(vm.SelectedInstallerSets).Reference);
        Assert.Equal(reference, vm.SelectedOverviewGeneration?.Reference);
        vm.TitleSearch = "Game";
        vm.PlatformFilter = vm.OverviewPlatformOptions.Single(o => o.Key == "Windows");
        vm.LanguageFilter = vm.OverviewLanguageOptions.Single(o => o.Key == "en");
        Assert.Empty(vm.OverviewProducts);
        vm.LanguageFilter = null;
        vm.PlatformFilter = vm.OverviewPlatformOptions.Single(o => o.Key == "Linux");
        Assert.Equal("11", Assert.Single(vm.OverviewProducts).Id);
        vm.SelectedOverviewGeneration = Assert.Single(vm.SelectedInstallerSets, s => s.Reference == reference);
        await vm.RemovalReady;
        Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        await vm.RemovalReady;
        Assert.Empty(vm.OverviewProducts);
        Assert.Empty(vm.GameArchiveRows);
        Assert.Equal(0, vm.MatchingGameArchiveProducts);
        Assert.True(File.Exists(f.PartPath(windows)));
        vm.StatusFilter = vm.PlatformFilter = vm.LanguageFilter = null;
        vm.TitleSearch = "";
        Assert.Equal(Current, Assert.Single(Assert.Single(vm.OverviewProducts).Variants).Status);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task F16FilteredFamilyKeepsMainDetailsAndAllSevenChildrenAfterClearingFilter()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], checkStore: f.Checks);
        await api.SignInAsync();
        var main = await f.Publish("11", "0.73", "hospital", installerFileName: "hospital.exe", binParts: 0);
        for (var index = 0; index < 5; index++)
            await f.Publish((20 + index).ToString(), "0.73", $"dlc {index}", parent: "11",
                installerFileName: $"dlc{index}.exe", binParts: 0);
        await F16Unproven(f, "25", "Close Encounters", "encounters.exe", "dlc", parent: main.Assignment);
        await F16Unproven(f, "26", "Speedy Recovery", "recovery.exe", "dlc", parent: main.Assignment);
        var overview = await f.Store.LoadOverviewAsync(f.Settings);
        foreach (var receipt in overview.Receipts)
        {
            var offer = new GogArchiveOffer(receipt.Platform, receipt.Language!, receipt.GroupId, receipt.VersionLabel!,
                [.. receipt.Files.Select(p => new GogArchiveOfferPart(p.RelativePath, p.Size, p.ProviderMd5!))]);
            F16Record(f, overview, F16Success(overview, receipt.Assignment.ProductId, offer));
        }
        foreach (var id in new[] { "25", "26" })
            F16Record(f, overview, F16MissingObservation(overview, id, null));
        f.Checks.RecordLocal(f.Store.CheckLocalInventory(f.Settings, default, captureObservation: true));
        using var vm = CreateRefreshModel(f, api);
        await vm.LoadAssignments.ExecuteAsync(null);
        F16Filter(vm);
        Assert.Equal(2, vm.MatchingArchiveProducts);
        Assert.Equal(2, vm.MatchingGameArchiveProducts);
        Assert.Equal(3, vm.GameArchiveRows.Count);
        var parent = vm.GameArchiveRows.Single(r => r.Key.Id == "11");
        Assert.True(parent.Context);
        vm.SelectedGameArchiveRow = parent;
        Assert.True(vm.ShowGogDetails);
        Assert.Equal("11", vm.SelectedOverviewProduct?.Id);
        Assert.Equal(main.GenerationId, vm.SelectedOverviewGeneration?.Key);
        Assert.Equal("0.73", parent.Version);
        Assert.False(parent.UpdateAttention);
        Assert.Equal(Current, Assert.Single(vm.SelectedOverviewProduct!.Variants).Status);
        Assert.NotEmpty(parent.Gog!.ContextNotice);
        vm.StatusFilter = null;
        Assert.Equal(8, vm.GameArchiveRows.Count);
        Assert.Equal("11", vm.SelectedGameArchiveRow?.Key.Id);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task F16ProviderErrorRemainsAndMissingMainGroupHasNoInstallerActions()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api([], [], checkStore: f.Checks);
        await api.SignInAsync();
        var installed = await f.Publish("11", "1", "game", platform: GogInstallPlatform.Linux);
        var overview = await f.Store.LoadOverviewAsync(f.Settings);
        var offer = F16Offer("setup.sh", "game", version: "1");
        var old = F16Success(overview, "11", offer);
        F16Record(f, overview, old);
        F16Record(f, overview, old with
        {
            AttemptedAt = DateTimeOffset.UtcNow, SucceededAt = null, Status = MetadataError,
            Problem = new(GogArchiveCheckIssue.Network), Offer = null, Revision = null
        });
        var orphan = await F16Unproven(f, "22", "Expansion", "expansion.sh", "content");
        var outcome = await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings), orphan with { BaseProductId = "99" });
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, outcome.Status);
        overview = await f.Store.LoadOverviewAsync(f.Settings);
        F16Record(f, overview, F16MissingObservation(overview, "22", null));
        using var vm = CreateRefreshModel(f, api);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.StatusFilter = vm.OverviewStatusOptions.Single(o => o.Key == nameof(MetadataError));
        Assert.Equal("11", Assert.Single(vm.OverviewProducts).Id);
        Assert.True(Assert.Single(vm.OverviewProducts.Single().Variants).HasProviderError);
        F16Filter(vm);
        Assert.Equal("22", Assert.Single(vm.OverviewProducts).Id);
        var group = vm.GameArchiveRows.Single(row => row.Key.Id == "99");
        vm.SelectedGameArchiveRow = group;
        Assert.True(vm.ShowGogGroupDetails);
        Assert.False(vm.ShowGogDetails);
        Assert.Null(vm.SelectedOverviewProduct);
        Assert.Null(vm.SelectedOverviewGeneration);
        Assert.False(vm.InstallSelectedArchive.CanExecute(null));
        Assert.False(vm.OpenProductFolder.CanExecute(group.Gog));
        Assert.Contains("99", group.Title);
        Assert.True(File.Exists(f.PartPath(installed)));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task F16LateProviderComparisonAndScopedPublicationKeepTheNewReceiptAndOtherProducts()
    {
        using var f = new Fixture(recordChecks: true);
        using var api = new Api(["11", "22"], ["11", "22"], checkStore: f.Checks);
        await api.SignInAsync();
        await f.Publish("11", "1", "old", platform: GogInstallPlatform.Linux, installerFileName: "old.sh");
        await f.Publish("22", "1", "unrelated", platform: GogInstallPlatform.Linux);
        api.AddProduct("11", "Game 11", [], api.Group("linux", "en", "fixture-group", "2", api.Part("new.sh", "new")));
        api.AddProduct("22", "Game 22", [], api.Group("linux", "en", "fixture-group", "1", api.Part("setup.sh", "unrelated")));
        var before = await f.Store.LoadOverviewAsync(f.Settings);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeRequest = async (path, ct) =>
        {
            if (path == "/products/11")
            {
                reached.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
        };
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(f, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            var unchanged = Assert.Single(vm.InstallerPresence["22"]);
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var comparison = api.Inventory.CompareArchiveAsync(f.Store, f.Settings, before, extraProductId: "11",
                ct: ct.Token, updateScope: new HashSet<string> { "11" }, productCompared: _ => Task.CompletedTask);
            try
            {
                await reached.Task.WaitAsync(ct.Token);
                var published = await f.Publish("11", "2", "new", platform: GogInstallPlatform.Linux, installerFileName: "new.sh");
                vm.ArchivePublished(await f.Destination("11"));
                await DrainArchiveLoads(vm);
                Assert.Same(unchanged, Assert.Single(vm.InstallerPresence["22"]));
                resume.TrySetResult();
                await comparison;
                var requests = api.RequestPaths.Count;
                await vm.RefreshArchiveOffersAsync(new HashSet<string> { "11" });
                var variant = Assert.Single(vm.OverviewProducts.Single(row => row.Id == "11").Variants);
                Assert.Equal(Current, variant.Status);
                Assert.Equal(published.GenerationId, variant.PreferredGeneration);
                Assert.False(variant.HasNoComparisonBasis);
                Assert.Equal(requests, api.RequestPaths.Count);
            }
            finally
            {
                resume.TrySetResult();
                await comparison;
            }
        });
    }

    private static void F16Filter(GogArchiveInventoryViewModel vm) =>
        vm.StatusFilter = vm.OverviewStatusOptions.Single(option => option.Key == "NotComparable");

    private static async Task<GogArchiveAssignment> F16Unproven(Fixture f, string id, string title, string name, string data,
        GogArchiveAssignment? parent = null)
    {
        var folder = parent?.RelativePath ?? title;
        f.Root.CreateFile($"Archive/{folder}/{name}", data);
        var assignment = new GogArchiveAssignment(id, title, folder, parent?.ProductId,
            InstallerSets: [new(folder, name)]);
        var result = await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings), assignment);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
        return assignment;
    }

    private static GogArchiveOffer F16Offer(string file, string data, GogInstallPlatform platform = GogInstallPlatform.Linux,
        string version = "1.4.0")
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        return new(platform, "en", "fixture-group", version,
            [new(file, bytes.Length, Convert.ToHexString(MD5.HashData(bytes)))]);
    }

    private static GogArchiveOfferObservation F16MissingObservation(GogArchiveOverview overview, string id, GogArchiveOffer? offer)
    {
        var compared = new GogArchiveVariantComparison(id, offer?.Platform, offer?.Language,
            offer == null ? NoInstallerProven : OfferWithoutReceipt, offer?.VersionLabel)
        {
            ObservedOffer = offer, Problem = new(GogArchiveCheckIssue.MissingReceipt)
        };
        return new GogArchiveOfferBasis(overview).Create([compared], DateTimeOffset.UtcNow.AddMinutes(-2)).Single();
    }

    private static GogArchiveOfferObservation F16Success(GogArchiveOverview overview, string id, GogArchiveOffer offer)
    {
        var receipt = overview.Receipts.Single(r => r.Assignment.ProductId == id && r.Platform == offer.Platform);
        return new GogArchiveOfferBasis(overview).Create([new(id, offer.Platform, offer.Language, Current, offer.VersionLabel)
        {
            ObservedOffer = offer, MatchingGeneration = receipt.GenerationId
        }], DateTimeOffset.UtcNow.AddMinutes(-1)).Single();
    }

    private static void F16Record(Fixture f, GogArchiveOverview overview, GogArchiveOfferObservation row) =>
        f.Checks.RecordOffers(GogArchiveTarget.Capture(f.Settings), overview.CheckBinding!, GogArchiveImportCheckpoint.Hash("1"), [row]);
}
