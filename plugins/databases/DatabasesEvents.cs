using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Databases;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class DatabasesEvents
{
    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("databases:migration-run", "A migration run (up or down) finished", "Databases", "databases:read", sample: Sample("""{"database":"main","run":"r1","direction":"up","status":"completed","count":2}"""));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
