using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai.OpenAi;

/// <summary>
/// The OpenAI provider of the ai plugin: it only translates between <see cref="IQdAiProvider"/> and the Chat Completions API (<c>POST {baseUrl}/chat/completions</c>, streaming with
/// <c>stream_options.include_usage</c>) over plain HTTP: the API of OpenAI and of the endpoints that copy it (Azure OpenAI, local servers, gateways). It keeps no state, stores nothing and never
/// runs a tool. The translation is pure functions: <see cref="ToBody"/> (the request to the JSON body), <see cref="FromStreamAsync"/> (the server-sent lines to events) and
/// <see cref="FromResponse"/> (a whole answer to events), driven by the shared vectors (<c>providers.openai</c>). The API key is never put in an error, a log line or an event.
/// </summary>
public sealed class OpenAiProvider : IQdAiProvider
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1";

    /// <summary>The longest tool call id Azure OpenAI accepts; the OpenAI documentation names no limit.</summary>
    private const int MaxCallId = 40;

    private const int MaxMessageChars = 500;
    private const string NoOutput = "(no output)";

    private readonly AiHttp _http;
    private readonly Func<string, AiCapabilities?> _capabilities;

    /// <param name="http">The timing (and, for tests, the handler) of the calls.</param>
    /// <param name="capabilities">The capabilities of a model id (tests); default the table.</param>
    public OpenAiProvider(AiHttpOptions? http = null, Func<string, AiCapabilities?>? capabilities = null)
    {
        _http = new AiHttp(http);
        _capabilities = capabilities ?? OpenAiModels.Capabilities;
    }

    public string Type => "openai";
    public string Title => "OpenAI";
    public string ConnectionType => "openai";

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Request
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The ids of tool calls on the wire: only <c>[a-zA-Z0-9_-]</c> and at most 40 characters. The core may have renamed a repeated id to <c>&lt;id&gt;~n</c>, so every other character becomes <c>_</c>, a
    /// long id is cut, and a different id that lands on an id already used gets <c>_2</c>, <c>_3</c>, ... (inside the 40). The same map serves a request's assistant tool calls and their tool messages.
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
            var id = b.Length > MaxCallId ? b[..MaxCallId] : b;
            for (var n = 2; _used.Contains(id); n++)
            {
                var suffix = $"_{n}";
                id = b[..Math.Min(b.Length, MaxCallId - suffix.Length)] + suffix;
            }
            _used.Add(id);
            _byOriginal[original] = id;
            return id;
        }
    }

    private static readonly Regex TextFile = new("^(?:text/.+|application/(?:json|xml|x-yaml|yaml|csv))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Str(JsonObject o, string key) => Str(o[key]);

    /// <summary>The content of a user message: a string for one text part, else the parts; null when nothing is left.</summary>
    private static JsonNode? UserContent(IEnumerable<JsonObject> parts)
    {
        var items = new List<JsonObject>();
        foreach (var part in parts)
        {
            switch (Str(part, "kind"))
            {
                case "text":
                    if (!string.IsNullOrWhiteSpace(Str(part, "text"))) items.Add(new JsonObject { ["type"] = "text", ["text"] = Str(part, "text") });
                    break;
                case "image":
                    items.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{Str(part, "mediaType")};base64,{Str(part, "data")}" } });
                    break;
                case "file":
                    var media = Str(part, "mediaType") ?? "";
                    if (media == "application/pdf")
                        items.Add(new JsonObject { ["type"] = "file", ["file"] = new JsonObject { ["filename"] = Str(part, "name"), ["file_data"] = $"data:application/pdf;base64,{Str(part, "data")}" } });
                    else if (TextFile.IsMatch(media))
                        items.Add(new JsonObject { ["type"] = "text", ["text"] = $"File {Str(part, "name")}:\n{Encoding.UTF8.GetString(Convert.FromBase64String(Str(part, "data") ?? ""))}" });
                    else
                        throw new AiCapabilityError("files", $"the file {Str(part, "name")} ({media}) cannot be sent to OpenAI: only PDF and text files can");
                    break;
            }
        }
        if (items.Count == 0) return null;
        return items.Count == 1 && Str(items[0], "type") == "text" ? Str(items[0], "text") : new JsonArray([.. items.Select(i => (JsonNode?)i)]);
    }

    private static string ToolContent(AiMessage message)
    {
        if (message.IsError) return string.IsNullOrEmpty(message.Text) ? "Error" : $"Error: {message.Text}";
        return string.IsNullOrEmpty(message.Text) ? NoOutput : message.Text;
    }

    private static List<JsonObject> WireMessages(AiChatRequest request)
    {
        var ids = new CallIds();
        var output = new List<JsonObject>();
        if (!string.IsNullOrEmpty(request.System)) output.Add(new JsonObject { ["role"] = "system", ["content"] = request.System });
        var messages = request.Messages;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            // sent with the assistant message that made its call; one that has none is left out
            if (message.Role == "tool") continue;
            if (message.Role == "user")
            {
                var content = UserContent(message.Parts ?? []);
                if (content is not null) output.Add(new JsonObject { ["role"] = "user", ["content"] = content });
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
            // A call nobody answered would make the API refuse the request
            var answered = calls.Where(c => results.ContainsKey(Str(c, "callId") ?? "")).ToList();
            if (text.Length == 0 && answered.Count == 0) continue;
            var wire = new JsonObject { ["role"] = "assistant" };
            if (text.Length > 0) wire["content"] = text;
            if (answered.Count > 0)
            {
                wire["tool_calls"] = new JsonArray([.. answered.Select(c => (JsonNode?)new JsonObject
                {
                    ["id"] = ids.Map(Str(c, "callId") ?? ""),
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = Str(c, "name"), ["arguments"] = AiJson.Text(c["args"] ?? new JsonObject()) },
                })]);
            }
            output.Add(wire);
            foreach (var c in answered)
            {
                var callId = Str(c, "callId") ?? "";
                output.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = ids.Map(callId), ["content"] = ToolContent(results[callId]) });
            }
        }
        return output;
    }

    /// <summary>Whether a schema meets the rules of strict structured outputs: every object closed (<c>additionalProperties: false</c>) with every property required.</summary>
    private static bool IsStrictSchema(JsonNode? schema, bool root = true)
    {
        if (schema is JsonArray array) return array.All(s => IsStrictSchema(s, false));
        if (schema is not JsonObject node) return true;
        var type = Str(node["type"]);
        if (root && type != "object") return false;
        var properties = node["properties"];
        if (type == "object" || properties is not null)
        {
            if (!(node["additionalProperties"] is JsonValue v && v.TryGetValue<bool>(out var closed) && !closed)) return false;
            var required = node["required"] is JsonArray r ? r.Select(Str).ToList() : [];
            if (properties is JsonObject props && !props.All(p => required.Contains(p.Key))) return false;
        }
        return node.All(p => IsStrictSchema(p.Value, false));
    }

    /// <summary>
    /// The body of <c>POST /chat/completions</c> for a request. Pure: the same request always gives the same body. <paramref name="stream"/> false is the body for a model that cannot stream: no
    /// <c>stream</c>, no <c>stream_options</c>.
    /// </summary>
    public static JsonObject ToBody(AiChatRequest request, bool stream = true)
    {
        var body = new JsonObject { ["model"] = request.Model, ["max_completion_tokens"] = request.MaxOutputTokens };
        if (stream)
        {
            body["stream"] = true;
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        // GPT-6 Sol and Luna take function calling in Chat Completions only with the reasoning off
        if (request.Tools.Count > 0 && OpenAiModels.NeedsNoReasoning(request.Model)) body["reasoning_effort"] = "none";
        else if (request.Effort == "off") body["reasoning_effort"] = OpenAiModels.NeedsNoReasoning(request.Model) ? "none" : "low";
        else if (!string.IsNullOrEmpty(request.Effort)) body["reasoning_effort"] = request.Effort;
        if (request.ResponseSchema is not null)
            body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "response", ["schema"] = request.ResponseSchema.DeepClone(), ["strict"] = IsStrictSchema(request.ResponseSchema) } };
        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray([.. request.Tools.Select(t => (JsonNode?)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.InputSchema.DeepClone() },
            })]);
        }
        // cacheBreakpoints are not sent: the API caches a stable prefix by itself
        body["messages"] = new JsonArray([.. WireMessages(request).Select(m => (JsonNode?)m)]);
        return body;
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Errors
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Takes the key out of a text: the connection's own key, anything shaped like an OpenAI key and a bearer token.</summary>
    public static string ScrubKey(string text, string? key = null)
    {
        var o = string.IsNullOrEmpty(key) ? text : text.Replace(key, "[key]", StringComparison.Ordinal);
        o = Regex.Replace(o, "sk-[A-Za-z0-9_-]{16,}", "[key]");
        o = Regex.Replace(o, "Bearer\\s+[A-Za-z0-9._~+/=-]{8,}", "Bearer [key]", RegexOptions.IgnoreCase);
        return o.Length > MaxMessageChars ? o[..MaxMessageChars] + "..." : o;
    }

    /// <summary>The wording of the context length error of OpenAI and of the endpoints that copy it (they do not all send the code).</summary>
    private static readonly Regex TooLong = new("maximum context length|context[_ ]length|context window|too many (?:input )?tokens|prompt is too long|input is too long|reduce the length", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static long? Seconds(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds >= 0) return (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return Math.Max(0, (long)(at - DateTimeOffset.UtcNow).TotalMilliseconds);
        return null;
    }

    private static long? RetryAfterMs(IReadOnlyDictionary<string, string> headers)
    {
        var raw = headers.GetValueOrDefault("retry-after-ms");
        if (!string.IsNullOrEmpty(raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms) && ms >= 0) return (long)Math.Round(ms, MidpointRounding.AwayFromZero);
        return Seconds(headers.GetValueOrDefault("retry-after"));
    }

    private sealed record ErrorBody(string Message, string Type, string Code);

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString(),
    };

    private static ErrorBody ParseError(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject { } root && root["error"] is JsonObject error) return new ErrorBody(Str(error["message"]) ?? "", Str(error["type"]) ?? "", Text(error["code"]));
        }
        catch (JsonException)
        {
            // not JSON (a gateway's page): the status alone says it
        }
        return new ErrorBody("", "", "");
    }

    private static readonly Regex Billing = new("credit_balance_exhausted|insufficient_quota", RegexOptions.CultureInvariant);
    private static readonly Regex Limit = new("spend_limit|usage_limit", RegexOptions.CultureInvariant);

    private static string Describe(string prefix, ErrorBody error) =>
        $"{prefix}{(error.Type.Length > 0 ? " " + error.Type : "")}{(error.Code.Length > 0 ? $" ({error.Code})" : "")}{(error.Message.Length > 0 ? ": " + error.Message : "")}";

    /// <summary>An error answer of the API: the status decides, the body's code and message say what.</summary>
    private static AiProviderError HttpError(int status, IReadOnlyDictionary<string, string> headers, string text, string key)
    {
        var error = ParseError(text);
        string code;
        if (status is 401 or 403) code = "auth";
        else if (status == 429) code = Billing.IsMatch(error.Code) || error.Type == "insufficient_quota" ? "auth" : Limit.IsMatch(error.Code) ? "bad_request" : "rate_limited";
        else if (status == 413) code = "context_too_long";
        else if (status == 400) code = error.Code == "context_length_exceeded" || TooLong.IsMatch(error.Message) ? "context_too_long" : "bad_request";
        else if (error.Code == "server_is_overloaded") code = "overloaded";
        else if (status is 408 or 409 || status >= 500) code = "unavailable";
        else code = "bad_request";
        var retry = code is "rate_limited" or "overloaded" or "unavailable" ? RetryAfterMs(headers) : null;
        return new AiProviderError(code, ScrubKey(Describe($"OpenAI API error {status}", error), key), retry);
    }

    /// <summary>An error object of the stream (<c>data: {"error": ...}</c>): the HTTP status is already 200, the kind is in the code and type.</summary>
    private static AiProviderError StreamError(JsonNode? raw)
    {
        var error = raw is JsonObject o ? new ErrorBody(Text(o["message"]), Text(o["type"]), Text(o["code"])) : new ErrorBody(Text(raw), "", "");
        var code = "unavailable";
        if (error.Code == "server_is_overloaded") code = "overloaded";
        else if (error.Code.Contains("rate_limit", StringComparison.Ordinal) || error.Type == "rate_limit_error") code = "rate_limited";
        else if (error.Code == "context_length_exceeded" || TooLong.IsMatch(error.Message)) code = "context_too_long";
        else if (error.Code == "invalid_api_key") code = "auth";
        return new AiProviderError(code, ScrubKey(Describe("OpenAI API error", error)));
    }

    /// <summary>What a failed call becomes: the origin and the system's error code, never the key, the path or the text of the failure.</summary>
    private static AiProviderError NetworkError(AiTransportException error, string url, string key) =>
        new("unavailable", ScrubKey($"could not reach the API at {AiHttp.OriginOf(url) ?? "the API"} ({error.Code})", key));

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Answer
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private sealed class PendingCall
    {
        public string? Id;
        public string Name = "";
        public StringBuilder Args = new();
    }

    private static long? Num(JsonNode? v) => v is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= 0 ? (long)d : null;

    private static string TextOf(JsonNode? v) => Str(v) ?? "";

    /// <summary>What an answer (streamed or whole) collects until it can end: the tool calls by index, the usage, the refusal and the finish reason.</summary>
    private sealed class Answer
    {
        private readonly SortedDictionary<int, PendingCall> _calls = [];
        private int? _last;
        public string Refusal = "";
        public string? Finish;
        public JsonObject? Usage;

        private int Next() => _calls.Count == 0 ? 0 : _calls.Keys.Max() + 1;

        /// <summary>A fragment of a tool call: keyed by <c>index</c>; an endpoint without one starts a call with each new id and goes on with the last one.</summary>
        public void AddToolCall(JsonObject fragment)
        {
            var fn = fragment["function"] as JsonObject ?? [];
            var id = Str(fragment["id"]) is { Length: > 0 } s ? s : null;
            int slot;
            if (fragment["index"] is JsonValue iv && iv.TryGetValue<double>(out var di)) slot = (int)di;
            else if (id is not null && (!(_last is { } l && _calls.TryGetValue(l, out var lastCall)) || lastCall.Id != id)) slot = Next();
            else slot = _last ?? 0;
            // some endpoints send index 0 for every call: a new id on a started call is a new call
            if (_calls.TryGetValue(slot, out var known) && known.Id is { Length: > 0 } && id is not null && id != known.Id) slot = Next();
            if (!_calls.TryGetValue(slot, out var call))
            {
                call = new PendingCall();
                _calls[slot] = call;
            }
            _last = slot;
            if (id is not null && string.IsNullOrEmpty(call.Id)) call.Id = id;
            if (Str(fn["name"]) is { Length: > 0 } name && call.Name.Length == 0) call.Name = name;
            if (fn["arguments"] is JsonValue a && a.TryGetValue<string>(out var text)) call.Args.Append(text);
            else if (fn["arguments"] is JsonObject o) call.Args.Append(AiJson.Text(o));
        }

        /// <summary>The events after the text: the whole tool calls in index order, the usage, the end.</summary>
        public IEnumerable<AiChatEvent> Events()
        {
            string? failure = null;
            var emitted = 0;
            foreach (var (slot, call) in _calls)
            {
                if (call.Name.Length == 0)
                {
                    failure ??= "the model sent a tool call without a name";
                    continue;
                }
                JsonNode? args;
                var raw = call.Args.ToString();
                try
                {
                    args = raw.Trim().Length == 0 ? new JsonObject() : JsonNode.Parse(raw);
                }
                catch (JsonException)
                {
                    args = null;
                }
                var valid = args is JsonObject;
                if (!valid) failure ??= $"the model sent tool arguments that are not valid JSON ({call.Name})";
                emitted++;
                yield return AiChatEvent.ToolCall(call.Id is { Length: > 0 } ? call.Id : $"call_{slot}", call.Name, valid ? args : new JsonObject());
            }
            yield return UsageEvent();
            if (failure is not null) yield return AiChatEvent.End("error", failure);
            else if (emitted == 0 && Refusal.Length > 0) yield return AiChatEvent.End("refused", Refusal);
            else if (Finish == "content_filter") yield return AiChatEvent.End("refused", "the content filter stopped the answer");
            else if (Finish == "length") yield return AiChatEvent.End("length");
            // some endpoints end tool calls with `stop`
            else yield return AiChatEvent.End(emitted > 0 ? "tool-calls" : "stop");
        }

        private AiChatEvent UsageEvent()
        {
            if (Usage is null) return AiChatEvent.Usage(0, 0);
            var details = Usage["prompt_tokens_details"] as JsonObject;
            var cached = Num(details?["cached_tokens"]);
            // GPT-5.6 and later write the cache by default; ordinary input is the prompt without what was read from and written to the cache
            var written = Num(details?["cache_write_tokens"]);
            return AiChatEvent.Usage(Math.Max(0, (Num(Usage["prompt_tokens"]) ?? 0) - (cached ?? 0) - (written ?? 0)), Num(Usage["completion_tokens"]) ?? 0, cached, written);
        }
    }

    private static bool Truthy(JsonNode? n) => n switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        _ => true,
    };

    /// <summary>
    /// The events of one answer from the server-sent lines of its stream (<c>data:</c> lines, blanks and comments, as received). The tool calls come out whole after the last chunk, in index order, then the
    /// usage (zeros for an endpoint that sends none) and the end. Throws an <see cref="AiProviderError"/> for an error object and for a stream that ends before a finish reason.
    /// </summary>
    public static async IAsyncEnumerable<AiChatEvent> FromStreamAsync(IAsyncEnumerable<string> lines, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var answer = new Answer();
        await foreach (var raw in lines.WithCancellation(cancellationToken))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") break;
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
            if (Truthy(ev["error"])) throw StreamError(ev["error"]);
            if (ev["usage"] is JsonObject usage) answer.Usage = usage;
            var choice = (ev["choices"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => c["index"] is null || (c["index"] is JsonValue iv && iv.TryGetValue<double>(out var i) && i == 0));
            if (choice is null) continue;
            var delta = choice["delta"] as JsonObject ?? [];
            var reasoning = TextOf(delta["reasoning_content"]) is { Length: > 0 } rc ? rc : TextOf(delta["reasoning"]);
            if (reasoning.Length > 0) yield return AiChatEvent.Reasoning(reasoning);
            if (TextOf(delta["content"]) is { Length: > 0 } content) yield return AiChatEvent.Text(content);
            answer.Refusal += TextOf(delta["refusal"]);
            if (delta["tool_calls"] is JsonArray calls)
            {
                foreach (var fragment in calls.OfType<JsonObject>()) answer.AddToolCall(fragment);
            }
            if (Str(choice["finish_reason"]) is { } finish) answer.Finish = finish;
        }
        if (answer.Finish is null) throw new AiProviderError("unavailable", "the stream of the API ended before the answer was complete");
        foreach (var e in answer.Events()) yield return e;
    }

    /// <summary>The events of a whole answer (the JSON body of a call made without <c>stream</c>): the text in one event, then what a stream gives after its last chunk.</summary>
    public static List<AiChatEvent> FromResponse(JsonNode? json)
    {
        if (json is not JsonObject root || (root["choices"] as JsonArray)?.FirstOrDefault() is not JsonObject choice) throw new AiProviderError("unavailable", "the API answered in a form that is not understood");
        var message = choice["message"] as JsonObject ?? [];
        var events = new List<AiChatEvent>();
        var reasoning = TextOf(message["reasoning_content"]) is { Length: > 0 } rc ? rc : TextOf(message["reasoning"]);
        if (reasoning.Length > 0) events.Add(AiChatEvent.Reasoning(reasoning));
        if (TextOf(message["content"]) is { Length: > 0 } content) events.Add(AiChatEvent.Text(content));
        var answer = new Answer { Refusal = TextOf(message["refusal"]), Finish = Str(choice["finish_reason"]) ?? "stop", Usage = root["usage"] as JsonObject };
        if (message["tool_calls"] is JsonArray calls)
        {
            var index = 0;
            foreach (var call in calls)
            {
                var copy = call is JsonObject o ? (JsonObject)o.DeepClone() : [];
                copy["index"] = index++;
                answer.AddToolCall(copy);
            }
        }
        events.AddRange(answer.Events());
        return events;
    }

    private async IAsyncEnumerable<AiChatEvent> WholeAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var text = await _http.ReadTextAsync(response, cancellationToken);
        JsonNode? json;
        try
        {
            json = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            json = null;
        }
        foreach (var e in FromResponse(json)) yield return e;
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Provider
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private static string? Setting(QdResolvedConnection connection, string name) => connection.Text(name).Trim() is { Length: > 0 } v ? v : null;

    /// <summary>The URL of an API path under the connection's base URL (<c>https://api.openai.com/v1</c> unless <c>baseUrl</c> says otherwise), with <c>?api-version=</c> for Azure.</summary>
    private static string UrlOf(QdResolvedConnection connection, string path)
    {
        var b = (Setting(connection, "baseUrl") ?? DefaultBaseUrl).TrimEnd('/');
        var version = Setting(connection, "apiVersion");
        return $"{b}{path}{(version is null ? "" : "?api-version=" + Uri.EscapeDataString(version))}";
    }

    /// <summary>The key of the connection; required for the API of OpenAI and of Azure, optional for another address (a local server may take none).</summary>
    private static string KeyOf(QdResolvedConnection connection)
    {
        if (Setting(connection, "apiKey") is { } key) return key;
        var host = "api.openai.com";
        if (Setting(connection, "baseUrl") is { } b) host = Uri.TryCreate(b, UriKind.Absolute, out var uri) ? uri.Host : "";
        if (host == "api.openai.com" || Setting(connection, "apiVersion") is not null) throw new AiProviderError("auth", "the connection has no API key");
        return "";
    }

    private static Dictionary<string, string> HeadersOf(QdResolvedConnection connection, string key, string accept)
    {
        var headers = new Dictionary<string, string> { ["accept"] = accept };
        if (key.Length > 0)
        {
            if (Setting(connection, "apiVersion") is not null) headers["api-key"] = key;
            else headers["authorization"] = $"Bearer {key}";
        }
        if (Setting(connection, "organization") is { } organization) headers["openai-organization"] = organization;
        return headers;
    }

    /// <summary>
    /// The models of the API (<c>GET {baseUrl}/models</c>; embeddings, speech, image and moderation models and shut down ones left out), each with its capabilities from the table (or the conservative ones
    /// of an id the table does not know). Throws an <see cref="AiProviderError"/> when the API refuses; used by <see cref="ModelsAsync"/> and the tester.
    /// </summary>
    private async Task<List<AiModelInfo>> ListAsync(QdResolvedConnection connection, CancellationToken cancellationToken)
    {
        var key = KeyOf(connection);
        var url = UrlOf(connection, "/models");
        AiHttpAnswer answer;
        try
        {
            answer = await _http.RequestAsync(HttpMethod.Get, url, HeadersOf(connection, key, "application/json"), null, cancellationToken);
        }
        catch (AiTransportException e)
        {
            throw NetworkError(e, url, key);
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
        if (json?["data"] is not JsonArray data) throw new AiProviderError("unavailable", "the API answered the list of models in a form that is not understood");
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var models = new List<AiModelInfo>();
        foreach (var entry in data.OfType<JsonObject>())
        {
            if (Str(entry["id"]) is not { } id || !OpenAiModels.IsChatModelId(id)) continue;
            if (Str(entry["shutdown_date"]) is { Length: > 0 } shutdown && string.CompareOrdinal(shutdown, today) <= 0) continue;
            models.Add(OpenAiModels.FromApi(id));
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
            // A gateway or an Azure deployment URL may not serve the listing: the table is what is known then
            return OpenAiModels.All();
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
            var message = error is AiProviderError ? error.Message : "the API could not be reached";
            return new QdConnectionTestOutcome(false, ScrubKey(message, key.Length > 0 ? key : null), LatencyMs: started.ElapsedMilliseconds);
        }
    }

    /// <summary>Sends the request; the response of the answer, null when a stop came first.</summary>
    private async Task<HttpResponseMessage?> OpenAsync(string url, QdResolvedConnection connection, string key, bool streaming, string body, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.OpenAsync(HttpMethod.Post, url, HeadersOf(connection, key, streaming ? "text/event-stream" : "application/json"), body, cancellationToken);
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
        var key = KeyOf(connection);
        var url = UrlOf(connection, "/chat/completions");
        var streaming = _capabilities(request.Model)?.Streaming != false;
        var body = AiJson.Text(ToBody(request, streaming));
        if (cancellationToken.IsCancellationRequested) yield break;
        HttpResponseMessage? response = null;
        try
        {
            response = await OpenAsync(url, connection, key, streaming, body, cancellationToken);
            if (response is null) yield break;
            var source = streaming ? FromStreamAsync(_http.ReadLinesAsync(response, cancellationToken), cancellationToken) : WholeAsync(response, cancellationToken);
            await using var events = source.GetAsyncEnumerator(cancellationToken);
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
                    throw new AiProviderError("unavailable", "the connection to the API was lost");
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
