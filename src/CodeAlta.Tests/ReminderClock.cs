using System.Threading.Channels;

namespace CodeAlta.Tests;

// One-shot timers only, as used by Task.Delay. Time advances explicitly and callbacks always
// run outside clock ownership. No wall-clock sleeps, discovery, or background clock worker.
internal sealed class ReminderClock : TimeProvider, IDisposable
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly Channel<ManualTimer> _created = Channel.CreateUnbounded<ManualTimer>();
    private DateTimeOffset _now = new(2026, 9, 6, 0, 0, 0, TimeSpan.Zero);

    public int PendingTimerCount
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.AreEqual(Timeout.InfiniteTimeSpan, period);
        ManualTimer timer;
        lock (_gate)
        {
            timer = new ManualTimer(this, callback, state, _now + dueTime);
            _timers.Add(timer);
        }

        _created.Writer.TryWrite(timer);
        return timer;
    }

    public async Task<ManualTimer> NextTimerAsync()
        => await _created.Reader.ReadAsync().AsTask().WithinAsync(TestTime.Seconds(10));

    public void Advance(TimeSpan duration)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += duration;
            due = _timers.Where(timer => timer.DueAt <= _now).ToList();
            foreach (var timer in due)
            {
                _timers.Remove(timer);
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    public void Dispose()
    {
        ManualTimer[] timers;
        lock (_gate)
        {
            timers = _timers.ToArray();
        }

        foreach (var timer in timers)
        {
            timer.Dispose();
        }
    }

    public sealed class ManualTimer(ReminderClock owner, TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
    {
        private int _disposed;
        public DateTimeOffset DueAt { get; } = dueAt;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Fire()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException("Only one-shot delays are expected.");

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            lock (owner._gate)
            {
                owner._timers.Remove(this);
            }

            Disposed.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
