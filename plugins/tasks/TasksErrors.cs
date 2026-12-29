using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>
/// An error of the tasks API: <see cref="Status"/> is the HTTP status, <see cref="Code"/> the <c>error</c> of the answer (<c>{ error, message, field? }</c>),
/// <see cref="Details"/> the extra members the code carries (<c>task</c>, <c>project</c>, ...), merged into the answer.
/// </summary>
public sealed class TasksException(int status, string code, string message, string? field = null, JsonObject? details = null) : Exception(message)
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

    /// <summary>Signed in but without <c>tasks:use</c>, or a role too low for a project the caller can see.</summary>
    public static TasksException Forbidden(string permission) => new(403, "forbidden", $"requires {permission}", null, new JsonObject { ["permission"] = permission });

    /// <summary>What the caller may not see and what does not exist answer alike: the same body, whatever it was.</summary>
    public static TasksException NotFound() => new(404, "not_found", "not found");

    public static TasksException InvalidField(string field, string message) => new(400, "invalid_field", message, field);

    public static TasksException InvalidRequest(string message) => new(400, "invalid_request", message);

    public static TasksException Conflict(JsonObject details) => new(409, "conflict", "it was changed by someone else", null, details);

    /// <summary>A task was written into a status that was deleted meanwhile.</summary>
    public static TasksException StatusGone() => new(409, "conflict", "the status was deleted meanwhile: pick another one", "statusId");

    public static TasksException KeyTaken(string key) => new(409, "key_taken", $"the project key {key} is taken", "key");

    public static TasksException NameTaken(string field, string name) => new(409, "name_taken", $"the name {name} is taken", field);

    /// <summary>A flow made as many tasks as it may in one run or in an hour.</summary>
    public static TasksException LimitReached(string message) => new(429, "limit_reached", message);

    public static TasksException Archived() => new(409, "project_archived", "the project is archived: unarchive it to change it");

    public static TasksException LastOfCategory(string code, string message) => new(409, "last_of_category", message, null, new JsonObject { ["rule"] = code });

    public static TasksException TooLarge() => new(413, "too_large", "the body is too large");

    public static TasksException InvalidJson() => new(400, "invalid_json", "the body is not valid JSON");
}

/// <summary>The store refused a project whose key is taken.</summary>
public sealed class KeyTakenException(string key) : Exception($"the project key {key} is taken")
{
    public string Key { get; } = key;
}

/// <summary>A task was written into a status that does not exist (any more) in its project: the write is refused and rolled back.</summary>
public sealed class StatusGoneException(string statusId) : Exception($"the status {statusId} does not exist")
{
    public string StatusId { get; } = statusId;
}

/// <summary>The store refused a label whose name is in use in its project (two writes of one name at the same moment).</summary>
public sealed class NameTakenException(string name) : Exception($"the name {name} is taken")
{
    public string Name { get; } = name;
}
