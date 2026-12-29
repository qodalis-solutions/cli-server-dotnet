using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Contract section 23.1: a run that is queued or waiting says what it waits for.</summary>
public sealed class FlowsWaitingTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    private static JsonObject Config(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static Task<string> PublishAsync(FlowsServiceEnv env, string name, JsonArray nodes, JsonArray edges, JsonArray? permissions = null) =>
        FlowsRules225Tests.PublishAsync(env, name, nodes, edges, permissions);

    private static async Task<string> PublishDefAsync(FlowsServiceEnv env, string name, JsonObject def)
    {
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = def });
        await env.Service.PublishAsync(Root, made.Id);
        return made.Id;
    }

    private static JsonObject Def(JsonArray nodes, JsonArray edges, string? extra = null)
    {
        var d = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (extra != null) foreach (var (k, v) in Config(extra)) d[k] = v?.DeepClone();
        return d;
    }

    private static JsonObject Node(string id, string type, string? config = null) => FlowsRules225Tests.Node(id, type, config == null ? null : Config(config));

    private static JsonObject Edge(string from, string to, string port = "out") => FlowsRules225Tests.Edge(from, to, port);

    private static async Task<FlowRunItem> ItemAsync(FlowsServiceEnv env, string runId) =>
        (await env.Service.RunsAsync(Root, new FlowQuery { Size = "100" })).Items.Single(r => r.Id == runId);

    [Fact]
    public async Task ATimerWait_SaysTimer_WithTheStepSinceAndUntil_AndItIsGoneWhenTheRunResumes()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "sleeper", [Node("trigger", "trigger.manual"), Node("nap", "control.wait", """{"duration":"1h"}"""), Node("done", "control.end")], [Edge("trigger", "nap"), Edge("nap", "done")]);
        var runId = await env.Service.StartRunAsync("sleeper", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("waiting", run.Status);
        var w = run.WaitingFor!;
        Assert.Equal(("timer", "nap"), (w.Kind, w.NodeId));
        Assert.Equal(FlowTime.Iso(env.Time.GetUtcNow()), w.Since);
        Assert.Equal(FlowTime.Iso(env.Time.GetUtcNow().AddHours(1)), w.Until);
        Assert.Contains("until", w.Detail);
        // the list carries the same, with ref and detail
        var item = await ItemAsync(env, runId);
        Assert.Equal(("timer", "nap"), (item.WaitingFor!.Kind, item.WaitingFor.NodeId));
        Assert.Equal(w.Detail, item.WaitingFor.Detail);
        Assert.Null(w.Data);
        Assert.Null(item.WaitingFor.Data);
        env.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await env.SettleAsync();
        var done = await env.Service.RunAsync(Root, runId);
        Assert.Equal("completed", done.Status);
        Assert.Null(done.WaitingFor);
        var stored = (await env.Raw.GetRunAsync(runId))!;
        Assert.Null(stored.WaitKind);
        Assert.Null(stored.WaitSince);
    }

    [Fact]
    public async Task AnEventWait_SaysEvent_WithTheTypeAndTheMatch()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "waiter", [Node("trigger", "trigger.manual"), Node("hear", "control.waitForEvent", """{"event":"order:paid","match":{"id":"42"},"timeout":"1h"}"""), Node("done", "control.end")], [Edge("trigger", "hear"), Edge("hear", "done")]);
        var runId = await env.Service.StartRunAsync("waiter", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        var w = (await env.Service.RunAsync(Root, runId)).WaitingFor!;
        Assert.Equal(("event", "hear", "order:paid"), (w.Kind, w.NodeId, w.Ref));
        Assert.Contains("order:paid matching", w.Detail);
        Assert.Contains("42", w.Detail);
        Assert.Equal("""{"type":"order:paid","match":{"id":"42"}}""", w.Data!.ToJsonString());
        Assert.Equal(w.Data.ToJsonString(), (await ItemAsync(env, runId)).WaitingFor!.Data!.ToJsonString());
    }

    [Fact]
    public async Task ARetryWait_SaysRetry_WithTheAttemptAndTheError()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        var boom = FlowsRules225Tests.Node("boom", "action.command", Config("""{"command":"boom"}"""));
        boom["policy"] = Config("""{"retries":2,"retryDelay":"1m"}""");
        await PublishDefAsync(env, "retrier", Def([Node("trigger", "trigger.manual"), boom, Node("done", "control.end")], [Edge("trigger", "boom"), Edge("boom", "done")], """{"permissions":["commands:execute"]}"""));
        var runId = await env.Service.StartRunAsync("retrier", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        var w = (await env.Service.RunAsync(Root, runId)).WaitingFor!;
        Assert.Equal(("retry", "boom"), (w.Kind, w.NodeId));
        Assert.StartsWith("attempt 1 of 3:", w.Detail);
        Assert.Contains("unknown command", w.Detail);
        Assert.Equal((1, 3), ((int)w.Data!["attempt"]!, (int)w.Data["maxAttempts"]!));
        Assert.Contains("unknown command", (string)w.Data["error"]!);
    }

    [Fact]
    public async Task ASubflowWait_SaysSubflow_WithTheChildRunAndItsFlowName_AndTheDetailOfOneRunShowsItsStatus()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "child", [Node("trigger", "trigger.manual"), Node("park", "demo.park"), Node("done", "control.end")], [Edge("trigger", "park"), Edge("park", "done")]);
        await PublishAsync(env, "parent", [Node("trigger", "trigger.manual"), Node("call", "control.subflow", """{"flow":"child"}"""), Node("done", "control.end")], [Edge("trigger", "call"), Edge("call", "done")], new JsonArray("flows:run"));
        var runId = await env.Service.StartRunAsync("parent", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        var child = (await env.Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 100) })).Items.Single(r => r.FlowName == "child");
        var w = (await env.Service.RunAsync(Root, runId)).WaitingFor!;
        Assert.Equal(("subflow", "call", child.Id), (w.Kind, w.NodeId, w.Ref));
        Assert.Equal("child (waiting)", w.Detail);
        // in the list the detail is the one written at the park
        Assert.Equal("child", (await ItemAsync(env, runId)).WaitingFor!.Detail);
        // the status is only on the single run
        Assert.Equal("""{"flow":"child","status":"waiting"}""", w.Data!.ToJsonString());
        Assert.Equal("""{"flow":"child"}""", (await ItemAsync(env, runId)).WaitingFor!.Data!.ToJsonString());
    }

    [Fact]
    public async Task AQueuedRunOfAFlowAtItsLimit_SaysQueue_AndOneThatNoWorkerTookForTenSeconds_SaysWorker()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishDefAsync(env, "busy", Def([Node("trigger", "trigger.manual"), Node("park", "demo.park"), Node("done", "control.end")], [Edge("trigger", "park"), Edge("park", "done")], """{"limits":{"maxConcurrentRuns":1}}"""));
        var first = await env.Service.StartRunAsync("busy", new FlowRunRequest { Input = new JsonObject() }, Root);
        // the worker learns a flow's limit when it compiles it, with the first run
        await env.SettleAsync();
        var second = await env.Service.StartRunAsync("busy", new FlowRunRequest { Input = new JsonObject() }, Root);
        // one tick: the run cannot start (the flow is at its limit), so it never settles
        await env.Worker.TickAsync();
        await env.Worker.SettleAsync();
        var queued = await env.Service.RunAsync(Root, second);
        Assert.Equal("queued", queued.Status);
        Assert.Equal("queue", queued.WaitingFor!.Kind);
        Assert.Equal("1 of 1 runs of this flow are active", queued.WaitingFor.Detail);
        Assert.Equal("""{"active":1,"max":1}""", queued.WaitingFor.Data!.ToJsonString());
        // filters: queue finds it, worker does not (the flow has no room)
        Assert.Equal([second], (await env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "queue" })).Items.Select(r => r.Id));
        Assert.Empty((await env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "worker" })).Items);
        Assert.Equal(1, (await env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "queue", Size = "1" })).Total);
        _ = first;
    }

    [Fact]
    public async Task AQueuedRunNoWorkerTook_IsWaitingForAWorkerAfterTenSeconds()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "plain", [Node("trigger", "trigger.manual"), Node("done", "control.end")], [Edge("trigger", "done")]);
        // inserted straight into the store: no worker is told about it
        var made = await env.Service.GetAsync(Root, "plain");
        var now = FlowTime.Iso(env.Time.GetUtcNow());
        await env.Raw.InsertRunAsync(new FlowRunRecord { Id = "r-lonely", FlowId = made.Id, FlowName = "plain", FlowVersion = 1, Status = "queued", CreatedAt = now, CorrelationId = "c" });
        Assert.Null((await env.Service.RunAsync(Root, "r-lonely")).WaitingFor);
        env.Time.Advance(TimeSpan.FromSeconds(11));
        var w = (await env.Service.RunAsync(Root, "r-lonely")).WaitingFor!;
        Assert.Equal(("worker", "no worker picked it up"), (w.Kind, w.Detail));
        Assert.Equal(["r-lonely"], (await env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "worker" })).Items.Select(r => r.Id));
    }

    [Fact]
    public async Task TheListFilters_WaitingFor_WaitingOver_Debug_AndTheSortByWaiting()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "sleeper", [Node("trigger", "trigger.manual"), Node("nap", "control.wait", """{"duration":"2d"}"""), Node("done", "control.end")], [Edge("trigger", "nap"), Edge("nap", "done")]);
        await PublishAsync(env, "parker", [Node("trigger", "trigger.manual"), Node("park", "demo.park"), Node("done", "control.end")], [Edge("trigger", "park"), Edge("park", "done")]);
        var a = await env.Service.StartRunAsync("sleeper", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        env.Time.Advance(TimeSpan.FromHours(3));
        var b = await env.Service.StartRunAsync("parker", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        Assert.Equal([a], (await env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "timer" })).Items.Select(r => r.Id).Where(id => id == a));
        Assert.Equal([a, b], (await env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "timer,task,debugger,event,retry,subflow" })).Items.Select(r => r.Id).OrderBy(x => x == a ? 0 : 1));
        // longer than 1h: only the first one
        Assert.Equal([a], (await env.Service.RunsAsync(Root, new FlowQuery { WaitingOver = "1h" })).Items.Select(r => r.Id));
        Assert.Equal(2, (await env.Service.RunsAsync(Root, new FlowQuery { Debug = "false" })).Total);
        Assert.Empty((await env.Service.RunsAsync(Root, new FlowQuery { Debug = "true" })).Items);
        // sorted by waiting: the longest first
        Assert.Equal([a, b], (await env.Service.RunsAsync(Root, new FlowQuery { Status = "waiting", Sort = "waiting" })).Items.Select(r => r.Id));
        var bad = await Assert.ThrowsAsync<FlowsException>(() => env.Service.RunsAsync(Root, new FlowQuery { WaitingFor = "nope" }));
        Assert.Equal("invalid_field", bad.Code);
        Assert.Equal("invalid_field", (await Assert.ThrowsAsync<FlowsException>(() => env.Service.RunsAsync(Root, new FlowQuery { WaitingOver = "soon" }))).Code);
        Assert.Equal("invalid_field", (await Assert.ThrowsAsync<FlowsException>(() => env.Service.RunsAsync(Root, new FlowQuery { Sort = "created" }))).Code);
    }
}
