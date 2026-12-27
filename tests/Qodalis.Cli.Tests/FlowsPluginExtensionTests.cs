using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Tests.Helpers;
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
                Type = "ext.hold", Title = "Hold", Group = "Ext", Ports = ["out", "other", "timeout"], ParksOnEvents = true,
                ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{"key":{"type":"string"},"timeoutMs":{"type":"number"}}}""")!.AsObject(),
                Execute = async (ctx, ct) =>
                {
                    var key = ctx.Config["key"]!.GetValue<string>();
                    var until = DateTimeOffset.UtcNow.AddMilliseconds(ctx.Config["timeoutMs"]?.GetValue<int>() ?? 3_600_000).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                    await ctx.Events!.WaitAsync([new FlowEventWaitSpec("ext:ping"), new FlowEventWaitSpec("ext:pong")], until, new JsonObject { ["key"] = key }, ct);
                    return FlowStepResult.WaitForSignal(until, new JsonObject { ["event"] = "ext:ping", ["match"] = new JsonObject { ["key"] = key } });
                },
                ResolveWait = (e, parked, _) =>
                {
                    if (Get(e, "throw") != null) throw new InvalidOperationException("the read of the world failed");
                    var key = parked.Data?["key"]?.GetValue<string>();
                    if (Get(e, "key") != key) return Task.FromResult<FlowSignalResult?>(null);
                    return Task.FromResult<FlowSignalResult?>(new FlowSignalResult(e.Type == "ext:pong" ? "other" : "out", new JsonObject { ["by"] = e.Type }));
                },
            },
            new FlowStepType
            {
                Type = "trigger.ext", Title = "Ext event", Group = "trigger", Ports = ["out"],
                ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{"only":{"type":"string"},"refuse":{"type":"string"}}}""")!.AsObject(),
                OutputSchema = JsonNode.Parse("""{"type":"object"}""")!.AsObject(),
                Execute = (_, _) => Task.FromResult(FlowStepResult.Next("out")),
                EventTrigger = new FlowEventTriggerSpec
                {
                    Events = _ => ["ext:go"], MaxHops = 2,
                    Matches = (e, config, _) => config["only"] == null || Get(e, "kind") == config["only"]!.GetValue<string>(),
                    Accept = (e, config, flow, _) =>
                    {
                        if (Get(e, "boom") != null || flow.Name.StartsWith("bad-", StringComparison.Ordinal)) throw new InvalidOperationException("accept failed");
                        if (config["refuse"] is { } refuse) return Task.FromResult<FlowTriggerStart?>(FlowTriggerStart.Refusal(refuse.GetValue<string>(), $"refused: {refuse.GetValue<string>()}"));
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
        var listed = (await h.Client.GetStringAsync("/api/v1/qcli/events/subscribers"));
        var entries = JsonNode.Parse(listed)!;
        var items = (entries as JsonArray ?? entries["items"]?.AsArray() ?? entries["subscribers"]!.AsArray()).Select(x => x!.AsObject()).ToList();
        Assert.Contains(items, x => x["kind"]?.ToString() == "flow" && x["pattern"]?.ToString() == "ext:go" && x["title"]?.ToString() == "listener" && x["source"]?.ToString() == "flows");
    }

    private static async Task<string> TriggerFlowAsync(FlowsApiHost h, string name, string only, string? limits = null)
    {
        var def = Chain("trigger.ext", "{\"only\":\"" + only + "\"}", "ext.hold", "{\"key\":\"" + name + "\"}");
        if (limits != null) def = def.Replace("{\"schema\":1,", "{\"schema\":1,\"limits\":" + limits + ",");
        var id = await h.MakeAsync(name, def, publish: true);
        Assert.Equal(200, (await h.Post($"/{id}/enable")).Code);
        // the index of the triggers learns the flow a moment after it is enabled
        var triggers = h.Service<FlowTriggers>();
        for (var i = 0; i < 200 && !triggers.Index.Match("ext:go").Any(t => t.Id == id); i++) await Task.Delay(20);
        return id;
    }

    [Fact]
    public async Task H3_AThrowingAccept_NeverFailsTheBatch_TheOtherFlowOfTheSameEventStartsOnce_AndTheFlowKeepsTheError()
    {
        await using var h = await Start();
        var bus = h.Service<ICliEventBus>();
        // the bad flow is first in the index: its accept throws before the good one is asked
        var bad = await TriggerFlowAsync(h, "bad-first", "x");
        var good = await TriggerFlowAsync(h, "good-second", "x");
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "7" });
        async Task<int> Runs(string id) => (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().Count(r => r!["flowId"]!.GetValue<string>() == id);
        for (var i = 0; i < 200 && await Runs(good) < 1; i++) await Task.Delay(20);
        await Task.Delay(300);
        Assert.Equal((0, 1), (await Runs(bad), await Runs(good)));
        string? message = null;
        for (var i = 0; i < 100 && message == null; i++)
        {
            message = (await h.Get($"/{bad}")).Body!["lastTriggerError"]?["message"]?.GetValue<string>();
            if (message == null) await Task.Delay(20);
        }
        Assert.NotNull(message);
        Assert.Null((await h.Get($"/{good}")).Body!["lastTriggerError"]);
    }

    [Fact]
    public async Task M4_TheCheapPrefilterComesFirst_AnEventOfAnotherKindNeverUsesTheSlotOfAFlowThatSkipsOverlaps()
    {
        await using var h = await Start();
        var bus = h.Service<ICliEventBus>();
        var id = await TriggerFlowAsync(h, "one-at-a-time", "x", "{\"maxConcurrentRuns\":1,\"overlap\":\"skip\"}");
        // the events of kind y come first: without the prefilter one of them would start the only run the flow may have
        for (var i = 0; i < 3; i++) await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "y", ["n"] = $"y{i}" });
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "the-x-event" });
        JsonNode? run = null;
        for (var i = 0; i < 200 && run == null; i++)
        {
            run = (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().FirstOrDefault(r => r!["flowId"]!.GetValue<string>() == id);
            if (run == null) await Task.Delay(20);
        }
        Assert.NotNull(run);
        Assert.Equal("the-x-event", (await h.Get($"/runs/{run!["id"]!.GetValue<string>()}")).Body!["input"]!["n"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheOrderOfAPluginTrigger_IsPrefilter_ThenThePermissionOfTheEvent_ThenAdmission_ThenAccept()
    {
        await using var h = await Start();
        var bus = h.Service<ICliEventBus>();
        // the event type names a permission the flow does not hold
        var builder = new CliEventCatalogBuilder();
        builder.Add("ext:go", "needs a permission", "Ext", audience: CliEventAudienceSpec.WithPermission("ext:read"), schema: CliEventPolicy.Fields("kind", "n"));
        h.Service<CliEventCatalog>().Add("ext", builder.Entries);
        await TriggerFlowAsync(h, "no-grant", "x");
        var triggers = h.Service<FlowTriggers>();
        var before = triggers.Dropped;
        // an event the prefilter rejects is none of the flow's business: it is not even counted as refused for the missing permission
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "y", ["n"] = "1" });
        await Task.Delay(300);
        Assert.Equal(before, triggers.Dropped);
        // an event it accepts is then refused by the permission check, and counted
        await bus.PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "2" });
        for (var i = 0; i < 200 && triggers.Dropped == before; i++) await Task.Delay(20);
        Assert.Equal(before + 1, triggers.Dropped);
    }

    [Fact]
    public async Task EndingTheParkedWaitsOfAFlow_EndsAllOfThem_AlsoWhenThereAreMoreThanOnePageOfThem()
    {
        await using var h = await Start();
        var flows = h.Service<FlowsService>();
        var def = Chain("trigger.manual", "{}", "ext.hold", "{\"key\":\"k\"}").Replace("{\"schema\":1,", "{\"schema\":1,\"limits\":{\"maxConcurrentRuns\":100},");
        var id = await h.MakeAsync("many", def, publish: true);
        const int count = 50;
        // read 20 at a time: a page of waits the loop ended leaves the next page where the first one was (the old loop skipped them)
        flows.WaitEndingPageSize = 20;
        for (var i = 0; i < count; i++) await flows.StartRunAsync(id);
        async Task<int> InStatus(string status) => (await h.Get($"/runs?flow=many&status={status}&size=1")).Body!["total"]!.GetValue<int>();
        for (var i = 0; i < 400 && await InStatus("waiting") < count; i++) await Task.Delay(50);
        Assert.Equal(count, await InStatus("waiting"));
        var ended = await flows.FailEventWaitsAsync(id, "ext.hold", new FlowStepErrorInfo("forbidden", "the flow lost its place"));
        Assert.Equal(count, ended);
        for (var i = 0; i < 400 && await InStatus("failed") < count; i++) await Task.Delay(50);
        Assert.Equal((count, 0), (await InStatus("failed"), await InStatus("waiting")));
    }

    private static string HoldFlow(string key) => Chain("trigger.manual", "{}", "ext.hold", "{\"key\":\"" + key + "\"}", other: false);

    [Fact]
    public async Task EndingTheWaitsOfAFlow_FailsItsRunsWithTheError_AFilterKeepsTheOthers_AndOnlyTheFlowsOwnWaitsEnd()
    {
        await using var h = await Start();
        var flows = h.Service<FlowsService>();
        var store = h.Service<IFlowsStore>();
        var a = await h.MakeAsync("end-a", HoldFlow("ka"), publish: true);
        var b = await h.MakeAsync("end-b", HoldFlow("kb"), publish: true);
        async Task<string> Park(string flowId)
        {
            var runId = (await h.Post($"/{flowId}/run", "{}")).Body!["runId"]!.GetValue<string>();
            for (var i = 0; i < 200 && (await h.Get($"/runs/{runId}")).Body!["status"]!.GetValue<string>() != "waiting"; i++) await Task.Delay(20);
            return runId;
        }
        var runA = await Park(a);
        var runB = await Park(b);
        var error = new FlowStepErrorInfo("forbidden", "lost it");
        // a filter that judges by what the wait says of itself, and says no: nothing ends
        var seen = new List<string?>();
        Assert.Equal(0, await flows.FailEventWaitsAsync(a, "ext.hold", error, wait => { seen.Add(wait.Match?["key"]?.GetValue<string>()); return false; }));
        Assert.Equal(["ka"], seen);
        Assert.Equal("waiting", (await h.Get($"/runs/{runA}")).Body!["status"]!.GetValue<string>());
        // the same step type under another flow is not the flow's wait
        Assert.Equal(0, await flows.FailEventWaitsAsync(a, "other.step", error));
        Assert.Equal(0, await flows.FailEventWaitsAsync(a, "ext.hold", error, wait => wait.Match?["key"]?.GetValue<string>() == "kb"));
        Assert.Equal(1, await flows.FailEventWaitsAsync(a, "ext.hold", error, wait => wait.Match?["key"]?.GetValue<string>() == "ka"));
        JsonNode? failed = null;
        for (var i = 0; i < 200 && failed == null; i++)
        {
            var run = (await h.Get($"/runs/{runA}")).Body!;
            if (run["status"]!.GetValue<string>() == "failed") failed = run;
            else await Task.Delay(20);
        }
        Assert.NotNull(failed);
        Assert.Equal(("forbidden", "lost it"), (failed!["error"]!["code"]!.GetValue<string>(), failed["error"]!["message"]!.GetValue<string>()));
        Assert.Equal("waiting", (await h.Get($"/runs/{runB}")).Body!["status"]!.GetValue<string>());
        Assert.Equal(2, (await store.ListEventWaitsAsync(["ext:ping", "ext:pong"])).Count(r => r.RunId == runB));
        Assert.DoesNotContain(await store.ListEventWaitsAsync(["ext:ping", "ext:pong"]), r => r.RunId == runA);
        Assert.Equal(0, await flows.FailEventWaitsAsync(b, "ext.hold", error, _ => false));
    }

    [Fact]
    public async Task AStepThatLeavesByItsTimeout_DropsTheEventWaitRowsOfThatVisitAtOnce_WhileTheRunGoesOnWaiting()
    {
        await using var h = await Start();
        var store = h.Service<IFlowsStore>();
        const string definition = "{\"schema\":1,\"nodes\":[{\"id\":\"trigger\",\"type\":\"trigger.manual\",\"config\":{}},{\"id\":\"first\",\"type\":\"ext.hold\",\"config\":{\"key\":\"a\",\"timeoutMs\":600}},"
            + "{\"id\":\"second\",\"type\":\"ext.hold\",\"config\":{\"key\":\"b\"}},{\"id\":\"end\",\"type\":\"control.end\",\"config\":{}}],"
            + "\"edges\":[{\"id\":\"e1\",\"from\":\"trigger\",\"to\":\"first\",\"port\":\"out\"},{\"id\":\"e2\",\"from\":\"first\",\"to\":\"second\",\"port\":\"timeout\"},{\"id\":\"e3\",\"from\":\"second\",\"to\":\"end\",\"port\":\"out\"}]}";
        var id = await h.MakeAsync("timed", definition, publish: true);
        var runId = (await h.Post($"/{id}/run", "{}")).Body!["runId"]!.GetValue<string>();
        async Task<List<string>> Steps() => [.. (await store.ListEventWaitsAsync(["ext:ping", "ext:pong"])).Where(r => r.RunId == runId).Select(r => r.StepId).Distinct()];
        for (var i = 0; i < 100 && !(await Steps()).Contains("first"); i++) await Task.Delay(20);
        // `second` parks once `first` left by its time; the rows of `first` are gone and the run is still alive
        for (var i = 0; i < 300 && !(await Steps()).Contains("second"); i++) await Task.Delay(20);
        Assert.Equal(["second"], await Steps());
        Assert.Equal("waiting", (await h.Get($"/runs/{runId}")).Body!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task WaitRows_LeavingByOneEventDropsTheOthersOfTheVisit_AndAResolveWaitThatThrowsKeepsItsRow()
    {
        await using var h = await Start();
        var bus = h.Service<ICliEventBus>();
        var store = h.Service<IFlowsStore>();
        async Task<IReadOnlyDictionary<string, int>> Rows() => (await store.EventWaitCountsAsync(100)).GroupBy(w => w.Type).ToDictionary(g => g.Key, g => g.Sum(w => w.Count));
        var id = await h.MakeAsync("rows", Chain("trigger.manual", "{}", "ext.hold", "{\"key\":\"r\"}"), publish: true);
        var runId = (await h.Post($"/{id}/run", "{}")).Body!["runId"]!.GetValue<string>();
        for (var i = 0; i < 200 && (await Rows()).Count < 2; i++) await Task.Delay(20);
        Assert.Equal((1, 1), (Rows().Result.GetValueOrDefault("ext:ping"), Rows().Result.GetValueOrDefault("ext:pong")));
        // a ResolveWait that throws fails the delivery: the run keeps waiting and the rows stay (the event comes again)
        await bus.PublishAsync("ext:ping", new Dictionary<string, object?> { ["key"] = "r", ["throw"] = "yes" });
        await Task.Delay(400);
        Assert.Equal("waiting", (await h.Get($"/runs/{runId}")).Body!["status"]!.GetValue<string>());
        Assert.Equal(1, (await Rows()).GetValueOrDefault("ext:ping"));
        // leaving by the ping drops the pong row of the same visit too
        await bus.PublishAsync("ext:ping", new Dictionary<string, object?> { ["key"] = "r" });
        var finished = await h.FinishedAsync(runId);
        Assert.Equal("completed", finished["status"]!.GetValue<string>());
        for (var i = 0; i < 100 && (await Rows()).Count > 0; i++) await Task.Delay(20);
        Assert.Empty(await Rows());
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

    // ---------------------------------------------------------------------------------------------------- the last trigger error records refusals

    private sealed class MovableTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<string> RefusingFlowAsync(FlowsApiHost h, string name, string? refuse, string? limits = null)
    {
        var config = refuse == null ? "{\"only\":\"x\"}" : "{\"only\":\"x\",\"refuse\":\"" + refuse + "\"}";
        var def = Chain("trigger.ext", config, "ext.hold", "{\"key\":\"" + name + "\"}");
        if (limits != null) def = def.Replace("{\"schema\":1,", "{\"schema\":1,\"limits\":" + limits + ",");
        var id = await h.MakeAsync(name, def, publish: true);
        Assert.Equal(200, (await h.Post($"/{id}/enable")).Code);
        var triggers = h.Service<FlowTriggers>();
        for (var i = 0; i < 200 && !triggers.Index.Match("ext:go").Any(t => t.Id == id); i++) await Task.Delay(20);
        return id;
    }

    private static async Task<JsonNode> ErrorOfAsync(FlowsApiHost h, string id)
    {
        for (var i = 0; i < 200; i++)
        {
            if ((await h.Get($"/{id}")).Body!["lastTriggerError"] is { } error) return error;
            await Task.Delay(20);
        }
        throw new TimeoutException($"flow {id} has no last trigger error");
    }

    private static Task GoAsync(FlowsApiHost h, bool boom = false) =>
        h.Service<ICliEventBus>().PublishAsync("ext:go", new Dictionary<string, object?> { ["kind"] = "x", ["n"] = "1", ["boom"] = boom ? "yes" : null });

    [Fact]
    public async Task LastTriggerError_EachCauseSetsItWithItsCode_AThrowIsError_ARefusalIsForbiddenOrNotMember()
    {
        await using var h = await Start();
        var bad = await RefusingFlowAsync(h, "bad-one", null);
        var forbidden = await RefusingFlowAsync(h, "forbidden", "forbidden");
        var member = await RefusingFlowAsync(h, "member", "not_member");
        await GoAsync(h);
        var error = await ErrorOfAsync(h, bad);
        Assert.Equal(("error", true), (error["code"]!.GetValue<string>(), error["message"]!.GetValue<string>().Contains("accept failed")));
        Assert.NotNull(error["at"]);
        var f = await ErrorOfAsync(h, forbidden);
        Assert.Equal(("forbidden", "refused: forbidden"), (f["code"]!.GetValue<string>(), f["message"]!.GetValue<string>()));
        var m = await ErrorOfAsync(h, member);
        Assert.Equal(("not_member", "refused: not_member"), (m["code"]!.GetValue<string>(), m["message"]!.GetValue<string>()));
    }

    [Fact]
    public async Task LastTriggerError_TheEventPermissionThatTheFlowDoesNotHold_IsForbidden_AndNamesThePermission()
    {
        await using var h = await Start();
        var builder = new CliEventCatalogBuilder();
        builder.Add("ext:go", "needs a permission", "Ext", audience: CliEventAudienceSpec.WithPermission("ext:read"), schema: CliEventPolicy.Fields("kind", "n"));
        h.Service<CliEventCatalog>().Add("ext", builder.Entries);
        var id = await TriggerFlowAsync(h, "no-grant-perm", "x");
        await GoAsync(h);
        var error = await ErrorOfAsync(h, id);
        Assert.Equal(("forbidden", "the flow is not granted ext:read"), (error["code"]!.GetValue<string>(), error["message"]!.GetValue<string>()));
        Assert.Empty((await h.Get("/runs?size=100")).Body!["items"]!.AsArray().Where(r => r!["flowId"]!.GetValue<string>() == id));
    }

    [Fact]
    public async Task LastTriggerError_IsShownByTheListAndByTheFlow()
    {
        await using var h = await Start();
        var id = await RefusingFlowAsync(h, "shown", "forbidden");
        await GoAsync(h);
        await ErrorOfAsync(h, id);
        var listed = (await h.Get("?size=100")).Body!["items"]!.AsArray().First(f => f!["name"]!.GetValue<string>() == "shown")!;
        Assert.Equal("forbidden", listed["lastTriggerError"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task LastTriggerError_ABusyStreamWritesOnceAMinute_LaterEventsWithinTheMinuteChangeNothing_AnOlderOneIsWrittenAgain()
    {
        var clock = new MovableTime();
        await using var h = await FlowsApiHost.StartAsync(cli: c =>
        {
            c.Services.AddSingleton<TimeProvider>(clock);
            c.Services.AddSingleton<IFlowStepProvider, ExtSteps>();
        });
        var id = await RefusingFlowAsync(h, "busy", "forbidden");
        await GoAsync(h);
        var first = (await ErrorOfAsync(h, id))["at"]!.GetValue<string>();
        for (var i = 0; i < 5; i++)
        {
            clock.Now = clock.Now.AddSeconds(5);
            await GoAsync(h);
        }
        await Task.Delay(500);
        await h.Service<FlowTriggers>().FlushAsync();
        Assert.Equal(first, (await ErrorOfAsync(h, id))["at"]!.GetValue<string>());
        clock.Now = clock.Now.AddSeconds(61);
        await GoAsync(h);
        string? now = first;
        for (var i = 0; i < 200 && now == first; i++)
        {
            now = (await ErrorOfAsync(h, id))["at"]!.GetValue<string>();
            if (now == first) await Task.Delay(20);
        }
        Assert.NotEqual(first, now);
    }

    [Fact]
    public async Task LastTriggerError_AStartByTheTriggerClearsIt_AndSoDoesPublishingANewVersion()
    {
        await using var h = await Start();
        var triggers = h.Service<FlowTriggers>();
        var id = await RefusingFlowAsync(h, "clears", "forbidden");
        await GoAsync(h);
        await ErrorOfAsync(h, id);
        var view = (await h.Get($"/{id}")).Body!;
        var definition = view["definition"]!.DeepClone().AsObject();
        definition["nodes"]!.AsArray().First(n => n!["id"]!.GetValue<string>() == "trigger")!["config"] = JsonNode.Parse("{\"only\":\"x\"}");
        var saved = await h.Put($"/{id}", new JsonObject { ["definition"] = definition, ["expectedRevision"] = view["draftRevision"]!.GetValue<int>() }.ToJsonString());
        Assert.Equal(200, saved.Code);
        Assert.Equal(200, (await h.Post($"/{id}/publish")).Code);
        Assert.Null((await h.Get($"/{id}")).Body!["lastTriggerError"]);
        // the flow now accepts: its first start (which also forgets what this process knew of the error)
        for (var i = 0; i < 200 && !triggers.Index.Match("ext:go").Any(t => t.Id == id && t.Plugin?.Config["refuse"] == null); i++) await Task.Delay(20);
        await GoAsync(h);
        for (var i = 0; i < 200 && (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().Count(r => r!["flowId"]!.GetValue<string>() == id) < 1; i++) await Task.Delay(20);
        // an error written by hand is cleared by the next start of the flow's trigger
        await triggers.RecordErrorAsync(id, "old", "error");
        Assert.NotNull((await h.Get($"/{id}")).Body!["lastTriggerError"]);
        await GoAsync(h);
        for (var i = 0; i < 200 && (await h.Get($"/{id}")).Body!["lastTriggerError"] != null; i++) await Task.Delay(20);
        Assert.Null((await h.Get($"/{id}")).Body!["lastTriggerError"]);
    }

    [Fact]
    public async Task LastTriggerError_AnOverlapRefusalIsNoError()
    {
        await using var h = await Start();
        var id = await RefusingFlowAsync(h, "overlap", null, "{\"maxConcurrentRuns\":1,\"overlap\":\"skip\"}");
        var triggers = h.Service<FlowTriggers>();
        await GoAsync(h);
        for (var i = 0; i < 200 && (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().Count(r => r!["flowId"]!.GetValue<string>() == id) < 1; i++) await Task.Delay(20);
        await GoAsync(h);
        for (var i = 0; i < 200 && triggers.Dropped == 0; i++) await Task.Delay(20);
        Assert.True(triggers.Dropped > 0);
        Assert.Null((await h.Get($"/{id}")).Body!["lastTriggerError"]);
    }

    // ---------------------------------------------------------------------------------------------------- the error is kept with the flow

    private static Task<FlowsApiHost> StartOn(IFlowsStore store) =>
        FlowsApiHost.StartAsync(flows: f => f.UseStore(store), cli: c => c.Services.AddSingleton<IFlowStepProvider, ExtSteps>());

    [Fact]
    public async Task LastTriggerError_SurvivesARestartOnTheSameStore_AndASecondCopyWritesNothingWithinTheMinute()
    {
        var store = new InMemoryFlowsStore();
        var counting = new CountingFlowsStore(store);
        string id;
        JsonNode first;
        await using (var a = await StartOn(counting))
        {
            id = await RefusingFlowAsync(a, "kept", "forbidden");
            await GoAsync(a);
            first = await ErrorOfAsync(a, id);
            Assert.Equal("forbidden", first["code"]!.GetValue<string>());
        }
        await using var b = await StartOn(counting);
        Assert.True(JsonNode.DeepEquals(first, (await b.Get($"/{id}")).Body!["lastTriggerError"]));
        var listed = (await b.Get("?size=100")).Body!["items"]!.AsArray().First(f => f!["name"]!.GetValue<string>() == "kept")!;
        Assert.True(JsonNode.DeepEquals(first, listed["lastTriggerError"]));
        var triggers = b.Service<FlowTriggers>();
        for (var i = 0; i < 200 && !triggers.Index.Match("ext:go").Any(t => t.Id == id); i++) await Task.Delay(20);
        var written = counting.Count(nameof(IFlowsStore.RecordTriggerErrorAsync));
        await GoAsync(b);
        await Task.Delay(500);
        await triggers.FlushAsync();
        // the second copy asks the store once, which answers "too young": the stored error is the first one still
        Assert.True(JsonNode.DeepEquals(first, (await b.Get($"/{id}")).Body!["lastTriggerError"]));
        Assert.True(counting.Count(nameof(IFlowsStore.RecordTriggerErrorAsync)) - written <= 1);
        Assert.True(JsonNode.DeepEquals(first, (await store.GetFlowAsync(id))!.LastTriggerError is { } e ? JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(e, FlowsJsonAttribute.Options)) : null));
    }

    [Fact]
    public async Task LastTriggerError_PublishClearsItForBothCopies_AndARunTheTriggerStartsClearsAnErrorAnotherCopyStored()
    {
        var store = new InMemoryFlowsStore();
        await using var a = await StartOn(store);
        await using var b = await StartOn(store);
        var id = await RefusingFlowAsync(a, "cleared", "forbidden");
        var triggerB = b.Service<FlowTriggers>();
        for (var i = 0; i < 200 && !triggerB.Index.Match("ext:go").Any(t => t.Id == id); i++) await Task.Delay(20);
        await GoAsync(a);
        await ErrorOfAsync(b, id);
        var view = (await a.Get($"/{id}")).Body!;
        var definition = view["definition"]!.DeepClone().AsObject();
        definition["nodes"]!.AsArray().First(n => n!["id"]!.GetValue<string>() == "trigger")!["config"] = JsonNode.Parse("{\"only\":\"x\"}");
        Assert.Equal(200, (await a.Put($"/{id}", new JsonObject { ["definition"] = definition, ["expectedRevision"] = view["draftRevision"]!.GetValue<int>() }.ToJsonString())).Code);
        Assert.Equal(200, (await a.Post($"/{id}/publish")).Code);
        Assert.Null((await a.Get($"/{id}")).Body!["lastTriggerError"]);
        Assert.Null((await b.Get($"/{id}")).Body!["lastTriggerError"]);
        // an error stored by one copy is cleared by the other copy's started run
        await store.RecordTriggerErrorAsync(id, new FlowTriggerError("stale", "2026-12-28T10:00:00.000Z", "error"), TimeSpan.FromMinutes(1));
        await triggerB.SyncAsync();
        await GoAsync(b);
        for (var i = 0; i < 200 && (await a.Get($"/{id}")).Body!["lastTriggerError"] != null; i++) await Task.Delay(20);
        Assert.Null((await a.Get($"/{id}")).Body!["lastTriggerError"]);
    }

    [Fact]
    public async Task LastTriggerError_AFlowWithoutOne_CostsNoStatementWhenItsTriggerStartsARun()
    {
        var counting = new CountingFlowsStore(new InMemoryFlowsStore());
        await using var h = await StartOn(counting);
        var id = await RefusingFlowAsync(h, "healthy", null);
        await GoAsync(h);
        for (var i = 0; i < 200 && (await h.Get("/runs?size=100")).Body!["items"]!.AsArray().Count(r => r!["flowId"]!.GetValue<string>() == id) < 1; i++) await Task.Delay(20);
        // the one clear there is came from publishing; the started run asked the store for none
        Assert.Equal(1, counting.Count(nameof(IFlowsStore.ClearTriggerErrorAsync)));
    }
}
