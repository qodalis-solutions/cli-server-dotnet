using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// A runtime job can run any action (contract section 17 and 7b): the kinds, the built-in actions, templates over { params, job, run, event, secrets }, and the parameters of a
/// test run (port of Node's jobs-any-action.test.ts and jobs-params.test.ts).
/// </summary>
public sealed class JobsAnyActionTests
{
    private static readonly QdPrincipal System = JobDefinitionsService.SystemCaller;

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Job(string name, string run, Action<JsonObject>? extra = null)
    {
        var def = J($$$"""{"name":"{{{name}}}","permissions":["commands:execute"],"run":{{{run}}}}""");
        extra?.Invoke(def);
        return def;
    }

    private static async Task<JobDefinitionException> Refused(Task task)
    {
        try
        {
            await task;
        }
        catch (JobDefinitionException ex)
        {
            return ex;
        }
        throw new Xunit.Sdk.XunitException("expected a JobDefinitionException");
    }

    // ------------------------------------------------------------------ which kinds a job may have

    [Fact]
    public async Task WithoutFlows_CommandHttpFlowUnavailable_WithFlowsAlsoEveryAvailableActionStep_NeverATriggerAControlStepActionCommandOrActionHttp()
    {
        await using var without = await JobsHost.StartAsync();
        Assert.Equal([("command", true), ("http", true), ("flow", false)], without.Jobs.Kinds().Select(k => (k.Type, k.Available)));
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var registry = h.Service<FlowStepRegistry>();
        registry.Register(new FlowStepType { Type = "acme.both", Title = "Both", Group = "acme", Ports = ["out", "error"], ConfigSchema = J("""{"type":"object","properties":{}}"""), Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject())) }, "acme");
        registry.Register(new FlowStepType { Type = "acme.branchy", Title = "Branchy", Group = "acme", Ports = ["yes", "no"], ConfigSchema = J("""{"type":"object","properties":{}}"""), Execute = (_, _) => Task.FromResult(FlowStepResult.Next("yes", new JsonObject())) }, "acme");
        var types = h.Jobs.Kinds().Where(k => k.Available).Select(k => k.Type).ToList();
        Assert.Subset(types.ToHashSet(), new HashSet<string> { "command", "http", "flow", "action.notify", "action.publishEvent", "acme.both" });
        foreach (var never in new[] { "action.command", "action.http", "acme.branchy", "control.set", "control.if", "trigger.manual", "trigger.event" }) Assert.DoesNotContain(never, types);
        Assert.Equal(2, types.Count(t => t is "command" or "http"));
    }

    [Fact]
    public async Task EveryKindCarriesItsGroupAndThePermissionsAJobOfThatKindNeeds()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var kinds = h.Jobs.Kinds();
        JobKindInfo K(string type) => kinds.Single(x => x.Type == type);
        Assert.Empty(K("command").RequiredPermissions);
        Assert.Null(K("command").Group);
        Assert.Equal(["http:request"], K("http").RequiredPermissions);
        Assert.Equal(["flows:run"], K("flow").RequiredPermissions);
        Assert.Equal("action", K("action.publishEvent").Group);
        Assert.Equal(["events:publish"], K("action.publishEvent").RequiredPermissions);
        Assert.Equal("Jobs", K("jobs.trigger").Group);
        Assert.Equal(["jobs:manage"], K("jobs.trigger").RequiredPermissions);
    }

    [Fact]
    public async Task AControlOrTriggerTypeActionCommandAndActionHttpAreRefusedAsAKind()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        foreach (var type in new[] { "control.set", "trigger.manual", "action.command", "action.http" })
            Assert.Equal("invalid_definition", (await Refused(h.Jobs.CreateAsync(System, Job($"bad-{type.Replace('.', '-')}", $$$"""{"type":"{{{type}}}","with":{}}""")))).Code);
    }

    // ------------------------------------------------------------------ action.notify and action.publishEvent

    [Fact]
    public async Task ActionNotifyRaisesItsNotification_WithTemplatesOverJobRunAndParams_TheKeyNamesTheJob()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await h.Jobs.CreateAsync(System, Job("tell", """{"type":"action.notify","with":{"severity":"warning","title":"From {{ job.name }}","message":"Hello {{ params.who }} (run {{ run.id }})"}}""",
            d => { d["permissions"] = new JsonArray(); d["params"] = J("""{"p":[{"name":"who","type":"string","default":"team"}]}""")["p"]!.DeepClone(); }));
        var result = await h.Jobs.TestAsync(System, "tell", J("""{"who":"Ana"}"""));
        Assert.Equal("completed", result.Status);
        var note = h.Service<IQdNotifications>().Get("flows:job:tell:action.notify")!;
        Assert.Equal(("warning", "From tell"), (note.Severity, note.Title));
        Assert.Matches(@"^Hello Ana \(run [0-9a-f-]{36}\)$", note.Message);
        // without values the default fills the rest
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "tell")).Status);
        Assert.StartsWith("Hello team (run ", h.Service<IQdNotifications>().Get("flows:job:tell:action.notify")!.Message);
    }

    [Fact]
    public async Task ActionPublishEventPublishesWithTheRunExecutionIdAsCorrelationIdAndOneHop()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var seen = new EventRecorder(h.Service<IQdEventBus>(), "billing:*");
        await h.Jobs.CreateAsync(System, Job("announce", """{"type":"action.publishEvent","with":{"event":"billing:nightly","data":{"job":"{{ job.name }}","n":"{{ params.n }}"}}}""",
            d => { d["permissions"] = new JsonArray("events:publish"); d["params"] = J("""{"p":[{"name":"n","type":"number","default":3}]}""")["p"]!.DeepClone(); }));
        await h.Scheduler.TriggerAsync("def:announce");
        var run = (await h.FinishedAsync("announce"))[0];
        Assert.Equal(JobExecutionStatus.Completed, run.Status);
        var e = Assert.Single(seen.Events);
        Assert.Equal(("billing:nightly", 1, run.Id), (e.Type, e.Hops, e.CorrelationId));
        Assert.Equal("announce", e.Data["job"]!.ToString());
        Assert.Equal("3", e.Data["n"]!.ToString());
    }

    [Fact]
    public async Task AJobWhosePermissionsDoNotCoverTheActionIsAnIssueAtSave()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        Assert.Equal("invalid_definition", (await Refused(h.Jobs.CreateAsync(System, Job("no-perm", """{"type":"action.publishEvent","with":{"event":"a:b"}}""", d => d["permissions"] = new JsonArray())))).Code);
    }

    // ------------------------------------------------------------------ templates: event, secrets and flows

    [Fact]
    public async Task AnOnEventJobReadsEventTypeAndEventData_ParamsAndEventWorkWithoutTheFlowsPlugin()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Job("on-ping", """{"type":"command","commands":["echo {{ event.type }} {{ event.data.n }}"]}""", d => d["onEvent"] = "ping:*"));
        await h.Service<IQdEventBus>().PublishAsync("ping:one", new { n = 5 });
        await h.FinishedAsync("on-ping");
        Assert.Equal(["echo ping:one 5"], h.Ran);
    }

    [Fact]
    public async Task SecretsInAJobNeedTheFlowsPlugin_AndAreMaskedInTheLogWithIt()
    {
        await using var without = await JobsHost.StartAsync();
        Assert.Equal("flows_required", (await Refused(without.Jobs.CreateAsync(System, Job("s", """{"type":"command","commands":["echo {{ secrets.desk }}"]}""")))).Code);
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true, FlowsConfigure = f => f.SetSecrets(new Dictionary<string, string> { ["desk"] = "desk-token-4711" }) });
        await h.Jobs.CreateAsync(System, Job("s", """{"type":"command","commands":["echo {{ secrets.desk }}"]}"""));
        var result = await h.Jobs.TestAsync(System, "s");
        Assert.Equal("completed", result.Status);
        var log = string.Join('\n', result.Logs.Select(l => l.Message));
        Assert.DoesNotContain("desk-token-4711", log);
        Assert.Contains("$ echo ", log);
        Assert.Contains("desk-token-4711", string.Join(' ', h.Ran));
    }

    [Fact]
    public async Task AFlowJobPassesItsTemplatedInput()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var flows = h.Service<FlowsService>();
        await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest
        {
            Name = "hello",
            Definition = JsonNode.Parse("""
                {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"say","type":"action.command","config":{"command":"echo flow {{ trigger.input.who }}"}},{"id":"done","type":"control.end","config":{}}],
                 "edges":[{"id":"e1","from":"trigger","to":"say","port":"out"},{"id":"e2","from":"say","to":"done","port":"out"}],"permissions":["commands:execute"]}
                """),
        });
        await flows.PublishAsync(FlowsService.SystemCaller, "hello");
        await h.Jobs.CreateAsync(System, Job("j-hello", """{"type":"flow","flow":"hello","input":{"who":"{{ params.who }}"}}""",
            d => { d["permissions"] = new JsonArray("flows:run"); d["params"] = J("""{"p":[{"name":"who","type":"string","default":"Ana"}]}""")["p"]!.DeepClone(); }));
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "j-hello")).Status);
        Assert.Contains("echo flow Ana", h.Ran);
    }

    // ------------------------------------------------------------------ parameters

    private static readonly string Greet = """{"name":"greet","params":[{"name":"name","type":"string","default":"world"}],"permissions":["commands:execute"],"run":{"type":"command","commands":["echo Hello, {{ params.name }}"]}}""";

    [Fact]
    public async Task TheTestRouteTakesParams_TheLogShowsTheRenderedCommand_WrongValuesAreInvalidInput()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, J(Greet));
        var tested = await h.Jobs.TestAsync(System, "greet", J("""{"name":"Test"}"""));
        Assert.Equal("completed", tested.Status);
        Assert.Contains("$ echo Hello, Test", tested.Logs.Select(l => l.Message));
        var defaults = await h.Jobs.TestAsync(System, "greet");
        Assert.Contains("$ echo Hello, world", defaults.Logs.Select(l => l.Message));
        var bad = await Refused(h.Jobs.TestAsync(System, "greet", J("""{"nope":1}""")));
        Assert.Equal((400, "invalid_input", "nope"), (bad.Status, bad.Code, bad.Field));
        var api = await h.Post("/greet/test", """{"params":{"name":"Api"}}""");
        Assert.Contains("$ echo Hello, Api", api["logs"]!.AsArray().Select(l => (string?)l!["message"]));
        Assert.Equal(400, (await h.Post("/greet/test", """{"params":{"name":5}}""")).Code);
    }

    [Fact]
    public async Task TheTerminalAndMcpTestTakeParams_TheLogShowsTheRenderedCommand()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, J(Greet));
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        var (_, text, _) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), "jobs definitions test greet --params '{\"name\":\"T2\"}' --json");
        Assert.Contains("$ echo Hello, T2", JsonNode.Parse(text)!["logs"]!.AsArray().Select(l => (string?)l!["message"]));
        var (_, badText, badBody) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), "jobs definitions test greet --params '{\"name\":5}'");
        Assert.Contains("name", badText);
        Assert.Equal(1, badBody.GetProperty("exitCode").GetInt32());
        var provider = new JobDefinitionsMcpToolProvider(h.Host.Services);
        var context = new McpToolContext(new QdPrincipal("r", "r", ["*"]), h.Host.Services);
        var test = (await provider.GetToolsAsync(context, CancellationToken.None)).Single(t => t.Name == "jobs_definitions_test");
        var result = await test.CallAsync!(J("""{"name":"greet","params":{"name":"Mcp"}}"""), context, CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Contains("echo Hello, Mcp", result.Structured!.ToJsonString());
        Assert.Contains("echo Hello, Mcp", h.Ran);
    }

    [Fact]
    public async Task YamlParamsIsWrittenAfterPermissionsAndReadBack_TheFileJobOfTheSpec()
    {
        await using var h = await JobsHost.StartAsync();
        const string yaml = "name: greet\npermissions: [commands:execute]\nparams:\n  - name: name\n    title: Name\n    type: string\n    default: world\nrun:\n  type: command\n  commands:\n    - echo Hello, {{ params.name }}\n";
        var checkedYaml = h.Jobs.YamlCheck(System, JsonValue.Create(yaml));
        Assert.Equal("[]", checkedYaml["errors"]!.ToJsonString());
        Assert.Equal("""[{"name":"name","title":"Name","type":"string","default":"world"}]""", checkedYaml["jobs"]![0]!["definition"]!["params"]!.ToJsonString());
        await h.Jobs.CreateAsync(System, (JsonObject)checkedYaml["jobs"]![0]!["definition"]!.DeepClone());
        var written = await h.Jobs.ToYamlAsync(System, new JsonArray("greet"), null);
        // the writer's canonical form: a plain scalar with {{ }} is quoted, the commands are a flow list
        Assert.Equal("name: greet\npermissions: [commands:execute]\nparams:\n  - name: name\n    title: Name\n    type: string\n    default: world\nrun:\n  type: command\n  commands: [\"echo Hello, {{ params.name }}\"]\n", written);
    }
}
