using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The JSON of the records: camelCase keys, nothing for a null, compact text with non-ASCII letters written as they are (what the Node server writes).</summary>
public static class AiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>The compact JSON of a node; a number that is not finite is written as null (JSON has no NaN).</summary>
    public static string Text(JsonNode? node) => node is null ? "null" : node.ToJsonString(Options);

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;

    public static JsonObject ToObject<T>(T value) => JsonSerializer.SerializeToNode(value, Options)!.AsObject();

    /// <summary>A copy of the node that JSON can carry: a number that is not finite (NaN, the infinities) becomes null, as <c>JSON.stringify</c> writes it. Never throws.</summary>
    public static JsonNode? Sanitize(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Sanitize(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Sanitize)]),
        JsonValue v when v.TryGetValue<double>(out var d) && !double.IsFinite(d) => null,
        JsonValue v when v.TryGetValue<float>(out var f) && !float.IsFinite(f) => null,
        _ => node.DeepClone(),
    };

    /// <summary>The node of a stored JSON text; <paramref name="fallback"/> when the text is empty or broken.</summary>
    public static JsonNode? Parse(string? text, JsonNode? fallback = null)
    {
        if (string.IsNullOrEmpty(text)) return fallback;
        try
        {
            return JsonNode.Parse(text) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    public static T? Parse<T>(string? text) where T : class
    {
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(text, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
