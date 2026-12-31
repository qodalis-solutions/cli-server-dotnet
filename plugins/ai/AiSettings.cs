using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The settings of the ai plugin (spec section 4.1) read from the stored values.</summary>
public sealed class AiSettings
{
    /// <summary>The name of the connection (kind <c>ai</c>); empty: none chosen.</summary>
    public string Connection { get; init; } = "";

    public string Model { get; init; } = "";
    public string SmallModel { get; init; } = "";
    public string Effort { get; init; } = "medium";

    /// <summary>Models the person added by hand (they replace the ones of the same id).</summary>
    public IReadOnlyList<AiModelInfo> Models { get; init; } = [];

    public string Database { get; init; } = "";
    public string Instructions { get; init; } = "";
    public IReadOnlyList<string> Tools { get; init; } = [];
    public IReadOnlyList<string> Exclude { get; init; } = [];
    public IReadOnlyList<string> AlwaysAsk { get; init; } = ["plugins_install", "plugins_update"];
    public bool Shell { get; init; }
    public int MaxSteps { get; init; } = 25;
    public long DailyTokensPerUser { get; init; } = 2_000_000;
    public long MonthlyTokens { get; init; }
    public int RetentionDays { get; init; } = 90;

    private static readonly string[] Flags = ["tools", "parallelTools", "streaming", "images", "files", "reasoning", "structuredOutput", "promptCaching"];

    public static AiSettings Read(QdStoredConfigProvider p)
    {
        int Whole(string key, int fallback, int min, int max)
        {
            var n = p.Number(key, fallback);
            return n >= min && n <= max ? (int)Math.Floor(n) : fallback;
        }
        long Big(string key, long fallback)
        {
            var n = p.Number(key, fallback);
            return n >= 0 && n <= long.MaxValue / 2 ? (long)Math.Floor(n) : fallback;
        }
        var effort = p.Text("effort");
        return new AiSettings
        {
            Connection = p.Text("connection"),
            Model = p.Text("model"),
            SmallModel = p.Text("smallModel"),
            Effort = effort is "off" or "low" or "medium" or "high" ? effort : "medium",
            Models = ReadModels(p.GetValue("settings", "models")),
            Database = p.Text("database"),
            Instructions = p.Text("instructions"),
            Tools = p.List("tools"),
            Exclude = p.List("exclude"),
            AlwaysAsk = p.GetValue("settings", "alwaysAsk") is JsonArray ? p.List("alwaysAsk") : ["plugins_install", "plugins_update"],
            Shell = p.Flag("shell", false),
            MaxSteps = Whole("maxSteps", 25, 1, 200),
            DailyTokensPerUser = Big("dailyTokensPerUser", 2_000_000),
            MonthlyTokens = Big("monthlyTokens", 0),
            RetentionDays = Whole("retentionDays", 90, 0, 36500),
        };
    }

    /// <summary>The manual models of the setting <c>models</c> (a row that does not hold is left out).</summary>
    public static IReadOnlyList<AiModelInfo> ReadModels(JsonNode? value)
    {
        var list = new List<AiModelInfo>();
        if (value is not JsonArray rows) return list;
        foreach (var row in rows.OfType<JsonObject>())
            if (Problem(row) is null && ToModel(row) is { } model) list.Add(model);
        return list;
    }

    private static AiModelInfo? ToModel(JsonObject row)
    {
        var caps = row["capabilities"] as JsonObject;
        if (caps is null || row["id"] is not JsonValue id || !id.TryGetValue<string>(out var idText)) return null;
        var c = new AiCapabilities
        {
            Tools = Flag(caps, "tools"), ParallelTools = Flag(caps, "parallelTools"), Streaming = Flag(caps, "streaming"), Images = Flag(caps, "images"), Files = Flag(caps, "files"),
            Reasoning = Flag(caps, "reasoning"), StructuredOutput = Flag(caps, "structuredOutput"), PromptCaching = Flag(caps, "promptCaching"),
            ContextWindow = (long)Number(caps["contextWindow"])!.Value, MaxOutput = (long)Number(caps["maxOutput"])!.Value,
        };
        if (caps["prices"] is JsonObject prices) c.Prices = JsonSerializer.Deserialize<AiPrices>(prices.ToJsonString(), AiJson.Options);
        return new AiModelInfo { Id = idText, Title = row["title"] is JsonValue t && t.TryGetValue<string>(out var title) ? title : null, Capabilities = c, Listed = "manual" };
    }

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && (v.TryGetValue<double>(out var d) ? d : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : (double?)null) is { } n ? n : null;

    private static bool Flag(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Why a row of the setting <c>models</c> does not hold (null when it does).</summary>
    public static string? Problem(JsonObject row)
    {
        if (row["id"] is not JsonValue id || !id.TryGetValue<string>(out var text) || text.Trim().Length == 0) return "a model needs an id";
        if (row["capabilities"] is not JsonObject caps) return "a model needs capabilities";
        foreach (var flag in Flags)
            if (caps[flag] is not JsonValue v || !v.TryGetValue<bool>(out _)) return $"capabilities.{flag} must be true or false";
        foreach (var number in new[] { "contextWindow", "maxOutput" })
            if (Number(caps[number]) is not { } d || !(d > 0) || double.IsInfinity(d)) return $"capabilities.{number} must be a positive number";
        return null;
    }
}
