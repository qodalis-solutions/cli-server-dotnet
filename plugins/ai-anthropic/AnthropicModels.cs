using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Ai.Anthropic;

/// <summary>
/// The capability table of the Anthropic provider: what the models are known to do, keyed by model id. The values come from the Claude API documentation as read on 2026-12-30 (models overview, pricing and
/// prompt caching, effort, structured outputs, vision and PDF pages), the same as the Node server's table; the Models API (<c>GET /v1/models</c>) lists which ids a key can use and the real limits, and
/// <see cref="AnthropicProvider.ModelsAsync"/> lets its numbers win over the ones here. Prices are per million tokens, in USD.
/// </summary>
public static class AnthropicModels
{
    private const long M = 1_000_000;
    private const long K = 1_000;

    /// <param name="Id">The id; a dated snapshot of it (<c>&lt;id&gt;-20251001</c>) matches too.</param>
    /// <param name="Reasoning">Thinks adaptively and takes an effort level (<c>thinking: { type: 'adaptive' }</c>, <c>output_config.effort</c>).</param>
    /// <param name="CacheRead">Reading from the cache costs this much per million tokens (0.1x the input price, 0.05x or 0.025x on some models).</param>
    private sealed record Row(string Id, string Title, long ContextWindow, long MaxOutput, bool Reasoning, double Input, double Output, double CacheRead)
    {
        public Regex Pattern { get; } = new($"^{Regex.Escape(Id)}(?:-\\d{{8}})?$", RegexOptions.CultureInvariant);
    }

    /// <summary>Prices: pricing and prompt-caching pages. A 5-minute cache write costs 1.25x the input price. Claude Haiku 5.5 is "from" $0.10 / $0.50 (more beyond 100K tokens of prompt).</summary>
    private static readonly Row[] Rows =
    [
        new("claude-fable-5-2", "Claude Fable 5.2", M, 128 * K, true, 8, 40, 0.2),
        new("claude-fable-5-1", "Claude Fable 5.1", M, 128 * K, true, 10, 50, 0.25),
        new("claude-fable-5", "Claude Fable 5", M, 128 * K, true, 10, 50, 1),
        new("claude-opus-5-6", "Claude Opus 5.6", M, 128 * K, true, 4, 20, 0.2),
        new("claude-opus-5-5", "Claude Opus 5.5", M, 128 * K, true, 4, 20, 0.2),
        new("claude-opus-5", "Claude Opus 5", M, 128 * K, true, 5, 25, 0.5),
        new("claude-opus-4-8", "Claude Opus 4.8", M, 128 * K, true, 5, 25, 0.5),
        new("claude-opus-4-7", "Claude Opus 4.7", M, 128 * K, true, 5, 25, 0.5),
        new("claude-opus-4-6", "Claude Opus 4.6", M, 128 * K, true, 5, 25, 0.5),
        // Extended thinking only (a fixed budget): not the adaptive thinking this provider asks for
        new("claude-opus-4-5", "Claude Opus 4.5", 200 * K, 64 * K, false, 5, 25, 0.5),
        new("claude-sonnet-5-6", "Claude Sonnet 5.6", M, 128 * K, true, 2, 10, 0.1),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", M, 128 * K, true, 2, 10, 0.1),
        new("claude-sonnet-5", "Claude Sonnet 5", M, 128 * K, true, 2, 10, 0.2),
        new("claude-sonnet-4-6", "Claude Sonnet 4.6", M, 128 * K, true, 3, 15, 0.3),
        new("claude-haiku-5-5", "Claude Haiku 5.5", M, 128 * K, true, 0.1, 0.5, 0.01),
        new("claude-haiku-4-5", "Claude Haiku 4.5", 200 * K, 64 * K, false, 1, 5, 0.1),
    ];

    private static AiCapabilities CapabilitiesOf(Row row) => new()
    {
        Tools = true,
        ParallelTools = true,
        Streaming = true,
        Images = true,
        Files = true,
        Reasoning = row.Reasoning,
        StructuredOutput = true,
        PromptCaching = true,
        ContextWindow = row.ContextWindow,
        MaxOutput = row.MaxOutput,
        Prices = new AiPrices { Input = row.Input, Output = row.Output, CacheRead = row.CacheRead, CacheWrite = Math.Round(row.Input * 1.25, 6), Currency = "USD" },
    };

    private static Row? RowOf(string id) => Rows.FirstOrDefault(r => r.Pattern.IsMatch(id));

    /// <summary>The capabilities the table gives a model id, null for an id it does not know.</summary>
    public static AiCapabilities? Capabilities(string id) => RowOf(id) is { } row ? CapabilitiesOf(row) : null;

    /// <summary>The title the table gives a model id.</summary>
    public static string? Title(string id) => RowOf(id)?.Title;

    /// <summary>Every model of the table (what <c>ModelsAsync</c> offers when the API cannot list).</summary>
    public static IReadOnlyList<AiModelInfo> All() => [.. Rows.Select(r => new AiModelInfo { Id = r.Id, Title = r.Title, Capabilities = CapabilitiesOf(r), Listed = "table" })];

    private static long? Positive(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) && d > 0 ? (long)d : null;

    private static bool Supported(JsonObject api, string name) => api["capabilities"] is JsonObject c && c[name] is JsonObject o && o["supported"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>What a model the table does not know gets: no tools (so it cannot be the assistant model until an administrator adds it by hand), what the API says about images, PDFs and structured outputs.</summary>
    public static AiCapabilities Unknown(JsonObject api) => new()
    {
        Tools = false,
        ParallelTools = false,
        Streaming = true,
        Images = Supported(api, "image_input"),
        Files = Supported(api, "pdf_input"),
        Reasoning = false,
        StructuredOutput = Supported(api, "structured_outputs"),
        PromptCaching = false,
        ContextWindow = Positive(api["max_input_tokens"]) ?? 200 * K,
        MaxOutput = Positive(api["max_tokens"]) ?? 4096,
    };

    /// <summary>A model of the API list with its capabilities: the table's, its numbers replaced by the API's where it gives them.</summary>
    public static AiModelInfo FromApi(JsonObject api)
    {
        var id = api["id"]!.GetValue<string>();
        var known = Capabilities(id);
        AiCapabilities capabilities;
        if (known is not null)
        {
            known.ContextWindow = Positive(api["max_input_tokens"]) ?? known.ContextWindow;
            known.MaxOutput = Positive(api["max_tokens"]) ?? known.MaxOutput;
            capabilities = known;
        }
        else capabilities = Unknown(api);
        var display = api["display_name"] is JsonValue d && d.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        return new AiModelInfo { Id = id, Title = display ?? Title(id) ?? id, Capabilities = capabilities, Listed = "api" };
    }
}
