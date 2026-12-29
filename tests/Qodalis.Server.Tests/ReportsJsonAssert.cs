using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests;

/// <summary>Deep comparison of JSON values for the reports tests.</summary>
internal static class ReportsJsonAssert
{
    /// <summary>Deep equality of two JSON values; numbers compare by value (<c>1</c> equals <c>1.0</c>), objects ignore key order.</summary>
    public static void Equal(JsonNode? expected, JsonNode? actual, string path = "$")
    {
        // values built in code hold CLR numbers, parsed ones JSON elements: compare both as parsed
        expected = expected == null ? null : JsonNode.Parse(expected.ToJsonString());
        actual = actual == null ? null : JsonNode.Parse(actual.ToJsonString());
        AssertParsed(expected, actual, path);
    }

    private static void AssertParsed(JsonNode? expected, JsonNode? actual, string path)
    {
        if (expected == null || actual == null)
        {
            Assert.True(expected == null && actual == null, $"{path}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}");
            return;
        }
        switch (expected)
        {
            case JsonObject eo:
            {
                var ao = Assert.IsAssignableFrom<JsonObject>(actual);
                Assert.True(eo.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(ao.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal)),
                    $"{path}: keys [{string.Join(",", eo.Select(p => p.Key))}] vs [{string.Join(",", ao.Select(p => p.Key))}]");
                foreach (var (k, v) in eo) AssertParsed(v, ao[k], $"{path}.{k}");
                break;
            }
            case JsonArray ea:
            {
                var aa = Assert.IsAssignableFrom<JsonArray>(actual);
                Assert.True(ea.Count == aa.Count, $"{path}: {ea.Count} items expected, got {aa.Count}: {aa.ToJsonString()}");
                for (var i = 0; i < ea.Count; i++) AssertParsed(ea[i], aa[i], $"{path}[{i}]");
                break;
            }
            default:
            {
                var ev = expected.GetValue<JsonElement>();
                var av = actual.GetValue<JsonElement>();
                Assert.True(ev.ValueKind == av.ValueKind || (ev.ValueKind is JsonValueKind.True or JsonValueKind.False && av.ValueKind is JsonValueKind.True or JsonValueKind.False), $"{path}: expected {ev}, got {av}");
                if (ev.ValueKind == JsonValueKind.Number) Assert.True(ev.GetDouble() == av.GetDouble(), $"{path}: expected {ev}, got {av}");
                else Assert.True(ev.ToString() == av.ToString(), $"{path}: expected {ev}, got {av}");
                break;
            }
        }
    }
}
