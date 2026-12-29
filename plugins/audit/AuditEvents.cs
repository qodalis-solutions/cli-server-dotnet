using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Audit;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class AuditEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(AuditEvents).Assembly.GetName().Name!;

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add("audit:recorded", "An entry was written to the audit log", "Audit", audience: QdEventAudienceSpec.WithPermission("audit:read"), triggers: false,
            schema: QdEventPolicy.Fields("id", "event", "username", "details", "userId", "actor", "actorId", "target", "properties", "metadata"));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
