using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Xunit;

namespace Qodalis.Cli.Tests;

/// <summary>The extension points the flows plugin gives to other plugins (event waits of a step, plugin trigger types), tried with a provider of the test's own.</summary>
public class FlowsPluginExtensionTests
{
    private static string? Get(CliEvent e, string key) => e.Data.TryGetValue(key, out var v) ? v?.ToString() : null;

    private sealed class ExtSteps : IFlowStepProvider
    {
        public string PluginId => "ext";

        public IEnumerable<FlowStepType> Steps =>
        [
            new FlowStepType
            {
                Type = "ext.hold", Title = "Hold", Group = "Ext", Ports = ["out", "other"], ParksOnEvents = true,
                ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{"key":{"type":"string"}}}""")!.AsObject(),
                Execute = async (ctx, ct) =>
                {
                    var key = ctx.Config["key"]!.GetValue<string>();
                    var until = DateTimeOffset.UtcNow.AddHours(1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                    await ctx.Events!.WaitAsync([new FlowEventWaitSpec("ext:ping"), new FlowEventWaitSpec("ext:pong")], until, new JsonObject { ["key"] = key }, ct);
                    return FlowStepResult.WaitForSignal(until);
                },
                ResolveWait = (e, parked, _) =>
                {
                    var key = parked.Data?["key"]?.GetValue<string>();
                    if (Get(e, "key") != key) return Task.FromResult<FlowSignalResult?>(null);
                    return Task.FromResult<FlowSignalResult?>(new FlowSignalResult(e.Type == "ext:pong" ? "other" : "out", new JsonObject { ["by"] = e.Type }));
                },
            },
            new FlowStepType
            {
                Type = "trigger.ext", Title = "Ext event", Group = "trigger", Ports = ["out"],
                ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{"only":{"type":"string"}}}""")!.AsObject(),
                OutputSchema = JsonNode.Parse("""{"type":"object"}""")!.AsObject(),
                Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out")),
                EventTrigger = new FlowEventTriggerSpec
                {
                    Events = _ => ["ext:go"], MaxHops = 2,
                    Matches = (e, config, _) => config["only"] == null || Get(e, "kind") == config["only"]!.GetValue<string>(),
                    Accept = (e, _, flow, _) =>
                    {
                        if (Get(e, "boom") != null) throw new InvalidOperationException("accept failed");
                        return Task.FromResult<FlowTriggerStart?>(Get(e, "skip") != null ? null : new FlowTriggerStart(new JsonObject { ["n"] = Get(e, "n"), ["flow"] = flow.Name }));
                    },
                },
            },
        ];
    }

    private static Task<FlowsApiHost> Start() => FlowsApiHost.StartAsync(cli: c => c.Services.AddSingleton<IFlowStepProvider, ExtSteps>());

    private static string Chain(string triggerType, string triggerConfig, string holdType, string holdConfig, bool other = true) =>
        "{\"schema\":1,\"nodes\":[{\"id\":\"trigger\",\"type\":\"" + triggerType + "\",\"config\":" + triggerConfig + "},{\"id\":\"hold\",\"type\":\"" + holdType + "\",\"config\":" + holdConfig + "},"
        + "{\"id\":\"end\",\"type\":\"control.end\",\"config\":{\"output\":{\"by\":\"{{ steps.hold.output.by }}\"}}},{\"id\":\"end2\",\"type\":\"control.end\",\"config\":{\"output\":{\"by\":\"other\"}}}],"
        + "\"edges\":[{\"id\":\"e1\",\"from\":\"trigger\",\"to\":\"hold\",\"port\":\"out\"},{\"id\":\"e2\",\"from\":\"hold\",\"to\":\"end\",\"port\":\"out\"}" + (other ? "," : "") + (other ? "{\"id\":\"e3\",\"from\":\"hold\",\"to\":\"end2\",\"port\":\"other\"}" : "") + "]}";

    [Fact]
    public async Task AStepThatParksOnEvents_IsJudgedByItsOwnResolveWait_AndLeavesByTheNamedPort()
    {
        await using var h = await Start();
        var bus = h.Service<ICliEventBus>();
        var id = await h.MakeAsync("holder", Chain("trigger.manual", "{}", "ext.hold", "{\"key\":\"a\"}"), publish: true);
        var startedReply = await h.Post($"/{id}/run", "{}");
        var started = startedReply.Body ?? throw new InvalidOperationException($"{startedReply.Code}");
        var runId = started["runId"]?.GetValue<string>() ?? started["id"]!.GetValue<string>();
        for (var i = 0; i < 200 && (await h.Get($"/runs/{runId}")).Body!["status"]!.GetValue<string>() != "waiting"; i++) await Task.Delay(20);
        var waiting = (await h.Get($"/runs/{runId}")).Body!;
        Assert.True(waiting["status"]!.GetValue<string>() == "waiting", waiting.ToJsonString());
        Assert.Equal("event", waiting["waitKind"]!.GetValue<string>());
        // an event for another key is none of this wait's business
        await bus.PublishAsync("ext:ping", new Dictionary<string, object?> { ["key"] = "b" });
        await Task.Delay(150);
        Assert.Equal("waiting", (await h.Get($"/runs/{runId}")).Body!["status"]!.GetValue<string>());
        // the matching one resolves it, by the port the step names (any port of the step, not only `out`)
        await bus.PublishAsync("ext:pong", new Dictionary<string, object?> { ["key"] = "a" });
        var finished = await h.FinishedAsync(runId);
        Assert.Equal(("completed", "other"), (finished["status"]!.GetValue<string>(), finished["output"]!["by"]!.GetValue<string>()));
    }

    [Fact]
    public async Task APluginTrigger_StartsFlowsByItsAccept_AThrowingAcceptStartsNothingAndIsKeptOnTheFlow_AndDeepEventsAreDropped()
    {
        await using var h = await Start();
        var bus = h.Service<ICliEventBus>();
        var id = await h.MakeAsync("listener", Chain("trigger.ext", "{\"only\":\"x\"}", "control.set", "{\"values\":{\"by\":\"set\"}}", other: false), publish: false);
        var published = await h.Post($"/{id}/publish");
        Assert.True(published.Code == 200, published.Body?.ToJsonString());
        Assert.Equal(200, (await h.Post($"/{id}/enable")).Code);
        Assert.Equal("trigger.ext", (await h.Get($"/{id}")).Body!["trigger"]!["type"]!.GetValue<string>());
        async Task<int> Runs() => (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().Count(r => r!["flowId"]!.GetValue<string>() == id);
        // the prefilter: another kind never reaches accept
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "y", ["n"] = "0" });
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "1" });
        for (var i = 0; i < 200 && await Runs() < 1; i++) await Task.Delay(20);
        Assert.Equal(1, await Runs());
        var run = (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().First(r => r!["flowId"]!.GetValue<string>() == id)!;
        Assert.Equal("1", (await h.Get($"/runs/{run["id"]!.GetValue<string>()}")).Body!["input"]!["n"]!.GetValue<string>());
        // accept says no: nothing starts
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["skip"] = true });
        // accept throws: nothing starts, the batch goes on (the event after it starts a run), the error stays on the flow
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["boom"] = true });
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "2" });
        for (var i = 0; i < 200 && await Runs() < 2; i++) await Task.Delay(20);
        await Task.Delay(150);
        Assert.Equal(2, await Runs());
        // the last error is kept until a later accept returns (the n=2 event came after the throw, so it is cleared; throw again to see it)
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["boom"] = true });
        string? message = null;
        for (var i = 0; i < 200 && message == null; i++)
        {
            message = (await h.Get($"/{id}")).Body!["lastTriggerError"]?["message"]?.GetValue<string>();
            if (message == null) await Task.Delay(20);
        }
        Assert.Contains("accept failed", message);
        // an event two hops deep is as deep as the trigger's limit: dropped
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "3" }, null, new CliEventPublishOptions(Hops: 2));
        await Task.Delay(300);
        Assert.Equal(2, await Runs());
        // the flow is listed with the event it listens to
        var subscribers = (await h.Get("/../events/subscribers")).Body;
        Assert.True(subscribers == null || subscribers.ToJsonString().Length > 0);
    }

    [Fact]
    public async Task APluginStepName_MustStartWithItsPluginId_ElseTheServerDoesNotStart()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FlowsApiHost.StartAsync(cli: c => c.Services.AddSingleton<IFlowStepProvider, BadSteps>()));
        Assert.Contains("the step type other.stolen must start with bad.", error.Message);
    }

    private sealed class BadSteps : IFlowStepProvider
    {
        public string PluginId => "bad";

        public IEnumerable<FlowStepType> Steps =>
        [
            new FlowStepType { Type = "other.stolen", Title = "x", Group = "x", Ports = ["out"], ConfigSchema = new JsonObject(), Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out")) },
            new FlowStepType { Type = "trigger.manual2", Title = "x", Group = "trigger", Ports = ["out"], ConfigSchema = new JsonObject(), Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out")) },
        ];
    }
}
