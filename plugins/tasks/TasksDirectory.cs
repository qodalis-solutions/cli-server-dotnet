using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>An account as the tasks plugin needs it: who they are and what they may do (the union of their groups' permissions).</summary>
public sealed record DirectoryUser(string Id, string Name, bool Disabled, IReadOnlyList<string> Groups, IReadOnlyList<string> Permissions)
{
    /// <summary>Whether the account holds a permission (its groups' permissions, <c>*</c> wildcards).</summary>
    public bool Holds(string permission) => QdPermissionMatcher.HasPermission(Permissions, permission);
}

/// <summary>What the users plugin knows that tasks need: the groups of an account, every account with its permissions, and the groups that exist.</summary>
public interface ITasksDirectory
{
    Task<IReadOnlyList<string>> GroupsOfAsync(string userId);

    Task<IReadOnlyList<DirectoryUser>> UsersAsync();

    Task<IReadOnlyList<string>> GroupNamesAsync();
}

/// <summary>The directory of the users plugin (its user and group stores), or null without that plugin.</summary>
internal sealed class UsersTasksDirectory(Qodalis.Server.Plugin.Users.Stores.IUserStore users, Qodalis.Server.Plugin.Users.Stores.IGroupStore groups) : ITasksDirectory
{
    public async Task<IReadOnlyList<string>> GroupsOfAsync(string userId) => (await users.GetUserAsync(userId))?.Groups ?? [];

    public async Task<IReadOnlyList<DirectoryUser>> UsersAsync()
    {
        var permissionsOf = (await groups.GetGroupsAsync()).GroupBy(g => g.Name.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Permissions);
        return [.. (await users.GetUsersAsync()).Select(u => new DirectoryUser(u.Id, u.Name, u.Disabled, [.. u.Groups],
            [.. u.Groups.SelectMany(g => permissionsOf.TryGetValue(g.ToLowerInvariant(), out var p) ? p : []).Distinct(StringComparer.Ordinal)]))];
    }

    public async Task<IReadOnlyList<string>> GroupNamesAsync() => [.. (await groups.GetGroupsAsync()).Select(g => g.Name)];
}
