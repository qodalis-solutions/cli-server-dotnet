using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Plugin.Flows.Yaml;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>A step can wait for a signal: <c>FlowStepResult.WaitForSignal</c> parks the run, <c>FlowsService.SignalAsync</c> resumes the node with a result (port of Node's flows-signal.test.ts).</summary>
public class FlowsSignalTests
{
    private static readonly CliPrincipal Root = FlowsService.SystemCaller;

    private sealed record Ask(string RunId, string NodeId, int Visit);

    private sealed class Rig : IAsyncDisposable
    {
        public readonly FlowsServiceEnv Env = new();
        public readonly List<Ask> Asks = [];
        public string RunId = "";

        public async Task StartAsync(JsonObject config)
        {
            Env.Registry.Register(new FlowStepType
            {
                Type = "acme.ask", Title = "Ask", Group = "acme", Ports = ["yes", "no"],
                PortsOf = c => c["within"] != null ? ["yes", "no", "timeout"] : ["yes", "no"],
                ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["within"] = new JsonObject { ["type"] = "string" } } },
                Execute = (ctx, _) =>
                {
                    lock (Asks) Asks.Add(new Ask(ctx.RunId, ctx.NodeId, ctx.Visit));
                    var within = ctx.Config["within"] is { } w ? double.Parse(w.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) : 0;
                    return Task.FromResult(within > 0 ? FlowStepResult.WaitForSignal(FlowTime.Iso(ctx.Now().AddMilliseconds(within))) : FlowStepResult.WaitForSignal());
                },
            }, "acme");
            await Env.StartAsync();
            var edges = new JsonArray(
                Edge("e1", "trigger", "ask", "out"), Edge("e2", "ask", "yes", "yes"), Edge("e3", "ask", "no", "no"));
            if (config["within"] != null) edges.Add(Edge("e4", "ask", "late", "timeout"));
            var definition = new JsonObject
            {
                ["schema"] = 1,
                ["nodes"] = new JsonArray(
                    Node("trigger", "trigger.manual", new JsonObject()), Node("ask", "acme.ask", config),
                    Node("yes", "control.end", new JsonObject { ["output"] = new JsonObject { ["answer"] = "yes", ["got"] = "{{ steps.ask.output.who }}" } }),
                    Node("no", "control.end", new JsonObject { ["output"] = new JsonObject { ["answer"] = "no" } }),
                    Node("late", "control.end", new JsonObject { ["output"] = new JsonObject { ["answer"] = "late" } })),
                ["edges"] = edges,
            };
            var made = await Env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("asking"), Definition = definition });
            await Env.Service.PublishAsync(Root, made.Id);
            RunId = await Env.Service.StartRunAsync("asking", new FlowRunRequest { Input = new JsonObject() }, Root);
            await Env.SettleAsync();
        }

        private static JsonObject Node(string id, string type, JsonObject config) => new() { ["id"] = id, ["type"] = type, ["config"] = config };
        private static JsonObject Edge(string id, string from, string to, string port) => new() { ["id"] = id, ["from"] = from, ["to"] = to, ["port"] = port };

        public async Task<FlowRunView> RunAsync() => await Env.Service.RunAsync(Root, RunId);

        public async Task<FlowRunView> UntilAsync(string status)
        {
            for (var i = 0; i < 400; i++)
            {
                var run = await RunAsync();
                if (run.Status == status) return run;
                await Env.SettleAsync();
                await Task.Delay(5);
            }
            throw new InvalidOperationException($"the run did not reach {status}");
        }

        public Task<bool> SignalAsync(string nodeId, int visit, FlowSignalResult result, string? runId = null) => Env.Service.SignalAsync(runId ?? RunId, nodeId, visit, result);

        public ValueTask DisposeAsync() => Env.DisposeAsync();
    }

    private static async Task<Rig> StartAsync(string config = "{}")
    {
        var rig = new Rig();
        await rig.StartAsync((JsonObject)JsonNode.Parse(config)!);
        return rig;
    }

    [Fact]
    public async Task ParksTheRunWaitingWithNoDeadline_AndASignalResumesTheNodeByThePortOfItsResultWithItsOutput()
    {
        await using var r = await StartAsync();
        var waiting = await r.UntilAsync("waiting");
        var token = (JsonObject)((JsonArray)waiting.State["tokens"]!)[0]!;
        Assert.Equal(("ask", true, true), ((string)token["nodeId"]!, (bool)token["wait"]!, (bool)token["signal"]!));
        Assert.Equal([new Ask(r.RunId, "ask", 1)], r.Asks);
        Assert.True(await r.SignalAsync("ask", 1, new FlowSignalResult("yes", JsonNode.Parse("""{"who":"Ana"}"""))));
        var done = await r.UntilAsync("completed");
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"answer":"yes","got":"Ana"}"""), done.Output));
        // the step ran once: a resume completes it, it does not ask again
        Assert.Single(r.Asks);
        var steps = (await r.Env.Service.StepsAsync(Root, r.RunId, new FlowQuery())).Items;
        var ask = steps.Single(s => s.NodeId == "ask");
        Assert.Equal(("completed", "yes"), (ask.Status, ask.Port));
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"who":"Ana"}"""), ask.Output));
    }

    [Fact]
    public async Task ASecondSignal_AWrongNodeOrVisit_AndASignalAfterTheEnd_AreRefused()
    {
        await using var r = await StartAsync();
        await r.UntilAsync("waiting");
        Assert.False(await r.SignalAsync("other", 1, new FlowSignalResult("yes")));
        Assert.False(await r.SignalAsync("ask", 2, new FlowSignalResult("yes")));
        Assert.False(await r.SignalAsync("ask", 1, new FlowSignalResult("yes"), runId: "missing"));
        Assert.True(await r.SignalAsync("ask", 1, new FlowSignalResult("no")));
        Assert.False(await r.SignalAsync("ask", 1, new FlowSignalResult("yes")));
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"answer":"no"}"""), (await r.UntilAsync("completed")).Output));
        Assert.False(await r.SignalAsync("ask", 1, new FlowSignalResult("yes")));
    }

    [Fact]
    public async Task WithoutASignalTheDeadlineLeavesByThePortTimeoutWithTimedOutTrue_ASignalBeforeItWins()
    {
        await using var late = await StartAsync("""{"within":"250"}""");
        late.Env.Advance(TimeSpan.FromMilliseconds(300));
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"answer":"late"}"""), (await late.UntilAsync("completed")).Output));
        var step = (await late.Env.Service.StepsAsync(Root, late.RunId, new FlowQuery())).Items.Single(s => s.NodeId == "ask");
        Assert.Equal("timeout", step.Port);
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"timedOut":true}"""), step.Output));

        await using var early = await StartAsync("""{"within":"60000"}""");
        await early.UntilAsync("waiting");
        await early.SignalAsync("ask", 1, new FlowSignalResult("yes", JsonNode.Parse("""{"who":"Bo"}""")));
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"answer":"yes","got":"Bo"}"""), (await early.UntilAsync("completed")).Output));
    }

    [Fact]
    public async Task ASignalThatArrivesWhileTheStepIsStillRunning_WaitsForThePark_AndIsNotLost()
    {
        // A person answers a task between the step that created it and the park of the run: the run is still `running` when the signal comes
        await using var env = new FlowsServiceEnv();
        var earlyDelivery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Registry.Register(new FlowStepType
        {
            Type = "acme.eager", Title = "Eager", Group = "acme", Ports = ["yes"], ConfigSchema = new JsonObject { ["type"] = "object" },
            Execute = async (ctx, _) =>
            {
                var signal = env.Service.SignalAsync(ctx.RunId, ctx.NodeId, ctx.Visit, new FlowSignalResult("yes", JsonNode.Parse("""{"who":"Cy"}""")));
                // Unfixed, the signal answers false at once (the run is not waiting yet); fixed, it is still waiting for the park
                var first = await Task.WhenAny(signal, Task.Delay(300));
                earlyDelivery.TrySetResult(first == signal && !await signal);
                return FlowStepResult.WaitForSignal();
            },
        }, "acme");
        await env.StartAsync();
        var definition = new JsonObject
        {
            ["schema"] = 1,
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() },
                new JsonObject { ["id"] = "ask", ["type"] = "acme.eager", ["config"] = new JsonObject() },
                new JsonObject { ["id"] = "yes", ["type"] = "control.end", ["config"] = new JsonObject { ["output"] = new JsonObject { ["got"] = "{{ steps.ask.output.who }}" } } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["from"] = "trigger", ["to"] = "ask", ["port"] = "out" },
                new JsonObject { ["id"] = "e2", ["from"] = "ask", ["to"] = "yes", ["port"] = "yes" }),
        };
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("eager"), Definition = definition });
        await env.Service.PublishAsync(Root, made.Id);
        var runId = await env.Service.StartRunAsync("eager", new FlowRunRequest { Input = new JsonObject() }, Root);
        FlowRunView run = null!;
        for (var i = 0; i < 400; i++)
        {
            run = await env.Service.RunAsync(Root, runId);
            if (run.Status == "completed") break;
            await env.SettleAsync();
            env.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(5);
        }
        Assert.Equal("completed", run.Status);
        Assert.False(await earlyDelivery.Task, "the signal was refused while the run was still running");
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"got":"Cy"}"""), run.Output));
    }

    [Fact]
    public async Task CancellingARunThatWaitsForASignal_EndsItCancelled()
    {
        await using var r = await StartAsync();
        await r.UntilAsync("waiting");
        await r.Env.Service.CancelAsync(Root, r.RunId);
        Assert.Equal("cancelled", (await r.UntilAsync("cancelled")).Status);
        Assert.False(await r.SignalAsync("ask", 1, new FlowSignalResult("yes")));
        var step = (await r.Env.Service.StepsAsync(Root, r.RunId, new FlowQuery())).Items.Single();
        Assert.Equal(("ask", "cancelled"), (step.NodeId, step.Status));
    }

    [Fact]
    public async Task TheWaitCostsNoStoreReadPerTick_ARunParkedForASignalIsNotClaimedAgainUntilItIsSignalled()
    {
        await using var r = await StartAsync();
        await r.UntilAsync("waiting");
        r.Env.Store.ResetCalls();
        r.Env.Advance(TimeSpan.FromSeconds(30));
        await r.Env.SettleAsync();
        // only the claim queries of the idle worker; the parked run is never taken
        Assert.Empty(r.Env.Store.Calls.Where(c => c is not (nameof(IFlowsStore.ClaimRunsAsync) or nameof(IFlowsStore.DueTasksAsync) or nameof(IFlowsStore.RemindableTasksAsync))));
        Assert.Equal("waiting", (await r.RunAsync()).Status);
    }

    [Fact]
    public async Task ASignalWithAnError_FailsTheStepWithThatCode_ItsOnErrorDecides()
    {
        await using var r = await StartAsync();
        await r.UntilAsync("waiting");
        Assert.True(await r.SignalAsync("ask", 1, new FlowSignalResult(Error: new FlowStepErrorInfo("remote_failed", "it broke"))));
        var run = await r.UntilAsync("failed");
        Assert.Equal(("remote_failed", "it broke", "ask"), ((string)run.Error!["code"]!, (string)run.Error["message"]!, (string)run.Error["nodeId"]!));
    }
}
