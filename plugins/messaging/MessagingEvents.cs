using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Messaging;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class MessagingEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(MessagingEvents).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("messaging:status", "A message changed status (queued, sent, delivered, bounced, ...)", "Messaging", audience: CliEventAudienceSpec.WithPermission("messaging:read"), schema: CliEventPolicy.Fields("id", "channel", "status"), sample: Sample("""{"id":"m1","channel":"email","status":"sent"}"""));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
