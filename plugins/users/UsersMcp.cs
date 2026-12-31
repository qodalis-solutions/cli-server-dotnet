using System.Text.Json.Nodes;
using Qodalis.Server.Controllers;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;

namespace Qodalis.Server.Plugin.Users;

/// <summary>
/// The accounts as three read-only tools: <c>users_list</c>, <c>users_get</c> and <c>users_groups</c>. They read the same directory as <c>GET /users</c>, <c>GET /users/{id}/permissions</c> and <c>GET /groups</c>, with the permission those routes
/// need for reading (<c>users:read</c>; the member counts of the groups need it too). An account is shown as an explicit list of fields: never its credentials, sessions, API tokens, free <c>data</c> or home folder.
/// </summary>
public sealed class UsersMcpToolProvider(UsersService users) : IMcpToolProvider
{
    private static readonly string[] Read = [UsersPermissions.UsersRead];

    public string? Feature => "users";

    private static readonly JsonObject ListSchema = McpSchema.Object(new JsonObject
    {
        ["q"] = McpSchema.Limited(McpSchema.Property("string", "Text to look for in the name, email and groups"), maxLength: 200),
        ["page"] = McpSchema.Limited(McpSchema.Property("integer", "Page, from 1", 1), minimum: 1),
        ["size"] = McpSchema.Limited(McpSchema.Property("integer", "Rows per page (1-100)", 20), minimum: 1, maximum: 100),
    });

    private static readonly JsonObject GetSchema = McpSchema.Object(new JsonObject { ["user"] = McpSchema.Limited(McpSchema.Property("string", "The name or the id of the account"), maxLength: 200) }, "user");

    /// <summary>An account as the tools show it.</summary>
    private static JsonObject AccountOf(User u)
    {
        var o = new JsonObject
        {
            ["id"] = u.Id, ["name"] = u.Name, ["email"] = u.Email, ["groups"] = new JsonArray([.. u.Groups.Select(g => (JsonNode)g)]), ["disabled"] = u.Disabled,
        };
        if (u.LastLoginAt is { } at) o["lastSignIn"] = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return o;
    }

    private static McpToolResult Ok(JsonObject value) => McpToolResult.Ok(value.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), value);

    private static long Int(JsonObject args, string key, long fallback) => McpSchema.GetInt64(args, key) is { } v ? v : fallback;

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "users_list",
                Description = "Lists the accounts of this server (name, email, groups, disabled, last sign-in), filtered by text",
                InputSchema = ListSchema,
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = async (args, _, _) =>
                {
                    // These tools refuse a value outside their limits themselves: the shared validator does not enforce them (shell_run clamps)
                    if (McpSchema.CheckLimits("users_list", ListSchema, args) is { } tooBig) return McpToolResult.Error(tooBig);
                    var page = (int)Math.Clamp(Int(args, "page", 1), 1, int.MaxValue);
                    var size = (int)Math.Clamp(Int(args, "size", 20), 1, 100);
                    var q = McpSchema.GetString(args, "q");
                    var all = (await users.ListUsersAsync(null, null, null))
                        .Where(u => QdListPage.Matches(q, [u.Name, u.Email, .. u.Groups])).OrderBy(u => QdListPage.Key(u.Name), StringComparer.Ordinal).ToList();
                    var found = QdListPage.Of(all, page, size);
                    return Ok(new JsonObject { ["items"] = new JsonArray([.. found.Items.Select(u => (JsonNode)AccountOf(u))]), ["total"] = found.Total });
                },
            },
            new()
            {
                Name = "users_get",
                Description = "One account by its name or id: groups and the permissions they give",
                InputSchema = GetSchema,
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = async (args, _, _) =>
                {
                    if (McpSchema.CheckLimits("users_get", GetSchema, args) is { } tooBig) return McpToolResult.Error(tooBig);
                    var key = McpSchema.GetString(args, "user")?.Trim() ?? "";
                    if (key.Length == 0) return McpToolResult.Error("Invalid arguments for tool users_get: argument 'user' must be a non-empty string");
                    var user = await users.FindUserAsync(key);
                    if (user is null) return McpToolResult.Error("user not found");
                    var account = AccountOf(user);
                    account["permissions"] = new JsonArray([.. (await users.GetUserPermissionsAsync(user)).Permissions.Select(p => (JsonNode)p)]);
                    return Ok(account);
                },
            },
            new()
            {
                Name = "users_groups",
                Description = "Lists the groups with their description, permissions and number of members",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = async (_, _, _) =>
                {
                    var groups = (await users.ListGroupsAsync(true)).OrderBy(g => QdListPage.Key(g.Name), StringComparer.Ordinal).ToList();
                    var items = groups.Select(g =>
                    {
                        var o = new JsonObject { ["name"] = g.Name };
                        if (!string.IsNullOrEmpty(g.Description)) o["description"] = g.Description;
                        o["permissions"] = new JsonArray([.. g.Permissions.Select(p => (JsonNode)p)]);
                        o["memberCount"] = g.MemberCount ?? 0;
                        return (JsonNode)o;
                    });
                    return Ok(new JsonObject { ["items"] = new JsonArray([.. items]), ["total"] = groups.Count });
                },
            },
        ];
        return Task.FromResult(tools);
    }
}
