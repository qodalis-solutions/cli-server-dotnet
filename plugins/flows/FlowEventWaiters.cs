using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>
/// <c>control.waitForEvent</c> (contract sections 7d and 8): a wait is a row of the flows store (<c>FlowEventWaits</c>), written when the step parks, so any copy of the server
/// can resume the run. <c>flows.waits</c> is a batch group (<c>maxBatch</c> 200): for each batch it reads the waits whose type is one of the events' types in one query,
/// evaluates <c>match</c> and <c>filter</c>, checks the run's permissions against the type (a wait stores its run's permissions) and signals each matching run. No timer,
/// nothing in memory, nothing to rebuild at start. A wait can be satisfied by an event published shortly before the step began (queue latency).
/// </summary>
public sealed class FlowEventWaiters : IAsyncDisposable
{
    /// <summary>The group that resumes waiting runs.</summary>
    public const string Group = "flows.waits";

    private readonly Func<FlowsService> _service;
    private readonly IFlowsStore _store;
    private readonly ICliEventBus _bus;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly Func<ICliEventCatalog?>? _catalog;
    private readonly Action<string, CliEventSubscriberOutcome>? _count;
    private readonly Func<FlowStepRegistry?>? _registry;
    private readonly CancellationTokenSource _cts = new();
    private IDisposable? _subscription;
    private int _running;
    private bool _disposed;

    public FlowEventWaiters(Func<FlowsService> service, IFlowsStore store, ICliEventBus bus, TimeProvider? time = null, ILogger? logger = null, Func<ICliEventCatalog?>? catalog = null,
        Action<string, CliEventSubscriberOutcome>? count = null, Func<FlowStepRegistry?>? registry = null)
    {
        _registry = registry;
        _service = service;
        _store = store;
        _bus = bus;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _catalog = catalog;
        _count = count;
    }

    /// <summary>Tells the subscribers service what an event did to the flow of a run (one store read, only when something listens); counting never fails a delivery.</summary>
    private async Task CountRunAsync(string runId, CliEventSubscriberOutcome outcome)
    {
        if (_count == null) return;
        try
        {
            if (await _store.GetRunAsync(runId, CancellationToken.None) is { } run) _count(run.FlowId, outcome);
        }
        catch
        {
            // counting never fails a delivery
        }
    }

    /// <summary>
    /// The event waits of one visit of a plugin's step (<see cref="FlowStepContext.Events"/>): <c>WaitAsync</c> writes one row per event type in one write (replacing the visit's
    /// earlier rows), <c>ClearAsync</c> drops them. The rows are judged by <see cref="FlowStepType.ResolveWait"/> of the step type when an event arrives.
    /// </summary>
    public IFlowStepEvents EventsFor(string runId, string nodeId, int visit, string stepType, FlowIdentity flow, IReadOnlyList<string> permissions, Func<DateTimeOffset> now) =>
        new StepEvents(this, runId, nodeId, Math.Max(visit, 1).ToString(System.Globalization.CultureInfo.InvariantCulture), stepType, flow, permissions, now);

    private sealed class StepEvents(FlowEventWaiters owner, string runId, string nodeId, string tokenId, string stepType, FlowIdentity flow, IReadOnlyList<string> permissions, Func<DateTimeOffset> now) : IFlowStepEvents
    {
        public async Task WaitAsync(IReadOnlyList<FlowEventWaitSpec> specs, string until, JsonNode? data = null, CancellationToken cancellationToken = default)
        {
            if (!DateTimeOffset.TryParse(until, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var deadline))
                throw new FlowStepException("config_error", "until must be an ISO time");
            var createdAt = FlowTime.Iso(now());
            var rows = new List<FlowEventWaitRow>();
            foreach (var spec in specs)
            {
                if (string.IsNullOrEmpty(spec.Event) || spec.Event.Contains('*')) throw new FlowStepException("config_error", $"an event wait names one event type, not a pattern ({spec.Event})");
                var info = new JsonObject { ["until"] = FlowTime.Iso(deadline), ["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode)JsonValue.Create(p)!)]) };
                if (spec.Match is { Count: > 0 }) info["match"] = spec.Match.DeepClone();
                if (!string.IsNullOrEmpty(spec.Filter)) info["filter"] = spec.Filter;
                // The step type that judges the event (ResolveWait), the flow, and what the step stored
                var step = new JsonObject { ["type"] = stepType, ["flow"] = new JsonObject { ["id"] = flow.Id, ["name"] = flow.Name } };
                if (data != null) step["data"] = data.DeepClone();
                info["step"] = step;
                rows.Add(new FlowEventWaitRow(Guid.NewGuid().ToString(), runId, nodeId, tokenId, spec.Event, info.ToJsonString(), createdAt));
            }
            if (rows.Count > 0) await owner._store.InsertEventWaitsAsync(rows, cancellationToken);
            else await owner._store.DeleteEventWaitsOfRunAsync(runId, nodeId, cancellationToken, tokenId);
        }

        public async Task ClearAsync(CancellationToken cancellationToken = default) => await owner._store.DeleteEventWaitsOfRunAsync(runId, nodeId, cancellationToken, tokenId);
    }

    /// <summary>Deliveries of the group in flight right now (tests wait for it).</summary>
    public int Pending => Volatile.Read(ref _running);

    /// <summary>The executor of the step type.</summary>
    public Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Execute => WaitAsync;

    private async Task<FlowStepResult> WaitAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var c = ctx.Config;
        var type = FlowExpression.IsString(c["event"], out var e) ? e : "";
        if (type.Contains('*')) throw new FlowStepException("config_error", "event is one event type, not a pattern");
        if (FlowModel.ParseDuration(c["timeout"]) is not { } ms) throw new FlowStepException("config_error", "timeout must be a duration such as 30s, 5m or 2d");
        if (ms > FlowControlSteps.MaxWaitMs) throw new FlowStepException("config_error", "a wait is at most 30 days");
        var filter = FlowExpression.IsString(c["filter"], out var f) && f.Trim().Length > 0 ? f : null;
        if (filter != null) _ = FlowExpression.Parse(filter, _service().Expressions);
        var match = c["match"] is JsonObject m && m.Count > 0 ? m : null;
        var until = ctx.Now().AddMilliseconds(ms);
        var info = new JsonObject { ["until"] = FlowTime.Iso(until), ["permissions"] = new JsonArray([.. ctx.Caller.Permissions.Select(p => (JsonNode)JsonValue.Create(p)!)]) };
        if (match != null) info["match"] = match.DeepClone();
        if (filter != null) info["filter"] = filter;
        // The row is written before the step parks: a signal that comes first is kept by the run for its park (the store does it)
        await _store.AddEventWaitAsync(new FlowEventWaitRow(Guid.NewGuid().ToString(), ctx.RunId, ctx.NodeId, Math.Max(ctx.Visit, 1).ToString(System.Globalization.CultureInfo.InvariantCulture), type, info.ToJsonString(), FlowTime.Iso(ctx.Now())), ct);
        var note = new JsonObject { ["event"] = type };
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

    // ------------------------------------------------------------------ events

    /// <summary>Subscribes the batch group <c>flows.waits</c>.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        if (_disposed) return Task.CompletedTask;
        _subscription = _bus.ForSource("flows").SubscribeBatch("*", OnEventsAsync, CliEventGroupDeclarations.Apply(Group, new CliEventSubscribeOptions { Group = Group, MaxBatch = 200 }));
        return Task.CompletedTask;
    }

    private async Task OnEventsAsync(IReadOnlyList<CliEvent> events, CancellationToken ct)
    {
        // A handler that is stopping throws, so the group delivers the batch again; returning would acknowledge events nobody acted on
        if (_disposed) throw new OperationCanceledException("the flow waits are stopping");
        Interlocked.Increment(ref _running);
        try
        {
            var types = events.Select(e => e.Type).Distinct(StringComparer.Ordinal).ToList();
            var waits = await _store.ListEventWaitsAsync(types, _cts.Token);
            if (waits.Count == 0) return;
            var now = _time.GetUtcNow();
            var catalog = _catalog?.Invoke();
            var done = new List<string>();
            // The visits of plugin steps that left: all their rows go, also those of event types this batch did not carry
            var left = new Dictionary<string, FlowEventWaitRow>(StringComparer.Ordinal);
            Exception? failure = null;
            foreach (var wait in waits.GroupBy(w => w.Id).Select(g => g.First()))
            {
                var info = wait.MatchJson != null ? JsonNode.Parse(wait.MatchJson) as JsonObject : null;
                var until = info != null && FlowExpression.IsString(info["until"], out var u) ? FlowEngine.ParseIso(u) : (DateTimeOffset?)null;
                if (until != null && until <= now)
                {
                    // The step left by its timeout: the row is of no use
                    done.Add(wait.Id);
                    continue;
                }
                var permissions = info?["permissions"] is JsonArray list ? list.Select(p => FlowExpression.IsString(p, out var t) ? t : "").Where(t => t.Length > 0).ToList() : [];
                foreach (var e in events.Where(e => e.Type == wait.Type))
                {
                    // What the run may read is checked now, from what it held when it parked
                    if (CliEventPolicy.CheckTrigger(catalog?.Find(e.Type), p => CliPermissionMatcher.HasPermission(permissions, p)) != null) continue;
                    var json = Describe(e);
                    if (!Matches(info, json, e, _service().Expressions)) continue;
                    var result = new FlowSignalResult("out", new JsonObject { ["event"] = json.DeepClone() });
                    var stepInfo = info?["step"] as JsonObject;
                    if (stepInfo != null)
                    {
                        // A wait of a plugin's step: the step type judges the event (it may keep waiting)
                        var stepType = FlowExpression.IsString(stepInfo["type"], out var st) ? st : "";
                        var judge = _registry?.Invoke()?.Get(stepType)?.ResolveWait;
                        if (judge == null)
                        {
                            _logger?.LogWarning("flows: run {Run} waits for {Type} in a step ({Step}) that cannot judge it", wait.RunId, e.Type, stepType);
                            continue;
                        }
                        var flowInfo = stepInfo["flow"] as JsonObject;
                        FlowSignalResult? judged;
                        try
                        {
                            judged = await judge(e, new FlowParkedWait(wait.RunId, wait.StepId, int.TryParse(wait.TokenId, out var parkedVisit) ? parkedVisit : 1,
                                new FlowIdentity(FlowExpression.IsString(flowInfo?["id"], out var fid) ? fid : "", FlowExpression.IsString(flowInfo?["name"], out var fname) ? fname : ""), permissions, stepInfo["data"]?.DeepClone()), _cts.Token);
                        }
                        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                        {
                            if (done.Count > 0) await _store.DeleteEventWaitsAsync(done, CancellationToken.None);
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // The row stays and the delivery fails, so the event comes again
                            _logger?.LogWarning("flows: judging {Type} for run {Run}: {Message}", e.Type, wait.RunId, ex.Message);
                            failure ??= ex;
                            await CountRunAsync(wait.RunId, CliEventSubscriberOutcome.Failed);
                            continue;
                        }
                        if (judged == null) continue;
                        result = judged;
                    }
                    try
                    {
                        await _service().SignalAsync(wait.RunId, wait.StepId, int.TryParse(wait.TokenId, out var visit) ? visit : 1, result, _cts.Token);
                        done.Add(wait.Id);
                        // The other waits of the same visit are not needed any more
                        if (stepInfo != null)
                        {
                            foreach (var other in waits)
                                if (other.RunId == wait.RunId && other.StepId == wait.StepId && other.TokenId == wait.TokenId) done.Add(other.Id);
                            left[$"{wait.RunId}:{wait.StepId}:{wait.TokenId}"] = wait;
                        }
                        await CountRunAsync(wait.RunId, CliEventSubscriberOutcome.Resumed);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        // The waits already answered are gone; the rest of the batch is delivered again
                        if (done.Count > 0) await _store.DeleteEventWaitsAsync(done, CancellationToken.None);
                        throw;
                    }
                    catch (FlowsException ex) when (ex.Status == 404)
                    {
                        // The run is gone
                        done.Add(wait.Id);
                    }
                    catch (Exception ex)
                    {
                        // The group delivers the batch again: the waits already answered are gone, so a repeat signals nobody twice
                        _logger?.LogWarning("flows: delivering {Type} to run {Run}: {Message}", e.Type, wait.RunId, ex.Message);
                        failure ??= ex;
                        await CountRunAsync(wait.RunId, CliEventSubscriberOutcome.Failed);
                    }
                    break;
                }
            }
            if (done.Count > 0) await _store.DeleteEventWaitsAsync(done, _cts.Token);
            foreach (var visit in left.Values) await _store.DeleteEventWaitsOfRunAsync(visit.RunId, visit.StepId, _cts.Token, visit.TokenId);
            if (failure != null) throw failure;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private static bool Matches(JsonObject? info, JsonObject json, CliEvent e, FlowExpressionCache cache)
    {
        if (info?["match"] is JsonObject match && match.Count > 0 && !MatchEntries(match).All(m => SameValue(ValueAt(json, m.Path), m.Value, Exists(json, m.Path)))) return false;
        if (info != null && FlowExpression.IsString(info["filter"], out var filter) && filter.Trim().Length > 0)
        {
            try
            {
                var root = new JsonObject { ["event"] = json.DeepClone(), ["data"] = json["data"]?.DeepClone(), ["id"] = e.Id, ["timestamp"] = json["timestamp"]?.DeepClone(), ["source"] = e.Source };
                if (!FlowExpression.IsTruthy(FlowExpression.Evaluate(FlowExpression.Parse(filter, cache), root))) return false;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    /// <summary><c>{ type, id, data, timestamp, source }</c>.</summary>
    private static JsonObject Describe(CliEvent e)
    {
        var data = JsonSerializer.SerializeToNode(e.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web)) as JsonObject ?? new JsonObject();
        return new JsonObject { ["type"] = e.Type, ["id"] = e.Id, ["data"] = data, ["timestamp"] = FlowTriggers.EventTime(e.Timestamp), ["source"] = e.Source };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _subscription?.Dispose();
        _subscription = null;
        await _cts.CancelAsync();
        for (var i = 0; i < 100 && Volatile.Read(ref _running) > 0; i++) await Task.Delay(20);
        _cts.Dispose();
    }
}
