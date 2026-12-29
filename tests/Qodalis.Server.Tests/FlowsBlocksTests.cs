using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The built-in blocks of section 7d: log, check, loop, wait for an event and run a flow (port of Node's flows-blocks.test.ts; the webhook tests are in FlowsWebhookTests).</summary>
public sealed class FlowsBlocksTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    private sealed class Capture : ILogger
    {
        public readonly List<string> Lines = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var name = logLevel switch { LogLevel.Warning => "warn", LogLevel.Information => "info", _ => logLevel.ToString().ToLowerInvariant() };
            lock (Lines) Lines.Add($"{name} {formatter(state, exception)}");
        }

        public string[] All()
        {
            lock (Lines) return [.. Lines];
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly Capture Logs = new();
        public readonly FlowsServiceEnv Env;

        public Rig(JsonObject? settings = null)
        {
            Env = new FlowsServiceEnv(new FlowsServiceEnvOptions { Logger = Logs, Settings = settings });
        }

        public async Task<Rig> StartAsync()
        {
            await Env.StartAsync();
            return this;
        }

        public async Task<string> PublishAsync(string name, JsonObject definition)
        {
            var made = await Env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
            await Env.Service.PublishAsync(Root, made.Id);
            return made.Id;
        }

        public async Task<FlowRunView> RunAsync(string name, JsonObject definition, JsonObject? input = null)
        {
            await PublishAsync(name, definition);
            var runId = await Env.Service.StartRunAsync(name, new FlowRunRequest { Input = input ?? new JsonObject() }, Root);
            await Env.SettleAsync();
            return await Env.Service.RunAsync(Root, runId);
        }

        public async Task<string> StartAsync(string name, JsonObject definition, JsonObject? input = null)
        {
            await PublishAsync(name, definition);
            var runId = await Env.Service.StartRunAsync(name, new FlowRunRequest { Input = input ?? new JsonObject() }, Root);
            await Env.SettleAsync();
            return runId;
        }

        public async Task<FlowRunView> RunOfAsync(string runId) => await Env.Service.RunAsync(Root, runId);

        public async Task<IReadOnlyList<FlowRunStepRecord>> StepsAsync(string runId) => (await Env.Service.StepsAsync(Root, runId, new FlowQuery { Size = "100" })).Items;

        public ValueTask DisposeAsync() => Env.DisposeAsync();
    }

    private static async Task<Rig> NewRigAsync() => await new Rig().StartAsync();

    private static double Num(JsonNode? node) => Qodalis.Server.Expressions.FlowExpression.IsNumber(node, out var d) ? d : double.NaN;

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Def(string nodes, string edges, string extra = "") =>
        J($$$"""{"schema":1,{{{extra}}}"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{{{nodes}}}],"edges":[{{{edges}}}]}""");

    private static string E(string id, string from, string port, string to) => $$$"""{"id":"{{{id}}}","from":"{{{from}}}","to":"{{{to}}}","port":"{{{port}}}"}""";

    // ---------------------------------------------------------------------------------------------------- log and check

    [Fact]
    public async Task Log_WritesTheLevelTheMessageAndTheDataToTheServerLogAndTheStepRow()
    {
        await using var r = await NewRigAsync();
        var done = await r.RunAsync("logging", Def(
            """{"id":"say","type":"action.log","config":{"level":"warning","message":"hello {{ trigger.input.who }}","data":{"n":"{{ trigger.input.n }}"}}},{"id":"done","type":"control.end","config":{"output":"{{ steps.say.output.message }}"}}""",
            string.Join(",", E("e1", "trigger", "out", "say"), E("e2", "say", "out", "done"))), J("""{"who":"ann","n":3}"""));
        Assert.Equal("hello ann", done.Output!.GetValue<string>());
        Assert.Contains(r.Logs.All(), l => l.StartsWith("warn ") && l.Contains("hello ann") && l.Contains("\"n\""));
        var step = (await r.StepsAsync(done.Id)).Single(s => s.NodeId == "say");
        Assert.Equal("warning", step.Output!["level"]!.GetValue<string>());
        Assert.Equal("hello ann", step.Output["message"]!.GetValue<string>());
        Assert.Equal(3, Num(step.Output["data"]!["n"]!));
    }

    private static JsonObject CheckFlow(bool onError) => Def(
        """{"id":"ok","type":"control.assert","config":{"condition":"trigger.input.n > 0","message":"n must be positive"}},{"id":"done","type":"control.end","config":{"output":"fine"}},{"id":"caught","type":"control.end","config":{"output":"{{ steps.ok.error.code }}:{{ steps.ok.error.message }}"}}""",
        string.Join(",", new[] { E("e1", "trigger", "out", "ok"), E("e2", "ok", "out", "done") }.Concat(onError ? [E("e3", "ok", "error", "caught")] : [])));

    [Fact]
    public async Task Check_ContinuesWhenTrue_FalseFailsTheStepWithCheckFailed_WhichTheErrorPortCanCatch()
    {
        await using var r = await NewRigAsync();
        Assert.Equal("fine", (await r.RunAsync("assert-ok", CheckFlow(false), J("""{"n":1}"""))).Output!.GetValue<string>());
        var failed = await r.RunAsync("assert-fail", CheckFlow(false), J("""{"n":0}"""));
        Assert.Equal("failed", failed.Status);
        Assert.Equal(("check_failed", "n must be positive", "ok"), (failed.Error!["code"]!.GetValue<string>(), failed.Error["message"]!.GetValue<string>(), failed.Error["nodeId"]!.GetValue<string>()));
        Assert.Equal("check_failed:n must be positive", (await r.RunAsync("assert-caught", CheckFlow(true), J("""{"n":0}"""))).Output!.GetValue<string>());
    }

    [Fact]
    public async Task YamlNames_LogAndCheckHaveShortNamesAndWriteBack()
    {
        await using var r = await NewRigAsync();
        const string yaml = "name: yaml-blocks\ntrigger:\n  type: manual\nsteps:\n  - id: say\n    type: log\n    level: info\n    message: hi\n  - id: verify\n    type: check\n    condition: \"1 == 1\"\n    message: broken\n";
        var read = await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(yaml));
        Assert.Empty(read.Errors);
        var types = read.Flows[0].Definition["nodes"]!.AsArray().Select(n => n!["type"]!.GetValue<string>()).ToList();
        Assert.Equal(["trigger.manual", "action.log", "control.assert"], types);
        await r.Env.Service.ImportYamlAsync(Root, JsonValue.Create(yaml));
        var text = (await r.Env.Service.ToYamlAsync(Root, new FlowYamlExportRequest { Ids = new JsonArray("yaml-blocks") })).Yaml;
        Assert.Contains("type: log", text);
        Assert.Contains("type: check", text);
        Assert.Empty((await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(text))).Errors);
    }

    // ---------------------------------------------------------------------------------------------------- run a flow

    private static JsonObject Child(string output = """{"doubled":"{{ trigger.input.n * 2 }}"}""", bool fail = false) => Def(
        fail ? """{"id":"boom","type":"control.fail","config":{"message":"child broke"}}""" : $$$"""{"id":"done","type":"control.end","config":{"output":{{{output}}}}}""",
        E("e1", "trigger", "out", fail ? "boom" : "done"));

    private static JsonObject Parent(string config, bool onError = false, string extra = "\"permissions\":[\"flows:run\"],") => Def(
        $$$$"""{"id":"call","type":"control.subflow","config":{{{{config}}}}},{"id":"done","type":"control.end","config":{"output":{"got":"{{ steps.call.output }}"}}},{"id":"caught","type":"control.end","config":{"output":{"error":"{{ steps.call.error.code }}","message":"{{ steps.call.error.message }}"}}}""",
        string.Join(",", new[] { E("e1", "trigger", "out", "call"), E("e2", "call", "out", "done") }.Concat(onError ? [E("e3", "call", "error", "caught")] : [])), extra);

    [Fact]
    public async Task Subflow_WaitsForTheOtherRunAndEndsWithItsOutput()
    {
        await using var r = await NewRigAsync();
        await r.PublishAsync("doubler", Child());
        var done = await r.RunAsync("caller", Parent("""{"flow":"doubler","input":{"n":"{{ trigger.input.n }}"}}"""), J("""{"n":21}"""));
        Assert.Equal("completed", done.Status);
        Assert.Equal(42, Num(done.Output!["got"]!["doubled"]!));
        var runs = await r.Env.Service.RunsAsync(Root, new FlowQuery { Flow = "doubler" });
        Assert.Equal(1, runs.Total);
        var childRun = await r.RunOfAsync(runs.Items[0].Id);
        Assert.Equal((1, done.CorrelationId), (childRun.Hops, childRun.CorrelationId));
        Assert.Equal("flow", childRun.Trigger!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task Subflow_WithoutWaitItEndsWithTheRunIdAtOnce()
    {
        await using var r = await NewRigAsync();
        await r.PublishAsync("doubler", Child());
        var done = await r.RunAsync("nowait", Parent("""{"flow":"doubler","input":{"n":1},"wait":false}"""));
        Assert.Matches("[0-9a-f-]{36}", done.Output!["got"]!["runId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Subflow_AFailingSubflowFailsTheStepWithSubflowFailed_AndTheErrorPortCatchesIt()
    {
        await using var r = await NewRigAsync();
        await r.PublishAsync("broken", Child(fail: true));
        var failed = await r.RunAsync("uncaught", Parent("""{"flow":"broken"}"""));
        Assert.Equal("failed", failed.Status);
        Assert.Equal(("subflow_failed", "call"), (failed.Error!["code"]!.GetValue<string>(), failed.Error["nodeId"]!.GetValue<string>()));
        Assert.Contains("child broke", failed.Error["message"]!.GetValue<string>());
        var caught = await r.RunAsync("caught", Parent("""{"flow":"broken"}""", true));
        Assert.Equal("subflow_failed", caught.Output!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Subflow_CancellingTheParentCancelsTheRunItWaitsFor()
    {
        await using var r = await NewRigAsync();
        await r.PublishAsync("slow", Def("""{"id":"nap","type":"control.wait","config":{"duration":"1h"}},{"id":"done","type":"control.end","config":{}}""", string.Join(",", E("e1", "trigger", "out", "nap"), E("e2", "nap", "out", "done"))));
        var runId = await r.StartAsync("outer", Parent("""{"flow":"slow"}"""));
        var childId = (await r.Env.Service.RunsAsync(Root, new FlowQuery { Flow = "slow" })).Items[0].Id;
        Assert.Equal("waiting", (await r.RunOfAsync(runId)).Status);
        await r.Env.Service.CancelAsync(Root, runId);
        await r.Env.SettleAsync();
        Assert.Equal("cancelled", (await r.RunOfAsync(runId)).Status);
        Assert.Equal("cancelled", (await r.RunOfAsync(childId)).Status);
    }

    [Fact]
    public async Task Subflow_AFlowThatStartsItselfIsStoppedByTheDepthLimit()
    {
        await using var r = await NewRigAsync();
        var done = await r.RunAsync("loopy", Parent("""{"flow":"loopy"}""", true));
        Assert.Equal("completed", done.Status);
        Assert.Contains("\"error\":\"too_deep\"", done.Output!.ToJsonString());
        Assert.Equal(8, (await r.Env.Service.RunsAsync(Root, new FlowQuery { Flow = "loopy", Size = "100" })).Items.Count);
    }

    [Fact]
    public async Task Subflow_NeedsFlowsRunAmongTheFlowPermissions_AndRefusesANameThatDoesNotExist()
    {
        await using var r = await NewRigAsync();
        var noPerm = Parent("""{"flow":"x"}""", extra: "\"permissions\":[],");
        var made = await r.Env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("np"), Definition = noPerm });
        var refused = await Assert.ThrowsAsync<FlowsException>(() => r.Env.Service.PublishAsync(Root, made.Id));
        Assert.Equal("invalid_definition", refused.Code);
        var missing = await r.RunAsync("ghost", Parent("""{"flow":"nothing-here"}"""));
        Assert.Equal("failed", missing.Status);
        Assert.Equal("not_found", missing.Error!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Subflow_Yaml_RunFlow()
    {
        await using var r = await NewRigAsync();
        const string yaml = "name: yaml-sub\npermissions: [flows:run]\ntrigger:\n  type: manual\nsteps:\n  - id: go\n    type: run_flow\n    flow: doubler\n    input: { n: 2 }\n    wait: false\n";
        Assert.Empty((await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(yaml))).Errors);
        await r.Env.Service.ImportYamlAsync(Root, JsonValue.Create(yaml));
        Assert.Contains("type: run_flow", (await r.Env.Service.ToYamlAsync(Root, new FlowYamlExportRequest { Ids = new JsonArray("yaml-sub") })).Yaml);
    }

    // ---------------------------------------------------------------------------------------------------- loop

    private static JsonObject LoopFlow(string items, string extra = "", string sayMessage = "item {{ vars.item }} #{{ vars.item_index }}", string sumValues = """{"total":"{{ vars.total + vars.item }}","seen":"{{ steps.each.output.index }}"}""") => Def(
        $$$$"""{"id":"each","type":"control.loop","config":{"items":"{{{{items}}}}"{{{{extra}}}}}},{"id":"sum","type":"control.set","config":{"values":{{{{sumValues}}}}}},{"id":"say","type":"action.log","config":{"message":"{{{{sayMessage}}}}"}},{"id":"done","type":"control.end","config":{"output":{"total":"{{ vars.total }}","count":"{{ steps.each.output.count }}"}}}""",
        string.Join(",", E("e1", "trigger", "out", "each"), E("e2", "each", "each", "sum"), E("e3", "sum", "out", "say"), E("e4", "say", "out", "each"), E("e5", "each", "done", "done")),
        "\"variables\":{\"total\":0},");

    private static JsonObject Numbers(params int[] n) => new() { ["numbers"] = new JsonArray([.. n.Select(i => (JsonNode?)JsonValue.Create(i))]) };

    [Fact]
    public async Task Loop_GoesThroughTheListOneItemAtATimeWithVarsAsAndTheIndex_ThenLeavesByDoneWithTheCount()
    {
        await using var r = await NewRigAsync();
        var done = await r.RunAsync("summing", LoopFlow("trigger.input.numbers"), Numbers(3, 4, 5));
        Assert.Equal("completed", done.Status);
        Assert.Equal((12, 3), (Num(done.Output!["total"]!), Num(done.Output["count"]!)));
        Assert.Equal(["item 3 #0", "item 4 #1", "item 5 #2"], r.Logs.All().Where(l => l.Contains("item ")).Select(l => l.Replace("info ", "")).ToArray());
        Assert.Equal(["each", "each", "each", "done"], (await r.StepsAsync(done.Id)).Where(s => s.NodeId == "each").Select(s => s.Port).ToArray());
    }

    [Fact]
    public async Task Loop_AnEmptyListGoesStraightToDone_AsRenamesTheVariable_TheSameLoopWorksTwiceInARun()
    {
        await using var r = await NewRigAsync();
        var empty = await r.RunAsync("empty", LoopFlow("trigger.input.numbers"), Numbers());
        Assert.Equal((0, 0), (Num(empty.Output!["total"]!), Num(empty.Output["count"]!)));
        var renamed = await r.RunAsync("renamed", LoopFlow("trigger.input.numbers", ",\"as\":\"n\"", "n {{ vars.n }} {{ vars.n_index }}", """{"total":"{{ vars.total + vars.n }}"}"""), Numbers(1, 2));
        Assert.Equal((3, 2), (Num(renamed.Output!["total"]!), Num(renamed.Output["count"]!)));
    }

    [Fact]
    public async Task Loop_ANonListOrMoreThan1000ItemsFailsTheStepWithConfigError_ACycleWithoutALoopOrWaitIsStillRefused()
    {
        await using var r = await NewRigAsync();
        var bad = await r.RunAsync("notlist", LoopFlow("trigger.input.numbers"), J("""{"numbers":"x"}"""));
        Assert.Equal("failed", bad.Status);
        Assert.Equal(("config_error", "each"), (bad.Error!["code"]!.GetValue<string>(), bad.Error["nodeId"]!.GetValue<string>()));
        var big = await r.RunAsync("toobig", LoopFlow("trigger.input.numbers"), Numbers([.. Enumerable.Range(0, 1001)]));
        Assert.Equal("config_error", big.Error!["code"]!.GetValue<string>());
        var cycle = Def("""{"id":"a","type":"control.set","config":{"values":{"x":1}}},{"id":"b","type":"control.set","config":{"values":{"y":1}}}""", string.Join(",", E("e1", "trigger", "out", "a"), E("e2", "a", "out", "b"), E("e3", "b", "out", "a")));
        var made = await r.Env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("cycle"), Definition = cycle });
        Assert.Equal("invalid_definition", (await Assert.ThrowsAsync<FlowsException>(() => r.Env.Service.PublishAsync(Root, made.Id))).Code);
    }

    // A run clones its state once and then works on it in place (a step does not copy it), so the work of a loop grows with its items, not their square.
    // The test shows that the run completes and counts every pass; it does not assert speed (a loaded machine is slow), the timeout only catches a hang.
    [Fact]
    public async Task Loop_OfThe1000ItemsWithA3StepBodyCompletes_EveryPassCountsTowardMaxRunSteps()
    {
        await using var r = await NewRigAsync();
        var done = await r.RunAsync("many", LoopFlow("trigger.input.numbers"), Numbers([.. Enumerable.Range(0, 1000)])).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("completed", done.Status);
        Assert.Equal((499_500, 1000), (Num(done.Output!["total"]!), Num(done.Output["count"]!)));
        Assert.True(Num(done.State["stepCount"]!) > 3000);
    }

    [Fact]
    public async Task Loop_OfThe200ItemsWithALoweredMaxRunSteps_EveryPassCountsTowardTheLimit()
    {
        await using (var r = await new Rig(J("""{"maxRunSteps":650}""")).StartAsync())
        {
            var done = await r.RunAsync("many", LoopFlow("trigger.input.numbers"), Numbers([.. Enumerable.Range(0, 200)]));
            Assert.Equal("completed", done.Status);
            Assert.Equal((19_900, 200), (Num(done.Output!["total"]!), Num(done.Output["count"]!)));
            Assert.True(Num(done.State["stepCount"]!) > 600);
        }
        await using (var r = await new Rig(J("""{"maxRunSteps":500}""")).StartAsync())
        {
            var failed = await r.RunAsync("too-many", LoopFlow("trigger.input.numbers"), Numbers([.. Enumerable.Range(0, 200)]));
            Assert.Equal("failed", failed.Status);
            Assert.Equal("step_limit", failed.Error!["code"]!.GetValue<string>());
        }
    }

    // Prints the time of a run of N items (QD_FLOWS_TIMING=1), the way the performance of a loop is measured
    [Theory]
    [InlineData(125)]
    [InlineData(1000)]
    public async Task Loop_Timing_PrintsTheTimeOfTheRun(int count)
    {
        if (Environment.GetEnvironmentVariable("QD_FLOWS_TIMING") != "1") return;
        await using var r = await NewRigAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var done = await r.RunAsync("timed", LoopFlow("trigger.input.numbers"), Numbers([.. Enumerable.Range(0, count)])).WaitAsync(TimeSpan.FromSeconds(120));
        Console.Error.WriteLine($"TIMING loop {count} x 3 steps: {watch.ElapsedMilliseconds} ms ({done.Status})");
        Assert.Equal("completed", done.Status);
    }

    [Fact]
    public async Task Loop_Timing_PrintsTheTimeOf1000ItemsWith30Steps()
    {
        if (Environment.GetEnvironmentVariable("QD_FLOWS_TIMING") != "1") return;
        var nodes = new List<string> { """{"id":"each","type":"control.loop","config":{"items":"trigger.input.numbers"}}""", """{"id":"done","type":"control.end","config":{"output":{"total":"{{ vars.total }}"}}}""" };
        var edges = new List<string> { E("e1", "trigger", "out", "each"), E("e2", "each", "each", "s0"), E("e3", "each", "done", "done") };
        for (var i = 0; i < 29; i++)
        {
            nodes.Add("{\"id\":\"s" + i + "\",\"type\":\"control.set\",\"config\":{\"values\":{\"total\":\"{{ vars.total + vars.item }}\"}}}");
            edges.Add(E($"x{i}", $"s{i}", "out", i == 28 ? "each" : $"s{i + 1}"));
        }
        var flow = Def(string.Join(",", nodes), string.Join(",", edges), "\"variables\":{\"total\":0},");
        await using var r = await new Rig(J("""{"maxRunSteps":100000}""")).StartAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        FlowRunView done;
        try { done = await r.RunAsync("timed30", flow, Numbers([.. Enumerable.Range(0, 1000)])).WaitAsync(TimeSpan.FromSeconds(120)); }
        catch (FlowsException e) { throw new Exception(e.ToBody().ToJsonString()); }
        Console.Error.WriteLine($"TIMING loop 1000 x 30 steps: {watch.ElapsedMilliseconds} ms ({done.Status}, {done.State["stepCount"]} steps)");
        Assert.Equal("completed", done.Status);
    }

    [Fact]
    public async Task Loop_Yaml_EachAndDoneWireTheLoop_AStepLeadingBackIsAPlainNext()
    {
        await using var r = await NewRigAsync();
        const string yaml = "name: yaml-loop\ntrigger:\n  type: manual\nsteps:\n  - id: each\n    type: loop\n    items: trigger.input.names\n    as: name\n    each: greet\n    done: finish\n  - id: greet\n    type: log\n    message: \"hello {{ vars.name }}\"\n    next: each\n  - id: finish\n    type: end\n";
        var read = await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(yaml));
        Assert.Empty(read.Errors);
        var edges = read.Flows[0].Definition["edges"]!.AsArray().Select(e => $"{e!["from"]}.{e["port"]}>{e["to"]}").ToList();
        Assert.Contains("each.each>greet", edges);
        Assert.Contains("each.done>finish", edges);
        Assert.Contains("greet.out>each", edges);
        await r.Env.Service.ImportYamlAsync(Root, JsonValue.Create(yaml));
        var text = (await r.Env.Service.ToYamlAsync(Root, new FlowYamlExportRequest { Ids = new JsonArray("yaml-loop") })).Yaml;
        Assert.Matches(@"type: loop\n\s+items: trigger.input.names\n\s+as: name\n\s+each: greet\n", text);
        Assert.Empty((await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(text))).Errors);
    }

    // ---------------------------------------------------------------------------------------------------- wait for an event

    private static JsonObject WaitFlow(string config) => Def(
        $$$$"""{"id":"wait","type":"control.waitForEvent","config":{{{{config}}}}},{"id":"got","type":"control.end","config":{"output":{"type":"{{ steps.wait.output.event.type }}","n":"{{ steps.wait.output.event.data.n }}"}}},{"id":"late","type":"control.end","config":{"output":"timed out"}}""",
        string.Join(",", E("e1", "trigger", "out", "wait"), E("e2", "wait", "out", "got"), E("e3", "wait", "timeout", "late")));

    private static async Task<string> StartWaitingAsync(Rig r, string name, string config)
    {
        var runId = await r.StartAsync(name, WaitFlow(config));
        Assert.Equal("waiting", (await r.RunOfAsync(runId)).Status);
        return runId;
    }

    private static async Task PublishEventAsync(Rig r, string type, object data)
    {
        await r.Env.Bus.PublishAsync(type, data);
        await r.Env.SettleAsync();
    }

    [Fact]
    public async Task WaitForEvent_ResumesByOutWithTheFirstMatchingEvent_IgnoringOthers()
    {
        await using var r = await NewRigAsync();
        var runId = await StartWaitingAsync(r, "waiting", """{"event":"acme:order","filter":"event.data.n > 5","timeout":"1h"}""");
        await PublishEventAsync(r, "acme:other", new { n = 10 });
        await PublishEventAsync(r, "acme:order", new { n = 1 });
        Assert.Equal("waiting", (await r.RunOfAsync(runId)).Status);
        await PublishEventAsync(r, "acme:order", new { n = 9 });
        var done = await r.RunOfAsync(runId);
        Assert.Equal(("acme:order", 9), (done.Output!["type"]!.GetValue<string>(), Num(done.Output["n"]!)));
        // a later event does nothing and the waiter is gone
        await PublishEventAsync(r, "acme:order", new { n = 99 });
        Assert.Equal(0, await r.Env.Store.CountEventWaitsAsync());
    }

    [Fact]
    public async Task WaitForEvent_MatchComparesEventPathsWithValuesByEquality_WithOrWithoutAFilter_TheValuesAreTemplates_TheNoteKeepsItForARebuild()
    {
        await using var r = await NewRigAsync();
        var flow = WaitFlow("""{"event":"acme:order","match":{"data.shop":"{{ trigger.input.shop }}","data.vip":true},"filter":"event.data.n > 5","timeout":"1h"}""");
        await r.PublishAsync("matching", flow);
        var runId = await r.Env.Service.StartRunAsync("matching", new FlowRunRequest { Input = J("""{"shop":"north"}""") }, Root);
        await r.Env.SettleAsync();
        // the right type with another shop, a missing vip, and a failing filter are all ignored
        await PublishEventAsync(r, "acme:order", new { shop = "south", vip = true, n = 9 });
        await PublishEventAsync(r, "acme:order", new { shop = "north", n = 9 });
        await PublishEventAsync(r, "acme:order", new { shop = "north", vip = true, n = 1 });
        Assert.Equal("waiting", (await r.RunOfAsync(runId)).Status);
        var note = (await r.StepsAsync(runId)).Single(x => x.NodeId == "wait").Output!;
        Assert.Equal("north", note["match"]!["data.shop"]!.GetValue<string>());
        Assert.True(note["match"]!["data.vip"]!.GetValue<bool>());
        await PublishEventAsync(r, "acme:order", new { shop = "north", vip = true, n = 9 });
        var done = await r.RunOfAsync(runId);
        Assert.Equal(("acme:order", 9), (done.Output!["type"]!.GetValue<string>(), Num(done.Output["n"]!)));
        // alone: a number equals its text, `event.` in front of the path is allowed, the type is a path too
        var alone = await StartWaitingAsync(r, "match-alone", """{"event":"acme:seven","match":{"event.data.n":7,"type":"acme:seven"},"timeout":"1h"}""");
        await PublishEventAsync(r, "acme:eight", new { n = 7 });
        await PublishEventAsync(r, "acme:seven", new { n = "8" });
        Assert.Equal("waiting", (await r.RunOfAsync(alone)).Status);
        await PublishEventAsync(r, "acme:seven", new { n = "7" });
        var second = await r.RunOfAsync(alone);
        Assert.Equal(("acme:seven", "7"), (second.Output!["type"]!.GetValue<string>(), second.Output["n"]!.GetValue<string>()));
    }

    [Fact]
    public async Task WaitForEvent_ARunParkedThroughOneCopy_IsResumedByAnEventConsumedByAnother_AndNoWaitIsLeftAfterCancelOrRunEnd()
    {
        await using var r = await NewRigAsync();
        var runId = await StartWaitingAsync(r, "two-copies", """{"event":"acme:wake","timeout":"1h"}""");
        // a second copy: its own bus and its own flows.waits consumer over the same store and service
        var second = new Qodalis.Server.Services.QdEventBus(null, r.Env.Time);
        await using var other = new FlowEventWaiters(() => r.Env.Service, r.Env.Store, second, r.Env.Time);
        await other.StartAsync();
        await second.StartAsync();
        await second.PublishAsync("acme:wake", new { n = 5 });
        await second.IdleAsync();
        await r.Env.SettleAsync();
        var done = await r.RunOfAsync(runId);
        Assert.Equal(("completed", "acme:wake"), (done.Status, done.Output!["type"]!.GetValue<string>()));
        Assert.Equal(0, await r.Env.Store.CountEventWaitsAsync(runId));

        // cancelled while it waits: the row goes with the run, deleted by run id by whichever process ends it
        var cancelled = await StartWaitingAsync(r, "cancelled", """{"event":"acme:never","timeout":"1h"}""");
        Assert.Equal(1, await r.Env.Store.CountEventWaitsAsync(cancelled));
        await r.Env.Service.CancelAsync(Root, cancelled);
        await r.Env.SettleAsync();
        Assert.Equal("cancelled", (await r.RunOfAsync(cancelled)).Status);
        Assert.Equal(0, await r.Env.Store.CountEventWaitsAsync());
    }

    [Fact]
    public async Task WaitForEvent_WaitsForOneExactType_AnEventOfAnotherTypeOfTheNamespaceDoesNotSatisfyIt_AndAPatternIsInvalid()
    {
        await using var r = await NewRigAsync();
        var runId = await StartWaitingAsync(r, "exact", """{"event":"shop:refund","timeout":"1h"}""");
        await PublishEventAsync(r, "shop:other", new { n = 1 });
        Assert.Equal("waiting", (await r.RunOfAsync(runId)).Status);
        await PublishEventAsync(r, "shop:refund", new { n = 3 });
        var done = await r.RunOfAsync(runId);
        Assert.Equal(("shop:refund", 3), (done.Output!["type"]!.GetValue<string>(), Num(done.Output["n"]!)));
        var flow = await r.Env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("ns" + Guid.NewGuid().ToString("N")[..6]), Definition = WaitFlow("""{"event":"shop:*","timeout":"1h"}""") });
        Assert.Contains(flow.Issues, i => i.Code == "invalid_field" && i.Field == "event" && i.NodeId == "wait");
    }

    [Fact]
    public async Task WaitForEvent_TheRowOfAStepThatLeftByItsTimeout_IsDeleted_WhileTheRunGoesOn()
    {
        await using var r = await NewRigAsync();
        var def = Def("""{"id":"wait","type":"control.waitForEvent","config":{"event":"acme:never","timeout":"1s"}},{"id":"nap","type":"control.wait","config":{"duration":"1h"}},{"id":"done","type":"control.end","config":{}}""",
            string.Join(",", E("e1", "trigger", "out", "wait"), E("e2", "wait", "timeout", "nap"), E("e3", "nap", "out", "done"), E("e4", "wait", "out", "done")));
        var runId = await r.StartAsync("rowgone", def);
        Assert.Equal(1, await r.Env.Store.CountEventWaitsAsync(runId));
        r.Env.Advance(TimeSpan.FromSeconds(2));
        await r.Env.SettleAsync();
        Assert.Equal("waiting", (await r.RunOfAsync(runId)).Status); // asleep on the next step
        Assert.Equal(0, await r.Env.Store.CountEventWaitsAsync(runId));
    }

    [Fact]
    public async Task WaitForEvent_LeavesByTheTimeoutPortWhenNothingMatchesInTime_AndAnEventAfterItIsIgnored()
    {
        await using var r = await NewRigAsync();
        var runId = await StartWaitingAsync(r, "short", """{"event":"acme:never","timeout":"1s"}""");
        r.Env.Advance(TimeSpan.FromSeconds(2));
        await r.Env.SettleAsync();
        Assert.Equal("timed out", (await r.RunOfAsync(runId)).Output!.GetValue<string>());
        await PublishEventAsync(r, "acme:never", new { n = 1 });
        Assert.Equal("timed out", (await r.RunOfAsync(runId)).Output!.GetValue<string>());
    }

    [Fact]
    public async Task WaitForEvent_TwoRunsWaitingForTheSameEventAreBothResumed()
    {
        await using var r = await NewRigAsync();
        var a = await StartWaitingAsync(r, "twin-a", """{"event":"acme:go","timeout":"1h"}""");
        var b = await StartWaitingAsync(r, "twin-b", """{"event":"acme:go","timeout":"1h"}""");
        await PublishEventAsync(r, "acme:go", new { n = 7 });
        foreach (var id in new[] { a, b })
        {
            var done = await r.RunOfAsync(id);
            Assert.Equal(("acme:go", 7), (done.Output!["type"]!.GetValue<string>(), Num(done.Output["n"]!)));
        }
    }

    [Theory]
    [InlineData("""{"event":"a:b","timeout":"1h"}""", "")]
    [InlineData("""{"event":"a:b"}""", "timeout")]
    [InlineData("""{"event":"a:b","timeout":"soon"}""", "timeout")]
    [InlineData("""{"event":"a:b","timeout":"1h","filter":"event.data.n >"}""", "filter")]
    public async Task WaitForEvent_Validation_TheTimeoutIsRequiredAndAtMost30Days_TheFilterMustParse(string config, string fields)
    {
        await using var r = await NewRigAsync();
        var flow = await r.Env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("v" + Guid.NewGuid().ToString("N")[..6]), Definition = WaitFlow(config) });
        Assert.Equal(fields, string.Join(",", flow.Issues.Where(i => i.NodeId == "wait").Select(i => i.Field)));
    }

    [Fact]
    public async Task WaitForEvent_AWaitIsARowInTheStore_WithItsRunsPermissions_AndTheRowGoesWithTheEvent()
    {
        await using var r = await NewRigAsync();
        var runId = await StartWaitingAsync(r, "rowed", """{"event":"acme:wake","timeout":"1h"}""");
        var row = (await r.Env.Store.ListEventWaitsAsync(["acme:wake"])).Single();
        Assert.Equal((runId, "acme:wake"), (row.RunId, row.Type));
        Assert.NotNull(JsonNode.Parse(row.MatchJson!)!["permissions"]);
        // nothing is kept in memory: the row is all there is
        for (var i = 0; i < 50; i++) await r.Env.Bus.PublishAsync("acme:noise", new { i });
        await Task.Delay(50);
        Assert.Equal(1, await r.Env.Store.CountEventWaitsAsync(runId));
        await PublishEventAsync(r, "acme:wake", new { n = 1 });
        Assert.Equal("completed", (await r.RunOfAsync(runId)).Status);
    }

    [Fact]
    public async Task WaitForEvent_Yaml_MatchIsAMapWrittenUnderTheStep_ASwitchReadsBooleanAndNumberCaseKeysAsTheirText()
    {
        await using var r = await NewRigAsync();
        const string yaml = """
            name: match-yaml
            trigger:
              type: manual
            steps:
              - id: waiting
                type: wait_for_event
                event: acme:order
                match:
                  data.shop: north
                  data.n: 3
                timeout: 1h
                on_timeout: end
              - id: pick
                type: switch
                value: steps.waiting.output.event.data.n
                cases:
                  3: three
                  true: yes
                  2.5: half
                default: end
              - id: three
                type: log
                message: three
                next: end
              - id: yes
                type: log
                message: yes
                next: end
              - id: half
                type: log
                message: half
            """;
        var read = await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(yaml + "\n"));
        Assert.Empty(read.Errors);
        var def = read.Flows[0].Definition;
        var nodes = def["nodes"]!.AsArray().Select(n => n!.AsObject()).ToList();
        var match = nodes.Single(n => n["id"]!.GetValue<string>() == "waiting")["config"]!["match"]!;
        Assert.Equal("north", match["data.shop"]!.GetValue<string>());
        Assert.Equal(3, Num(match["data.n"]!));
        Assert.Equal(["3", "true", "2.5"], nodes.Single(n => n["id"]!.GetValue<string>() == "pick")["config"]!["cases"]!.AsArray().Select(c => c!.GetValue<string>()).ToArray());
        Assert.Equal(["case:2.5", "case:3", "case:true"], def["edges"]!.AsArray().Where(e => e!["from"]!.GetValue<string>() == "pick").Select(e => e!["port"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray());
        await r.Env.Service.ImportYamlAsync(Root, JsonValue.Create(yaml + "\n"));
        var text = (await r.Env.Service.ToYamlAsync(Root, new FlowYamlExportRequest { Ids = new JsonArray("match-yaml") })).Yaml;
        Assert.Matches(@"match:\n\s+data\.shop: north\n\s+data\.n: 3\n\s+timeout: 1h", text);
        var again = await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(text));
        Assert.Empty(again.Errors);
        Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(def, again.Flows[0].Definition));
    }

    [Fact]
    public async Task WaitForEvent_Yaml_TimeoutIsASettingAndOnTimeoutIsThePort()
    {
        await using var r = await NewRigAsync();
        const string yaml = "name: yaml-wait\ntrigger:\n  type: manual\nsteps:\n  - id: hold\n    type: wait_for_event\n    event: acme:ok\n    filter: event.data.n > 1\n    timeout: 2d\n    on_timeout: escalate\n  - id: done\n    type: end\n  - id: escalate\n    type: fail\n    message: nobody answered\n";
        var read = await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(yaml));
        Assert.Empty(read.Errors);
        var def = read.Flows[0].Definition;
        var config = def["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "hold")!["config"]!;
        Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(J("""{"event":"acme:ok","filter":"event.data.n > 1","timeout":"2d"}"""), config));
        Assert.Equal(["out>done", "timeout>escalate"], def["edges"]!.AsArray().Where(e => e!["from"]!.GetValue<string>() == "hold").Select(e => $"{e!["port"]}>{e["to"]}").Order(StringComparer.Ordinal).ToArray());
        await r.Env.Service.ImportYamlAsync(Root, JsonValue.Create(yaml));
        var text = (await r.Env.Service.ToYamlAsync(Root, new FlowYamlExportRequest { Ids = new JsonArray("yaml-wait") })).Yaml;
        Assert.Matches(@"timeout: 2d\n\s+on_timeout: escalate", text);
        Assert.Empty((await r.Env.Service.YamlCheckAsync(Root, JsonValue.Create(text))).Errors);
    }
}
