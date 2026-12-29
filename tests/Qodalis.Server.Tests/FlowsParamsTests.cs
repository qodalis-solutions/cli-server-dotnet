using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>Parameters on flows (contract section 7b), port of Node's <c>flows-params.test.ts</c>: the manual trigger's <c>params</c>, the schedule trigger's <c>input</c>, their YAML.</summary>
public sealed class FlowsParamsTests
{
    private const string Params = """[{"name":"amount","type":"number","required":true},{"name":"order","title":"Order","type":"string","default":"none"},{"name":"level","type":"select","options":["low","high"],"default":"low"}]""";

    /// <summary>A host whose job registry only keeps the jobs: schedule triggers are then available (the test fires them itself).</summary>
    private static async Task<(FlowsApiHost Host, FlowsFakeJobRegistry Jobs)> ScheduledAsync()
    {
        var jobs = new FlowsFakeJobRegistry();
        return (await FlowsApiHost.StartAsync(qd: c => c.Services.AddSingleton<IQdJobRegistry>(jobs)), jobs);
    }

    private static JsonObject Manual(string config) => (JsonObject)JsonNode.Parse("""
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":CONFIG},{"id":"done","type":"control.end","config":{"output":{"got":"{{ trigger.input }}"}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
        """.Replace("CONFIG", config))!;

    private static async Task<string> PublishAsync(FlowsApiHost h, string name, JsonObject definition, bool enable = false)
    {
        var flow = await h.Service<FlowsService>().CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        await h.Service<FlowsService>().PublishAsync(FlowsService.SystemCaller, flow.Id);
        if (enable) await h.Service<FlowsService>().SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        return flow.Id;
    }

    private static async Task<List<(string?, string?)>> IssuesAsync(FlowsApiHost h, string config)
    {
        var service = h.Service<FlowsService>();
        var flow = await service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create($"f{Guid.NewGuid():N}"[..8]), Definition = Manual(config) });
        var result = await service.ValidateAsync(FlowsService.SystemCaller, flow.Id);
        return [.. result.Issues.Select(i => (i.NodeId, i.Field))];
    }

    [Fact]
    public async Task BothParamsAndAnInputSchemaIsAnIssue_ABadListIsReportedAtItsFieldOnTheTrigger()
    {
        await using var h = await FlowsApiHost.StartAsync();
        Assert.Empty(await IssuesAsync(h, $"{{\"params\":{Params}}}"));
        Assert.Equal([("trigger", "inputSchema")], await IssuesAsync(h, $"{{\"params\":{Params},\"inputSchema\":{{\"type\":\"object\"}}}}"));
        Assert.Equal([("trigger", "params.0.name")], await IssuesAsync(h, """{"params":[{"name":"Bad","type":"string"}]}"""));
        Assert.Equal([("trigger", "params.0.options")], await IssuesAsync(h, """{"params":[{"name":"a","type":"select"}]}"""));
    }

    [Fact]
    public async Task ARunGetsTheCheckedValuesWithTheDefaultsAsTriggerInput_WrongValuesAre400InvalidInputWithTheField()
    {
        await using var h = await FlowsApiHost.StartAsync();
        await PublishAsync(h, "ask", Manual($"{{\"params\":{Params}}}"));
        var started = await h.Post("/ask/run", """{"input":{"amount":12}}""");
        Assert.Equal(202, started.Code);
        var run = await h.FinishedAsync(started["runId"]!.GetValue<string>());
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        var expected = JsonNode.Parse("""{"amount":12,"order":"none","level":"low"}""");
        Assert.True(JsonNode.DeepEquals(expected, run["input"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"got":{"amount":12,"order":"none","level":"low"}}"""), run["output"]));
        async Task<(int, string?, string?)> Bad(string input)
        {
            var res = await h.Post("/ask/run", $$"""{"input":{{input}}}""");
            return (res.Code, res["error"]?.GetValue<string>(), res["field"]?.GetValue<string>());
        }
        Assert.Equal((400, "invalid_input", "amount"), await Bad("{}"));
        Assert.Equal((400, "invalid_input", "amount"), await Bad("""{"amount":"x"}"""));
        Assert.Equal((400, "invalid_input", "level"), await Bad("""{"amount":1,"level":"mid"}"""));
        Assert.Equal((400, "invalid_input", "extra"), await Bad("""{"amount":1,"extra":true}"""));
    }

    [Fact]
    public async Task TheFlowDetailCarriesInputSchema_BuiltFromParamsOrTheWrittenSchema_AbsentWhenTheTriggerAsksForNothing()
    {
        await using var h = await FlowsApiHost.StartAsync();
        await PublishAsync(h, "with-params", Manual($"{{\"params\":{Params}}}"));
        await PublishAsync(h, "with-schema", Manual("""{"inputSchema":{"type":"object","properties":{"a":{"type":"string"}}}}"""));
        await PublishAsync(h, "with-nothing", Manual("{}"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"type":"object","properties":{"amount":{"type":"number","title":"amount"},"order":{"type":"string","title":"Order","default":"none"},"level":{"type":"string","enum":["low","high"],"title":"level","default":"low"}},"required":["amount"]}
            """), (await h.Get("/with-params"))["inputSchema"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"string"}}}"""), (await h.Get("/with-schema"))["inputSchema"]));
        Assert.False(((JsonObject)(await h.Get("/with-nothing")).Body!).ContainsKey("inputSchema"));
    }

    [Fact]
    public async Task TheRawInputSchemaStillWorksAsBefore()
    {
        await using var h = await FlowsApiHost.StartAsync();
        await PublishAsync(h, "raw", Manual("""{"inputSchema":{"type":"object","required":["a"],"properties":{"a":{"type":"string"}}}}"""));
        Assert.Equal(400, (await h.Post("/raw/run", """{"input":{}}""")).Code);
        Assert.Equal(202, (await h.Post("/raw/run", """{"input":{"a":"x"}}""")).Code);
    }

    [Fact]
    public async Task TheScheduleTriggerTakesInput_EveryRunGetsTheFixedValuesAsTriggerInputWithScheduledAt()
    {
        var (host, jobs) = await ScheduledAsync();
        await using var h = host;
        var id = await PublishAsync(h, "nightly", (JsonObject)JsonNode.Parse("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.schedule","config":{"cron":"0 3 * * *","input":{"target":"reports","limit":5}}},
              {"id":"done","type":"control.end","config":{"output":{"target":"{{ trigger.input.target }}","limit":"{{ trigger.input.limit }}"}}}],
             "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
            """)!, enable: true);
        await h.Service<FlowTriggers>().SyncAsync();
        var runId = (await jobs.FireAsync(id))["runId"] as string;
        Assert.False(string.IsNullOrEmpty(runId));
        var run = await h.FinishedAsync(runId!);
        Assert.Equal(("reports", 5), (run["input"]!["target"]!.GetValue<string>(), run["input"]!["limit"]!.GetValue<int>()));
        Assert.False(string.IsNullOrEmpty(run["input"]!["scheduledAt"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"target":"reports","limit":5}"""), run["output"]));
    }

    [Fact]
    public async Task Yaml_TriggerParamsAndTriggerInputAreRead_AndWrittenBackInTheOrderParamsThenInputSchema_CronTimeZoneInput()
    {
        var (host, _) = await ScheduledAsync();
        await using var h = host;
        var service = h.Service<FlowsService>();
        const string text = "name: p\ntrigger:\n  type: manual\n  params:\n    - name: amount\n      title: Amount\n      type: number\n      required: true\n    - name: note\n      type: text\nsteps:\n  - id: s\n    type: set\n    with:\n      values: { a: 1 }\n";
        var read = await service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(text));
        Assert.Empty(read.Errors);
        var config = ((JsonArray)read.Flows[0].Definition["nodes"]!)[0]!["config"];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"params":[{"name":"amount","title":"Amount","type":"number","required":true},{"name":"note","type":"text"}]}"""), config));
        await service.ImportYamlAsync(FlowsService.SystemCaller, JsonValue.Create(text));
        var output = (await service.ToYamlAsync(FlowsService.SystemCaller, new FlowYamlExportRequest { Ids = new JsonArray("p") })).Yaml;
        Assert.Contains("trigger:\n  type: manual\n  params:\n    - name: amount\n      title: Amount\n      type: number\n      required: true\n    - name: note\n      type: text\n", output);
        Assert.Empty((await service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(output))).Errors);

        const string sched = "name: s\ntrigger:\n  type: schedule\n  cron: \"0 3 * * *\"\n  time_zone: Europe/Bucharest\n  input:\n    target: reports\nsteps:\n  - id: s\n    type: set\n    with:\n      values: { a: 1 }\n";
        var sRead = await service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(sched));
        Assert.Empty(sRead.Errors);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"cron":"0 3 * * *","timeZone":"Europe/Bucharest","input":{"target":"reports"}}"""), ((JsonArray)sRead.Flows[0].Definition["nodes"]!)[0]!["config"]));
        await service.ImportYamlAsync(FlowsService.SystemCaller, JsonValue.Create(sched));
        var sOut = (await service.ToYamlAsync(FlowsService.SystemCaller, new FlowYamlExportRequest { Ids = new JsonArray("s") })).Yaml;
        Assert.Contains("trigger:\n  type: schedule\n  cron: 0 3 * * *\n  time_zone: Europe/Bucharest\n  input:\n    target: reports\n", sOut);
        Assert.Empty((await service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(sOut))).Errors);
    }
}
