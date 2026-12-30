using Qodalis.Server.Abstractions.Security;
using Qodalis.Server.Security;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Plugin.Users;

/// <summary>
/// The groups as the admin plugin's setup wizard sees them (<see cref="IQdGroupDirectory"/>; the admin plugin does not reference this one). A grant goes
/// through <see cref="UsersService.UpdateGroupAsync"/> as the signed-in caller, so every rule of the group routes holds (permission to grant, the admin group).
/// </summary>
internal sealed class UsersGroupDirectory(UsersService users, IUserStore userStore, IGroupStore groupStore, UsersModuleOptions options) : IQdGroupDirectory
{
    public bool ReadOnly => options.GroupsReadOnly;

    public string ReadOnlyMessage => Controllers.UsersApiFilterAttribute.GroupsReadOnlyMessage;

    private static QdDirectoryGroup Of(Group g) => new(g.Name, g.Description, [.. g.Permissions], g.BuiltIn);

    public async Task<IReadOnlyList<QdDirectoryGroup>> ListGroupsAsync() => [.. (await groupStore.GetGroupsAsync()).Select(Of)];

    public async Task<QdDirectoryGroup?> GetGroupAsync(string name) => await groupStore.GetGroupAsync(name) is { } group ? Of(group) : null;

    public async Task AddPermissionsAsync(string groupName, IReadOnlyList<string> permissions, QdPrincipal caller)
    {
        try
        {
            // The static admin (no stored account) is only a name for the audit entry, as on the Node server
            var user = (string.IsNullOrEmpty(caller.UserId) ? null : await userStore.GetUserAsync(caller.UserId)) ?? new User { Id = caller.UserId, Name = caller.UserName };
            var context = new UsersAuthContext { User = user, Permissions = [.. caller.Permissions], SessionId = caller.SessionId ?? $"setup-{caller.UserId}" };
            var group = await users.GetGroupOrThrowAsync(groupName);
            var merged = group.Permissions.Concat(permissions).Distinct(StringComparer.Ordinal).ToList();
            if (merged.Count == group.Permissions.Count) return;
            await users.UpdateGroupAsync(group.Name, new UpdateGroupDto { Permissions = merged }, context);
        }
        catch (UsersApiException ex)
        {
            throw new QdGroupDirectoryException(ex.StatusCode, ex.Message);
        }
    }
}
