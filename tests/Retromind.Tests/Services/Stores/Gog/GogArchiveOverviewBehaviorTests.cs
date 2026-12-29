using System.Collections;
using System.Reflection;
using System.Text.Json;
using Avalonia.Threading;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.Stores.Gog.GogArchiveUpdateStatus;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static readonly FieldInfo OverviewComparisonField = typeof(GogArchiveInventoryViewModel)
        .GetField("_lastComparison", BindingFlags.NonPublic | BindingFlags.Instance)!;

    [Fact]
    public async Task F15OverviewKeepsInstallerVersionsAndCountsOnlyMatchingFamilyMembers()
    {
        using var fixture = new Fixture(enableCleanup: false);
        using var api = new Api([], [], signedIn: false);
        var older = await fixture.Publish("11", "1.0", "older", binParts: 0);
        var current = await fixture.Publish("11", "2.0", "current", [older], binParts: 0);
        await fixture.Publish("11", "3.0", "german", language: "de", binParts: 0);
        await fixture.Publish("11", "4.0", "linux", platform: GogInstallPlatform.Linux);
        await fixture.Publish("22", "1.0", "dlc one", parent: "11", binParts: 0);
        await fixture.Publish("33", "1.0", "dlc two", platform: GogInstallPlatform.Linux, language: "fr", parent: "11");
        var disk = await fixture.Store.LoadOverviewAsync(fixture.Settings);

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            vm.SetKnownArchiveUpdates(new(fixture.Settings, disk, F15Comparison(api, [],
                [new("11", GogInstallPlatform.Windows, "en", Current, "2.0") { MatchingGeneration = current.GenerationId },
                 new("22", GogInstallPlatform.Windows, "en", UpdateAvailable, "2.0")])));
            Assert.Equal(new[] { "11", "22", "33" }, vm.OverviewProducts.Select(row => row.Id));
            Assert.Equal(3, vm.RegisteredArchiveProducts);
            Assert.Equal(1, vm.KnownArchiveUpdates);
            Assert.Equal(new[] { "de", "en", "fr" }, vm.OverviewLanguageOptions.Select(option => option.Key).OfType<string>());
            var parent = vm.OverviewProducts[0];
            var en = Assert.Single(parent.Variants, variant => variant.Platform == GogInstallPlatform.Windows && variant.Language == "en");
            Assert.Equal(Current, en.Status);
            Assert.Equal("2.0", en.DisplayVersion);
            Assert.Equal(new[] { "1.0", "2.0" }, en.Generations.Select(row => row.Version).Order());
            Assert.Equal(new[] { (GogInstallPlatform.Linux, "en"), (GogInstallPlatform.Windows, "de"), (GogInstallPlatform.Windows, "en") },
                parent.Variants.Select(variant => (variant.Platform!.Value, variant.Language!)));

            vm.TitleSearch = "Game 33";
            vm.PlatformFilter = vm.OverviewPlatformOptions.Single(option => option.Key == "Linux");
            vm.LanguageFilter = vm.OverviewLanguageOptions.Single(option => option.Key == "fr");
            Assert.Equal(1, vm.MatchingGameArchiveProducts);
            Assert.Collection(vm.ArchiveRows, row =>
            {
                Assert.True(row.IsContext);
                Assert.Same(parent, row.Product);
            }, row => Assert.Equal("33", row.Product.Id));
            vm.TitleSearch = "";
            vm.PlatformFilter = vm.LanguageFilter = null;
            vm.SelectedOverviewProduct = parent;
            vm.SelectedOverviewGeneration = Assert.Single(vm.SelectedInstallerSets, generation => generation.Key == older.GenerationId);
            await vm.LoadAssignments.ExecuteAsync(null);
            Assert.Equal(older.GenerationId, vm.SelectedOverviewGeneration?.Key);
            Assert.Empty(api.RequestPaths);
        });
    }

    [Fact]
    public async Task F15OverviewRetainsHistoricalSetsAndLeavesAmbiguousFindingsUnassigned()
    {
        using var fixture = new Fixture();
        using var api = new Api([], [], signedIn: false);
        var current = await fixture.AdoptInPlace(explicitBinding: true);
        var historical = current with
        {
            Evidence = GogArchiveReceiptEvidence.Historical, Language = null, GroupId = null, VersionLabel = null,
            Files = [current.Files[0] with { ProviderMd5 = null }]
        };
        historical = historical with { GenerationId = historical.ComputeGenerationId() };
        File.WriteAllText(ReceiptPath(fixture, historical), JsonSerializer.Serialize(historical,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var shared = await fixture.Publish("55", "1.0", "shared");
        await fixture.AddSharedReceipt(shared, new("56", "Shared DLC", shared.Assignment.RelativePath, "55"));
        var ambiguous = Path.Combine(shared.SourceDirectory, shared.Files[0].RelativePath);
        var unproven = await F16Unproven(fixture, "33", "Unproven", "unproven.exe", "unproven");
        var former = await fixture.Publish("44", "1.0", "old", platform: GogInstallPlatform.Linux);
        var replacement = await fixture.Publish("44", "2.0", "new", [former], GogInstallPlatform.Linux);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, replacement, former)], () => true);
        Assert.False(File.Exists(fixture.PartPath(former)));
        var disk = await fixture.Store.LoadOverviewAsync(fixture.Settings);

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            vm.SetKnownArchiveUpdates(new(fixture.Settings, disk, F15Comparison(api, [],
                [new("11", GogInstallPlatform.Linux, "en", Current, "old") { MatchingGeneration = current.GenerationId }])));
            vm.SetLocalArchiveCheck(new(GogArchiveTarget.Capture(fixture.Settings), GogArchiveLocalStatus.Partial,
                DateTimeOffset.UtcNow, [new(GogArchiveLocalFindingKind.Unreadable, ambiguous)]));
            var parent = vm.OverviewProducts.Single(row => row.Id == "11");
            var variant = Assert.Single(parent.Variants, row => row.Language == "en");
            Assert.Equal(("en", Current), (variant.Language, variant.Status));
            Assert.Equal(current.GenerationId, variant.PreferredGeneration);
            var unknown = Assert.Single(parent.Variants, row => row.Language == null);
            Assert.Equal(Unchecked, unknown.Status);
            Assert.True(unknown.HasNoComparisonBasis);
            vm.SelectedOverviewProduct = parent;
            Assert.Contains(vm.SelectedInstallerSets, set => set.Key == historical.GenerationId && set.Language == null);
            foreach (var owner in new[] { "55", "56" })
            {
                vm.SelectedOverviewProduct = vm.OverviewProducts.Single(row => row.Id == owner);
                Assert.DoesNotContain(vm.SelectedLocalFindings, finding => finding.Path == ambiguous);
            }
            Assert.Contains(vm.ArchiveProblems, finding => finding.Path == ambiguous);
            var missing = Assert.Single(vm.OverviewProducts.Single(row => row.Id == "33").InstallerSets);
            Assert.Null(missing.Receipt);
            Assert.Equal(unproven.BoundInstallers.Single(), missing.Reference);
            var active = Assert.Single(vm.OverviewProducts.Single(row => row.Id == "44").InstallerSets);
            Assert.Equal(replacement.GenerationId, active.Key);
            Assert.Empty(api.RequestPaths);
        });
    }

    [Fact]
    public async Task F15OverviewPartialRefreshKeepsUnchangedRowsAndMatchesAFullRebuild()
    {
        using var fixture = new Fixture(recordChecks: true);
        using var api = new Api([], [], checkStore: fixture.Checks);
        await api.SignInAsync();
        await fixture.Publish("11", "1.0", "installed", platform: GogInstallPlatform.Linux);
        var missing = await fixture.Publish("22", "1.0", "independent", language: "de", binParts: 0);
        File.Delete(fixture.PartPath(missing));
        fixture.Checks.RecordLocal(fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true));
        var disk = await fixture.Store.LoadOverviewAsync(fixture.Settings);

        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            var unchanged = vm.OverviewProducts.Single(row => row.Id == "22");
            var old = vm.OverviewProducts.Single(row => row.Id == "11");
            var original = Assert.Single(unchanged.Variants);
            var originalProblems = vm.ArchiveProblems;
            vm.SelectedGameArchiveRow = vm.GameArchiveRows.Single(row => row.Key.Id == "22");
            Assert.Contains(vm.SelectedLocalFindings, finding => finding.Path.EndsWith(missing.Files[0].RelativePath, StringComparison.Ordinal));
            var offer = F16Offer("setup.sh", "new", version: "2.0");
            var evidence = new GogArchiveOfferBasis(disk).Create([new("11", GogInstallPlatform.Linux, "en", UpdateAvailable, "2.0")
                { ObservedOffer = offer }], DateTimeOffset.UtcNow.AddMinutes(-1)).Single();
            F16Record(fixture, disk, evidence);
            await vm.RefreshArchiveOffersAsync(new HashSet<string> { "11" });
            Assert.Same(unchanged, vm.OverviewProducts.Single(row => row.Id == "22"));
            Assert.Same(original, Assert.Single(unchanged.Variants));
            Assert.Same(originalProblems, vm.ArchiveProblems);
            Assert.NotSame(old, vm.OverviewProducts.Single(row => row.Id == "11"));
            var partial = Verify();
            await vm.RefreshArchiveOffersAsync();
            Assert.Equal(partial, Verify());

            string[] Verify()
            {
                Assert.Equal(1, vm.KnownArchiveUpdates);
                Assert.Equal(1, vm.AffectedArchiveProducts);
                Assert.Equal(new[] { "de", "en" }, vm.OverviewLanguageOptions.Select(option => option.Key).OfType<string>());
                Assert.Equal(UpdateAvailable, Assert.Single(vm.OverviewProducts.Single(row => row.Id == "11").Variants).Status);
                Assert.Equal("22", vm.SelectedOverviewProduct?.Id);
                Assert.Contains(vm.SelectedLocalFindings, finding => finding.Path.EndsWith(missing.Files[0].RelativePath, StringComparison.Ordinal));
                return vm.ArchiveRows.Select(row => $"{row.Product.Id}|{row.OfferStatus}|{row.LocalStatus}").ToArray();
            }
        });
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public async Task F15OverviewReadUsesTheWorkerOnlyAboveTheThreshold(int assignmentsAndAccountProducts, bool prepareRows)
    {
        using var fixture = new Fixture();
        using var api = new Api([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "registered", platform: GogInstallPlatform.Linux);
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = CreateRefreshModel(fixture, api);
            await vm.LoadAssignments.ExecuteAsync(null);
            if (!prepareRows)
                vm.ArchiveSourceFilter = vm.ArchiveSourceOptions.Single(option => option.Key == "Itch");
            var onUi = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var account = new F15AccountProducts(assignmentsAndAccountProducts - 1,
                () => onUi.TrySetResult(Dispatcher.UIThread.CheckAccess()));
            OverviewComparisonField.SetValue(vm, F15Comparison(api, account, []));
            await vm.LoadAssignments.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(assignmentsAndAccountProducts <= 1000, await onUi.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(assignmentsAndAccountProducts, vm.OverviewProducts.Count);
            var row = Assert.Single(vm.OverviewProducts, product => product.Registered);
            if (prepareRows)
                Assert.Same(row.TableRow, Assert.Single(vm.ArchiveRows));
            else
            {
                Assert.Empty(vm.ArchiveRows);
                Assert.Null(row.TableRow);
                vm.ArchiveSourceFilter = null;
                Assert.Same(row, Assert.Single(vm.ArchiveRows).Product);
            }
            Assert.Empty(api.RequestPaths);
        });
    }

    [Theory]
    [InlineData("checks")]
    [InlineData("account")]
    [InlineData("cancel")]
    [InlineData("switch")]
    [InlineData("close")]
    public async Task F15OverviewWorkerCannotReplaceNewerState(string change)
    {
        using var fixture = new Fixture();
        using var api = new Api([], []);
        await api.SignInAsync();
        var first = await fixture.Publish("11", "1.0", "first", platform: GogInstallPlatform.Linux);
        var second = await fixture.Publish("22", "1.0", "second", platform: GogInstallPlatform.Linux);
        var settings = fixture.Settings;
        var other = fixture.Root.CreateDirectory("OtherArchive");
        _ = Directory.CreateDirectory(Path.Combine(other, "Other Game"));
        var otherSettings = GogArchiveVolume.Confirm(settings with { GogArchiveDirectory = other });
        var save = await fixture.Store.SaveAsync(otherSettings, await fixture.Store.LoadAsync(otherSettings),
            new("33", "Other Game", "Other Game"));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, save.Status);
        AvaloniaTestDispatcher.EnsureStarted();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store);
            await vm.LoadAssignments.ExecuteAsync(null);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var account = new F15AccountProducts(999, () =>
            {
                Assert.False(Dispatcher.UIThread.CheckAccess());
                entered.TrySetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            });
            OverviewComparisonField.SetValue(vm, F15Comparison(api, account,
                [new("11", GogInstallPlatform.Linux, "en", UpdateAvailable, "2.0")]));
            var previous = vm.OverviewProducts;
            var loading = vm.LoadAssignments.ExecuteAsync(null);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Same(previous, vm.OverviewProducts);
                Assert.Equal(0, vm.KnownArchiveUpdates);
                switch (change)
                {
                    case "checks":
                        vm.SetLocalArchiveCheck(new(GogArchiveTarget.Capture(settings), GogArchiveLocalStatus.Partial,
                            DateTimeOffset.UtcNow, [new(GogArchiveLocalFindingKind.Unreadable, second.SourceDirectory + "/setup.sh", second.Assignment)]));
                        vm.TitleSearch = "Game 22";
                        vm.SelectedGameArchiveRow = Assert.Single(vm.GameArchiveRows);
                        Assert.Equal(second.GenerationId, vm.SelectedOverviewGeneration?.Key);
                        break;
                    case "account":
                        var oldAccount = api.Inventory.ComparisonAccountGeneration;
                        await api.Auth.SignOutAsync(forgetPersistentToken: false);
                        await api.SignInAsync("other");
                        Assert.NotSame(oldAccount, api.Inventory.ComparisonAccountGeneration);
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Assert.Equal(0, vm.KnownArchiveUpdates);
                        Assert.Equal(2, vm.OverviewProducts.Count);
                        break;
                    case "cancel": vm.LoadAssignments.Cancel(); break;
                    case "switch":
                        settings = otherSettings;
                        vm.RefreshConfiguredArchive();
                        break;
                    case "close": vm.Dispose(); break;
                }
            }
            finally { release.TrySetResult(); }
            await loading.WaitAsync(TimeSpan.FromSeconds(15));
            await DrainArchiveLoads(vm);
            switch (change)
            {
                case "checks":
                    Assert.Equal("22", Assert.Single(vm.GameArchiveRows).Key.Id);
                    Assert.Equal(second.GenerationId, vm.SelectedOverviewGeneration?.Key);
                    Assert.Equal(1, vm.AffectedArchiveProducts);
                    Assert.Contains(vm.SelectedLocalFindings, finding => finding.Path == second.SourceDirectory + "/setup.sh");
                    break;
                case "account":
                    Assert.Equal(2, vm.OverviewProducts.Count);
                    Assert.Equal(0, vm.KnownArchiveUpdates);
                    Assert.All(vm.OverviewProducts, row => Assert.All(row.Variants, variant => Assert.Equal(Unchecked, variant.Status)));
                    break;
                case "switch":
                    Assert.Equal("33", Assert.Single(vm.OverviewProducts).Id);
                    Assert.Equal(0, vm.KnownArchiveUpdates);
                    break;
                default:
                    Assert.Same(previous, vm.OverviewProducts);
                    Assert.Equal(0, vm.KnownArchiveUpdates);
                    Assert.Equal(first.GenerationId, vm.SelectedOverviewGeneration?.Key);
                    break;
            }
        });
    }

    private static GogArchiveComparison F15Comparison(Api api, IReadOnlyList<GogArchiveProduct> account,
        IReadOnlyList<GogArchiveVariantComparison> variants) => new(GogArchiveComparisonStatus.Complete,
        api.Inventory.ComparisonAccountGeneration, account, variants, new(0, 0, 0, 0, 0, TimeSpan.Zero));

    private sealed class F15AccountProducts(int count, Action firstEnumeration) : IReadOnlyList<GogArchiveProduct>
    {
        private int _enumerated;
        public int Count => count;
        public GogArchiveProduct this[int index] => new((100000 + index).ToString(), $"Available {index:D4}", null);
        public IEnumerator<GogArchiveProduct> GetEnumerator()
        {
            if (Interlocked.Exchange(ref _enumerated, 1) == 0)
                firstEnumeration();
            return Enumerable.Range(0, count).Select(index => this[index]).GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
