using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// A signal that arrives before its step is parked is kept (contract 7c/9): the step made something answerable (a task, a child run, an event wait) and is still executing
/// when the answer comes. Forced by holding the write that parks the run (port of Node's flows-signal-before-park.test.ts).
/// </summary>
public class FlowsSignalBeforeParkTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    /// <summary>Holds the next write that parks a run on a signal (optionally of one flow) until <see cref="Release"/>.</summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _taken;

        public Hold(FlowsServiceEnv env, string? flowName = null) =>
            env.Store.BeforeSaveRun = async run =>
            {
                var parks = run.Status == FlowRunStatuses.Waiting && run.State["tokens"] is JsonArray { Count: > 0 } tokens && tokens[0]?["signal"]?.GetValue<bool>() == true && (flowName == null || run.FlowName == flowName);
                if (!parks || Interlocked.Exchange(ref _taken, 1) == 1) return;
                _reached.TrySetResult();
                await _gate.Task;
            };

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        public void Release() => _gate.TrySetResult();
    }

    private static JsonObject Node(string id, string type, JsonObject? config = null) => new() { ["id"] = id, ["type"] = type, ["config"] = config ?? new JsonObject() };
    private static JsonObject Edge(string from, string to, string port = "out") => new() { ["id"] = $"{from}_{to}_{port}", ["from"] = from, ["to"] = to, ["port"] = port };

    private static async Task PublishAsync(FlowsServiceEnv env, string name, JsonObject definition)
    {
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        await env.Service.PublishAsync(Root, made.Id);
    }

    private static JsonObject Definition(JsonArray nodes, JsonArray edges, JsonArray? permissions = null)
    {
        var d = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (permissions != null) d["permissions"] = permissions;
        return d;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 4000; i++)
        {
            if (await condition()) return;
            await Task.Delay(5);
        }
        throw new TimeoutException("the condition did not come true");
    }

    [Fact]
    public async Task ATaskCompletedBeforeTheRunParks_TheAnswerIsKept_AndTheRunGoesOnByTheOutcome()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { People = new Dictionary<string, List<string>> { ["ann"] = [] } });
        await env.StartAsync();
        await PublishAsync(env, "ask", Definition(
            [Node("trigger", "trigger.manual"), Node("ask", "human.task", new JsonObject { ["title"] = "Approve?", ["actors"] = new JsonObject { ["users"] = new JsonArray("ann") } }),
             Node("yes", "control.end", new JsonObject { ["output"] = "approved" }), Node("no", "control.end", new JsonObject { ["output"] = "rejected" })],
            [Edge("trigger", "ask"), Edge("ask", "yes", "approve"), Edge("ask", "no", "reject")]));
        var hold = new Hold(env);
        var runId = await env.Service.StartRunAsync("ask", new FlowRunRequest { Input = new JsonObject() }, Root);
        var settling = env.SettleAsync();
        await hold.Reached;
        // the task exists and can be answered, the run has not parked yet
        Assert.Equal("running", (await env.Service.RunAsync(Root, runId)).Status);
        await env.CompleteTask!(runId, "ask", "ann", "approve", null);
        hold.Release();
        await settling;
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("completed", run.Status);
        Assert.True(FlowExpression.DeepEqual(JsonValue.Create("approved"), run.Output));
    }

    [Fact]
    public async Task ACancelThatLandsBetweenAStepStartingAndItsPark_IsNotLost_TheRunEndsCancelled()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { People = new Dictionary<string, List<string>> { ["ann"] = [] } });
        await env.StartAsync();
        await PublishAsync(env, "ask", Definition(
            [Node("trigger", "trigger.manual"), Node("ask", "human.task", new JsonObject { ["title"] = "Approve?", ["actors"] = new JsonObject { ["users"] = new JsonArray("ann") } }),
             Node("yes", "control.end", new JsonObject { ["output"] = "approved" })],
            [Edge("trigger", "ask"), Edge("ask", "yes", "approve")]));
        var hold = new Hold(env);
        var runId = await env.Service.StartRunAsync("ask", new FlowRunRequest { Input = new JsonObject() }, Root);
        var settling = env.SettleAsync();
        await hold.Reached;
        // the step has made its task and not parked yet: the cancel finds the run `running`, so only the park can notice it
        Assert.Equal("running", (await env.Service.RunAsync(Root, runId)).Status);
        await env.Service.CancelAsync(Root, runId);
        hold.Release();
        await settling;
        await env.SettleAsync();
        Assert.Equal("cancelled", (await env.Service.RunAsync(Root, runId)).Status);
    }

    [Fact]
    public async Task AChildRunThatFinishesBeforeTheParentParks_TheParentTakesItsOutput()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "child", Definition([Node("trigger", "trigger.manual"), Node("done", "control.end", new JsonObject { ["output"] = new JsonObject { ["n"] = 7 } })], [Edge("trigger", "done")]));
        await PublishAsync(env, "parent", Definition(
            [Node("trigger", "trigger.manual"), Node("call", "control.subflow", new JsonObject { ["flow"] = "child" }), Node("done", "control.end", new JsonObject { ["output"] = "{{ steps.call.output.n }}" })],
            [Edge("trigger", "call"), Edge("call", "done")], new JsonArray("flows:run")));
        var hold = new Hold(env, "parent");
        var runId = await env.Service.StartRunAsync("parent", new FlowRunRequest { Input = new JsonObject() }, Root);
        var settling = env.SettleAsync();
        await hold.Reached;
        // the child ends and tells the parent while the parent has not parked: only a kept signal can save it
        await WaitUntilAsync(async () => (await env.Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 100) })).Items.Any(r => r.FlowName == "child" && r.Status == "completed") && env.Subflows.Pending == 0);
        hold.Release();
        await settling;
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("completed", run.Status);
        Assert.True(FlowExpression.DeepEqual(JsonValue.Create(7), run.Output), run.Output?.ToJsonString());
    }

    [Fact]
    public async Task AnEventThatArrivesBetweenTheSubscriptionAndThePark_TheWaitTakesIt()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "waiter", Definition(
            [Node("trigger", "trigger.manual"), Node("w", "control.waitForEvent", new JsonObject { ["event"] = "acme:ping", ["timeout"] = "1h" }),
             Node("got", "control.end", new JsonObject { ["output"] = "{{ steps.w.output.event.data.n }}" }), Node("late", "control.end", new JsonObject { ["output"] = "timeout" })],
            [Edge("trigger", "w"), Edge("w", "got"), Edge("w", "late", "timeout")]));
        var hold = new Hold(env);
        var runId = await env.Service.StartRunAsync("waiter", new FlowRunRequest { Input = new JsonObject() }, Root);
        var settling = env.SettleAsync();
        await hold.Reached;
        await env.Bus.PublishAsync("acme:ping", new JsonObject { ["n"] = 42 });
        await WaitUntilAsync(() => Task.FromResult(env.Waiters.Pending == 0));
        hold.Release();
        await settling;
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("completed", run.Status);
        Assert.True(FlowExpression.DeepEqual(JsonValue.Create(42), run.Output), run.Output?.ToJsonString());
    }

    [Fact]
    public async Task ASignalForAStepTheRunIsNotOn_OrAfterItEnded_IsNotKept()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "quick", Definition([Node("trigger", "trigger.manual"), Node("done", "control.end")], [Edge("trigger", "done")]));
        var runId = await env.Service.StartRunAsync("quick", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        Assert.Equal("completed", (await env.Service.RunAsync(Root, runId)).Status);
        Assert.False(await env.Service.SignalAsync(runId, "done", 1, new Qodalis.Server.Abstractions.Flows.FlowSignalResult("out")));
        Assert.False(await env.Service.SignalAsync(runId, "nope", 1, new Qodalis.Server.Abstractions.Flows.FlowSignalResult("out")));
    }
}
