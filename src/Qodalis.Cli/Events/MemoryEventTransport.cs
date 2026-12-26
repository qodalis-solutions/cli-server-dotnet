using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Events;

/// <summary>Something that can tell when its background work is done (tests and shutdown).</summary>
public interface ICliEventIdle
{
    /// <summary>Completes when no group delivery is pending or running.</summary>
    Task IdleAsync();
}

/// <summary>Options of <see cref="MemoryEventTransport"/>.</summary>
public sealed class MemoryEventTransportOptions
{
    /// <summary>The clock of the retry timers (default the system's).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Delay before the next delivery after <c>attempt</c> failed ones (default: 5 s, 30 s, 3 min, 18 min, 18 min ...).</summary>
    public Func<int, TimeSpan> RetryDelay { get; init; } = CliEventGroups.RetryDelay;

    /// <summary>A handler that runs longer is a failed delivery (default 60 s).</summary>
    public TimeSpan HandlerTimeout { get; init; } = CliEventGroups.HandlerTimeout;

    /// <summary>How long <c>StopAsync</c> waits for running handlers (default 10 s).</summary>
    public TimeSpan StopWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Dead letters kept per group; the oldest are dropped.</summary>
    public int MaxDeadLetters { get; init; } = 1000;

    /// <summary>The most deliveries of one paused or rate-limited group that wait in memory (default 100,000): past it publishes to that group fail and it is reported (contract 30).</summary>
    public int MaxPending { get; init; } = 100_000;
}

/// <summary>
/// The default transport: one process. Groups deliver in memory with the contract's retries and dead letters; nothing survives a
/// restart. <c>PublishAsync</c> starts the first delivery to every group inside the call without waiting for it (a handler that does not
/// await has finished when it returns); retries run on timers.
/// </summary>
public sealed class MemoryEventTransport(MemoryEventTransportOptions? options = null) : ICliEventTransport, ICliEventIdle
{
    private const int MaxErrorChars = 2000;

    /// <summary>Events kept for a group nobody consumes in this process (the oldest are dropped).</summary>
    private const int MaxHeldEvents = 10_000;

    private readonly MemoryEventTransportOptions _options = options ?? new MemoryEventTransportOptions();
    private readonly object _lock = new();
    private readonly Dictionary<string, GroupState> _groups = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _running = [];
    private readonly List<TaskCompletionSource> _idleWaiters = [];
    private int _active;
    private ICliEventTransportHost? _host;
    private volatile bool _stopped;

    /// <inheritdoc />
    public string Name => "memory";

    /// <inheritdoc />
    public bool Durable => false;

    /// <inheritdoc />
    public Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default)
    {
        _host = host;
        _stopped = false;
        host.HealthOk();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken ct = default)
    {
        _stopped = true;
        List<Entry> cancelled = [];
        lock (_lock)
        {
            foreach (var state in _groups.Values)
            {
                foreach (var entry in state.Pending) cancelled.Add(entry);
                state.Pending.Clear();
                state.RateTimer?.Dispose();
                state.RateTimer = null;
            }
        }
        foreach (var entry in cancelled) entry.Timer?.Dispose();
        Task[] running;
        lock (_lock) running = [.. _running];
        try
        {
            await Task.WhenAll(running).WaitAsync(_options.StopWait, _options.Time, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // handlers that do not finish are delivered again later (their copy is gone)
        }
    }

    /// <inheritdoc />
    public Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default)
    {
        if (_stopped) return Task.CompletedTask;
        HashSet<GroupState>? touched = null;
        foreach (var e in events)
        {
            List<GroupState> matching;
            lock (_lock) matching = [.. _groups.Values.Where(s => CliEventPattern.Matches(e.Type, s.Pattern))];
            foreach (var state in matching)
            {
                // A paused or rate-limited group that is full takes nothing more (contract 30 and 32): its own delivery fails, reported once a minute, and the other groups get the event
                if (IsFull(state)) continue;
                CliEventGroup? group;
                lock (_lock) group = state.Group;
                if (group == null)
                {
                    // Nobody consumes the group here (unsubscribed): the event waits for a subscriber, without a timer, as it does on a durable transport
                    Hold(state, new Entry(e));
                    continue;
                }
                if (group.Batch != null)
                {
                    lock (_lock) state.Queue.Add(new Entry(e));
                    (touched ??= []).Add(state);
                    continue;
                }
                // A synchronous handler is done when this returns; an asynchronous one goes on in the background
                Deliver(state, new Entry(e));
            }
        }
        // A batch group gets what is queued for it now, in one call
        if (touched != null) foreach (var state in touched) DrainBatch(state);
        return Task.CompletedTask;
    }

    private readonly Dictionary<string, long> _fullWarned = [];

    /// <summary>Whether a paused or rate-limited group holds as many events as it may; warns once a minute per group.</summary>
    private bool IsFull(GroupState state)
    {
        string? message = null;
        lock (_lock)
        {
            if (state.Group == null || !(state.Paused || state.Bucket != null)) return false;
            var waiting = state.Waiting.Count + state.Queue.Count;
            if (waiting < _options.MaxPending) return false;
            var now = _options.Time.GetTimestamp();
            if (!_fullWarned.TryGetValue(state.Name, out var last) || _options.Time.GetElapsedTime(last, now) >= TimeSpan.FromMinutes(1))
            {
                _fullWarned[state.Name] = now;
                message = $"the event group {state.Name} is {(state.Paused ? "paused" : "rate limited")} and {waiting:N0} events wait for it: its new events are dropped until it is resumed or drained";
            }
        }
        if (message != null) _host?.LogWarning(message);
        return true;
    }

    /// <inheritdoc />
    public Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default)
    {
        GroupState state;
        // Registered without consuming (contract 28.2): the group is known and listed, its events wait for a copy that consumes it
        var consume = group.Consume;
        lock (_lock)
        {
            if (_groups.TryGetValue(group.Name, out var known))
            {
                if (known.Pattern != group.Pattern)
                    _host?.LogWarning($"event group {group.Name} is subscribed with the pattern {group.Pattern} here and {known.Pattern} before");
                if (!consume) return Task.CompletedTask;
                known.Group = group;
                known.Bucket = NewBucket(group);
                known.Pattern = group.Pattern;
                known.Source = group.Source;
                known.MaxAttempts = group.MaxAttempts;
                state = known;
            }
            else
            {
                state = _groups[group.Name] = new GroupState
                {
                    Name = group.Name, Group = consume ? group : null, Pattern = group.Pattern, Source = group.Source,
                    MaxAttempts = group.MaxAttempts > 0 ? group.MaxAttempts : CliEventGroups.DefaultAttempts,
                    Bucket = consume ? NewBucket(group) : null,
                };
            }
        }
        if (consume) Release(state);
        return Task.CompletedTask;
    }

    private double NowMs() => _options.Time.GetTimestamp() * 1000.0 / _options.Time.TimestampFrequency;

    private CliEventTokenBucket? NewBucket(CliEventGroup group) => group.RatePerSecond is > 0 ? new CliEventTokenBucket(group.RatePerSecond.Value, NowMs()) : null;

    /// <inheritdoc />
    public Task RemoveGroupAsync(string name, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_groups.TryGetValue(name, out var state)) return Task.CompletedTask;
            state.Group = null;
            // What waited for a free slot waits for a subscriber now
            while (state.Waiting.Count > 0) state.Held.Add(state.Waiting.Dequeue());
            if (state.Held.Count > MaxHeldEvents) state.Held.RemoveRange(0, state.Held.Count - MaxHeldEvents);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            var groups = _groups.Values.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => new CliEventGroupStats
            {
                Group = s.Name, Pattern = s.Pattern, Source = s.Source, Pending = s.Pending.Count + s.Queue.Count + s.Waiting.Count + s.Held.Count, InFlight = s.InFlight, Dead = s.Dead.Count, LastDeliveredAt = s.LastDeliveredAt,
                MaxAttempts = s.MaxAttempts, State = s.Paused ? "paused" : null, PauseDurable = false,
            }).ToList();
            return Task.FromResult(new CliEventTransportStats { Name = Name, Durable = Durable, Instances = 1, Groups = groups });
        }
    }

    /// <inheritdoc />
    public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _groups.TryGetValue(group, out var state) ? state.Dead.Values.OrderByDescending(d => d.FailedAt, StringComparer.Ordinal).ToList() : [];
            return Task.FromResult(((IReadOnlyList<CliEventDeadLetter>)[.. all.Skip((Math.Max(page, 1) - 1) * size).Take(size)], all.Count));
        }
    }

    /// <inheritdoc />
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => ReplayAsync(group, ids, null, null, ct);

    /// <inheritdoc />
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct = default)
    {
        List<CliEventDeadLetter> chosen;
        GroupState? state;
        lock (_lock)
        {
            if (!_groups.TryGetValue(group, out state)) return Task.FromResult(0);
            chosen = Choose(state, ids, limit, before);
            foreach (var letter in chosen) state.Dead.Remove(letter.Id);
        }
        // Delivered again from the first attempt, outside this call
        foreach (var letter in chosen) Redeliver(state, new Entry(letter.Event));
        return Task.FromResult(chosen.Count);
    }

    /// <inheritdoc />
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => DiscardAsync(group, ids, null, null, ct);

    /// <inheritdoc />
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids, int? limit, string? before, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_groups.TryGetValue(group, out var state)) return Task.FromResult(0);
            var chosen = Choose(state, ids, limit, before);
            foreach (var letter in chosen) state.Dead.Remove(letter.Id);
            return Task.FromResult(chosen.Count);
        }
    }

    private static List<CliEventDeadLetter> Choose(GroupState state, IReadOnlyList<string>? ids, int? limit, string? before) =>
        [.. state.Dead.Values
            .Where(d => (ids == null || ids.Contains(d.Id)) && (before == null || string.CompareOrdinal(d.FailedAt, before) < 0))
            .OrderBy(d => d.FailedAt, StringComparer.Ordinal)
            .Take(limit ?? int.MaxValue)];

    /// <inheritdoc />
    public Task<bool?> SetGroupStateAsync(string group, bool paused, CancellationToken ct = default)
    {
        GroupState? state;
        lock (_lock)
        {
            if (!_groups.TryGetValue(group, out state)) return Task.FromResult<bool?>(false);
            state.Paused = paused;
        }
        if (!paused)
        {
            Pump(state);
            DrainBatch(state);
        }
        return Task.FromResult<bool?>(false);
    }

    /// <inheritdoc />
    public Task<int?> PurgeGroupAsync(string group, CancellationToken ct = default)
    {
        List<Entry> timers;
        int purged;
        lock (_lock)
        {
            if (!_groups.TryGetValue(group, out var state)) return Task.FromResult<int?>(0);
            purged = state.Waiting.Count + state.Queue.Count + state.Held.Count + state.Pending.Count;
            timers = [.. state.Pending];
            state.Pending.Clear();
            state.Waiting.Clear();
            state.Queue.Clear();
            state.Held.Clear();
        }
        foreach (var entry in timers) entry.Timer?.Dispose();
        return Task.FromResult<int?>(purged);
    }

    /// <inheritdoc />
    public Task IdleAsync()
    {
        lock (_lock)
        {
            if (_active == 0) return Task.CompletedTask;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _idleWaiters.Add(waiter);
            return waiter.Task;
        }
    }

    private void Begin()
    {
        lock (_lock) _active++;
    }

    private void Done()
    {
        List<TaskCompletionSource>? release = null;
        lock (_lock)
        {
            if (--_active == 0)
            {
                release = [.. _idleWaiters];
                _idleWaiters.Clear();
            }
        }
        if (release != null) foreach (var waiter in release) waiter.TrySetResult();
    }

    private void Redeliver(GroupState state, Entry entry)
    {
        CliEventGroup? group;
        lock (_lock) group = state.Group;
        if (group?.Batch != null)
        {
            lock (_lock) state.Queue.Add(entry);
            DrainBatch(state);
        }
        else Deliver(state, entry);
    }

    /// <summary>An event of a group nobody consumes here waits for a subscriber (no timer); at most 10,000 wait, the oldest dropped.</summary>
    private void Hold(GroupState state, Entry entry)
    {
        lock (_lock)
        {
            state.Held.Add(entry);
            if (state.Held.Count > MaxHeldEvents) state.Held.RemoveRange(0, state.Held.Count - MaxHeldEvents);
        }
    }

    /// <summary>A subscriber came back: what waited for it is delivered.</summary>
    private void Release(GroupState state)
    {
        List<Entry> held;
        bool batch;
        lock (_lock)
        {
            held = [.. state.Held];
            state.Held.Clear();
            batch = state.Group?.Batch != null;
            if (batch) state.Queue.AddRange(held);
        }
        if (batch) DrainBatch(state);
        else foreach (var entry in held) Deliver(state, entry);
    }

    /// <summary>One delivery. A handler that finishes synchronously is done when this returns; an asynchronous one goes on in the background. At most the group's <c>Parallel</c> run at once; the rest wait their turn.</summary>
    private void Deliver(GroupState state, Entry entry, bool fromPump = false)
    {
        CliEventGroup? group;
        var arm = false;
        lock (_lock)
        {
            group = state.Group;
            if (group != null && state.InFlight >= group.Parallel)
            {
                state.Waiting.Enqueue(entry);
                return;
            }
            // A paused group starts nothing new; the delivery waits for the resume (a held one waits for a subscriber, below)
            if (group != null && state.Paused)
            {
                state.Waiting.Enqueue(entry);
                return;
            }
            // A rate-limited group starts a delivery only with a token, and never ahead of the ones that already wait for one
            if (group != null && state.Bucket != null && ((!fromPump && state.Waiting.Count > 0) || state.Bucket.Take(1, NowMs()) == 0))
            {
                state.Waiting.Enqueue(entry);
                arm = true;
            }
            else if (group != null) state.InFlight++;
        }
        if (arm)
        {
            ArmRate(state);
            return;
        }
        if (group == null)
        {
            Hold(state, entry);
            return;
        }
        Begin();
        Task task;
        try
        {
            task = group.Handler(entry.Event, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Failed(state, entry, ex);
            Finish(state);
            return;
        }
        if (task.IsCompletedSuccessfully)
        {
            Succeeded(state, entry);
            Finish(state);
            return;
        }
        var run = Observe(state, task, () => Succeeded(state, entry), error => Failed(state, entry, error), () => Finish(state));
        lock (_lock) _running.Add(run);
        _ = run.ContinueWith(t =>
        {
            lock (_lock) _running.Remove(t);
        }, TaskScheduler.Default);
    }

    /// <summary>One call of a batch group's handler with what is queued (at most <c>MaxBatch</c>); one at a time, the next starts when it ends.</summary>
    private void DrainBatch(GroupState state)
    {
        CliEventGroup? group;
        List<Entry> take;
        var arm = false;
        lock (_lock)
        {
            group = state.Group;
            if (group?.Batch == null || state.BatchRunning || state.Queue.Count == 0 || _stopped || state.Paused) return;
            // A rate-limited batch group takes only as many events as it has tokens (a token is one event)
            var allowed = state.Bucket != null ? state.Bucket.Take(Math.Min(group.Batch.MaxBatch, state.Queue.Count), NowMs()) : group.Batch.MaxBatch;
            if (allowed == 0)
            {
                arm = true;
                take = [];
            }
            else
            {
            take = state.Queue.GetRange(0, Math.Min(allowed, state.Queue.Count));
            state.Queue.RemoveRange(0, take.Count);
            state.BatchRunning = true;
            state.InFlight += take.Count;
            }
        }
        if (arm)
        {
            ArmRate(state);
            return;
        }
        Begin();
        void FinishBatch()
        {
            lock (_lock)
            {
                state.BatchRunning = false;
                state.InFlight -= take.Count;
            }
            DrainBatch(state);
            Done();
        }
        void FailedBatch(Exception error)
        {
            // Every event of the call is delivered again by the group's rules, each counting an attempt
            foreach (var entry in take) Failed(state, entry, error, batch: true);
        }
        Task task;
        try
        {
            task = group!.Batch!.Handler([.. take.Select(t => t.Event)], CancellationToken.None);
        }
        catch (Exception ex)
        {
            FailedBatch(ex);
            FinishBatch();
            return;
        }
        if (task.IsCompletedSuccessfully)
        {
            foreach (var entry in take) Succeeded(state, entry);
            FinishBatch();
            return;
        }
        var run = Observe(state, task, () => { foreach (var entry in take) Succeeded(state, entry); }, FailedBatch, FinishBatch);
        lock (_lock) _running.Add(run);
        _ = run.ContinueWith(t =>
        {
            lock (_lock) _running.Remove(t);
        }, TaskScheduler.Default);
    }

    private async Task Observe(GroupState state, Task task, Action succeeded, Action<Exception> failed, Action finish)
    {
        try
        {
            await task.WaitAsync(_options.HandlerTimeout, _options.Time);
            succeeded();
        }
        catch (TimeoutException)
        {
            failed(new TimeoutException($"the handler took more than {(int)_options.HandlerTimeout.TotalSeconds} seconds"));
        }
        catch (Exception ex)
        {
            failed(ex is AggregateException a ? a.GetBaseException() : ex);
        }
        finally
        {
            finish();
        }
    }

    private void Finish(GroupState state)
    {
        lock (_lock) state.InFlight--;
        Pump(state);
        Done();
    }

    /// <summary>Starts the waiting deliveries of a plain group while it has room under <c>Parallel</c>.</summary>
    private void Pump(GroupState state)
    {
        // A delivery that finishes synchronously calls Finish, and so Pump, from inside Deliver: only the outermost call loops, so a long backlog
        // never nests one stack level per entry
        lock (_lock)
        {
            if (state.Pumping) return;
            state.Pumping = true;
        }
        while (true)
        {
            Entry? next;
            var armLater = false;
            lock (_lock)
            {
                var group = state.Group;
                if (_stopped || group == null || group.Batch != null || state.Paused || state.Waiting.Count == 0 || state.InFlight >= group.Parallel)
                {
                    state.Pumping = false;
                    return;
                }
                // Without a token the entry stays where it is; the timer comes back for it
                if (state.Bucket != null && state.Bucket.Available(NowMs()) < 1)
                {
                    state.Pumping = false;
                    armLater = true;
                    next = null!;
                }
                else next = state.Waiting.Dequeue();
            }
            if (armLater)
            {
                ArmRate(state);
                return;
            }
            try
            {
                Deliver(state, next, fromPump: true);
            }
            catch
            {
                lock (_lock) state.Pumping = false;
                throw;
            }
        }
    }

    /// <summary>Comes back when the bucket has a token again: a plain group's waiting deliveries start, a batch group drains what is queued.</summary>
    private void ArmRate(GroupState state)
    {
        lock (_lock)
        {
            if (state.Bucket == null || state.RateTimer != null || _stopped) return;
            var wait = TimeSpan.FromMilliseconds(Math.Max(1, state.Bucket.MsUntilToken(NowMs())));
            state.RateTimer = _options.Time.CreateTimer(_ =>
            {
                lock (_lock)
                {
                    state.RateTimer?.Dispose();
                    state.RateTimer = null;
                }
                Pump(state);
                DrainBatch(state);
            }, null, wait, Timeout.InfiniteTimeSpan);
        }
    }

    private void Succeeded(GroupState state, Entry entry)
    {
        lock (_lock) state.LastDeliveredAt = CliEventWire.FormatTime(_options.Time.GetUtcNow().UtcDateTime);
        _host?.Observe(state.Name, CliEventDelivery.Delivered, entry.Event);
    }

    private void Failed(GroupState state, Entry entry, Exception error, bool batch = false)
    {
        entry.Attempts++;
        var message = error.Message.Length > MaxErrorChars ? error.Message[..MaxErrorChars] : error.Message;
        _host?.Observe(state.Name, CliEventDelivery.Failed, entry.Event, message);
        if (entry.Attempts >= state.MaxAttempts)
        {
            lock (_lock)
            {
                state.Dead[entry.Event.Id] = new CliEventDeadLetter
                {
                    Id = entry.Event.Id, Group = state.Name, Event = entry.Event, Attempts = entry.Attempts, Error = message,
                    FailedAt = CliEventWire.FormatTime(_options.Time.GetUtcNow().UtcDateTime),
                };
                while (state.Dead.Count > _options.MaxDeadLetters) state.Dead.Remove(state.Dead.Values.OrderBy(d => d.FailedAt, StringComparer.Ordinal).First().Id);
            }
            _host?.Observe(state.Name, CliEventDelivery.Dead, entry.Event);
            _host?.LogError($"event {entry.Event.Type} ({entry.Event.Id}) is a dead letter of {state.Name}: {message}", error);
        }
        else if (!_stopped)
        {
            _host?.Observe(state.Name, CliEventDelivery.Retried, entry.Event);
            Schedule(state, entry, _options.RetryDelay(entry.Attempts), batch);
        }
    }

    /// <summary>A retry waits on a timer; while it waits it is neither pending nor running for <see cref="IdleAsync"/>.</summary>
    private void Schedule(GroupState state, Entry entry, TimeSpan delay, bool batch = false)
    {
        lock (_lock) state.Pending.Add(entry);
        entry.Timer = _options.Time.CreateTimer(_ =>
        {
            bool still;
            lock (_lock) still = state.Pending.Remove(entry);
            entry.Timer?.Dispose();
            if (!still || _stopped) return;
            if (batch)
            {
                lock (_lock) state.Queue.Add(entry);
                DrainBatch(state);
            }
            else Deliver(state, entry);
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private sealed class Entry(CliEvent e)
    {
        public CliEvent Event { get; } = e;
        public int Attempts { get; set; }
        public ITimer? Timer { get; set; }
    }

    private sealed class GroupState
    {
        public required string Name { get; init; }
        public CliEventGroup? Group { get; set; }
        public required string Pattern { get; set; }
        public required string Source { get; set; }
        public int MaxAttempts { get; set; }
        public HashSet<Entry> Pending { get; } = [];
        public int InFlight { get; set; }

        /// <summary>A <c>Pump</c> is running its loop (a nested call returns at once).</summary>
        public bool Pumping { get; set; }

        /// <summary>A batch group: the events ready to be handed over, oldest first.</summary>
        public List<Entry> Queue { get; } = [];

        public bool BatchRunning { get; set; }

        /// <summary>A plain group: the deliveries over its <c>Parallel</c> limit wait here, oldest first.</summary>
        public Queue<Entry> Waiting { get; } = new();

        /// <summary>Events of a group this copy does not consume: they wait without timers.</summary>
        public List<Entry> Held { get; } = [];

        /// <summary><c>RatePerSecond</c> of the group this copy consumes: a delivery starts only with a token.</summary>
        public CliEventTokenBucket? Bucket { get; set; }

        public ITimer? RateTimer { get; set; }

        /// <summary>Paused: nothing new starts; what is running finishes, the rest waits (lost with a restart: memory).</summary>
        public bool Paused { get; set; }

        public Dictionary<string, CliEventDeadLetter> Dead { get; } = new(StringComparer.Ordinal);
        public string? LastDeliveredAt { get; set; }
    }
}
