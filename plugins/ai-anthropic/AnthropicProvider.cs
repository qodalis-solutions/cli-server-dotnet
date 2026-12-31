using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai.Anthropic;

/// <summary>
/// The Anthropic provider of the ai plugin: it only translates between <see cref="IQdAiProvider"/> and the Messages API (<c>POST /v1/messages</c>, streaming, API version 2026-10-21) over plain HTTP (no vendor
/// package). It keeps no state, stores nothing and never runs a tool. The translation is two pure functions: <see cref="ToBody"/> (the request to the JSON body) and <see cref="FromStreamAsync"/> (the
/// server-sent lines to events), both driven by the shared vectors (<c>providers.anthropic</c>). The API key is never put in an error, a log line or an event.
/// </summary>
public sealed class AnthropicProvider : IQdAiProvider
{
    /// <summary>The <c>anthropic-version</c> header: the current version of the API (the one that removed <c>temperature</c>, <c>top_p</c> and <c>top_k</c>, which this provider never sends).</summary>
    public const string ApiVersion = "2026-10-21";

    public const string DefaultBaseUrl = "https://api.anthropic.com";

    /// <summary>The most <c>cache_control</c> marks a request may carry.</summary>
    private const int MaxCacheMarks = 4;

    private const int ModelsPageSize = 1000;
    private const int ModelsMaxPages = 10;
    private const int MaxMessageChars = 500;

    private readonly AiHttp _http;

    public AnthropicProvider(AiHttpOptions? http = null) => _http = new AiHttp(http);

    public string Type => "anthropic";
    public string Title => "Anthropic";
    public string ConnectionType => "anthropic";

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Request
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The ids of tool calls on the wire. The API takes <c>[a-zA-Z0-9_-]</c> in a tool_use id; the core may have renamed a repeated id to <c>&lt;id&gt;~n</c>, so every other character becomes <c>_</c> and a
    /// different id that lands on an id already used gets <c>_2</c>, <c>_3</c>, ... The same map serves a request's <c>tool_use</c> and <c>tool_result</c>.
    /// </summary>
    private sealed class CallIds
    {
        private static readonly Regex Other = new("[^a-zA-Z0-9_-]", RegexOptions.CultureInvariant);
        private readonly Dictionary<string, string> _byOriginal = new(StringComparer.Ordinal);
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);

        public string Map(string original)
        {
            if (_byOriginal.TryGetValue(original, out var known)) return known;
            var b = Other.Replace(original, "_");
            if (b.Length == 0) b = "_";
            var id = b;
            for (var n = 2; _used.Contains(id); n++) id = $"{b}_{n}";
            _used.Add(id);
            _byOriginal[original] = id;
            return id;
        }
    }

    private static readonly Regex TextFile = new("^(?:text/.+|application/(?:json|xml|x-yaml|yaml|csv))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Str(JsonObject o, string key) => Str(o[key]);

    private static List<JsonObject> UserBlocks(IEnumerable<JsonObject> parts)
    {
        var blocks = new List<JsonObject>();
        foreach (var part in parts)
        {
            switch (Str(part, "kind"))
            {
                case "text":
                    if (!string.IsNullOrWhiteSpace(Str(part, "text"))) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = Str(part, "text") });
                    break;
                case "image":
                    blocks.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = Str(part, "mediaType"), ["data"] = Str(part, "data") } });
                    break;
                case "file":
                    var media = Str(part, "mediaType") ?? "";
                    if (media == "application/pdf")
                        blocks.Add(new JsonObject { ["type"] = "document", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "application/pdf", ["data"] = Str(part, "data") }, ["title"] = Str(part, "name") });
                    else if (TextFile.IsMatch(media))
                        blocks.Add(new JsonObject { ["type"] = "document", ["source"] = new JsonObject { ["type"] = "text", ["media_type"] = "text/plain", ["data"] = Encoding.UTF8.GetString(Convert.FromBase64String(Str(part, "data") ?? "")) }, ["title"] = Str(part, "name") });
                    else
                        throw new AiCapabilityError("files", $"the file {Str(part, "name")} ({media}) cannot be sent to Anthropic: only PDF and text files can");
                    break;
            }
        }
        return blocks;
    }

    /// <summary>The thinking and redacted thinking blocks of an Anthropic answer, from the <c>providerData</c> the core stored with it (none for another provider's).</summary>
    private static List<JsonObject> ThinkingBlocks(AiMessage message)
    {
        var blocks = new List<JsonObject>();
        if (message.ProviderData is not { Type: "anthropic", Data: JsonObject data } || data["thinking"] is not JsonArray list) return blocks;
        foreach (var item in list.OfType<JsonObject>())
        {
            if (Str(item, "type") == "thinking" && Str(item, "thinking") is { } thinking && Str(item, "signature") is { } signature)
                blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = thinking, ["signature"] = signature });
            else if (Str(item, "type") == "redacted_thinking" && Str(item, "data") is { } redacted)
                blocks.Add(new JsonObject { ["type"] = "redacted_thinking", ["data"] = redacted });
        }
        return blocks;
    }

    private static bool IsThinking(JsonObject block) => Str(block, "type") is "thinking" or "redacted_thinking";

    private static List<JsonObject> AssistantBlocks(AiMessage message, CallIds ids, bool dropThinking)
    {
        var blocks = new List<JsonObject>();
        foreach (var part in message.Parts ?? [])
        {
            var kind = Str(part, "kind");
            if (kind == "text")
            {
                if (!string.IsNullOrWhiteSpace(Str(part, "text"))) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = Str(part, "text") });
            }
            else if (kind == "tool-call")
                blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = ids.Map(Str(part, "callId") ?? ""), ["name"] = Str(part, "name"), ["input"] = part["args"]?.DeepClone() ?? new JsonObject() });
            // `reasoning` is for display: what the model needs back is the signed blocks of providerData
        }
        if (dropThinking) return blocks;
        // An answer with only thinking (cut off by max_tokens, say) stays: leaving out part of a run of signed blocks is a 400. A request may not end on it: ToBody removes it when it is the last message.
        return [.. ThinkingBlocks(message), .. blocks];
    }

    /// <summary>The body of <c>POST /v1/messages</c> for a request. Pure: the same request always gives the same body. <paramref name="dropThinking"/> leaves every <c>thinking</c> and <c>redacted_thinking</c> block out of the history (the recovery from a rejected thinking history).</summary>
    public static JsonObject ToBody(AiChatRequest request, bool dropThinking = false)
    {
        var ids = new CallIds();
        var messages = new List<(string Role, List<JsonObject> Content)>();
        // Per message of the request: the block its content ended with, as (message, block) of the wire messages
        var lastBlock = new Dictionary<int, (int Message, int Block)>();
        List<JsonObject>? toolGroup = null;
        for (var index = 0; index < request.Messages.Count; index++)
        {
            var message = request.Messages[index];
            if (message.Role == "tool")
            {
                // Every result of one assistant turn goes in one user message, ahead of any text
                var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = ids.Map(message.CallId ?? "") };
                if (!string.IsNullOrEmpty(message.Text)) block["content"] = message.Text;
                if (message.IsError) block["is_error"] = true;
                if (toolGroup is null || messages.Count == 0 || !ReferenceEquals(messages[^1].Content, toolGroup))
                {
                    toolGroup = [];
                    messages.Add(("user", toolGroup));
                }
                toolGroup.Add(block);
                lastBlock[index] = (messages.Count - 1, toolGroup.Count - 1);
                continue;
            }
            var content = message.Role == "user" ? UserBlocks(message.Parts ?? []) : AssistantBlocks(message, ids, dropThinking);
            if (content.Count == 0) continue;
            messages.Add((message.Role, content));
            // cache_control never goes on a thinking block (400): a message of thinking alone takes no mark
            if (!IsThinking(content[^1])) lastBlock[index] = (messages.Count - 1, content.Count - 1);
        }
        // A request must not end on a thinking block (400)
        if (messages.Count > 0 && messages[^1].Role == "assistant" && messages[^1].Content.All(IsThinking)) messages.RemoveAt(messages.Count - 1);

        // cacheBreakpoints are indexes of request messages; the API takes at most four marks, the last ones win
        var marks = new Dictionary<(int, int), (int Message, int Block)>();
        foreach (var index in request.CacheBreakpoints ?? [])
        {
            if (lastBlock.TryGetValue(index, out var at)) marks[(at.Message, at.Block)] = at;
        }
        foreach (var (m, b) in marks.Values.OrderBy(v => v.Message).ThenBy(v => v.Block).TakeLast(MaxCacheMarks))
        {
            if (m < messages.Count) messages[m].Content[b]["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }

        var body = new JsonObject { ["model"] = request.Model, ["max_tokens"] = request.MaxOutputTokens, ["stream"] = true };
        if (!string.IsNullOrEmpty(request.System)) body["system"] = request.System;
        if (!string.IsNullOrEmpty(request.Effort) && request.Effort != "off") body["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
        var output = new JsonObject();
        if (!string.IsNullOrEmpty(request.Effort) && request.Effort != "off") output["effort"] = request.Effort;
        if (request.ResponseSchema is not null) output["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = request.ResponseSchema.DeepClone() };
        if (output.Count > 0) body["output_config"] = output;
        if (request.Tools.Count > 0)
            body["tools"] = new JsonArray([.. request.Tools.Select(t => (JsonNode?)new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = t.InputSchema.DeepClone() })]);
        body["messages"] = new JsonArray([.. messages.Select(m => (JsonNode?)new JsonObject { ["role"] = m.Role, ["content"] = new JsonArray([.. m.Content.Select(b => (JsonNode?)b)]) })]);
        return body;
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Errors
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Takes the key out of a text: the connection's own key and anything shaped like an Anthropic key.</summary>
    public static string ScrubKey(string text, string? key = null)
    {
        var o = string.IsNullOrEmpty(key) ? text : text.Replace(key, "[key]", StringComparison.Ordinal);
        o = Regex.Replace(o, "sk-ant-[A-Za-z0-9_-]+", "[key]");
        return o.Length > MaxMessageChars ? o[..MaxMessageChars] + "..." : o;
    }

    /// <summary>The wording the API is known to use when the input does not fit the context window (the documentation names no message for it).</summary>
    private static readonly Regex TooLong = new("prompt is too long|input is too long|exceeds? the (?:maximum )?context|context (?:window|length|limit)|too many (?:input )?tokens|maximum context", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? ByErrorType(string? type, string message) => type switch
    {
        "authentication_error" or "permission_error" or "billing_error" => "auth",
        "rate_limit_error" => "rate_limited",
        "overloaded_error" => "overloaded",
        "request_too_large" => "context_too_long",
        "invalid_request_error" => TooLong.IsMatch(message) ? "context_too_long" : "bad_request",
        "not_found_error" => "bad_request",
        "api_error" or "timeout_error" => "unavailable",
        _ => null,
    };

    private static long? RetryAfterMs(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds >= 0) return (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return Math.Max(0, (long)(at - DateTimeOffset.UtcNow).TotalMilliseconds);
        return null;
    }

    /// <summary>The message of the 400 for a thinking block that fails the preserved-thinking prefix check. The documentation (build-with-claude/preserved-thinking/fix-bound-to-a-different-conversation, "Handle the error in code") says to match this sentence only: the rest of the message can change.</summary>
    private static readonly Regex BoundToOtherConversation = new("The block is bound to a different conversation", RegexOptions.CultureInvariant);

    private static JsonObject? ParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>error.message</c> of an error body (empty when the body is not the API's JSON).</summary>
    private static string ErrorMessageOf(string text) => Str((ParseObject(text)?["error"] as JsonObject)?["message"]) ?? "";

    /// <summary>An error of the stream (<c>event: error</c>): the HTTP status is already 200, the kind is in the error's type.</summary>
    private static AiProviderError StreamError(JsonObject? error)
    {
        var type = Str(error?["type"]);
        var message = Str(error?["message"]) ?? "";
        return new AiProviderError(ByErrorType(type, message) ?? "unavailable", ScrubKey($"Anthropic API error{(type is { Length: > 0 } ? " " + type : "")}{(message.Length > 0 ? ": " + message : "")}"));
    }

    /// <summary>An error answer of the API: the status decides, the body's type and message say what.</summary>
    private static AiProviderError HttpError(int status, IReadOnlyDictionary<string, string> headers, string text, string key)
    {
        string? type = null, errorCode = null;
        var message = "";
        if (ParseObject(text)?["error"] is JsonObject error)
        {
            type = Str(error["type"]);
            message = Str(error["message"]) ?? "";
            errorCode = Str((error["details"] as JsonObject)?["error_code"]);
        }
        string code;
        if (status is 401 or 402 or 403) code = "auth";
        else if (status == 413) code = "context_too_long";
        else if (status == 429) code = errorCode == "enforced_spend_limit_reached" ? "bad_request" : "rate_limited";
        else if (status == 529) code = "overloaded";
        else if (status == 400) code = TooLong.IsMatch(message) ? "context_too_long" : "bad_request";
        else if (status is 408 or 409 || status >= 500) code = "unavailable";
        else code = ByErrorType(type, message) ?? "bad_request";
        var retry = code is "rate_limited" or "overloaded" or "unavailable" ? RetryAfterMs(headers.GetValueOrDefault("retry-after")) : null;
        var described = $"Anthropic API error {status}{(type is { Length: > 0 } ? " " + type : "")}{(message.Length > 0 ? ": " + message : "")}";
        return new AiProviderError(code, ScrubKey(described, key), retry);
    }

    /// <summary>What a failed call becomes: the origin and the system's error code, never the key, the path or the text of the failure.</summary>
    private static AiProviderError NetworkError(AiTransportException error, string url, string key) =>
        new("unavailable", ScrubKey($"could not reach the Anthropic API at {AiHttp.OriginOf(url) ?? "the API"} ({error.Code})", key));

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Stream
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private sealed class Active
    {
        public string Kind = "other";
        public StringBuilder Thinking = new();
        public string Signature = "";
        public string Data = "";
        public string Id = "";
        public string Name = "";
        public StringBuilder Json = new();
    }

    private static string EndReason(string? stop) => stop switch
    {
        "tool_use" => "tool-calls",
        "max_tokens" or "model_context_window_exceeded" => "length",
        "refusal" => "refused",
        _ => "stop",
    };

    private static long? Count(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (long)d : null;

    /// <summary>
    /// The events of one answer from the server-sent lines of its stream (<c>event:</c>/<c>data:</c> lines and blanks, as received). A tool call is yielded whole when its block closes. Thinking blocks are kept in
    /// the order received and handed back in <c>end.providerData</c> as <c>{ thinking: [...] }</c>. Throws an <see cref="AiProviderError"/> for an <c>error</c> event and for a stream that ends before <c>message_stop</c>.
    /// </summary>
    public static async IAsyncEnumerable<AiChatEvent> FromStreamAsync(IAsyncEnumerable<string> lines, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var active = new Dictionary<int, Active>();
        var thinking = new JsonArray();
        long? input = null, output = null, cacheRead = null, cacheWrite = null;
        string? stop = null, explanation = null, failure = null;
        var finished = false;

        void Absorb(JsonNode? usage)
        {
            if (usage is not JsonObject u) return;
            input = Count(u["input_tokens"]) ?? input;
            output = Count(u["output_tokens"]) ?? output;
            cacheRead = Count(u["cache_read_input_tokens"]) ?? cacheRead;
            cacheWrite = Count(u["cache_creation_input_tokens"]) ?? cacheWrite;
        }

        await foreach (var raw in lines.WithCancellation(cancellationToken))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..];
            if (payload.StartsWith(' ')) payload = payload[1..];
            JsonObject? ev;
            try
            {
                ev = JsonNode.Parse(payload) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            if (ev is null) continue;
            var index = ev["index"] is JsonValue iv && iv.TryGetValue<int>(out var ix) ? ix : -1;
            switch (Str(ev["type"]))
            {
                case "message_start":
                    Absorb((ev["message"] as JsonObject)?["usage"]);
                    break;
                case "content_block_start":
                {
                    var block = ev["content_block"] as JsonObject ?? [];
                    switch (Str(block["type"]))
                    {
                        case "text":
                            if (Str(block["text"]) is { Length: > 0 } first) yield return AiChatEvent.Text(first);
                            break;
                        case "thinking":
                        {
                            var text = Str(block["thinking"]) ?? "";
                            var a = new Active { Kind = "thinking", Signature = Str(block["signature"]) ?? "" };
                            a.Thinking.Append(text);
                            active[index] = a;
                            if (text.Length > 0) yield return AiChatEvent.Reasoning(text);
                            break;
                        }
                        case "redacted_thinking":
                            active[index] = new Active { Kind = "redacted", Data = Str(block["data"]) ?? "" };
                            break;
                        case "tool_use":
                            active[index] = new Active { Kind = "tool", Id = Str(block["id"]) ?? "", Name = Str(block["name"]) ?? "" };
                            break;
                        default:
                            active[index] = new Active();
                            break;
                    }
                    break;
                }
                case "content_block_delta":
                {
                    var delta = ev["delta"] as JsonObject ?? [];
                    active.TryGetValue(index, out var block);
                    switch (Str(delta["type"]))
                    {
                        case "text_delta":
                            if (Str(delta["text"]) is { Length: > 0 } chunk) yield return AiChatEvent.Text(chunk);
                            break;
                        case "thinking_delta" when block?.Kind == "thinking":
                            if (Str(delta["thinking"]) is { Length: > 0 } t)
                            {
                                block.Thinking.Append(t);
                                yield return AiChatEvent.Reasoning(t);
                            }
                            break;
                        case "signature_delta" when block?.Kind == "thinking":
                            if (Str(delta["signature"]) is { } sig) block.Signature = sig;
                            break;
                        case "input_json_delta" when block?.Kind == "tool":
                            if (Str(delta["partial_json"]) is { } part) block.Json.Append(part);
                            break;
                    }
                    break;
                }
                case "content_block_stop":
                {
                    if (!active.Remove(index, out var block)) break;
                    if (block.Kind == "thinking") thinking.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = block.Thinking.ToString(), ["signature"] = block.Signature });
                    else if (block.Kind == "redacted") thinking.Add(new JsonObject { ["type"] = "redacted_thinking", ["data"] = block.Data });
                    else if (block.Kind == "tool")
                    {
                        JsonNode? args;
                        var json = block.Json.ToString();
                        try
                        {
                            args = json.Trim().Length == 0 ? new JsonObject() : JsonNode.Parse(json);
                        }
                        catch (JsonException)
                        {
                            args = null;
                        }
                        if (args is not JsonObject) failure ??= $"the model sent tool arguments that are not valid JSON ({block.Name})";
                        else yield return AiChatEvent.ToolCall(block.Id, block.Name, args);
                    }
                    break;
                }
                case "message_delta":
                {
                    var delta = ev["delta"] as JsonObject;
                    if (delta?["stop_reason"] is { } reason) stop = Str(reason) ?? stop;
                    if (Str((delta?["stop_details"] as JsonObject)?["explanation"]) is { } why) explanation = why;
                    Absorb(ev["usage"]);
                    break;
                }
                case "message_stop":
                    finished = true;
                    break;
                case "error":
                    throw StreamError(ev["error"] as JsonObject);
                // ping and the events of a newer API are ignored
            }
            if (finished) break;
        }
        if (!finished) throw new AiProviderError("unavailable", "the Anthropic stream ended before the answer was complete");

        if (input is not null || output is not null) yield return AiChatEvent.Usage(input ?? 0, output ?? 0, cacheRead, cacheWrite);
        if (failure is not null)
        {
            yield return AiChatEvent.End("error", failure);
            yield break;
        }
        var endReason = EndReason(stop);
        yield return AiChatEvent.End(endReason, endReason == "refused" && !string.IsNullOrEmpty(explanation) ? explanation : null, thinking.Count > 0 ? new JsonObject { ["thinking"] = thinking } : null);
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Provider
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private static string KeyOf(QdResolvedConnection connection)
    {
        var key = connection.Text("apiKey").Trim();
        if (key.Length == 0) throw new AiProviderError("auth", "the connection has no API key");
        return key;
    }

    /// <summary>The URL of an API path under the connection's base URL (<c>https://api.anthropic.com</c> unless <c>baseUrl</c> says otherwise; a trailing <c>/v1</c> is accepted).</summary>
    private static string UrlOf(QdResolvedConnection connection, string path)
    {
        var configured = connection.Text("baseUrl").Trim();
        var b = (configured.Length > 0 ? configured : DefaultBaseUrl).TrimEnd('/');
        return (b.EndsWith("/v1", StringComparison.Ordinal) ? b : b + "/v1") + path;
    }

    private static Dictionary<string, string> HeadersOf(string key, bool json) => new()
    {
        ["x-api-key"] = key,
        ["anthropic-version"] = ApiVersion,
        ["accept"] = json ? "text/event-stream" : "application/json",
    };

    /// <summary>
    /// The models of the API (<c>GET /v1/models</c>, every page, retired ones left out), each with its capabilities from the table (or the conservative ones of an id the table does not know). Throws an
    /// <see cref="AiProviderError"/> when the API refuses; used by <see cref="ModelsAsync"/> and by the connection's tester.
    /// </summary>
    private async Task<List<AiModelInfo>> ListAsync(QdResolvedConnection connection, CancellationToken cancellationToken)
    {
        var key = KeyOf(connection);
        var models = new List<AiModelInfo>();
        string? after = null;
        for (var page = 0; page < ModelsMaxPages; page++)
        {
            var url = $"{UrlOf(connection, "/models")}?limit={ModelsPageSize}{(after is null ? "" : "&after_id=" + Uri.EscapeDataString(after))}";
            AiHttpAnswer answer;
            try
            {
                answer = await _http.RequestAsync(HttpMethod.Get, url, HeadersOf(key, false), null, cancellationToken);
            }
            catch (AiTransportException e)
            {
                throw NetworkError(e, url, key);
            }
            if (answer.Status is < 200 or >= 300) throw HttpError(answer.Status, answer.Headers, answer.Body, key);
            var json = ParseObject(answer.Body);
            if (json?["data"] is not JsonArray data) throw new AiProviderError("unavailable", "the Anthropic API answered the list of models in a form that is not understood");
            foreach (var entry in data.OfType<JsonObject>())
            {
                if (Str(entry["id"]) is not null && Str(entry["lifecycle"]) != "retired") models.Add(AnthropicModels.FromApi(entry));
            }
            if (json["has_more"] is not JsonValue more || !more.TryGetValue<bool>(out var hasMore) || !hasMore || Str(json["last_id"]) is not { Length: > 0 } last) break;
            after = last;
        }
        return models;
    }

    public async Task<IReadOnlyList<AiModelInfo>> ModelsAsync(QdResolvedConnection connection, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ListAsync(connection, cancellationToken);
        }
        catch (AiProviderError error) when (error.Code == "bad_request" && Regex.IsMatch(error.Message, "API error (?:404|405)\\b"))
        {
            // A gateway in front of the API may not serve the listing: the table is what is known then
            return AnthropicModels.All();
        }
    }

    /// <summary>The connection's test: lists the models with the key; a failure is a result, with a message that never carries the key.</summary>
    public async Task<QdConnectionTestOutcome> TestAsync(QdResolvedConnection connection)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var models = await ListAsync(connection, CancellationToken.None);
            return new QdConnectionTestOutcome(true, $"{models.Count} model{(models.Count == 1 ? "" : "s")} available", LatencyMs: started.ElapsedMilliseconds);
        }
        catch (Exception error)
        {
            var key = connection.Text("apiKey").Trim();
            var message = error is AiProviderError ? error.Message : "the Anthropic API could not be reached";
            return new QdConnectionTestOutcome(false, ScrubKey(message, key.Length > 0 ? key : null), LatencyMs: started.ElapsedMilliseconds);
        }
    }

    private static string Serialize(JsonObject body) => AiJson.Text(body);

    /// <summary>Sends the request (once more without the thinking blocks when the API rejects them); the response of the answer, null when a stop came first.</summary>
    private async Task<HttpResponseMessage?> OpenAsync(AiChatRequest request, string url, string key, CancellationToken cancellationToken)
    {
        var body = Serialize(ToBody(request));
        // At most one retry, and only before anything was yielded: the rejection comes as the HTTP answer, ahead of the stream
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await _http.OpenAsync(HttpMethod.Post, url, HeadersOf(key, true), body, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (AiTransportException e)
            {
                throw NetworkError(e, url, key);
            }
            if (response.IsSuccessStatusCode) return response;
            string text;
            int status;
            Dictionary<string, string> headers;
            try
            {
                status = (int)response.StatusCode;
                headers = response.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.FirstOrDefault() ?? "");
                text = await _http.ReadTextAsync(response, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                response.Dispose();
            }
            if (attempt == 0 && status == 400 && BoundToOtherConversation.IsMatch(ErrorMessageOf(text)))
            {
                // The signed blocks no longer match what came before them (the core replaced the oldest turns by a summary, say) and every later turn would send them again: send the history without
                // them, as the documentation says, and let a second failure be mapped as usual
                var stripped = Serialize(ToBody(request, dropThinking: true));
                if (stripped != body)
                {
                    body = stripped;
                    continue;
                }
            }
            throw HttpError(status, headers, text, key);
        }
    }

    public async IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, QdResolvedConnection connection, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var key = KeyOf(connection);
        var url = UrlOf(connection, "/messages");
        if (cancellationToken.IsCancellationRequested) yield break;
        HttpResponseMessage? response = null;
        try
        {
            response = await OpenAsync(request, url, key, cancellationToken);
            if (response is null) yield break;
            await using var events = FromStreamAsync(_http.ReadLinesAsync(response, cancellationToken), cancellationToken).GetAsyncEnumerator(cancellationToken);
            for (;;)
            {
                bool more;
                try
                {
                    more = await events.MoveNextAsync();
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }
                catch (AiProviderError error)
                {
                    throw new AiProviderError(error.Code, ScrubKey(error.Message, key), error.RetryAfterMs);
                }
                catch (Exception)
                {
                    throw new AiProviderError("unavailable", "the connection to the Anthropic API was lost");
                }
                if (!more) break;
                yield return events.Current;
            }
        }
        finally
        {
            response?.Dispose();
        }
    }
}
