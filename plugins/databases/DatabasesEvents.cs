using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Databases;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class DatabasesEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(DatabasesEvents).Assembly.GetName().Name!;

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add("databases:migration-run", "A migration run (up or down) finished", "Databases", audience: QdEventAudienceSpec.WithPermission("databases:read"),
            schema: QdEventPolicy.Fields("database", "run", "direction", "status", "count", "error"), sample: Sample("""{"database":"main","run":"r1","direction":"up","status":"completed","count":2}"""));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
