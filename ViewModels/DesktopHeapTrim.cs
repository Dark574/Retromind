using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.ViewModels;

/// <summary>Coordinates the optional post-session trim with the next BigMode entry.</summary>
internal sealed class DesktopHeapTrim(Action? trim, TimeProvider? clock = null,
    Func<Func<Task>, Task>? queueWorker = null)
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3);
    private readonly Action? _trim = trim;
    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    private Task _running = Task.CompletedTask;
    private long _generation;
    private long _lastScheduled;

    internal (long Generation, Task RunningTrim) BeginSession()
    {
        lock (_gate)
        {
            CancelPending();
            return (++_generation, _running);
        }
    }

    internal Task CancelAndGetRunning()
    {
        lock (_gate)
        {
            CancelPending();
            return _running;
        }
    }

    internal Task Schedule(long generation)
    {
        if (_trim is null)
            return Task.CompletedTask;

        lock (_gate)
        {
            if (generation != _generation || generation == _lastScheduled || !_running.IsCompleted)
                return Task.CompletedTask;

            _lastScheduled = generation;
            var pending = new CancellationTokenSource();
            _pending = pending;
            // Create the timer synchronously so the idle interval starts at desktop return.
            var delay = Task.Delay(IdleDelay, clock ?? TimeProvider.System, pending.Token);
            return queueWorker is null ? RunAsync(pending, delay) : queueWorker(() => RunAsync(pending, delay));
        }
    }

    private async Task RunAsync(CancellationTokenSource pending, Task delay)
    {
        try
        {
            await delay.ConfigureAwait(false);
            // A timer's continuation can run inline on the thread completing the delay.
            await Task.Run(() => TrimIfPending(pending)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending))
                    _pending = null;
                pending.Dispose();
            }
        }
    }

    private void TrimIfPending(CancellationTokenSource pending)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!ReferenceEquals(_pending, pending))
                return;

            // Opening and shutdown either invalidate this request or await this completion.
            _pending = null;
            _running = completion.Task;
        }

        try
        {
            _trim!();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CoreApp] Idle heap trim failed: {ex}");
        }
        finally
        {
            completion.SetResult();
        }
    }

    private void CancelPending()
    {
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
    }
}
