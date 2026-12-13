using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services;

internal enum ProcessWatchOutcome
{
    Tracked,
    AlreadyRunning,
    NotFound
}

internal enum LaunchSessionStopRequestResult
{
    NotAvailable,
    GracefulCloseRequested,
    ForceStopArmed,
    ForceStopRequested,
    AlreadyExited
}

internal readonly record struct ActiveLaunchSessionRegistration(long Id);

/// <summary>
/// Owns the operating-system process lifecycle used by media launches.
/// </summary>
public sealed class LaunchProcessService
{
    private static readonly TimeSpan WatchProcessStartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WatchProcessStartupPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DelegatedCommandObservationTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ForceStopGracePeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ForceStopConfirmationWindow = TimeSpan.FromSeconds(20);

    private sealed class ActiveLaunchSession
    {
        public required long Id { get; init; }
        public LaunchProcessOwnership? Ownership { get; init; }
        public string? WatchedProcessName { get; init; }
        public Dictionary<int, long>? WatchedProcessStartTicks { get; init; }
        public Dictionary<int, SteamProcessIdentity>? ObservedSteamProcesses { get; init; }
        public DateTime? FirstStopRequestUtc { get; set; }
        public bool WasStopRequested { get; set; }
    }

    private readonly object _activeSessionGate = new();
    private readonly SemaphoreSlim _activeSessionStopGate = new(1, 1);
    private readonly Func<Process, CancellationToken, Task> _waitForProcessExit;
    private readonly Func<LaunchProcessOwnership, Stopwatch, CancellationToken, Task<TimeSpan?>>? _waitForSuccessors;
    private ActiveLaunchSession? _activeSession;
    private long _nextActiveSessionId;

    public LaunchProcessService() : this(null, null)
    {
    }

    internal LaunchProcessService(
        Func<Process, CancellationToken, Task>? waitForProcessExit,
        Func<LaunchProcessOwnership, Stopwatch, CancellationToken, Task<TimeSpan?>>? waitForSuccessors)
    {
        _waitForProcessExit = waitForProcessExit ?? WaitForExitAsync;
        _waitForSuccessors = waitForSuccessors;
    }

    public Process? Start(ProcessStartInfo startInfo) => Start(startInfo, null);

    internal Process? Start(ProcessStartInfo startInfo, LaunchProcessOwnership? ownership)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        if (!startInfo.UseShellExecute)
        {
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
        }

        try
        {
            ownership?.Mark(startInfo);
            return Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            var command = LaunchSecretRedactor.RedactArguments(BuildCommandDisplay(startInfo));
            var details = new StringBuilder(LaunchSecretRedactor.RedactArguments(ex.Message))
                .AppendLine()
                .Append("Command: ")
                .Append(command);

            if (!string.IsNullOrWhiteSpace(startInfo.WorkingDirectory))
            {
                details.AppendLine()
                    .Append("Working directory: ")
                    .Append(startInfo.WorkingDirectory);
            }

            throw new InvalidOperationException(details.ToString(), ex);
        }
    }

    internal LaunchProcessOutputCapture? StartOutputCapture(Process? process) =>
        LaunchProcessOutputCapture.TryStart(process);

    internal bool IsProcessRunning(string processName)
        => GetProcessIds(processName).Count > 0;

    internal IReadOnlyCollection<int> GetProcessIds(string processName)
    {
        var cleanName = GetWatchProcessName(processName);
        var processes = Process.GetProcessesByName(cleanName);
        try
        {
            return processes.Select(process => process.Id).ToArray();
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    internal ActiveLaunchSessionRegistration BeginDirectSession(Process process, LaunchProcessOwnership? ownership = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        return SetActiveSession(
            watchedProcessName: null,
            watchedProcessIds: [process.Id],
            ownership);
    }

    internal ActiveLaunchSessionRegistration BeginOwnedWatchedSession(string processName, LaunchProcessOwnership ownership) =>
        SetActiveSession(GetWatchProcessName(processName), [], ownership);

    internal ActiveLaunchSessionRegistration BeginObservedSession(IEnumerable<SteamProcessIdentity> identities) =>
        SetActiveSession(watchedProcessName: null, watchedProcessIds: null,
            observedSteamProcesses: VerifyObservedSteamProcesses(identities));

    internal void UpdateObservedSession(
        ActiveLaunchSessionRegistration registration,
        IEnumerable<SteamProcessIdentity> identities)
    {
        var verified = VerifyObservedSteamProcesses(identities);
        lock (_activeSessionGate)
        {
            if (_activeSession is not { ObservedSteamProcesses: { } registered } session ||
                session.Id != registration.Id)
                return;

            foreach (var (pid, identity) in verified)
                registered[pid] = identity;
        }
    }

    internal void EndActiveSession(ActiveLaunchSessionRegistration registration)
    {
        lock (_activeSessionGate)
        {
            if (_activeSession?.Id == registration.Id)
                _activeSession = null;
        }
    }

    internal bool WasStopRequested(ActiveLaunchSessionRegistration registration)
    {
        lock (_activeSessionGate)
            return _activeSession is { } session &&
                   session.Id == registration.Id &&
                   session.WasStopRequested;
    }

    internal Task<LaunchSessionStopRequestResult> RequestActiveSessionStopAsync(
        CancellationToken cancellationToken = default) =>
        RequestActiveSessionStopAsync(
            ForceStopGracePeriod,
            ForceStopConfirmationWindow,
            cancellationToken);

    internal async Task<LaunchSessionStopRequestResult> RequestActiveSessionStopAsync(
        TimeSpan gracePeriod,
        TimeSpan confirmationWindow,
        CancellationToken cancellationToken = default)
    {
        await _activeSessionStopGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ActiveLaunchSession? session;
            var now = DateTime.UtcNow;
            var isConfirmation = false;
            lock (_activeSessionGate)
            {
                session = _activeSession;
                if (session == null)
                    return LaunchSessionStopRequestResult.NotAvailable;

                if (session.FirstStopRequestUtc is not { } firstRequest ||
                    now - firstRequest > confirmationWindow)
                {
                    if (session.ObservedSteamProcesses is { } observed)
                    {
                        if (!observed.Values.Any(IsCurrentObservedSteamProcess))
                        {
                            session.FirstStopRequestUtc = null;
                            return LaunchSessionStopRequestResult.AlreadyExited;
                        }

                        // CloseMainWindow returns false on Linux. A valid first request arms the stop.
                        session.FirstStopRequestUtc = now;
                        return LaunchSessionStopRequestResult.ForceStopArmed;
                    }

                    session.FirstStopRequestUtc = now;
                }
                else
                {
                    session.WasStopRequested = true;
                    isConfirmation = true;
                }
            }

            if (!isConfirmation)
            {
                using var targets = ResolveActiveSessionProcesses(session);
                if (targets.Count == 0)
                    return LaunchSessionStopRequestResult.AlreadyExited;

                var closeRequested = false;
                foreach (var process in targets.Processes)
                {
                    try
                    {
                        closeRequested |= process.CloseMainWindow();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Launcher] Graceful session close failed for PID {process.Id}: {ex.Message}");
                    }
                }

                if (closeRequested)
                {
                    lock (_activeSessionGate)
                    {
                        if (_activeSession?.Id == session.Id)
                            session.WasStopRequested = true;
                    }

                    return LaunchSessionStopRequestResult.GracefulCloseRequested;
                }

                return LaunchSessionStopRequestResult.ForceStopArmed;
            }

            var firstStopRequestUtc = session.FirstStopRequestUtc ?? now;
            var remainingGracePeriod = gracePeriod - (now - firstStopRequestUtc);
            if (remainingGracePeriod > TimeSpan.Zero)
                await Task.Delay(remainingGracePeriod, cancellationToken).ConfigureAwait(false);

            lock (_activeSessionGate)
            {
                if (_activeSession?.Id != session.Id)
                    return LaunchSessionStopRequestResult.AlreadyExited;

                if (session.ObservedSteamProcesses is { } observed)
                {
                    // Keep the session current through signalling and try each independently confirmed target.
                    var signaled = false;
                    foreach (var identity in observed.Values)
                        signaled |= TryStopObservedSteamProcess(identity);
                    return signaled ? LaunchSessionStopRequestResult.ForceStopRequested
                        : LaunchSessionStopRequestResult.AlreadyExited;
                }
            }

            if (session.Ownership is { } ownership)
            {
                var signaled = 0;
                foreach (var target in GetOwnedStopTargets(session))
                    if (ownership.TryStop(target))
                        signaled++;
                return signaled > 0 ? LaunchSessionStopRequestResult.ForceStopRequested
                    : LaunchSessionStopRequestResult.AlreadyExited;
            }

            using var forceTargets = ResolveActiveSessionProcesses(session);
            if (forceTargets.Count == 0)
                return LaunchSessionStopRequestResult.AlreadyExited;
            foreach (var process in forceTargets.Processes)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Launcher] Forced session stop failed for PID {process.Id}: {ex.Message}");
                }
            }

            return LaunchSessionStopRequestResult.ForceStopRequested;
        }
        finally
        {
            _activeSessionStopGate.Release();
        }
    }

    private ActiveLaunchSessionRegistration SetActiveSession(
        string? watchedProcessName,
        IEnumerable<int>? watchedProcessIds,
        LaunchProcessOwnership? ownership = null,
        Dictionary<int, SteamProcessIdentity>? observedSteamProcesses = null)
    {
        var id = Interlocked.Increment(ref _nextActiveSessionId);
        var watchedProcessStartTicks = watchedProcessIds == null ? null : CaptureProcessStartTicks(watchedProcessIds);
        lock (_activeSessionGate)
        {
            _activeSession = new ActiveLaunchSession
            {
                Id = id,
                Ownership = ownership,
                WatchedProcessName = watchedProcessName,
                WatchedProcessStartTicks = watchedProcessStartTicks,
                ObservedSteamProcesses = observedSteamProcesses
            };
        }

        return new ActiveLaunchSessionRegistration(id);
    }

    private static Dictionary<int, SteamProcessIdentity> VerifyObservedSteamProcesses(
        IEnumerable<SteamProcessIdentity> identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        var verified = new Dictionary<int, SteamProcessIdentity>();
        foreach (var identity in identities)
        {
            if (IsCurrentObservedSteamProcess(identity))
                verified[identity.ProcessId] = identity;
        }
        return verified;
    }

    private static bool IsCurrentObservedSteamProcess(SteamProcessIdentity identity) =>
        OperatingSystem.IsLinux() && identity is { ProcessId: > 0, StartTime: > 0 } &&
        LaunchProcessOwnership.ReadIdentity(identity.ProcessId)?.StartTime == identity.StartTime;

    internal static bool TryStopObservedSteamProcess(SteamProcessIdentity identity)
    {
        if (!OperatingSystem.IsLinux() || identity is not { ProcessId: > 0, StartTime: > 0 })
            return false;

        try
        {
            // Open first and then validate the live identity. A later PID reuse cannot redirect the signal.
            using var handle = LinuxProcessSignal.Open(identity.ProcessId);
            return !handle.IsInvalid && IsCurrentObservedSteamProcess(identity) && LinuxProcessSignal.Kill(handle);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private ProcessCollection ResolveActiveSessionProcesses(ActiveLaunchSession session)
    {
        if (session.Ownership != null)
        {
            var owned = new List<Process>();
            foreach (var identity in GetOwnedStopTargets(session))
            {
                try
                {
                    var process = Process.GetProcessById(identity.Pid);
                    if (!process.HasExited && LaunchProcessOwnership.ReadIdentity(identity.Pid)?.StartTime == identity.StartTime)
                        owned.Add(process);
                    else
                        process.Dispose();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
            }
            return new ProcessCollection(owned.ToArray());
        }

        if (session.WatchedProcessStartTicks != null)
        {
            KeyValuePair<int, long>[] processIdentities;
            lock (_activeSessionGate)
                processIdentities = session.WatchedProcessStartTicks?.ToArray() ?? [];

            var processes = new List<Process>();
            foreach (var processIdentity in processIdentities)
            {
                try
                {
                    var process = Process.GetProcessById(processIdentity.Key);
                    if (process.HasExited ||
                        process.StartTime.ToUniversalTime().Ticks != processIdentity.Value ||
                        (!string.IsNullOrWhiteSpace(session.WatchedProcessName) &&
                         !string.Equals(
                             process.ProcessName,
                             session.WatchedProcessName,
                             StringComparison.OrdinalIgnoreCase)))
                    {
                        process.Dispose();
                        continue;
                    }

                    processes.Add(process);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // The observed process has already exited.
                }
            }

            return new ProcessCollection(processes.ToArray());
        }

        return new ProcessCollection([]);
    }

    private static IEnumerable<LaunchProcessOwnership.ProcessIdentity> GetOwnedStopTargets(ActiveLaunchSession session) =>
        session.Ownership!.GetOwnedProcesses().Where(identity => session.WatchedProcessName == null ||
            string.Equals(identity.Name, session.WatchedProcessName, StringComparison.OrdinalIgnoreCase));

    internal Task WaitForProcessExitAsync(Process process, CancellationToken ct) =>
        _waitForProcessExit(process, ct);

    internal Task<TimeSpan?> WaitForSuccessorsAsync(LaunchProcessOwnership ownership, Stopwatch clock, CancellationToken ct,
        Action? onSuccessorDetected = null) =>
        _waitForSuccessors?.Invoke(ownership, clock, ct) ?? ownership.WaitForSuccessorsAsync(clock, ct, onSuccessorDetected);

    private static async Task WaitForExitAsync(Process process, CancellationToken ct)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void SetExited(object? _, EventArgs __) => exited.TrySetResult();
        process.Exited += SetExited;
        try
        {
            process.EnableRaisingEvents = true;
            if (!process.HasExited)
                await exited.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            process.Exited -= SetExited;
        }
    }

    private static Dictionary<int, long> CaptureProcessStartTicks(IEnumerable<int> processIds)
    {
        var result = new Dictionary<int, long>();
        foreach (var processId in processIds.Distinct())
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (!process.HasExited)
                    result[processId] = process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The process disappeared or cannot safely be identified.
            }
        }

        return result;
    }

    private sealed class ProcessCollection(Process[] processes) : IDisposable
    {
        public Process[] Processes { get; } = processes;
        public int Count => Processes.Length;

        public void Dispose()
        {
            foreach (var process in Processes)
                process.Dispose();
        }
    }

    internal async Task<bool> WaitForDelegatedCommandAsync(
        Process process,
        CancellationToken cancellationToken)
    {
        if (process.HasExited)
            return true;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DelegatedCommandObservationTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return process.HasExited;
        }
    }

    internal Task<ProcessWatchOutcome> WatchProcessByNameAsync(
        string processName,
        bool wasRunningBeforeLaunch,
        CancellationToken cancellationToken,
        Action<IReadOnlyCollection<int>>? onProcessesDetected = null,
        LaunchProcessOwnership? ownership = null) =>
        WatchProcessByNameAsync(
            processName,
            wasRunningBeforeLaunch,
            WatchProcessStartupTimeout,
            WatchProcessStartupPollInterval,
            cancellationToken,
            onProcessesDetected,
            ownership);

    internal async Task<ProcessWatchOutcome> WatchProcessByNameAsync(
        string processName,
        bool wasRunningBeforeLaunch,
        TimeSpan startupTimeout,
        TimeSpan startupPollInterval,
        CancellationToken cancellationToken,
        Action<IReadOnlyCollection<int>>? onProcessesDetected = null,
        LaunchProcessOwnership? ownership = null)
    {
        var cleanName = GetWatchProcessName(processName);
        var startWatch = Stopwatch.StartNew();

        // If the process is already running, do not block waiting for it to exit.
        // This avoids hanging the launch flow when watching long-running launchers (e.g. Steam).
        if (wasRunningBeforeLaunch && ownership == null)
            return ProcessWatchOutcome.AlreadyRunning;
        if (wasRunningBeforeLaunch)
            startupTimeout = TimeSpan.FromSeconds(3);

        Dictionary<int, long> watched;
        var verified = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var detected = CaptureProcessStartTicks(GetProcessIds(cleanName));
            if (ownership != null &&
                detected.Where(entry => ownership.OwnsProcess(entry.Key)).ToDictionary() is { Count: > 0 } owned)
            {
                watched = owned;
                verified = true;
                onProcessesDetected?.Invoke(watched.Keys);
                break;
            }
            if (!wasRunningBeforeLaunch && detected.Count == 1)
            {
                // Observation of a lone delegated process is still useful for playtime.
                // Only an independently verified process can become a stop target.
                watched = detected;
                break;
            }

            var remaining = startupTimeout - startWatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return wasRunningBeforeLaunch ? ProcessWatchOutcome.AlreadyRunning : ProcessWatchOutcome.NotFound;

            var delay = remaining < startupPollInterval
                ? remaining
                : startupPollInterval;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var observed = CaptureProcessStartTicks(GetProcessIds(cleanName));
            if (verified)
            {
                foreach (var pair in observed)
                    if ((!watched.TryGetValue(pair.Key, out var ticks) || ticks != pair.Value) &&
                        ownership!.OwnsProcess(pair.Key))
                        watched[pair.Key] = pair.Value;
            }
            if (!watched.Any(process => observed.TryGetValue(process.Key, out var ticks) && ticks == process.Value))
                break;

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }

        return ProcessWatchOutcome.Tracked;
    }

    internal static string BuildCommandDisplay(ProcessStartInfo startInfo)
    {
        var arguments = startInfo.ArgumentList.Count > 0
            ? string.Join(' ', startInfo.ArgumentList.Select(LaunchCommandLineHelper.QuoteIfNeeded))
            : startInfo.Arguments;

        return string.IsNullOrWhiteSpace(arguments)
            ? LaunchCommandLineHelper.QuoteIfNeeded(startInfo.FileName)
            : $"{LaunchCommandLineHelper.QuoteIfNeeded(startInfo.FileName)} {arguments}";
    }

    private static string GetWatchProcessName(string processName) =>
        Path.GetFileNameWithoutExtension(processName);
}

internal sealed class LaunchProcessOutputCapture : IDisposable
{
    private const int MaxCharactersPerStream = 2000;

    private readonly object _gate = new();
    private readonly Process _process;
    private readonly StringBuilder _standardOutput = new();
    private readonly StringBuilder _standardError = new();
    private readonly TaskCompletionSource _outputCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _errorCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _outputReadStarted;
    private bool _errorReadStarted;

    private LaunchProcessOutputCapture(Process process)
    {
        _process = process;
        _process.OutputDataReceived += OnOutputDataReceived;
        _process.ErrorDataReceived += OnErrorDataReceived;
    }

    public static LaunchProcessOutputCapture? TryStart(Process? process)
    {
        if (process == null ||
            !process.StartInfo.RedirectStandardOutput ||
            !process.StartInfo.RedirectStandardError)
        {
            return null;
        }

        var capture = new LaunchProcessOutputCapture(process);
        try
        {
            process.BeginOutputReadLine();
            capture._outputReadStarted = true;
            process.BeginErrorReadLine();
            capture._errorReadStarted = true;
            return capture;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Launcher] Could not capture process output: {ex.Message}");
            capture.Dispose();
            return null;
        }
    }

    public string? GetOutput()
    {
        lock (_gate)
        {
            var output = _standardOutput.ToString().Trim();
            var error = _standardError.ToString().Trim();
            if (output.Length == 0 && error.Length == 0)
                return null;

            var result = new StringBuilder();
            if (error.Length > 0)
                result.AppendLine("stderr:").AppendLine(error);

            if (output.Length > 0)
            {
                if (result.Length > 0)
                    result.AppendLine();

                result.AppendLine("stdout:").Append(output);
            }

            return result.ToString();
        }
    }

    public async Task WaitForCompletionAsync(TimeSpan timeout)
    {
        try
        {
            await Task.WhenAll(_outputCompleted.Task, _errorCompleted.Task)
                .WaitAsync(timeout)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A child process may have inherited the output pipes. Keep the launch flow bounded.
        }
    }

    public void Dispose()
    {
        if (_outputReadStarted)
        {
            try
            {
                _process.CancelOutputRead();
            }
            catch (InvalidOperationException)
            {
                // The asynchronous reader already completed.
            }
        }

        if (_errorReadStarted)
        {
            try
            {
                _process.CancelErrorRead();
            }
            catch (InvalidOperationException)
            {
                // The asynchronous reader already completed.
            }
        }

        _process.OutputDataReceived -= OnOutputDataReceived;
        _process.ErrorDataReceived -= OnErrorDataReceived;
    }

    private void OnOutputDataReceived(object sender, DataReceivedEventArgs args)
    {
        if (args.Data == null)
        {
            _outputCompleted.TrySetResult();
            return;
        }

        // Output is redirected so early launch failures can include useful diagnostics.
        // Mirror it to the parent process as well, preserving live console output.
        Console.Out.WriteLine(args.Data);
        AppendTail(_standardOutput, args.Data);
    }

    private void OnErrorDataReceived(object sender, DataReceivedEventArgs args)
    {
        if (args.Data == null)
        {
            _errorCompleted.TrySetResult();
            return;
        }

        Console.Error.WriteLine(args.Data);
        AppendTail(_standardError, args.Data);
    }

    private void AppendTail(StringBuilder target, string? line)
    {
        if (line == null)
            return;

        lock (_gate)
        {
            target.AppendLine(line);
            if (target.Length > MaxCharactersPerStream)
                target.Remove(0, target.Length - MaxCharactersPerStream);
        }
    }
}
