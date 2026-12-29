using System.Text.Json.Nodes;
using Qodalis.Server.Security;
using Qodalis.Server.Definitions;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>The permissions of the definitions API (the job routes of core use <c>jobs:read</c> and <c>jobs:manage</c>).</summary>
public static class JobsPermissions
{
    public const string Read = QdRoutePolicy.JobsRead, Manage = QdRoutePolicy.JobsManage, Edit = "jobs:edit";
}

/// <summary>
/// An error of the definitions API: <see cref="Status"/> is the HTTP status, <see cref="Code"/> the <c>error</c> of the answer (<c>{ error, message, field?, ...details }</c>),
/// <see cref="Details"/> the extra members the code carries, merged into the answer.
/// </summary>
public sealed class JobDefinitionException(int status, string code, string message, string? field = null, JsonObject? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Field { get; } = field;
    public JsonObject? Details { get; } = details;

    public JsonObject ToBody()
    {
        var body = new JsonObject { ["error"] = Code, ["message"] = Message };
        if (!string.IsNullOrEmpty(Field)) body["field"] = Field;
        if (Details != null) foreach (var (k, v) in Details) body[k] = v?.DeepClone();
        return body;
    }

    private static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode?)JsonValue.Create(i))]);

    public static JobDefinitionException Forbidden(string permission) => new(403, "forbidden", $"requires {permission}", null, new JsonObject { ["permission"] = permission });
    public static JobDefinitionException NotFound(string what = "job") => new(404, "not_found", $"{what} not found");
    public static JobDefinitionException InvalidField(string field, string message) => new(400, "invalid_field", message, field);
    public static JobDefinitionException InvalidInput(string? field, string message) => new(400, "invalid_input", message, string.IsNullOrEmpty(field) ? null : field);
    public static JobDefinitionException InvalidDefinition(IReadOnlyList<JobIssue> issues) => new(400, "invalid_definition",
        issues.Count > 0 ? $"the definition has errors: {issues[0].Message}" : "the definition has errors", null,
        new JsonObject { ["issues"] = new JsonArray([.. issues.Select(i => (JsonNode?)IssueJson(i))]) });
    public static JobDefinitionException FlowsRequired(string message) => new(400, "flows_required", message);
    public static JobDefinitionException InvalidYaml(IReadOnlyList<YamlProblem> errors) => new(400, "invalid_yaml", "the YAML has errors", null,
        new JsonObject { ["errors"] = new JsonArray([.. errors.Select(e => (JsonNode?)ProblemJson(e))]) });
    public static JobDefinitionException NameTaken(string name) => new(409, "name_taken", $"the job name {name} is taken", "name");
    public static JobDefinitionException Conflict(int revision) => new(409, "conflict", "the job was changed by someone else", null, new JsonObject { ["revision"] = revision });
    public static JobDefinitionException CodeJob() => new(409, "code_job", "this job comes from a file or from code: it cannot be changed here");
    public static JobDefinitionException RunnerEscalation(string flow) => new(403, "permission_escalation",
        $"you may not start the flow {flow}, so you cannot save a job that starts it", "run.flow", new JsonObject { ["flow"] = flow });
    public static JobDefinitionException PermissionEscalation(IReadOnlyList<string> permissions) => new(403, "permission_escalation",
        $"the job grants permissions you do not hold: {string.Join(", ", permissions)}", "permissions", new JsonObject { ["permissions"] = Strings(permissions) });

    public static JsonObject IssueJson(JobIssue i) => new() { ["code"] = i.Code, ["field"] = i.Field, ["message"] = i.Message, ["severity"] = i.Severity };

    public static JsonObject ProblemJson(YamlProblem e)
    {
        var o = new JsonObject { ["line"] = e.Line, ["column"] = e.Column, ["code"] = e.Code, ["message"] = e.Message };
        if (e.Field != null) o["field"] = e.Field;
        return o;
    }
}
