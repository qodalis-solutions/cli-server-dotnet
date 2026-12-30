using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>A small JSON Schema check for the answers of <see cref="AiService.CompleteAsync"/> (type, properties, required, items, enum, const, bounds, additionalProperties): the reason an answer does not fit, or null.</summary>
public static class AiJsonSchema
{
    private static string TypeOf(JsonNode? value) => value switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        JsonValue v when v.TryGetValue<bool>(out _) => "boolean",
        JsonValue v when v.TryGetValue<string>(out _) => "string",
        JsonValue v when NumberOf(v) is not null => "number",
        JsonValue => "null",
        _ => "object",
    };

    private static double? NumberOf(JsonNode? value) => value is JsonValue v
        ? v.TryGetValue<double>(out var d) ? d : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<decimal>(out var m) ? (double)m : null
        : null;

    private static bool MatchesType(JsonNode? value, string type) => type == "integer"
        ? NumberOf(value) is { } n && n == Math.Floor(n) && !double.IsInfinity(n)
        : TypeOf(value) == type;

    private static string Show(JsonNode? value) => value is null ? "null" : value.ToJsonString();

    /// <summary>The reason <paramref name="value"/> does not fit <paramref name="schema"/> (a path and what is wrong), or null when it does.</summary>
    public static string? Problem(JsonNode? schema, JsonNode? value, string path = "$")
    {
        if (schema is not JsonObject s) return null;
        if (s["type"] is { } t)
        {
            var types = t is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").ToList() : [t.GetValue<string>()];
            if (!types.Any(x => MatchesType(value, x))) return $"{path}: expected {string.Join(" or ", types)}, got {TypeOf(value)}";
        }
        if (s["enum"] is JsonArray allowed && !allowed.Any(e => Show(e) == Show(value))) return $"{path}: not one of the allowed values";
        if (s.ContainsKey("const") && Show(s["const"]) != Show(value)) return $"{path}: not the allowed value";
        if (NumberOf(value) is { } n)
        {
            if (NumberOf(s["minimum"]) is { } min && n < min) return $"{path}: below {Show(s["minimum"])}";
            if (NumberOf(s["maximum"]) is { } max && n > max) return $"{path}: above {Show(s["maximum"])}";
        }
        if (value is JsonValue sv && sv.TryGetValue<string>(out var text))
        {
            if (NumberOf(s["minLength"]) is { } minLength && text.Length < minLength) return $"{path}: shorter than {Show(s["minLength"])}";
            if (NumberOf(s["maxLength"]) is { } maxLength && text.Length > maxLength) return $"{path}: longer than {Show(s["maxLength"])}";
        }
        if (value is JsonArray list)
        {
            if (NumberOf(s["minItems"]) is { } minItems && list.Count < minItems) return $"{path}: fewer than {Show(s["minItems"])} items";
            if (NumberOf(s["maxItems"]) is { } maxItems && list.Count > maxItems) return $"{path}: more than {Show(s["maxItems"])} items";
            if (s["items"] is { } items)
                for (var i = 0; i < list.Count; i++)
                    if (Problem(items, list[i], $"{path}[{i}]") is { } problem) return problem;
        }
        if (value is JsonObject obj)
        {
            if (s["required"] is JsonArray required)
                foreach (var key in required.Select(r => r?.GetValue<string>() ?? ""))
                    if (!obj.ContainsKey(key)) return $"{path}: missing {key}";
            var properties = s["properties"] as JsonObject;
            foreach (var (key, item) in obj)
            {
                if (properties is not null && properties.ContainsKey(key))
                {
                    if (Problem(properties[key], item, $"{path}.{key}") is { } problem) return problem;
                }
                else if (s["additionalProperties"] is JsonValue ap && ap.TryGetValue<bool>(out var allowedMore) && !allowedMore) return $"{path}: unexpected {key}";
            }
        }
        return null;
    }
}
