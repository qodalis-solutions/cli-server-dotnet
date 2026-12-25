using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Expressions;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// <c>control.waitForEvent</c> (contract section 7d): the waiting runs are indexed by event type in memory, so an event costs a map lookup and, only for a match, one
/// signal (a store write). The index is rebuilt at start from the waiting step rows (their output says what each run waits for).
/// </summary>
public sealed class FlowEventWaiters : IAsyncDisposable
{
    private sealed class Waiter
    {
        public required string RunId { get; init; }
        public required string NodeId { get; init; }
        public required int Visit { get; init; }
        public required string Pattern { get; init; }
        public FlowExpressionNode? Filter { get; init; }
        public string? FilterText { get; init; }

        /// <summary>Event paths and the values they must equal (rendered when the wait started).</summary>
        public IReadOnlyList<(string[] Path, JsonNode? Value)>? Match { get; init; }

        /// <summary>The deadline: after it the run leaves by <c>timeout</c> on its own and the waiter is dropped.</summary>
        public required DateTimeOffset Until { get; init; }

        public int Tries;
    }

    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2)];

    private readonly Func<FlowsService> _service;
    private readonly IFlowsStore _store;
    private readonly ICliEventBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<Waiter>> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<Waiter>> _namespaces = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private IDisposable? _subscription;
    private ITimer? _timer;
    private bool _disposed;

    public FlowEventWaiters(Func<FlowsService> service, IFlowsStore store, ICliEventBus bus, TimeProvider? time = null, ILogger? logger = null)
    {
        _service = service;
        _store = store;
        _bus = bus;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The number of runs waiting (tests).</summary>
    public int Size
    {
        get
        {
            lock (_gate) return _exact.Values.Sum(s => s.Count) + _namespaces.Values.Sum(s => s.Count);
        }
    }

    /// <summary>Deliveries to runs still in flight (tests wait for it).</summary>
    public int Pending => _background.Count;

    /// <summary>The executor of the step type.</summary>
    public Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Execute => (ctx, _) => Task.FromResult(Wait(ctx));

    private FlowStepResult Wait(FlowStepContext ctx)
    {
        var c = ctx.Config;
        var pattern = FlowExpression.IsString(c["event"], out var e) ? e : "";
        if (FlowModel.ParseDuration(c["timeout"]) is not { } ms) throw new FlowStepException("config_error", "timeout must be a duration such as 30s, 5m or 2d");
        if (ms > FlowControlSteps.MaxWaitMs) throw new FlowStepException("config_error", "a wait is at most 30 days");
        var filter = FlowExpression.IsString(c["filter"], out var f) && f.Trim().Length > 0 ? f : null;
        var match = c["match"] is JsonObject m && m.Count > 0 ? m : null;
        var until = ctx.Now().AddMilliseconds(ms);
        Add(new Waiter
        {
            RunId = ctx.RunId, NodeId = ctx.NodeId, Visit = Math.Max(ctx.Visit, 1), Pattern = pattern,
            Filter = filter != null ? FlowExpression.Parse(filter) : null, FilterText = filter, Match = match != null ? MatchEntries(match) : null, Until = until,
        });
        var note = new JsonObject { ["event"] = pattern };
        if (filter != null) note["filter"] = filter;
        if (match != null) note["match"] = match.DeepClone();
        return FlowStepResult.WaitForSignal(FlowTime.Iso(until), note);
    }

    private static List<(string[] Path, JsonNode? Value)> MatchEntries(JsonObject match) =>
        [.. match.Select(p => (Path: (p.Key.StartsWith("event.", StringComparison.Ordinal) ? p.Key[6..] : p.Key).Split('.'), Value: p.Value?.DeepClone()))];

    private static JsonNode? ValueAt(JsonNode? root, string[] path)
    {
        var node = root;
        foreach (var key in path)
        {
            if (node is JsonObject o) node = o[key];
            else return null;
        }
        return node;
    }

    /// <summary>Equal values; two scalars of different types (a number and its text) are equal when their text is. No expression is evaluated.</summary>
    private static bool SameValue(JsonNode? a, JsonNode? b, bool aFound)
    {
        if (!aFound) return false;
        if (a is JsonObject or JsonArray && b is JsonObject or JsonArray) return FlowExpression.CompactJson(a) == FlowExpression.CompactJson(b);
        if (a == null || b == null || a is JsonObject or JsonArray || b is JsonObject or JsonArray) return a == null && b == null;
        return FlowExpression.ToText(a) == FlowExpression.ToText(b);
    }

    private static bool Exists(JsonNode? root, string[] path)
    {
        var node = root;
        foreach (var key in path)
        {
            if (node is JsonObject o && o.ContainsKey(key)) node = o[key];
            else return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ the index

    private HashSet<Waiter> Bucket(string pattern)
    {
        var ns = pattern.EndsWith(":*", StringComparison.Ordinal);
        var map = ns ? _namespaces : _exact;
        var key = ns ? pattern[..^1] : pattern;
        if (!map.TryGetValue(key, out var set)) map[key] = set = [];
        return set;
    }

    private void Add(Waiter waiter)
    {
        lock (_gate)
        {
            // A visit registers once (a retry of the step must not double it)
            var set = Bucket(waiter.Pattern);
            set.RemoveWhere(w => w.RunId == waiter.RunId && w.NodeId == waiter.NodeId && w.Visit == waiter.Visit);
            set.Add(waiter);
        }
    }

    private void Remove(Waiter waiter)
    {
        lock (_gate) Bucket(waiter.Pattern).Remove(waiter);
    }

    /// <summary>Reads the waiting step rows (their output says what each run waits for), then listens to the bus and sweeps the expired waiters every minute.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        try
        {
            await RebuildAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning("flows: the runs waiting for events could not be read: {Message}", ex.Message);
        }
        if (_disposed) return;
        _subscription = _bus.Subscribe("*", (e, _) =>
        {
            OnEvent(e);
            return Task.CompletedTask;
        });
        _timer = _time.CreateTimer(_ => Sweep(), null, SweepEvery, SweepEvery);
    }

    private async Task RebuildAsync(CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            var runs = await _store.ListRunsAsync(new FlowRunQuery { Status = [FlowRunStatuses.Waiting], Paging = new FlowPageRequest(page, 100) }, ct);
            foreach (var run in runs.Items)
            {
                var steps = await _store.ListStepsAsync(run.Id, new FlowPageRequest(1, 100), ct);
                foreach (var row in steps.Items)
                {
                    if (row.Type != "control.waitForEvent" || row.Status != FlowRunStepStatuses.Waiting || row.Output is not JsonObject note || !FlowExpression.IsString(note["event"], out var pattern)) continue;
                    var full = await _store.GetRunAsync(run.Id, ct);
                    var until = full?.WakeAt != null ? FlowEngine.ParseIso(full.WakeAt) : _time.GetUtcNow().AddMilliseconds(FlowControlSteps.MaxWaitMs);
                    try
                    {
                        var filter = FlowExpression.IsString(note["filter"], out var f) ? f : null;
                        Add(new Waiter
                        {
                            RunId = run.Id, NodeId = row.NodeId, Visit = row.Visit, Pattern = pattern, Filter = filter != null ? FlowExpression.Parse(filter) : null, FilterText = filter,
                            Match = note["match"] is JsonObject m ? MatchEntries(m) : null, Until = until,
                        });
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning("flows: not waiting for events in run {Run}: {Message}", run.Id, ex.Message);
                    }
                }
            }
            if (page * 100 >= runs.Total) break;
        }
    }

    // ------------------------------------------------------------------ events

    private void OnEvent(CliEvent e)
    {
        if (_disposed) return;
        List<Waiter> candidates;
        lock (_gate)
        {
            if (_exact.Count == 0 && _namespaces.Count == 0) return;
            candidates = _exact.TryGetValue(e.Type, out var exact) ? [.. exact] : [];
            var colon = e.Type.IndexOf(':');
            if (colon > 0 && _namespaces.TryGetValue(e.Type[..(colon + 1)], out var ns)) candidates.AddRange(ns);
        }
        if (candidates.Count == 0) return;
        var now = _time.GetUtcNow();
        JsonObject? json = null;
        foreach (var waiter in candidates)
        {
            if (waiter.Until <= now)
            {
                Remove(waiter);
                continue;
            }
            json ??= Describe(e);
            if (waiter.Match != null && !waiter.Match.All(m => SameValue(ValueAt(json, m.Path), m.Value, Exists(json, m.Path)))) continue;
            if (waiter.Filter != null)
            {
                try
                {
                    var root = new JsonObject { ["event"] = json.DeepClone(), ["data"] = json["data"]?.DeepClone(), ["id"] = e.Id, ["timestamp"] = json["timestamp"]?.DeepClone(), ["source"] = e.Source };
                    if (!FlowExpression.IsTruthy(FlowExpression.Evaluate(waiter.Filter, root))) continue;
                }
                catch
                {
                    continue;
                }
            }
            Deliver(waiter, json);
        }
    }

    /// <summary><c>{ type, id, data, timestamp, source }</c>.</summary>
    private static JsonObject Describe(CliEvent e)
    {
        var data = JsonSerializer.SerializeToNode(e.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web)) as JsonObject ?? new JsonObject();
        return new JsonObject { ["type"] = e.Type, ["id"] = e.Id, ["data"] = data, ["timestamp"] = FlowTriggers.EventTime(e.Timestamp), ["source"] = e.Source };
    }

    private void Deliver(Waiter waiter, JsonObject json)
    {
        Remove(waiter);
        Track(Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var result = new FlowSignalResult("out", new JsonObject { ["event"] = json.DeepClone() });
                    if (await _service().SignalAsync(waiter.RunId, waiter.NodeId, waiter.Visit, result, _cts.Token)) return;
                    if (_disposed || waiter.Tries >= RetryDelays.Length) return;
                    // The run may still be parking its step: try again shortly while it is alive
                    var run = await _store.GetRunAsync(waiter.RunId, _cts.Token);
                    if (run == null || FlowRunStatuses.Finished.Contains(run.Status)) return;
                    await Task.Delay(RetryDelays[waiter.Tries++], _time, _cts.Token);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("flows: delivering {Type} to run {Run}: {Message}", json["type"], waiter.RunId, ex.Message);
            }
        }));
    }

    /// <summary>Drops the waiters whose deadline passed (their runs left by <c>timeout</c>).</summary>
    public void Sweep()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
            foreach (var map in new[] { _exact, _namespaces })
                foreach (var set in map.Values) set.RemoveWhere(w => w.Until <= now);
    }

    private void Track(Task task)
    {
        _background[task] = 0;
        task.ContinueWith(t => _background.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _subscription?.Dispose();
        _subscription = null;
        if (_timer != null) await _timer.DisposeAsync();
        _timer = null;
        await _cts.CancelAsync();
        await Task.WhenAll(_background.Keys.ToArray());
        lock (_gate)
        {
            _exact.Clear();
            _namespaces.Clear();
        }
        _cts.Dispose();
    }
}
