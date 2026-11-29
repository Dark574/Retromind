using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopHeapTrimTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DelayIsThreeSecondsAndEachGenerationRunsOnce()
    {
        var clock = new ManualSearchTimeProvider();
        var calls = 0;
        var trim = new DesktopHeapTrim(() => Interlocked.Increment(ref calls), clock);
        var (generation, _) = trim.BeginSession();

        var scheduled = trim.Schedule(generation);
        Assert.Same(Task.CompletedTask, trim.Schedule(generation));
        clock.Advance(2999);
        Assert.Equal(0, Volatile.Read(ref calls));
        clock.Advance(1);
        await scheduled.WaitAsync(Timeout);
        Assert.Equal(1, calls);
        Assert.Same(Task.CompletedTask, trim.Schedule(generation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopeningCancelsPendingTrimAndRejectsDelayedOlderGenerations(bool delayAlreadyElapsed)
    {
        var clock = new ManualSearchTimeProvider();
        var calls = 0;
        Func<Task>? worker = null;
        var trim = new DesktopHeapTrim(() => Interlocked.Increment(ref calls), clock, run =>
        {
            worker = run;
            return Task.CompletedTask;
        });
        var (first, _) = trim.BeginSession();
        _ = trim.Schedule(first);
        var oldWorker = worker!;
        if (delayAlreadyElapsed)
            clock.Advance(3000);

        var (second, running) = trim.BeginSession();
        Assert.True(running.IsCompletedSuccessfully);
        Assert.Same(Task.CompletedTask, trim.Schedule(first));
        await oldWorker().WaitAsync(Timeout);
        Assert.Equal(0, calls);

        _ = trim.Schedule(second);
        clock.Advance(3000);
        await worker!().WaitAsync(Timeout);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ShutdownBeforeInvocationCancelsAndShutdownDuringInvocationJoins()
    {
        var clock = new ManualSearchTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var trim = new DesktopHeapTrim(() =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            if (!release.Wait(Timeout))
                throw new TimeoutException();
        }, clock);

        var canceled = trim.Schedule(trim.BeginSession().Generation);
        Assert.True(trim.CancelAndGetRunning().IsCompletedSuccessfully);
        await canceled.WaitAsync(Timeout);
        Assert.Equal(0, calls);

        var running = trim.Schedule(trim.BeginSession().Generation);
        clock.Advance(3000);
        try
        {
            await started.Task.WaitAsync(Timeout);
            var shutdown = trim.CancelAndGetRunning();
            var (generation, opening) = trim.BeginSession();
            Assert.Same(shutdown, opening);
            Assert.False(shutdown.IsCompleted);
            Assert.Same(Task.CompletedTask, trim.Schedule(generation));
            Assert.Equal(1, calls);
        }
        finally
        {
            release.Set();
        }
        await running.WaitAsync(Timeout);
        await trim.CancelAndGetRunning().WaitAsync(Timeout);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TrimFailureCompletesAndLeavesSubsequentSessionsUsable()
    {
        var clock = new ManualSearchTimeProvider();
        var calls = 0;
        var trim = new DesktopHeapTrim(() =>
        {
            if (++calls == 1)
                throw new InvalidOperationException("Synthetic failure.");
        }, clock);

        for (var i = 0; i < 2; i++)
        {
            var (generation, running) = trim.BeginSession();
            Assert.True(running.IsCompletedSuccessfully);
            var scheduled = trim.Schedule(generation);
            clock.Advance(3000);
            await scheduled.WaitAsync(Timeout);
        }

        Assert.Equal(2, calls);
    }
}
