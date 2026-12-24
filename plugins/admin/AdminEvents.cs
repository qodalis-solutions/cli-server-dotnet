using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Admin;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class AdminEvents
{
    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("log:entry", "A server log line was captured", "Admin", "logs:read", sample: Sample("""{"level":"information","message":"started"}"""))
        .Add("console:extensions-changed", "A Console plugin was installed, updated or removed", "Admin", "admin:access")
        .Add("dashboard:extensions-changed", "The old name of console:extensions-changed, still published for older Consoles", "Admin", "admin:access")
        .Add("server:plugins-changed", "A server plugin was installed, updated or removed", "Admin", "admin:access");

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
