using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Services;

/// <summary>
/// The state and rules of one protocol v2 events socket (contract 3A.4), apart from the socket itself: the subscriptions, what a client
/// frame answers, and which subscriptions an event type matches. The limits on size and rate are the socket's.
/// </summary>
public sealed partial class EventSocketProtocol
{
    /// <summary>Subscriptions a socket may hold.</summary>
    public const int MaxSubscriptions = 32;

    /// <summary>Patterns in one subscription.</summary>
    public const int MaxPatterns = 16;

    private readonly Dictionary<string, string[]> _subs = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    [GeneratedRegex(@"^(\*|[A-Za-z][\w.-]*:\*|[A-Za-z][\w.:-]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex PatternRegex();

    /// <summary>How many subscriptions are held.</summary>
    public int Count
    {
        get { lock (_lock) return _subs.Count; }
    }

    /// <summary>The server frames (JSON objects) a client frame causes.</summary>
    public IReadOnlyList<JsonObject> Handle(string text)
    {
        static JsonObject[] Error(string code, string message, string? id = null)
        {
            var frame = new JsonObject { ["op"] = "error", ["code"] = code, ["message"] = message };
            if (id != null) frame["id"] = id;
            return [frame];
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return Error("bad_frame", "a frame is a JSON object");
        }
        if (parsed is not JsonObject frameObject) return Error("bad_frame", "a frame is a JSON object");

        var id = frameObject["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var idText) && idText.Length is >= 1 and <= 64 ? idText : null;
        var op = frameObject["op"] is JsonValue opValue && opValue.TryGetValue<string>(out var opText) ? opText : null;
        switch (op)
        {
            case "ping":
                return [new JsonObject { ["op"] = "pong" }];
            case "subscribe":
            {
                if (id == null) return Error("bad_frame", "id is 1 to 64 characters");
                if (frameObject["patterns"] is not JsonArray patterns || patterns.Count == 0 || patterns.Count > MaxPatterns)
                    return Error("bad_pattern", $"patterns is a list of 1 to {MaxPatterns}", id);
                var list = new List<string>();
                foreach (var item in patterns)
                {
                    if (item is not JsonValue v || !v.TryGetValue<string>(out var pattern) || pattern.Length > 100 || !PatternRegex().IsMatch(pattern))
                        return Error("bad_pattern", "a pattern is an event type, `namespace:*` or `*`", id);
                    list.Add(pattern);
                }
                lock (_lock)
                {
                    if (!_subs.ContainsKey(id) && _subs.Count >= MaxSubscriptions) return Error("too_many_subscriptions", $"at most {MaxSubscriptions} subscriptions", id);
                    var kept = list.Distinct(StringComparer.Ordinal).ToArray();
                    _subs[id] = kept;
                    return [new JsonObject { ["op"] = "subscribed", ["id"] = id, ["patterns"] = new JsonArray(kept.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()) }];
                }
            }
            case "unsubscribe":
                if (id == null) return Error("bad_frame", "id is 1 to 64 characters");
                lock (_lock) _subs.Remove(id);
                return [new JsonObject { ["op"] = "unsubscribed", ["id"] = id }];
            default:
                return Error("bad_frame", "unknown op");
        }
    }

    /// <summary>The ids of the subscriptions an event type matches, in subscription order.</summary>
    public IReadOnlyList<string> Matching(string type)
    {
        lock (_lock) return [.. _subs.Where(s => s.Value.Any(p => QdEventPattern.Matches(type, p))).Select(s => s.Key)];
    }

    /// <summary>The distinct patterns this socket holds, over all its subscriptions.</summary>
    public IReadOnlyList<string> Patterns()
    {
        lock (_lock) return [.. _subs.Values.SelectMany(p => p).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>All subscription ids (v2 frames for events that matched no pattern are not sent; this is for the connections list).</summary>
    public IReadOnlyList<string> Ids()
    {
        lock (_lock) return [.. _subs.Keys];
    }
}
