using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Contract sections 23.2 and 23.3: debug runs (trace, pause, step, mocks, fromRun) and their rules.</summary>
public sealed class FlowsDebugTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;
    private static readonly QdPrincipal Runner = new("u1", "runner", ["flows:read", "flows:run"]);
    private static readonly QdPrincipal Editor = new("u2", "editor", ["flows:read", "flows:run", "flows:edit"]);

    private static JsonObject Config(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Node(string id, string type, string? config = null) => FlowsRules225Tests.Node(id, type, config == null ? null : Config(config));

    private static JsonObject Edge(string from, string to, string port = "out") => FlowsRules225Tests.Edge(from, to, port);

    private static Task<string> PublishAsync(FlowsServiceEnv env, string name, JsonArray nodes, JsonArray edges, JsonArray? permissions = null) => FlowsRules225Tests.PublishAsync(env, name, nodes, edges, permissions);

    private static Task<string> ThreeStepsAsync(FlowsServiceEnv env) => PublishAsync(env, "three",
        [Node("trigger", "trigger.manual"), Node("a", "control.set", """{"values":{"x":"{{ trigger.input.n }}"}}"""), Node("b", "control.set", """{"values":{"y":2}}"""), Node("done", "control.end")],
        [Edge("trigger", "a"), Edge("a", "b"), Edge("b", "done")]);

    private static async Task<FlowsException> Refused(Task task) => await Assert.ThrowsAsync<FlowsException>(() => task);

    [Fact]
    public async Task AnOrdinaryRun_RecordsNoTrace_AndHasNoDebugFlag()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await ThreeStepsAsync(env);
        var runId = await env.Service.StartRunAsync("three", new FlowRunRequest { Input = JsonNode.Parse("""{"n":5}""") }, Root);
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.False(run.Debug);
        Assert.Null(run.State["debug"]);
        Assert.All((await env.Service.StepsAsync(Root, runId)).Items, s => Assert.Null(s.Trace));
    }

    [Fact]
    public async Task StartingADebugRun_NeedsFlowsEdit_403Forbidden_AndPauseBreakpointsAndMocksNeedDebug_400()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await ThreeStepsAsync(env);
        var forbidden = await Refused(env.Service.StartRunAsync("three", new FlowRunRequest { Debug = true }, Runner));
        Assert.Equal((403, "forbidden"), (forbidden.Status, forbidden.Code));
        Assert.NotNull(await env.Service.StartRunAsync("three", new FlowRunRequest { Debug = true }, Editor));
        var without = await Refused(env.Service.StartRunAsync("three", new FlowRunRequest { Pause = JsonValue.Create("first") }, Editor));
        Assert.Equal((400, "invalid_request"), (without.Status, without.Code));
        Assert.Equal("invalid_request", (await Refused(env.Service.StartRunAsync("three", new FlowRunRequest { Debug = true, Pause = JsonValue.Create("sometimes") }, Editor))).Code);
    }

    [Fact]
    public async Task AMockOfAnUnknownStepAnUnknownPortOrATrigger_IsRefused_AndABreakpointOnAnUnknownStepToo()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await ThreeStepsAsync(env);
        async Task<string> Code(string mocks, string? breakpoints = null) =>
            (await Refused(env.Service.StartRunAsync("three", new FlowRunRequest { Debug = true, Mocks = mocks == "" ? null : JsonNode.Parse(mocks), Breakpoints = breakpoints == null ? null : JsonNode.Parse(breakpoints) }, Editor))).Code;
        Assert.Equal("invalid_request", await Code("""{"nope":{"port":"out"}}"""));
        Assert.Equal("invalid_request", await Code("""{"a":{"port":"sideways"}}"""));
        Assert.Equal("invalid_request", await Code("""{"trigger":{"port":"out"}}"""));
        Assert.Equal("invalid_request", await Code("""{"done":{"port":"out"}}"""));
        Assert.Equal("invalid_request", await Code("", """["nope"]"""));
        Assert.Equal("invalid_request", await Code("", """[1]"""));
    }

    [Fact]
    public async Task AMockedStep_IsNotExecuted_ItsPortAndOutputAreUsed_AndTheTraceSaysMocked()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await PublishAsync(env, "mocky",
            [Node("trigger", "trigger.manual"), Node("cmd", "action.command", """{"command":"echo real"}"""), Node("done", "control.end", """{"output":"{{ steps.cmd.output.text }}"}""")],
            [Edge("trigger", "cmd"), Edge("cmd", "done")], new JsonArray("commands:execute"));
        var runId = await env.Service.StartRunAsync("mocky", new FlowRunRequest { Debug = true, Mocks = JsonNode.Parse("""{"cmd":{"port":"out","output":{"text":"pretend"}}}""") }, Root);
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal(("completed", "pretend"), (run.Status, run.Output!.GetValue<string>()));
        Assert.Empty(env.Executor.Ran);
        var row = (await env.Service.StepsAsync(Root, runId)).Items.Single(s => s.NodeId == "cmd");
        Assert.True((bool)row.Trace!["mocked"]!);
    }

    [Fact]
    public async Task FromRun_TakesTheInputAndThePayloadOfAnotherRun_AlsoWithoutDebug_AndNeedsToReadIt()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await ThreeStepsAsync(env);
        var first = await env.Service.StartRunAsync("three", new FlowRunRequest { Input = JsonNode.Parse("""{"n":41}""") }, Root);
        await env.SettleAsync();
        var again = await env.Service.StartRunAsync("three", new FlowRunRequest { FromRun = first }, Root);
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, again);
        Assert.False(run.Debug);
        Assert.Equal(41, (int)run.State["vars"]!["x"]!);
        Assert.Equal(41, (int)run.Input!["n"]!);
        Assert.Equal("not_found", (await Refused(env.Service.StartRunAsync("three", new FlowRunRequest { FromRun = "nope" }, Root))).Code);
        Assert.Equal("forbidden", (await Refused(env.Service.StartRunAsync("three", new FlowRunRequest { FromRun = first }, new QdPrincipal("u", "u", ["flows:run"])))).Code);
    }

    [Fact]
    public async Task APausedRun_IsWaitingForTheDebugger_NothingOfTheStepHasRun_AndTheDebugEndpointAnswersItsPause()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await ThreeStepsAsync(env);
        var runId = await env.Service.StartRunAsync("three", new FlowRunRequest { Input = JsonNode.Parse("""{"n":1}"""), Debug = true, Pause = JsonValue.Create("first") }, Editor);
        await env.SettleAsync();
        var run = await env.Service.RunAsync(Root, runId);
        Assert.Equal("waiting", run.Status);
        Assert.Equal(("debugger", "a", "paused before a"), (run.WaitingFor!.Kind, run.WaitingFor.NodeId, run.WaitingFor.Detail));
        Assert.Equal("""{"step":"a"}""", run.WaitingFor.Data!.ToJsonString());
        Assert.Empty((await env.Service.StepsAsync(Root, runId)).Items);
        // the wait ends by itself after an hour
        Assert.Equal(FlowTime.Iso(env.Time.GetUtcNow().AddHours(1)), run.WaitingFor.Until);
        // permission and state rules of the answer
        Assert.Equal("forbidden", (await Refused(env.Service.DebugActionAsync(Runner, runId, new JsonObject { ["action"] = "step" }))).Code);
        Assert.Equal("invalid_request", (await Refused(env.Service.DebugActionAsync(Editor, runId, new JsonObject { ["action"] = "jump" }))).Code);
        var answered = await env.Service.DebugActionAsync(Editor, runId, new JsonObject { ["action"] = "step" });
        Assert.Equal("step", (string)answered["action"]!);
        await env.SettleAsync();
        Assert.Equal("b", (await env.Service.RunAsync(Root, runId)).WaitingFor!.NodeId);
        // a pause that is no longer there is not_paused (a second answer for the same pause)
        var done = await env.Service.DebugActionAsync(Editor, runId, new JsonObject { ["action"] = "continue" });
        await env.SettleAsync();
        Assert.Equal("completed", (await env.Service.RunAsync(Root, runId)).Status);
        Assert.Equal("not_paused", (await Refused(env.Service.DebugActionAsync(Editor, runId, new JsonObject { ["action"] = "continue" }))).Code);
        _ = done;
    }

    [Fact]
    public async Task TheDebugEndpoint_OfAnOrdinaryRun_IsNotDebug409_AndTheBodyReplacesTheBreakpoints()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        await ThreeStepsAsync(env);
        var plain = await env.Service.StartRunAsync("three", new FlowRunRequest { Input = JsonNode.Parse("""{"n":1}""") }, Root);
        await env.SettleAsync();
        var notDebug = await Refused(env.Service.DebugActionAsync(Root, plain, new JsonObject { ["action"] = "step" }));
        Assert.Equal((409, "not_debug"), (notDebug.Status, notDebug.Code));
        var runId = await env.Service.StartRunAsync("three", new FlowRunRequest { Input = JsonNode.Parse("""{"n":1}"""), Debug = true, Pause = JsonValue.Create("first") }, Root);
        await env.SettleAsync();
        // continue to the end with a breakpoint set in the answer: it pauses before b
        await env.Service.DebugActionAsync(Root, runId, new JsonObject { ["action"] = "continue", ["breakpoints"] = new JsonArray("b") });
        await env.SettleAsync();
        var paused = await env.Service.RunAsync(Root, runId);
        Assert.Equal(("waiting", "b"), (paused.Status, paused.WaitingFor!.NodeId));
        var bad = await Refused(env.Service.DebugActionAsync(Root, runId, new JsonObject { ["action"] = "continue", ["breakpoints"] = new JsonArray("nope") }));
        Assert.Equal("invalid_request", bad.Code);
        await env.Service.DebugActionAsync(Root, runId, new JsonObject { ["action"] = "stop" });
        await env.SettleAsync();
        Assert.Equal("cancelled", (await env.Service.RunAsync(Root, runId)).Status);
        Assert.Equal("not_paused", (await Refused(env.Service.DebugActionAsync(Root, runId, new JsonObject { ["action"] = "step" }))).Code);
    }

    [Fact]
    public async Task TheTraceOfARetry_SaysRetryScheduled_AndTheTraceMasksSecrets()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { Secrets = new() { ["TOKEN"] = "s3cret-value-9" } });
        await env.StartAsync();
        var boom = Node("boom", "action.command", """{"command":"boom {{ secrets.TOKEN }}"}""");
        boom["policy"] = Config("""{"retries":1,"retryDelay":"1m"}""");
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("retrier"), Definition = new JsonObject { ["schema"] = 1, ["permissions"] = new JsonArray("commands:execute"), ["nodes"] = new JsonArray(Node("trigger", "trigger.manual"), boom, Node("done", "control.end")), ["edges"] = new JsonArray(Edge("trigger", "boom"), Edge("boom", "done")) } });
        await env.Service.PublishAsync(Root, made.Id);
        var runId = await env.Service.StartRunAsync("retrier", new FlowRunRequest { Debug = true }, Root);
        await env.SettleAsync();
        var row = (await env.Service.StepsAsync(Root, runId)).Items.Single(s => s.NodeId == "boom");
        var events = row.Trace!["events"]!.AsArray().Select(e => (string)e!["what"]!).ToList();
        Assert.Contains("started", events);
        Assert.Contains("retry scheduled", events);
        var all = row.Trace.ToJsonString();
        Assert.DoesNotContain("s3cret-value-9", all);
        Assert.Contains("***", all);
        env.Advance(TimeSpan.FromMinutes(2));
        await env.SettleAsync();
        var second = (await env.Service.StepsAsync(Root, runId)).Items.Single(s => s.NodeId == "boom");
        Assert.Contains("attempt 2", second.Trace!.ToJsonString());
    }

    [Fact]
    public void ATraceOver64KB_IsCutWithTruncated_AndTheValuesOver2000CharsAreCut()
    {
        var raw = new JsonObject { ["values"] = new JsonObject { ["big"] = "{{ x }}" } };
        var evaluations = FlowTrace.Evaluations(raw, new JsonObject { ["values"] = new JsonObject { ["big"] = new string('x', 5000) } }, null, v => v);
        Assert.Equal(2001, ((string)evaluations[0]!["value"]!).Length);
        var trace = FlowTrace.New();
        var many = (JsonArray)trace["evaluations"]!;
        for (var i = 0; i < 50; i++) many.Add(new JsonObject { ["path"] = $"p{i}", ["source"] = "{{ a }}", ["value"] = new string('y', 2000) });
        var events = (JsonArray)trace["events"]!;
        for (var i = 0; i < 3; i++) events.Add(new JsonObject { ["at"] = "t", ["what"] = "started" });
        var sealedTrace = FlowTrace.Seal(trace);
        Assert.True((bool)sealedTrace["truncated"]!);
        Assert.True(sealedTrace.ToJsonString().Length <= 64 * 1024);
        Assert.True(sealedTrace["evaluations"]!.AsArray().Count < 50);
    }
}
