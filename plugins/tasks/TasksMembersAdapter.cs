using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Tasks;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>What another plugin asks of the tasks plugin about the members of a project (<see cref="ITasksMembers"/>): the person's own rights decide, as for the API.</summary>
internal sealed class TasksMembersAdapter(TasksService service) : ITasksMembers
{
    private static TasksCaller CallerOf(string? userId, string? userName, Func<string, bool> can) => new() { UserId = userId, UserName = userName ?? userId, Can = can };

    private static async Task<JsonObject> Port(Func<Task<JsonObject>> work)
    {
        try
        {
            return await work();
        }
        catch (TasksException ex)
        {
            throw new TasksPortException(ex.Status, ex.Code, ex.Message);
        }
    }

    public Task<JsonObject> GetMembersAsync(string? userId, string? userName, Func<string, bool> can, string project, CancellationToken cancellationToken = default) =>
        Port(() => service.GetMembersAsync(CallerOf(userId, userName, can), project));

    public Task<JsonObject> SetMembersAsync(string? userId, string? userName, Func<string, bool> can, string project, JsonObject members, CancellationToken cancellationToken = default) =>
        Port(() => service.SetMembersAsync(CallerOf(userId, userName, can), project, members));
}
