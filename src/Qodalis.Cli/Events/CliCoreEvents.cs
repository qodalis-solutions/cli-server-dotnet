using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Events;

/// <summary>The events the server itself publishes (the catalog's <c>core</c> source).</summary>
internal static class CliCoreEvents
{
    public const string Source = "core";

    private static CliEventAudienceSpec P(string permission) => CliEventAudienceSpec.WithPermission(permission);

    private static JsonObject F(params string[] names) => CliEventPolicy.Fields(names);

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("command:executed", "A command ran through /execute, /execute/stream or an MCP command tool", "Commands", audience: P("audit:read"), triggers: false,
            schema: F("command", "success", "durationMs", "userId", "actor"),
            sample: JsonNode.Parse("""{"command":"echo","success":true,"durationMs":12,"userId":"u1"}""")!.AsObject())
        .Add("fs:changed", "A file or folder changed through the filesystem API or MCP", "Files", audience: P("files:read"),
            schema: F("action", "path", "newPath", "actor"),
            sample: JsonNode.Parse("""{"action":"upload","path":"/docs/a.txt"}""")!.AsObject())
        .Add("config:changed", "A setting changed (API, config command or MCP)", "Config", audience: P("config:read"),
            schema: F("provider", "section", "keys", "version", "requiresRestart", "store", "user", "origin"),
            sample: JsonNode.Parse("""{"provider":"server","section":"general","keys":["name"],"version":3,"requiresRestart":false}""")!.AsObject())
        // Narrowed at each publish to the notification's own user or permission; the personalizer only rewrites the message
        .Add("notification:changed", "A system notification was added, changed, read, dismissed or resolved", "Server", audience: CliEventAudienceSpec.Authenticated,
            schema: F("action", "id", "key", "item", "unreadCount"),
            sample: JsonNode.Parse("""{"action":"created","id":"n_1","key":"restart-required"}""")!.AsObject())
        .Add("server:restart-required", "A change needs a restart of the server to take effect", "Server", audience: P("admin:access"), local: true,
            schema: F("pending"),
            sample: JsonNode.Parse("""{"pending":[]}""")!.AsObject())
        // Every copy reloads the custom types on it; never shown to a socket, never kept
        .Add("events:types-changed", "The custom event types changed; every copy reads them again", "Events", audience: CliEventAudienceSpec.Internal, triggers: false, history: false,
            schema: F(),
            sample: new JsonObject())
        // Every copy says what it runs, its health and its event numbers (contract 29.1); the other copies keep the last one for 2 minutes; never shown to a socket, never kept
        .Add("server:heartbeat", "A copy of the server says what it runs, its health and its event numbers (every 15 seconds, on a shared transport): the other copies keep the last one for 2 minutes", "Server", audience: CliEventAudienceSpec.Internal, triggers: false, history: false,
            schema: F(), sample: new JsonObject())
        // A warning or error line of another copy, forwarded to the logs page (contract 29.1); declared here so no copy treats it as an undeclared type, never shown to a socket, never kept
        .Add("log:remote", "A warning or error line of another copy of the server, forwarded so the logs page shows it with the copy's name (at most 20 per second per copy)", "Server", audience: CliEventAudienceSpec.Internal, triggers: false, history: false)
        // A pause or resume on the RabbitMQ transport: the other copies read the group states again at once; never shown to a socket, never kept
        .Add("events:group-changed", "An event group was paused or resumed (RabbitMQ): the other copies read the group states again at once", "Events", audience: CliEventAudienceSpec.Internal, triggers: false, history: false,
            schema: F("group", "state"),
            sample: JsonNode.Parse("""{"group":"flows.triggers","state":"paused"}""")!.AsObject())
        // Entries of the cache were deleted or replaced: the other copies drop them (a store that is not shared announces its explicit deletes, the Redis hybrid its memory in front; contract 35.3);
        // declared by the core, never shown to a socket, never kept, not a flow trigger; reserved (nobody publishes it by hand, a flow cannot): only the cache and the Redis cache plugin do
        .Add("cache:invalidated", "Entries of the cache were deleted or replaced: the other copies drop them (a store that is not shared announces its explicit deletes, the Redis hybrid its memory in front)", "Cache", audience: CliEventAudienceSpec.Internal, triggers: false, history: false,
            schema: F("origin", "namespace", "keys", "tags", "prefixes", "all", "pending"),
            sample: JsonNode.Parse("""{"origin":"instance-1","namespace":"users","keys":["users:principal:s1"]}""")!.AsObject())
        // Another copy changed a secret: this copy reads the vault again (the name and what happened, never a value); never shown to a socket, never kept
        .Add("secrets:changed", "A secret was set or deleted, or a mount of an external backend was created, changed or removed (kind mount): the other copies read the vault again (the name, never the value)", "Secrets", audience: CliEventAudienceSpec.Internal, triggers: false, history: false,
            schema: F("name", "change", "origin"),
            sample: JsonNode.Parse("""{"name":"db:password","change":"set","kind":"value","origin":"instance-1"}""")!.AsObject())
        // A secret expired, is overdue for rotation or is due soon: once for each change of its state (the name and the state, never the value)
        .Add("secrets:expiring", "A secret expired, is overdue for rotation or is due soon: published once for each change of its state (the name and the state, never the value)", "Secrets", audience: P("secrets:admin"), triggers: false,
            schema: F("name", "status", "at"),
            sample: JsonNode.Parse("""{"name":"prod/db/password","status":"due_soon","at":"2026-12-28T12:00:00.000Z"}""")!.AsObject())
        .Add("connections:changed", "A connection was created, changed, deleted or became the default: the other copies read the connections again (the name, never a value)", "Connections", audience: CliEventAudienceSpec.Internal, triggers: false, history: false,
            schema: F("name", "change", "origin"),
            sample: JsonNode.Parse("""{"name":"main","change":"updated","origin":"instance-1"}""")!.AsObject())
        .Add("server:restarting", "The server accepted a restart and is shutting down", "Server", audience: P("admin:access"),
            schema: F("by", "pending", "mode"),
            sample: JsonNode.Parse("""{"by":"root","pending":[],"mode":"supervisor"}""")!.AsObject());
}
