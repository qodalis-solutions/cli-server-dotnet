namespace Qodalis.Server.Tests.Helpers;

/// <summary>
/// A clock tests drive: <see cref="GetUtcNow"/> only moves with <see cref="Advance"/>, <see cref="SetUtcNow"/> (or <see cref="AutoAdvance"/>, which adds a
/// step on every read), and the timers it creates (<c>Task.Delay(span, time, ct)</c>, <c>new CancellationTokenSource(span, time)</c>,
/// <c>CreateTimer</c>) fire only when an advance passes their due time. <see cref="Advance"/> fires the due timers in due-time order, setting the clock to
/// each one's due time while its callback runs; a periodic timer is armed again after it fires, so a long advance fires it as often as it is due.
/// </summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now;
    private long _sequence;

    public FakeTimeProvider(DateTimeOffset? start = null) => _now = start ?? new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Added to the clock on every <see cref="GetUtcNow"/> (zero: the clock stands still).</summary>
    public TimeSpan AutoAdvance { get; set; }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            var now = _now;
            _now += AutoAdvance;
            return now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock) return _now.UtcTicks;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>The clock without the auto advance.</summary>
    public DateTimeOffset Peek
    {
        get
        {
            lock (_lock) return _now;
        }
    }

    /// <summary>How many timers are armed.</summary>
    public int ActiveTimers
    {
        get
        {
            lock (_lock) return _timers.Count(t => t.Armed);
        }
    }

    /// <summary>When the earliest armed timer is due, or null when none is armed.</summary>
    public DateTimeOffset? NextDue
    {
        get
        {
            lock (_lock) return _timers.Where(t => t.Armed).Select(t => (DateTimeOffset?)t.Due).Min();
        }
    }

    public void SetUtcNow(DateTimeOffset value)
    {
        lock (_lock) _now = value;
    }

    /// <summary>Moves the clock forward and fires the timers that fall due, oldest first; their callbacks run on the calling thread.</summary>
    public void Advance(TimeSpan span)
    {
        if (span < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(span));
        DateTimeOffset target;
        lock (_lock) target = _now + span;
        while (true)
        {
            FakeTimer? next;
            lock (_lock)
            {
                next = _timers.Where(t => t.Armed && t.Due <= target).OrderBy(t => t.Due).ThenBy(t => t.Order).FirstOrDefault();
                if (next == null)
                {
                    _now = target;
                    return;
                }
                if (next.Due > _now) _now = next.Due;
                next.Fire();
            }
            next.Callback();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, () => callback(state), Interlocked.Increment(ref _sequence));
        lock (_lock) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class FakeTimer(FakeTimeProvider owner, Action callback, long order) : ITimer
    {
        public Action Callback { get; } = callback;
        public long Order { get; } = order;
        public bool Armed { get; private set; }
        public DateTimeOffset Due { get; private set; }
        private TimeSpan _period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._lock)
            {
                if (!owner._timers.Contains(this)) return false;
                _period = period;
                Armed = dueTime != Timeout.InfiniteTimeSpan;
                Due = Armed ? owner._now + dueTime : default;
                return true;
            }
        }

        /// <summary>Called under the owner's lock when the timer is due: re-arms a periodic one, disarms a one-shot.</summary>
        public void Fire()
        {
            if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan) Due += _period;
            else Armed = false;
        }

        public void Dispose()
        {
            lock (owner._lock)
            {
                Armed = false;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
