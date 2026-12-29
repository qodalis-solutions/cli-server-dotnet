using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Tests;

/// <summary>The shared vectors of the events transport and the event model (<c>2026-12-25-events-cache-vectors.json</c>), loaded from the test assembly.</summary>
public static class EventsVectors
{
    public const string File = "2026-12-25-events-cache-vectors.json";
    private static JsonObject? _loaded;

    public static JsonObject Load()
    {
        lock (typeof(EventsVectors))
        {
            if (_loaded != null) return _loaded;
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors." + File) ?? throw new FileNotFoundException(File);
            return _loaded = JsonNode.Parse(stream)!.AsObject();
        }
    }

    public static JsonArray Section(string name) => (JsonArray)Load()[name]!;

    /// <summary>A vector value <c>{ "$repeat": [text, n] }</c> stands for the text repeated n times.</summary>
    public static JsonNode? Expand(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o when o.Count == 1 && o["$repeat"] is JsonArray r:
                return JsonValue.Create(string.Concat(Enumerable.Repeat((string)r[0]!, (int)r[1]!)));
            case JsonObject o:
            {
                var copy = new JsonObject();
                foreach (var (k, v) in o) copy[k] = Expand(v);
                return copy;
            }
            case JsonArray a:
                return new JsonArray([.. a.Select(Expand)]);
            default:
                return node?.DeepClone();
        }
    }

    public static QdEventAudienceSpec? SpecOf(JsonNode? node) => node == null ? null : QdEventAudienceSpec.FromJson(node);
}
