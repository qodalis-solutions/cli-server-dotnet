using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Ai.OpenAi;

/// <summary>
/// The capability table of the OpenAI provider: what the models are known to do through Chat Completions, keyed by model id, the same as the Node server's. The values come from the OpenAI documentation as
/// read on 2026-12-30 (the model pages, the pricing page, the function calling, structured outputs and reasoning guides and the OpenAPI description of the API); <c>GET {baseUrl}/models</c> lists which
/// ids a key can use. Models documented as shut down are not in it. Prices are per million tokens in USD, the "short context" rates (a request of more than 272K input tokens costs more); caching is
/// automatic: cached input is billed at the cached rate and GPT-5.6 and later also write the cache by default (the "30m write" rate, 1.25x the input price). <c>ContextWindow</c> is the documented maximum
/// INPUT (the core fits the history at 70% of it), not the full window. A model the table does not know (a compatible endpoint's own ids, a model newer than the table) is listed with <c>tools</c> false
/// until an administrator adds it by hand.
/// </summary>
public static class OpenAiModels
{
    private const long K = 1_000;
    private const long Window = 1_050_000;

    /// <summary>The flag of a model that takes function calling in Chat Completions only with <c>reasoning_effort</c> set to <c>none</c> (GPT-6 Sol, GPT-6 Luna): <c>ToBody</c> sends it when tools are in the request.</summary>
    public const string ToolsNeedNoReasoning = "toolsNeedNoReasoning";

    /// <param name="Id">The id; a dated snapshot of it (<c>&lt;id&gt;-2026-04-23</c>) matches too.</param>
    /// <param name="ContextWindow">The documented maximum INPUT tokens of the model page (the full window minus the output), not the full window: the core fits the history at 70% of it.</param>
    /// <param name="Tools">Function calling through Chat Completions (GPT-6 Astra, GPT-6.1 Sol and GPT-6.1 Terra need the Responses API for it).</param>
    /// <param name="CacheRead">Cached input.</param>
    /// <param name="CacheWrite">Writing the cache (30 minutes): GPT-5.6 and later write it by default.</param>
    private sealed record Row(string Id, string Title, long ContextWindow, long MaxOutput, bool Reasoning, bool Tools, bool NeedsNoReasoning, bool Images, bool StructuredOutput, double Input, double Output, double CacheRead, double? CacheWrite)
    {
        public Regex Pattern { get; } = new($"^{Regex.Escape(Id)}(?:-\\d{{4}}-\\d{{2}}-\\d{{2}})?$", RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// A current model of the table. <paramref name="window"/> is the documented context window; the row's context is the documented maximum input of the model page (922,000 of 1.05M, 272,000 of 400K); a
    /// page that states none gets the window minus the maximum output, which is what every page that states one says.
    /// </summary>
    private static Row Modern(string id, string title, double input, double output, double cacheRead, long? window = null, long? maxInput = null, long? maxOutput = null, double? cacheWrite = null, bool tools = true, bool needsNoReasoning = false, bool reasoning = true)
    {
        var o = maxOutput ?? 128 * K;
        return new Row(id, title, maxInput ?? (window ?? Window) - o, o, reasoning, tools, needsNoReasoning, true, true, input, output, cacheRead, cacheWrite);
    }

    private static readonly Row[] Rows =
    [
        Modern("gpt-6.3-astra", "GPT-6.3 Astra", 8, 40, 0.4, maxInput: 922 * K, cacheWrite: 10),
        Modern("gpt-6.2-astra", "GPT-6.2 Astra", 8, 40, 0.4, maxInput: 922 * K, cacheWrite: 10),
        Modern("gpt-6-astra", "GPT-6 Astra", 10, 50, 1, maxInput: 922 * K, cacheWrite: 12.5, tools: false),
        Modern("gpt-6.2-sol", "GPT-6.2 Sol", 2, 10, 0.1, maxInput: 922 * K, cacheWrite: 2.5),
        Modern("gpt-6.1-sol", "GPT-6.1 Sol", 2, 10, 0.1, maxInput: 922 * K, cacheWrite: 2.5, tools: false),
        Modern("gpt-6-sol", "GPT-6 Sol", 2, 10, 0.2, maxInput: 922 * K, cacheWrite: 2.5, needsNoReasoning: true),
        Modern("gpt-6.1-terra", "GPT-6.1 Terra", 1, 5, 0.05, maxInput: 922 * K, cacheWrite: 1.25, tools: false),
        Modern("gpt-6-luna", "GPT-6 Luna", 0.1, 0.5, 0.01, maxInput: 922 * K, cacheWrite: 0.125, needsNoReasoning: true),
        Modern("gpt-5.6-sol", "GPT-5.6 Sol", 5, 30, 0.5, maxInput: 922 * K, cacheWrite: 6.25),
        Modern("gpt-5.6-terra", "GPT-5.6 Terra", 2, 12, 0.2, maxInput: 922 * K, cacheWrite: 2.5),
        Modern("gpt-5.6-luna", "GPT-5.6 Luna", 0.2, 1.2, 0.02, maxInput: 922 * K, cacheWrite: 0.25),
        Modern("gpt-5.5", "GPT-5.5", 5, 30, 0.5),
        Modern("gpt-5.4", "GPT-5.4", 2.5, 15, 0.25),
        Modern("gpt-5.4-mini", "GPT-5.4 mini", 0.75, 4.5, 0.075, window: 400 * K, maxInput: 272 * K),
        Modern("gpt-5.4-nano", "GPT-5.4 nano", 0.2, 1.25, 0.02, window: 400 * K, maxInput: 272 * K),
        Modern("gpt-5.2", "GPT-5.2", 1.75, 14, 0.175, window: 400 * K),
        Modern("gpt-5.1", "GPT-5.1", 1.25, 10, 0.125, window: 400 * K),
        // Without a reasoning step; 1,047,576 and 128,000 are the documented windows
        Modern("gpt-4.1", "GPT-4.1", 2, 8, 0.5, window: 1_047_576, maxOutput: 32_768, reasoning: false),
        Modern("gpt-4.1-mini", "GPT-4.1 mini", 0.4, 1.6, 0.1, window: 1_047_576, maxOutput: 32_768, reasoning: false),
        Modern("gpt-4o", "GPT-4o", 2.5, 10, 1.25, window: 128 * K, maxOutput: 16_384, reasoning: false),
        Modern("gpt-4o-mini", "GPT-4o mini", 0.15, 0.6, 0.075, window: 128 * K, maxOutput: 16_384, reasoning: false),
    ];

    private static AiCapabilities CapabilitiesOf(Row row) => new()
    {
        Tools = row.Tools,
        ParallelTools = row.Tools,
        Streaming = true,
        Images = row.Images,
        // A PDF goes in a `file` part, which the vision models take
        Files = row.Images,
        Reasoning = row.Reasoning,
        StructuredOutput = row.StructuredOutput,
        // The API caches a stable prefix by itself and reports it as cached tokens; this provider sends no cache marks
        PromptCaching = false,
        ContextWindow = row.ContextWindow,
        MaxOutput = row.MaxOutput,
        Prices = new AiPrices { Input = row.Input, Output = row.Output, CacheRead = row.CacheRead > 0 ? row.CacheRead : null, CacheWrite = row.CacheWrite is > 0 ? row.CacheWrite : null, Currency = "USD" },
        Extra = row.NeedsNoReasoning ? new Dictionary<string, JsonElement> { [ToolsNeedNoReasoning] = JsonSerializer.SerializeToElement(true) } : null,
    };

    private static Row? RowOf(string id) => Rows.FirstOrDefault(r => r.Pattern.IsMatch(id));

    /// <summary>The capabilities the table gives a model id, null for an id it does not know.</summary>
    public static AiCapabilities? Capabilities(string id) => RowOf(id) is { } row ? CapabilitiesOf(row) : null;

    /// <summary>The title the table gives a model id.</summary>
    public static string? Title(string id) => RowOf(id)?.Title;

    /// <summary>Whether the model takes function calling only with the reasoning off (the capability flag of the table).</summary>
    public static bool NeedsNoReasoning(string id) => RowOf(id)?.NeedsNoReasoning == true;

    /// <summary>Every model of the table (what <c>ModelsAsync</c> offers when the endpoint cannot list).</summary>
    public static IReadOnlyList<AiModelInfo> All() => [.. Rows.Select(r => new AiModelInfo { Id = r.Id, Title = r.Title, Capabilities = CapabilitiesOf(r), Listed = "table" })];

    /// <summary>The ids of the list that are not chat models (embeddings, speech, images, moderation, realtime), which the assistant cannot use.</summary>
    private static readonly Regex NotChat = new("embed|whisper|tts|dall-e|moderation|gpt-image|image-|transcribe|realtime|gpt-audio|gpt-live|translate|davinci|babbage|sora|rerank", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsChatModelId(string id) => !NotChat.IsMatch(id);

    /// <summary>What a model the table does not know gets: no tools (so it cannot be the assistant model until an administrator adds it by hand) and plain defaults.</summary>
    public static AiCapabilities Unknown() => new()
    {
        Tools = false,
        ParallelTools = false,
        Streaming = true,
        Images = false,
        Files = false,
        Reasoning = false,
        StructuredOutput = false,
        PromptCaching = false,
        ContextWindow = 128 * K,
        MaxOutput = 4096,
    };

    /// <summary>A model of the API list with its capabilities: the table's, or the conservative ones of an id it does not know.</summary>
    public static AiModelInfo FromApi(string id) => new() { Id = id, Title = Title(id) is { Length: > 0 } t ? t : id, Capabilities = Capabilities(id) ?? Unknown(), Listed = "api" };
}
