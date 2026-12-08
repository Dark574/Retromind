using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog.Comet;

internal sealed class GogCometLaunches(IErrorService? errors)
{
    // The existing close preparation gives GOG launches five seconds. This is a separate,
    // shorter allowance to confirm a forced exit and drain its managed cleanup.
    internal static readonly TimeSpan ReleaseBudget = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly HashSet<Launch> _launches = [];
    private Launch[]? _sealed;
    private Task? _finalRelease;

    internal enum Phase { Starting, Active, Pending, Releasing, Released }

    internal sealed class Launch
    {
        internal Phase State { get; set; } = Phase.Starting;
        internal CometProcessLifetime? Process { get; set; }
        internal IGogCometGameSession? Session { get; set; }
        internal CancellationTokenSource Stop { get; } = new();
        internal Task? Cancellation { get; set; }
        internal bool Retiring { get; set; }
        internal TaskCompletionSource<bool> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int SignalFailureReported;
        internal int ExitUnconfirmedReported;
    }

    internal async Task<Launch?> TryStartAsync(
        IGogCometSessionService service, MediaItem item, CancellationToken cancellationToken)
    {
        Launch launch;
        lock (_gate)
        {
            if (_sealed != null)
                return null;

            launch = new Launch();
            _launches.Add(launch);
        }

        var transferred = false;
        var released = true;
        try
        {
            if (!await StopPendingAsync(TimeSpan.Zero).ConfigureAwait(false))
                return null;

            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, launch.Stop.Token);
            startup.Token.ThrowIfCancellationRequested();
            var session = await service.TryStartAsync(item, process => StartProcess(launch, process), startup.Token)
                .ConfigureAwait(false);
            if (session == null)
                return null;

            lock (_gate)
            {
                if (_sealed == null)
                {
                    launch.Session = session;
                    launch.State = Phase.Active;
                    transferred = true;
                    return launch;
                }

                launch.State = Phase.Releasing;
            }

            released = await ReleaseSessionAsync(launch, session, graceful: false).ConfigureAwait(false);
            return null;
        }
        finally
        {
            if (!transferred)
                await RetireAsync(launch, released).ConfigureAwait(false);
        }
    }

    private void StartProcess(Launch launch, CometProcessLifetime process)
    {
        lock (_gate)
        {
            if (_sealed != null)
                throw new OperationCanceledException("Retromind is closing.");
            if (launch.State != Phase.Starting || launch.Process != null)
                throw new InvalidOperationException("The Comet launch already has a process.");

            // Final close can either prevent this spawn or see its own process reference.
            launch.Process = process;
            process.Start();
        }
    }

    internal Task FinishAsync(Launch? launch, bool graceful)
    {
        if (launch == null)
            return Task.CompletedTask;

        var runningInBackground = StartRelease(launch, graceful, background: false);
        return runningInBackground ? Task.CompletedTask : launch.Released.Task;
    }

    private bool StartRelease(Launch launch, bool graceful, bool background)
    {
        IGogCometGameSession session;
        lock (_gate)
        {
            if (launch.State != Phase.Active)
                return graceful && _sealed == null && launch.State == Phase.Pending;

            graceful &= _sealed == null;
            launch.State = graceful ? Phase.Pending : Phase.Releasing;
            session = launch.Session!;
            launch.Session = null;
        }

        if (background)
            _ = Task.Run(() => ReleaseAndRetireAsync(launch, session, graceful));
        else
            _ = ReleaseAndRetireAsync(launch, session, graceful);
        return graceful;
    }

    private async Task ReleaseAndRetireAsync(Launch launch, IGogCometGameSession session, bool graceful)
    {
        var released = await ReleaseSessionAsync(launch, session, graceful).ConfigureAwait(false);
        await RetireAsync(launch, released).ConfigureAwait(false);
    }

    private async Task<bool> ReleaseSessionAsync(Launch launch, IGogCometGameSession session, bool graceful)
    {
        try
        {
            if (graceful)
                await session.CompleteAsync(launch.Stop.Token).ConfigureAwait(false);
            else
                await session.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Report("GogComet.ReleaseFailed", "Comet session cleanup failed.", ex.Message);
            return false;
        }
    }

    private async Task RetireAsync(Launch launch, bool released)
    {
        Task? cancellation;
        lock (_gate)
        {
            launch.Retiring = true;
            cancellation = launch.Cancellation;
        }

        try
        {
            if (cancellation != null)
                await cancellation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Report("GogComet.CancellationFailed", "Comet cancellation failed.", ex.Message);
        }
        finally
        {
            launch.Stop.Dispose();
            ReportSignalFailure(launch);
            lock (_gate)
            {
                if (launch.Process?.Exit.IsCompletedSuccessfully != false)
                {
                    launch.State = Phase.Released;
                    _launches.Remove(launch);
                    launch.Released.TrySetResult(released);
                }
            }
        }
    }

    internal async Task<bool> StopPendingAsync(TimeSpan gracefulWait)
    {
        Launch[] pending;
        lock (_gate)
            pending = _launches.Where(launch => launch.State == Phase.Pending).ToArray();

        if (pending.Length == 0)
            return true;

        var released = ReleaseCompletion(pending);
        if (await WaitAsync(released, gracefulWait).ConfigureAwait(false))
            return WasReleased(pending);

        Stop(pending);
        return await ConfirmReleaseAsync(pending, released, ReleaseBudget).ConfigureAwait(false);
    }

    internal Task<bool> FinishShutdownAsync(TimeSpan budget)
    {
        var clock = Stopwatch.StartNew();
        var (closing, released) = Seal();
        return ConfirmReleaseAsync(closing, released, Remaining(budget, clock));
    }

    internal void StopForLifetimeExit()
    {
        var clock = Stopwatch.StartNew();
        var (closing, _) = Seal();
        // The lifetime callback cannot depend on the dispatcher or on any managed release continuation.
        var exited = Task.WhenAll(closing.Select(launch => launch.Process?.Exit ?? Task.CompletedTask));
        try
        {
            exited.Wait(Remaining(ReleaseBudget, clock));
        }
        catch (AggregateException)
        {
            // The individual exit tasks are checked below.
        }
        ReportUnconfirmedExits(closing);
    }

    private (Launch[] Launches, Task Released) Seal()
    {
        Launch[] closing;
        Task released;
        lock (_gate)
        {
            closing = _sealed ??= _launches.ToArray();
            released = _finalRelease ??= ReleaseCompletion(closing);
        }

        Stop(closing);
        foreach (var launch in closing)
            StartRelease(launch, graceful: false, background: true);
        return (closing, released);
    }

    private void Stop(Launch[] launches)
    {
        // Issue the signals before cancellation can queue continuations or run any reporting.
        foreach (var launch in launches)
            launch.Process?.RequestStop();

        lock (_gate)
            foreach (var launch in launches)
                if (!launch.Retiring)
                    launch.Cancellation ??= launch.Stop.CancelAsync();

        foreach (var launch in launches)
            ReportSignalFailure(launch);
    }

    private async Task<bool> ConfirmReleaseAsync(Launch[] launches, Task released, TimeSpan budget)
    {
        var completed = await WaitAsync(released, budget).ConfigureAwait(false);
        if (!completed)
            Report("GogComet.CleanupTimedOut", "Timed out waiting for Comet cleanup.");
        ReportUnconfirmedExits(launches);
        return completed && WasReleased(launches);
    }

    private void ReportSignalFailure(Launch launch)
    {
        if (launch.Process?.SignalFailure is { } failure &&
            Interlocked.Exchange(ref launch.SignalFailureReported, 1) == 0)
            Report("GogComet.SignalFailed", "The owned Comet process could not be signaled.", failure);
    }

    private void ReportUnconfirmedExits(Launch[] launches)
    {
        foreach (var launch in launches)
            if (launch.Process is { } process && !process.Exit.IsCompletedSuccessfully &&
                Interlocked.Exchange(ref launch.ExitUnconfirmedReported, 1) == 0)
                Report("GogComet.ExitUnconfirmed", "Exit of an owned Comet process could not be confirmed.");
    }

    private void Report(string code, string message, string? detail = null)
    {
        try
        {
            Debug.WriteLine($"[Comet] {message} {detail}");
            errors?.Report(new ErrorReport(code, ErrorSeverity.Warning, nameof(GogCometLaunches), message,
                Context: detail == null ? null : new Dictionary<string, string> { ["Detail"] = detail }));
        }
        catch
        {
            // Diagnostics do not control cleanup.
        }
    }

    private static Task ReleaseCompletion(Launch[] launches) => Task.WhenAll(launches.Select(l => l.Released.Task));

    private static bool WasReleased(Launch[] launches) => launches.All(l => l.Released.Task.Result);

    private static TimeSpan Remaining(TimeSpan budget, Stopwatch clock) =>
        TimeSpan.FromTicks(Math.Max(0, (budget - clock.Elapsed).Ticks));

    private static async Task<bool> WaitAsync(Task task, TimeSpan wait)
    {
        try
        {
            await task.WaitAsync(wait).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
