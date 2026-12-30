using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Mcp;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>One topic of the operator guide.</summary>
public sealed class AiGuideTopic
{
    public string Topic { get; set; } = "";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>What a built-in tool gave: its text, whether it failed and (for <c>tools_search</c>) the names to add to the conversation's loaded tools.</summary>
public sealed record AiBuiltinResult(string Text, bool IsError, IReadOnlyList<string>? Loaded = null);

/// <summary>
/// The tools the plugin gives the model itself (spec section 4.5): <c>tools_search</c>, <c>guide_search</c> and <c>guide_read</c>. They are not server tools (they are not registered with the
/// tool service, so the MCP endpoint does not list them); their class is read. <c>assistant-guide.json</c> is a byte copy of the Node plugin's.
/// </summary>
public static class AiBuiltinTools
{
    /// <summary>The most tools <c>tools_search</c> answers with, and the most a conversation keeps loaded.</summary>
    public const int ToolsSearchLimit = 8;

    public const int MaxLoadedTools = 40;

    /// <summary>The guide bundled with the plugin.</summary>
    public static readonly IReadOnlyList<AiGuideTopic> BundledGuide = LoadGuide();

    private static List<AiGuideTopic> LoadGuide()
    {
        using var stream = typeof(AiBuiltinTools).Assembly.GetManifestResourceStream("assistant-guide.json") ?? throw new InvalidOperationException("assistant-guide.json is not embedded");
        return JsonSerializer.Deserialize<List<AiGuideTopic>>(stream, AiJson.Options)!;
    }

    private static QdToolInfo Info(string name, string description, JsonObject properties, params string[] required) =>
        new(name, description, McpSchema.Object(properties, required), [], McpToolAnnotations.ReadOnly, "ai", false);

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public static readonly IReadOnlyList<QdToolInfo> Tools =
    [
        Info("tools_search", "Finds tools of this server by words of their name, description or plugin, and adds them to your tool list from the next step. Use it when the tool you need is not in your list.",
            new JsonObject { ["query"] = Prop("string", "Words to look for"), ["limit"] = Prop("integer", $"The most tools to return (default {ToolsSearchLimit})") }, "query"),
        Info("guide_search", "Searches the operator guide (how to do common requests on this server) for words; returns the matching topics.", new JsonObject { ["query"] = Prop("string", "Words to look for") }, "query"),
        Info("guide_read", "Reads one topic of the operator guide by its topic id.", new JsonObject { ["topic"] = Prop("string", "The topic id from guide_search") }, "topic"),
    ];

    public static readonly IReadOnlyList<string> Names = [.. Tools.Select(t => t.Name)];

    private static string[] Words(string text) => text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The tools matching at least one of the words, the ones matching most words first, then by name; at most <paramref name="limit"/>.</summary>
    public static List<QdToolInfo> SearchTools(string query, int limit, IEnumerable<QdToolInfo> visible)
    {
        var wanted = Words(query);
        return [.. visible
            .Select(t => (Score: wanted.Count(w => $"{t.Name} {t.Description} {t.Provider}".ToLowerInvariant().Contains(w, StringComparison.Ordinal)), Tool: t))
            .Where(s => s.Score > 0).OrderByDescending(s => s.Score).ThenBy(s => s.Tool.Name, StringComparer.Ordinal).Take(limit).Select(s => s.Tool)];
    }

    /// <summary>The conversation's loaded tools after <paramref name="found"/> were loaded: the newest last, the least recently used dropped past 40.</summary>
    public static List<string> MergeLoaded(IEnumerable<string> loaded, IReadOnlyList<string> found)
    {
        var next = loaded.Where(n => !found.Contains(n)).Concat(found).ToList();
        return next.Count > MaxLoadedTools ? next[(next.Count - MaxLoadedTools)..] : next;
    }

    private static AiBuiltinResult Error(string text) => new(text, true);

    private static string? Str(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;

    /// <summary>Runs a built-in tool. <paramref name="visible"/> is what the person may use and the settings allow (what <c>tools_search</c> searches).</summary>
    public static AiBuiltinResult Run(string name, JsonObject args, IEnumerable<QdToolInfo> visible, IReadOnlyList<AiGuideTopic> guide)
    {
        var query = Str(args, "query") ?? "";
        switch (name)
        {
            case "tools_search":
                {
                    if (query.Length == 0) return Error("Invalid arguments for tool tools_search: argument 'query' must be a non-empty string");
                    var limit = (double)ToolsSearchLimit;
                    if (args.ContainsKey("limit"))
                    {
                        var given = NumberOf(args["limit"]);
                        if (given is not { } d || Math.Floor(d) != d || d < 1) return Error("Invalid arguments for tool tools_search: argument 'limit' must be a positive integer");
                        limit = d;
                    }
                    var found = SearchTools(query, (int)Math.Min(limit, 20), visible);
                    if (found.Count == 0) return new($"No tool matches \"{query}\".", false, []);
                    var text = string.Join("\n\n", found.Select(t => $"{t.Name} ({t.Provider})\n{t.Description}\nArguments: {AiJson.Text(t.InputSchema)}"));
                    return new(text, false, [.. found.Select(t => t.Name)]);
                }
            case "guide_search":
                {
                    if (query.Length == 0) return Error("Invalid arguments for tool guide_search: argument 'query' must be a non-empty string");
                    var wanted = Words(query);
                    var hits = guide.Select(g =>
                    {
                        var hay = $"{g.Topic} {g.Title} {g.Text}".ToLowerInvariant();
                        return (Score: wanted.Count(w => hay.Contains(w, StringComparison.Ordinal)), Mentions: wanted.Sum(w => Count(hay, w)), Topic: g);
                    }).Where(h => h.Score > 0).OrderByDescending(h => h.Score).ThenByDescending(h => h.Mentions).ThenBy(h => h.Topic.Topic, StringComparer.Ordinal).Take(5).ToList();
                    return new(hits.Count > 0 ? string.Join("\n", hits.Select(h => $"{h.Topic.Topic}: {h.Topic.Title}")) : $"No topic of the guide matches \"{query}\".", false);
                }
            case "guide_read":
                {
                    var topic = Str(args, "topic") ?? "";
                    if (topic.Length == 0) return Error("Invalid arguments for tool guide_read: argument 'topic' must be a non-empty string");
                    var found = guide.FirstOrDefault(g => g.Topic == topic);
                    return found is not null ? new($"{found.Title}\n\n{found.Text}", false) : Error($"Unknown topic: {topic}. Topics: {string.Join(", ", guide.Select(g => g.Topic))}");
                }
            default: return Error(AiSentences.UnknownTool);
        }
    }

    private static double? NumberOf(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        var element = JsonSerializer.SerializeToElement(v);
        return element.ValueKind == JsonValueKind.Number ? element.GetDouble() : null;
    }

    private static int Count(string text, string word)
    {
        var n = 0;
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + word.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
