using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Users;

/// <summary>
/// The flow step <c>users.notify</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the users plugin does not reference flows): tells people through the
/// server's notifications. The people are the actors of the tasks for people: named users (id or name), the members of groups (as of now) and, for a permission, everyone who
/// holds it through a group. One notification per flow step: a second run updates it for the people it names. The flow must grant <c>users:read</c>.
/// </summary>
public sealed class UsersFlowSteps(Func<IUserStore> users, Func<IGroupStore> groups, Func<IQdNotifications?> notifications) : IFlowStepProvider
{
    private const string ReadPermission = "users:read";

    public string PluginId => "users";

    public IEnumerable<FlowStepType> Steps => [Notify];

    private FlowStepType Notify => new()
    {
        Type = "users.notify",
        Title = "Notify a user or a group",
        Group = "Users",
        Icon = "🔔",
        Description = "Sends a notification to the named users, the members of the named groups and the holders of a permission (resolved when the step runs). Only they see it in the Console.",
        Ports = ["out"],
        RequiredPermissions = [ReadPermission],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["actors"] = new JsonObject
                {
                    ["type"] = "object", ["title"] = "Who", ["description"] = "users (ids or names), groups and permission",
                    ["properties"] = new JsonObject
                    {
                        ["users"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("users", allowCustom: true) },
                        ["groups"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("groups") },
                        ["permission"] = new JsonObject { ["type"] = "string", ["format"] = "permission", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("permissions", allowCustom: true) },
                    },
                },
                ["title"] = new JsonObject { ["type"] = "string", ["title"] = "Title" },
                ["message"] = new JsonObject { ["type"] = "string", ["title"] = "Message", ["format"] = "multiline" },
                ["link"] = new JsonObject { ["type"] = "string", ["title"] = "Link", ["description"] = "A Console path or an http(s) URL" },
            },
            ["required"] = new JsonArray("actors", "title"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["count"] = new JsonObject { ["type"] = "integer" } } },
        Execute = ExecuteAsync,
    };

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        if (!ctx.Caller.Can(ReadPermission)) throw new FlowStepException("permission_denied", $"needs {ReadPermission}");
        var service = notifications() ?? throw new FlowStepException("step_unavailable", "the server has no notifications service");
        var given = ctx.Config["actors"];
        var actors = FlowActors.FromJson(given);
        if (given is not JsonObject || actors == null || actors.IsEmpty || FlowActorRules.Validate(given, "actors").Count > 0)
            throw new FlowStepException("config_error", "actors must name users, groups or a permission");
        var wanted = new List<string>();
        void Add(string id)
        {
            if (!wanted.Contains(id, StringComparer.Ordinal)) wanted.Add(id);
        }
        var all = (await users().GetUsersAsync()).Where(u => !u.Disabled).ToList();
        foreach (var name in actors.Users ?? [])
            if (all.FirstOrDefault(u => u.Id == name || string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase)) is { } user) Add(user.Id);
        var wantedGroups = (actors.Groups ?? []).Select(g => g.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        if (wantedGroups.Count > 0)
            foreach (var u in all)
                if (u.Groups.Any(g => wantedGroups.Contains(g.ToLowerInvariant()))) Add(u.Id);
        if (!string.IsNullOrEmpty(actors.Permission))
        {
            var holding = (await groups().GetGroupsAsync()).Where(g => QdPermissionMatcher.HasPermission(g.Permissions, actors.Permission)).Select(g => g.Name.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            foreach (var u in all)
                if (u.Groups.Any(g => holding.Contains(g.ToLowerInvariant()))) Add(u.Id);
        }
        if (wanted.Count == 0) return FlowStepResult.Next("out", new JsonObject { ["count"] = 0 });
        try
        {
            service.Notify(new QdNotificationInput
            {
                Key = $"flows:{ctx.Flow.Id}:{ctx.NodeId}", Kind = "flows.notify", Severity = "info", Title = Cut(Text(ctx.Config["title"]), 200), Message = Cut(Text(ctx.Config["message"]), 2000),
                Link = Text(ctx.Config["link"]) is { Length: > 0 } link ? link : null, AudienceUsers = wanted,
                Data = new JsonObject { ["flowId"] = ctx.Flow.Id, ["flowName"] = ctx.Flow.Name, ["runId"] = ctx.RunId, ["nodeId"] = ctx.NodeId },
            });
        }
        catch (ArgumentException ex)
        {
            throw new FlowStepException("step_error", ex.Message);
        }
        return FlowStepResult.Next("out", new JsonObject { ["count"] = wanted.Count });
    }
}
