using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.ViewModels;

public sealed class DownloadUpdatesProgressTests
{
    [Fact]
    public Task DisplaysRealPhaseCountsAndDetectsStallsWithoutMovingTheBar() => OnUi(async () =>
    {
        var clock = new ManualSearchTimeProvider();
        var started = new TaskCompletionSource<IProgress<DownloadUpdateProgress>>();
        var outcome = new TaskCompletionSource<DownloadUpdateCheck>();
        var vm = new DownloadUpdatesViewModel((progress, _) =>
        {
            started.SetResult(progress);
            return outcome.Task;
        }, NeverQueue, clock);
        var task = vm.Check.ExecuteAsync(null);
        try
        {
            var report = await started.Task;
            report.Report(new(DownloadUpdatePhase.EpicCatalog));
            await UntilAsync(() => vm.SearchProgress?.Phase == GogArchiveStrings.Get("Updates.Progress.EpicCatalog", ""));
            Assert.True(vm.SearchProgress!.Indeterminate);
            Assert.Empty(vm.SearchProgress.Counts);

            report.Report(new(DownloadUpdatePhase.ArchiveLocal, 525, Title: "Project Zomboid"));
            await UntilAsync(() => vm.SearchProgress?.Phase == GogArchiveStrings.Get("Updates.Progress.ArchiveLocal", ""));
            Assert.True(vm.SearchProgress!.Indeterminate);
            Assert.Contains("525", vm.SearchProgress.Counts);
            Assert.Contains("Project Zomboid", vm.SearchProgress.Current);
            Assert.DoesNotContain("GOG requests", vm.SearchProgress.Activity);

            var archive = new DownloadUpdateProgress(DownloadUpdatePhase.ArchiveComparison, 526, 862, "Project Zomboid", 548);
            await Task.Run(() => report.Report(archive));
            await UntilAsync(() => vm.SearchProgress?.Percent == 61);
            var known = vm.SearchProgress!;
            Assert.False(known.Indeterminate);
            Assert.Contains("526", known.Counts);
            Assert.Contains("862", known.Counts);
            Assert.Contains("Project Zomboid", known.Current);
            Assert.Contains("548", known.Activity);

            clock.Advance(31_000);
            report.Report(archive);
            await UntilAsync(() => vm.SearchProgress?.Waiting.Length > 0);
            Assert.Contains("31", vm.SearchProgress!.Waiting);
            Assert.Contains("00:31", vm.SearchProgress.Activity);
            Assert.Equal(61, vm.SearchProgress.Percent);
            Assert.Equal(known.Counts, vm.SearchProgress.Counts);

            report.Report(archive with { Requests = 549 });
            await UntilAsync(() => vm.SearchProgress?.Activity.Contains("549") == true);
            Assert.Empty(vm.SearchProgress!.Waiting);
            Assert.Equal(61, vm.SearchProgress.Percent);

            outcome.SetResult(new([], null, GamesIncomplete: true, ArchiveStatus: "synthetic 429"));
            await task;
            Assert.Null(vm.SearchProgress);
            Assert.Equal("synthetic 429", vm.ArchiveStatus);
            Assert.Contains(GogArchiveStrings.Get("Updates.GamesIncomplete", ""), vm.Status);
            report.Report(archive with { Checked = 861 });
            await Task.Delay(150);
            Assert.Null(vm.SearchProgress);
        }
        finally
        {
            outcome.TrySetCanceled();
            vm.Close();
        }
    });

    [Theory]
    [InlineData("GogGames", false)]
    [InlineData("EpicCatalog", false)]
    [InlineData("ItchGames", true)]
    [InlineData("ArchiveLocal", false)]
    [InlineData("ArchiveComparison", true)]
    public Task CancelAndCloseStopOldReports(string phase, bool close) => OnUi(async () =>
    {
        var activePhase = Enum.Parse<DownloadUpdatePhase>(phase);
        var started = new TaskCompletionSource<(IProgress<DownloadUpdateProgress>, CancellationToken)>();
        var settle = new TaskCompletionSource<DownloadUpdateCheck>();
        var count = 0;
        var vm = new DownloadUpdatesViewModel((progress, ct) =>
        {
            if (++count == 2)
            {
                progress.Report(new(DownloadUpdatePhase.GogGames, 0, 1, "New search"));
                return Task.FromResult(new DownloadUpdateCheck([], null));
            }
            progress.Report(new(activePhase));
            started.SetResult((progress, ct));
            return settle.Task;
        }, NeverQueue);
        var task = vm.Check.ExecuteAsync(null);
        try
        {
            var (report, token) = await started.Task;
            await UntilAsync(() => vm.SearchProgress?.Phase == GogArchiveStrings.Get("Updates.Progress." + phase, ""));
            if (close)
                vm.Close();
            else
                vm.Cancel.Execute(null);

            Assert.True(token.IsCancellationRequested);
            Assert.Null(vm.SearchProgress);
            await Task.Run(() => report.Report(new(DownloadUpdatePhase.Results)));
            settle.SetResult(new([], null, ArchiveStatus: "Late result"));
            await task;
            Assert.Empty(vm.ArchiveStatus);
            Assert.False(vm.Busy);
            Assert.Equal(!close, vm.Check.CanExecute(null));
            if (!close)
            {
                await vm.Check.ExecuteAsync(null);
                Assert.Equal(2, count);
                Assert.Null(vm.SearchProgress);
                Assert.False(vm.QueueSelected.CanExecute(null));
            }
        }
        finally
        {
            settle.TrySetCanceled();
            vm.Close();
        }
    });

    [Theory]
    [InlineData("large", 862)]
    [InlineData("success", 2)]
    [InlineData("limited", 2)]
    [InlineData("offline", 2)]
    [InlineData("empty", 0)]
    [InlineData("missing", 0)]
    [InlineData("unreachable", 0)]
    [InlineData("disabled", 0)]
    public async Task CentralSearchUsesArchiveEvidenceWithoutAddingRequests(string scenario, int count)
    {
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(10000, count).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var savedChecks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(ids, ids, signedIn: scenario != "offline", checkStore: savedChecks);
        if (scenario != "offline")
            await api.SignInAsync();
        var settings = scenario == "disabled" ? new DownloadSettings() : GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        if (scenario is not ("disabled" or "missing" or "unreachable"))
        {
            var manifest = new GogArchiveManifest(GogArchiveManifest.CurrentSchema, (await store.LoadAsync(settings)).ArchiveId!,
                ids.Select(id => new GogArchiveAssignment(id, "Product " + id, "Product " + id)).ToImmutableArray());
            root.CreateFile("archive/" + GogArchiveManifest.FileName,
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }
        foreach (var id in ids)
        {
            root.CreateDirectory("archive", "Product " + id);
            api.AddProduct(id, "Product " + id, []);
        }
        if (scenario == "unreachable")
            Directory.Move(root.GetPath("archive"), root.GetPath("unplugged"));
        if (scenario == "large")
            api.Failures["/products/10861"] = HttpStatusCode.ServiceUnavailable;
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(2);
        if (scenario == "limited")
            api.Responses["/products/10000"] = () => new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(retryAt) }
            };
        var updates = new ConcurrentQueue<DownloadUpdateProgress>();
        if (count > 0)
            api.BeforeRequest = async (path, ct) =>
            {
                if (path == "/products/10000")
                {
                    // This report must already exist before the first potentially slow product response.
                    Assert.Contains(updates, update => update is { Checked: 0, Requests: 3, Title: "Product 10000" });
                    await Task.Delay(150, ct);
                }
            };

        var workspace = new DesktopStoreWorkspace(new() { Downloads = settings },
            () => null, () => null, () => [], () => false, () => false, _ => { }, _ => null, _ => null,
            () => Task.FromResult(true), () => { }, () => { }, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"), savedChecks);
        var workflow = new DesktopDownloadWorkflow(workspace, null!, null!, null!, null!, new RecordingErrorService(), api.Inventory, health);
        var observer = new InlineProgress<DownloadUpdateProgress>(updates.Enqueue);
        var before = api.MetadataRequests;
        await OnUi(async () =>
        {
            var result = await workflow.CheckUpdatesAsync(observer, default);
            Assert.Empty(result.Games);
            Assert.Empty(result.ItchChecks!);
            var isLocalAvailable = scenario is not ("disabled" or "unreachable");
            if (isLocalAvailable)
            {
                var local = Assert.IsType<GogArchiveLocalCheck>(result.LocalArchive);
                Assert.Equal(GogArchiveLocalStatus.Complete, local.Status);
                Assert.Equal(count, local.ProductCount);
                Assert.Equal(count + 1, updates.Last(update => update.Phase == DownloadUpdatePhase.ArchiveLocal).Checked);
                var restored = await new GogArchiveCheckStore(root.RootPath).ReadAsync(GogArchiveTarget.Capture(settings), default);
                Assert.Equal(count, restored.Local!.Observation!.Products.Length);
            }
            if (count == 0)
            {
                Assert.Equal(scenario == "disabled" ? [] : scenario == "unreachable" ? [DownloadUpdatePhase.ArchiveMetadata] :
                    [DownloadUpdatePhase.ArchiveMetadata, DownloadUpdatePhase.ArchiveLocal], updates.Select(p => p.Phase).Distinct());
                Assert.Null(result.Archive);
                Assert.Equal(before, api.MetadataRequests);
                if (scenario == "unreachable")
                    Assert.Equal(GogArchiveLocalStatus.Unavailable, result.LocalArchive!.Status);
                return;
            }

            var snapshots = updates.ToArray();
            Assert.Equal(new[] { DownloadUpdatePhase.ArchiveMetadata, DownloadUpdatePhase.ArchiveLocal, DownloadUpdatePhase.ArchiveComparison },
                snapshots.Select(value => value.Phase).Distinct());
            if (scenario == "offline")
            {
                Assert.Equal(before, api.MetadataRequests);
                Assert.Null(result.Archive);
                Assert.Contains(GogArchiveStrings.Get("Comparison.SignInRequired", ""), result.ArchiveStatus);
                return;
            }
            var done = snapshots[^1];
            Assert.Equal(count, done.Total);
            Assert.Equal(api.MetadataRequests - before, done.Requests);
            if (scenario == "limited")
            {
                Assert.Equal(0, done.Checked);
                Assert.Equal("Product 10000", done.Title);
                Assert.Equal(3, done.Requests);
                Assert.Null(result.Archive);
                Assert.Contains(GogArchiveStrings.Get("Comparison.RateLimited", ""), result.ArchiveStatus);
                Assert.Contains(string.Format(GogArchiveStrings.Get("ComparisonRetryAfter", ""), retryAt.ToLocalTime()),
                    result.ArchiveStatus);
                var previous = api.MetadataRequests;
                await workflow.CheckUpdatesAsync(observer, default);
                Assert.Equal(previous, api.MetadataRequests);
                return;
            }

            Assert.Equal(scenario == "large" ? GogArchiveComparisonStatus.Partial : GogArchiveComparisonStatus.Complete,
                result.Archive!.Comparison.Status);
            Assert.Equal(count, done.Checked);
            Assert.Null(done.Title);
            Assert.Equal(count + 2, done.Requests);
            Assert.Equal(ids, api.RequestPaths.Where(path => path.StartsWith("/products/", StringComparison.Ordinal))
                .Select(path => path["/products/".Length..]));
        });
    }

    private static Task<int> NeverQueue(DownloadUpdateCheck _, IReadOnlyList<DownloadUpdatesViewModel.Row> __, CancellationToken ct) =>
        throw new InvalidOperationException("The update search queued a download.");

    private static Task OnUi(Func<Task> action)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!done())
            await Task.Delay(10, timeout.Token);
    }
}
