using System.Text.Json.Nodes;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The second set of shared engine vectors (<c>flows-engine-vectors-2.json</c>) at the SERVICE level: every case is published (the other flows, the custom actions, then the
/// subject), started as the system or as the case's <c>permissions</c>, and driven by its timeline on the fake clock of <see cref="FlowsServiceEnv"/>. Port of Node's
/// <c>vectors-2-engine</c> test. Cases that need the primitives of the parts not ported yet are listed by name in <see cref="Pending"/>, with the part that unlocks them;
/// the theory skips exactly those.
/// </summary>
public class FlowsEngineVectors2Tests
{
    public const string File = "2026-12-24-flows-engine-vectors-2.json";

    /// <summary>The cases that cannot pass before the later parts of the port: their name prefix (or whole name) and the part that adds what they need.</summary>
    public static readonly IReadOnlyDictionary<string, string> Pending = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["signal:"] = "3b: the signal wait (demo.park, the signal of a step result and of a timeline step)",
        ["life:"] = "3b: the run limits (maxRunDays, maxRunSteps) and waits that do not use up maxRunSeconds",
        ["run.error: is the last failure"] = "3b: run.error in the expressions of a run",
        ["run.error: a second failure"] = "3b: run.error in the expressions of a run",
        ["custom action of kind http: a status outside expectStatus"] = "3b: the error branch reads run.error.code (run.error in the expressions of a run)",
        ["task:"] = "3c: people (tasks, actors, outcomes)",
        ["loop:"] = "3d: the loop block",
        ["event wait:"] = "3d: the event wait block",
        ["subflow:"] = "3d: the run_flow block (subflow runs)",
        ["log:"] = "3d: the log block",
        ["check:"] = "3d: the check block",
    };

    private static string? PendingPart(string name) => Pending.FirstOrDefault(p => name.StartsWith(p.Key, StringComparison.Ordinal)).Value;

    public static IEnumerable<object[]> Cases() => FlowVectors.Rows(File).Where(r => PendingPart(((FlowVectorCase)r[0]).Name) == null);

    private static IEnumerable<object[]> PendingOf(string part) => FlowVectors.Rows(File).Where(r => PendingPart(((FlowVectorCase)r[0]).Name)?.StartsWith(part, StringComparison.Ordinal) == true);

    public static IEnumerable<object[]> Pending3b() => PendingOf("3b");

    public static IEnumerable<object[]> Pending3c() => PendingOf("3c");

    public static IEnumerable<object[]> Pending3d() => PendingOf("3d");

    [Fact]
    public void HasThe59CasesOfTheContract() => Assert.Equal(59, ((JsonArray)FlowVectors.Load(File)["cases"]!).Count);

    [Fact]
    public void EveryPendingEntryNamesACase_AndWhyItWaits()
    {
        var names = ((JsonArray)FlowVectors.Load(File)["cases"]!).Select(c => (string)c!["name"]!).ToList();
        foreach (var (prefix, reason) in Pending)
        {
            Assert.Contains(names, n => n.StartsWith(prefix, StringComparison.Ordinal));
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    [MemberData(nameof(Pending3b), Skip = "pending 3b: signals, run limits, run.error")]
    [MemberData(nameof(Pending3c), Skip = "pending 3c: people (tasks, actors, roles)")]
    [MemberData(nameof(Pending3d), Skip = "pending 3d: the blocks loop, event wait, subflow, log, check")]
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
            foreach (var (key, value) in wantError) Assert.True(FlowExpression.DeepEqual(value, got![key]), $"error.{key}: expected {Names(value)} but got {Names(got[key])}");
        }
        else Assert.Null(actual["error"]);
        foreach (var key in new[] { "output", "vars", "steps", "tasks", "runs" })
            Assert.True(FlowExpression.DeepEqual(want[key], actual[key]), $"{key}: expected {Names(want[key])} but got {Names(actual[key])}");
        if (want["requests"] != null) Assert.True(FlowExpression.DeepEqual(want["requests"], actual["requests"]), $"requests: expected {Names(want["requests"])} but got {Names(actual["requests"])}");
        if (want["leaked"] != null) Assert.Equal((bool)want["leaked"]!, (bool)actual["leaked"]!);
    }

    private static readonly CliPrincipal Root = FlowsService.SystemCaller;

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
            ? new CliPrincipal("runner", "runner", [.. perms.Select(p => (string)p!), .. FlowsServiceEnv.AllPermissions.Where(p => p is "flows:run" or "flows:edit")])
            : Root;
        var runId = await env.Service.StartRunAsync(flowName, new FlowRunRequest { Input = c["trigger"]?["input"]?.DeepClone() ?? new JsonObject(), Draft = draft }, caller);
        await env.SettleAsync();
        foreach (var step in (JsonArray?)c["timeline"] ?? [])
        {
            var s = (JsonObject)step!;
            if (s["advance"] is { } advance) env.Advance(FlowsServiceEnv.Duration((string)advance!));
            else if (s["event"] is JsonObject ev) await env.Bus.PublishAsync((string)ev["type"]!, ev["data"] ?? new JsonObject());
            else if (s["signal"] is JsonObject signal)
                await (env.Signal ?? throw new NotSupportedException("pending 3b: a signal"))(runId, (string)signal["nodeId"]!, (JsonObject?)signal["result"]);
            else if (s["completeTask"] is JsonObject complete)
                await (env.CompleteTask ?? throw new NotSupportedException("pending 3c: completing a task"))(runId, (string)complete["nodeId"]!, (string?)complete["by"] ?? "ann", (string)complete["outcome"]!, (JsonObject?)complete["values"]);
            else if (s["cancelTask"] is JsonObject cancel)
                await (env.CancelTask ?? throw new NotSupportedException("pending 3c: cancelling a task"))(runId, (string)cancel["nodeId"]!);
            else if (s["cancelRun"] != null) await env.Service.CancelAsync(Root, runId);
            await env.SettleAsync();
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
        summary["output"] = run.Output?.DeepClone();
        summary["vars"] = run.State["vars"]?.DeepClone() ?? new JsonObject();
        summary["steps"] = new JsonArray([.. rows.Select(r =>
        {
            var row = new JsonObject { ["nodeId"] = r.NodeId, ["status"] = r.Status, ["attempt"] = r.Attempt };
            if (!string.IsNullOrEmpty(r.Port)) row["port"] = r.Port;
            if (r.Status == "timed_out" && r.Error != null) row["error"] = new JsonObject { ["code"] = r.Error["code"]?.DeepClone() };
            return (JsonNode?)row;
        })]);
        summary["tasks"] = new JsonArray([.. (env.Tasks != null ? await env.Tasks(runId) : []).Select(t => (JsonNode?)t)]);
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
        summary["runs"] = new JsonArray([.. all.Where(r => r.Id != runId).OrderBy(r => r.FlowName, StringComparer.Ordinal)
            .Select(r => (JsonNode?)new JsonObject { ["flow"] = r.FlowName, ["status"] = r.Status, ["output"] = null })]);
        return summary;
    }
}
