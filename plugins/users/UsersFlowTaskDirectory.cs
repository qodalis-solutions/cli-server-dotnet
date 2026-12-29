using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Plugin.Users;

/// <summary>The accounts and groups of the users plugin as the flows plugin's tasks for people see them (<see cref="IFlowTaskDirectory"/>); the plugin does not reference this one.</summary>
internal sealed class UsersFlowTaskDirectory(IUserStore users) : IFlowTaskDirectory
{
    public async Task<IReadOnlyList<string>> GroupsOfAsync(string userIdOrName, CancellationToken cancellationToken = default) =>
        (await users.GetUserAsync(userIdOrName))?.Groups ?? [];

    public async Task<IReadOnlyList<string>> ResolvePeopleAsync(IReadOnlyList<string> names, IReadOnlyList<string> groups, CancellationToken cancellationToken = default)
    {
        var all = (await users.GetUsersAsync()).Where(u => !u.Disabled).ToList();
        var wanted = new List<string>();
        void Add(string id)
        {
            if (!wanted.Contains(id, StringComparer.Ordinal)) wanted.Add(id);
        }
        foreach (var name in names)
            if (all.FirstOrDefault(u => u.Id == name || string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase)) is { } user) Add(user.Id);
        var lower = groups.Select(g => g.ToLowerInvariant()).ToHashSet();
        if (lower.Count > 0)
            foreach (var u in all)
                if (u.Groups.Any(g => lower.Contains(g.ToLowerInvariant()))) Add(u.Id);
        return wanted;
    }
}
