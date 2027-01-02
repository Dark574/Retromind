using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.SteamAchievements;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Gog.Playtime;

using Retromind.Services.Stores.Itch;

namespace Retromind.Services;

/// <summary>
/// Executes media items (native, emulator-based, or command/url).
/// Also tracks playtime and can configure Wine prefixes for non-native launches on Linux.
/// </summary>
public sealed class LauncherService
{
    private readonly string _libraryRootPath;
    private readonly AppSettings _settings;
    private readonly LaunchLogService _launchLogService;
    private readonly LaunchPlaylistService _launchPlaylistService;
    private readonly LaunchEnvironmentService _launchEnvironmentService;
    private readonly WinePrefixService _winePrefixService;
    private readonly LaunchProcessService _launchProcessService;
    private readonly Func<string, bool, IDisposable>? _beginGameplaySession;
    private readonly ProtonPrefixRelocationService _protonPrefixRelocationService;
    private readonly SteamProcessTrackingService _steamProcessTrackingService;
    private readonly IGogCometSessionService? _gogCometSessionService;
    private readonly IGogPlaytimeSyncService? _gogPlaytimeSyncService;
    private readonly GogCometLaunches _gogCometLaunches;
    private readonly object _gogLaunchCompletionLock = new();
    private readonly HashSet<TaskCompletionSource> _activeGogLaunchCompletions = [];
    private readonly IErrorService? _errorService;
    private int _shutdownRequested;
    private readonly object _launchLifecycleLock = new();
    private int _shutdownGeneration;
    private bool _shutdownFinal;
    private TaskCompletionSource? _resumePreparedCometLaunch;
    private readonly List<(MediaItem Item, DateTime CompletedAt, TimeSpan PlayTime)> _deferredStatistics = [];
    private bool _statisticsFrozen;
    private bool _statisticsStopped;

    internal bool IsShuttingDown => Volatile.Read(ref _shutdownRequested) != 0;
    internal event Action<MediaItem>? StatisticsUpdated;

    public LauncherService(
        string libraryRootPath,
        AppSettings settings,
        LaunchLogService launchLogService,
        LaunchPlaylistService? launchPlaylistService = null,
        LaunchEnvironmentService? launchEnvironmentService = null,
        WinePrefixService? winePrefixService = null,
        LaunchProcessService? launchProcessService = null,
        ProtonPrefixRelocationService? protonPrefixRelocationService = null,
        SteamProcessTrackingService? steamProcessTrackingService = null,
        IErrorService? errorService = null)
        : this(
            libraryRootPath,
            settings,
            launchLogService,
            launchPlaylistService ?? new LaunchPlaylistService(libraryRootPath,
                new ErrorService(Path.Combine(AppPaths.DataRoot, "Logs", "Exceptions"))),
            launchEnvironmentService ?? new LaunchEnvironmentService(),
            winePrefixService ?? new WinePrefixService(libraryRootPath, settings),
            launchProcessService ?? new LaunchProcessService(),
            protonPrefixRelocationService ?? new ProtonPrefixRelocationService(libraryRootPath, settings),
            steamProcessTrackingService ?? new SteamProcessTrackingService(),
            gogCometSessionService: null,
            gogPlaytimeSyncService: null,
            errorService: errorService)
    {
    }

    internal LauncherService(
        string libraryRootPath,
        AppSettings settings,
        LaunchLogService launchLogService,
        LaunchPlaylistService launchPlaylistService,
        LaunchEnvironmentService launchEnvironmentService,
        WinePrefixService winePrefixService,
        LaunchProcessService launchProcessService,
        ProtonPrefixRelocationService protonPrefixRelocationService,
        SteamProcessTrackingService steamProcessTrackingService,
        IGogCometSessionService? gogCometSessionService,
        IGogPlaytimeSyncService? gogPlaytimeSyncService,
        IErrorService? errorService = null,
        Func<bool, IDisposable>? beginGameplaySession = null,
        Func<string, bool, IDisposable>? beginItemGameplaySession = null)
    {
        _libraryRootPath = libraryRootPath ?? throw new ArgumentNullException(nameof(libraryRootPath));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _launchLogService = launchLogService ?? throw new ArgumentNullException(nameof(launchLogService));
        _launchPlaylistService = launchPlaylistService ?? throw new ArgumentNullException(nameof(launchPlaylistService));
        _launchEnvironmentService = launchEnvironmentService ?? throw new ArgumentNullException(nameof(launchEnvironmentService));
        _winePrefixService = winePrefixService ?? throw new ArgumentNullException(nameof(winePrefixService));
        _launchProcessService = launchProcessService ?? throw new ArgumentNullException(nameof(launchProcessService));
        _protonPrefixRelocationService = protonPrefixRelocationService ??
                                         throw new ArgumentNullException(nameof(protonPrefixRelocationService));
        _steamProcessTrackingService = steamProcessTrackingService ??
                                       throw new ArgumentNullException(nameof(steamProcessTrackingService));
        _gogCometSessionService = gogCometSessionService;
        _gogPlaytimeSyncService = gogPlaytimeSyncService;
        _errorService = errorService;
        _beginGameplaySession = beginItemGameplaySession ?? (beginGameplaySession == null ? null : (_, selected) => beginGameplaySession(selected));
        _gogCometLaunches = new GogCometLaunches(errorService);
    }

    internal Task<LaunchSessionStopRequestResult> RequestActiveSessionStopAsync(
        CancellationToken cancellationToken = default) =>
        _launchProcessService.RequestActiveSessionStopAsync(cancellationToken);

    public async Task<LaunchResult> LaunchAsync(
        MediaItem item,
        EmulatorConfig? inheritedConfig = null,
        List<string>? nodePath = null,
        IReadOnlyList<LaunchWrapper>? nativeWrappers = null,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        IReadOnlyList<string>? additionalLaunchArguments = null,
        bool usePlaylistForMultiDisc = false,
        bool recordStatistics = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsShuttingDown)
            return LaunchResult.Failed("Retromind is closing.");
        if (ParentalControlHelper.IsPlaybackBlocked(_settings, item))
            return ParentalBlockResult();
        if (ItchBrowserLaunch.IsExpected(item))
            return await ItchBrowserLaunch.OpenAsync(item, AppPaths.DataRoot, SystemFileManagerLauncher.OpenLinuxPathAsync,
                cancellationToken).ConfigureAwait(false);

        TaskCompletionSource? launchCompletion = null;
        if (_settings.EnableGogGalaxyIntegration && GogCometSessionService.IsEligible(item))
        {
            launchCompletion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gogLaunchCompletionLock)
                _activeGogLaunchCompletions.Add(launchCompletion);
        }

        try
        {
            return await LaunchCoreAsync(
                    item,
                    inheritedConfig,
                    nodePath,
                    nativeWrappers,
                    environmentOverrides,
                    additionalLaunchArguments,
                    usePlaylistForMultiDisc,
                    recordStatistics,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (launchCompletion != null)
            {
                launchCompletion.TrySetResult();
                lock (_gogLaunchCompletionLock)
                    _activeGogLaunchCompletions.Remove(launchCompletion);
            }
        }
    }

    private async Task<LaunchResult> LaunchCoreAsync(
        MediaItem item,
        EmulatorConfig? inheritedConfig,
        List<string>? nodePath,
        IReadOnlyList<LaunchWrapper>? nativeWrappers,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        IReadOnlyList<string>? additionalLaunchArguments,
        bool usePlaylistForMultiDisc,
        bool recordStatistics,
        CancellationToken cancellationToken)
    {

        var launchLog = new LaunchLogBuilder(
            item,
            inheritedConfig,
            _settings,
            nativeWrappers,
            recordStatistics);
        Process? process = null;
        GogCometLaunches.Launch? gogCometLaunch = null;
        ActiveLaunchSessionRegistration? activeSession = null;
        IDisposable? gameplaySession = null;
        var pauseDownloadsForItem = item.PauseDownloadsWhilePlaying;
        LaunchProcessOutputCapture? outputCapture = null;
        var stopwatch = Stopwatch.StartNew();
        var watchedProcessName = string.IsNullOrWhiteSpace(item.OverrideWatchProcess)
            ? null
            : item.OverrideWatchProcess;
        var isDelegatedCommand = watchedProcessName == null && IsDelegatedCommand(item);
        var ownership = !isDelegatedCommand && OperatingSystem.IsLinux() ? new LaunchProcessOwnership() : null;
        var watchedProcessWasAlreadyRunning = false;
        var steamProcessTrackingSession = isDelegatedCommand &&
                                          SteamAppIdResolver.TryGetAppId(item, out var steamAppId)
            ? _steamProcessTrackingService.Prepare(steamAppId, item.Title)
            : null;
        string? consoleOutput = null;
        var elapsed = TimeSpan.Zero;
        var wasStoppedByUser = false;

        if (watchedProcessName != null)
        {
            try
            {
                watchedProcessWasAlreadyRunning = _launchProcessService.IsProcessRunning(watchedProcessName);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Launcher] Could not inspect watched process before launch: {ex.Message}");
            }
        }

        var shouldStartGogComet = _settings.EnableGogGalaxyIntegration &&
                                  !isDelegatedCommand &&
                                  !watchedProcessWasAlreadyRunning &&
                                  _gogCometSessionService != null &&
                                  GogCometSessionService.IsEligible(item);

        try
        {
            if (shouldStartGogComet)
            {
                try
                {
                    gogCometLaunch = await _gogCometLaunches
                        .TryStartAsync(_gogCometSessionService!, item, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Comet is an optional sidecar. A missing SDK service or a
                    // transient authentication failure must not block the game.
                    Debug.WriteLine($"[Comet] Optional startup failed: {ex.Message}");
                }
            }

            if (ParentalControlHelper.IsPlaybackBlocked(_settings, item))
            {
                await _gogCometLaunches.FinishAsync(gogCometLaunch, graceful: false).ConfigureAwait(false);
                return ParentalBlockResult();
            }

            (ProcessStartInfo startInfo, Action? validateBeforeStart) = item.MediaType == MediaType.Command
                ? (PrepareCommandLaunch(item, environmentOverrides, launchLog), null)
                : PrepareNativeOrEmulatorLaunch(
                    item,
                    inheritedConfig,
                    nodePath,
                    nativeWrappers,
                    usePlaylistForMultiDisc,
                    environmentOverrides,
                    additionalLaunchArguments,
                    launchLog);
            process = await StartLaunchProcessAsync(
                    item, startInfo, validateBeforeStart, ownership, gogCometLaunch != null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await _gogCometLaunches.FinishAsync(gogCometLaunch, graceful: false)
                .ConfigureAwait(false);
            Debug.WriteLine($"[Launcher] Failed to launch: {ex.Message}");
            await WriteLaunchLogAsync("StartFailureLog", nameof(LaunchOutcome.StartFailed), stopwatch.Elapsed,
                    errorMessage: ex.Message)
                .ConfigureAwait(false);
            return LaunchResult.Failed(ex.Message);
        }

        // The OS call has returned. A shell handoff can succeed without returning a process handle.
        var processStartedAt = stopwatch.Elapsed;
        var sessionStartedAtUtc = DateTimeOffset.UtcNow;
        LaunchObservationMode observationMode;
        Task initialLogWriteTask;
        ProcessObservationResult observation = default;
        try
        {
            var ownershipPrepared = true;
            if (process != null && ownership is { IsMarked: true })
            {
                ownershipPrepared = TryAfterStart("AttachRoot", () =>
                {
                    ownership.AttachRoot(process);
                    return true;
                }, fallback: false);
            }

            observationMode = LaunchObservationDecision.Select(watchedProcessName != null, isDelegatedCommand,
                ownershipPrepared, hasProcess: process != null);
            if (observationMode == LaunchObservationMode.Direct && process != null)
            {
                activeSession = TryAfterStart<ActiveLaunchSessionRegistration?>("RegisterStopSession", () =>
                    ownership is { IsMarked: true } || !process.HasExited
                        ? _launchProcessService.BeginDirectSession(process, ownership is { IsMarked: true } ? ownership : null)
                        : null, fallback: null);
            }

            outputCapture = TryAfterStart("StartOutputCapture",
                () => _launchProcessService.StartOutputCapture(process), fallback: null);
            initialLogWriteTask = WriteLaunchLogAsync("InitialLog", "Process started; session still running", stopwatch.Elapsed);
            observation = await ObserveProcessAsync().ConfigureAwait(false);
        }
        finally
        {
            stopwatch.Stop();
            elapsed = stopwatch.Elapsed;

            if (gameplaySession != null)
                TryAfterStart("EndGameplaySession", () =>
                {
                    gameplaySession.Dispose();
                    return true;
                }, fallback: false);

            await _gogCometLaunches.FinishAsync(gogCometLaunch,
                    graceful: observation.Outcome != ProcessObservationOutcome.Cancelled && !IsShuttingDown)
                .ConfigureAwait(false);

            if (activeSession is { } registration)
            {
                wasStoppedByUser = _launchProcessService.WasStopRequested(registration);
                _launchProcessService.EndActiveSession(registration);
            }

            if (outputCapture != null)
            {
                try
                {
                    if (process is { HasExited: true })
                    {
                        await outputCapture.WaitForCompletionAsync(TimeSpan.FromMilliseconds(250))
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Launcher] Could not finish reading process output: {ex.Message}");
                }
            }

            consoleOutput = outputCapture?.GetOutput();
            outputCapture?.Dispose();
            process?.Dispose();
        }

        var completion = LaunchCompletionDecision.Evaluate(
            observation,
            elapsed,
            processStartedAt,
            isDelegatedCommand,
            tracksByName: observationMode == LaunchObservationMode.ProcessName,
            wasStoppedByUser,
            recordStatistics,
            consoleOutput);
        if (completion.LocalPlayTime is { } localPlayTime)
        {
            try
            {
                await PublishStatisticsAsync(item, localPlayTime).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportSessionWarning(
                    "Launcher.StatisticsUpdateFailed",
                    "The game started, but its launch statistics could not be updated.",
                    item.Id,
                    completion.Result.WasSessionTracked ? "UpdateTrackedSession" : "RecordLaunch",
                    ex);
            }
        }

        if (completion.GogPlaytime is { } gogPlaytime)
            await TryReportGogPlaytimeSessionAsync(item, sessionStartedAtUtc, gogPlaytime).ConfigureAwait(false);

        await initialLogWriteTask.ConfigureAwait(false);
        await WriteLaunchLogAsync("FinalLog", completion.LogOutcome, elapsed, observation.Exit?.Code, consoleOutput: consoleOutput)
            .ConfigureAwait(false);
        return completion.Result;

        async Task WriteLaunchLogAsync(string phase, string outcome, TimeSpan runtime, int? exitCode = null,
            string? errorMessage = null, string? consoleOutput = null)
        {
            try
            {
                await _launchLogService.TryWriteAsync(item.Id,
                        launchLog.Build(outcome, runtime, exitCode, errorMessage, consoleOutput))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportSessionWarning("Launcher.LaunchLogFailed", "The launch log could not be written.", item.Id, phase, ex);
            }
        }

        T TryAfterStart<T>(string phase, Func<T> prepare, T fallback)
        {
            try
            {
                return prepare();
            }
            catch (Exception ex)
            {
                ReportSessionWarning("Launcher.PostStartPreparationFailed",
                    "A follow-up step failed after the process started.", item.Id, phase, ex);
                return fallback;
            }
        }

        async Task<ProcessObservationResult> ObserveProcessAsync()
        {
            var trackingMode = "Unknown";
            var trackingPhase = "Unknown";
            ObservedProcessExit? observedExit = null;
            try
            {
                if (observationMode == LaunchObservationMode.ProcessName && watchedProcessName is { } name)
                {
                    trackingMode = "ProcessName";
                    trackingPhase = "WatchProcessByName";
                    var watchOutcome = await _launchProcessService.WatchProcessByNameAsync(
                            name,
                            watchedProcessWasAlreadyRunning,
                            cancellationToken,
                            onProcessesDetected: _ =>
                            {
                                ConfirmGameplaySession();
                                if (ownership != null)
                                    activeSession ??= _launchProcessService.BeginOwnedWatchedSession(name, ownership);
                            },
                            ownership: ownership is { IsMarked: true } ? ownership : null)
                        .ConfigureAwait(false);
                    return watchOutcome switch
                    {
                        ProcessWatchOutcome.Tracked => new(ProcessObservationOutcome.ObservedEnd),
                        ProcessWatchOutcome.NotFound => new(ProcessObservationOutcome.ExpectedProcessNotFound,
                            MissingWatchedProcessName: name),
                        _ => new(ProcessObservationOutcome.Unattributed)
                    };
                }

                if (process is not { } startedProcess)
                    return new(observationMode == LaunchObservationMode.Handoff
                        ? ProcessObservationOutcome.Handoff : ProcessObservationOutcome.Unattributed);

                if (observationMode == LaunchObservationMode.Handoff)
                {
                    trackingMode = steamProcessTrackingSession != null ? "SteamAppId" : "DelegatedCommand";
                    trackingPhase = "ObserveHandoff";
                    // A handoff's exit code is diagnostic. Only Steam's game tracking can establish a game end here.
                    if (await _launchProcessService.WaitForDelegatedCommandAsync(startedProcess, cancellationToken)
                            .ConfigureAwait(false))
                        observedExit = new(startedProcess.ExitCode, ObservedExitSource.Handoff);

                    if (!LaunchObservationDecision.ShouldTrackSteam(steamProcessTrackingSession, observedExit))
                        return new(ProcessObservationOutcome.Handoff, Exit: observedExit);

                    trackingPhase = "TrackSteamAppId";
                    var trackingResult = await _steamProcessTrackingService.TrackAsync(
                            steamProcessTrackingSession,
                            onGameProcessesDetected: identities =>
                            {
                                if (identities.Count > 0)
                                    ConfirmGameplaySession();
                                if (activeSession is { } registration)
                                    _launchProcessService.UpdateObservedSession(registration, identities);
                                else
                                    activeSession = _launchProcessService.BeginObservedSession(identities);
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    return trackingResult.WasTracked
                        ? new(ProcessObservationOutcome.ObservedEnd, trackingResult.Duration, observedExit)
                        : new(ProcessObservationOutcome.Unattributed, Exit: observedExit);
                }

                trackingMode = "DirectProcess";
                trackingPhase = "WaitForExit";
                if (_beginGameplaySession != null && observationMode == LaunchObservationMode.Direct && !startedProcess.HasExited)
                    ConfirmGameplaySession();
                await _launchProcessService.WaitForProcessExitAsync(startedProcess, cancellationToken).ConfigureAwait(false);
                observedExit = new(startedProcess.ExitCode, ObservedExitSource.DirectRoot);
                if (observationMode == LaunchObservationMode.RootOnly)
                {
                    // The root handle is still usable, but attribution, stop targets and a game end are unproven.
                    return new(ProcessObservationOutcome.Failed, Exit: observedExit);
                }

                var end = stopwatch.Elapsed;
                if (ownership != null)
                {
                    trackingPhase = "ObserveSuccessor";
                    var successor = await _launchProcessService.WaitForSuccessorsAsync(ownership, stopwatch, cancellationToken,
                            _beginGameplaySession == null ? null : ConfirmGameplaySession)
                        .ConfigureAwait(false);
                    if (successor is { } finalObservation)
                    {
                        end = finalObservation;
                        observedExit = null;
                    }
                }

                return new(ProcessObservationOutcome.ObservedEnd, end - processStartedAt, observedExit);
            }
            catch (OperationCanceledException)
            {
                return new(ProcessObservationOutcome.Cancelled, Exit: observedExit);
            }
            catch (Exception ex)
            {
                ReportSessionWarning(
                    "Launcher.SessionTrackingFailed",
                    "The game started, but its session could not be tracked reliably.",
                    item.Id,
                    trackingPhase,
                    ex,
                    trackingMode);
                return new(ProcessObservationOutcome.Failed, Exit: observedExit);
            }
        }

        void ConfirmGameplaySession()
        {
            if (gameplaySession == null && _beginGameplaySession is { } begin &&
                !cancellationToken.IsCancellationRequested && !IsShuttingDown)
                gameplaySession = TryAfterStart<IDisposable?>("BeginGameplaySession",
                    () => begin(item.Id, pauseDownloadsForItem), fallback: null);
        }
    }

    private static LaunchResult ParentalBlockResult() => LaunchResult.Failed(
        Strings.ResourceManager.GetString("Launch.ParentalBlocked", Strings.Culture) ??
        "Parental control blocks this game from starting.");

    private void ReportSessionWarning(
        string code, string message, string itemId, string phase,
        Exception exception, string? trackingMode = null)
    {
        var context = new Dictionary<string, string>
        {
            ["ItemId"] = itemId,
            ["Phase"] = phase,
            ["ExceptionType"] = exception.GetType().Name
        };

        if (trackingMode is not null)
            context["TrackingMode"] = trackingMode;

        try
        {
            _errorService?.Report(new ErrorReport(
                code, ErrorSeverity.Warning, nameof(LauncherService), message,
                Context: context));
        }
        catch
        {
            // dont change the result when trying to log
        }
    }

    internal async Task TryReportGogPlaytimeSessionAsync(
        MediaItem item,
        DateTimeOffset startedAtUtc,
        TimeSpan duration)
    {
        if (!_settings.EnableGogGalaxyIntegration || _gogPlaytimeSyncService == null)
            return;

        try
        {
            await _gogPlaytimeSyncService
                .EnqueueSessionAsync(item, startedAtUtc, duration)
                .ConfigureAwait(false);
            _gogPlaytimeSyncService.RequestPendingSync();
        }
        catch (Exception ex)
        {
            // Queueing remote playtime is best effort and must never change the launch outcome.
            Debug.WriteLine($"[GOG] Playtime session could not be queued: {ex.Message}");
        }
    }

    internal Task StopPendingGogCometCompletionAsync() => _gogCometLaunches.StopPendingAsync(TimeSpan.Zero);

    internal async Task PrepareForShutdownAsync(TimeSpan gracePeriod)
    {
        if (gracePeriod < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(gracePeriod));

        BeginShutdown();
        var stopwatch = Stopwatch.StartNew();
        Task[] activeLaunchCompletions;
        lock (_gogLaunchCompletionLock)
        {
            activeLaunchCompletions = _activeGogLaunchCompletions
                .Select(completion => completion.Task)
                .ToArray();
        }

        if (activeLaunchCompletions.Length > 0)
        {
            try
            {
                await Task.WhenAll(activeLaunchCompletions)
                    .WaitAsync(gracePeriod)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The game may still be running, or local post-launch work may
                // be unusually slow. Keep application shutdown bounded.
            }
        }

        var remainingGracePeriod = gracePeriod - stopwatch.Elapsed;
        if (remainingGracePeriod < TimeSpan.Zero)
            remainingGracePeriod = TimeSpan.Zero;

        await _gogCometLaunches.StopPendingAsync(remainingGracePeriod).ConfigureAwait(false);
        lock (_launchLifecycleLock)
            _statisticsFrozen = true;
    }

    internal Task FinishCometShutdownAsync()
    {
        BeginFinalShutdown();
        return _gogCometLaunches.FinishShutdownAsync(GogCometLaunches.ReleaseBudget);
    }

    internal void StopCometForLifetimeExit()
    {
        BeginFinalShutdown();
        _gogCometLaunches.StopForLifetimeExit();
    }

    internal void CompleteStatisticsShutdown()
    {
        BeginShutdown();
        lock (_launchLifecycleLock)
        {
            _statisticsStopped = true;
            _deferredStatistics.Clear();
        }
    }

    internal void BeginShutdown()
    {
        lock (_launchLifecycleLock)
        {
            if (IsShuttingDown)
                return;
            _shutdownGeneration++;
            Volatile.Write(ref _shutdownRequested, 1);
        }
    }

    private void BeginFinalShutdown()
    {
        lock (_launchLifecycleLock)
        {
            _shutdownFinal = true;
            Volatile.Write(ref _shutdownRequested, 1);
            _resumePreparedCometLaunch?.TrySetResult();
            _resumePreparedCometLaunch = null;
        }
    }

    internal void ResumeAfterCancelledShutdown() =>
        UiThreadHelper.Post(() =>
        {
            lock (_launchLifecycleLock)
            {
                if (_statisticsStopped || _shutdownFinal)
                    return;
                _statisticsFrozen = false;
                Volatile.Write(ref _shutdownRequested, 0);
                _resumePreparedCometLaunch?.TrySetResult();
                _resumePreparedCometLaunch = null;
                foreach (var (item, completedAt, playTime) in _deferredStatistics)
                    UpdateStats(item, completedAt, playTime);
                _deferredStatistics.Clear();
            }
        });

    private async Task<Process?> StartLaunchProcessAsync(MediaItem item, ProcessStartInfo startInfo, Action? validateBeforeStart,
        LaunchProcessOwnership? ownership, bool hasPreparedComet, CancellationToken cancellationToken)
    {
        var waitedForClose = false;
        int? validatedGeneration = null;
        while (true)
        {
            Task? closeDecision = null;
            int currentGeneration;
            lock (_launchLifecycleLock)
            {
                currentGeneration = _shutdownGeneration;
                if (hasPreparedComet)
                    cancellationToken.ThrowIfCancellationRequested();
                if (!IsShuttingDown)
                {
                    if (waitedForClose && ParentalControlHelper.IsPlaybackBlocked(_settings, item))
                        throw new InvalidOperationException(ParentalBlockResult().ErrorMessage);
                    if (validateBeforeStart == null || validatedGeneration == currentGeneration)
                        return _launchProcessService.Start(startInfo, ownership);
                }
                else
                {
                    if (_shutdownFinal || !hasPreparedComet)
                        throw new OperationCanceledException("Retromind is closing.");

                    // This earlier GOG launch can resume, but the OS start stays blocked until the close decision.
                    _resumePreparedCometLaunch ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    closeDecision = _resumePreparedCometLaunch.Task;
                }
            }

            if (closeDecision != null)
            {
                await closeDecision.WaitAsync(cancellationToken).ConfigureAwait(false);
                waitedForClose = true;
                continue;
            }

            // Reinspect outside the lifecycle lock. A close cycle invalidates the result even if it already resumed.
            validateBeforeStart!.Invoke();
            validatedGeneration = currentGeneration;
        }
    }

    private ProcessStartInfo PrepareCommandLaunch(
        MediaItem item,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        LaunchLogBuilder launchLog)
    {
        var (startInfo, target) = PrepareCommandStartInfo(item, environmentOverrides, _launchEnvironmentService);
        launchLog.CaptureProcessStart(startInfo, target, environmentOverrides);
        return startInfo;
    }

    internal static (ProcessStartInfo StartInfo, string Target) PrepareCommandStartInfo(MediaItem item,
        IReadOnlyDictionary<string, string>? environmentOverrides, LaunchEnvironmentService environmentService)
    {
        // Command media: can be either
        // A) a URL/protocol (steam://, heroic://, https://, …) -> open via xdg-open on Linux
        // B) an executable command with arguments
        var target = item.GetPrimaryLaunchPath();

        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("The command has no launch target.");

        // Linux-first: prefer xdg-open for URI/protocol
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && LooksLikeUriOrProtocol(target))
        {
            var psi = new ProcessStartInfo
            {
                FileName = "xdg-open",
                UseShellExecute = false
            };

            // xdg-open expects the URI as a single argument
            psi.ArgumentList.Add(target);
            environmentService.PrepareHostCommand(psi, environmentOverrides);
            return (psi, target);
        }

        // Otherwise treat as executable command
        var hasEnvOverrides = environmentOverrides is { Count: > 0 };
        var forceDirectExec = hasEnvOverrides || environmentService.IsRunningInsideAppImageRuntime;
        var startInfo = new ProcessStartInfo
        {
            FileName = target,
            Arguments = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                ? BuildLinuxCommandArguments(item, target)
                : item.LauncherArgs ?? string.Empty,
            // In AppImage mode we force direct exec so runtime env sanitization can always apply.
            UseShellExecute = !forceDirectExec
        };
        startInfo.WorkingDirectory = ResolveWorkingDirectory(item.WorkingDirectory, target, launchFilePath: null);
        environmentService.PrepareCommand(startInfo, environmentOverrides);
        return (startInfo, target);
    }

    internal static string BuildLinuxCommandArguments(MediaItem item, string target)
    {
        ArgumentNullException.ThrowIfNull(item);

        var arguments = item.LauncherArgs ?? string.Empty;
        if (!IsSteamCommandToken(target) ||
            !SteamAppIdResolver.TryGetAppId(item, out _) ||
            HasCommandLineArgument(arguments, "-silent"))
        {
            return arguments;
        }

        return string.IsNullOrWhiteSpace(arguments)
            ? "-silent"
            : $"-silent {arguments}";
    }

    internal static bool IsDelegatedCommand(MediaItem item)
    {
        if (ItchBrowserLaunch.IsExpected(item)) return true;
        var target = item.GetPrimaryLaunchPath();
        if (string.IsNullOrWhiteSpace(target))
            return false;

        if (LooksLikeUriOrProtocol(target) || IsStoreCommandToken(target))
            return true;

        var executable = Path.GetFileName(target.Trim('"', '\''));
        if (string.Equals(executable, "xdg-open", StringComparison.OrdinalIgnoreCase))
            return LooksLikeUriOrProtocol(item.LauncherArgs ?? string.Empty);

        if (!string.Equals(executable, "env", StringComparison.OrdinalIgnoreCase))
            return false;

        var commandToken = TryGetFirstExecutableTokenFromEnvArgs(item.LauncherArgs);
        return !string.IsNullOrWhiteSpace(commandToken) && IsStoreCommandToken(commandToken);
    }

    private (ProcessStartInfo StartInfo, Action ValidateBeforeStart) PrepareNativeOrEmulatorLaunch(
        MediaItem item,
        EmulatorConfig? inheritedConfig,
        List<string>? nodePath,
        IReadOnlyList<LaunchWrapper>? nativeWrappers,
        bool usePlaylistForMultiDisc,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        IReadOnlyList<string>? additionalLaunchArguments,
        LaunchLogBuilder launchLog)
    {
        var launchFilePath = _launchPlaylistService.ResolveLaunchFilePath(
            item,
            nodePath,
            usePlaylistForMultiDisc);
        var (startInfo, prefix) = PrepareNativeOrEmulatorStartInfo(item, inheritedConfig,
            nativeWrappers, launchFilePath, environmentOverrides, _launchEnvironmentService, _winePrefixService,
            out var plan, additionalLaunchArguments);

        launchLog.CaptureProcessStart(startInfo, launchFilePath, environmentOverrides, prefix);
        var configuredRuntime = GetKnownPrefixRuntime(item, inheritedConfig, launchFilePath);
        var knownRuntime = configuredRuntime.HasValue || prefix is { RuntimeUncertain: false };
        ValidateLaunchPrefix(prefix, knownRuntime);
        if (ShouldManagePrefix(item, inheritedConfig) &&
            prefix is { CanRepair: true, Runtime: WinePrefixRuntime.Proton or WinePrefixRuntime.Umu })
        {
            startInfo.Environment.TryGetValue("PROTONPATH", out var protonPath);
            startInfo.Environment.TryGetValue("PATH", out var searchPath);
            var effectiveProtonPath = prefix.Runtime == WinePrefixRuntime.Proton
                ? LaunchExecutablePathHelper.ResolveForDisplay(LaunchExecutablePathHelper.ResolveConfiguredPath(
                    item.LauncherPath ?? inheritedConfig?.Path ?? launchFilePath ?? startInfo.FileName), searchPath).ResolvedPath
                : protonPath;
            var repair = _protonPrefixRelocationService.Repair(item, prefix, effectiveProtonPath, allowRunnerFallback: false);
            if (repair.RepairedLinks > 0)
            {
                Debug.WriteLine(
                    $"[Launcher] Repaired {repair.RepairedLinks} relocated Proton prefix link(s) for '{item.Title}'.");
            }

            if (repair.UnresolvedLinks > 0 || repair.FailedLinks > 0)
            {
                Debug.WriteLine(
                    $"[Launcher] Proton prefix repair incomplete for '{item.Title}': " +
                    $"unresolved={repair.UnresolvedLinks}, failed={repair.FailedLinks}.");
            }
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
            item.MediaType == MediaType.Native &&
            !string.IsNullOrWhiteSpace(launchFilePath))
        {
            LinuxFileSystemHelper.EnsureExecutableBitBestEffort(launchFilePath);
        }

        var diagnosticCommand = LaunchSecretRedactor.RedactArguments(
            LaunchProcessService.BuildCommandDisplay(startInfo));
        Debug.WriteLine($"[Launcher] START: {diagnosticCommand}");
        var hasWrappers = nativeWrappers is { Count: > 0 };
        var wineOverride = HasExplicitPrefixOverride("WINEPREFIX", item, inheritedConfig, environmentOverrides);
        var compatOverride = HasExplicitPrefixOverride("STEAM_COMPAT_DATA_PATH", item, inheritedConfig, environmentOverrides);
        return (startInfo, ValidateBeforeStart);

        void ValidateBeforeStart()
        {
            var wrapper = LaunchWrapperInspection.Inspect(plan, hasWrappers, startInfo.WorkingDirectory);
            var runtime = WinePrefixService.RuntimeForExecutable(wrapper.Executable) ?? configuredRuntime ?? prefix?.Runtime;
            ValidateWrapperInspection(wrapper, runtime);
            if (runtime is { } known && wrapper.ChangesPrefixContext)
            {
                var effective = ObserveWrapperPrefix(startInfo, wrapper, known,
                    secondaryExplicit: known == WinePrefixRuntime.Proton ? wineOverride : compatOverride);
                ValidateWrapperPrefix(effective, known);
                ValidateLaunchPrefix(effective, knownRuntime: true);
            }
            else if (prefix != null)
            {
                var effective = WinePrefixService.ObserveLaunch(
                    startInfo, prefix.Runtime, prefix.FromOverride, prefix.RuntimeUncertain)
                    ?? WinePrefixService.Inspect(prefix.CompatRoot, prefix.WindowsPrefix, prefix.Runtime);
                ValidateLaunchPrefix(effective, knownRuntime);
            }
        }
    }

    internal static (ProcessStartInfo StartInfo, PrefixResolution? Prefix) PrepareNativeOrEmulatorStartInfo(
        MediaItem item, EmulatorConfig? inheritedConfig, IReadOnlyList<LaunchWrapper>? nativeWrappers,
        string? launchFilePath, IReadOnlyDictionary<string, string>? environmentOverrides,
        LaunchEnvironmentService environmentService, WinePrefixService winePrefixService,
        IReadOnlyList<string>? additionalLaunchArguments = null, bool preview = false, bool plannedPlaylist = false) =>
        PrepareNativeOrEmulatorStartInfo(item, inheritedConfig, nativeWrappers, launchFilePath, environmentOverrides,
            environmentService, winePrefixService, out _, additionalLaunchArguments, preview, plannedPlaylist);

    private static (ProcessStartInfo StartInfo, PrefixResolution? Prefix) PrepareNativeOrEmulatorStartInfo(
        MediaItem item, EmulatorConfig? inheritedConfig, IReadOnlyList<LaunchWrapper>? nativeWrappers,
        string? launchFilePath, IReadOnlyDictionary<string, string>? environmentOverrides,
        LaunchEnvironmentService environmentService, WinePrefixService winePrefixService, out LaunchPlan plan,
        IReadOnlyList<string>? additionalLaunchArguments = null, bool preview = false, bool plannedPlaylist = false)
    {
        plan = LaunchPlanBuilder.Build(item, inheritedConfig, nativeWrappers, launchFilePath, additionalLaunchArguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = plan.FileName
        };

        startInfo.WorkingDirectory = ResolveWorkingDirectory(item.WorkingDirectory, plan.FileName, launchFilePath, plannedPlaylist);

        var hasEnvOverrides =
            (environmentOverrides?.Count ?? 0) > 0 ||
            ((environmentOverrides == null) &&
             ((inheritedConfig?.EnvironmentOverrides?.Count ?? 0) > 0 ||
              (item.EnvironmentOverrides?.Count ?? 0) > 0));
        var isAppImageRuntime = environmentService.IsRunningInsideAppImageRuntime;

        // Ensure env vars + wrapper arguments are honored (shell exec can drop env vars).
        var requiresDirectExec = isAppImageRuntime ||
                                 ShouldManagePrefix(item, inheritedConfig) ||
                                 hasEnvOverrides ||
                                 (nativeWrappers is { Count: > 0 }) ||
                                 plan.ArgumentList.Count > 0;

        startInfo.UseShellExecute = !requiresDirectExec && plan.UseShellExecute;

        var prefix = PrepareNativeOrEmulatorPrefix(startInfo, item, inheritedConfig, nativeWrappers, launchFilePath,
            environmentOverrides, environmentService, winePrefixService, scaffold: !preview, plan);
        foreach (var argument in plan.ArgumentList)
            startInfo.ArgumentList.Add(argument);
        return (startInfo, prefix);
    }

    internal static WinePrefixRuntime? GetKnownPrefixRuntime(
        MediaItem item, EmulatorConfig? inheritedConfig, string? launchFilePath) =>
        WinePrefixService.RuntimeForExecutable(item.LauncherPath is { Length: > 0 } itemLauncher
            ? itemLauncher : inheritedConfig?.Path ?? launchFilePath);

    internal static PrefixResolution? PrepareNativeOrEmulatorPrefix(
        ProcessStartInfo startInfo, MediaItem item, EmulatorConfig? inheritedConfig,
        IReadOnlyList<LaunchWrapper>? nativeWrappers, string? launchFilePath,
        IReadOnlyDictionary<string, string>? environmentOverrides, LaunchEnvironmentService environmentService,
        WinePrefixService winePrefixService, bool scaffold, LaunchPlan? launchPlan = null)
    {
        var hasWrappers = nativeWrappers is { Count: > 0 };
        var wrapper = launchPlan is { } plan
            ? LaunchWrapperInspection.Inspect(plan, hasWrappers, startInfo.WorkingDirectory) : null;
        var knownRuntime = WinePrefixService.RuntimeForExecutable(wrapper?.Executable) ??
                           GetKnownPrefixRuntime(item, inheritedConfig, launchFilePath);
        var prefixRuntime = knownRuntime ??
            (IsUmuBased(item, inheritedConfig, nativeWrappers, environmentOverrides) ? WinePrefixRuntime.Umu :
                IsProtonBased(item, inheritedConfig, nativeWrappers, environmentOverrides)
                    ? WinePrefixRuntime.Proton : WinePrefixRuntime.Wine);
        if (scaffold && wrapper != null)
            ValidateWrapperInspection(wrapper, prefixRuntime);

        var shouldApplyPrefix = ShouldManagePrefix(item, inheritedConfig);
        environmentService.PrepareNativeOrEmulator(startInfo, item, inheritedConfig, environmentOverrides);

        var wineOverride = HasExplicitPrefixOverride("WINEPREFIX", item, inheritedConfig, environmentOverrides);
        var compatOverride = HasExplicitPrefixOverride("STEAM_COMPAT_DATA_PATH", item, inheritedConfig, environmentOverrides);
        var runtimeUncertain = !knownRuntime.HasValue ||
            (wrapper == null ? hasWrappers : wrapper.Transparency != LaunchWrapperTransparency.Transparent);
        var changesPrefix = wrapper is { ChangesPrefixContext: true };
        var changesRunner = wrapper is { ChangesRunner: true };
        if (!shouldApplyPrefix && !knownRuntime.HasValue && !wineOverride && !compatOverride && !changesPrefix)
            return null;

        var prefix = winePrefixService.PrepareLaunch(item, startInfo, prefixRuntime, shouldApplyPrefix,
            scaffold: false, wineOverride, compatOverride, runtimeUncertain, allowNewPortableProfile: !runtimeUncertain);
        if (wrapper is { ChangesPrefixContext: true, Transparency: LaunchWrapperTransparency.Transparent })
        {
            prefix = ObserveWrapperPrefix(startInfo, wrapper, prefixRuntime,
                prefixRuntime == WinePrefixRuntime.Proton ? wineOverride : compatOverride, runtimeUncertain);
            if (scaffold)
                ValidateWrapperPrefix(prefix, prefixRuntime);
        }
        if (changesRunner && prefix != null)
            prefix = prefix with { FromOverride = true };
        if (!scaffold)
            return prefix;

        // A blocked layout must reach the launch log for the planned-prefix
        // diagnostic, with the read-only result and without scaffolding.
        if (!runtimeUncertain && !changesPrefix && !changesRunner &&
            GetLaunchPrefixError(prefix, knownRuntime.HasValue) == null)
            return winePrefixService.PrepareLaunch(item, startInfo, prefixRuntime, shouldApplyPrefix,
                scaffold: true, wineOverride, compatOverride, runtimeUncertain);
        return prefix;
    }

    private static bool HasExplicitPrefixOverride(string key, MediaItem item, EmulatorConfig? inheritedConfig,
        IReadOnlyDictionary<string, string>? overrides) => overrides is { Count: > 0 }
        ? ContainsOverride(overrides, key)
        : ContainsOverride(inheritedConfig?.EnvironmentOverrides, key) || ContainsOverride(item.EnvironmentOverrides, key);

    private static bool ContainsOverride(IReadOnlyDictionary<string, string>? variables, string key) =>
        variables?.Keys.Any(candidate => string.Equals(candidate?.Trim(), key, StringComparison.Ordinal)) == true;

    private static string SecondaryPrefixVariable(WinePrefixRuntime runtime) =>
        runtime == WinePrefixRuntime.Proton ? "WINEPREFIX" : "STEAM_COMPAT_DATA_PATH";

    private static PrefixResolution? ObserveWrapperPrefix(ProcessStartInfo startInfo,
        LaunchWrapperInspection wrapper, WinePrefixRuntime runtime, bool secondaryExplicit, bool runtimeUncertain = false)
    {
        var observed = new ProcessStartInfo();
        observed.Environment.Clear();
        if (!wrapper.ClearsEnvironment)
            foreach (var (key, value) in startInfo.Environment)
                observed.Environment[key] = value;
        foreach (var (key, value) in wrapper.EnvironmentChanges)
        {
            if (value == null)
                observed.Environment.Remove(key);
            else
                observed.Environment[key] = value;
        }

        foreach (var key in new[] { "WINEPREFIX", "STEAM_COMPAT_DATA_PATH" })
        {
            if (observed.Environment.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                observed.Environment[key] = runtime == WinePrefixRuntime.Umu && value.StartsWith('~')
                    ? null
                    : WinePrefixService.ResolvePrefixReferencePath(Path.Combine(wrapper.WorkingDirectory, value));
        }

        var prefix = WinePrefixService.ObserveLaunch(observed, runtime, fromOverride: true, runtimeUncertain);
        var secondary = SecondaryPrefixVariable(runtime);
        if (prefix != null && runtime != WinePrefixRuntime.Wine &&
            (secondaryExplicit || wrapper.EnvironmentChanges.ContainsKey(secondary)) &&
            observed.Environment.TryGetValue(secondary, out var secondaryPath))
            prefix = WinePrefixService.CheckForConflictingOverrides(prefix, secondaryPath);
        return prefix;
    }

    private static void ValidateWrapperInspection(LaunchWrapperInspection wrapper, WinePrefixRuntime? runtime)
    {
        if (runtime is WinePrefixRuntime.Proton or WinePrefixRuntime.Umu &&
            wrapper.Transparency != LaunchWrapperTransparency.Transparent)
            throw new InvalidOperationException(WrapperPrefixError());
    }

    private static void ValidateWrapperPrefix(PrefixResolution? prefix, WinePrefixRuntime runtime)
    {
        if (runtime is WinePrefixRuntime.Proton or WinePrefixRuntime.Umu &&
            (prefix == null || prefix.ConflictingOverrides))
            throw new InvalidOperationException(WrapperPrefixError());
    }

    private static string WrapperPrefixError() =>
        Strings.ResourceManager.GetString("Launch.Prefix.WrapperUnclear", Strings.Culture) ??
        "Retromind could not verify which prefix the wrapper will pass to UMU or Proton. Check the wrapper options and prefix paths.";

    private static void ValidateLaunchPrefix(PrefixResolution? prefix, bool knownRuntime)
    {
        if (GetLaunchPrefixError(prefix, knownRuntime) is { } message)
            throw new InvalidOperationException(message);
    }

    private static string? GetLaunchPrefixError(PrefixResolution? prefix, bool knownRuntime)
    {
        if (prefix is { ProfileConflict: true })
            return Strings.ResourceManager.GetString("Launch.Prefix.ProfileConflict", Strings.Culture) ??
                WinePrefixService.PortableProfileConflictMessage;
        if (!knownRuntime || prefix == null)
            return null;
        if (prefix.WouldCreateSecondTree)
            return Strings.ResourceManager.GetString("Launch.Prefix.SecondTreeBlocked", Strings.Culture) ??
                "The selected Proton launch would create a second Windows prefix. Select a compatible prefix or keep its current runner.";
        if (prefix.Runtime == WinePrefixRuntime.Umu && prefix.Layout is PrefixLayout.CustomAlias or PrefixLayout.BrokenAlias)
            return Strings.ResourceManager.GetString("Launch.Prefix.UmuAliasBlocked", Strings.Culture) ??
                "UMU would replace the existing pfx link. Select a compatible prefix before starting the game.";
        return null;
    }

    internal static bool ShouldManagePrefix(MediaItem item, EmulatorConfig? emulator) =>
        !string.IsNullOrWhiteSpace(item.PrefixPath) ||
        item.MediaType == MediaType.Emulator && emulator?.UsesWinePrefix == true;

    private static string ResolveWorkingDirectory(string? overrideDirectory, string fileName, string? launchFilePath,
        bool plannedPlaylist = false)
    {
        var overridePath = ResolveWorkingDirectoryOverride(overrideDirectory);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            if (!Directory.Exists(overridePath))
                Debug.WriteLine($"[Launcher] Working directory not found: {overridePath}");

            return overridePath;
        }

        // Prefer the media file directory if we have one.
        if (!string.IsNullOrWhiteSpace(launchFilePath))
        {
            if (!plannedPlaylist && Directory.Exists(launchFilePath))
                return launchFilePath;

            if (plannedPlaylist || File.Exists(launchFilePath))
                return Path.GetDirectoryName(launchFilePath) ?? string.Empty;
        }

        // Fall back to the launcher/executable directory if it's a real path.
        if (Path.IsPathRooted(fileName))
        {
            if (Directory.Exists(fileName))
                return fileName;

            if (File.Exists(fileName))
                return Path.GetDirectoryName(fileName) ?? string.Empty;
        }

        return string.Empty;
    }

    private static string? ResolveWorkingDirectoryOverride(string? overrideDirectory)
    {
        if (string.IsNullOrWhiteSpace(overrideDirectory))
            return null;

        var trimmed = overrideDirectory.Trim();
        if (Path.IsPathRooted(trimmed))
            return trimmed;

        return AppPaths.ResolveDataPath(trimmed);
    }

    private static bool LooksLikeUriOrProtocol(string value)
    {
        // Cheap heuristics (no heavy Uri parsing needed):
        // - contains "://": http://, https://, steam://, heroic://, …
        // - or "scheme:" (steam:, magnet:, etc.)
        if (value.Contains("://", StringComparison.Ordinal))
            return true;

        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0) return false;

        // Avoid treating "C:\..." (Windows paths) as protocol.
        // (Windows is not the focus, but this keeps behavior sane.)
        if (colon == 1 && char.IsLetter(value[0]))
            return false;

        return true;
    }

    private static bool IsStoreCommandToken(string token)
    {
        var executable = Path.GetFileName(token.Trim('"', '\''));
        return IsSteamCommandToken(executable) ||
               string.Equals(executable, "heroic", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSteamCommandToken(string token)
    {
        var executable = Path.GetFileName(token.Trim('"', '\''));
        return string.Equals(executable, "steam", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCommandLineArgument(string arguments, string expectedArgument) =>
        arguments
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(argument => string.Equals(
                argument.Trim('"', '\''),
                expectedArgument,
                StringComparison.OrdinalIgnoreCase));

    private static string? TryGetFirstExecutableTokenFromEnvArgs(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return null;

        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var skipNext = false;
        foreach (var arg in args)
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (string.Equals(arg, "--", StringComparison.Ordinal))
                continue;

            // Common env options that consume the next token.
            if (arg is "-u" or "--unset" or "-C" or "--chdir" or "-S" or "--split-string")
            {
                skipNext = true;
                continue;
            }

            // Long options with inline value.
            if (arg.StartsWith("--unset=", StringComparison.Ordinal) ||
                arg.StartsWith("--chdir=", StringComparison.Ordinal) ||
                arg.StartsWith("--split-string=", StringComparison.Ordinal))
            {
                continue;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal))
                continue;

            return arg;
        }

        return null;
    }

    private static bool IsProtonBased(
        MediaItem item,
        EmulatorConfig? inheritedConfig,
        IReadOnlyList<LaunchWrapper>? nativeWrappers,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        if (environmentOverrides is { Count: > 0 } && LaunchRuntimeHelper.ContainsProtonHints(environmentOverrides))
            return true;

        if (environmentOverrides == null &&
            (LaunchRuntimeHelper.ContainsProtonHints(inheritedConfig?.EnvironmentOverrides) ||
             LaunchRuntimeHelper.ContainsProtonHints(item.EnvironmentOverrides)))
        {
            return true;
        }

        if (LaunchRuntimeHelper.ContainsProtonToken(item.LauncherPath) ||
            LaunchRuntimeHelper.ContainsProtonToken(inheritedConfig?.Path))
        {
            return true;
        }

        return nativeWrappers != null &&
               nativeWrappers.Any(w => LaunchRuntimeHelper.ContainsProtonToken(w.Path));
    }

    private static bool IsUmuBased(
        MediaItem item,
        EmulatorConfig? inheritedConfig,
        IReadOnlyList<LaunchWrapper>? nativeWrappers,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        if (environmentOverrides is { Count: > 0 } && LaunchRuntimeHelper.ContainsUmuHints(environmentOverrides))
            return true;

        if (environmentOverrides == null &&
            (LaunchRuntimeHelper.ContainsUmuHints(inheritedConfig?.EnvironmentOverrides) ||
             LaunchRuntimeHelper.ContainsUmuHints(item.EnvironmentOverrides)))
        {
            return true;
        }

        if (LaunchRuntimeHelper.ContainsUmuToken(item.LauncherPath) ||
            LaunchRuntimeHelper.ContainsUmuToken(inheritedConfig?.Path))
        {
            return true;
        }

        return nativeWrappers != null &&
               nativeWrappers.Any(w => LaunchRuntimeHelper.ContainsUmuToken(w.Path));
    }

    private Task PublishStatisticsAsync(MediaItem item, TimeSpan sessionTime)
    {
        var completedAt = DateTime.Now;
        return UiThreadHelper.InvokeAsync(() =>
        {
            lock (_launchLifecycleLock)
            {
                if (_statisticsStopped)
                    return;
                if (_statisticsFrozen)
                    _deferredStatistics.Add((item, completedAt, sessionTime));
                else
                    UpdateStats(item, completedAt, sessionTime);
            }
        });
    }

    private void UpdateStats(MediaItem item, DateTime completedAt, TimeSpan sessionTime)
    {
        item.LastPlayed = completedAt;
        item.PlayCount++;
        item.TotalPlayTime += sessionTime;
        StatisticsUpdated?.Invoke(item);
    }
}
