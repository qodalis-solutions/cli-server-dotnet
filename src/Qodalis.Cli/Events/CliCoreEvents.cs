using System.Text.Json.Nodes;

namespace Qodalis.Cli.Events;

/// <summary>The events the server itself publishes (the catalog's <c>core</c> source).</summary>
internal static class CliCoreEvents
{
    public const string Source = "core";

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("command:executed", "A command ran through /execute, /execute/stream or an MCP command tool", "Commands", "audit:read",
            sample: JsonNode.Parse("""{"command":"echo","success":true,"durationMs":12,"userId":"u1"}""")!.AsObject())
        .Add("fs:changed", "A file or folder changed through the filesystem API or MCP", "Files", "files:read",
            sample: JsonNode.Parse("""{"action":"upload","path":"/docs/a.txt"}""")!.AsObject())
        .Add("config:changed", "A setting changed (API, config command or MCP)", "Config", "config:read",
            sample: JsonNode.Parse("""{"provider":"server","section":"general","keys":["name"],"version":3,"requiresRestart":false}""")!.AsObject())
        .Add("notification:changed", "A system notification was added, changed, read, dismissed or resolved", "Server",
            sample: JsonNode.Parse("""{"action":"created","id":"n_1","key":"restart-required"}""")!.AsObject())
        .Add("server:restart-required", "A change needs a restart of the server to take effect", "Server", "admin:access",
            sample: JsonNode.Parse("""{"pending":[]}""")!.AsObject())
        .Add("server:restarting", "The server accepted a restart and is shutting down", "Server", "admin:access");
}
