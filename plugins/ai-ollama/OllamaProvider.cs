using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai.Ollama;

/// <summary>An entry of <c>GET /api/tags</c> (the fields used).</summary>
public sealed record OllamaTag(string Name, string? RemoteModel = null, string? RemoteHost = null)
{
    public static OllamaTag From(JsonObject tag) => new(tag["name"]!.GetValue<string>(), Text(tag["remote_model"]), Text(tag["remote_host"]));

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>The <c>thinking</c> object of <c>show</c>: the values <c>think</c> takes (booleans, or level names) and the default.</summary>
public sealed class OllamaThinking
{
    /// <summary>Booleans or level names; null when <c>show</c> gave no list.</summary>
    public List<JsonNode>? Values { get; init; }

    public JsonNode? Default { get; init; }

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (Values is not null) o["values"] = new JsonArray([.. Values.Select(v => v.DeepClone())]);
        if (Default is not null) o["default"] = Default.DeepClone();
        return o;
    }
}

/// <summary>A model as <c>GET /api/tags</c> and <c>POST /api/show</c> describe it.</summary>
public sealed class OllamaModel
{
    public required AiModelInfo Info { get; init; }

    /// <summary>False for a model that cannot chat (an embedding model): left out of the list.</summary>
    public bool Chat { get; init; }

    /// <summary>The context size the server applies for this model (what <c>contextWindow</c> is made of).</summary>
    public long NumCtx { get; init; }

    /// <summary>Whether <c>ChatAsync</c> sends it as <c>options.num_ctx</c> (not when the server's own configured size is the one reported).</summary>
    public bool SendNumCtx { get; init; }

    public OllamaThinking? Thinking { get; init; }
}

/// <summary>What <see cref="OllamaProvider.ToBody"/> needs besides the request: the context size to ask for (<c>options.num_ctx</c>; none: the server applies its own) and the <c>think</c> value, when the model takes one.</summary>
public sealed record OllamaBodyOptions(long? NumCtx = null, JsonNode? Think = null);

/// <summary>
/// The Ollama provider of the ai plugin: it only translates between <see cref="IQdAiProvider"/> and Ollama's own HTTP API over plain HTTP: <c>POST {baseUrl}/api/chat</c> (newline-delimited JSON), the models of
/// <c>GET {baseUrl}/api/tags</c> and what <c>POST {baseUrl}/api/show</c> reports per model. It keeps no state, stores nothing and never runs a tool. The translation is pure functions: <see cref="ToBody"/>,
/// <see cref="FromStreamAsync"/>, <see cref="ModelFromShow"/> (a model's <c>show</c> to its capabilities) and <see cref="ThinkFor"/> (the effort to the <c>think</c> value), driven by the shared vectors
/// (<c>providers.ollama</c>). The API key, when the endpoint is protected or hosted, is sent as a bearer token and is never put in an error, a log line or an event.
/// <para>
/// The context size is the operator's: Ollama applies <c>OLLAMA_CONTEXT_LENGTH</c>, the app's setting or a Modelfile <c>num_ctx</c> (else a default by VRAM), and a request whose <c>num_ctx</c> differs reloads the
/// model. So the reported context is the size the server really applies, in this order: the connection's <c>contextLength</c> (sent as <c>options.num_ctx</c>), else <c>serving_context_length</c> of <c>show</c>
/// (the server's own configured limit; <c>num_ctx</c> is not sent), else the model's own context length at most 32768, 8192 when unknown (sent, since nothing else is known). A quarter of it (at most 8192) is
/// kept for the answer; the rest is <c>contextWindow</c>. The capabilities are what <c>show</c> lists; the table of <see cref="OllamaModels"/> is used only for a server whose <c>show</c> lists none.
/// </para>
/// </summary>
public sealed class OllamaProvider : IQdAiProvider
{
    public const string DefaultBaseUrl = "http://localhost:11434";

    /// <summary>The most context a request asks for: memory grows with it, and a model's own maximum is often far above what a machine holds.</summary>
    public const long MaxContext = 32_768;

    /// <summary>The context asked for a model whose <c>show</c> says nothing usable.</summary>
    public const long FallbackContext = 8_192;

    private const long MaxOutput = 8_192;
    private const int ShowParallel = 4;
    private const int MaxMessageChars = 500;
    private const string NoOutput = "(no output)";

    private static readonly TimeSpan ShowTimeout = TimeSpan.FromSeconds(10);

    private readonly AiHttp _http;

    public OllamaProvider(AiHttpOptions? http = null) => _http = new AiHttp(http);

    public string Type => "ollama";
    public string Title => "Ollama";
    public string ConnectionType => "ollama";

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Str(JsonObject o, string key) => Str(o[key]);

    private static long? Num(JsonNode? v) => v is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= 0 ? (long)d : null;

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Models: what `show` reports
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private static long? ContextLength(JsonObject show)
    {
        if (show["model_info"] is not JsonObject info) return null;
        if (Str(info["general.architecture"]) is { } arch && Num(info[$"{arch}.context_length"]) is { } own && own > 0) return own;
        foreach (var (key, value) in info)
        {
            if (key.EndsWith(".context_length", StringComparison.Ordinal) && Num(value) is { } n && n > 0) return n;
        }
        return null;
    }

    private static OllamaThinking? ThinkingOf(JsonObject show)
    {
        if (show["thinking"] is not JsonObject t) return null;
        static bool Takes(JsonNode? n) => n is JsonValue v && (v.TryGetValue<bool>(out _) || v.TryGetValue<string>(out _));
        List<JsonNode>? values = t["values"] is JsonArray a ? [.. a.Where(Takes).Select(x => x!.DeepClone())] : null;
        var def = Takes(t["default"]) ? t["default"]!.DeepClone() : null;
        return values is not null || def is not null ? new OllamaThinking { Values = values, Default = def } : null;
    }

    private static bool IsCloud(OllamaTag tag) => !string.IsNullOrEmpty(tag.RemoteHost) || !string.IsNullOrEmpty(tag.RemoteModel) || Regex.IsMatch(tag.Name, "[:-]cloud$");

    private static double? AsNumber(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        return v.TryGetValue<decimal>(out var m) ? (double)m : null;
    }

    /// <summary>A positive whole number setting (a number, or text of one); anything else is unset.</summary>
    private static long? WholeSetting(JsonNode? value)
    {
        var d = value is JsonValue v && v.TryGetValue<string>(out var s)
            ? s.Trim().Length > 0 && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : (double?)null
            : AsNumber(value);
        return d is { } x && double.IsFinite(x) && x == Math.Floor(x) && x > 0 ? (long)x : null;
    }

    /// <summary>
    /// A model from its list entry and its <c>show</c> (null or not an object when <c>show</c> could not be read: a working model with conservative capabilities, <c>tools</c> false). <c>tools</c>, <c>images</c>
    /// (<c>vision</c>) and <c>reasoning</c> (<c>thinking</c>) are true only when <c>capabilities</c> says so; for a server whose <c>show</c> lists no capabilities the table of known families is used
    /// (<c>listed: "table"</c>), and a model in no row has none. <paramref name="settings"/> are the connection's: <c>contextLength</c>.
    /// </summary>
    public static OllamaModel ModelFromShow(OllamaTag tag, JsonNode? show, JsonObject? settings = null)
    {
        var data = show as JsonObject ?? [];
        List<string>? list = data["capabilities"] is JsonArray caps ? [.. caps.Select(Str).OfType<string>()] : null;
        var known = list is null ? OllamaModels.Table(tag.Name) : null;
        bool Has(string name) => list?.Contains(name) ?? false;
        var tools = list is not null ? Has("tools") : known?.Tools ?? false;
        var maximum = ContextLength(data);
        var configured = WholeSetting(settings?["contextLength"]);
        var serving = WholeSetting(data["serving_context_length"]);
        long numCtx;
        var sendNumCtx = true;
        if (configured is { } c) numCtx = maximum is { } m ? Math.Min(c, m) : c;
        else if (serving is { } s)
        {
            numCtx = s;
            sendNumCtx = false;
        }
        else numCtx = Math.Min(maximum ?? FallbackContext, MaxContext);
        var maxOutput = Math.Min(MaxOutput, numCtx / 4);
        var capabilities = new AiCapabilities
        {
            Tools = tools,
            ParallelTools = tools,
            Streaming = true,
            Images = list is not null ? Has("vision") : known?.Images ?? false,
            Files = false,
            Reasoning = list is not null ? Has("thinking") : known?.Reasoning ?? false,
            // the cloud models do not take a format
            StructuredOutput = !IsCloud(tag),
            // the server keeps its prompt cache by itself; no marks are sent
            PromptCaching = false,
            ContextWindow = numCtx - maxOutput,
            MaxOutput = maxOutput,
        };
        return new OllamaModel
        {
            Info = new AiModelInfo { Id = tag.Name, Title = tag.Name, Listed = known is not null ? "table" : "api", Capabilities = capabilities },
            Chat = list is null || list.Contains("completion"),
            NumCtx = numCtx,
            SendNumCtx = sendNumCtx,
            Thinking = ThinkingOf(data),
        };
    }

    /// <summary>
    /// The <c>think</c> value for an effort: the level of that name when the model's levels have it, else <c>true</c> for a model with an on/off control (or one that says nothing about its controls), else
    /// nothing. A model without the thinking capability never gets <c>think</c> (Ollama refuses it), and no effort leaves the model's default.
    /// </summary>
    public static JsonNode? ThinkFor(string? effort, OllamaModel? model)
    {
        if (string.IsNullOrEmpty(effort) || model is null || !model.Info.Capabilities.Reasoning) return null;
        var values = model.Thinking?.Values;
        // `off`: thinking off where the model has a way to say it (no levels known, a boolean, or a level named off), else nothing
        if (effort == "off")
        {
            if (values is null || values.Any(v => v is JsonValue fv && fv.TryGetValue<bool>(out var fb) && !fb)) return JsonValue.Create(false);
            return values.Any(v => v is JsonValue sv && sv.TryGetValue<string>(out var ss) && ss == "off") ? JsonValue.Create("off") : null;
        }
        if (values is null) return JsonValue.Create(true);
        if (values.Any(v => v is JsonValue jv && jv.TryGetValue<string>(out var s) && s == effort)) return JsonValue.Create(effort);
        return values.Any(v => v is JsonValue jv && jv.TryGetValue<bool>(out var b) && b) ? JsonValue.Create(true) : null;
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Request
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private static readonly Regex TextFile = new("^(?:text/.+|application/(?:json|xml|x-yaml|yaml|csv))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The user message: its text parts joined by a blank line, its images in <c>images</c>; null when nothing is left.</summary>
    private static JsonObject? UserMessage(IEnumerable<JsonObject> parts)
    {
        var texts = new List<string>();
        var images = new List<string>();
        foreach (var part in parts)
        {
            switch (Str(part, "kind"))
            {
                case "text":
                    if (!string.IsNullOrWhiteSpace(Str(part, "text"))) texts.Add(Str(part, "text")!);
                    break;
                case "image":
                    images.Add(Str(part, "data") ?? "");
                    break;
                case "file":
                    var media = Str(part, "mediaType") ?? "";
                    if (!TextFile.IsMatch(media)) throw new AiCapabilityError("files", $"the file {Str(part, "name")} ({media}) cannot be sent to Ollama: only text files can");
                    texts.Add($"File {Str(part, "name")}:\n{Encoding.UTF8.GetString(Convert.FromBase64String(Str(part, "data") ?? ""))}");
                    break;
            }
        }
        var content = string.Join("\n\n", texts);
        if (content.Length == 0 && images.Count == 0) return null;
        var message = new JsonObject { ["role"] = "user", ["content"] = content };
        if (images.Count > 0) message["images"] = new JsonArray([.. images.Select(i => (JsonNode?)i)]);
        return message;
    }

    private static string ToolContent(AiMessage message)
    {
        if (message.IsError) return string.IsNullOrEmpty(message.Text) ? "Error" : $"Error: {message.Text}";
        return string.IsNullOrEmpty(message.Text) ? NoOutput : message.Text;
    }

    /// <summary>
    /// The messages of the request. Ollama has no call ids: a result is a <c>tool</c> message that names the tool and is paired with a call by its position, so each assistant message is followed by the results
    /// of its calls in the order of the calls (matched by the core's call ids, which never reach the server), and a call nobody answered, with its result missing, is left out.
    /// </summary>
    private static List<JsonObject> WireMessages(AiChatRequest request)
    {
        var output = new List<JsonObject>();
        if (!string.IsNullOrEmpty(request.System)) output.Add(new JsonObject { ["role"] = "system", ["content"] = request.System });
        var messages = request.Messages;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role == "tool") continue; // sent with the assistant message that made its call; one that has none is left out
            if (message.Role == "user")
            {
                if (UserMessage(message.Parts ?? []) is { } wireUser) output.Add(wireUser);
                continue;
            }
            var text = string.Concat((message.Parts ?? []).Select(p => Str(p, "kind") == "text" && !string.IsNullOrWhiteSpace(Str(p, "text")) ? Str(p, "text") : ""));
            var calls = new List<JsonObject>();
            foreach (var part in message.Parts ?? [])
            {
                if (Str(part, "kind") == "tool-call" && !calls.Any(c => Str(c, "callId") == Str(part, "callId"))) calls.Add(part);
            }
            // The results of this turn: the tool messages after it, up to the next assistant message, wherever they stand
            var results = new Dictionary<string, AiMessage>(StringComparer.Ordinal);
            for (var j = index + 1; j < messages.Count && messages[j].Role != "assistant"; j++)
            {
                var next = messages[j];
                if (next.Role == "tool" && next.CallId is { } id && calls.Any(c => Str(c, "callId") == id) && !results.ContainsKey(id)) results[id] = next;
            }
            var answered = calls.Where(c => results.ContainsKey(Str(c, "callId") ?? "")).ToList();
            if (text.Length == 0 && answered.Count == 0) continue;
            var wire = new JsonObject { ["role"] = "assistant", ["content"] = text };
            // The thinking of this provider's own answer goes back (gpt-oss and others continue better with it); another provider's data is not for Ollama
            if (message.ProviderData is { Type: "ollama", Data: JsonObject data } && Str(data["thinking"]) is { Length: > 0 } thinking) wire["thinking"] = thinking;
            if (answered.Count > 0)
            {
                wire["tool_calls"] = new JsonArray([.. answered.Select((c, i) => (JsonNode?)new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["index"] = i, ["name"] = Str(c, "name"), ["arguments"] = c["args"]?.DeepClone() ?? new JsonObject() },
                })]);
            }
            output.Add(wire);
            foreach (var c in answered) output.Add(new JsonObject { ["role"] = "tool", ["tool_name"] = Str(c, "name"), ["content"] = ToolContent(results[Str(c, "callId") ?? ""]) });
        }
        return output;
    }

    /// <summary>The body of <c>POST /api/chat</c> for a request. Pure: the same request and options always give the same body.</summary>
    public static JsonObject ToBody(AiChatRequest request, OllamaBodyOptions options)
    {
        var body = new JsonObject { ["model"] = request.Model, ["stream"] = true };
        if (options.Think is not null) body["think"] = options.Think.DeepClone();
        if (request.ResponseSchema is not null) body["format"] = request.ResponseSchema.DeepClone();
        var o = new JsonObject();
        if (options.NumCtx is { } numCtx) o["num_ctx"] = numCtx;
        o["num_predict"] = request.MaxOutputTokens;
        body["options"] = o;
        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray([.. request.Tools.Select(t => (JsonNode?)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.InputSchema.DeepClone() },
            })]);
        }
        // cacheBreakpoints are not sent: the server keeps the prompt cache by itself
        body["messages"] = new JsonArray([.. WireMessages(request).Select(m => (JsonNode?)m)]);
        return body;
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Errors
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Takes the key out of a text: the connection's own key and any bearer token.</summary>
    public static string ScrubKey(string text, string? key = null)
    {
        var o = string.IsNullOrEmpty(key) ? text : text.Replace(key, "[key]", StringComparison.Ordinal);
        o = Regex.Replace(o, "Bearer\\s+[A-Za-z0-9._~+/=-]{8,}", "Bearer [key]", RegexOptions.IgnoreCase);
        return o.Length > MaxMessageChars ? o[..MaxMessageChars] + "..." : o;
    }

    /// <summary>The wording of the errors that say the prompt does not fit.</summary>
    private static readonly Regex TooLong = new("context (?:length|window|size)|too long|too many tokens|maximum context|exceeds? the (?:maximum|limit|model)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static long? RetryAfterMs(IReadOnlyDictionary<string, string> headers)
    {
        var value = headers.GetValueOrDefault("retry-after");
        if (string.IsNullOrEmpty(value)) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds >= 0) return (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return Math.Max(0, (long)(at - DateTimeOffset.UtcNow).TotalMilliseconds);
        return null;
    }

    /// <summary>The text of an error body: <c>{"error": "text"}</c>, an object with <c>message</c> (the compatible endpoints), or a short plain text; a gateway's page says nothing.</summary>
    private static string ErrorText(string text)
    {
        try
        {
            var error = (JsonNode.Parse(text) as JsonObject)?["error"];
            return error is JsonObject o ? Str(o["message"]) ?? "" : Str(error) ?? "";
        }
        catch (JsonException)
        {
            var plain = text.Trim();
            return plain.Length > 0 && !plain.StartsWith('<') ? plain[..Math.Min(200, plain.Length)] : "";
        }
    }

    /// <summary>An error answer of the API: the status decides, the body says what.</summary>
    private static AiProviderError HttpError(int status, IReadOnlyDictionary<string, string> headers, string text, string key)
    {
        var message = ErrorText(text);
        string code;
        if (status is 401 or 402 or 403) code = "auth";
        else if (status == 413) code = "context_too_long";
        else if (status == 400) code = TooLong.IsMatch(message) ? "context_too_long" : "bad_request";
        else if (status == 429) code = "rate_limited";
        else if (status == 503) code = "overloaded";
        else if (status == 404) code = "bad_request";
        else if (status is 408 or 499 || status >= 500) code = "unavailable";
        else code = "bad_request";
        var retry = code is "rate_limited" or "overloaded" or "unavailable" ? RetryAfterMs(headers) : null;
        return new AiProviderError(code, ScrubKey($"Ollama error {status}{(message.Length > 0 ? ": " + message : "")}", key), retry);
    }

    /// <summary>An <c>{"error": ...}</c> line of the stream: the HTTP status is already 200.</summary>
    private static AiProviderError StreamError(JsonNode? raw)
    {
        var message = Str(raw) ?? (raw is JsonObject o ? Str(o["message"]) : null) ?? "";
        return new AiProviderError(TooLong.IsMatch(message) ? "context_too_long" : "unavailable", ScrubKey($"Ollama error{(message.Length > 0 ? ": " + message : "")}"));
    }

    /// <summary>The base URL as a message may show it: its origin, no credentials, path or query.</summary>
    private static string DisplayUrl(string baseUrl) => AiHttp.OriginOf(baseUrl) ?? "the base URL";

    /// <summary>What a failed call becomes: the origin of the base URL and the system's error code, never the key, the path or the text of the failure.</summary>
    private static AiProviderError NetworkError(AiTransportException error, string baseUrl, string key) =>
        new("unavailable", ScrubKey($"could not reach Ollama at {DisplayUrl(baseUrl)} ({error.Code})", key));

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Answer
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The events of one answer from the lines of its body (one JSON object per line, as received). Text and thinking come out as they arrive; the tool calls, which arrive whole, come out after the last line with
    /// the ids <c>call_0</c>, <c>call_1</c>, ... (Ollama gives none), then the usage (zeros without counts) and the end. Throws an <see cref="AiProviderError"/> for an <c>error</c> line and, as the OpenAI
    /// provider does, <c>unavailable</c> for a body that ends without a <c>done</c> line.
    /// </summary>
    public static async IAsyncEnumerable<AiChatEvent> FromStreamAsync(IAsyncEnumerable<string> lines, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var calls = new List<(string Name, JsonNode? Args)>();
        var thinking = new StringBuilder();
        JsonObject? done = null;
        await foreach (var raw in lines.WithCancellation(cancellationToken))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            JsonObject? ev;
            try
            {
                ev = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            if (ev is null) continue;
            if (ev["error"] is { } error) throw StreamError(error);
            var message = ev["message"] as JsonObject ?? [];
            if (Str(message["thinking"]) is { Length: > 0 } t)
            {
                thinking.Append(t);
                yield return AiChatEvent.Reasoning(t);
            }
            if (Str(message["content"]) is { Length: > 0 } content) yield return AiChatEvent.Text(content);
            if (message["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var entry in toolCalls.OfType<JsonObject>())
                {
                    var fn = entry["function"] as JsonObject ?? entry;
                    calls.Add((Str(fn["name"]) ?? "", fn["arguments"]));
                }
            }
            if (ev["done"] is JsonValue d && d.TryGetValue<bool>(out var isDone) && isDone)
            {
                done = ev;
                break;
            }
        }
        // a body that stops before its done line is a cut transport (errors.mdx: incomplete even with HTTP 200): thrown, so the core retries it
        if (done is null) throw new AiProviderError("unavailable", "the stream of Ollama ended before the answer was complete");
        string? failure = null;
        var emitted = 0;
        for (var slot = 0; slot < calls.Count; slot++)
        {
            var (name, rawArgs) = calls[slot];
            if (name.Length == 0)
            {
                failure ??= "the model sent a tool call without a name";
                continue;
            }
            JsonNode? args = rawArgs;
            if (rawArgs is JsonValue sv && sv.TryGetValue<string>(out var json))
            {
                try
                {
                    args = json.Trim().Length == 0 ? new JsonObject() : JsonNode.Parse(json);
                }
                catch (JsonException)
                {
                    args = null;
                }
            }
            else if (rawArgs is null) args = new JsonObject();
            var valid = args is JsonObject;
            if (!valid) failure ??= $"the model sent tool arguments that are not a JSON object ({name})";
            emitted++;
            yield return AiChatEvent.ToolCall($"call_{slot}", name, valid ? args!.DeepClone() : new JsonObject());
        }
        var cached = Num(done["prompt_eval_cached_count"]);
        yield return AiChatEvent.Usage(Math.Max(0, (Num(done["prompt_eval_count"]) ?? 0) - (cached ?? 0)), Num(done["eval_count"]) ?? 0, cached);
        if (failure is not null) yield return AiChatEvent.End("error", failure);
        else
        {
            var reason = Str(done["done_reason"]) == "length" ? "length" : emitted > 0 ? "tool-calls" : "stop";
            yield return AiChatEvent.End(reason, null, thinking.Length > 0 ? new JsonObject { ["thinking"] = thinking.ToString() } : null);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Provider
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private static string? Setting(QdResolvedConnection connection, string name) => connection.Text(name).Trim() is { Length: > 0 } v ? v : null;

    /// <summary>
    /// The base URL the paths are appended to: the connection's (<c>http://localhost:11434</c> when empty) without user info, query or fragment (a path after a query would be lost) and without a trailing slash.
    /// The path of the base URL is kept (a reverse proxy may serve Ollama under one).
    /// </summary>
    private static string BaseOf(QdResolvedConnection connection)
    {
        var b = (Setting(connection, "baseUrl") ?? DefaultBaseUrl).TrimEnd('/');
        if (Uri.TryCreate(b, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                b = new UriBuilder(uri) { Query = "", Fragment = "", UserName = "", Password = "" }.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            }
            catch (Exception e) when (e is UriFormatException or ArgumentException or InvalidOperationException)
            {
                // a URL that cannot be rebuilt is not usable: AiHttp refuses it (ERR_INVALID_URL) and a message says "the base URL"; its text is never kept
                return "invalid-base-url";
            }
        }
        return b;
    }

    /// <summary>The key of the connection: optional (a local server takes none); a protected or hosted endpoint takes it as a bearer token.</summary>
    private static string KeyOf(QdResolvedConnection connection) => Setting(connection, "apiKey") ?? "";

    private static Dictionary<string, string> HeadersOf(string key, string accept)
    {
        var headers = new Dictionary<string, string> { ["accept"] = accept };
        if (key.Length > 0) headers["authorization"] = $"Bearer {key}";
        return headers;
    }

    /// <summary>The entries of <c>GET {baseUrl}/api/tags</c>. Throws an <see cref="AiProviderError"/> when the server refuses or cannot be reached; used by <see cref="ModelsAsync"/> and the tester.</summary>
    private async Task<List<OllamaTag>> ListTagsAsync(QdResolvedConnection connection, CancellationToken cancellationToken)
    {
        var b = BaseOf(connection);
        var key = KeyOf(connection);
        AiHttpAnswer answer;
        try
        {
            answer = await _http.RequestAsync(HttpMethod.Get, $"{b}/api/tags", HeadersOf(key, "application/json"), null, cancellationToken);
        }
        catch (AiTransportException e)
        {
            throw NetworkError(e, b, key);
        }
        if (answer.Status is < 200 or >= 300) throw HttpError(answer.Status, answer.Headers, answer.Body, key);
        JsonNode? json = null;
        try
        {
            json = JsonNode.Parse(answer.Body);
        }
        catch (JsonException)
        {
        }
        if (json?["models"] is not JsonArray models) throw new AiProviderError("unavailable", "Ollama answered the list of models in a form that is not understood");
        return [.. models.OfType<JsonObject>().Where(m => Str(m["name"]) is { Length: > 0 }).Select(OllamaTag.From)];
    }

    /// <summary>
    /// <c>POST /api/show</c> for a model: its answer, null when it is not readable. A refusal that says something about the connection or the model (auth, a missing model, a busy or broken server) is thrown, so a
    /// chat does not start on a model that cannot answer.
    /// </summary>
    private async Task<JsonNode?> ReadShowAsync(QdResolvedConnection connection, string model, CancellationToken cancellationToken)
    {
        var b = BaseOf(connection);
        var key = KeyOf(connection);
        AiHttpAnswer answer;
        try
        {
            var total = _http.Options.ListingTimeout < ShowTimeout ? _http.Options.ListingTimeout : ShowTimeout;
            answer = await _http.RequestAsync(HttpMethod.Post, $"{b}/api/show", HeadersOf(key, "application/json"), AiJson.Text(new JsonObject { ["model"] = model }), cancellationToken, total);
        }
        catch (AiTransportException e)
        {
            throw NetworkError(e, b, key);
        }
        if (answer.Status is < 200 or >= 300)
        {
            if (answer.Status is 401 or 402 or 403 or 404 or 408 or 429 || answer.Status >= 500) throw HttpError(answer.Status, answer.Headers, answer.Body, key);
            return null;
        }
        try
        {
            return JsonNode.Parse(answer.Body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<AiModelInfo>> ModelsAsync(QdResolvedConnection connection, CancellationToken cancellationToken = default)
    {
        var tags = await ListTagsAsync(connection, cancellationToken);
        var models = new OllamaModel[tags.Count];
        using var gate = new SemaphoreSlim(ShowParallel);
        await Task.WhenAll(tags.Select(async (tag, i) =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                JsonNode? show;
                try
                {
                    show = await ReadShowAsync(connection, tag.Name, cancellationToken);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // one model that cannot be read is still a model: conservative capabilities
                    show = null;
                }
                models[i] = ModelFromShow(tag, show, connection.Settings);
            }
            finally
            {
                gate.Release();
            }
        }));
        return [.. models.Where(m => m.Chat).Select(m => m.Info)];
    }

    /// <summary>The connection's test: lists the models of the server; a failure is a result, with a message that never carries the key.</summary>
    public async Task<QdConnectionTestOutcome> TestAsync(QdResolvedConnection connection)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var tags = await ListTagsAsync(connection, CancellationToken.None);
            return new QdConnectionTestOutcome(true, $"{tags.Count} model{(tags.Count == 1 ? "" : "s")} available", LatencyMs: started.ElapsedMilliseconds);
        }
        catch (Exception error)
        {
            var key = connection.Text("apiKey").Trim();
            var message = error is AiProviderError ? error.Message : "Ollama could not be reached";
            return new QdConnectionTestOutcome(false, ScrubKey(message, key.Length > 0 ? key : null), LatencyMs: started.ElapsedMilliseconds);
        }
    }

    /// <summary>Sends the request; the response of the answer, null when a stop came first.</summary>
    private async Task<HttpResponseMessage?> OpenAsync(string b, string key, string body, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.OpenAsync(HttpMethod.Post, $"{b}/api/chat", HeadersOf(key, "application/x-ndjson"), body, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (AiTransportException e)
        {
            throw NetworkError(e, b, key);
        }
        if (response.IsSuccessStatusCode) return response;
        try
        {
            var status = (int)response.StatusCode;
            var headers = response.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.FirstOrDefault() ?? "");
            var text = await _http.ReadTextAsync(response, cancellationToken);
            throw HttpError(status, headers, text, key);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            response.Dispose();
        }
    }

    public async IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, QdResolvedConnection connection, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var b = BaseOf(connection);
        var key = KeyOf(connection);
        if (cancellationToken.IsCancellationRequested) yield break;
        OllamaModel model;
        try
        {
            model = ModelFromShow(new OllamaTag(request.Model), await ReadShowAsync(connection, request.Model, cancellationToken), connection.Settings);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            yield break;
        }
        var body = AiJson.Text(ToBody(request, new OllamaBodyOptions(model.SendNumCtx ? model.NumCtx : null, ThinkFor(request.Effort, model))));
        HttpResponseMessage? response = null;
        try
        {
            response = await OpenAsync(b, key, body, cancellationToken);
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
                    throw new AiProviderError("unavailable", $"the connection to Ollama at {DisplayUrl(b)} was lost");
                }
                if (!more) break;
                if (cancellationToken.IsCancellationRequested) yield break;
                yield return events.Current;
            }
        }
        finally
        {
            response?.Dispose();
        }
    }
}
