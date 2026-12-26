using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Admin;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class AdminEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(AdminEvents).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("log:entry", "A server log line was captured", "Admin", audience: CliEventAudienceSpec.WithPermission("logs:read"), local: true, triggers: false,
            schema: CliEventPolicy.Fields("level", "message", "source", "copy", "instanceId"), sample: Sample("""{"level":"information","message":"started"}"""))
        .Add("log:remote", "A warning or error line of another copy of the server, forwarded so the logs page shows it with the copy's name (at most 20 per second per copy)", "Admin", audience: CliEventAudienceSpec.Internal, triggers: false, history: false)
        .Add("console:extensions-changed", "A Console plugin was installed, updated or removed", "Admin", audience: CliEventAudienceSpec.WithPermission("admin:access"), schema: CliEventPolicy.Fields("action", "name", "version:string", "id"))
        .Add("dashboard:extensions-changed", "The old name of console:extensions-changed, still published for older Consoles", "Admin", audience: CliEventAudienceSpec.WithPermission("admin:access"), schema: CliEventPolicy.Fields("action", "name", "version:string", "id"))
        .Add("server:plugins-changed", "A server plugin was installed, updated or removed", "Admin", audience: CliEventAudienceSpec.WithPermission("admin:access"), local: true, schema: CliEventPolicy.Fields("action", "name", "version:string", "id"));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
