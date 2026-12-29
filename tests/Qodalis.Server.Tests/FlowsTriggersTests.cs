using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>A job registry that records what the triggers do to it, and fires a job the way the scheduler does.</summary>
internal sealed class FlowsFakeJobRegistry : IQdJobRegistry
{
    // The triggers register and unregister on their own thread while a test reads: both are safe to read at any time
    public System.Collections.Concurrent.ConcurrentDictionary<string, (IQdJob Job, QdJobOptions Options)> Jobs { get; } = [];
    private readonly List<string> _log = [];

    /// <summary>What was registered and unregistered, in order (a copy).</summary>
    public List<string> Log
    {
        get
        {
            lock (_log) return [.. _log];
        }
    }

    /// <summary>How long a registration takes (a real registry saves the job first): a test that fires a job too early then fails every time, not once in a while.</summary>
    public TimeSpan RegisterDelay { get; set; }

    public bool IsRegistered(string id) => Jobs.ContainsKey(id);

    public string Register(IQdJob job, QdJobOptions options)
    {
        if (RegisterDelay > TimeSpan.Zero) Thread.Sleep(RegisterDelay);
        lock (_log) _log.Add($"register {options.Id}");
        Jobs[options.Id!] = (job, options);
        return options.Id!;
    }

    public bool Unregister(string id)
    {
        lock (_log) _log.Add($"unregister {id}");
        return Jobs.TryRemove(id, out _);
    }

    public async Task<IDictionary<string, object?>> FireAsync(string flowId)
    {
        var context = new FakeJobContext();
        await Jobs[$"flows:{flowId}"].Job.ExecuteAsync(context, CancellationToken.None);
        return context.Properties;
    }

    private sealed class FakeJobContext : IQdJobExecutionContext
    {
        public IQdJobLogger Logger { get; } = new NoLogger();
        public IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

        public void Discard()
        {
        }
    }

    private sealed class NoLogger : IQdJobLogger
    {
        public void Debug(string message)
        {
        }

        public void Info(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Error(string message)
        {
        }
    }
}

internal sealed class TriggersEnvOptions
{
    public bool Jobs { get; init; } = true;
    public IFlowsStore? Store { get; init; }
    public int? MaxPending { get; init; }

    /// <summary>The event catalog the triggers and the validation read (null: every type is undeclared).</summary>
    public Qodalis.Server.Events.QdEventCatalog? Catalog { get; init; }

    /// <summary>What the triggers report to the events subscribers service (contract 27.1).</summary>
    public Action<string, QdEventSubscriberOutcome>? Count { get; init; }
}

/// <summary>The triggers test environment (the port of Node's <c>env()</c>): a fake clock, the real bus, a store that counts its calls, the service and the triggers.</summary>
internal sealed class TriggersEnv : IAsyncDisposable
{
    public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 12, 24, 10, 0, 30, TimeSpan.Zero));
    public readonly IFlowsStore Raw;
    public readonly CountingFlowsStore Store;
    public readonly FlowStepRegistry Registry = new();
    public readonly QdEventBus Bus;
    public readonly FlowsFakeJobRegistry? Jobs;
    public readonly List<AuditEntry> Audits = [];
    public readonly FlowTriggers Triggers;
    public readonly FlowsService Service;
    private int _wakes, _seq;

    public TriggersEnv(TriggersEnvOptions? options = null)
    {
        options ??= new TriggersEnvOptions();
        Raw = options.Store ?? new InMemoryFlowsStore();
        Store = new CountingFlowsStore(Raw);
        Jobs = options.Jobs ? new FlowsFakeJobRegistry() : null;
        Bus = new QdEventBus(null, Time);
        FlowBuiltInSteps.Register(Registry, () => Jobs != null);
        Triggers = new FlowTriggers(new FlowTriggersOptions
        {
            Store = Store, EventBus = Bus, TimeProvider = Time, Jobs = Jobs, MaxPending = options.MaxPending ?? FlowTriggers.MaxPendingStarts,
            Audit = (entry, _) =>
            {
                lock (Audits) Audits.Add(entry);
                return Task.CompletedTask;
            },
            Wake = () => Interlocked.Increment(ref _wakes),
            Catalog = () => options.Catalog,
            Count = options.Count,
        });
        Service = new FlowsService(new FlowsServiceOptions
        {
            Store = Raw, Registry = Registry, EventBus = Bus, HasPermission = _ => true, TimeProvider = Time,
            EventTrigger = (type, permissions) => QdEventPolicy.CheckTrigger(options.Catalog?.Find(type), p => Qodalis.Server.Security.QdPermissionMatcher.HasPermission(permissions, p)),
        });
    }

    public int Wakes => Volatile.Read(ref _wakes);

    public List<AuditEntry> Refusals
    {
        get
        {
            lock (Audits) return [.. Audits.Where(a => a.Event == "flows.trigger.refused")];
        }
    }

    public static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    public static JsonObject EventDefinition(string ev, string? filter = null, JsonObject? limits = null, string[]? permissions = null)
    {
        var config = new JsonObject { ["event"] = ev };
        if (filter != null) config["filter"] = filter;
        var definition = new JsonObject
        {
            ["schema"] = 1,
            ["nodes"] = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.event", ["config"] = config }, new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() }),
            ["edges"] = new JsonArray(new JsonObject { ["id"] = "e1", ["from"] = "trigger", ["to"] = "done", ["port"] = "out" }),
        };
        if (limits != null) definition["limits"] = limits;
        if (permissions != null) definition["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode)JsonValue.Create(p)!)]);
        return definition;
    }

    public static JsonObject ScheduleDefinition(string cron, string? timeZone = null, JsonObject? limits = null)
    {
        var config = new JsonObject { ["cron"] = cron };
        if (timeZone != null) config["timeZone"] = timeZone;
        var definition = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.schedule", ["config"] = config }), ["edges"] = new JsonArray() };
        if (limits != null) definition["limits"] = limits;
        return definition;
    }

    /// <summary>A flow with an event trigger, published and enabled through the service.</summary>
    public async Task<FlowView> EventFlow(string ev, string? filter = null, JsonObject? limits = null, string? name = null, bool enabled = true, bool publish = true, string[]? permissions = null)
    {
        name ??= $"flow-{Interlocked.Increment(ref _seq)}";
        var flow = await Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = EventDefinition(ev, filter, limits, permissions) });
        if (publish) await Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        if (enabled && publish) await Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        return flow;
    }

    public async Task<FlowView> ScheduleFlow(string cron, string? timeZone = null, string? name = null, JsonObject? limits = null)
    {
        name ??= $"sched-{Interlocked.Increment(ref _seq)}";
        var flow = await Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = ScheduleDefinition(cron, timeZone, limits) });
        await Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        return flow;
    }

    public async Task<List<FlowRunListRow>> Runs(string? flowId = null) => [.. (await Raw.ListRunsAsync(new FlowRunQuery { FlowId = flowId, Paging = new FlowPageRequest(1, 100) })).Items];

    public async Task<int> RunTotal(string flowId) => (await Raw.ListRunsAsync(new FlowRunQuery { FlowId = flowId, Paging = new FlowPageRequest(1, 1) })).Total;

    public Task Emit(string type, Dictionary<string, object?>? data = null, string? id = null, string? source = null, string? correlationId = null, int hops = 0) =>
        Bus.PublishAsync(type, data ?? [], null, new QdEventPublishOptions(id, source, correlationId, null, hops));

    public static Dictionary<string, object?> D(params (string Key, object? Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value);

    /// <summary>Lets the background work (syncs, checks, counter refreshes, audits) end and the writer put its starts into the store.</summary>
    public async Task Settle()
    {
        await Bus.IdleAsync();
        await Triggers.WhenIdleAsync();
        await Triggers.FlushAsync();
        await Triggers.WhenIdleAsync();
    }

    /// <summary>Moves the clock by <paramref name="span"/>, firing each timer that falls due in its order and letting its work end before the next one.</summary>
    public async Task Advance(TimeSpan span)
    {
        var target = Time.Peek + span;
        while (Time.NextDue is { } due && due <= target)
        {
            Time.Advance(due > Time.Peek ? due - Time.Peek : TimeSpan.Zero);
            await Triggers.WhenIdleAsync();
        }
        Time.Advance(target - Time.Peek);
        await Settle();
    }

    public async ValueTask DisposeAsync() => await Triggers.DisposeAsync();
}

/// <summary>Port of Node's flows-triggers.test.ts (FlowTriggers, the trigger index, schedules through the jobs registry).</summary>
public class FlowsTriggersTests
{
    private static JsonObject J(string json) => TriggersEnv.J(json);

    private static Dictionary<string, object?> D(params (string Key, object? Value)[] fields) => TriggersEnv.D(fields);

    private static FlowTriggerRow Row(string id, string ev, string? filter = null, string type = "trigger.event") =>
        new(id, id, 1, new FlowTrigger(type, ev, filter), new FlowLimitColumns(4, "queue", 1000));

    // ------------------------------------------------------------------ events

    [Fact]
    public async Task AnEnabledFlowWithAnEventTriggerStartsARunForAMatchingEventAndNotForAnotherType()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("store:order.created");
        await e.Triggers.StartAsync();
        await e.Emit("store:order.created", D(("id", 7)));
        await e.Emit("store:order.updated", D(("id", 7)));
        await e.Settle();
        var runs = await e.Runs();
        var only = Assert.Single(runs);
        var run = (await e.Raw.GetRunAsync(only.Id))!;
        Assert.Equal(flow.Id, run.FlowId);
        Assert.Equal(flow.Name, run.FlowName);
        Assert.Equal(1, run.FlowVersion);
        Assert.Equal(FlowRunStatuses.Queued, run.Status);
        Assert.Equal(0, run.Hops);
        Assert.True(FlowExpression.DeepEqual(J("""{"id":7}"""), run.Input));
        Assert.Equal("event", (string?)run.Trigger!["kind"]);
        Assert.Equal("store:order.created", (string?)run.Trigger["event"]);
        Assert.True(FlowExpression.DeepEqual(J("""{"id":7}"""), run.Trigger["data"]));
        Assert.Equal("core", (string?)run.Trigger["source"]);
        Assert.Equal("trigger", (string?)run.State["tokens"]![0]!["nodeId"]);
        Assert.True(e.Wakes > 0);
    }

    [Fact]
    public async Task MatchesExactTypes_NamespacesAndBothAtOnce()
    {
        await using var e = new TriggersEnv();
        var exact = await e.EventFlow("a:b");
        var ns = await e.EventFlow("a:*");
        var other = await e.EventFlow("c:*");
        await e.Triggers.StartAsync();
        await e.Emit("a:b");
        await e.Emit("a:z");
        await e.Emit("c:x");
        await e.Emit("nocolon");
        await e.Settle();
        Assert.Equal(new[] { 1, 2, 1 }, new[] { await e.RunTotal(exact.Id), await e.RunTotal(ns.Id), await e.RunTotal(other.Id) });
    }

    [Fact]
    public async Task TheFilterExpressionIsAppliedToTheEvent_Data_Event_Source_Id()
    {
        await using var e = new TriggersEnv();
        var big = await e.EventFlow("store:order", filter: """data.total > 100 && event == "store:order" && source == "store" && len(id) > 10""");
        await e.Triggers.StartAsync();
        await e.Emit("store:order", D(("total", 50)), source: "store");
        await e.Emit("store:order", D(("total", 150)), source: "other");
        await e.Emit("store:order", D(("total", 150)), source: "store");
        await e.Emit("store:order", D(("missing", true)), source: "store");
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(big.Id));
    }

    [Fact]
    public async Task AFilterThatDoesNotParseSwitchesThatTriggerOffAndRaisesAnAttentionItem_WithoutThrowingInTheBus()
    {
        await using var e = new TriggersEnv();
        var bad = await e.EventFlow("a:b");
        // The column was written by a version that predates a syntax rule: put a broken filter in it
        await e.Raw.SetFlowStateAsync(bad.Id, new FlowStatePatch { Trigger = new FlowTrigger("trigger.event", "a:b", "data.x >") }, new FlowStamp("2026-12-24T11:00:00.000Z"));
        var good = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Emit("a:b");
        await e.Settle();
        Assert.Equal(0, await e.RunTotal(bad.Id));
        Assert.Equal(1, await e.RunTotal(good.Id));
        var item = Assert.Single(e.Triggers.AttentionItems());
        Assert.Equal($"flows.filter:{bad.Id}", item.Id);
        Assert.Equal("error", item.Level);
    }

    [Fact]
    public async Task ADisabledOrUnpublishedFlowDoesNotStart()
    {
        await using var e = new TriggersEnv();
        var disabled = await e.EventFlow("a:b", enabled: false);
        var unpublished = await e.EventFlow("a:b", publish: false);
        var live = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Emit("a:b");
        await e.Settle();
        Assert.Equal(0, await e.RunTotal(disabled.Id) + await e.RunTotal(unpublished.Id));
        Assert.Equal(1, await e.RunTotal(live.Id));
        // Disabling is seen at once, through the local flow:disabled event
        await e.Service.SetEnabledAsync(FlowsService.SystemCaller, live.Id, false);
        await e.Settle();
        await e.Emit("a:b");
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(live.Id));
    }

    [Fact]
    public async Task TheRunTakesTheCorrelationIdAndTheHopsOfTheEvent_OrANewCorrelationId()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Emit("a:b", correlationId: "chain-1", hops: 3);
        await e.Emit("a:b");
        await e.Settle();
        var runs = new List<FlowRunRecord>();
        foreach (var row in await e.Runs(flow.Id)) runs.Add((await e.Raw.GetRunAsync(row.Id))!);
        var chained = runs.Single(r => r.CorrelationId == "chain-1");
        Assert.Equal(3, chained.Hops);
        var fresh = runs.Single(r => r.CorrelationId != "chain-1");
        Assert.Matches("^[0-9a-f-]{36}$", fresh.CorrelationId);
        Assert.Equal(0, fresh.Hops);
    }

    [Fact]
    public async Task RefusesAnEvent8HopsDeepWithOneAuditEntryPerFlowAndMinute_AndAccepts7()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b");
        var other = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Emit("a:b", hops: 7);
        for (var i = 0; i < 5; i++) await e.Emit("a:b", hops: 8);
        await e.Emit("a:b", hops: 12);
        await e.Settle();
        var only = Assert.Single(await e.Runs(flow.Id));
        Assert.Equal(7, (await e.Raw.GetRunAsync(only.Id))!.Hops);
        Assert.Equal(new[] { $"flow:{flow.Name}", $"flow:{other.Name}" }.Order().ToList(), e.Refusals.Select(a => a.Target!).Order().ToList());
        await e.Advance(TimeSpan.FromSeconds(61));
        await e.Emit("a:b", hops: 9);
        await e.Settle();
        Assert.Equal(4, e.Refusals.Count);
        var props = e.Refusals[0].Properties!;
        Assert.False(string.IsNullOrEmpty((string?)props["flowId"]));
        Assert.Equal("a:b", props["event"]);
        Assert.Equal(8, props["hops"]);
    }

    [Fact]
    public async Task FlowsNeverTriggerOnFlowRunEventsOfTheSameFlow_ButDoOnThoseOfAnother()
    {
        await using var e = new TriggersEnv();
        var watcher = await e.EventFlow("flow:*");
        await e.Triggers.StartAsync();
        await e.Emit("flow:run-failed", D(("flowId", watcher.Id), ("name", watcher.Name), ("runId", "r1")));
        await e.Emit("flow:run-failed", D(("flowId", "some-other-flow"), ("name", "x"), ("runId", "r2")));
        await e.Settle();
        var only = Assert.Single(await e.Runs(watcher.Id));
        Assert.Equal("r2", (string?)(await e.Raw.GetRunAsync(only.Id))!.Trigger!["data"]!["runId"]);
    }

    [Fact]
    public async Task OneEventDeliveredTwiceCreatesOneRun_TheDedupKeyEventFlowIdEventId()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Emit("a:b", id: "same-event");
        await e.Emit("a:b", id: "same-event");
        await e.Settle();
        var only = Assert.Single(await e.Runs(flow.Id));
        Assert.Equal($"event:{flow.Id}:same-event", (await e.Raw.GetRunAsync(only.Id))!.DedupKey);
    }

    [Fact]
    public async Task OverlapSkipDropsAStartWhileARunIsUnfinished_QueueKeepsIt_MaxQueuedDropsPastItsLimit()
    {
        await using var e = new TriggersEnv();
        var skip = await e.EventFlow("a:skip", limits: J("""{"maxConcurrentRuns":1,"overlap":"skip"}"""));
        var queue = await e.EventFlow("a:queue", limits: J("""{"maxConcurrentRuns":1}"""));
        var capped = await e.EventFlow("a:capped", limits: J("""{"maxQueued":2}"""));
        await e.Triggers.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await e.Emit("a:skip");
            await e.Emit("a:queue");
            await e.Emit("a:capped");
        }
        await e.Settle();
        // Within one burst the pending starts count, so the limits hold before the first insert
        Assert.Equal(1, await e.RunTotal(skip.Id));
        Assert.Equal(4, await e.RunTotal(queue.Id));
        Assert.Equal(2, await e.RunTotal(capped.Id));
        // And later bursts see the counters refreshed from the store by the writer
        await e.Emit("a:skip");
        await e.Emit("a:capped");
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(skip.Id));
        Assert.Equal(2, await e.RunTotal(capped.Id));
        Assert.Equal(3 + 2 + 2, e.Triggers.Dropped);
    }

    [Fact]
    public async Task OnceARunFinishesTheCountersLetTheNextStartThrough()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b", limits: J("""{"maxConcurrentRuns":1,"overlap":"skip"}"""));
        await e.Triggers.StartAsync();
        await e.Emit("a:b");
        await e.Settle();
        var first = Assert.Single(await e.Runs(flow.Id));
        var claimed = Assert.Single(await e.Raw.ClaimRunsAsync("2026-12-24T10:01:00.000Z", 5, new FlowClaim("t", "2026-12-24T10:02:00.000Z"), _ => 5));
        Assert.True(await e.Raw.SaveRunAsync(claimed with { Status = FlowRunStatuses.Completed, CompletedAt = "2026-12-24T10:01:00.000Z", ClaimToken = null, LeaseUntil = null }, "t"));
        Assert.Equal(first.Id, claimed.Id);
        // The counters are stale: this start is dropped, and the drop makes the triggers look at the store again soon
        await e.Emit("a:b");
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(flow.Id));
        await e.Advance(TimeSpan.FromSeconds(1));
        await e.Emit("a:b");
        await e.Settle();
        Assert.Equal(2, await e.RunTotal(flow.Id));
    }

    // ------------------------------------------------------------------ the hot path (contract section 9a)

    [Fact]
    public async Task AnEventThatMatchesNoFlowMakesNoStoreCall()
    {
        await using var e = new TriggersEnv();
        await e.EventFlow("a:b");
        await e.EventFlow("c:*");
        await e.Triggers.StartAsync();
        await e.Settle();
        e.Store.ResetCalls();
        for (var i = 0; i < 200; i++) await e.Emit(i % 2 == 1 ? "x:y" : "nocolon", D(("i", i)));
        await e.Settle();
        Assert.Empty(e.Store.Calls);
    }

    [Fact]
    public async Task OneThousandMatchingEvents_AreWrittenInBatchesOfAtMost100_AndNeverDelayPublish()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b", limits: J("""{"maxQueued":100000}"""));
        await e.Triggers.StartAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sizes = new List<int>();
        e.Store.OnInsertRuns = async runs =>
        {
            lock (sizes) sizes.Add(runs.Count);
            await held.Task;
        };
        e.Store.ResetCalls();
        // All 1,000 publishes resolve while the first insert is held: the group handler works behind the publisher, which never waits for the store
        for (var i = 0; i < 1000; i++) await e.Emit("a:b", D(("i", i)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            lock (sizes)
                if (sizes.Count > 0) break;
            await Task.Delay(1);
            Assert.True(watch.ElapsedMilliseconds < 10_000, "the writer did not start");
        }
        Assert.Equal(0, (await e.Raw.ListRunsAsync(new FlowRunQuery { FlowId = flow.Id, Paging = new FlowPageRequest(1, 1) })).Total);
        held.SetResult();
        await e.Settle();
        lock (sizes)
        {
            // The first delivery took what was ready (one event); the rest queued behind it and came in batches of at most 100
            Assert.True(sizes.Count <= 12, $"{sizes.Count} batches");
            Assert.All(sizes, n => Assert.True(n <= 100));
            Assert.Equal(1000, sizes.Sum());
        }
        Assert.Equal(100, (await e.Runs(flow.Id)).Count);
        Assert.Equal(1000, await e.RunTotal(flow.Id));
    }

    [Fact]
    public async Task ABurstLargerThanTheStartQueue_IsStoredWithoutADrop_BecauseTheGroupHandlerWritesBeforeItReturns()
    {
        await using var e = new TriggersEnv(new TriggersEnvOptions { MaxPending = 50 });
        var flow = await e.EventFlow("a:b", name: "big-orders", limits: J("""{"maxQueued":100000}"""));
        await e.Triggers.StartAsync();
        for (var i = 0; i < 1240; i++) await e.Emit("a:b", D(("i", i)));
        await e.Settle();
        Assert.Equal(0, e.Triggers.Dropped);
        Assert.Empty(e.Triggers.AttentionItems());
        Assert.Equal(1240, await e.RunTotal(flow.Id));
    }

    [Fact]
    public async Task AFailingInsert_IsNotDropped_TheGroupDeliversTheEventAgain_AndTheRunStartsOnce()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        var failures = 1;
        e.Store.OnInsertRuns = _ => failures-- > 0 ? throw new InvalidOperationException("database away") : Task.CompletedTask;
        await e.Emit("a:b");
        await e.Settle();
        Assert.Equal(0, await e.RunTotal(flow.Id));
        Assert.Equal(0, e.Triggers.Dropped);
        // the first retry of the group, on its fixed delay
        await e.Advance(TimeSpan.FromSeconds(6));
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(flow.Id));
        // delivered again after it worked: the dedup key starts nothing twice
        var event0 = e.Bus.History().Single(x => x.Type == "a:b");
        await e.Emit("a:b", id: event0.Id);
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(flow.Id));
    }

    [Fact]
    public void TheIndexAnswersByTwoLookups_AndKeepsFiltersParsed()
    {
        var index = new FlowTriggerIndex();
        index.Rebuild([Row("x", "a:b"), Row("y", "a:*", "data.n > 1"), Row("z", "c:d"), Row("m", "ignored", type: "trigger.manual")]);
        Assert.Equal(["x", "y"], index.Match("a:b").Select(m => m.Id));
        Assert.Equal(["y"], index.Match("a:q").Select(m => m.Id));
        Assert.Equal(["z"], index.Match("c:d").Select(m => m.Id));
        Assert.Empty(index.Match("none"));
        Assert.NotNull(index.Match("a:b")[1].Filter);
        Assert.Equal(4, index.Limits("m"));
        Assert.Null(index.Limits("nope"));
        Assert.Equal(4, index.Size);
    }

    [Fact]
    public async Task TheWorkerLimitsComeFromTheTriggerIndex_TheCompiledCacheOnlyAsAFallback()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b", limits: J("""{"maxConcurrentRuns":2}"""));
        await e.Triggers.StartAsync();
        Assert.Equal(2, e.Triggers.Index.Limits(flow.Id));
        var compiled = new CompiledCache(e.Registry);
        var settings = new FlowsServiceSettings { MaxRunSeconds = 1000, WorkerIntervalMs = 2000, MaxParallelRuns = 10 };
        var engine = new FlowEngine(new FlowEngineOptions { Store = e.Store, Registry = e.Registry, Compiled = compiled, EventBus = e.Bus, TimeProvider = e.Time, Settings = settings });
        var worker = new FlowWorker(new FlowWorkerOptions { Store = e.Store, Engine = engine, TimeProvider = e.Time, Settings = settings, Limits = id => e.Triggers.Index.Limits(id) ?? compiled.MaxConcurrentRuns(id) });
        for (var i = 0; i < 5; i++) await e.Emit("a:b", D(("i", i)));
        await e.Settle();
        // The cache does not know the flow (default 10): only the index's 2 limits the claim
        Assert.Equal(2, await worker.TickAsync());
        await worker.SettleAsync();
        worker.Dispose();
    }

    // ------------------------------------------------------------------ keeping the index current

    [Fact]
    public async Task ALocalPublish_Enable_DisableAndDeleteReSyncAtOnce()
    {
        await using var e = new TriggersEnv();
        await e.Triggers.StartAsync();
        Assert.Equal(0, e.Triggers.Index.Size);
        var flow = await e.EventFlow("a:b");
        await e.Settle();
        Assert.Equal(1, e.Triggers.Index.Size);
        await e.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, false);
        await e.Settle();
        Assert.Equal(0, e.Triggers.Index.Size);
        await e.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        await e.Settle();
        Assert.Equal(1, e.Triggers.Index.Size);
        await e.Service.RemoveAsync(FlowsService.SystemCaller, flow.Id);
        await e.Settle();
        Assert.Equal(0, e.Triggers.Index.Size);
    }

    [Fact]
    public async Task AChangeMadeThroughAnotherStoreInstanceIsPickedUpWithin15SecondsByTheChangeStamp()
    {
        var raw = new InMemoryFlowsStore();
        await using var a = new TriggersEnv(new TriggersEnvOptions { Store = raw });
        await using var b = new TriggersEnv(new TriggersEnvOptions { Store = raw });
        await a.Triggers.StartAsync();
        // B publishes: A's local events never see it
        await b.EventFlow("a:b");
        await a.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, a.Triggers.Index.Size);
        a.Store.ResetCalls();
        await a.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(1, a.Triggers.Index.Size);
        Assert.Equal(nameof(IFlowsStore.ChangeStampAsync), a.Store.Calls[0]);
        // Nothing changed since: the next check is the single stamp query
        a.Store.ResetCalls();
        await a.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal([nameof(IFlowsStore.ChangeStampAsync)], a.Store.Calls);
    }

    [Fact]
    public async Task AFullReconcileRunsEvery5MinutesWhateverTheStampSays()
    {
        await using var e = new TriggersEnv();
        await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Settle();
        e.Store.ResetCalls();
        await e.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, e.Store.Count(nameof(IFlowsStore.ListTriggerFlowsAsync)));
    }

    [Fact]
    public async Task StopUnsubscribes_StartsNothingAfterItAndLeavesNoTimer()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        await e.Emit("a:b");
        await e.Settle();
        await e.Triggers.StopAsync();
        Assert.Equal(0, e.Time.ActiveTimers);
        await e.Emit("a:b");
        e.Time.Advance(TimeSpan.FromSeconds(60));
        // what was delivered before the stop is stored; nothing after it is
        Assert.Equal(1, await e.RunTotal(flow.Id));
        Assert.Equal(0, e.Time.ActiveTimers);
        Assert.Empty(e.Jobs!.Jobs);
    }

    // ------------------------------------------------------------------ schedules

    [Fact]
    public async Task AScheduleTriggerRegistersTheJobFlowsFlowId_WithItsCronAndTimeZone_AndUnregistersItOnDisable()
    {
        await using var e = new TriggersEnv();
        var flow = await e.ScheduleFlow("0 3 * * *", "Europe/Berlin", "nightly");
        await e.Triggers.StartAsync();
        var job = e.Jobs!.Jobs[$"flows:{flow.Id}"].Options;
        Assert.Equal($"flows:{flow.Id}", job.Id);
        Assert.Equal("Flows: nightly", job.Name);
        Assert.Equal("flows", job.Group);
        Assert.Equal("0 3 * * *", job.Schedule);
        Assert.Equal("Europe/Berlin", job.TimeZone);
        Assert.Equal(JobOverlapPolicy.Skip, job.OverlapPolicy);
        Assert.Equal(0, job.MaxRetries);
        Assert.True(job.Enabled);
        Assert.Equal(["flows", "flow:nightly"], job.Tags);
        await e.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, false);
        await e.Settle();
        Assert.Empty(e.Jobs.Jobs);
        await e.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        await e.Settle();
        Assert.Single(e.Jobs.Jobs);
        await e.Service.RemoveAsync(FlowsService.SystemCaller, flow.Id);
        await e.Settle();
        Assert.Empty(e.Jobs.Jobs);
    }

    [Fact]
    public async Task OnlyTheJobsThatChangedAreTouched_ANewPublishedCronReplacesTheJob_AnUnrelatedChangeDoesNot()
    {
        await using var e = new TriggersEnv();
        var flow = await e.ScheduleFlow("0 3 * * *");
        await e.EventFlow("a:b");
        await e.Triggers.StartAsync();
        Assert.Equal([$"register flows:{flow.Id}"], e.Jobs!.Log);
        await e.EventFlow("c:d");
        await e.Settle();
        Assert.Equal([$"register flows:{flow.Id}"], e.Jobs.Log);
        await e.Service.SaveDraftAsync(FlowsService.SystemCaller, flow.Id, new FlowSaveRequest { Definition = TriggersEnv.ScheduleDefinition("*/5 * * * *"), ExpectedRevision = 1 });
        await e.Settle();
        // Not published yet: the published cron still counts
        Assert.Equal("0 3 * * *", e.Jobs.Jobs[$"flows:{flow.Id}"].Options.Schedule);
        await e.Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await e.Settle();
        // The jobs registry has no update: a changed schedule is the same id registered again (Node updates the options in place)
        Assert.Equal([$"register flows:{flow.Id}", $"unregister flows:{flow.Id}", $"register flows:{flow.Id}"], e.Jobs.Log);
        Assert.Equal("*/5 * * * *", e.Jobs.Jobs[$"flows:{flow.Id}"].Options.Schedule);
    }

    [Fact]
    public async Task AFiringQueuesARunOfThePublishedVersionWithTheScheduleTriggerPayload()
    {
        await using var e = new TriggersEnv();
        var flow = await e.ScheduleFlow("* * * * *");
        await e.Triggers.StartAsync();
        var properties = await e.Jobs!.FireAsync(flow.Id);
        var run = (await e.Raw.GetRunAsync((string)properties["runId"]!))!;
        Assert.Equal(flow.Id, run.FlowId);
        Assert.Equal(1, run.FlowVersion);
        Assert.Equal(FlowRunStatuses.Queued, run.Status);
        Assert.Equal("schedule", (string?)run.Trigger!["kind"]);
        Assert.Equal("2026-12-24T10:00:00.000Z", (string?)run.Trigger["scheduledAt"]);
        Assert.Equal($"schedule:{flow.Id}:2026-12-24T10:00:00.000Z", run.DedupKey);
        Assert.True(e.Wakes > 0);
    }

    [Fact]
    public async Task TwoScheduleFiringsForTheSameOccurrenceCreateOneRun()
    {
        await using var e = new TriggersEnv();
        var flow = await e.ScheduleFlow("* * * * *");
        await e.Triggers.StartAsync();
        await e.Jobs!.FireAsync(flow.Id);
        e.Time.SetUtcNow(e.Time.Peek.AddSeconds(20)); // a second instance fires a few seconds later in the same minute
        var second = await e.Jobs.FireAsync(flow.Id);
        Assert.False(second.ContainsKey("runId"));
        Assert.Equal(1, await e.RunTotal(flow.Id));
        e.Time.SetUtcNow(e.Time.Peek.AddSeconds(60));
        await e.Jobs.FireAsync(flow.Id);
        Assert.Equal(2, await e.RunTotal(flow.Id));
    }

    [Fact]
    public async Task AScheduledStartRespectsOverlapSkip()
    {
        await using var e = new TriggersEnv();
        var flow = await e.ScheduleFlow("* * * * *", name: "tick", limits: J("""{"maxConcurrentRuns":1,"overlap":"skip"}"""));
        await e.Triggers.StartAsync();
        await e.Jobs!.FireAsync(flow.Id);
        e.Time.SetUtcNow(e.Time.Peek.AddSeconds(60));
        Assert.False((await e.Jobs.FireAsync(flow.Id)).ContainsKey("runId"));
        Assert.Equal(1, await e.RunTotal(flow.Id));
        Assert.Equal(1, e.Triggers.Dropped);
    }

    [Fact]
    public async Task WithoutTheJobsPluginTheScheduleTriggerIsUnavailable_PublishAnswersInvalidDefinition_APublishedOneIsIgnoredWithAnAttentionItem()
    {
        await using var e = new TriggersEnv(new TriggersEnvOptions { Jobs = false });
        var definition = TriggersEnv.ScheduleDefinition("0 3 * * *");
        var flow = await e.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "nightly", Definition = definition });
        var error = await Assert.ThrowsAsync<FlowsException>(() => e.Service.PublishAsync(FlowsService.SystemCaller, flow.Id));
        Assert.Equal(400, error.Status);
        Assert.Equal("invalid_definition", error.Code);
        Assert.Contains("unknown_type", ((JsonArray)error.Details!["issues"]!).Select(i => (string?)i!["code"]));
        // One that was published while the jobs plugin was there
        var published = await e.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "older", Definition = definition });
        await e.Raw.SetFlowStateAsync(published.Id, new FlowStatePatch { PublishedVersion = new FlowSet<int?>(1), Enabled = true, Trigger = FlowsService.TriggerOf(definition), Limits = FlowsService.LimitsOf(definition) }, new FlowStamp("2026-12-24T11:00:00.000Z"));
        await e.Triggers.StartAsync();
        var item = Assert.Single(e.Triggers.AttentionItems());
        Assert.Equal($"flows.schedule:{published.Id}", item.Id);
        Assert.Equal("warning", item.Level);
        Assert.Empty(await e.Runs());
    }

    // ------------------------------------------------------------------ manual runs and the service

    [Fact]
    public async Task AManualRunKeepsWorkingForAFlowOfAnyTriggerType_EnabledOrNot()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b", enabled: false);
        var runId = await e.Service.StartRunAsync(flow.Id, new FlowRunRequest { Input = J("""{"x":1}""") }, FlowsService.SystemCaller);
        var run = (await e.Raw.GetRunAsync(runId))!;
        Assert.Equal(FlowRunStatuses.Queued, run.Status);
        Assert.Equal("manual", (string?)run.Trigger!["kind"]);
    }

    [Fact]
    public async Task TheServiceReadsTheLimitsFromTheFlowColumns_OverlapSkipAnswersFlowBusy()
    {
        await using var e = new TriggersEnv();
        var flow = await e.EventFlow("a:b", limits: J("""{"maxConcurrentRuns":1,"overlap":"skip"}"""));
        await e.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller);
        var error = await Assert.ThrowsAsync<FlowsException>(() => e.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller));
        Assert.Equal(409, error.Status);
        Assert.Equal("flow_busy", error.Code);
    }

    [Fact]
    public async Task TheTriggerPathReadsNoDocumentColumn_OnSqlite()
    {
        var recorder = new SqlRecorder();
        var file = Path.Combine(Path.GetTempPath(), $"qd-flows-trig-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={file}").AddInterceptors(recorder)));
        await using var provider = services.BuildServiceProvider();
        try
        {
            var store = provider.GetRequiredService<IFlowsStore>();
            await store.ReadyAsync();
            await using var e = new TriggersEnv(new TriggersEnvOptions { Store = store });
            var flow = await e.EventFlow("a:b", filter: "data.n >= 0", limits: J("""{"maxQueued":100000}"""));
            await e.Triggers.StartAsync();
            await e.Settle();
            recorder.Reset();
            for (var i = 0; i < 20; i++)
            {
                await e.Emit("a:b", D(("n", i)));
                await e.Emit("x:y", D(("n", i)));
            }
            await e.Settle();
            await e.Advance(TimeSpan.FromSeconds(16));
            // What the trigger path sent: read before the test itself queries the runs
            var reads = recorder.Statements.Where(s => s.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(20, await e.RunTotal(flow.Id));
            Assert.NotEmpty(reads);
            foreach (var sql in reads) Assert.DoesNotContain("Json", sql);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}
