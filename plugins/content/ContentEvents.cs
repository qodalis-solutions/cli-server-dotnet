using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Content;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class ContentEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(ContentEvents).Assembly.GetName().Name!;

    /// <summary>Published after every change, so every copy of the server drops its cached public answers.</summary>
    public const string Changed = "content:changed";

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add(Changed, "Content changed (an article, category or comment): cached public answers are dropped", "Content", audience: QdEventAudienceSpec.Internal, triggers: false,
            schema: QdEventPolicy.Fields("kind", "action", "slug"),
            sample: JsonNode.Parse("""{"kind":"article","action":"publish","slug":"hello"}""")!.AsObject());
}

/// <summary>The tag every cached public answer carries.</summary>
internal static class ContentCacheTags
{
    public const string Articles = "content:articles";
}
