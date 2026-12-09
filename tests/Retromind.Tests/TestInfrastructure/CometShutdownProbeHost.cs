using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Gog.Playtime;
using Retromind.Services.Stores.Security;
using Retromind.ViewModels;

namespace Retromind.Tests.TestInfrastructure;

internal sealed class CometShutdownProbeHost
{
    private readonly string _profile;
    private readonly string _scenario;
    private readonly CancellationToken _deadline;
    private readonly LauncherService _launcher;
    private readonly MainWindowViewModel _desktop;
    private readonly MediaItem _item;
    private readonly ProbeComet _comet;
    private readonly ProbePlaytime _playtime;
    private readonly ProbeErrors _errors;
    private readonly Task<LaunchResult> _launch;
    private int _statisticsEvents;

    private CometShutdownProbeHost(string profile, string scenario, IServiceProvider services,
        MainWindowViewModel desktop, MediaItem item, CancellationToken deadline, CancellationToken launchCancellation)
    {
        _profile = profile;
        _scenario = scenario;
        _deadline = deadline;
        _launcher = services.GetRequiredService<LauncherService>();
        _desktop = desktop;
        _item = item;
        _comet = services.GetRequiredService<ProbeComet>();
        _playtime = services.GetRequiredService<ProbePlaytime>();
        _errors = (ProbeErrors)services.GetRequiredService<IErrorService>();
        _launcher.StatisticsUpdated += _ => Interlocked.Increment(ref _statisticsEvents);
        _launch = _launcher.LaunchAsync(item, cancellationToken: launchCancellation);
    }

    internal static async Task RunAsync(string profile, string scenario)
    {
        if (AppPaths.DataRoot != profile || !File.Exists(Path.Combine(profile, "probe-profile")))
            throw new InvalidOperationException("Comet probe requires an isolated profile.");

        AvaloniaTestDispatcher.EnsureStarted();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        using var launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var settings = new AppSettings { EnableGogGalaxyIntegration = true, PreferPortableLaunchPaths = false };
        var errors = new ProbeErrors();
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(new SecretKey("retromind:gog", "default"), "synthetic-test-refresh");
        using var http = new HttpClient(new OfflineHttp());
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(new SettingsService());
        App.ConfigureServices(services);
        services.AddSingleton<IErrorService>(errors);
        services.AddSingleton<ISecretStore>(secrets);
        services.AddSingleton(http);
        services.AddSingleton<IGogPlaytimeApiClient>(new OfflinePlaytime());
        services.AddSingleton(provider => new ProbePlaytime(new GogPlaytimeSyncService(
            provider.GetRequiredService<GogAuthService>(), provider.GetRequiredService<IGogPlaytimeApiClient>(),
            GogPlaytimeSyncService.GetDefaultQueuePath(profile), errors)));
        services.AddSingleton<IGogPlaytimeSyncService>(provider => provider.GetRequiredService<ProbePlaytime>());
        services.AddSingleton(provider => new ProbeComet(new GogCometSessionService(
            provider.GetRequiredService<CometExecutableResolver>(), provider.GetRequiredService<GogCometCredentialProvider>(),
            provider.GetRequiredService<CometProcessRunner>()), scenario));
        services.AddSingleton<IGogCometSessionService>(provider => provider.GetRequiredService<ProbeComet>());
        using var provider = services.BuildServiceProvider();
        var desktop = await Dispatcher.UIThread.InvokeAsync(provider.GetRequiredService<MainWindowViewModel>);
        var item = new MediaItem("Isolated GOG shutdown game")
        {
            MediaType = MediaType.Native,
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = Path.Combine(profile, "game") }],
            WorkingDirectory = profile,
            CustomFields = { [CustomFieldKeyHelper.StoreProviderId] = "gog", [CustomFieldKeyHelper.StoreGameId] = "123" }
        };
        var roots = new ObservableCollection<MediaNode> { new("Fixture") { Items = [item] } };
        var library = provider.GetRequiredService<MediaDataService>();
        await library.SaveJsonAsync(library.Serialize(roots));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var tracker = GetField<LibraryChangeTracker>(desktop, "_libraryTracker");
            tracker.Initialize(roots);
            tracker.MarkDirty();
            GetField<TaskCompletionSource<bool>>(desktop, "_loadDataTcs").TrySetResult(true);
        });
        if (scenario is "resume-active" or "resume-deferred" or "failed-save-exit" or "resume-starting")
            Directory.CreateDirectory(Path.Combine(profile, "retromind_tree.tmp"));

        var host = new CometShutdownProbeHost(profile, scenario, provider, desktop, item,
            limit.Token, launchCancellation.Token);
        await host.RunScenarioAsync(launchCancellation);
    }

    private async Task RunScenarioAsync(CancellationTokenSource launchCancellation)
    {
        switch (_scenario)
        {
            case "startup-close":
            case "startup-fail":
            case "startup-cancel":
            case "resume-starting":
            case "ready-then-close":
                await WaitForFileAsync("comet-listening");
                await SnapshotAsync("starting");
                if (_scenario == "resume-starting")
                {
                    await PrepareAsync(expectFailure: true);
                    await CompleteReadinessWhileClosingAsync();
                    await ResumeAsync();
                    await WaitForFileAsync("game.json");
                    await EndGameAsync();
                    await FinishNaturalCometAsync();
                }
                else if (_scenario == "ready-then-close")
                {
                    await PrepareAsync();
                    await CompleteReadinessWhileClosingAsync();
                    await AwaitCleanupAsync();
                    await SnapshotAsync("result", await _launch.WaitAsync(_deadline));
                    return;
                }
                else if (_scenario == "startup-close")
                {
                    await PrepareAsync();
                    await AwaitCleanupAsync();
                    await SnapshotAsync("result", await _launch.WaitAsync(_deadline));
                    return;
                }
                else if (_scenario == "startup-cancel")
                {
                    await launchCancellation.CancelAsync();
                }
                else
                {
                    Touch("reject-comet");
                    await WaitForFileAsync("game.json");
                    await EndGameAsync();
                }
                await SnapshotAsync("result", await _launch.WaitAsync(_deadline));
                break;
            case "early-preparation":
            case "late-readiness":
                await _comet.StartEntered.Task.WaitAsync(_deadline);
                await SnapshotAsync("starting");
                // The blocked start cannot complete. Only final close may cancel it.
                await AwaitCleanupAsync();
                _comet.ReleaseStart.TrySetResult();
                await SnapshotAsync("result", await _launch.WaitAsync(_deadline));
                return;
            default:
                await WaitForFileAsync("game.json");
                await SnapshotAsync("active");
                await RunActiveScenarioAsync();
                return;
        }
        await AwaitCleanupAsync();
    }

    private async Task RunActiveScenarioAsync()
    {
        switch (_scenario)
        {
            case "normal":
            case "foreign-port":
                await EndGameAsync();
                if (_scenario == "normal")
                    await FinishNaturalCometAsync();
                await SnapshotAsync("result", await _launch);
                break;
            case "pending-close":
            case "pending-lifetime":
                await EndGameAsync();
                await _comet.CompletionEntered.Task.WaitAsync(_deadline);
                await SnapshotAsync("pending", await _launch);
                if (_scenario == "pending-lifetime")
                {
                    await LifetimeCleanupAsync();
                    return;
                }
                await PrepareAsync();
                break;
            case "active-close":
            case "failed-save-exit":
                await PrepareAsync(expectFailure: _scenario == "failed-save-exit");
                break;
            case "active-lifetime":
                await LifetimeCleanupAsync();
                return;
            case "resume-active":
            case "resume-deferred":
                await PrepareAsync(expectFailure: true);
                if (_scenario == "resume-deferred")
                {
                    await EndGameAsync();
                    await SnapshotAsync("frozen", await _launch);
                }
                await ResumeAsync();
                if (_scenario == "resume-active")
                {
                    await EndGameAsync();
                    await FinishNaturalCometAsync();
                }
                await SnapshotAsync("result", await _launch);
                break;
            case "end-in-grace":
                var preparation = PrepareAsync();
                await WaitUntilAsync(() => _launcher.IsShuttingDown);
                await EndGameAsync();
                await preparation;
                await SnapshotAsync("result", await _launch);
                break;
            case "transition":
            case "late-pending":
                Touch("release-game");
                await _comet.CompletionEntered.Task.WaitAsync(_deadline);
                await SnapshotAsync("transition-paused");
                if (_scenario == "transition")
                {
                    var prepare = PrepareAsync();
                    await WaitUntilAsync(() => _launcher.IsShuttingDown);
                    _comet.ReleaseCompletion.Set();
                    await prepare;
                }
                else
                {
                    await AwaitCleanupAsync();
                    _comet.ReleaseCompletion.Set();
                    await _comet.Released.Task.WaitAsync(_deadline);
                    await SnapshotAsync("result", await _launch.WaitAsync(_deadline));
                    return;
                }
                await SnapshotAsync("result", await _launch.WaitAsync(_deadline));
                break;
            case "concurrent-release":
            case "cleanup-timeout":
                var first = AwaitCleanupAsync("first-cleanup");
                await _comet.DisposeEntered.Task.WaitAsync(_deadline);
                if (_scenario == "concurrent-release")
                {
                    var second = AwaitCleanupAsync("second-cleanup");
                    if (first.IsCompleted || second.IsCompleted)
                        throw new InvalidOperationException("A cleanup caller returned while the release was blocked.");
                    _comet.ReleaseDispose.TrySetResult();
                    await Task.WhenAll(first, second).WaitAsync(_deadline);
                }
                else
                {
                    await first.WaitAsync(_deadline);
                    _comet.ReleaseDispose.TrySetResult();
                    await _comet.Released.Task.WaitAsync(_deadline);
                }
                await SnapshotAsync("release-complete");
                return;
            default:
                throw new InvalidOperationException(_scenario);
        }
        await AwaitCleanupAsync();
    }

    private async Task WaitUntilAsync(Func<bool> condition)
    {
        while (!condition())
            await Task.Delay(15, _deadline);
    }

    private Task WaitForFileAsync(string name) => WaitUntilAsync(() => File.Exists(Path.Combine(_profile, name)));
    private void Touch(string name) => File.WriteAllText(Path.Combine(_profile, name), "");

    private async Task CompleteReadinessWhileClosingAsync()
    {
        Touch("ready-comet");
        await WaitUntilAsync(() => _launch.IsCompleted ||
            GetField<TaskCompletionSource?>(_launcher, "_resumePreparedCometLaunch") != null);
        if (_launch.IsCompleted)
            throw new InvalidOperationException("The prepared launch discarded Comet before the close decision.");
        await SnapshotAsync("ready-during-close");
    }

    private async Task EndGameAsync()
    {
        Touch("release-game");
        await _launch.WaitAsync(_deadline);
    }

    private async Task FinishNaturalCometAsync()
    {
        await _comet.CompletionEntered.Task.WaitAsync(_deadline);
        await SnapshotAsync("pending", await _launch);
        Touch("release-comet");
        await _comet.Released.Task.WaitAsync(_deadline);
    }

    private async Task PrepareAsync(bool expectFailure = false)
    {
        var clock = Stopwatch.StartNew();
        var failed = false;
        try { await Dispatcher.UIThread.InvokeAsync(_desktop.PrepareAndFlushForCloseAsync); }
        catch (IOException) { failed = true; }
        if (expectFailure != failed)
            throw new InvalidOperationException("Unexpected persistence outcome.");
        await SnapshotAsync("prepared", milliseconds: clock.Elapsed.TotalMilliseconds, saveFailed: failed);
    }

    private async Task ResumeAsync()
    {
        Directory.Delete(Path.Combine(_profile, "retromind_tree.tmp"));
        await Dispatcher.UIThread.InvokeAsync(_desktop.ResumeAfterCancelledClose);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await SnapshotAsync("resumed");
    }

    private async Task AwaitCleanupAsync(string name = "cleanup")
    {
        var clock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(_desktop.CleanupAsync);
        await SnapshotAsync(name, milliseconds: clock.Elapsed.TotalMilliseconds);
    }

    private async Task LifetimeCleanupAsync()
    {
        var clock = Stopwatch.StartNew();
        await Dispatcher.UIThread.InvokeAsync(_desktop.Cleanup);
        await SnapshotAsync("cleanup", milliseconds: clock.Elapsed.TotalMilliseconds);
    }

    private async Task SnapshotAsync(string name, LaunchResult? result = null, double? milliseconds = null,
        bool saveFailed = false)
    {
        var statistics = await Dispatcher.UIThread.InvokeAsync(() => (
            _item.PlayCount, _item.TotalPlayTime, LastPlayed: _item.LastPlayed.HasValue, Events: _statisticsEvents));
        var observation = new CometProbeObservation(name, milliseconds, saveFailed,
            CometProbeProgram.IsAlive(_profile, "game"), CometProbeProgram.IsAlive(_profile, "comet"),
            _comet.Completions, _comet.Disposals, _comet.Released.Task.IsCompleted, _comet.StartFailure,
            _launcher.IsShuttingDown, result?.Outcome, result?.WasSessionTracked, statistics.PlayCount,
            statistics.TotalPlayTime.TotalSeconds, statistics.LastPlayed, statistics.Events,
            _playtime.Requests.Count, _playtime.Syncs, _errors.Codes.ToArray());
        Console.WriteLine(JsonSerializer.Serialize(observation));
    }

    private static T GetField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    internal sealed class OfflineHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = request.RequestUri?.AbsolutePath switch
            {
                "/token" => """{"access_token":"synthetic-access","refresh_token":"synthetic-refresh","user_id":"123","expires_in":3600}""",
                "/userData.json" => """{"userId":"123","username":"Probe"}""",
                _ => throw new InvalidOperationException("Unexpected offline HTTP path.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class ProbeErrors : IErrorService
    {
        internal ConcurrentQueue<string> Codes { get; } = new();
        public void Report(ErrorReport error, Func<Task>? notifyUser = null) => Codes.Enqueue(error.Code);
    }

    private sealed class OfflinePlaytime : IGogPlaytimeApiClient
    {
        public Task PostSessionAsync(string gameId, string userId, string accessToken, long sessionDate,
            int timeMinutes, CancellationToken ct = default) =>
            throw new InvalidOperationException("The short probe session must not reach the GOG API.");
    }

    private sealed class ProbePlaytime(IGogPlaytimeSyncService inner) : IGogPlaytimeSyncService
    {
        internal ConcurrentQueue<TimeSpan> Requests { get; } = new();
        internal int Syncs;
        public Task EnqueueSessionAsync(MediaItem item, DateTimeOffset startedAtUtc, TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(duration);
            return inner.EnqueueSessionAsync(item, startedAtUtc, duration, cancellationToken);
        }
        public void RequestPendingSync() { Interlocked.Increment(ref Syncs); inner.RequestPendingSync(); }
        public Task TrySyncPendingAsync(CancellationToken ct = default) => inner.TrySyncPendingAsync(ct);
    }

    private sealed class ProbeComet(IGogCometSessionService inner, string scenario) : IGogCometSessionService
    {
        internal int Completions;
        internal int Disposals;
        internal string? StartFailure;
        internal TaskCompletionSource StartEntered { get; } = NewGate();
        internal TaskCompletionSource ReleaseStart { get; } = NewGate();
        internal TaskCompletionSource CompletionEntered { get; } = NewGate();
        internal ManualResetEventSlim ReleaseCompletion { get; } = new();
        internal TaskCompletionSource DisposeEntered { get; } = NewGate();
        internal TaskCompletionSource ReleaseDispose { get; } = NewGate();
        internal TaskCompletionSource Released { get; } = NewGate();

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool BlocksCompletion => scenario is "transition" or "late-pending";
        private bool BlocksDisposal => scenario is "concurrent-release" or "cleanup-timeout";

        public async Task<IGogCometGameSession?> TryStartAsync(MediaItem item, Action<CometProcessLifetime> startProcess,
            CancellationToken ct = default)
        {
            try
            {
                if (scenario == "early-preparation")
                    await HoldStartAsync();
                var session = await inner.TryStartAsync(item, startProcess, ct);
                if (scenario == "late-readiness")
                    await HoldStartAsync();
                return session == null ? null : new Session(this, session);
            }
            catch (Exception ex)
            {
                StartFailure = ex.GetType().Name;
                throw;
            }
        }

        private async Task HoldStartAsync()
        {
            StartEntered.TrySetResult();
            await ReleaseStart.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }

        private sealed class Session(ProbeComet parent, IGogCometGameSession inner) : IGogCometGameSession
        {
            public async Task CompleteAsync(CancellationToken ct = default)
            {
                Interlocked.Increment(ref parent.Completions);
                parent.CompletionEntered.TrySetResult();
                if (parent.BlocksCompletion && !parent.ReleaseCompletion.Wait(TimeSpan.FromSeconds(12)))
                    throw new TimeoutException("The completion probe was not released.");
                await inner.CompleteAsync(ct);
                parent.Released.TrySetResult();
            }

            public async ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref parent.Disposals);
                parent.DisposeEntered.TrySetResult();
                if (parent.BlocksDisposal)
                    await parent.ReleaseDispose.Task.WaitAsync(TimeSpan.FromSeconds(12));
                await inner.DisposeAsync();
                parent.Released.TrySetResult();
            }
        }
    }
}

internal sealed record CometProbeObservation(string Name, double? Milliseconds, bool SaveFailed, bool GameAlive,
    bool CometAlive, int Completes, int Disposes, bool Released, string? StartFailure, bool Closing,
    LaunchOutcome? Outcome, bool? Tracked, int Plays, double PlaySeconds, bool LastPlayed, int StatisticEvents,
    int PlaytimeRequests, int SyncRequests, string[] Errors);
