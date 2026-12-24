using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class DockerEvents
{
    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("docker:operation", "A long-running Docker operation (compose up, pull, ...) changed state", "Docker", "docker:read");

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
