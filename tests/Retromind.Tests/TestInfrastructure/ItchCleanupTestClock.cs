namespace Retromind.Tests.TestInfrastructure;

// The queue worker creates timers off the test thread. Advancing time fires
// only due timers; callbacks run outside the clock lock.
internal sealed class ItchCleanupTestClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    internal DateTimeOffset? NextDue
    {
        get { lock (_gate) return _timers.Where(timer => timer.Due != null).Select(timer => timer.Due).Min(); }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            var timer = new Timer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
    }

    internal void AdvanceTo(DateTimeOffset now)
    {
        Timer[] due;
        lock (_gate)
        {
            if (now < _now) throw new ArgumentOutOfRangeException(nameof(now));
            _now = now;
            due = _timers.Where(timer => timer.Due <= now).ToArray();
            foreach (var timer in due)
                timer.Due = timer.Period > TimeSpan.Zero ? now + timer.Period : null;
        }
        foreach (var timer in due)
            timer.Fire();
    }

    private sealed class Timer(ItchCleanupTestClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset? Due;
        internal TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (!clock._timers.Contains(this)) return false;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                Period = period;
                return true;
            }
        }

        internal void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
