using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Users.Services;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class UsersEventDeclarations
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(UsersEventDeclarations).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("user:created", "A user was created", "Users", "users:read", sample: Sample("""{"userId":"u1","username":"ann"}"""))
        .Add("user:updated", "A user's profile, password, state or groups changed", "Users", "users:read", sample: Sample("""{"userId":"u1","username":"ann"}"""))
        .Add("user:deleted", "A user was deleted", "Users", "users:read", sample: Sample("""{"userId":"u1","username":"ann"}"""))
        .Add("group:created", "A group was created", "Users", "groups:read", sample: Sample("""{"group":"editors"}"""))
        .Add("group:updated", "A group was changed", "Users", "groups:read", sample: Sample("""{"group":"editors"}"""))
        .Add("group:deleted", "A group was deleted", "Users", "groups:read", sample: Sample("""{"group":"editors"}"""))
        .Add("token:created", "An API token was created", "Users", "tokens:read", sample: Sample("""{"tokenId":"t1","name":"ci","userId":"u1"}"""))
        .Add("token:revoked", "An API token was revoked", "Users", "tokens:read", sample: Sample("""{"tokenId":"t1","name":"ci","userId":"u1"}"""))
        .Add("session:opened", "A user signed in", "Users", "sessions:read", sample: Sample("""{"userId":"u1","username":"ann","sessionId":"s1"}"""))
        .Add("session:closed", "A session ended (sign-out, expiry or kick)", "Users", "sessions:read", sample: Sample("""{"userId":"u1","username":"ann","sessionId":"s1"}"""));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
