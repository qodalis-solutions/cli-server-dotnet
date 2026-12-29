using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The rules of contract section 22.5 (engine and stores) that need no shared vector.</summary>
public class FlowsRules225Tests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    internal static JsonObject Node(string id, string type, JsonObject? config = null) => new() { ["id"] = id, ["type"] = type, ["config"] = config ?? new JsonObject() };

    internal static JsonObject Edge(string from, string to, string port = "out") => new() { ["id"] = $"{from}_{to}_{port}", ["from"] = from, ["to"] = to, ["port"] = port };

    internal static async Task<string> PublishAsync(FlowsServiceEnv env, string name, JsonArray nodes, JsonArray edges, JsonArray? permissions = null)
    {
        var def = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (permissions != null) def["permissions"] = permissions;
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = def });
        try
        {
            await env.Service.PublishAsync(Root, made.Id);
        }
        catch (FlowsException ex)
        {
            throw new InvalidOperationException(ex.Message + " " + ex.Details?.ToJsonString(), ex);
        }
        return made.Id;
    }

    internal static Task<string> PublishParkAsync(FlowsServiceEnv env, string name) =>
        PublishAsync(env, name, [Node("trigger", "trigger.manual"), Node("park", "demo.park"), Node("done", "control.end")], [Edge("trigger", "park"), Edge("park", "done")]);

    // ------------------------------------------------------------------ maxRunDays bounds every wait

    [Fact]
    public async Task AWaitWithoutADeadline_IsParkedUntilTheRunIsOlderThanMaxRunDays_ThenTheRunEndsTimedOut()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { Settings = new JsonObject { ["maxRunDays"] = 2.0 } });
        await env.StartAsync();
        await PublishParkAsync(env, "parker");
        var runId = await env.Service.StartRunAsync("parker", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        var parked = (await env.Raw.GetRunAsync(runId))!;
        Assert.Equal("waiting", parked.Status);
        var started = FlowEngine.ParseIso(parked.StartedAt!);
        Assert.True(FlowEngine.ParseIso(parked.WakeAt!) <= started.AddDays(2).AddSeconds(1), parked.WakeAt);
        env.Advance(TimeSpan.FromDays(2) + TimeSpan.FromSeconds(5));
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("timed_out", run.Status);
    }

    // ------------------------------------------------------------------ maxRunSeconds counts across claims

    [Fact]
    public async Task TheActiveTimeARunUsedIsKeptInItsState_SoAnotherClaimDoesNotGetANewBudget()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { Settings = new JsonObject { ["maxRunSeconds"] = 10.0 } });
        env.Registry.Register(new FlowStepType
        {
            Type = "demo.slow", Title = "Slow", Group = "demo", Ports = ["out"], ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = (_, _) =>
            {
                env.Advance(TimeSpan.FromSeconds(6));
                return Task.FromResult(FlowStepResult.Next("out"));
            },
        }, "demo");
        await env.StartAsync();
        await PublishAsync(env, "slowpoke",
            [Node("trigger", "trigger.manual"), Node("a", "demo.slow"), Node("w", "control.wait", new JsonObject { ["duration"] = "1h" }), Node("b", "demo.slow"), Node("done", "control.end")],
            [Edge("trigger", "a"), Edge("a", "w"), Edge("w", "b"), Edge("b", "done")]);
        var runId = await env.Service.StartRunAsync("slowpoke", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        Assert.Equal("waiting", (await env.Raw.GetRunAsync(runId))!.Status);
        env.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await env.SettleAsync();
        // 6 s before the wait and 6 s after it are 12 s of work against a budget of 10
        Assert.Equal("timed_out", (await env.Service.RunAsync(Root, runId)).Status);
    }

    // ------------------------------------------------------------------ ending a run is repeatable

    private static async Task<string> PublishChildAndParentAsync(FlowsServiceEnv env, bool parkingChild)
    {
        await PublishAsync(env, "child", parkingChild
            ? [Node("trigger", "trigger.manual"), Node("park", "demo.park"), Node("done", "control.end", new JsonObject { ["output"] = "kid" })]
            : [Node("trigger", "trigger.manual"), Node("done", "control.end", new JsonObject { ["output"] = "kid" })],
            parkingChild ? [Edge("trigger", "park"), Edge("park", "done")] : [Edge("trigger", "done")]);
        await PublishAsync(env, "parent",
            [Node("trigger", "trigger.manual"), Node("call", "control.subflow", new JsonObject { ["flow"] = "child" }), Node("done", "control.end", new JsonObject { ["output"] = "{{ steps.call.output }}" })],
            [Edge("trigger", "call"), Edge("call", "done")], new JsonArray("flows:run"));
        return await env.Service.StartRunAsync("parent", new FlowRunRequest { Input = new JsonObject() }, Root);
    }

    [Fact]
    public async Task TheParentIsToldBeforeTheChildsFinalSave_SoACrashBetweenTheTwoDoesNotStrandIt()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        var thrown = 0;
        env.Store.BeforeSaveRun = run =>
        {
            // the child's end is saved last: the process dies there
            if (run.FlowName == "child" && run.Status == "completed" && Interlocked.Exchange(ref thrown, 1) == 0) throw new IOException("the process died");
            return Task.CompletedTask;
        };
        var parentId = await PublishChildAndParentAsync(env, false);
        // the dead child stays claimed until its lease lapses, so the runs never fully settle: give it a moment
        try
        {
            await env.SettleAsync(3000);
        }
        catch (TimeoutException)
        {
        }
        Assert.Equal(1, thrown);
        Assert.Equal("completed", (await env.Service.RunAsync(Root, parentId)).Status);
    }

    [Fact]
    public async Task AParentThatWaitsOnAChild_LooksAtItEveryFiveMinutes_AndLeavesByItsResultWhenItEndedUnseen()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        var parentId = await PublishChildAndParentAsync(env, true);
        await env.SettleAsync();
        var child = (await env.Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 100) })).Items.Single(r => r.FlowName == "child");
        // the child ends without telling anyone (a crash after its end): claim it as its worker would and save it completed
        Assert.True(await env.Raw.RequestCancelAsync(child.Id));
        var claimed = (await env.Raw.ClaimRunsAsync(FlowTime.Iso(env.Time.GetUtcNow()), 10, new FlowClaim("ghost", FlowTime.Iso(env.Time.GetUtcNow().AddMinutes(1))), _ => 10)).Single(r => r.Id == child.Id);
        Assert.True(await env.Raw.SaveRunAsync(claimed with { Status = "completed", Output = JsonValue.Create("kid"), ClaimToken = null, LeaseUntil = null, WakeAt = null, CompletedAt = FlowTime.Iso(env.Time.GetUtcNow()) }, "ghost"));
        await env.SettleAsync();
        Assert.Equal("waiting", (await env.Raw.GetRunAsync(parentId))!.Status);
        env.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        await env.SettleAsync();
        var parent = await env.Service.RunAsync(Root, parentId);
        Assert.Equal("completed", parent.Status);
        Assert.Equal("kid", parent.Output!.GetValue<string>());
    }

    [Fact]
    public async Task AParentWhoseChildIsGone_LeavesByTheErrorPath_SubflowFailed()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        var parentId = await PublishChildAndParentAsync(env, true);
        await env.SettleAsync();
        var child = (await env.Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 100) })).Items.Single(r => r.FlowName == "child");
        Assert.True(await env.Raw.RequestCancelAsync(child.Id));
        var claimed = (await env.Raw.ClaimRunsAsync(FlowTime.Iso(env.Time.GetUtcNow()), 10, new FlowClaim("ghost", FlowTime.Iso(env.Time.GetUtcNow().AddMinutes(1))), _ => 10)).Single(r => r.Id == child.Id);
        Assert.True(await env.Raw.SaveRunAsync(claimed with { Status = "completed", Output = JsonValue.Create("kid"), ClaimToken = null, LeaseUntil = null, WakeAt = null, CompletedAt = FlowTime.Iso(env.Time.GetUtcNow()) }, "ghost"));
        // and it is pruned before the parent looked: nothing is left to read
        Assert.Equal(1, await env.Raw.PruneRunsAsync(FlowTime.Iso(env.Time.GetUtcNow().AddDays(1))));
        env.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        await env.SettleAsync();
        var parent = await env.Service.RunAsync(Root, parentId);
        Assert.Equal("failed", parent.Status);
        Assert.Equal("subflow_failed", FlowModel.Text(parent.Error, "code"));
        Assert.Contains("is gone", FlowModel.Text(parent.Error, "message"));
    }

    // ------------------------------------------------------------------ a subflow is started once

    [Fact]
    public async Task AStepThatStartsItsChildTwice_GetsTheSameChild_KeyedByParentRunStepAndVisit()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "child", [Node("trigger", "trigger.manual"), Node("park", "demo.park"), Node("done", "control.end")], [Edge("trigger", "park"), Edge("park", "done")]);
        var origin = new FlowSubflowOrigin("parent-run", "call", 1, true, 1, "corr");
        var first = await env.Service.StartRunAsync("child", new FlowRunRequest { Input = new JsonObject() }, Root, subflow: origin);
        var second = await env.Service.StartRunAsync("child", new FlowRunRequest { Input = new JsonObject() }, Root, subflow: origin);
        Assert.Equal(first, second);
        Assert.Equal("parent-run:call:1", (await env.Raw.GetRunAsync(first))!.DedupKey);
        // another visit of the same step is another child
        var third = await env.Service.StartRunAsync("child", new FlowRunRequest { Input = new JsonObject() }, Root, subflow: origin with { Visit = 2 });
        Assert.NotEqual(first, third);
        Assert.Equal(2, (await env.Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 100) })).Items.Count);
    }

    // ------------------------------------------------------------------ nothing reads only the first 100 step rows

    [Fact]
    public async Task CancellingAParentWithMoreThan100StepRows_CancelsTheChildItWaitsFor()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishParkAsync(env, "child");
        var nodes = new JsonArray(Node("trigger", "trigger.manual"));
        var edges = new JsonArray();
        var previous = "trigger";
        for (var i = 1; i <= 110; i++)
        {
            nodes.Add(Node($"s{i}", "control.set", new JsonObject { ["values"] = new JsonObject { ["x"] = i } }));
            edges.Add(Edge(previous, $"s{i}"));
            previous = $"s{i}";
        }
        nodes.Add(Node("call", "control.subflow", new JsonObject { ["flow"] = "child" }));
        nodes.Add(Node("done", "control.end"));
        edges.Add(Edge(previous, "call"));
        edges.Add(Edge("call", "done"));
        await PublishAsync(env, "parent", nodes, edges, new JsonArray("flows:run"));
        var parentId = await env.Service.StartRunAsync("parent", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        var child = (await env.Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 100) })).Items.Single(r => r.FlowName == "child");
        Assert.Equal("waiting", child.Status);
        await env.Service.CancelAsync(Root, parentId);
        await env.SettleAsync();
        Assert.Equal("cancelled", (await env.Service.RunAsync(Root, parentId)).Status);
        Assert.Equal("cancelled", (await env.Service.RunAsync(Root, child.Id)).Status);
    }

    // ------------------------------------------------------------------ steps closed with their run include one waiting for a retry

    [Theory]
    [InlineData("cancelled")]
    [InlineData("timed_out")]
    public async Task ARunThatEndsWhileAStepWaitsForItsRetry_ClosesThatStepWithIt(string how)
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { Settings = new JsonObject { ["maxRunDays"] = 2.0 } });
        env.Registry.Register(new FlowStepType
        {
            Type = "demo.boom", Title = "Boom", Group = "demo", Ports = ["out"], ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = (_, _) => throw new FlowStepException("boom", "it failed"),
        }, "demo");
        await env.StartAsync();
        var boom = Node("boom", "demo.boom");
        boom["policy"] = new JsonObject { ["retries"] = 3, ["retryDelay"] = "1h" };
        await PublishAsync(env, "retrier", [Node("trigger", "trigger.manual"), boom, Node("done", "control.end")], [Edge("trigger", "boom"), Edge("boom", "done")]);
        var runId = await env.Service.StartRunAsync("retrier", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        Assert.Equal("waiting", (await env.Raw.GetRunAsync(runId))!.Status);
        if (how == "cancelled") await env.Service.CancelAsync(Root, runId);
        else env.Advance(TimeSpan.FromDays(3));
        await env.SettleAsync();
        var ended = await env.Service.RunAsync(Root, runId);
        Assert.True(how == ended.Status, $"{ended.Status} wake {(await env.Raw.GetRunAsync(runId))!.WakeAt} now {env.Time.GetUtcNow()}");
        var row = (await env.Raw.ListStepsAsync(runId, new FlowPageRequest(1, 100))).Items.Single(r => r.NodeId == "boom");
        Assert.Equal(how, row.Status);
    }

    // ------------------------------------------------------------------ an inline plugin step has the timeout and the abort signal

    [Fact]
    public async Task AnInlinePluginStep_HasTheStepTimeout_AndAnAbortSignalThatFiresWithIt()
    {
        await using var env = new FlowsServiceEnv();
        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Registry.Register(new FlowStepType
        {
            Type = "demo.inlinehang", Title = "Inline hang", Group = "demo", Ports = ["out"], Inline = true, ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = async (_, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    signalled.TrySetResult();
                    throw;
                }
                return FlowStepResult.Next("out");
            },
        }, "demo");
        await env.StartAsync();
        var hang = Node("hang", "demo.inlinehang");
        hang["policy"] = new JsonObject { ["timeout"] = "5s" };
        await PublishAsync(env, "inliner", [Node("trigger", "trigger.manual"), hang, Node("done", "control.end")], [Edge("trigger", "hang"), Edge("hang", "done")]);
        var runId = await env.Service.StartRunAsync("inliner", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.Worker.TickAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 400 && !signalled.Task.IsCompleted; i++)
        {
            env.Advance(TimeSpan.FromSeconds(6));
            await Task.Delay(5);
        }
        await signalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await env.Worker.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("failed", run.Status);
        Assert.Equal("step_timeout", run.Error?["code"]?.GetValue<string>());
    }

    // ------------------------------------------------------------------ deleting a flow with force closes its open tasks first

    [Fact]
    public async Task DeletingAFlowWithForce_ClosesItsOpenTasksFirst_SoTheyAreAnnouncedCancelled()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { People = new Dictionary<string, List<string>> { ["ann"] = [] } });
        await env.StartAsync();
        var cancelled = new List<string>();
        using var _ = env.Bus.Subscribe("flow:task-cancelled", (e, _) =>
        {
            lock (cancelled) cancelled.Add(e.Type);
            return Task.CompletedTask;
        });
        var flowId = await PublishAsync(env, "ask",
            [Node("trigger", "trigger.manual"), Node("ask", "human.task", new JsonObject { ["title"] = "Approve?", ["actors"] = new JsonObject { ["users"] = new JsonArray("ann") } }), Node("yes", "control.end")],
            [Edge("trigger", "ask"), Edge("ask", "yes", "approve")]);
        var runId = await env.Service.StartRunAsync("ask", new FlowRunRequest { Input = new JsonObject() }, Root);
        await env.SettleAsync();
        Assert.Single((await env.Raw.ListTasksAsync(new FlowTaskQuery { Run = runId, Paging = FlowPageRequest.All })).Items);
        await env.Service.RemoveAsync(Root, flowId, force: true);
        lock (cancelled) Assert.Single(cancelled);
        Assert.Empty((await env.Raw.ListTasksAsync(new FlowTaskQuery { Run = runId, Paging = FlowPageRequest.All })).Items);
    }

    // ------------------------------------------------------------------ 22.1: a templated flow name starts only a flow that limits nobody

    [Fact]
    public async Task ATemplatedSubflowName_StartsAFlowWithNoRunners_AndFailsWithPermissionDeniedForOneThatNamesRunners()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "openkid", [Node("trigger", "trigger.manual"), Node("done", "control.end", new JsonObject { ["output"] = "kid" })], [Edge("trigger", "done")]);
        var gated = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(Node("trigger", "trigger.manual"), Node("done", "control.end")), ["edges"] = new JsonArray(Edge("trigger", "done")), ["runners"] = new JsonObject { ["permission"] = "gated:run" } };
        var madeGated = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("gatedkid"), Definition = gated });
        await env.Service.PublishAsync(Root, madeGated.Id);
        await PublishAsync(env, "parent",
            [Node("trigger", "trigger.manual"), Node("call", "control.subflow", new JsonObject { ["flow"] = "{{ trigger.input.target }}" }), Node("done", "control.end", new JsonObject { ["output"] = "{{ steps.call.output }}" })],
            [Edge("trigger", "call"), Edge("call", "done")], new JsonArray("flows:run"));
        var ok = await env.Service.StartRunAsync("parent", new FlowRunRequest { Input = new JsonObject { ["target"] = "openkid" } }, Root);
        var refused = await env.Service.StartRunAsync("parent", new FlowRunRequest { Input = new JsonObject { ["target"] = "gatedkid" } }, Root);
        await env.SettleAsync();
        Assert.Equal("completed", (await env.Service.RunAsync(Root, ok)).Status);
        var failed = await env.Service.RunAsync(Root, refused);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("permission_denied", failed.Error?["code"]?.GetValue<string>());
        Assert.Contains("limits who may start it; name it without a template", failed.Error?["message"]?.GetValue<string>());
    }

    // ------------------------------------------------------------------ 22.2: secrets in jobs and custom actions

    [Fact]
    public void ACustomActionReadsSecretsOnlyAsABareReference()
    {
        Assert.Empty(FlowActionModel.Validate(JsonNode.Parse("""{"name":"a","run":{"type":"http","url":"https://x.test","headers":{"A":"Bearer {{ secrets.TOKEN }}"}}}""")));
        var issues = FlowActionModel.Validate(JsonNode.Parse("""{"name":"a","run":{"type":"http","url":"https://x.test","headers":{"A":"{{ upper(secrets.TOKEN) }}"}}}"""));
        Assert.Equal([("secret_expression", "run.headers.A")], issues.Select(i => (i.Code, i.Field ?? "")));
    }
}
