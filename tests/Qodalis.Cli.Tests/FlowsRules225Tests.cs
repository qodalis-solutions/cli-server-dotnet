using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The rules of contract section 22.5 (engine and stores) that need no shared vector.</summary>
public class FlowsRules225Tests
{
    private static readonly CliPrincipal Root = FlowsService.SystemCaller;

    internal static JsonObject Node(string id, string type, JsonObject? config = null) => new() { ["id"] = id, ["type"] = type, ["config"] = config ?? new JsonObject() };

    internal static JsonObject Edge(string from, string to, string port = "out") => new() { ["id"] = $"{from}_{to}_{port}", ["from"] = from, ["to"] = to, ["port"] = port };

    internal static async Task<string> PublishAsync(FlowsServiceEnv env, string name, JsonArray nodes, JsonArray edges, JsonArray? permissions = null)
    {
        var def = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (permissions != null) def["permissions"] = permissions;
        var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = def });
        await env.Service.PublishAsync(Root, made.Id);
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
}
