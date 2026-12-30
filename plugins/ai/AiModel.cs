using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The contract of a model provider (<see cref="IQdAiProvider"/>, spec section 2) and the records of the ai plugin (section 4.2). A provider only
/// translates: it keeps no state, stores nothing and never calls a tool. The records are the same JSON, key for key, as the Node server's (a
/// conversation's columns hold JSON that every server reads).
/// </summary>
public static class AiConstants
{
    /// <summary>The HTTP prefix of the plugin's API.</summary>
    public const string Prefix = "/api/v1/qd/ai";

    /// <summary>The name of the plugin service the provider plugins get and call <see cref="AiService.RegisterProvider"/> on.</summary>
    public const string Service = "ai";
}

/// <summary>A model provider: <c>anthropic</c>, <c>openai</c>, <c>ollama</c> or a third party's.</summary>
public interface IQdAiProvider
{
    /// <summary><c>anthropic</c>, <c>openai</c>, <c>ollama</c> or a third party's id.</summary>
    string Type { get; }

    string Title { get; }

    /// <summary>The connection type this provider reads.</summary>
    string ConnectionType { get; }

    Task<IReadOnlyList<AiModelInfo>> ModelsAsync(QdResolvedConnection connection, CancellationToken cancellationToken = default);

    /// <summary>The events of one model call; the iteration ends (or throws <see cref="OperationCanceledException"/>) when <paramref name="cancellationToken"/> is cancelled.</summary>
    IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, QdResolvedConnection connection, CancellationToken cancellationToken);
}

/// <summary>What a model can do (the flags of spec section 2; unknown names are ignored by the core).</summary>
public sealed class AiCapabilities
{
    public bool Tools { get; set; }
    public bool ParallelTools { get; set; }
    public bool Streaming { get; set; }
    public bool Images { get; set; }
    public bool Files { get; set; }

    /// <summary>Shows thinking and takes an effort level.</summary>
    public bool Reasoning { get; set; }

    /// <summary>Answers in a given JSON schema.</summary>
    public bool StructuredOutput { get; set; }

    public bool PromptCaching { get; set; }
    public long ContextWindow { get; set; }
    public long MaxOutput { get; set; }

    /// <summary>Per million tokens.</summary>
    public AiPrices? Prices { get; set; }

    /// <summary>Newer capabilities.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class AiPrices
{
    public double Input { get; set; }
    public double Output { get; set; }
    public double? CacheRead { get; set; }
    public double? CacheWrite { get; set; }
    public string Currency { get; set; } = "USD";
}

/// <summary>A model: its id, how the core learned of it (<c>api</c>, <c>table</c> or <c>manual</c>) and what it can do.</summary>
public sealed class AiModelInfo
{
    public required string Id { get; set; }
    public string? Title { get; set; }
    public required AiCapabilities Capabilities { get; set; }
    public string Listed { get; set; } = "table";
}

/// <summary>One model call.</summary>
public sealed class AiChatRequest
{
    public required string Model { get; set; }
    public required string System { get; set; }
    public required List<AiMessage> Messages { get; set; }
    public required List<AiToolDefinition> Tools { get; set; }
    public long MaxOutputTokens { get; set; }
    public string? Effort { get; set; }
    public JsonObject? ResponseSchema { get; set; }

    /// <summary>Message indexes after which the prefix is stable (ignored without <c>promptCaching</c>).</summary>
    public List<int>? CacheBreakpoints { get; set; }
}

public sealed class AiToolDefinition
{
    public required string Name { get; set; }
    public required string Description { get; set; }
    public required JsonObject InputSchema { get; set; }
}

/// <summary>The data a provider kept with an assistant message (it only goes back to the provider that made it).</summary>
public sealed class AiProviderData
{
    public required string Type { get; set; }
    public JsonNode? Data { get; set; }
}

/// <summary>A message of a request: <c>user</c> and <c>assistant</c> have parts, <c>tool</c> the text of a result.</summary>
public sealed class AiMessage
{
    public required string Role { get; set; }

    /// <summary>The parts (<c>kind</c>: text, reasoning, tool-call, image, file) of a user or assistant message.</summary>
    public List<JsonObject>? Parts { get; set; }

    public AiProviderData? ProviderData { get; set; }
    public string? CallId { get; set; }
    public string? Text { get; set; }
    public bool IsError { get; set; }
}

/// <summary>An event of a model call: <c>text</c>, <c>reasoning</c>, <c>tool-call</c> (whole), <c>usage</c> or <c>end</c>.</summary>
public sealed class AiChatEvent
{
    public required string Type { get; set; }
    public string? Delta { get; set; }
    public string? CallId { get; set; }
    public string? Name { get; set; }
    public JsonNode? Args { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
    public long? CacheRead { get; set; }
    public long? CacheWrite { get; set; }

    /// <summary>For <c>end</c>: <c>stop</c>, <c>tool-calls</c>, <c>length</c>, <c>refused</c> or <c>error</c>.</summary>
    public string? Reason { get; set; }

    public string? Message { get; set; }
    public JsonNode? ProviderData { get; set; }

    public static AiChatEvent Text(string delta) => new() { Type = "text", Delta = delta };
    public static AiChatEvent Reasoning(string delta) => new() { Type = "reasoning", Delta = delta };
    public static AiChatEvent ToolCall(string callId, string name, JsonNode? args) => new() { Type = "tool-call", CallId = callId, Name = name, Args = args };
    public static AiChatEvent Usage(long input, long output, long? cacheRead = null, long? cacheWrite = null) => new() { Type = "usage", Input = input, Output = output, CacheRead = cacheRead, CacheWrite = cacheWrite };
    public static AiChatEvent End(string reason, string? message = null, JsonNode? providerData = null) => new() { Type = "end", Reason = reason, Message = message, ProviderData = providerData };
}

/// <summary>What a provider throws: the core retries <c>rate_limited</c>, <c>overloaded</c> and <c>unavailable</c> and shows the rest.</summary>
public sealed class AiProviderError(string code, string message, long? retryAfterMs = null) : Exception(message)
{
    /// <summary><c>auth</c>, <c>rate_limited</c>, <c>overloaded</c>, <c>context_too_long</c>, <c>bad_request</c> or <c>unavailable</c>.</summary>
    public string Code { get; } = code;

    public long? RetryAfterMs { get; } = retryAfterMs;
}

/// <summary>A request needs a capability the model does not have (<see cref="Capability"/> names it: <c>tools</c>, <c>images</c>, ...).</summary>
public sealed class AiCapabilityError(string capability, string? message = null) : Exception(message ?? $"the model has no {capability} capability")
{
    public string Capability { get; } = capability;
}

/// <summary>Tokens of a call or a total. <see cref="Input"/> excludes cached tokens.</summary>
public class AiUsage
{
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }

    /// <summary>Billable tokens of one call: <c>input + output + cacheWrite + ceil(cacheRead / 10)</c>.</summary>
    public static long Billable(long input, long output, long cacheRead, long cacheWrite) => input + output + cacheWrite + (cacheRead + 9) / 10;

    public long Billable() => Billable(Input, Output, CacheRead, CacheWrite);
}

/// <summary>A conversation; it belongs to one account. Times are ISO 8601 UTC text.</summary>
public sealed class AiConversation
{
    public required string Id { get; set; }
    public required string UserId { get; set; }
    public required string UserName { get; set; }
    public string Title { get; set; } = "";

    /// <summary><c>idle</c>, <c>running</c>, <c>waiting_approval</c>, <c>restarting</c> or <c>interrupted</c>.</summary>
    public string Status { get; set; } = "idle";

    /// <summary>The stored context of the person (section 4.3), as JSON.</summary>
    public JsonObject Auth { get; set; } = [];

    public string? OwnerId { get; set; }
    public string? LeaseUntil { get; set; }
    public string ProviderType { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>Tool names approved for this conversation.</summary>
    public List<string> Grants { get; set; } = [];

    /// <summary>The tools the model loaded with <c>tools_search</c> (section 4.5).</summary>
    public List<string> LoadedTools { get; set; } = [];

    public string? Summary { get; set; }

    /// <summary>The index of the last message the summary covers.</summary>
    public int? SummaryUpTo { get; set; }

    public int LastSeq { get; set; }
    public AiUsage Tokens { get; set; } = new();
    public required string CreatedAt { get; set; }
    public required string UpdatedAt { get; set; }
}

/// <summary>The result a <c>tool</c> message carries besides its parts (empty for it).</summary>
public sealed class AiToolResult
{
    public required string CallId { get; set; }
    public required string Text { get; set; }
    public JsonNode? Blocks { get; set; }
    public JsonNode? Structured { get; set; }
    public bool IsError { get; set; }
    public bool Truncated { get; set; }
}

public sealed class AiStoredMessage
{
    public required string Id { get; set; }
    public required string ConversationId { get; set; }

    /// <summary>Position in the conversation, from 0.</summary>
    public int Index { get; set; }

    public required string Role { get; set; }
    public List<JsonObject> Parts { get; set; } = [];

    /// <summary>For a <c>tool</c> message: the full result.</summary>
    public AiToolResult? Result { get; set; }

    public AiProviderData? ProviderData { get; set; }

    /// <summary>The page context sent with a user message.</summary>
    public JsonNode? Context { get; set; }

    public required string CreatedAt { get; set; }
}

public sealed class AiApproval
{
    public required string Id { get; set; }
    public required string ConversationId { get; set; }
    public required string CallId { get; set; }
    public required string Tool { get; set; }
    public JsonObject Args { get; set; } = [];
    public required string ArgsHash { get; set; }

    /// <summary><c>read</c>, <c>change</c> or <c>destructive</c>.</summary>
    public required string Class { get; set; }

    /// <summary>Blocks that show what the call would do.</summary>
    public JsonNode? Preview { get; set; }

    /// <summary><c>pending</c>, <c>approved</c>, <c>denied</c> or <c>expired</c>.</summary>
    public string Status { get; set; } = "pending";

    public string? Scope { get; set; }
    public string? Reason { get; set; }
    public string? DecidedBy { get; set; }
    public string? DecidedAt { get; set; }
}

/// <summary>One event of the stream of a turn, stored so a client can reconnect.</summary>
public sealed class AiEvent
{
    public required string ConversationId { get; set; }
    public int Seq { get; set; }
    public required string Type { get; set; }
    public JsonNode? Data { get; set; }
    public required string At { get; set; }
}

/// <summary>One row per model call.</summary>
public sealed class AiUsageRow : AiUsage
{
    public required string UserId { get; set; }
    public string? ConversationId { get; set; }

    /// <summary><c>assistant</c>, <c>title</c>, <c>summary</c> or a caller's.</summary>
    public required string Purpose { get; set; }

    public required string ProviderType { get; set; }
    public required string Model { get; set; }
    public double? Cost { get; set; }
    public required string At { get; set; }
}
