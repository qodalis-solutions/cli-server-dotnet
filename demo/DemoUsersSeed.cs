using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Plugin.Users.Services;
using Qodalis.Cli.Plugin.Users.Stores;

namespace Qodalis.Cli.Demo;

/// <summary>
/// The people of the example flows' tasks: the groups <c>finance</c> and <c>it</c>, and the users <c>ann</c> (finance) and <c>bob</c> (it), both with the
/// demo-only password <c>demo</c>; <c>root</c> joins both groups next to <c>admin</c>. The users plugin keeps its data in memory here, so this runs on every start.
/// </summary>
public sealed class DemoUsersSeed(UsersBootstrapService bootstrap, IUserStore users, IGroupStore groups, AuthService auth) : IHostedService
{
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
