using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The shared vectors of flows and tasks together (<c>2026-12-27-tasks-flows-vectors.json</c>, the same file the Node server runs): every section.</summary>
public class TasksFlowsVectorTests
{
    private static readonly JsonObject Vectors = Load();

    private static JsonObject Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tasks-vectors.2026-12-27-tasks-flows-vectors.json")!;
        return (JsonObject)JsonNode.Parse(stream)!;
    }

    public static IEnumerable<object[]> Section(string name) => ((JsonArray)Vectors[name]!).Select((c, i) => new object[] { name, i });

    public static IEnumerable<object[]> TriggerFilter() => Section("triggerFilter");
    public static IEnumerable<object[]> TriggerConfigProblems() => Section("triggerConfigProblems");
    public static IEnumerable<object[]> WaitResolution() => Section("waitResolution");
    public static IEnumerable<object[]> WaitConfigProblems() => Section("waitConfigProblems");
    public static IEnumerable<object[]> TriggerConfigRead() => Section("triggerConfigRead");
    public static IEnumerable<object[]> WaitTargetRead() => Section("waitTargetRead");
    public static IEnumerable<object[]> WaitTimeout() => Section("waitTimeout");
    public static IEnumerable<object[]> NullVersusMissing() => Section("nullVersusMissing").Concat(Section("precedence"));
    public static IEnumerable<object[]> WaitResolutionMoved() => Section("waitResolutionMoved");
    public static IEnumerable<object[]> Prefilter() => Section("prefilter");
    public static IEnumerable<object[]> RunData() => Section("runDataDecision");
    public static IEnumerable<object[]> Publish() => Section("publishDecision");
    public static IEnumerable<object[]> Limit() => Section("flowLimit");
    public static IEnumerable<object[]> SourceRef() => Section("sourceRef");
    public static IEnumerable<object[]> RunGuard() => Section("runNeedsPublishGuard");
    public static IEnumerable<object[]> TriggerRefusal() => Section("triggerRefusal");

    private static JsonObject Case(string section, int index) => (JsonObject)((JsonArray)Vectors[section]!)[index]!;

    private static void Same(JsonNode? expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected?.ToJsonString()} but was {actual?.ToJsonString()}");

    private static JsonArray Fields(IEnumerable<FlowConfigIssue> problems) => new([.. problems.Select(p => (JsonNode?)p.Field)]);

    private static IReadOnlyList<(string Id, string Name)> Statuses(JsonObject c) =>
        [.. (c["statuses"] as JsonArray ?? []).OfType<JsonObject>().Select(s => (s["id"]!.GetValue<string>(), s["name"]!.GetValue<string>()))];

    private static TaskNow? NowOf(JsonNode? task) => task is JsonObject o && o["status"] is JsonObject s ? new TaskNow(s["name"]!.GetValue<string>(), s["category"]!.GetValue<string>()) : null;

    [Fact]
    public void TheDepthLimitIsTheFilesOwn() => Assert.Equal(Vectors["maxDepth"]!.GetValue<int>(), FlowRules.FlowTriggerMaxDepth);

    [Fact]
    public void TheVectorsAreOfTheVersionTheServersShare() => Assert.True(Vectors["version"]!.GetValue<int>() >= 3);

    [Theory, MemberData(nameof(TriggerFilter))]
    public void Trigger(string section, int i)
    {
        var c = Case(section, i);
        Assert.Empty(FlowRules.TriggerConfigProblems(c["config"]));
        Same(c["expect"], FlowRules.DecideTaskTrigger(FlowRules.ReadTriggerConfig(c["config"]), c["flowId"]!.GetValue<string>(), TaskEventLike.Of((JsonObject)c["event"]!), Statuses(c)).ToJson());
    }

    [Theory, MemberData(nameof(NullVersusMissing))]
    public void TriggerNullsAndPrecedence(string section, int i)
    {
        var c = Case(section, i);
        Same(c["expect"], FlowRules.DecideTaskTrigger(FlowRules.ReadTriggerConfig(c["config"]), c["flowId"]!.GetValue<string>(), TaskEventLike.Of((JsonObject)c["event"]!), Statuses(c)).ToJson());
    }

    [Theory, MemberData(nameof(TriggerConfigProblems))]
    public void TriggerConfig(string section, int i)
    {
        var c = Case(section, i);
        Same(c["expect"], Fields(FlowRules.TriggerConfigProblems(c["config"])));
    }

    [Theory, MemberData(nameof(WaitResolution))]
    public void Wait(string section, int i)
    {
        var c = Case(section, i);
        Assert.Empty(FlowRules.WaitConfigProblems(c["config"]));
        Same(c["expect"], FlowRules.ResolveWait(FlowRules.WaitTargetOf(c["config"]), c["event"]!.GetValue<string>(), NowOf(c["task"])).ToJson());
    }

    [Theory, MemberData(nameof(WaitConfigProblems))]
    public void WaitConfig(string section, int i)
    {
        var c = Case(section, i);
        Same(c["expect"], Fields(FlowRules.WaitConfigProblems(c["config"])));
    }

    [Theory, MemberData(nameof(TriggerConfigRead))]
    public void ReadTriggerConfig(string section, int i)
    {
        var c = Case(section, i);
        if (c["problems"] is JsonArray problems) Assert.Equal(problems.Count, FlowRules.TriggerConfigProblems(c["config"]).Count);
        var read = FlowRules.ReadTriggerConfig(c["config"]);
        var json = new JsonObject { ["on"] = new JsonArray([.. read.On.Select(o => (JsonNode?)o)]), ["project"] = read.Project };
        if (read.ToStatus != null) json["toStatus"] = read.ToStatus;
        if (read.ToCategory != null) json["toCategory"] = read.ToCategory;
        Same(c["expect"], json);
    }

    [Theory, MemberData(nameof(WaitTargetRead))]
    public void ReadWaitTarget(string section, int i)
    {
        var c = Case(section, i);
        var target = FlowRules.WaitTargetOf(c["config"]);
        var json = new JsonObject();
        if (target.Status != null) json["status"] = target.Status;
        if (target.Category != null) json["category"] = target.Category;
        Same(c["expect"], json);
    }

    [Theory, MemberData(nameof(WaitTimeout))]
    public void WaitTimeoutText(string section, int i)
    {
        var c = Case(section, i);
        var (ms, error) = FlowRules.ParseWaitTimeout(c["missing"] != null ? null : c["value"]);
        Same(c["expect"], ms != null ? new JsonObject { ["ms"] = ms } : new JsonObject { ["error"] = error });
    }

    [Theory, MemberData(nameof(WaitResolutionMoved))]
    public void WaitMoved(string section, int i)
    {
        var c = Case(section, i);
        // a task the flow cannot read any more is the string "forbidden"; a task that is gone is null
        var forbidden = c["task"] is JsonValue v && v.TryGetValue<string>(out var s) && s == "forbidden";
        MovedTo? moved = c["moved"] is JsonObject m ? new MovedTo(m["toCategory"]?.GetValue<string>(), m["toStatusName"]?.GetValue<string>(), m.ContainsKey("toStatusName")) : null;
        Same(c["expect"], FlowRules.ResolveWait(FlowRules.WaitTargetOf(c["config"]), c["event"]!.GetValue<string>(), forbidden ? null : NowOf(c["task"]), forbidden, moved).ToJson());
    }

    [Theory, MemberData(nameof(Prefilter))]
    public void PrefilterRules(string section, int i)
    {
        var c = Case(section, i);
        Assert.Equal(c["expect"]!.GetValue<bool>(), FlowRules.TaskTriggerPrefilter(FlowRules.ReadTriggerConfig(c["config"]), c["flowId"]!.GetValue<string>(), TaskEventLike.Of((JsonObject)c["event"]!)));
    }

    [Theory, MemberData(nameof(RunData))]
    public void RunDataGuard(string section, int i)
    {
        var c = Case(section, i);
        var projects = c["projects"]!.AsArray().Select(p => (p!["private"]!.GetValue<bool>(), p["callerCanSee"]!.GetValue<bool>()));
        Assert.Equal(c["expect"]!.GetValue<bool>(), FlowRules.RunDataDecision(c["callerAdmin"]!.GetValue<bool>(), projects));
    }

    [Theory, MemberData(nameof(Publish))]
    public void PublishGuard(string section, int i)
    {
        var c = Case(section, i);
        var projects = c["projects"]!.AsArray().Select(p => new PublishProject(p!["key"]!.GetValue<string>(), p["flowRole"]!.GetValue<string>(), p["callerRole"]?.GetValue<string>()));
        var decision = FlowRules.PublishDecisionOf(c["callerAdmin"]!.GetValue<bool>(), c["flowGrantsAdmin"]!.GetValue<bool>(), projects);
        Same(c["expect"], decision.ToJson());
        if (c["text"] is JsonValue text) Assert.Equal(text.GetValue<string>(), FlowRules.PublishRefusalText(decision));
    }

    [Theory, MemberData(nameof(Limit))]
    public void FlowLimits(string section, int i)
    {
        var c = Case(section, i);
        var over = FlowRules.FlowLimitDecision(c["perRun"]!.GetValue<int>(), c["perHour"]!.GetValue<int>(), c["inRun"]!.GetValue<int>(), c["inHour"]!.GetValue<int>());
        Same(c["expect"], over is { } o ? new JsonObject { ["ok"] = false, ["limit"] = o.Limit, ["max"] = o.Max } : new JsonObject { ["ok"] = true });
    }

    [Theory, MemberData(nameof(RunGuard))]
    public void WhichRunsAskThePublishGuard(string section, int i)
    {
        var c = Case(section, i);
        Assert.Equal(c["expect"]!.GetValue<bool>(), Qodalis.Server.Plugin.Flows.FlowGuardRules.RunNeedsPublishGuard(c["version"], c["publishedVersion"]?.GetValue<int>(), c["debug"]!.GetValue<bool>()));
    }

    [Theory, MemberData(nameof(TriggerRefusal))]
    public void TriggerRefusals(string section, int i)
    {
        var c = Case(section, i);
        var refusal = c["kind"]!.GetValue<string>() == "task"
            ? FlowRules.TaskTriggerRefusal(c["grantsUse"]!.GetValue<bool>(), c["member"]!.GetValue<bool>(), c["project"]!.GetValue<string>())
            : Qodalis.Server.Plugin.Flows.FlowGuardRules.EventPermissionRefusal(c["permission"]!.GetValue<string>());
        Same(c["expect"], refusal == null ? null : new JsonObject { ["code"] = refusal.Code, ["message"] = refusal.Message });
    }

    [Theory, MemberData(nameof(SourceRef))]
    public void SourceReferences(string section, int i)
    {
        var c = Case(section, i);
        if (c["make"] is JsonArray make) Assert.Equal(c["ref"]!.GetValue<string>(), FlowRules.FlowSourceRef(make[0]!.GetValue<string>(), make[1]!.GetValue<string>(), make[2]!.GetValue<int>()));
        else Same(c["expect"], FlowRules.ParseSourceRef(c["parse"]?.GetValue<string>())?.ToJson());
    }
}
