using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>Event types and patterns as broker routing keys, and events as CloudEvents 1.0 documents (the message body of the broker transports).</summary>
public static class CliEventWire
{
    public const string NotACloudEvent = "not a CloudEvents message";

    /// <summary>The routing key of an event on a topic exchange: its type with <c>:</c> replaced by <c>.</c>.</summary>
    public static string RoutingKey(string type) => type.Replace(':', '.');

    /// <summary>The binding key of a pattern: <c>*</c> is <c>#</c>, <c>ns:*</c> is <c>ns.#</c>, an exact type is its routing key.</summary>
    public static string BindingKey(string pattern)
    {
        if (pattern == "*") return "#";
        if (pattern.EndsWith(":*", StringComparison.Ordinal)) return $"{RoutingKey(pattern[..^2])}.#";
        return RoutingKey(pattern);
    }

    /// <summary>The audience as the document carries it (<c>qcliaudience</c>).</summary>
    public static JsonObject AudienceToJson(CliEventAudience audience)
    {
        var json = new JsonObject();
        if (audience.Permission != null) json["permission"] = audience.Permission;
        if (audience.UserId != null) json["userId"] = audience.UserId;
        if (audience.UserIds != null) json["userIds"] = new JsonArray([.. audience.UserIds.Select(u => (JsonNode?)JsonValue.Create(u))]);
        if (audience.Authenticated) json["authenticated"] = true;
        if (audience.Internal) json["internal"] = true;
        if (audience.Narrow is { } narrow)
        {
            var n = new JsonObject();
            if (narrow.UserIds != null) n["userIds"] = new JsonArray([.. narrow.UserIds.Select(u => (JsonNode?)JsonValue.Create(u))]);
            if (narrow.Permission != null) n["permission"] = narrow.Permission;
            json["narrow"] = n;
        }
        return json;
    }

    /// <summary>The audience of a <c>qcliaudience</c> object.</summary>
    public static CliEventAudience AudienceFromJson(JsonObject json)
    {
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static List<string>? List(JsonNode? n) => n is JsonArray a ? [.. a.Select(Text).OfType<string>()] : null;
        CliEventNarrowing? narrow = null;
        if (json["narrow"] is JsonObject n)
        {
            var users = List(n["userIds"]) ?? (Text(n["userId"]) is { } one ? [one] : null);
            narrow = new CliEventNarrowing(users, Text(n["permission"]));
        }
        return new CliEventAudience(
            Permission: Text(json["permission"]), UserId: Text(json["userId"]), UserIds: List(json["userIds"]),
            Authenticated: json["authenticated"] is JsonValue a && a.TryGetValue<bool>(out var auth) && auth,
            Internal: json["internal"] is JsonValue i && i.TryGetValue<bool>(out var inner) && inner,
            Narrow: narrow);
    }

    /// <summary>An event as a CloudEvents 1.0 structured JSON document. <c>local</c> is never sent.</summary>
    public static JsonObject ToCloudEvent(CliEvent e)
    {
        var doc = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = e.Id,
            ["type"] = e.Type,
            ["source"] = $"qcli/{e.Source}",
            ["time"] = FormatTime(e.Timestamp),
            ["datacontenttype"] = "application/json",
            ["data"] = DataToJson(e.Data),
            ["qcliaudience"] = AudienceToJson(e.Audience),
        };
        if (!string.IsNullOrEmpty(e.CorrelationId)) doc["qclicorrelationid"] = e.CorrelationId;
        if (!string.IsNullOrEmpty(e.CausationId)) doc["qclicausationid"] = e.CausationId;
        doc["qclihops"] = e.Hops;
        if (!string.IsNullOrEmpty(e.RequestedAt)) doc["qclirequestedat"] = e.RequestedAt;
        return doc;
    }

    private static readonly string[] TimeFormats = ["yyyy-MM-dd'T'HH:mm:ss.fff'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'"];

    /// <summary>The event of a CloudEvents document, or null (<see cref="NotACloudEvent"/>).</summary>
    public static CliEvent? FromCloudEvent(JsonNode? doc, DateTime? now = null)
    {
        static bool Text(JsonNode? n, out string text)
        {
            text = n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            return text.Length > 0;
        }
        if (doc is not JsonObject d) return null;
        if (!(Text(d["specversion"], out var spec) && spec == "1.0") || !Text(d["id"], out var id) || !Text(d["type"], out var type) || !Text(d["time"], out var time)) return null;
        if (!Text(d["source"], out var source) || !source.StartsWith("qcli/", StringComparison.Ordinal) || source.Length == "qcli/".Length) return null;
        if (d["data"] != null && d["data"] is not JsonObject) return null;
        if (d["qcliaudience"] != null && d["qcliaudience"] is not JsonObject) return null;
        if (d["qclicorrelationid"] != null && !Text(d["qclicorrelationid"], out _)) return null;
        if (d["qclicausationid"] != null && !Text(d["qclicausationid"], out _)) return null;
        var hops = 0;
        if (d["qclihops"] != null)
        {
            if (d["qclihops"] is not JsonValue hv || hv.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
            var number = hv.GetValue<System.Text.Json.JsonElement>().GetDouble();
            if (number < 0 || number != Math.Floor(number)) return null;
            // A chain longer than the limit is refused (and the cast below can never go negative)
            if (number > CliEventPolicy.MaxHops) return null;
            hops = (int)number;
        }
        // The exact form this contract writes (UTC, with or without milliseconds), not whatever the parser tolerates; a time more than 5 minutes ahead is no honest clock
        if (!DateTime.TryParseExact(time, TimeFormats, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)) return null;
        if (parsed > (now ?? DateTime.UtcNow).AddMinutes(5)) return null;
        var when = new DateTimeOffset(parsed, TimeSpan.Zero);
        var data = new Dictionary<string, object?>();
        foreach (var (key, value) in (d["data"] as JsonObject) ?? []) data[key] = value?.DeepClone();
        return new CliEvent
        {
            Id = id, Type = type, Timestamp = when.UtcDateTime, Data = data, Source = source["qcli/".Length..],
            Audience = d["qcliaudience"] is JsonObject a ? AudienceFromJson(a) : new CliEventAudience(),
            CorrelationId = Text(d["qclicorrelationid"], out var cor) ? cor : null,
            CausationId = Text(d["qclicausationid"], out var cau) ? cau : null,
            Hops = hops,
            // A delayed event released later: when it was asked for (contract 28.1); not an ISO time is left out
            RequestedAt = Text(d["qclirequestedat"], out var requested) && CliScheduledEvents.ParseRealIso(requested) is { } at ? CliScheduledEvents.Iso(at) : null,
        };
    }

    /// <summary>The event data as a JSON object (values of any kind).</summary>
    public static JsonObject DataToJson(IReadOnlyDictionary<string, object?> data)
    {
        var json = new JsonObject();
        foreach (var (key, value) in data)
            json[key] = value switch
            {
                null => null,
                JsonNode node => node.DeepClone(),
                System.Text.Json.JsonElement element => JsonNode.Parse(element.GetRawText()),
                _ => JsonSerializer.SerializeToNode(value, value.GetType(), CliEventPolicy.WireJson),
            };
        return json;
    }

    /// <summary>ISO 8601 UTC with milliseconds, e.g. <c>2026-11-06T10:15:00.000Z</c>.</summary>
    public static string FormatTime(DateTime timestamp) =>
        (timestamp.Kind == DateTimeKind.Local ? timestamp.ToUniversalTime() : timestamp)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
