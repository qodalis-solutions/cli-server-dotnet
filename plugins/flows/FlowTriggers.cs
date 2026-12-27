using Qodalis.Cli.Expressions;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>A trigger type a plugin added (<see cref="FlowStepType.EventTrigger"/>) and the config of the flow's trigger node: the type's <c>Accept</c> decides what starts a run.</summary>
public sealed record PluginTrigger(FlowStepType Step, JsonObject Config);

/// <summary>A flow with a plugin trigger type and the event patterns it listens to (the subscribers list shows them like event triggers).</summary>
public sealed record PluginTriggerRow(string Id, string Name, string Type, IReadOnlyList<string> Patterns);

/// <summary>An event trigger of the index: the row with its filter parsed once.</summary>
public sealed record EventTriggerEntry(FlowTriggerRow Row, FlowExpressionNode? Filter, PluginTrigger? Plugin = null)
{
    public string Id => Row.Id;
    public string Name => Row.Name;
}

/// <summary>
/// The enabled, published flows by trigger, held in memory: exact event type to triggers and namespace (<c>ns:*</c>) to triggers, so an event that matches
/// nothing costs two lookups. Built from <see cref="IFlowsStore.ListTriggerFlowsAsync"/>; a rebuild swaps one immutable snapshot, so readers take no lock.
/// </summary>
public sealed class FlowTriggerIndex
{
    private sealed record Snapshot(
        Dictionary<string, EventTriggerEntry[]> Exact,
        Dictionary<string, EventTriggerEntry[]> Namespaces,
        Dictionary<string, FlowTriggerRow> ById,
        IReadOnlyList<FlowTriggerRow> Schedules,
        IReadOnlyDictionary<string, (string Name, string Message)> BadFilters,
        IReadOnlyList<PluginTriggerRow> PluginRows);

    private static readonly EventTriggerEntry[] None = [];

    private volatile Snapshot _state = new([], [], [], [], new Dictionary<string, (string, string)>(), []);

    /// <summary>The flows with a plugin trigger type and the event patterns each listens to.</summary>
    public IReadOnlyList<PluginTriggerRow> PluginTriggers() => _state.PluginRows;

    /// <summary>Event triggers left out because their filter does not parse (flow id to the name and the message).</summary>
    public IReadOnlyDictionary<string, (string Name, string Message)> BadFilters => _state.BadFilters;

    public void Rebuild(IReadOnlyList<FlowTriggerRow> rows, FlowExpressionCache? cache = null, IReadOnlyDictionary<string, PluginTrigger>? plugins = null)
    {
        var pluginRows = new List<PluginTriggerRow>();
        var exact = new Dictionary<string, List<EventTriggerEntry>>(StringComparer.Ordinal);
        var namespaces = new Dictionary<string, List<EventTriggerEntry>>(StringComparer.Ordinal);
        var byId = new Dictionary<string, FlowTriggerRow>(StringComparer.Ordinal);
        var schedules = new List<FlowTriggerRow>();
        var bad = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            byId[row.Id] = row;
            if (row.Trigger.Type == "trigger.schedule") schedules.Add(row);
            if (plugins != null && plugins.TryGetValue(row.Id, out var plugin))
            {
                IReadOnlyList<string> patterns = [];
                try
                {
                    patterns = plugin.Step.EventTrigger?.Events(plugin.Config) ?? [];
                }
                catch (Exception ex)
                {
                    bad[row.Id] = (row.Name, ex.Message);
                }
                var distinct = patterns.Distinct(StringComparer.Ordinal).ToList();
                if (distinct.Count > 0) pluginRows.Add(new PluginTriggerRow(row.Id, row.Name, row.Trigger.Type, distinct));
                foreach (var listened in distinct)
                {
                    var wildcard = listened.EndsWith(":*", StringComparison.Ordinal);
                    var target = wildcard ? namespaces : exact;
                    var name = wildcard ? listened[..^1] : listened;
                    if (!target.TryGetValue(name, out var entries)) target[name] = entries = [];
                    entries.Add(new EventTriggerEntry(row, null, plugin));
                }
                continue;
            }
            if (row.Trigger.Type != "trigger.event" || string.IsNullOrEmpty(row.Trigger.Event)) continue;
            FlowExpressionNode? filter = null;
            if (!string.IsNullOrEmpty(row.Trigger.Filter))
            {
                try
                {
                    filter = FlowExpression.Parse(row.Trigger.Filter, cache);
                }
                catch (Exception ex)
                {
                    bad[row.Id] = (row.Name, ex.Message);
                    continue;
                }
            }
            var pattern = row.Trigger.Event!;
            var isNamespace = pattern.EndsWith(":*", StringComparison.Ordinal);
            var map = isNamespace ? namespaces : exact;
            var key = isNamespace ? pattern[..^1] : pattern;
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(new EventTriggerEntry(row, filter));
        }
        _state = new Snapshot(
            exact.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal),
            namespaces.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal),
            byId, schedules, bad, pluginRows);
    }

    /// <summary>The triggers an event type matches: one lookup by the exact type, one by its namespace.</summary>
    public IReadOnlyList<EventTriggerEntry> Match(string type)
    {
        var state = _state;
        state.Exact.TryGetValue(type, out var exact);
        var colon = type.IndexOf(':');
        EventTriggerEntry[]? ns = null;
        if (colon >= 0) state.Namespaces.TryGetValue(type[..(colon + 1)], out ns);
        if (exact == null) return ns ?? None;
        return ns == null ? exact : [.. exact, .. ns];
    }

    public FlowTriggerRow? Get(string flowId) => _state.ById.GetValueOrDefault(flowId);

    public IReadOnlyList<FlowTriggerRow> ScheduleRows() => _state.Schedules;

    /// <summary><c>maxConcurrentRuns</c> of an enabled, published flow (a flow not in the index is unknown: null).</summary>
    public int? Limits(string flowId) => _state.ById.TryGetValue(flowId, out var row) ? row.Limits.MaxConcurrentRuns : null;

    public int Size => _state.ById.Count;
}

public sealed class FlowTriggersOptions
{
    public required IFlowsStore Store { get; init; }
    public required ICliEventBus EventBus { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public FlowTriggerIndex? Index { get; init; }

    /// <summary>The host's parse caches the filters are parsed into (default: the shared ones).</summary>
    public FlowExpressionCache? Expressions { get; init; }

    /// <summary>The step type of a name (the registry): a trigger type a plugin added has an <see cref="FlowStepType.EventTrigger"/>.</summary>
    public Func<string, FlowStepType?>? StepType { get; init; }

    /// <summary>The event catalog: what a type's audience says about the flows that may be started by it (contract 3A.1).</summary>
    public Func<ICliEventCatalog?>? Catalog { get; init; }

    /// <summary>The jobs plugin's registry; without it schedule triggers are unavailable.</summary>
    public ICliJobRegistry? Jobs { get; init; }

    public ILogger? Logger { get; init; }

    /// <summary>Writes an audit entry (failures are logged, never thrown).</summary>
    public Func<AuditEntry, CancellationToken, Task>? Audit { get; init; }

    /// <summary>Wakes the worker after runs were inserted.</summary>
    public Action? Wake { get; init; }

    /// <summary>Tells the events subscribers service what an event did to a flow (contract 27.1): <c>Started</c> after its run is stored, <c>Failed</c> when it could not be.</summary>
    public Action<string, CliEventSubscriberOutcome>? Count { get; init; }

    public int MaxPending { get; init; } = FlowTriggers.MaxPendingStarts;
    public int BatchSize { get; init; } = FlowTriggers.InsertBatchSize;
    public TimeSpan IndexCheck { get; init; } = FlowTriggers.IndexCheckInterval;
    public TimeSpan FullReconcile { get; init; } = FlowTriggers.FullReconcileInterval;

    /// <summary>How long the writer waits after the first queued start before it writes, so a burst becomes few batches.</summary>
    public TimeSpan WriterCoalesce { get; init; } = TimeSpan.FromMilliseconds(5);
}

/// <summary>
/// Starts runs from events and schedules (contract sections 6 and 9a). The event handler never waits for the store: a start is checked against in-memory
/// counters and put on a bounded queue that a background writer drains in batches. A hosted service; it also works without a host (<see cref="StartAsync"/>,
/// <see cref="StopAsync"/>, <see cref="FlushAsync"/>).
/// </summary>
public sealed class FlowTriggers : IHostedService, IAsyncDisposable, IDisposable
{
    /// <summary>An event is refused as a trigger when it is this many events deep (a loop through flows).</summary>
    public const int MaxTriggerHops = 8;

    public const int MaxPendingStarts = 10_000, InsertBatchSize = 100;
    public static readonly TimeSpan IndexCheckInterval = TimeSpan.FromSeconds(15), FullReconcileInterval = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan CountRefreshDelay = TimeSpan.FromSeconds(1);
    private static readonly HashSet<string> LocalChangeEvents = new(["flow:published", "flow:enabled", "flow:disabled", "flow:deleted", "flow:updated"], StringComparer.Ordinal);
    private static readonly JsonSerializerOptions DataJson = new(JsonSerializerDefaults.Web);

    public static string ScheduleJobId(string flowId) => $"flows:{flowId}";

    private sealed record PendingStart(string FlowId, FlowRunRecord Run, EventTriggerEntry? AcceptBy = null, CliEvent? Event = null)
    {
        /// <summary>The run as it will be stored: a plugin trigger's <c>Accept</c> gives it its input.</summary>
        public FlowRunRecord Run { get; set; } = Run;

        /// <summary>Completes when the run is stored (or fails with the store's error): the group delivery returns after it.</summary>
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The group the triggers are delivered through.</summary>
    public const string Group = "flows.triggers";

    private sealed class DropEntry(string name)
    {
        public string Name { get; set; } = name;
        public Dictionary<long, int> Buckets { get; } = [];
    }

    private readonly FlowTriggersOptions _options;
    private readonly IFlowsStore _store;
    private readonly TimeProvider _time;
    private readonly Channel<PendingStart> _queue;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FlowRunCounts> _counts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DropEntry> _drops = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _refusedAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stale = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _jobs = new(StringComparer.Ordinal);
    private readonly object _jobsLock = new();
    private readonly ConcurrentDictionary<Task, byte> _tracked = new();
    private readonly SemaphoreSlim _drain = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _syncLock = new();
    private IDisposable? _subscription;
    private IDisposable? _changeSubscription;
    private ITimer? _checkTimer, _refreshTimer;
    private Task? _writer, _syncTask;
    private FlowChangeStamp? _stamp;
    private bool _syncRunning, _syncAgain, _checkRunning;
    private int _ticks;
    private long _dropped;
    private int _peakPending;
    private volatile bool _started, _stopped;

    public FlowTriggers(FlowTriggersOptions options)
    {
        _options = options;
        _store = options.Store;
        _time = options.TimeProvider;
        Index = options.Index ?? new FlowTriggerIndex();
        _queue = Channel.CreateBounded<PendingStart>(new BoundedChannelOptions(Math.Max(1, options.MaxPending)) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false });
    }

    public FlowTriggerIndex Index { get; }

    /// <summary>Starts dropped over the life of the process (queue full, maxQueued, overlap skip, a failed insert, a refused hop), for tests and diagnostics.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>The most starts the queue held at once.</summary>
    public int PeakPending => Volatile.Read(ref _peakPending);

    /// <summary>Starts waiting for the writer.</summary>
    public int QueuedStarts => _queue.Reader.Count;

    // ------------------------------------------------------------------ lifecycle

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started || _stopped) return;
        _started = true;
        try
        {
            await _store.ReadyAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn("preparing the store", ex);
        }
        await SyncAsync();
        if (_stopped) return;
        var view = _options.EventBus.ForSource(FlowsEvents.Source);
        // The flows plugin's own changes reach every copy's index; the triggers themselves are one group, so each event starts its runs once in total
        _changeSubscription = view.Subscribe("flow:*", (e, token) =>
        {
            if (!_stopped && e.Source == FlowsEvents.Source && LocalChangeEvents.Contains(e.Type)) _ = SyncAsync();
            return Task.CompletedTask;
        }, new CliEventSubscribeOptions { Title = "Keeps the trigger index up to date when a flow changes", System = true });
        _subscription = view.SubscribeBatch("*", OnEventsAsync, CliEventGroupDeclarations.Apply(Group, new CliEventSubscribeOptions { Group = Group, MaxBatch = InsertBatchSize }));
        _checkTimer = _time.CreateTimer(_ => OnCheckTimer(), null, _options.IndexCheck, _options.IndexCheck);
        _writer = Task.Run(() => WriterLoopAsync(_cts.Token));
    }

    /// <summary>Stops listening, drops queued starts, unregisters the schedule jobs and leaves no timer and no task.</summary>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        // One stop, awaited by every caller: the host's stop and a dispose can come together, and the dispose must not free the token source under a stop still running
        lock (_stopLock) return _stopTask ??= StopCoreAsync(cancellationToken);
    }

    private readonly object _stopLock = new();
    private Task? _stopTask;

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        _subscription?.Dispose();
        _subscription = null;
        _changeSubscription?.Dispose();
        _changeSubscription = null;
        _checkTimer?.Dispose();
        _refreshTimer?.Dispose();
        _checkTimer = _refreshTimer = null;
        await _cts.CancelAsync();
        _queue.Writer.TryComplete();
        while (_queue.Reader.TryRead(out _))
        {
        }
        lock (_gate)
        {
            _pending.Clear();
            _stale.Clear();
        }
        try
        {
            if (_writer != null) await _writer.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        await WhenIdleAsync();
        string[] flowIds;
        lock (_jobsLock) flowIds = [.. _jobs.Keys];
        foreach (var flowId in flowIds) RemoveJob(flowId);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
        _drain.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private void Track(Task task)
    {
        _tracked[task] = 0;
        task.ContinueWith(t =>
        {
            _ = t.Exception;
            _tracked.TryRemove(t, out _);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Completes when no background task (a check, a sync, a counter refresh, an audit) is running (tests and shutdown).</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            var tasks = _tracked.Keys.ToArray();
            if (tasks.Length == 0) return;
            await Task.WhenAll(tasks.Select(t => t.ContinueWith(static _ => { }, CancellationToken.None)));
        }
    }

    // ------------------------------------------------------------------ the index

    private void OnCheckTimer()
    {
        int tick;
        lock (_gate)
        {
            if (_stopped || _checkRunning) return;
            _checkRunning = true;
            tick = ++_ticks;
        }
        Track(Task.Run(async () =>
        {
            try
            {
                await CheckAsync(tick);
            }
            finally
            {
                lock (_gate) _checkRunning = false;
            }
        }));
    }

    /// <summary>Every 15 s: one query for the change stamp, a rebuild only when it moved; a full reconcile every 5 minutes.</summary>
    private async Task CheckAsync(int tick)
    {
        var every = Math.Max(1, (int)Math.Round(_options.FullReconcile.TotalMilliseconds / _options.IndexCheck.TotalMilliseconds));
        try
        {
            if (tick % every == 0)
            {
                await SyncAsync();
                return;
            }
            string[] known;
            lock (_gate) known = [.. _counts.Keys];
            await RefreshCountsAsync(known);
            var stamp = await _store.ChangeStampAsync(_cts.Token);
            if (_stamp == null || stamp != _stamp) await SyncAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn("checking the trigger index", ex);
        }
    }

    /// <summary>Rebuilds the index from the store and reconciles the schedule jobs (only those that changed). Concurrent calls are merged.</summary>
    public Task SyncAsync()
    {
        lock (_syncLock)
        {
            if (_syncRunning)
            {
                _syncAgain = true;
                return _syncTask!;
            }
            _syncRunning = true;
            var task = Task.Run(SyncLoopAsync);
            _syncTask = task;
            Track(task);
            return task;
        }
    }

    private async Task SyncLoopAsync()
    {
        while (true)
        {
            lock (_syncLock) _syncAgain = false;
            try
            {
                // The stamp first: a change made while the rows are read is seen by the next check
                var stamp = await _store.ChangeStampAsync(_cts.Token);
                var rows = await _store.ListTriggerFlowsAsync(_cts.Token);
                var plugins = await PluginTriggersAsync(rows);
                if (!_stopped)
                {
                    Index.Rebuild(rows, _options.Expressions, plugins);
                    foreach (var row in rows) if (row.HasTriggerError) _withError[row.Id] = true;
                    _stamp = stamp;
                    ReconcileJobs();
                    foreach (var (flowId, entry) in Index.BadFilters)
                        _options.Logger?.LogWarning("flows: flow {Name} ({FlowId}): its trigger filter does not parse: {Message}", entry.Name, flowId, entry.Message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn("re-syncing the triggers", ex);
            }
            catch (OperationCanceledException)
            {
            }
            lock (_syncLock)
            {
                if (!_syncAgain || _stopped)
                {
                    _syncRunning = false;
                    return;
                }
            }
        }
    }

    /// <summary>The trigger configs of the flows whose trigger type a plugin added, read from the published version once per version.</summary>
    private readonly Dictionary<string, JsonObject> _pluginConfigs = new(StringComparer.Ordinal);

    private async Task<IReadOnlyDictionary<string, PluginTrigger>> PluginTriggersAsync(IReadOnlyList<FlowTriggerRow> rows)
    {
        var found = new Dictionary<string, PluginTrigger>(StringComparer.Ordinal);
        if (_options.StepType == null) return found;
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var step = _options.StepType(row.Trigger.Type);
            if (step?.EventTrigger == null || !(step.Available?.Invoke() ?? true)) continue;
            var key = $"{row.Id}:{row.PublishedVersion}";
            wanted.Add(key);
            if (!_pluginConfigs.TryGetValue(key, out var config))
            {
                var version = await _store.GetVersionAsync(row.Id, row.PublishedVersion, _cts.Token);
                var node = (version?.Definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => FlowModel.Text(n, "id") == FlowModel.TriggerNodeId);
                _pluginConfigs[key] = config = node?["config"] as JsonObject ?? new JsonObject();
            }
            found[row.Id] = new PluginTrigger(step, config);
        }
        foreach (var key in _pluginConfigs.Keys.ToList()) if (!wanted.Contains(key)) _pluginConfigs.Remove(key);
        return found;
    }

    // ------------------------------------------------------------------ events

    /// <summary>
    /// The batch handler of the group <c>flows.triggers</c>: matches each event against the index, queues the starts and returns when they are stored. A failure of the store
    /// throws, so the transport delivers the batch again; the dedup key of a run makes the repeat start nothing twice (contract 21.4).
    /// </summary>
    private async Task OnEventsAsync(IReadOnlyList<CliEvent> events, CancellationToken ct)
    {
        // A handler that is stopping throws, so the group delivers the batch again; returning would acknowledge events nobody acted on
        if (_stopped) throw new OperationCanceledException("the flow triggers are stopping");
        List<PendingStart>? mine = null;
        var catalog = _options.Catalog?.Invoke();
        foreach (var e in events)
        {
            var matches = Index.Match(e.Type);
            if (matches.Count == 0) continue;
            var declared = catalog?.Find(e.Type);
            // A type that never starts automation (triggers: false, a single user's) starts nothing
            if (declared != null && (!CliEventPolicy.Triggers(declared) || !CliEventPolicy.TriggerRequirement(declared).Ok)) continue;
            var need = CliEventPolicy.TriggerRequirement(declared).Permission;
            JsonObject? json = null;
            foreach (var trigger in matches)
            {
                // The order of a plugin trigger (spec 19.2): the cheap prefilter, then the permission of the event, then admission, then accept. An event the prefilter
                // rejects is none of the flow's business: it is neither counted nor logged as refused for a missing permission
                if (!PassesPrefilter(trigger, e)) continue;
                // A type whose audience names a permission starts only a flow that holds it
                if (need != null && !await HoldsAsync(trigger.Row, need, e.Type, ct))
                {
                    if (trigger.Plugin != null) _ = RecordErrorAsync(trigger.Id, FlowGuardRules.EventPermissionRefusal(need).Message, "forbidden");
                    continue;
                }
                var start = Consider(trigger, e, ref json);
                if (start != null) (mine ??= []).Add(start);
                // One event can start a run of every flow: write as the queue fills, so it never reaches its bound
                if (_queue.Reader.Count >= _options.BatchSize) await DrainAsync(ct);
            }
        }
        if (mine == null) return;
        // The runs are written before this returns: the transport keeps the events until they are
        await DrainAsync(ct);
        await Task.WhenAll(mine.Select(s => s.Done.Task));
    }

    private readonly ConcurrentDictionary<(string FlowId, int Version), IReadOnlyList<string>> _permissions = new();
    private readonly ConcurrentDictionary<string, long> _skippedLogged = new();

    /// <summary>Whether the published version of the flow holds <paramref name="permission"/>; a failed read is not remembered (the batch is delivered again).</summary>
    private async Task<IReadOnlyList<string>> PermissionsOfAsync(string flowId, int publishedVersion, CancellationToken ct)
    {
        var key = (flowId, publishedVersion);
        if (!_permissions.TryGetValue(key, out var held))
        {
            var version = await _store.GetVersionAsync(flowId, publishedVersion, ct);
            held = version?.Definition["permissions"] is JsonArray list ? [.. list.Select(p => FlowExpression.IsString(p, out var text) ? text : "").Where(t => t.Length > 0)] : [];
            if (_permissions.Count > 1000) _permissions.Clear();
            _permissions[key] = held;
        }
        return held;
    }

    private async Task<bool> HoldsAsync(FlowTriggerRow row, string permission, string type, CancellationToken ct)
    {
        var held = await PermissionsOfAsync(row.Id, row.PublishedVersion, ct);
        if (CliPermissionMatcher.HasPermission(held, permission)) return true;
        Interlocked.Increment(ref _dropped);
        if (_skippedLogged.TryAdd($"{row.Id}:{type}", Minute)) _options.Logger?.LogWarning("flows: {Name} is not started by {Type}: the event carries data only {Permission} may read, add it to the flow's permissions", row.Name, type, permission);
        return false;
    }

    private static string? DataText(IReadOnlyDictionary<string, object?> data, string key) => data.TryGetValue(key, out var v) ? v switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
        JsonValue value when value.TryGetValue<string>(out var s) => s,
        _ => null,
    } : null;

    internal static string EventTime(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc) : timestamp.ToUniversalTime();
        return FlowTime.Iso(new DateTimeOffset(utc));
    }

    /// <summary><c>{ event, data, id, timestamp, source }</c>: what a filter reads and what the run's trigger keeps.</summary>
    internal static JsonObject EventJson(CliEvent e)
    {
        var data = FlowExpression.WholeNumbers(JsonSerializer.SerializeToNode(e.Data, DataJson)) as JsonObject ?? new JsonObject();
        return new JsonObject { ["event"] = e.Type, ["data"] = data, ["id"] = e.Id, ["timestamp"] = EventTime(e.Timestamp), ["source"] = e.Source };
    }

    /// <summary>The synchronous, pure test a plugin's trigger type gives (<see cref="FlowEventTriggerSpec.Matches"/>); a trigger without one, and a prefilter that throws, decide as "no".</summary>
    private static bool PassesPrefilter(EventTriggerEntry trigger, CliEvent e)
    {
        if (trigger.Plugin?.Step.EventTrigger?.Matches is not { } prefilter) return true;
        try
        {
            return prefilter(e, trigger.Plugin.Config, new FlowIdentity(trigger.Id, trigger.Name));
        }
        catch
        {
            return false;
        }
    }

    private PendingStart? Consider(EventTriggerEntry trigger, CliEvent e, ref JsonObject? json)
    {
        // A flow never starts from its own run events
        if (e.Type.StartsWith("flow:run-", StringComparison.Ordinal) && DataText(e.Data, "flowId") == trigger.Id) return null;
        if (trigger.Filter != null)
        {
            try
            {
                json ??= EventJson(e);
                if (!FlowExpression.IsTruthy(FlowExpression.Evaluate(trigger.Filter, json))) return null;
            }
            catch
            {
                return null;
            }
        }
        var hops = e.Hops;
        var maxHops = trigger.Plugin?.Step.EventTrigger?.MaxHops ?? MaxTriggerHops;
        if (hops >= maxHops)
        {
            Refuse(trigger.Row, e, maxHops);
            return null;
        }
        json ??= EventJson(e);
        lock (_gate)
        {
            if (!Admit(trigger.Row)) return null;
            var payload = new JsonObject { ["kind"] = "event" };
            foreach (var (key, value) in json) payload[key] = value?.DeepClone();
            var run = NewRun(trigger.Row, FlowTime.Iso(_time.GetUtcNow()), $"event:{trigger.Id}:{e.Id}", payload, json["data"]?.DeepClone(), e.CorrelationId ?? Guid.NewGuid().ToString(), hops);
            var start = new PendingStart(trigger.Id, run, trigger.Plugin != null ? trigger : null, trigger.Plugin != null ? e : null);
            if (!_queue.Writer.TryWrite(start))
            {
                Drop(trigger.Id, trigger.Name);
                return null;
            }
            _pending[trigger.Id] = _pending.GetValueOrDefault(trigger.Id) + 1;
            var size = _queue.Reader.Count;
            if (size > _peakPending) _peakPending = size;
            return start;
        }
    }

    /// <summary><c>overlap: skip</c> and <c>maxQueued</c> against the counters (the store's counts as of the last batch plus the starts still queued here). Under the gate.</summary>
    private bool Admit(FlowTriggerRow trigger)
    {
        var c = _counts.GetValueOrDefault(trigger.Id) ?? new FlowRunCounts(0, 0);
        var waiting = _pending.GetValueOrDefault(trigger.Id);
        var (maxConcurrent, overlap, maxQueued) = (trigger.Limits.MaxConcurrentRuns, trigger.Limits.Overlap, trigger.Limits.MaxQueued);
        if ((overlap == "skip" && c.Queued + c.Active + waiting >= maxConcurrent) || c.Queued + waiting >= maxQueued)
        {
            // The counters only ever fall when the store says so: look again soon, so a finished run frees its slot
            ScheduleCountRefresh(trigger.Id);
            Drop(trigger.Id, trigger.Name);
            return false;
        }
        return true;
    }

    private static FlowRunRecord NewRun(FlowTriggerRow trigger, string now, string dedupKey, JsonObject payload, JsonNode? input, string correlationId, int hops)
    {
        var state = FlowRunRecord.EmptyState();
        state["tokens"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["nodeId"] = FlowModel.TriggerNodeId, ["visit"] = 1, ["attempt"] = 1 });
        return new FlowRunRecord
        {
            Id = Guid.NewGuid().ToString(), FlowId = trigger.Id, FlowName = trigger.Name, FlowVersion = trigger.PublishedVersion, Status = FlowRunStatuses.Queued, CorrelationId = correlationId, Hops = hops,
            CreatedAt = now, Trigger = payload, Input = input, State = state, DedupKey = dedupKey,
        };
    }

    // ------------------------------------------------------------------ counters

    private void ScheduleCountRefresh(string flowId)
    {
        _stale.Add(flowId);
        if (_refreshTimer != null || _stopped) return;
        _refreshTimer = _time.CreateTimer(_ => OnRefreshTimer(), null, CountRefreshDelay, Timeout.InfiniteTimeSpan);
    }

    private void OnRefreshTimer()
    {
        string[] ids;
        lock (_gate)
        {
            _refreshTimer?.Dispose();
            _refreshTimer = null;
            ids = [.. _stale];
            _stale.Clear();
        }
        if (_stopped || ids.Length == 0) return;
        Track(Task.Run(() => RefreshCountsAsync(ids)));
    }

    private async Task RefreshCountsAsync(IReadOnlyCollection<string> flowIds)
    {
        if (flowIds.Count == 0) return;
        try
        {
            var fresh = await _store.RunCountsAsync(flowIds, _cts.Token);
            lock (_gate)
                foreach (var id in flowIds) _counts[id] = fresh.GetValueOrDefault(id) ?? new FlowRunCounts(0, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn("refreshing the run counters", ex);
        }
    }

    // ------------------------------------------------------------------ drops and refusals

    private long Minute => _time.GetUtcNow().ToUnixTimeMilliseconds() / 60_000;

    /// <summary>Counts a dropped start per flow (hourly window).</summary>
    private void Drop(string flowId, string name)
    {
        Interlocked.Increment(ref _dropped);
        lock (_gate)
        {
            if (!_drops.TryGetValue(flowId, out var entry)) _drops[flowId] = entry = new DropEntry(name);
            entry.Name = name;
            var minute = Minute;
            entry.Buckets[minute] = entry.Buckets.GetValueOrDefault(minute) + 1;
        }
    }

    private void Refuse(FlowTriggerRow trigger, CliEvent e, int maxHops = MaxTriggerHops)
    {
        Interlocked.Increment(ref _dropped);
        var minute = Minute;
        lock (_gate)
        {
            if (_refusedAt.TryGetValue(trigger.Id, out var at) && at == minute) return;
            _refusedAt[trigger.Id] = minute;
        }
        if (_options.Audit == null) return;
        var entry = new AuditEntry
        {
            Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(), Event = "flows.trigger.refused", Username = "flows", Actor = "flows", Target = $"flow:{trigger.Name}",
            Details = $"Refused {e.Type}: it is {e.Hops} events deep (at most {maxHops - 1})",
            Properties = new() { ["flowId"] = trigger.Id, ["event"] = e.Type, ["eventId"] = e.Id, ["hops"] = e.Hops },
        };
        Track(Task.Run(async () =>
        {
            try
            {
                await _options.Audit(entry, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Warn("auditing a refused trigger", ex);
            }
        }));
    }

    /// <summary>One "needs attention" item per flow that dropped starts in the last hour, one per unusable trigger.</summary>
    public IReadOnlyList<CliAttentionItem> AttentionItems()
    {
        var now = _time.GetUtcNow();
        var minute = now.ToUnixTimeMilliseconds() / 60_000;
        var items = new List<CliAttentionItem>();
        lock (_gate)
        {
            foreach (var flowId in _drops.Keys.ToList())
            {
                var entry = _drops[flowId];
                var total = 0;
                foreach (var (bucket, n) in entry.Buckets.ToList())
                {
                    if (bucket <= minute - 60) entry.Buckets.Remove(bucket);
                    else total += n;
                }
                if (total == 0)
                {
                    _drops.Remove(flowId);
                    continue;
                }
                items.Add(new CliAttentionItem
                {
                    Id = $"flows.dropped:{flowId}", Level = CliAttentionLevels.Warning, Source = "flows",
                    Title = $"{entry.Name} dropped {total.ToString("N0", CultureInfo.InvariantCulture)} starts in the last hour",
                    Detail = "Its queue limit (maxQueued), its overlap setting or the start queue was full", Count = total, Time = now, Path = $"/flows/{Uri.EscapeDataString(entry.Name)}",
                });
            }
        }
        foreach (var (flowId, entry) in Index.BadFilters)
            items.Add(new CliAttentionItem
            {
                Id = $"flows.filter:{flowId}", Level = CliAttentionLevels.Error, Source = "flows", Title = $"{entry.Name}: the trigger filter does not parse",
                Detail = $"{entry.Message}. The trigger is switched off until the filter is fixed.", Path = $"/flows/{Uri.EscapeDataString(entry.Name)}",
            });
        if (_options.Jobs == null)
            foreach (var row in Index.ScheduleRows())
                items.Add(new CliAttentionItem
                {
                    Id = $"flows.schedule:{row.Id}", Level = CliAttentionLevels.Warning, Source = "flows", Title = $"{row.Name}: its schedule trigger is not running",
                    Detail = "The jobs plugin is not installed, so schedule triggers are unavailable", Path = $"/flows/{Uri.EscapeDataString(row.Name)}",
                });
        return items;
    }

    // ------------------------------------------------------------------ the writer

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct))
            {
                // A burst arrives as many events: wait a moment so it leaves as a few batches
                await Task.Delay(_options.WriterCoalesce, _time, ct);
                await DrainAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Warn("the start writer", ex);
        }
    }

    /// <summary>Inserts the queued starts in batches (one <see cref="IFlowsStore.InsertRunsAsync"/> each), refreshes the counters of their flows, wakes the worker.</summary>
    private async Task DrainAsync(CancellationToken ct)
    {
        await _drain.WaitAsync(ct);
        try
        {
            while (!_stopped)
            {
                var batch = new List<PendingStart>();
                while (batch.Count < _options.BatchSize && _queue.Reader.TryRead(out var start)) batch.Add(start);
                if (batch.Count == 0) return;
                var flowIds = batch.Select(s => s.FlowId).Distinct().ToList();
                // The starts of a plugin's trigger type go through its `Accept`, which decides and gives the run's input; the others pass
                var accepted = await AcceptedAsync(batch, ct);
                try
                {
                    if (accepted.Count > 0) await _store.InsertRunsAsync([.. accepted.Select(s => s.Run)], ct);
                    foreach (var start in accepted) _options.Count?.Invoke(start.FlowId, CliEventSubscriberOutcome.Started);
                    await ClearErrorsAsync(accepted.Select(s => s.FlowId).Distinct());
                    foreach (var start in accepted) start.Done.TrySetResult();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Not dropped: the group delivers the events again and the dedup key makes the repeat harmless
                    Warn($"inserting {accepted.Count} runs", ex);
                    foreach (var start in accepted) _options.Count?.Invoke(start.FlowId, CliEventSubscriberOutcome.Failed);
                    foreach (var start in accepted) start.Done.TrySetException(ex);
                }
                await RefreshCountsAsync(flowIds);
                lock (_gate)
                {
                    foreach (var start in batch)
                    {
                        var left = _pending.GetValueOrDefault(start.FlowId, 1) - 1;
                        if (left > 0) _pending[start.FlowId] = left;
                        else _pending.Remove(start.FlowId);
                    }
                }
                _options.Wake?.Invoke();
            }
        }
        finally
        {
            _drain.Release();
        }
    }

    /// <summary>
    /// Asks the trigger type of each start that has one (<see cref="FlowEventTriggerSpec.Accept"/>): it decides, and gives the run's input. A start it refuses is finished here (nothing
    /// is stored for it). A failure of <c>Accept</c> starts nothing for that flow and never takes the other flows' starts of the batch with it (spec 19.1); a failure of the store
    /// (reading the flow's permissions) fails that start's delivery, so the events come again.
    /// </summary>
    private async Task<List<PendingStart>> AcceptedAsync(List<PendingStart> batch, CancellationToken ct)
    {
        if (!batch.Any(s => s.AcceptBy != null)) return batch;
        var kept = new List<PendingStart>();
        foreach (var start in batch)
        {
            if (start.AcceptBy is not { Plugin: { } plugin } entry || start.Event is not { } e)
            {
                kept.Add(start);
                continue;
            }
            IReadOnlyList<string> permissions;
            try
            {
                permissions = await PermissionsOfAsync(entry.Id, start.Run.FlowVersion, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Warn($"reading the permissions of {start.Run.FlowName}", ex);
                _options.Count?.Invoke(start.FlowId, CliEventSubscriberOutcome.Failed);
                start.Done.TrySetException(ex);
                continue;
            }
            try
            {
                var decided = await plugin.Step.EventTrigger!.Accept(e, plugin.Config, new FlowTriggerFlow(entry.Id, entry.Name, permissions), ct);
                if (decided == null)
                {
                    start.Done.TrySetResult();
                    continue;
                }
                if (decided.Refused is { } refused)
                {
                    // A refusal the flow's owner must fix: shown on the flow (an admission refusal is no error)
                    _ = RecordErrorAsync(entry.Id, refused.Message, refused.Code);
                    start.Done.TrySetResult();
                    continue;
                }
                var payload = new JsonObject { ["kind"] = "event" };
                foreach (var (key, value) in EventJson(e)) payload[key] = value?.DeepClone();
                payload["input"] = decided.Input?.DeepClone();
                start.Run = start.Run with { Input = decided.Input?.DeepClone(), Trigger = payload };
                kept.Add(start);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A trigger that cannot judge an event starts nothing for its flow; it never takes the other flows' starts of the batch with it
                TriggerFailed(entry, e, ex);
                start.Done.TrySetResult();
            }
        }
        // The slots of the starts that were not kept are released with the rest of the batch below
        return kept;
    }

    /// <summary>A trigger error of a flow is written at most this often.</summary>
    private static readonly TimeSpan ErrorWriteEvery = TimeSpan.FromSeconds(60);

    /// <summary>Flows whose stored trigger error this process knows of (from the index and from its own writes): only they are cleared when a run starts, so a flow without an error costs no statement.</summary>
    private readonly ConcurrentDictionary<string, bool> _withError = new(StringComparer.Ordinal);

    /// <summary>When this process last tried to store an error for a flow: a busy stream does not even ask the store more than once a minute.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _errorTried = new(StringComparer.Ordinal);

    /// <summary>
    /// Stores a trigger error with the flow, never more than once a minute per flow: this process checks its own clock, the store checks the stored <c>At</c>, so several copies write no more often
    /// than one. A failure of the store is logged.
    /// </summary>
    public async Task RecordErrorAsync(string flowId, string message, string? code = null)
    {
        var now = _time.GetUtcNow();
        if (_errorTried.TryGetValue(flowId, out var tried) && now - tried < ErrorWriteEvery) return;
        _errorTried[flowId] = now;
        _withError[flowId] = true;
        try
        {
            await _store.RecordTriggerErrorAsync(flowId, new FlowTriggerError(message, FlowTime.Iso(now), code), ErrorWriteEvery);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn("storing the last trigger error", ex);
        }
    }

    /// <summary>Clears the stored trigger error of the flows this process knows have one (a run was started by their trigger).</summary>
    private async Task ClearErrorsAsync(IEnumerable<string> flowIds)
    {
        var known = flowIds.Where(_withError.ContainsKey).ToList();
        if (known.Count == 0) return;
        foreach (var id in known)
        {
            _withError.TryRemove(id, out _);
            _errorTried.TryRemove(id, out _);
        }
        try
        {
            await _store.ClearTriggerErrorAsync(known);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn("clearing the last trigger error", ex);
        }
    }

    private void TriggerFailed(EventTriggerEntry entry, CliEvent e, Exception ex)
    {
        _ = RecordErrorAsync(entry.Id, ex.Message, "error");
        _options.Count?.Invoke(entry.Id, CliEventSubscriberOutcome.Failed);
        if (_skippedLogged.TryAdd($"accept:{entry.Id}:{ex.Message}", Minute)) _options.Logger?.LogWarning("flows: the trigger of {Name} on {Type} failed: {Message}", entry.Name, e.Type, ex.Message);
    }

    /// <summary>Completes when the queue is empty and the writer is idle (tests and shutdown).</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        while (_queue.Reader.Count > 0 && !_stopped)
        {
            await DrainAsync(ct);
        }
        // A batch the writer holds right now
        await _drain.WaitAsync(ct);
        _drain.Release();
    }

    // ------------------------------------------------------------------ schedules

    private sealed class ScheduleJob(FlowTriggers owner, string flowId, string name) : ICliJob
    {
        public async Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken)
        {
            var runId = await owner.FireAsync(flowId, cancellationToken);
            if (runId != null) context.Properties["runId"] = runId;
            context.Logger.Info(runId != null ? $"Flow {name} started run {runId}" : $"Flow {name}: no run started");
        }
    }

    private void ReconcileJobs()
    {
        var jobs = _options.Jobs;
        if (jobs == null) return;
        var wanted = Index.ScheduleRows().ToDictionary(r => r.Id, StringComparer.Ordinal);
        string[] known;
        lock (_jobsLock) known = [.. _jobs.Keys];
        foreach (var flowId in known.Where(id => !wanted.ContainsKey(id))) RemoveJob(flowId);
        foreach (var row in wanted.Values)
        {
            var cron = row.Trigger.Cron ?? "";
            var timeZone = row.Trigger.TimeZone;
            var state = $"{cron}|{timeZone ?? ""}|{row.Name}";
            string? current;
            lock (_jobsLock) current = _jobs.GetValueOrDefault(row.Id);
            if (current == state) continue;
            var id = ScheduleJobId(row.Id);
            try
            {
                // The registry has no update: a changed cron, time zone or name is a new registration under the same id
                if (current != null && jobs.IsRegistered(id)) jobs.Unregister(id);
                jobs.Register(new ScheduleJob(this, row.Id, row.Name), new CliJobOptions
                {
                    Id = id, Name = $"Flows: {row.Name}", Description = $"Runs the flow {row.Name} ({cron})", Group = "flows", Tags = ["flows", $"flow:{row.Name}"],
                    Schedule = cron, TimeZone = string.IsNullOrEmpty(timeZone) ? null : timeZone, MaxRetries = 0, OverlapPolicy = JobOverlapPolicy.Skip, Enabled = true,
                });
                lock (_jobsLock) _jobs[row.Id] = state;
            }
            catch (Exception ex)
            {
                Warn($"registering job {id}", ex);
            }
        }
    }

    private void RemoveJob(string flowId)
    {
        try
        {
            var id = ScheduleJobId(flowId);
            if (_options.Jobs is { } jobs && jobs.IsRegistered(id)) jobs.Unregister(id);
        }
        catch (Exception ex)
        {
            Warn($"unregistering job {ScheduleJobId(flowId)}", ex);
        }
        lock (_jobsLock) _jobs.Remove(flowId);
    }

    /// <summary>The schedule's job body: queues a run of the published version, once per occurrence even when two instances fire. Answers the run id, or null when no run was started.</summary>
    public async Task<string?> FireAsync(string flowId, CancellationToken ct = default)
    {
        var row = Index.Get(flowId);
        if (row == null || _stopped) return null;
        var now = _time.GetUtcNow();
        var scheduledAt = FlowTime.Iso(new DateTimeOffset(now.UtcDateTime.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero));
        var counts = (await _store.RunCountsAsync([flowId], ct)).GetValueOrDefault(flowId) ?? new FlowRunCounts(0, 0);
        var limits = row.Limits;
        if ((limits.Overlap == "skip" && counts.Queued + counts.Active >= limits.MaxConcurrentRuns) || counts.Queued >= limits.MaxQueued)
        {
            Drop(row.Id, row.Name);
            return null;
        }
        // The fixed input of the trigger is in the published document: one read per occurrence (a schedule fires rarely)
        var published = await _store.GetVersionAsync(flowId, row.PublishedVersion, ct);
        var fixedInput = ((published?.Definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => FlowModel.Text(n, "id") == FlowModel.TriggerNodeId)?["config"] as JsonObject)?["input"] as JsonObject;
        JsonObject InputWithScheduledAt()
        {
            var input = fixedInput == null ? new JsonObject() : (JsonObject)fixedInput.DeepClone();
            input["scheduledAt"] = scheduledAt;
            return input;
        }
        var run = NewRun(row, FlowTime.Iso(now), $"schedule:{flowId}:{scheduledAt}", new JsonObject { ["kind"] = "schedule", ["scheduledAt"] = scheduledAt, ["input"] = InputWithScheduledAt() }, InputWithScheduledAt(), Guid.NewGuid().ToString(), 0);
        if (!await _store.InsertRunAsync(run, ct)) return null;
        _options.Wake?.Invoke();
        return run.Id;
    }

    private void Warn(string what, Exception ex) => _options.Logger?.LogWarning("flows: {What}: {Message}", what, ex.Message);
}

/// <summary>"Needs attention" from the triggers: starts dropped in the last hour, trigger filters that do not parse, schedule triggers without the jobs plugin.</summary>
internal sealed class FlowsAttentionProvider(IServiceProvider services) : ICliAttentionProvider
{
    public string Source => "flows";

    public Task<IReadOnlyList<CliAttentionItem>> GetAsync(CancellationToken cancellationToken)
    {
        var items = new List<CliAttentionItem>();
        // The memory store: flows and runs are lost on a restart
        if ((services.GetService(typeof(IFlowsStore)) as IFlowsStore)?.Kind == "memory")
            items.Add(new CliAttentionItem
            {
                Id = "flows.memory", Level = CliAttentionLevels.Warning, Source = "flows", Title = "Flows are kept in memory and are lost on restart",
                Detail = "Add the flows-efcore plugin (or a store) to keep flows and their runs.",
            });
        items.AddRange((services.GetService(typeof(FlowTriggers)) as FlowTriggers)?.AttentionItems() ?? []);
        // Definition sources that failed their last load
        items.AddRange((services.GetService(typeof(FlowSources)) as FlowSources)?.Attention() ?? []);
        return Task.FromResult<IReadOnlyList<CliAttentionItem>>(items);
    }
}
