using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Users.Services;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class UsersEventDeclarations
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(UsersEventDeclarations).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("user:created", "A user was created", "Users", audience: CliEventAudienceSpec.WithPermission("users:read"), schema: SCHEMA_USERS, sample: Sample("""{"userId":"u1","username":"ann"}"""))
        .Add("user:updated", "A user's profile, password, state or groups changed", "Users", audience: CliEventAudienceSpec.WithPermission("users:read"), schema: SCHEMA_USERS, sample: Sample("""{"userId":"u1","username":"ann"}"""))
        .Add("user:deleted", "A user was deleted", "Users", audience: CliEventAudienceSpec.WithPermission("users:read"), schema: SCHEMA_USERS, sample: Sample("""{"userId":"u1","username":"ann"}"""))
        .Add("group:created", "A group was created", "Users", audience: CliEventAudienceSpec.WithPermission("groups:read"), schema: SCHEMA_GROUPS, sample: Sample("""{"group":"editors"}"""))
        .Add("group:updated", "A group was changed", "Users", audience: CliEventAudienceSpec.WithPermission("groups:read"), schema: SCHEMA_GROUPS, sample: Sample("""{"group":"editors"}"""))
        .Add("group:deleted", "A group was deleted", "Users", audience: CliEventAudienceSpec.WithPermission("groups:read"), schema: SCHEMA_GROUPS, sample: Sample("""{"group":"editors"}"""))
        .Add("token:created", "An API token was created", "Users", audience: CliEventAudienceSpec.PermissionOrUser("tokens:read"), schema: SCHEMA_TOKENS, sample: Sample("""{"tokenId":"t1","name":"ci","userId":"u1"}"""))
        .Add("token:revoked", "An API token was revoked", "Users", audience: CliEventAudienceSpec.PermissionOrUser("tokens:read"), schema: SCHEMA_TOKENS, sample: Sample("""{"tokenId":"t1","name":"ci","userId":"u1"}"""))
        .Add("session:opened", "A user signed in", "Users", audience: CliEventAudienceSpec.WithPermission("sessions:read"), schema: SCHEMA_SESSIONS, sample: Sample("""{"userId":"u1","username":"ann","sessionId":"s1"}"""))
        .Add("session:closed", "A session ended (sign-out, expiry or kick)", "Users", audience: CliEventAudienceSpec.WithPermission("sessions:read"), schema: SCHEMA_SESSIONS, sample: Sample("""{"userId":"u1","username":"ann","sessionId":"s1"}"""))
        .Add("session-kicked", "A user's session was revoked: that user's sockets are told and closed", "Users", audience: CliEventAudienceSpec.UserOnly, triggers: false,
            schema: CliEventPolicy.Fields("data"), sample: Sample("""{"data":{"sessionId":"s1","reason":"revoked"}}"""));

    private static readonly JsonObject SCHEMA_USERS = CliEventPolicy.Fields("userId", "username", "actor");
    private static readonly JsonObject SCHEMA_GROUPS = CliEventPolicy.Fields("group", "actor");
    private static readonly JsonObject SCHEMA_TOKENS = CliEventPolicy.Fields("tokenId", "name", "userId", "actor");
    private static readonly JsonObject SCHEMA_SESSIONS = CliEventPolicy.Fields("userId", "username", "sessionId");

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
