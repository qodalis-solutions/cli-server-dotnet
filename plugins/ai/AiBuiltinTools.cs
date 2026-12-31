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
    /// <summary>The most tools <c>tools_search</c> answers with by default, and the most a conversation keeps loaded.</summary>
    public const int ToolsSearchLimit = 12;

    /// <summary>The most <c>tools_search</c> may be asked for.</summary>
    public const int ToolsSearchMax = 20;

    /// <summary>The characters of a tool's description in the answer of <c>tools_search</c>.</summary>
    public const int ToolsSearchDescription = 200;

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
        Info("tools_search", "Finds tools of this server by words of their name, description or plugin. The result lists their names and descriptions, and the tools are callable from your next step. Use it when the tool you need is not in your list.",
            new JsonObject { ["query"] = Prop("string", "Words to look for"), ["limit"] = Prop("integer", $"The most tools to return (default {ToolsSearchLimit})") }, "query"),
        Info("guide_search", "Searches the operator guide (how to do common requests on this server) for words; returns the matching topics.", new JsonObject { ["query"] = Prop("string", "Words to look for") }, "query"),
        Info("guide_read", "Reads one topic of the operator guide by its topic id.", new JsonObject { ["topic"] = Prop("string", "The topic id from guide_search") }, "topic"),
    ];

    public static readonly IReadOnlyList<string> Names = [.. Tools.Select(t => t.Name)];

    /// <summary>The words of a text: lower case, split on anything that is not a letter or a digit, the ones of one character dropped.</summary>
    private static string[] Words(string text) => [.. WordSplit.Split(text.ToLowerInvariant()).Where(w => w.Length >= 2)];

    private static readonly System.Text.RegularExpressions.Regex WordSplit = new(@"[^\p{L}\p{N}]+", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Words of a guide search: split on white space only, as the guide always did.</summary>
    private static string[] GuideWords(string text) => text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A word in its singular form: without its final <c>s</c> when it is longer than 3 characters (<c>sites</c> is <c>site</c>, <c>them</c> stays <c>them</c>).</summary>
    private static string Singular(string w) => w.Length > 3 && w.EndsWith('s') ? w[..^1] : w;

    /// <summary>The singular words of a text (the word rule of the query and of the descriptions).</summary>
    private static string[] SingularWords(string text) => [.. Words(text).Select(Singular)];

    /// <summary>The score of a tool for the words: per word 3 when it equals a segment of the name (split on <c>_</c>) or the provider id, else 1 when it equals a word of the description; whole words only, both sides singular.</summary>
    private static int ScoreOf(QdToolInfo tool, string[] wanted)
    {
        var segments = tool.Name.ToLowerInvariant().Split('_').Select(Singular).ToArray();
        var provider = Singular(tool.Provider.ToLowerInvariant());
        var description = SingularWords(tool.Description);
        var score = 0;
        foreach (var word in wanted.Select(Singular))
        {
            if (segments.Contains(word) || word == provider) score += 3;
            else if (description.Contains(word)) score += 1;
        }
        return score;
    }

    /// <summary>The tools matching at least one word of the query with their scores: the highest score first, then by name; at most <paramref name="limit"/>.</summary>
    public static List<(QdToolInfo Tool, int Score)> RankTools(string query, int limit, IEnumerable<QdToolInfo> visible)
    {
        var wanted = Words(query);
        return [.. visible.Select(t => (Tool: t, Score: ScoreOf(t, wanted))).Where(s => s.Score > 0)
            .OrderByDescending(s => s.Score).ThenBy(s => s.Tool.Name, StringComparer.Ordinal).Take(limit)];
    }

    /// <summary>The tools matching the query, best first; at most <paramref name="limit"/>.</summary>
    public static List<QdToolInfo> SearchTools(string query, int limit, IEnumerable<QdToolInfo> visible) => [.. RankTools(query, limit, visible).Select(s => s.Tool)];

    /// <summary>
    /// The guide topic that fits the person's message best: per word of the message (the word rules of <see cref="RankTools"/>) 3 when it equals the topic id or a word of its title, else 1 when it equals a word of the topic text
    /// (all in singular form); the best topic with a score of 3 or more (ties: topic id, ordinal), never <c>overview</c>.
    /// </summary>
    public static AiGuideTopic? PickGuideTopic(string message, IEnumerable<AiGuideTopic> guide)
    {
        var wanted = Words(message);
        (AiGuideTopic Topic, int Score)? best = null;
        foreach (var topic in guide)
        {
            if (topic.Topic == "overview") continue;
            var id = Singular(topic.Topic.ToLowerInvariant());
            var title = SingularWords(topic.Title);
            var text = SingularWords(topic.Text);
            var score = 0;
            foreach (var word in wanted.Select(Singular))
            {
                if (word == id || title.Contains(word)) score += 3;
                else if (text.Contains(word)) score += 1;
            }
            if (score < 3) continue;
            if (best is null || score > best.Value.Score || (score == best.Value.Score && string.CompareOrdinal(topic.Topic, best.Value.Topic.Topic) < 0)) best = (topic, score);
        }
        return best?.Topic;
    }

    /// <summary>The most tools the turn loads from the person's message before its first step, and the most of one area.</summary>
    public const int PreloadMax = 30;

    public const int PreloadAreaMax = 20;

    /// <summary>The provider id of the tools that are commands: they are not feature tools.</summary>
    public const string CommandsProvider = "commands";

    private static readonly System.Text.RegularExpressions.Regex Identifier = new("[a-z0-9_]+", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The tools a request needs, loaded before the first step, in this order, without duplicates, at most <see cref="PreloadMax"/>: the visible tools the picked guide topic names (whole identifiers, in order of first appearance);
    /// per area (the part of a tool name before the first <c>_</c>) a word of the message names (singular form) the visible tools of that area that are not commands, read-only first, then by name, at most <see cref="PreloadAreaMax"/>;
    /// the ranked matches with a score of 3 or more, at most 8.
    /// </summary>
    public static List<string> PreloadNames(string message, IEnumerable<QdToolInfo> visible, IReadOnlyList<AiGuideTopic> guide)
    {
        var candidates = visible.Where(t => !Names.Contains(t.Name)).ToList();
        var output = new List<string>();
        void Add(string name)
        {
            if (output.Count < PreloadMax && !output.Contains(name)) output.Add(name);
        }
        var names = candidates.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (PickGuideTopic(message, guide) is { } topic)
            foreach (System.Text.RegularExpressions.Match m in Identifier.Matches(topic.Text.ToLowerInvariant()))
                if (names.Contains(m.Value)) Add(m.Value);
        static string AreaOf(QdToolInfo t) => t.Name.ToLowerInvariant().Split('_')[0];
        var named = new HashSet<string>();
        foreach (var word in SingularWords(message))
        {
            if (!named.Add(word)) continue;
            var feature = candidates.Where(t => Singular(AreaOf(t)) == word && t.Provider != CommandsProvider)
                .OrderBy(t => t.Annotations?.ReadOnlyHint == true ? 0 : 1).ThenBy(t => t.Name, StringComparer.Ordinal).Take(PreloadAreaMax);
            foreach (var t in feature) Add(t.Name);
        }
        foreach (var r in RankTools(message, 8, candidates)) if (r.Score >= 3) Add(r.Tool.Name);
        return output;
    }

    /// <summary>The conversation's loaded tools after <paramref name="found"/> were loaded: the newest last, the least recently used dropped past 40.</summary>
    public static List<string> MergeLoaded(IEnumerable<string> loaded, IReadOnlyList<string> found)
    {
        var next = loaded.Where(n => !found.Contains(n)).Concat(found).ToList();
        return next.Count > MaxLoadedTools ? next[(next.Count - MaxLoadedTools)..] : next;
    }

    /// <summary>The conversation's loaded tools after the preload of a turn: the names not loaded yet are added at the end only while there is room (below 40); nothing is dropped.</summary>
    public static List<string> MergePreloaded(IEnumerable<string> loaded, IReadOnlyList<string> found)
    {
        var next = loaded.ToList();
        foreach (var name in found) if (next.Count < MaxLoadedTools && !next.Contains(name)) next.Add(name);
        return next;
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
                    var found = SearchTools(query, (int)Math.Min(limit, ToolsSearchMax), visible);
                    if (found.Count == 0) return new($"No tool matches \"{query}\". Try other words, or one word of the area (for example \"flows\").", false, []);
                    static string Cut(string d) => d.Length > ToolsSearchDescription ? d[..(ToolsSearchDescription - 1)] + "…" : d;
                    var lines = found.Select(t => $"{t.Name}: {Cut(t.Description)}");
                    return new(string.Join("\n", new[] { $"Found {found.Count} tools; they are in your list from your next step:" }.Concat(lines)), false, [.. found.Select(t => t.Name)]);
                }
            case "guide_search":
                {
                    if (query.Length == 0) return Error("Invalid arguments for tool guide_search: argument 'query' must be a non-empty string");
                    var wanted = GuideWords(query);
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
