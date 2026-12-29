using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// An error of the flows API: <see cref="Status"/> is the HTTP status, <see cref="Code"/> the <c>error</c> of the answer
/// (<c>{ error, message, field? }</c>), <see cref="Details"/> the extra members the code carries (<c>issues</c>, <c>draftRevision</c>, ...), merged into the answer.
/// </summary>
public sealed class FlowsException(int status, string code, string message, string? field = null, JsonObject? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Field { get; } = field;
    public JsonObject? Details { get; } = details;

    /// <summary>The JSON body of the answer.</summary>
    public JsonObject ToBody()
    {
        var body = new JsonObject { ["error"] = Code, ["message"] = Message };
        if (!string.IsNullOrEmpty(Field)) body["field"] = Field;
        if (Details != null) foreach (var (k, v) in Details) body[k] = v?.DeepClone();
        return body;
    }

    public static FlowsException Forbidden(string permission) => new(403, "forbidden", $"requires {permission}", null, new JsonObject { ["permission"] = permission });
    /// <summary>A guard of another plugin refused (403 <c>forbidden</c>): the message says why.</summary>
    public static FlowsException Refused(string message) => new(403, "forbidden", message);
    public static FlowsException NotFound(string what) => new(404, "not_found", $"{what} not found");
    public static FlowsException InvalidRequest(string message) => new(400, "invalid_request", message);
    public static FlowsException NotPaused() => new(409, "not_paused", "the run is not paused");
    public static FlowsException NotDebug() => new(409, "not_debug", "only a debug run can be stepped");
    public static FlowsException InvalidField(string field, string message) => new(400, "invalid_field", message, field);
    public static FlowsException NameTaken(string name) => new(409, "name_taken", $"the flow name {name} is taken", "name");
    public static FlowsException Conflict(int draftRevision) => new(409, "conflict", "the draft was changed by someone else", null, new JsonObject { ["draftRevision"] = draftRevision });
    public static FlowsException CodeFlow() => new(409, "code_flow", "this flow comes from code or a file: it cannot be changed here (duplicate it for an editable copy)");
    public static FlowsException HasActiveRuns(int runs) => new(409, "has_active_runs", $"the flow has {runs} unfinished run(s): use force to cancel them and delete it", null, new JsonObject { ["runs"] = runs });
    public static FlowsException InvalidDefinition(IEnumerable<FlowIssue> issues) => new(400, "invalid_definition", "the definition has errors", null, new JsonObject { ["issues"] = new JsonArray([.. issues.Select(i => (JsonNode?)i.ToJson())]) });
    public static FlowsException PermissionEscalation(IReadOnlyList<string> permissions) =>
        new(403, "permission_escalation", $"the flow grants permissions you do not hold: {string.Join(", ", permissions)}", "permissions", new JsonObject { ["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode?)JsonValue.Create(p))]) });
    /// <summary>Saving something that starts a flow the saver may not start by hand (it names runners): the saver cannot lend what they lack.</summary>
    public static FlowsException RunnerEscalation(string flow) =>
        new(403, "permission_escalation", $"you may not start the flow {flow}, so you cannot save something that starts it", "flow", new JsonObject { ["flow"] = flow });
    /// <summary>A flow named by a template that limits who may start it: it can only be named without one.</summary>
    public static FlowsException TemplatedFlowLimited(string name) => new(403, "permission_denied", $"{name} limits who may start it; name it without a template", "flow", new JsonObject { ["flow"] = name });
    public static FlowsException NotRunner() => new(403, "not_runner", "you may not start this flow: it names who may");
    public static FlowsException NotAnActor() => new(403, "not_actor", "this task is not for you");
    public static FlowsException TaskClosed(string status) => new(409, "task_closed", $"the task is {status}", null, new JsonObject { ["status"] = status });
    public static FlowsException TaskClaimed(string by) => new(409, "conflict", $"the task is claimed by {by}", null, new JsonObject { ["claimedBy"] = by });
    public static FlowsException NothingToPublish() => new(400, "nothing_to_publish", "the draft is the published definition");
    public static FlowsException NotPublished() => new(400, "not_published", "the flow has no published version");
    public static FlowsException InvalidInput(string? field, string message) => new(400, "invalid_input", message, field);
    public static FlowsException FlowBusy(string message) => new(409, "flow_busy", message);
    public static FlowsException NotCancellable() => new(400, "not_cancellable", "the run is finished");
    public static FlowsException NotRetryable() => new(400, "not_retryable", "only a failed or timed out run can be retried");
    public static FlowsException CodeAction() => new(409, "code_action", "this action comes from code: it cannot be changed here");
    public static FlowsException InUse(IReadOnlyList<string> flows) =>
        new(409, "in_use", $"the action is used by {flows.Count} flow(s): {string.Join(", ", flows.Take(10))}{(flows.Count > 10 ? ", ..." : "")}; use force to delete it anyway", null,
            new JsonObject { ["flows"] = new JsonArray([.. flows.Select(f => (JsonNode?)JsonValue.Create(f))]) });
    public static FlowsException ActionNameTaken(string name) => new(409, "name_taken", $"the action name {name} is taken", "name");
    public static FlowsException ActionConflict(int revision) => new(409, "conflict", "the action was changed by someone else", null, new JsonObject { ["revision"] = revision });
    public static FlowsException InvalidYaml(IReadOnlyList<JsonNode?> errors) =>
        new(400, "invalid_yaml", $"the YAML has {errors.Count} problem(s); nothing was imported", null, new JsonObject { ["errors"] = new JsonArray([.. errors.Select(e => e?.DeepClone())]) });
}
