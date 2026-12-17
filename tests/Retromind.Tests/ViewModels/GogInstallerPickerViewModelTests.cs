using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class GogInstallerPickerViewModelTests
{
    [Fact]
    public async Task ArchivedGamesFilterCombinesWithSearchAndKeepsDlcsVisible()
    {
        var fixture = new Fixture();
        using var picker = fixture.CreatePicker();
        picker.SetInstallerPresence(fixture.Presence(Complete("11"), Complete("44")));
        picker.OpenForProduct(null, null);
        await picker.LoadingTask;
        Assert.False(picker.HideArchivedGames);
        Assert.Contains(picker.Products, item => item.Product.Id == "11");

        picker.HideArchivedGames = true;
        Assert.DoesNotContain(picker.Products, item => item.Product.Id == "11");
        Assert.Contains(picker.Products, item => item.Product.Id == "44" && item.IsDlc);
        picker.Search = "First";
        Assert.Equal("44", Assert.Single(picker.Products).Product.Id);
        picker.HideArchivedGames = false;
        Assert.Equal(["11", "44"], picker.Products.Select(item => item.Product.Id));
        Assert.Equal(new string?[] { null }, fixture.Requests);
        Assert.Empty(fixture.Validated);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Incomplete")]
    [InlineData("Unassessable")]
    [InlineData("Missing")]
    public async Task FilterRetainsGamesWithAnyUnprovenLocalSet(string otherState)
    {
        var fixture = new Fixture();
        using var picker = fixture.CreatePicker();
        var state = Enum.Parse<GogArchivePresenceState>(otherState);
        picker.SetInstallerPresence(fixture.Presence(Complete("11"), new("11", "Game", "older.exe", state),
            Complete("22"), Complete("44"), new("33", "Game", "setup.exe", GogArchivePresenceState.Missing)));
        picker.OpenForProduct(null, null);
        await picker.LoadingTask;
        picker.HideArchivedGames = true;
        Assert.Equal(3, picker.Products.Count);
        Assert.Contains("3", picker.ProductCount);
        Assert.Contains(picker.Products, item => item.Product.Id == "11");
        Assert.DoesNotContain(picker.Products, item => item.Product.Id == "22");
        Assert.Contains(picker.Products, item => item.Product.Id == "44" && item.IsDlc);
        Assert.Null(picker.SelectedVariant);
        Assert.False(picker.Queue.CanExecute(null));
        Assert.Equal(new string?[] { null }, fixture.Requests);
        Assert.Empty(fixture.Queued);
    }

    [Fact]
    public async Task KnownDifferentOfferKeepsACompleteHistoricalInstallerVisibleWithoutAnotherRequest()
    {
        var fixture = new Fixture();
        using var picker = fixture.CreatePicker();
        picker.SetInstallerPresence(fixture.Presence(Complete("11"), Complete("22")));
        picker.OpenForProduct(null, fixture.Result("11", "new-version"));
        await picker.LoadingTask;
        picker.HideArchivedGames = true;
        Assert.Contains(picker.Products, item => item.Product.Id == "11");
        Assert.DoesNotContain(picker.Products, item => item.Product.Id == "22");
        Assert.Equal(new string?[] { null }, fixture.Requests);
        Assert.Empty(fixture.Queued);
    }

    [Fact]
    public async Task LoadedOfferForADifferentVersionStaysAvailableAfterLocalPresenceRefresh()
    {
        var fixture = new Fixture();
        using var picker = fixture.CreatePicker();
        picker.OpenForProduct("11", null);
        await picker.LoadingTask;
        picker.SelectedVariant = Assert.Single(picker.Variants);
        picker.HideArchivedGames = true;
        picker.SetInstallerPresence(fixture.Presence(Complete("11")));
        Assert.Equal("11", picker.SelectedProduct?.Product.Id);
        Assert.NotNull(picker.SelectedVariant);
        Assert.True(picker.Queue.CanExecute(null));
        Assert.Equal(["11"], fixture.Requests);
        Assert.Empty(fixture.Validated);
        Assert.Empty(fixture.Queued);
    }

    private static GogArchiveInstallerPresence Complete(string product) =>
        new(product, "Archive", "setup.sh", GogArchivePresenceState.Complete);

    [Fact]
    public async Task RapidSelectionOnlyLoadsTheLastProductAndKeepsDownloadExplicit()
    {
        var fixture = new Fixture();
        using var picker = fixture.CreatePicker();
        picker.OpenForProduct(null, null);
        await picker.LoadingTask;
        var skip = new[] { Pick(picker, "11"), Pick(picker, "22") };
        var last = Pick(picker, "33");

        Assert.True(picker.Busy);
        Assert.Empty(picker.Variants);
        Assert.False(picker.Queue.CanExecute(null));
        await Task.WhenAll(skip.Append(last));

        Assert.Equal([null, "33"], fixture.Requests);
        Assert.Equal("33", picker.SelectedProduct?.Product.Id);
        Assert.Contains("version-33", Assert.Single(picker.Variants).Name);
        Assert.Null(picker.SelectedVariant);
        Assert.False(picker.Queue.CanExecute(null));
        Assert.Empty(fixture.Queued);

        picker.SelectedVariant = Assert.Single(picker.Variants);
        Assert.True(picker.Queue.CanExecute(null));
        await picker.Queue.ExecuteAsync(null);
        var plan = Assert.Single(fixture.Queued);
        Assert.Equal("33", plan.ProductId);
        Assert.Equal(GogArchivePlanKind.ReplaceDifferentPackage, plan.Kind);
    }

    [Fact]
    public async Task ACancelledResponseCannotReplaceTheLatestSelectionEvenAfterReturningToTheSameProduct()
    {
        var fixture = new Fixture();
        var oldResponse = new TaskCompletionSource<GogArchiveOfferSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRequest = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Read = (id, ct) =>
        {
            if (id == "11" && !oldRequest.Task.IsCompleted)
            {
                oldRequest.SetResult(ct);
                return oldResponse.Task; // Simulates a provider that responds even after cancellation.
            }
            return Task.FromResult<GogArchiveOfferSnapshot?>(fixture.Result(id));
        };
        using var picker = fixture.CreatePicker();
        picker.OpenForProduct(null, null);
        await picker.LoadingTask;
        var obsolete = Pick(picker, "11");
        var oldToken = await oldRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = Pick(picker, "22");
        Assert.True(oldToken.IsCancellationRequested);
        await second;
        Assert.Equal("22", picker.SelectedProduct?.Product.Id);
        picker.SelectedVariant = Assert.Single(picker.Variants);
        var priorVariant = picker.SelectedVariant;

        await Pick(picker, "11");
        Assert.Null(picker.SelectedVariant);
        picker.SelectedVariant = priorVariant;
        Assert.Null(picker.SelectedVariant);
        var current = Assert.Single(picker.Variants);
        picker.SelectedVariant = current;
        var status = picker.Status;
        oldResponse.SetResult(fixture.Result("11", "obsolete", GogArchiveComparisonStatus.Partial));
        await obsolete.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("11", picker.SelectedProduct?.Product.Id);
        Assert.Same(current, Assert.Single(picker.Variants));
        Assert.Same(current, picker.SelectedVariant);
        Assert.Equal(status, picker.Status);
        Assert.False(picker.Busy);
        Assert.Empty(fixture.Queued);
    }

    [Fact]
    public async Task CachedVariantsResetSelectionAndAStaleSnapshotIsLoadedAgain()
    {
        var fixture = new Fixture();
        using var picker = fixture.CreatePicker();
        picker.OpenForProduct("11", null);
        await picker.LoadingTask;
        var firstVariant = Assert.Single(picker.Variants);
        picker.SelectedVariant = firstVariant;

        picker.Search = "First";
        Assert.Same(firstVariant, picker.SelectedVariant);
        Assert.Equal(["11"], fixture.Requests);
        picker.Search = "";
        var next = Pick(picker, "22");
        Assert.Empty(picker.Variants);
        Assert.Null(picker.SelectedVariant);
        await next;
        await Pick(picker, "11");
        Assert.Equal(["11", "22"], fixture.Requests);
        Assert.Equal(["11"], fixture.Validated);
        Assert.Null(picker.SelectedVariant);
        Assert.Contains("version-11", Assert.Single(picker.Variants).Name);

        await Pick(picker, "22");
        fixture.CacheCurrent = false;
        fixture.Read = (id, _) => Task.FromResult<GogArchiveOfferSnapshot?>(fixture.Result(id, "updated-version"));
        await Pick(picker, "11");
        Assert.Equal(["11", "22", "11"], fixture.Requests);
        Assert.Contains("updated-version", Assert.Single(picker.Variants).Name);
        Assert.Empty(fixture.Queued);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelOrCloseDiscardsPendingOffers(bool close)
    {
        var fixture = new Fixture();
        var pending = new TaskCompletionSource<GogArchiveOfferSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Read = (_, ct) =>
        {
            started.SetResult(ct);
            return pending.Task;
        };
        using var picker = fixture.CreatePicker();
        picker.OpenForProduct("11", null);
        var load = picker.LoadingTask;
        var ct = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (close)
            picker.Dispose();
        else
            picker.Cancel.Execute(null);

        Assert.True(ct.IsCancellationRequested);
        Assert.False(picker.Busy);
        pending.SetResult(fixture.Result("11"));
        await load.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(picker.Variants);
        Assert.Null(picker.SelectedProduct);
        Assert.False(picker.Queue.CanExecute(null));
    }

    private static Task Pick(GogInstallerPickerViewModel model, string id)
    {
        model.SelectedProduct = Assert.Single(model.Products, item => item.Product.Id == id);
        return model.LoadingTask;
    }

    private sealed class Fixture
    {
        private readonly object _account = new();
        private readonly DownloadSettings _settings = new();
        private readonly GogArchiveOverview _overview = new(new(GogArchiveManifestStatus.Ready), [], [], new Dictionary<string, GogArchiveDirectoryObservation>());
        internal List<string?> Requests { get; } = [];
        internal List<string?> Validated { get; } = [];
        internal List<GogArchiveUpdatePlan> Queued { get; } = [];
        internal Func<string?, CancellationToken, Task<GogArchiveOfferSnapshot?>>? Read { get; set; }
        internal bool CacheCurrent { get; set; } = true;

        internal GogArchivePresence Presence(params GogArchiveInstallerPresence[] sets) => new(_overview, sets);

        internal GogInstallerPickerViewModel CreatePicker() => new(
            (_, id, ct) =>
            {
                Requests.Add(id);
                return Read?.Invoke(id, ct) ?? Task.FromResult<GogArchiveOfferSnapshot?>(Result(id));
            },
            (_, plan, _) =>
            {
                Queued.Add(plan);
                return Task.FromResult(1);
            },
            (snapshot, _) =>
            {
                Validated.Add(snapshot.Comparison.Variants.Single().ProductId);
                return Task.FromResult(CacheCurrent);
            });

        internal GogArchiveOfferSnapshot Result(string? id, string? version = null,
            GogArchiveComparisonStatus status = GogArchiveComparisonStatus.Complete)
        {
            const GogInstallPlatform platform = GogInstallPlatform.Linux;
            const string language = "en";
            version ??= "version-" + id;
            GogArchiveVariantComparison[] variants = id == null ? [] :
            [
                new(id, platform, language, GogArchiveUpdateStatus.OfferWithoutReceipt, version,
                    new("archive", id, null, null, new(platform, language, "group", version, []), [],
                        GogArchivePlanKind.ReplaceDifferentPackage))
            ];
            return new(_settings, _overview, new(status, _account,
                [new("11", "First", null), new("22", "Second", null), new("33", "Third", null), new("44", "Expansion", "11")],
                variants, new(0, 0, 0, 0, 0, TimeSpan.Zero)));
        }
    }
}
