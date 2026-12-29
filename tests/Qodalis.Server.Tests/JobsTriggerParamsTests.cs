using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// Triggering a job with parameters: the API, the terminal, MCP, the scheduler, and a job that runs <c>jobs.trigger</c> (port of Node's jobs-params.test.ts and the params part of
/// jobs-any-action.test.ts).
/// </summary>
public sealed class JobsTriggerParamsTests
{
    private const string Jobs = "/api/v1/qd/jobs";
    private static readonly QdPrincipal System = JobDefinitionsService.SystemCaller;

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static readonly string Greet = """{"name":"greet","params":[{"name":"name","type":"string","default":"world"}],"permissions":["commands:execute"],"run":{"type":"command","commands":["echo Hello, {{ params.name }}"]}}""";

    [Fact]
    public async Task ATemplateReadsParamsJobAndRun_ATriggerGivesValues_TheDefaultsFillTheRest_TheRunRecordsThem()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, J(Greet));
        var listed = await h.Get("/def:greet", prefix: Jobs);
        Assert.Equal("""[{"name":"name","type":"string","default":"world"}]""", listed["params"]!.ToJsonString());
        Assert.Equal(200, (await h.Post("/def:greet/trigger", "{}", prefix: Jobs)).Code);
        await h.FinishedAsync("greet");
        Assert.Equal(["echo Hello, world"], h.Ran.ToArray());
        var second = await h.Post("/def:greet/trigger", """{"params":{"name":"Ana"}}""", prefix: Jobs);
        Assert.Equal(200, second.Code);
        var runs = await h.FinishedAsync("greet", 2);
        Assert.Equal(["echo Hello, world", "echo Hello, Ana"], h.Ran.ToArray());
        var run = runs[0];
        Assert.Equal("""{"name":"Ana"}""", JsonSerializer.Serialize(run.Properties["params"]));
        Assert.Equal("command", run.Properties["kind"]?.ToString());
    }

    [Fact]
    public async Task ATriggerWithWrongValuesIs400InvalidInputWithTheField_AJobWithoutParamsTakesNone()
    {
        await using var h = await JobsHost.StartAsync();
        var required = J(Greet);
        required["params"] = JsonNode.Parse("""[{"name":"count","type":"number","required":true}]""");
        await h.Jobs.CreateAsync(System, required);
        var bad = await h.Post("/def:greet/trigger", """{"params":{"count":"x"}}""", prefix: Jobs);
        Assert.Equal((400, "invalid_input", "count"), (bad.Code, (string?)bad["code"], (string?)bad["field"]));
        var missing = await h.Post("/def:greet/trigger", """{"params":{}}""", prefix: Jobs);
        Assert.Equal((400, "count"), (missing.Code, (string?)missing["field"]));
        var notAnObject = await h.Post("/def:greet/trigger", """{"params":[1]}""", prefix: Jobs);
        Assert.Equal((400, "params"), (notAnObject.Code, (string?)notAnObject["field"]));
        await h.Jobs.CreateAsync(System, J("""{"name":"plain","run":{"type":"command","commands":["echo x"]},"permissions":["commands:execute"]}"""));
        var extra = await h.Post("/def:plain/trigger", """{"params":{"a":1}}""", prefix: Jobs);
        Assert.Equal((400, "a"), (extra.Code, (string?)extra["field"]));
        Assert.Equal(200, (await h.Post("/def:plain/trigger", "{}", prefix: Jobs)).Code);
        Assert.Equal(404, (await h.Post("/nope/trigger", """{"params":{}}""", prefix: Jobs)).Code);
    }

    [Fact]
    public async Task TheTestRouteAndTheTerminalTakeParams_TheLogShowsTheRenderedCommand()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, J(Greet));
        var tested = await h.Jobs.TestAsync(System, "greet", J("""{"name":"Test"}"""));
        Assert.Equal("completed", tested.Status);
        Assert.Contains("$ echo Hello, Test", tested.Logs.Select(l => l.Message));
        var refused = await Assert.ThrowsAsync<JobDefinitionException>(() => h.Jobs.TestAsync(System, "greet", J("""{"nope":1}""")));
        Assert.Equal((400, "invalid_input", "nope"), (refused.Status, refused.Code, refused.Field));
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        var registry = h.Service<ICliCommandRegistry>();
        var (_, text, _) = await ConfigCommands.RunAsync(h.Client, registry, "jobs trigger greet --params '{\"name\":\"Term\"}' --json");
        var term = JsonNode.Parse(text)!;
        Assert.True((bool)term["ok"]!);
        Assert.Equal("def:greet", (string?)term["id"]);
        await h.FinishedAsync("greet");
        Assert.Contains("echo Hello, Term", h.Ran);
        var (_, badText, bad) = await ConfigCommands.RunAsync(h.Client, registry, "jobs trigger greet --params '{\"name\":5}'");
        Assert.Equal(1, bad.GetProperty("exitCode").GetInt32());
        Assert.Contains("name", badText);
        var (_, notJson, notJsonBody) = await ConfigCommands.RunAsync(h.Client, registry, "jobs trigger greet --params nope");
        Assert.Equal(1, notJsonBody.GetProperty("exitCode").GetInt32());
        Assert.Contains("--params must be JSON", notJson);
        var (_, viaTest, _) = await ConfigCommands.RunAsync(h.Client, registry, "jobs definitions test greet --params '{\"name\":\"T2\"}' --json");
        Assert.Contains("$ echo Hello, T2", JsonNode.Parse(viaTest)!["logs"]!.AsArray().Select(l => (string?)l!["message"]));
    }

    [Fact]
    public async Task McpJobsTriggerTakesParams_ARefusedValueIsAToolError()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, J(Greet));
        var provider = new JobsMcpToolProvider(h.Service<IServiceScopeFactory>());
        var context = new McpToolContext(new QdPrincipal("r", "r", ["*"]), h.Host.Services);
        var trigger = (await provider.GetToolsAsync(context, CancellationToken.None)).Single(t => t.Name == "jobs_trigger");
        Assert.Contains("params", trigger.InputSchema!["properties"]!.AsObject().Select(p => p.Key));
        var result = await trigger.CallAsync!(J("""{"id":"greet","params":{"name":"Mcp"}}"""), context, CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Equal("Job triggered: def:greet", result.Text);
        await h.FinishedAsync("greet");
        Assert.Contains("echo Hello, Mcp", h.Ran);
        var bad = await trigger.CallAsync!(J("""{"id":"greet","params":{"nope":1}}"""), context, CancellationToken.None);
        Assert.True(bad.IsError);
        Assert.Contains("nope", bad.Text);
        Assert.True((await trigger.CallAsync!(J("""{"id":"greet","params":[]}"""), context, CancellationToken.None)).IsError);
    }

    private sealed class ParamJob : IQdJob
    {
        public List<string?> Seen { get; } = [];

        public JsonArray? Params => (JsonArray)JsonNode.Parse("""[{"name":"n","type":"number","default":2}]""")!;

        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
        {
            lock (Seen) Seen.Add(context.Params?.ToJsonString());
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ACodeJobDeclaresParamsAndGetsTheCheckedValuesInItsContext_AScheduledRunGetsTheDefaults()
    {
        await using var h = await JobsHost.StartAsync();
        var job = new ParamJob();
        h.Scheduler.Register(job, new QdJobOptions { Id = "code-job", Name = "code-job", MaxRetries = 0 });
        var info = (await h.Get("/code-job", prefix: Jobs));
        Assert.Equal("""[{"name":"n","type":"number","default":2}]""", info["params"]!.ToJsonString());
        await h.Scheduler.TriggerAsync("code-job");
        await JobsHost.WaitAsync(() => job.Seen.Count == 1);
        await h.Scheduler.TriggerWithOutcomeAsync("code-job", J("""{"n":7}"""));
        await JobsHost.WaitAsync(() => job.Seen.Count == 2);
        Assert.Equal(["""{"n":2}""", """{"n":7}"""], job.Seen);
        await Assert.ThrowsAsync<Qodalis.Server.Parameters.ParameterValuesException>(() => h.Scheduler.TriggerWithOutcomeAsync("code-job", J("""{"n":"x"}""")));
        Assert.Equal(2, job.Seen.Count);
    }

    [Fact]
    public async Task AQueuedRunKeepsTheValuesOfItsTrigger()
    {
        await using var h = await JobsHost.StartAsync();
        var job = new ParamJob();
        h.Scheduler.Register(job, new QdJobOptions { Id = "queued", Name = "queued", MaxRetries = 0, OverlapPolicy = JobOverlapPolicy.Queue });
        await h.Scheduler.TriggerAsync("queued");
        await h.Scheduler.TriggerWithOutcomeAsync("queued", J("""{"n":5}"""));
        await JobsHost.WaitAsync(() => job.Seen.Count == 2, 8000);
        Assert.Contains("""{"n":5}""", job.Seen);
    }

    [Fact]
    public async Task AJobThatRunsJobsTrigger_PassesParamsToAnotherJob_AndWaitsForIt()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await h.Jobs.CreateAsync(System, J("""{"name":"greeter","permissions":["commands:execute"],"params":[{"name":"name","type":"string","default":"w"}],"run":{"type":"command","commands":["echo hi {{ params.name }}"]}}"""));
        await h.Jobs.CreateAsync(System, J("""{"name":"via-step","permissions":["jobs:manage"],"params":[{"name":"n","type":"number","default":1}],"run":{"type":"jobs.trigger","with":{"job":"greeter","wait":true,"params":{"name":"Step {{ params.n }}"}}}}"""));
        var result = await h.Jobs.TestAsync(System, "via-step");
        Assert.Equal("completed", result.Status);
        Assert.Contains("echo hi Step 1", h.Ran);
        // the wait is part of the step: by the time it returned the other job's run had ended
        Assert.Equal(1, (await h.FinishedAsync("greeter")).Count);
        await h.Jobs.CreateAsync(System, J("""{"name":"via-bad","permissions":["jobs:manage"],"run":{"type":"jobs.trigger","with":{"job":"greeter","params":{"nope":1}}}}"""));
        var bad = await h.Jobs.TestAsync(System, "via-bad");
        Assert.Equal("failed", bad.Status);
        Assert.Contains("config_error", bad.Error);
        Assert.Contains("nope", bad.Error);
    }
}
