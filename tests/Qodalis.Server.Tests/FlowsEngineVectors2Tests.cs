using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The second set of shared engine vectors (<c>flows-engine-vectors-2.json</c>) at the SERVICE level: every case is published (the other flows, the custom actions, then the
/// subject), started as the system or as the case's <c>permissions</c>, and driven by its timeline on the fake clock of <see cref="FlowsServiceEnv"/>. Port of Node's
/// <c>vectors-2-engine</c> test. Every case runs.
/// </summary>
public class FlowsEngineVectors2Tests
{
    public const string File = "2026-12-24-flows-engine-vectors-2.json";

    public static IEnumerable<object[]> Cases() => FlowVectors.Rows(File);

    [Fact]
    public void HasThe61CasesOfTheContract() => Assert.Equal(61, ((JsonArray)FlowVectors.Load(File)["cases"]!).Count);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Vector(FlowVectorCase vector) => await RunAndCompareAsync(vector.Case);

    private static string Names(JsonNode? n) => FlowExpression.CompactJson(n);

    /// <summary>Runs one case and compares every member the case expects.</summary>
    public static async Task RunAndCompareAsync(JsonObject c)
    {
        var actual = await RunCaseAsync(c);
        var want = (JsonObject)c["expect"]!;
        Assert.Equal((string)want["status"]!, (string)actual["status"]!);
        if (want["error"] is JsonObject wantError)
        {
            var got = (JsonObject?)actual["error"];
            Assert.NotNull(got);
            foreach (var (key, value) in wantError) Assert.True(FlowVectors.Same(value, got![key]), $"error.{key}: expected {Names(value)} but got {Names(got[key])}");
        }
        else Assert.Null(actual["error"]);
        if (want["refusals"] != null) Assert.True(FlowVectors.Same(want["refusals"], actual["refusals"]), $"refusals: expected {Names(want["refusals"])} but got {Names(actual["refusals"])}");
        foreach (var key in new[] { "pauses", "traces" })
            if (want[key] != null) Assert.True(FlowVectors.Same(want[key], actual[key]), $"{key}: expected {Names(want[key])} but got {Names(actual[key])}");
        foreach (var key in new[] { "output", "vars", "steps", "tasks", "runs" })
            Assert.True(FlowVectors.Same(want[key], actual[key]), $"{key}: expected {Names(want[key])} but got {Names(actual[key])}");
        if (want["requests"] != null) Assert.True(FlowVectors.Same(want["requests"], actual["requests"]), $"requests: expected {Names(want["requests"])} but got {Names(actual["requests"])}");
        if (want["leaked"] != null) Assert.Equal((bool)want["leaked"]!, (bool)actual["leaked"]!);
    }

    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    /// <summary>Runs one case against the real service and answers the summary of what happened (the shape of the case's <c>expect</c>).</summary>
    public static async Task<JsonObject> RunCaseAsync(JsonObject c)
    {
        var people = new Dictionary<string, List<string>>();
        foreach (var (user, groups) in (JsonObject?)c["people"] ?? []) people[user] = [.. ((JsonArray)groups!).Select(g => (string)g!)];
        var secrets = new Dictionary<string, string>();
        foreach (var (name, value) in (JsonObject?)c["secrets"] ?? []) secrets[name] = (string)value!;
        await using var env = new FlowsServiceEnv(new FlowsServiceEnvOptions
        {
            Start = DateTimeOffset.Parse((string)c["clock"]!, System.Globalization.CultureInfo.InvariantCulture),
            Settings = (JsonObject?)c["settings"], Http = (JsonObject?)c["http"], Secrets = secrets, People = people,
        });
        await env.StartAsync();
        var flowName = (string?)c["flowName"] ?? "subject";
        var draft = c["draft"] is { } d && (bool)d;
        foreach (var action in (JsonArray?)c["actions"] ?? [])
            await env.Actions.CreateAsync(Root, new FlowActionRequest { Definition = FlowActionModel.Normalize((JsonObject)action!) });
        foreach (var other in (JsonArray?)c["otherFlows"] ?? [])
        {
            var made = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create((string)other!["name"]!), Definition = other["definition"]!.DeepClone() });
            await env.Service.PublishAsync(Root, made.Id);
        }
        var created = await env.Service.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(flowName), Definition = c["definition"]!.DeepClone() });
        if (!draft) await env.Service.PublishAsync(Root, created.Id);
        var caller = c["permissions"] is JsonArray perms
            ? new QdPrincipal("runner", "runner", [.. perms.Select(p => (string)p!), .. FlowsServiceEnv.AllPermissions.Where(p => p is "flows:run" or "flows:edit")])
            : Root;
        var debug = c["debug"] as JsonObject;
        var runId = await env.Service.StartRunAsync(flowName, new FlowRunRequest
        {
            Input = c["trigger"]?["input"]?.DeepClone() ?? new JsonObject(), Draft = draft, Debug = debug != null,
            Pause = debug?["pause"]?.DeepClone(), Breakpoints = debug?["breakpoints"]?.DeepClone(), Mocks = debug?["mocks"]?.DeepClone(),
        }, caller);
        await env.SettleAsync();
        // a debug case notes the step the run stands before after every move
        var pauses = new JsonArray();
        async Task NotePauseAsync()
        {
            if (debug == null) return;
            var waiting = (await env.Service.RunAsync(Root, runId)).WaitingFor;
            if (waiting is { Kind: "debugger", NodeId: not null }) pauses.Add(waiting.NodeId);
        }
        await NotePauseAsync();
        var refusals = new JsonArray();
        var expectsRefusals = ((JsonObject)c["expect"]!)["refusals"] != null;
        foreach (var step in (JsonArray?)c["timeline"] ?? [])
        {
            var s = (JsonObject)step!;
            if (s["advance"] is { } advance) env.Advance(FlowsServiceEnv.Duration((string)advance!));
            else if (s["event"] is JsonObject ev) await env.Bus.PublishAsync((string)ev["type"]!, ev["data"] ?? new JsonObject());
            else if (s["signal"] is JsonObject signal)
                await (env.Signal ?? throw new NotSupportedException("no signal hook"))(runId, (string)signal["nodeId"]!, (JsonObject?)signal["result"]);
            else if (s["completeTask"] is JsonObject complete)
            {
                try
                {
                    await (env.CompleteTask ?? throw new NotSupportedException("no complete-task hook"))(runId, (string)complete["nodeId"]!, (string?)complete["by"] ?? "ann", (string)complete["outcome"]!, (JsonObject?)complete["values"]);
                }
                catch (FlowsException refused) when (expectsRefusals)
                {
                    refusals.Add(new JsonObject { ["nodeId"] = (string)complete["nodeId"]!, ["code"] = refused.Code, ["status"] = refused.Details?["status"]?.DeepClone() });
                }
            }
            else if (s["cancelTask"] is JsonObject cancel)
                await (env.CancelTask ?? throw new NotSupportedException("no cancel-task hook"))(runId, (string)cancel["nodeId"]!);
            else if (s["cancelRun"] != null) await env.Service.CancelAsync(Root, runId);
            else if (s["debugger"] != null) await env.Service.DebugActionAsync(Root, runId, new JsonObject { ["action"] = s["debugger"]!.DeepClone(), ["breakpoints"] = s["breakpoints"]?.DeepClone(), ["mocks"] = s["mocks"]?.DeepClone() });
            // `noSettle`: the worker does not tick before the next step (an answer that comes after the due time and before any tick)
            if (!(s["noSettle"] is { } ns && (bool)ns)) await env.SettleAsync();
            await NotePauseAsync();
        }

        var run = await env.Service.RunAsync(Root, runId);
        var rows = (await env.Service.StepsAsync(Root, runId, new FlowQuery { Size = "100" })).Items;
        var all = (await env.Service.RunsAsync(Root, new FlowQuery { Size = "100" })).Items;
        var summary = new JsonObject { ["status"] = run.Status };
        if (run.Error != null)
        {
            var error = new JsonObject { ["code"] = run.Error["code"]?.DeepClone(), ["message"] = run.Error["message"]?.DeepClone() };
            if (run.Error["nodeId"] is { } node && FlowExpression.ToText(node).Length > 0) error["nodeId"] = node.DeepClone();
            summary["error"] = error;
        }
        summary["refusals"] = refusals;
        summary["output"] = run.Output?.DeepClone();
        summary["vars"] = run.State["vars"]?.DeepClone() ?? new JsonObject();
        summary["steps"] = new JsonArray([.. rows.Select(r =>
        {
            var row = new JsonObject { ["nodeId"] = r.NodeId, ["status"] = r.Status, ["attempt"] = r.Attempt };
            if (!string.IsNullOrEmpty(r.Port)) row["port"] = r.Port;
            if (r.Status == "timed_out" && r.Error != null) row["error"] = new JsonObject { ["code"] = r.Error["code"]?.DeepClone() };
            return (JsonNode?)row;
        })]);
        summary["tasks"] = new JsonArray([.. (env.TasksOf != null ? await env.TasksOf(runId) : []).Select(t => (JsonNode?)t)]);
        lock (env.Http.Requests)
            summary["requests"] = new JsonArray([.. env.Http.Requests.Select(r =>
            {
                var headers = new JsonObject();
                foreach (var (name, value) in r.Headers) if (!string.Equals(name, "Idempotency-Key", StringComparison.OrdinalIgnoreCase)) headers[name] = value;
                return (JsonNode?)new JsonObject { ["method"] = r.Method, ["url"] = r.Url, ["headers"] = headers };
            })]);
        var stored = new JsonArray([.. rows.Select(r => (JsonNode?)System.Text.Json.JsonSerializer.SerializeToNode(r))]).ToJsonString() + run.State.ToJsonString() + (run.Output?.ToJsonString() ?? "");
        summary["leaked"] = secrets.Values.Any(secret => stored.Contains(secret, StringComparison.Ordinal));
        // The list rows of a run carry no output (as in Node, where the vector's `output: null` of other flows' runs comes from): it is null here as well
        if (debug != null)
        {
            summary["pauses"] = pauses;
            summary["traces"] = new JsonArray([.. rows.Select(r =>
            {
                var item = new JsonObject
                {
                    ["nodeId"] = r.NodeId,
                    ["evaluations"] = new JsonArray([.. (r.Trace?["evaluations"] as JsonArray ?? []).Select(e => (JsonNode?)new JsonObject { ["path"] = e!["path"]?.DeepClone(), ["value"] = e["value"]?.DeepClone() })]),
                };
                if (r.Trace?["decision"] is JsonObject decision) item["decision"] = decision.DeepClone();
                if (r.Trace?["mocked"] is JsonValue m && m.TryGetValue<bool>(out var mocked) && mocked) item["mocked"] = true;
                item["events"] = new JsonArray([.. (r.Trace?["events"] as JsonArray ?? []).Select(e => (JsonNode?)JsonValue.Create(FlowExpression.ToText(e!["what"])))]);
                return (JsonNode?)item;
            })]);
        }
        summary["runs"] = new JsonArray([.. all.Where(r => r.Id != runId).OrderBy(r => r.FlowName, StringComparer.Ordinal)
            .Select(r => (JsonNode?)new JsonObject { ["flow"] = r.FlowName, ["status"] = r.Status, ["output"] = null })]);
        return summary;
    }
}
