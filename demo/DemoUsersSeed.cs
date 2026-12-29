using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Demo;

/// <summary>
/// The people of the example flows' tasks: the groups <c>finance</c> and <c>it</c>, and the users <c>ann</c> (finance) and <c>bob</c> (it), both with the
/// demo-only password <c>demo</c>; <c>root</c> joins both groups next to <c>admin</c>. The users plugin keeps its data in memory here, so this runs on every start.
/// </summary>
public sealed class DemoUsersSeed(UsersBootstrapService bootstrap, IUserStore users, IGroupStore groups, AuthService auth) : IHostedService
{
    /// <summary>
    /// The users are kept in memory and the tasks in the demo database: an account gets the same id on every start (a GUID made from its name), so the
    /// members, reporters and assignees the tasks keep still point at someone after a restart.
    /// </summary>
    public static string IdOf(string name)
    {
        var h = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"qd-demo-user:{name.ToLowerInvariant()}"))).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }

    private static readonly string[] TaskPermissions = ["admin:access", "commands:execute", "flows:read", "flows:tasks", "tasks:use"];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await bootstrap.EnsureSeededAsync();
        foreach (var name in new[] { "finance", "it" })
        {
            if (await groups.GetGroupAsync(name) != null) continue;
            await groups.CreateGroupAsync(new Group { Name = name, Description = $"Demo group for the example flows' tasks ({name})", Permissions = [.. TaskPermissions] });
        }

        foreach (var (name, group) in new[] { ("ann", "finance"), ("bob", "it") })
        {
            if (await users.GetUserAsync(name) != null) continue;
            var user = await users.CreateUserAsync(new CreateUserDto { Name = name, Email = $"{name}@demo.local", Groups = [group] });
            await auth.SetPasswordAsync(user.Id, "demo");
        }

        if (await users.GetUserAsync("root") is { } root)
        {
            var merged = root.Groups.Concat(["finance", "it"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (merged.Count != root.Groups.Count) await users.UpdateUserAsync(root.Id, new UpdateUserDto { Groups = merged });
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
