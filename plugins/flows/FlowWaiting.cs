using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>Why a queued or waiting run stands still (contract 23.1).</summary>
public sealed record FlowWaitingFor
{
    public string Kind { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeId { get; init; }

    public string Since { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Until { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ref { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>The facts of the wait as fields (contract 23.1): a client writes its own sentence from them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Data { get; init; }
}

/// <summary>A run of a list with what it waits for.</summary>
public sealed record FlowRunItem : FlowRunListRow
{
    public FlowRunItem(FlowRunListRow row) : base(row)
    {
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowWaitingFor? WaitingFor { get; init; }
}

/// <summary>What a run waits for (contract 23.1): the answer is built from the columns written at the park; <c>queue</c> and <c>worker</c> are worked out here.</summary>
public static class FlowWaiting
{
    /// <summary>A queued run with no other reason is "waiting for a worker" after this long.</summary>
    public static readonly TimeSpan WorkerWait = TimeSpan.FromSeconds(10);

    public const int MaxDetail = 200;

    private static string Cut(string text) => text.Length > MaxDetail ? text[..(MaxDetail - 1)] + "…" : text;

    private static string ActorsText(JsonNode? actors)
    {
        var parts = new List<string>();
        if (actors?["users"] is JsonArray { Count: > 0 } users) parts.Add($"users {string.Join(", ", users.Select(u => FlowExpression.ToText(u)))}");
        if (actors?["groups"] is JsonArray { Count: > 0 } groups) parts.Add($"groups {string.Join(", ", groups.Select(u => FlowExpression.ToText(u)))}");
        if (FlowExpression.IsString(actors?["permission"], out var permission) && permission.Length > 0) parts.Add($"permission {permission}");
        return string.Join("; ", parts);
    }

    /// <summary>What the engine writes with a park (<c>WaitRef</c>, <c>WaitDetail</c>): the task, the event, the attempt and its error, the child's flow name, the step the debugger stands before.</summary>
    public static (string? Ref, string? Detail) Describe(string kind, JsonNode? note, JsonObject? error, int attempt, int? retries, string wakeAt, string stepName)
    {
        var o = note as JsonObject;
        switch (kind)
        {
            case FlowWaitKinds.Task:
                return FlowExpression.IsString(o?["taskId"], out var taskId) ? (taskId, Cut($"{FlowExpression.ToText(o!["title"])}: {ActorsText(o["actors"])}")) : (null, null);
            case FlowWaitKinds.Event:
                if (!FlowExpression.IsString(o?["event"], out var type)) return (null, null);
                var text = type;
                if (o!["match"] is JsonObject { Count: > 0 } match) text += $" matching {match.ToJsonString()}";
                if (FlowExpression.IsString(o["filter"], out var filter) && filter.Length > 0) text += $" where {filter}";
                return (type, Cut(text));
            case FlowWaitKinds.Timer:
                return (null, wakeAt == FlowEngine.NoDeadline ? "until it is signalled" : $"until {wakeAt}");
            case FlowWaitKinds.Retry:
                return (null, Cut($"attempt {attempt}{(retries != null ? $" of {retries + 1}" : "")}: {(error != null ? FlowExpression.ToText(error["message"]) : "the step failed")}"));
            case FlowWaitKinds.Subflow:
                if (!FlowExpression.IsString(o?["runId"], out var childId)) return (null, null);
                return (childId, FlowExpression.IsString(o!["flow"], out var flow) ? Cut(flow) : null);
            case FlowWaitKinds.Debugger:
                return (null, Cut($"paused before {stepName}"));
            default:
                return (null, null);
        }
    }

    public const int MaxData = 2048;

    /// <summary>The facts of the wait as fields, per kind: task <c>{ title, actors }</c>, event <c>{ type, match }</c>, retry <c>{ attempt, maxAttempts, error }</c>, subflow <c>{ flow }</c>, debugger <c>{ step }</c>; timer none.</summary>
    public static JsonObject? DataOf(string kind, JsonNode? note, JsonObject? error, int attempt, int? retries, string stepName)
    {
        var o = note as JsonObject;
        JsonObject? data = null;
        switch (kind)
        {
            case FlowWaitKinds.Task:
                if (!FlowExpression.IsString(o?["taskId"], out _)) break;
                var actors = o!["actors"] as JsonObject;
                var shown = new JsonObject { ["users"] = (actors?["users"] as JsonArray)?.DeepClone() ?? new JsonArray(), ["groups"] = (actors?["groups"] as JsonArray)?.DeepClone() ?? new JsonArray() };
                if (FlowExpression.IsString(actors?["permission"], out var permission) && permission.Length > 0) shown["permission"] = permission;
                data = new JsonObject { ["title"] = FlowExpression.ToText(o["title"]), ["actors"] = shown };
                break;
            case FlowWaitKinds.Event:
                if (!FlowExpression.IsString(o?["event"], out var type)) break;
                data = new JsonObject { ["type"] = type, ["match"] = (o!["match"] as JsonObject)?.DeepClone() ?? new JsonObject() };
                break;
            case FlowWaitKinds.Retry:
                data = new JsonObject { ["attempt"] = attempt, ["maxAttempts"] = (retries ?? 0) + 1, ["error"] = error != null ? FlowExpression.ToText(error["message"]) : "the step failed" };
                break;
            case FlowWaitKinds.Subflow:
                if (FlowExpression.IsString(o?["flow"], out var flow)) data = new JsonObject { ["flow"] = flow };
                break;
            case FlowWaitKinds.Debugger:
                data = new JsonObject { ["step"] = stepName };
                break;
        }
        // At most 2 KB: a long error or match is cut, never dropped whole
        if (data != null && data.ToJsonString().Length > MaxData)
        {
            if (data["error"] != null) data["error"] = Cut(FlowExpression.ToText(data["error"]));
            if (data.ToJsonString().Length > MaxData && data["match"] != null) data["match"] = new JsonObject { ["truncated"] = true };
            if (data.ToJsonString().Length > MaxData && data["actors"] != null) data["actors"] = new JsonObject { ["truncated"] = true };
        }
        return data;
    }

    /// <summary>The answer for one run, or null. <paramref name="active"/> and <paramref name="limit"/> are for a queued run (<c>queue</c>).</summary>
    public static async Task<FlowWaitingFor?> ForAsync(FlowRunListRow run, DateTimeOffset now, int? active, int? limit, IFlowsStore? childStore = null, bool withChild = false, CancellationToken ct = default)
    {
        if (run.Status == FlowRunStatuses.Queued)
        {
            if (limit != null && active != null && active >= limit) return new FlowWaitingFor { Kind = FlowWaitKinds.Queue, Since = run.CreatedAt, Detail = $"{active} of {limit} runs of this flow are active", Data = new JsonObject { ["active"] = active, ["max"] = limit } };
            if (now - FlowEngine.ParseIso(run.CreatedAt) > WorkerWait) return new FlowWaitingFor { Kind = FlowWaitKinds.Worker, Since = run.CreatedAt, Detail = "no worker picked it up" };
            return null;
        }
        if (run.Status != FlowRunStatuses.Waiting || string.IsNullOrEmpty(run.WaitKind) || string.IsNullOrEmpty(run.WaitSince)) return null;
        var until = !string.IsNullOrEmpty(run.WakeAt) && run.WakeAt != FlowEngine.NoDeadline && run.WakeAt != FlowTime.Epoch ? run.WakeAt : null;
        var result = new FlowWaitingFor { Kind = run.WaitKind, NodeId = run.WaitNodeId, Since = run.WaitSince, Until = until, Ref = run.WaitRef, Detail = run.WaitDetail, Data = (JsonObject?)run.WaitData?.DeepClone() };
        if (withChild && run.WaitKind == FlowWaitKinds.Subflow && run.WaitRef != null && childStore != null && await childStore.GetRunAsync(run.WaitRef, ct) is { } child)
            result = result with { Detail = $"{run.WaitDetail ?? child.FlowName} ({child.Status})", Data = new JsonObject { ["flow"] = (string?)run.WaitData?["flow"] ?? child.FlowName, ["status"] = child.Status } };
        return result;
    }
}
