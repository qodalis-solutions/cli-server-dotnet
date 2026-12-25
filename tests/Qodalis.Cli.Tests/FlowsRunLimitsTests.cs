using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Plugin.Flows.Yaml;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>How long a run may live and take (maxRunDays, maxRunSteps) in validation and publishing, the one list of reserved flow names, and the check block (<c>control.assert</c>).</summary>
public class FlowsRunLimitsTests
{
    private static readonly CliPrincipal Root = FlowsService.SystemCaller;

    // ------------------------------------------------------------------ maxRunDays in validation

    private static FlowStepRegistry WithTasks()
    {
        // The task and event wait steps are not built in: the harness types stand for them (their settings are not checked)
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry);
        registry.Register(FlowsVectorSteps.HumanTask() with { ConfigSchema = Schema("title", "actors", "due") }, "flows");
        registry.Register(new FlowStepType
        {
            Type = "control.waitForEvent", Title = "Wait for an event", Group = "control", Ports = ["out", "timeout"],
            ConfigSchema = Schema("event", "timeout"),
        }, "flows");
        return registry;
    }

    private static JsonObject Schema(params string[] names)
    {
        var properties = new JsonObject();
        foreach (var name in names) properties[name] = new JsonObject();
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    private static JsonObject Def(string id, string type, string config) => JsonNode.Parse(
        "{\"schema\":1,\"nodes\":[{\"id\":\"trigger\",\"type\":\"trigger.manual\",\"config\":{}},{\"id\":\"" + id + "\",\"type\":\"" + type + "\",\"config\":" + config
        + "}],\"edges\":[{\"id\":\"e1\",\"from\":\"trigger\",\"to\":\"" + id + "\",\"port\":\"out\"}]}")!.AsObject();

    private static List<string> Fields(JsonObject definition, int? maxRunDays)
    {
        var all = FlowValidator.Validate(definition, WithTasks(), new FlowValidationContext(_ => true, null, maxRunDays));
        return [.. all.Where(i => i.Message.Contains("maxRunDays")).Select(i => $"{i.NodeId}.{i.Field}")];
    }

    [Fact]
    public void ATaskDueTimeAWaitOrAnEventWaitLongerThanTheRunMayLive_IsAnIssue_WithoutTheSettingNothingIsChecked()
    {
        var task = Def("t", "human.task", """{"title":"x","actors":{"groups":["admin"]},"due":"20d"}""");
        Assert.Equal(["t.due"], Fields(task, 10));
        Assert.Empty(Fields(task, 30));
        Assert.Empty(Fields(task, null));
        Assert.Equal(["w.duration"], Fields(Def("w", "control.wait", """{"duration":"12d"}"""), 10));
        Assert.Equal(["e.timeout"], Fields(Def("e", "control.waitForEvent", """{"event":"a:b","timeout":"12d"}"""), 10));
        // a template is only known at run time
        Assert.Empty(Fields(Def("w", "control.wait", """{"duration":"{{ trigger.input.d }}"}"""), 10));
    }

    [Fact]
    public async Task TheServiceChecksAtPublishAgainstItsMaxRunDays()
    {
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions { Settings = (JsonObject)JsonNode.Parse("""{"maxRunDays":10}""")! });
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("long-wait"), Definition = Def("w", "control.wait", """{"duration":"12d"}""") });
        var refused = await Assert.ThrowsAsync<FlowsException>(() => env.Service.PublishAsync(Root, made.Id));
        Assert.Contains("the definition has errors", refused.Message);
        var ok = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create("short-wait"), Definition = Def("w", "control.wait", """{"duration":"9d"}""") });
        await env.Service.PublishAsync(Root, ok.Id);
    }

    [Fact]
    public void TheSettingsDefaultTo30DaysAnd10000Steps()
    {
        var settings = new FlowsServiceSettings();
        Assert.Null(settings.MaxRunDays);
        Assert.Equal((30, 10_000), (FlowsServiceSettings.DefaultMaxRunDays, FlowsServiceSettings.DefaultMaxRunSteps));
        Assert.Equal((30, 10_000), (new FlowsRuntimeSettings().MaxRunDays, new FlowsRuntimeSettings().MaxRunSteps));
    }

    // ------------------------------------------------------------------ reserved names

    [Fact]
    public async Task EveryReservedFlowNameIsRefusedByTheService_OneListForTheServiceAndTheYamlReader()
    {
        Assert.Equal(["actions", "hooks", "import", "runs", "schema", "sources", "steps", "tasks", "validate", "yaml"], FlowModel.ReservedFlowNames.Order(StringComparer.Ordinal));
        await using var env = new FlowsServiceEnv();
        foreach (var name in FlowModel.ReservedFlowNames)
        {
            var refused = await Assert.ThrowsAsync<FlowsException>(() => env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = JsonNode.Parse("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}}],"edges":[]}""")!.AsObject() }));
            Assert.Equal((400, true), (refused.Status, refused.Message.Contains("reserved")));
            var yaml = FlowYamlReader.Read($"name: {name}\ntrigger: manual\nsteps: []\n", env.Registry, new FlowValidationContext(_ => true));
            Assert.Contains(yaml.Errors, e => e.Code == "invalid_field" && e.Message.Contains("not a valid flow name"));
        }
    }

    // ------------------------------------------------------------------ the check block

    private static JsonObject CheckFlow(bool onError) => JsonNode.Parse("""
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},
           {"id":"ok","type":"control.assert","config":{"condition":"trigger.input.n > 0","message":"n must be positive"}},
           {"id":"done","type":"control.end","config":{"output":"fine"}},
           {"id":"caught","type":"control.end","config":{"output":"{{ steps.ok.error.code }}:{{ steps.ok.error.message }}"}}],
         "edges":[{"id":"e1","from":"trigger","to":"ok","port":"out"},{"id":"e2","from":"ok","to":"done","port":"out"}]}
        """)!.AsObject().Also(d =>
    {
        if (onError) ((JsonArray)d["edges"]!).Add(new JsonObject { ["id"] = "e3", ["from"] = "ok", ["to"] = "caught", ["port"] = "error" });
    });

    private static async Task<FlowRunView> RunAsync(FlowsServiceEnv env, string name, JsonObject definition, JsonObject input)
    {
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        await env.Service.PublishAsync(Root, made.Id);
        var runId = await env.Service.StartRunAsync(name, new FlowRunRequest { Input = input }, Root);
        await env.SettleAsync();
        return await env.Service.RunAsync(Root, runId);
    }

    [Fact]
    public async Task Check_ContinuesWhenTrue_FalseFailsTheStepWithCheckFailed_WhichTheErrorPortCanCatch()
    {
        await using var env = new FlowsServiceEnv();
        await env.StartAsync();
        Assert.Equal("fine", (string?)(await RunAsync(env, "assert-ok", CheckFlow(false), new JsonObject { ["n"] = 1 })).Output);
        var failed = await RunAsync(env, "assert-fail", CheckFlow(false), new JsonObject { ["n"] = 0 });
        Assert.Equal("failed", failed.Status);
        Assert.Equal(("check_failed", "n must be positive", "ok"), ((string)failed.Error!["code"]!, (string)failed.Error["message"]!, (string)failed.Error["nodeId"]!));
        Assert.Equal("check_failed:n must be positive", (string?)(await RunAsync(env, "assert-caught", CheckFlow(true), new JsonObject { ["n"] = 0 })).Output);
    }
}

internal static class FlowsRunLimitsTestsExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
