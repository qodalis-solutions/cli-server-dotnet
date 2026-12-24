using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Audit;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class AuditEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(AuditEvents).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("audit:recorded", "An entry was written to the audit log", "Audit", "audit:read");

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
