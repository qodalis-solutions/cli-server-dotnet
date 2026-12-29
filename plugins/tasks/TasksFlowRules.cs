using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>The config of the node <c>trigger.task</c>.</summary>
/// <param name="On">Some of <c>created</c>, <c>moved</c>, <c>commented</c>, without repeats, in that order.</param>
/// <param name="Project">The project key, upper-case.</param>
/// <param name="ToStatus">Only for <c>moved</c>: the status it moved to, by name (the commands' matcher).</param>
/// <param name="ToCategory">Only for <c>moved</c>: the category it moved to.</param>
public sealed record TaskTriggerConfig(IReadOnlyList<string> On, string Project, string? ToStatus = null, string? ToCategory = null);

/// <summary>A problem of a config as written.</summary>
public sealed record FlowConfigIssue(string Field, string Message);

/// <summary>What the rules read of a task event (the event of the bus: its type, how many events deep it is, its data).</summary>
/// <param name="Type">The event type.</param>
/// <param name="Hops">How many events deep it is (missing: 0).</param>
/// <param name="ProjectKey">The project's key.</param>
/// <param name="ToStatusId">For <c>task:moved</c>: the status it moved to (by id: an event never carries names).</param>
/// <param name="ToCategory">For <c>task:moved</c>: the category it moved to.</param>
/// <param name="CommentAction">For <c>task:commented</c>: <c>added</c>, <c>edited</c> or <c>deleted</c> (missing or null: an event that says nothing of it).</param>
/// <param name="ActorFlowId">The flow whose step made the change; null for a person.</param>
public sealed record TaskEventLike(string Type, int Hops = 0, string? ProjectKey = null, string? ToStatusId = null, string? ToCategory = null, string? CommentAction = null, string? ActorFlowId = null)
{
    /// <summary>The event of the bus (its data may hold plain values, or JSON read from another copy).</summary>
    public static TaskEventLike Of(QdEvent e)
    {
        var data = JsonSerializer.SerializeToNode(e.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web)) as JsonObject ?? new JsonObject();
        return Of(e.Type, e.Hops, data);
    }

    /// <summary>A vector's event: <c>{ type, hops?, data }</c>.</summary>
    public static TaskEventLike Of(JsonObject e) => Of(e["type"]?.GetValue<string>() ?? "", e["hops"] is JsonValue h && h.TryGetValue<int>(out var n) ? n : 0, e["data"] as JsonObject ?? new JsonObject());

    private static TaskEventLike Of(string type, int hops, JsonObject data)
    {
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return new TaskEventLike(type, hops, Text(data["projectKey"]), Text(data["toStatusId"]), Text(data["toCategory"]), Text(data["commentAction"]), Text((data["actor"] as JsonObject)?["flowId"]));
    }
}

/// <summary>Whether an event starts a flow: <see cref="Start"/>, else <see cref="Reason"/> (<c>event</c>, <c>project</c>, <c>status</c>, <c>category</c>, <c>self</c> or <c>depth</c>).</summary>
public sealed record StartDecision(bool Start, string? Reason = null)
{
    public static StartDecision Yes { get; } = new(true);

    public static StartDecision No(string reason) => new(false, reason);

    public JsonObject ToJson() => Start ? new JsonObject { ["start"] = true } : new JsonObject { ["start"] = false, ["reason"] = Reason };
}

/// <summary>What <c>tasks.wait</c> waits for: a status by name, or a category (default <c>done</c>).</summary>
public sealed record WaitTarget(string? Status = null, string? Category = null);

/// <summary>Where a <c>task:moved</c> event says the task went (the status by the name of its id in the project, the category), as it was when it moved.</summary>
/// <param name="ToCategory">The category, when the event carries one.</param>
/// <param name="ToStatusName">The name of the status; null when the status is not known any more.</param>
/// <param name="NameKnown">The name was looked up (it is given, even as null).</param>
public sealed record MovedTo(string? ToCategory, string? ToStatusName, bool NameKnown);

/// <summary>What an event does to a wait.</summary>
public sealed record WaitResolution(bool Resolved, string? Port = null, string? Error = null)
{
    public static WaitResolution Keep { get; } = new(false);

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["resolved"] = Resolved };
        if (Port != null) o["port"] = Port;
        if (Error != null) o["error"] = Error;
        return o;
    }
}

/// <summary>What a task as it is now says to a wait: the name and the category of its status.</summary>
public sealed record TaskNow(string StatusName, string StatusCategory);

/// <summary>What <see cref="FlowRules.PublishDecision"/> says.</summary>
public sealed record PublishDecision(bool Allowed, IReadOnlyList<string> Visible, int Hidden, bool NeedsAdmin)
{
    public JsonObject ToJson() => new() { ["allowed"] = Allowed, ["visible"] = new JsonArray([.. Visible.Select(v => (JsonNode?)JsonValue.Create(v))]), ["hidden"] = Hidden, ["needsAdmin"] = NeedsAdmin };
}

/// <summary>A project a flow is a member of, as the publish rule reads it: the flow's role there and the caller's (null: the caller cannot see the project).</summary>
public sealed record PublishProject(string Key, string FlowRole, string? CallerRole);

/// <summary>A source reference read: the run, and for a step its node and visit.</summary>
public sealed record SourceRefParts(string RunId, string? NodeId = null, int? Visit = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["runId"] = RunId };
        if (NodeId != null) o["nodeId"] = NodeId;
        if (Visit != null) o["visit"] = Visit;
        return o;
    }
}

/// <summary>
/// The pure rules of the flows and tasks plugins together (spec section 19): which task events start a flow with the trigger <c>trigger.task</c>, when a flow does not start itself, how deep
/// a chain of flows may go, and when <c>tasks.wait</c> is satisfied. No store, no clock; the shared vectors (<c>2026-12-27-tasks-flows-vectors.json</c>) judge the Node, Python and .NET ports
/// by the same cases.
/// </summary>
public static class FlowRules
{
    /// <summary>
    /// Why a <c>trigger.task</c> refuses an event for a reason the flow's owner must fix (shown as the flow's last trigger error): the flow is not granted <c>tasks:use</c> (<c>forbidden</c>,
    /// judged first), or is not a member of the project its own config names (<c>not_member</c>; <c>tasks:admin</c> is no membership). The message names only the key from the flow's
    /// config, never data of the event. Null: no refusal.
    /// </summary>
    public static Qodalis.Server.Abstractions.Flows.FlowTriggerRefusal? TaskTriggerRefusal(bool grantsUse, bool member, string project) =>
        !grantsUse ? new("forbidden", "the flow is not granted tasks:use")
        : !member ? new("not_member", $"the flow is not a member of the project {project}")
        : null;

    /// <summary>A run started by a task event may itself change tasks, which start more runs: the chain stops here (the sixth run is dropped and logged).</summary>
    public const int FlowTriggerMaxDepth = 5;

    public const int DefaultFlowTasksPerRun = 100;
    public const int DefaultFlowTasksPerHour = 1000;

    public static readonly IReadOnlyList<string> TriggerOn = ["created", "moved", "commented"];

    private static string EventOf(string on) => $"task:{on}";

    public static IReadOnlyList<string> TriggerEventTypes(IEnumerable<string> on) => [.. on.Select(EventOf)];

    private static bool Blank(JsonNode? node) => node == null || (node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0);

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static List<JsonNode?> Listed(JsonObject c, string key) =>
        !c.ContainsKey(key) ? [] : c[key] is JsonArray a ? [.. a] : [c[key]];

    // ---------------------------------------------------------------------------------------------------------------- trigger.task

    /// <summary>The problems of a trigger config as written (none: it can be read with <see cref="ReadTriggerConfig"/>).</summary>
    public static IReadOnlyList<FlowConfigIssue> TriggerConfigProblems(JsonNode? config)
    {
        var output = new List<FlowConfigIssue>();
        var c = config as JsonObject ?? new JsonObject();
        var on = Listed(c, "on");
        if (on.Count == 0) output.Add(new("on", "on is required: one or more of created, moved, commented"));
        foreach (var o in on)
            if (Text(o) is not { } word || !TriggerOn.Contains(word)) output.Add(new("on", $"on must be some of {string.Join(", ", TriggerOn)}"));
        if (Text(c["project"]) is not { } project || project.Trim().Length == 0) output.Add(new("project", "project is required: the key of a project the flow is a member of"));
        var hasStatus = !Blank(c["toStatus"]);
        var hasCategory = !Blank(c["toCategory"]);
        if (hasStatus && Text(c["toStatus"]) == null) output.Add(new("toStatus", "toStatus must be the name of a status"));
        if (hasCategory && (Text(c["toCategory"]) is not { } cat || !TasksKinds.Categories.Contains(cat))) output.Add(new("toCategory", $"toCategory must be one of {string.Join(", ", TasksKinds.Categories)}"));
        if (hasStatus && hasCategory) output.Add(new("toCategory", "give toStatus or toCategory, not both"));
        if ((hasStatus || hasCategory) && on.Count > 0 && !on.Any(o => Text(o) == "moved")) output.Add(new(hasStatus ? "toStatus" : "toCategory", "toStatus and toCategory apply to moved: add moved to on"));
        return output;
    }

    /// <summary>The config read from what was written (call <see cref="TriggerConfigProblems"/> first): <c>on</c> as a list without repeats, the project key upper-case.</summary>
    public static TaskTriggerConfig ReadTriggerConfig(JsonNode? config)
    {
        var c = config as JsonObject ?? new JsonObject();
        var listed = Listed(c, "on").Select(Text).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var status = Text(c["toStatus"]) is { } s && s.Trim().Length > 0 ? s.Trim() : null;
        var category = Text(c["toCategory"]) is { } k && TasksKinds.Categories.Contains(k) ? k : null;
        return new TaskTriggerConfig([.. TriggerOn.Where(listed.Contains)], Text(c["project"]) is { } p ? p.Trim().ToUpperInvariant() : "", status, category);
    }

    /// <summary>
    /// Whether a task event starts a flow with this trigger config (the membership of the flow in the project is checked separately, with the store): the event is one of <c>On</c> (a comment
    /// that was edited or deleted is not a <c>commented</c>); it is in the project; for <c>moved</c>, the status (by name, among the project's <paramref name="statuses"/>) or category it moved
    /// to; the change was not made by a step of the flow itself (a flow never starts itself; another flow's change does start it); and the chain of flows is not deeper than
    /// <see cref="FlowTriggerMaxDepth"/> (<c>hops</c>, the number of events between a person's change and this one).
    /// </summary>
    public static StartDecision DecideTaskTrigger(TaskTriggerConfig config, string flowId, TaskEventLike e, IReadOnlyList<(string Id, string Name)>? statuses = null)
    {
        var on = TriggerOn.FirstOrDefault(o => EventOf(o) == e.Type);
        if (on == null || !config.On.Contains(on)) return StartDecision.No("event");
        if (!string.Equals(e.ProjectKey ?? "", config.Project, StringComparison.OrdinalIgnoreCase)) return StartDecision.No("project");
        if (on == "commented" && e.CommentAction != null && e.CommentAction != "added") return StartDecision.No("event");
        if (on == "moved")
        {
            // The event names the status by id (never by name: an event carries no values); its name is the project's status of that id
            if (config.ToStatus != null && TasksRules.LooseName(statuses?.FirstOrDefault(s => s.Id == e.ToStatusId).Name ?? "") != TasksRules.LooseName(config.ToStatus)) return StartDecision.No("status");
            if (config.ToCategory != null && e.ToCategory != config.ToCategory) return StartDecision.No("category");
        }
        if (e.ActorFlowId != null && e.ActorFlowId == flowId) return StartDecision.No("self");
        if (e.Hops >= FlowTriggerMaxDepth) return StartDecision.No("depth");
        return StartDecision.Yes;
    }

    /// <summary>
    /// The cheap, synchronous part of <see cref="DecideTaskTrigger"/>, for the flows plugin to call before a flow is counted or admitted: the event is one of <c>On</c>, in the project, a comment
    /// that was added, a move to the category asked for, and not the flow's own change. It leaves out what needs the store (the name of the status, the membership) and the depth, which the
    /// flows plugin judges for the events that pass.
    /// </summary>
    public static bool TaskTriggerPrefilter(TaskTriggerConfig config, string flowId, TaskEventLike e)
    {
        var on = TriggerOn.FirstOrDefault(o => EventOf(o) == e.Type);
        if (on == null || !config.On.Contains(on)) return false;
        if (!string.Equals(e.ProjectKey ?? "", config.Project, StringComparison.OrdinalIgnoreCase)) return false;
        if (on == "commented" && e.CommentAction != null && e.CommentAction != "added") return false;
        if (on == "moved" && config.ToCategory != null && e.ToCategory != config.ToCategory) return false;
        if (e.ActorFlowId != null && e.ActorFlowId == flowId) return false;
        return true;
    }

    // ---------------------------------------------------------------------------------------------------------------- tasks.wait

    public static IReadOnlyList<FlowConfigIssue> WaitConfigProblems(JsonNode? config)
    {
        var c = config as JsonObject ?? new JsonObject();
        var output = new List<FlowConfigIssue>();
        var hasStatus = !Blank(c["status"]);
        var hasCategory = !Blank(c["category"]);
        if (hasStatus && Text(c["status"]) == null) output.Add(new("status", "status must be the name of a status"));
        if (hasCategory && (Text(c["category"]) is not { } cat || !TasksKinds.Categories.Contains(cat))) output.Add(new("category", $"category must be one of {string.Join(", ", TasksKinds.Categories)}"));
        if (hasStatus && hasCategory) output.Add(new("category", "give status or category, not both"));
        return output;
    }

    public static WaitTarget WaitTargetOf(JsonNode? config)
    {
        var c = config as JsonObject ?? new JsonObject();
        if (Text(c["status"]) is { } s && s.Trim().Length > 0) return new WaitTarget(Status: s.Trim());
        return new WaitTarget(Category: Text(c["category"]) is { } k && TasksKinds.Categories.Contains(k) ? k : "done");
    }

    /// <summary>Whether a task in this status has reached the target: the status name by the one matcher, or the category.</summary>
    public static bool WaitReached(WaitTarget target, string statusName, string statusCategory) =>
        target.Status != null ? TasksRules.LooseName(statusName) == TasksRules.LooseName(target.Status) : statusCategory == target.Category;

    /// <summary>
    /// What an event does to a wait. <c>task:deleted</c> leaves by <c>deleted</c>. A task the flow can no longer read (<paramref name="forbidden"/>: membership removed, grant revoked) fails the
    /// wait with <c>forbidden</c>; one that is gone (<paramref name="current"/> is null) leaves by <c>deleted</c>. <c>task:moved</c> is judged by where it moved (<paramref name="moved"/>, when
    /// given), so a task reopened before the event is processed still counts; otherwise, and for <c>task:updated</c>, by the task as it is now. Anything else keeps waiting.
    /// </summary>
    public static WaitResolution ResolveWait(WaitTarget target, string eventType, TaskNow? current, bool forbidden = false, MovedTo? moved = null)
    {
        if (eventType == "task:deleted") return new(true, "deleted");
        if (eventType is not ("task:moved" or "task:updated")) return WaitResolution.Keep;
        if (forbidden) return new(true, Error: "forbidden");
        if (current == null) return new(true, "deleted");
        if (eventType == "task:moved" && moved != null && (moved.ToCategory != null || moved.NameKnown))
        {
            var reached = target.Status != null ? TasksRules.LooseName(moved.ToStatusName ?? "") == TasksRules.LooseName(target.Status) : moved.ToCategory == target.Category;
            return reached ? new(true, "out") : WaitResolution.Keep;
        }
        return WaitReached(target, current.StatusName, current.StatusCategory) ? new(true, "out") : WaitResolution.Keep;
    }

    // ---------------------------------------------------------------------------------------------------------------- run data and publishing

    /// <summary>
    /// May a caller read what the runs of a flow hold (input, outputs, variables, error texts)? <c>tasks:admin</c> always; otherwise the caller must be able to see every private project the flow is a
    /// member of. <c>flows:admin</c> does not count here.
    /// </summary>
    public static bool RunDataDecision(bool callerAdmin, IEnumerable<(bool Private, bool CallerCanSee)> projects) => callerAdmin || projects.All(p => !p.Private || p.CallerCanSee);

    /// <summary>
    /// May a caller put a version of a flow live (publish, enable, run the draft)? <c>tasks:admin</c> always. Otherwise, in each project the flow is a member of, the caller's role must be at least
    /// the flow's; a version that grants <c>tasks:admin</c> to the flow needs a caller who holds it. The caller's role is null where the caller cannot see the project.
    /// </summary>
    public static PublishDecision PublishDecisionOf(bool callerAdmin, bool flowGrantsAdmin, IEnumerable<PublishProject> projects)
    {
        if (callerAdmin) return new PublishDecision(true, [], 0, false);
        var refused = projects.Where(p => p.CallerRole == null || TasksKinds.CompareRoles(p.CallerRole, p.FlowRole) < 0).ToList();
        var visible = refused.Where(p => p.CallerRole != null).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
        var hidden = refused.Count - visible.Count;
        return new PublishDecision(refused.Count == 0 && !flowGrantsAdmin, visible, hidden, flowGrantsAdmin);
    }

    /// <summary>The text of a refusal: the visible projects by key, "and N they cannot see" for the rest.</summary>
    public static string PublishRefusalText(PublishDecision decision)
    {
        if (decision.NeedsAdmin && decision.Visible.Count == 0 && decision.Hidden == 0) return "granting tasks:admin to a flow needs tasks:admin";
        var parts = new List<string>(decision.Visible);
        if (decision.Hidden > 0) parts.Add($"{(decision.Visible.Count > 0 ? "and " : "")}{decision.Hidden} they cannot see");
        var joined = string.Join(", ", parts).Replace(", and ", " and ", StringComparison.Ordinal);
        return $"the flow acts in projects where you do not have its role: {joined}{(decision.NeedsAdmin ? "; granting tasks:admin to a flow needs tasks:admin" : "")}";
    }

    // ---------------------------------------------------------------------------------------------------------------- limits and source references

    /// <summary><c>limit_reached</c> when a flow made as many tasks as allowed in the run or in the last hour (0: no limit). The run is judged first. Null: allowed.</summary>
    public static (string Limit, int Max)? FlowLimitDecision(int perRun, int perHour, int inRun, int inHour)
    {
        if (perRun > 0 && inRun >= perRun) return ("run", perRun);
        if (perHour > 0 && inHour >= perHour) return ("hour", perHour);
        return null;
    }

    /// <summary>The <c>sourceRef</c> of a task or comment a step made: <c>&lt;runId&gt;:&lt;nodeId&gt;:&lt;visit&gt;</c>.</summary>
    public static string FlowSourceRef(string runId, string nodeId, int visit) => $"{runId}:{nodeId}:{visit.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>What a <c>sourceRef</c> names: the run (the text before the first <c>:</c>; an older task has only the run id) and, from a step, its node and visit.</summary>
    public static SourceRefParts? ParseSourceRef(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var first = reference.IndexOf(':', StringComparison.Ordinal);
        if (first < 0) return new SourceRefParts(reference);
        var runId = reference[..first];
        if (runId.Length == 0) return null;
        var last = reference.LastIndexOf(':');
        // the visit is a whole number written the way a number is (JavaScript's Number(""), 0, is not one a step writes)
        if (last == first || !int.TryParse(reference[(last + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var visit)) return new SourceRefParts(runId);
        return new SourceRefParts(runId, reference[(first + 1)..last], visit);
    }

    // ---------------------------------------------------------------------------------------------------------------- the wait's time

    public const long DefaultWaitMs = 7L * 86_400_000;
    public const long MaxWaitMs = 30L * 86_400_000;
    private static readonly Regex WaitDuration = new(@"\A(\d+(?:\.\d+)?)(ms|s|m|h|d)\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// The time of <c>tasks.wait</c> as a duration text: a number and <c>ms</c>, <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c> (a fraction is fine, no spaces, no other units, case matters). Absent, null or
    /// empty: 7 days. At most 30 days; zero and anything else is an error.
    /// </summary>
    public static (long? Ms, string? Error) ParseWaitTimeout(JsonNode? value)
    {
        if (value == null || (value is JsonValue v && v.TryGetValue<string>(out var s0) && s0.Length == 0)) return (DefaultWaitMs, null);
        var text = value is JsonValue j && j.TryGetValue<string>(out var s1) ? s1 : value.ToJsonString();
        var m = WaitDuration.Match(text);
        double ms = double.NaN;
        if (m.Success)
        {
            var unit = m.Groups[2].Value switch { "ms" => 1d, "s" => 1000d, "m" => 60_000d, "h" => 3_600_000d, _ => 86_400_000d };
            ms = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * unit;
        }
        if (double.IsNaN(ms) || double.IsInfinity(ms) || ms <= 0) return (null, "timeout must be a duration such as 30s, 5m or 2d");
        if (ms > MaxWaitMs) return (null, "a wait is at most 30 days");
        return ((long)ms, null);
    }
}
