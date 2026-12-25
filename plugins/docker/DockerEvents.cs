using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class DockerEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(DockerEvents).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("docker:operation", "A long-running Docker operation (compose up, pull, ...) changed state", "Docker", audience: CliEventAudienceSpec.WithPermission("docker:read"),
            schema: CliEventPolicy.Fields("id", "kind", "title", "state", "startedAt", "finishedAt", "progress", "message", "error", "log", "user", "host", "result"));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
