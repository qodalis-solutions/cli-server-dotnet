using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.Tasks;

/// <summary>A refusal of the tasks plugin as the status and code of its API (<c>not_found</c>, <c>forbidden</c>, <c>invalid_field</c>, ...).</summary>
public sealed class TasksPortException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// The members of a tasks project, for a plugin that makes a flow which creates tasks (the site plugin's "Create a task" button): resolve it from DI (<c>GetService&lt;ITasksMembers&gt;()</c>,
/// null without the tasks plugin). The caller is a person: only an admin of the project may change its members, and adding a flow needs <c>flows:read</c>.
/// </summary>
public interface ITasksMembers
{
    /// <summary>The members of a project (by key or id) as <c>{ items: [{ kind, subjectId, name, role }], total }</c>; 404 when the caller cannot see the project.</summary>
    Task<JsonObject> GetMembersAsync(string? userId, string? userName, Func<string, bool> can, string project, CancellationToken cancellationToken = default);

    /// <summary>Replaces the members of a project with <c>{ members: [{ kind, subjectId, role }] }</c>.</summary>
    Task<JsonObject> SetMembersAsync(string? userId, string? userName, Func<string, bool> can, string project, JsonObject members, CancellationToken cancellationToken = default);
}
