using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class MessagingEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(MessagingEvents).Assembly.GetName().Name!;

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add("messaging:status", "A message changed status (queued, sent, delivered, bounced, ...)", "Messaging", audience: QdEventAudienceSpec.WithPermission("messaging:read"), schema: QdEventPolicy.Fields("id", "channel", "status"), sample: Sample("""{"id":"m1","channel":"email","status":"sent"}"""))
        // Every copy reads the stored providers again at once (contract 35.7); the one-minute reload stays as the safety net. Never shown to a socket, never kept, not a flow trigger
        .Add(ProvidersChangedEvent, "A stored provider was created, changed or deleted: every copy reads the providers again (the one-minute reload stays as the safety net)", "Messaging", audience: QdEventAudienceSpec.Internal, triggers: false, history: false,
            schema: QdEventPolicy.Fields("id"), sample: Sample("""{"id":"smtp"}"""));

    public const string ProvidersChangedEvent = "messaging:providers-changed";

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
