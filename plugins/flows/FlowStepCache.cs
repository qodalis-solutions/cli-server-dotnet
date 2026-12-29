using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The <c>cache: { key, ttlSeconds }</c> option of <c>action.http</c> (GET) and <c>action.command</c> (contract 35.6): a hit skips the call and answers the stored output with
/// <c>cached: true</c>; a success of at most 256 KB is stored under the key and the flow's tag. A debug run reads but never stores. A cache that fails never fails the step.
/// </summary>
/// <summary>What a cached step is about to do: an HTTP call or a command.</summary>
public enum FlowStepCacheKind { Http, Command }

public static class FlowStepCache
{
    /// <summary>The cache namespace of step results.</summary>
    public const string Namespace = "flows.steps";

    /// <summary>A result whose JSON is larger than this (256 KB) is never stored.</summary>
    public const int MaxBytes = 256 * 1024;

    public const int MaxTtlSeconds = 86_400;

    // Counted as Node's JSON.stringify writes it: non-ASCII text is not escaped
    private static readonly JsonSerializerOptions Measure = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Canonical JSON (contract 36): every object's keys sorted recursively by their UTF-8 bytes (ordinal, which is Unicode code point order, not .NET's UTF-16 order), no whitespace, strings
    /// escaped as JavaScript's <c>JSON.stringify</c> does (<c>\"</c>, <c>\\</c>, <c>\b \f \n \r \t</c>, other control characters as lower case <c>\u00xx</c>, a lone surrogate as lower case <c>\udxxx</c>,
    /// everything else raw: <c>System.Text.Json</c>'s default escapes non-ASCII, <c>&lt; &gt; &amp; + '</c>, JavaScript does not), numbers as <c>JSON.stringify</c> writes them, array order kept.
    /// </summary>
    public static string CanonicalJson(JsonNode? value)
    {
        var text = new StringBuilder();
        WriteJson(text, value, sort: true);
        return text.ToString();
    }

    /// <summary>What <c>JSON.stringify(value)</c> writes: the same writer without sorting (a header value that is not text is sent as this).</summary>
    public static string JsStringify(JsonNode? value)
    {
        var text = new StringBuilder();
        WriteJson(text, value, sort: false);
        return text.ToString();
    }

    private static void WriteJson(StringBuilder text, JsonNode? value, bool sort)
    {
        switch (value)
        {
            case null:
                text.Append("null");
                break;
            case JsonObject obj:
                var members = obj.Where(p => p.Key != null).ToList();
                // Canonical: UTF-8 byte order. JSON.stringify: the integer-like keys first in ascending order, the others as they were written (what JavaScript does to an object)
                members = sort ? [.. members.OrderBy(p => Encoding.UTF8.GetBytes(p.Key), ByteOrder)] : JsPropertyOrder(members);
                text.Append('{');
                var first = true;
                foreach (var (name, member) in members)
                {
                    if (!first) text.Append(',');
                    first = false;
                    WriteString(text, name);
                    text.Append(':');
                    WriteJson(text, member, sort);
                }
                text.Append('}');
                break;
            case JsonArray array:
                text.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0) text.Append(',');
                    WriteJson(text, array[i], sort);
                }
                text.Append(']');
                break;
            default:
                if (FlowExpression.IsString(value, out var str)) WriteString(text, str);
                else if (FlowExpression.IsNumber(value, out var number)) text.Append(JsNumber(number));
                else if (value is JsonValue v && v.TryGetValue<bool>(out var flag)) text.Append(flag ? "true" : "false");
                else text.Append(value.ToJsonString(Measure));
                break;
        }
    }

    /// <summary>The order JavaScript gives an object's own keys: canonical array indexes (<c>0</c> to <c>4294967294</c>, no leading zero) ascending, then the others in insertion order.</summary>
    private static List<KeyValuePair<string, JsonNode?>> JsPropertyOrder(List<KeyValuePair<string, JsonNode?>> members)
    {
        static bool Index(string key, out uint value)
        {
            value = 0;
            return key.Length > 0 && key.Length <= 10 && (key == "0" || key[0] != '0') && key.All(char.IsAsciiDigit) && uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value != uint.MaxValue;
        }
        var indexes = members.Where(m => Index(m.Key, out _)).OrderBy(m => { Index(m.Key, out var v); return v; }).ToList();
        return indexes.Count == 0 ? members : [.. indexes, .. members.Where(m => !Index(m.Key, out _))];
    }

    private sealed class ByteOrderComparer : IComparer<byte[]>
    {
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }

    private static readonly IComparer<byte[]> ByteOrder = new ByteOrderComparer();

    private static void WriteString(StringBuilder text, string value)
    {
        text.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                default:
                    if (c < 0x20) text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) text.Append(c).Append(value[++i]);
                    else if (char.IsSurrogate(c)) text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else text.Append(c);
                    break;
            }
        }
        text.Append('"');
    }

    /// <summary>A number as JavaScript writes it (<c>Number::toString</c>): the shortest digits that read back, no exponent from 1e-6 up to 1e21, <c>-0</c> as <c>0</c>, NaN and the infinities as <c>null</c> (as <c>JSON.stringify</c> does).</summary>
    public static string JsNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "null";
        if (value == 0) return "0";
        var negative = value < 0;
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        // digits and the exponent n such that value = 0.d1d2...dk * 10^n
        var exponent = 0;
        var e = shortest.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(shortest[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            shortest = shortest[..e];
        }
        var dot = shortest.IndexOf('.');
        var intPart = dot < 0 ? shortest : shortest[..dot];
        var fraction = dot < 0 ? "" : shortest[(dot + 1)..];
        var digits = (intPart + fraction).TrimStart('0');
        var n = intPart.TrimStart('0').Length + exponent;
        if (intPart.TrimStart('0').Length == 0) n = exponent - (fraction.Length - fraction.TrimStart('0').Length);
        digits = digits.TrimEnd('0');
        var k = digits.Length;
        string result;
        if (k <= n && n <= 21) result = digits + new string('0', n - k);
        else if (0 < n && n <= 21) result = digits[..n] + "." + digits[n..];
        else if (-6 < n && n <= 0) result = "0." + new string('0', -n) + digits;
        else
        {
            var exp = n - 1;
            var sign = exp < 0 ? "-" : "+";
            result = (k == 1 ? digits : digits[..1] + "." + digits[1..]) + "e" + sign + Math.Abs(exp).ToString(CultureInfo.InvariantCulture);
        }
        return negative ? "-" + result : result;
    }

    /// <summary>JavaScript's <c>String(value)</c> for the member kinds a config holds; <paramref name="fallback"/> for an absent or null member.</summary>
    private static string TextOf(JsonNode? value, string fallback)
    {
        if (value == null) return fallback;
        if (FlowExpression.IsString(value, out var text)) return text;
        if (FlowExpression.IsNumber(value, out var number)) return JsNumber(number);
        return JsString(value);
    }

    /// <summary>JavaScript's <c>String(value)</c> for an array, an object or a boolean: an array joins its elements with a comma (null as nothing), an object is <c>[object Object]</c>.</summary>
    private static string JsString(JsonNode? value) => value switch
    {
        null => "",
        JsonArray array => string.Join(",", array.Select(JsString)),
        JsonObject => "[object Object]",
        _ when FlowExpression.IsString(value, out var text) => text,
        _ when FlowExpression.IsNumber(value, out var number) => JsNumber(number),
        _ => JsStringify(value),
    };

    /// <summary>
    /// The canonical JSON of the request a step is about to make, taken from its rendered config (templates and secrets resolved): for HTTP <c>{ body, headers, method, url }</c>
    /// (<c>method</c> defaults to GET, <c>url</c> to the empty text, <c>body</c> to null; header names lower-cased and sorted, values as the step sends them: text as it is, anything
    /// else as <c>JSON.stringify</c> writes it; names that collide once lower-cased are joined with <c>, </c> in the order of their original names, by UTF-8 bytes; a null header is
    /// skipped), for a command <c>{ args, command, input }</c> (<c>args</c> and <c>input</c> null when absent). Contract 36.
    /// </summary>
    public static string Request(FlowStepCacheKind kind, JsonObject config)
    {
        if (kind == FlowStepCacheKind.Command)
            return CanonicalJson(new JsonObject { ["command"] = TextOf(config["command"], ""), ["args"] = config["args"]?.DeepClone(), ["input"] = config["input"]?.DeepClone() });
        var byName = new Dictionary<string, List<(string Name, string Value)>>(StringComparer.Ordinal);
        if (config["headers"] is JsonObject headers)
        {
            foreach (var (name, value) in headers)
            {
                if (value == null) continue;
                var lower = name.ToLowerInvariant();
                if (!byName.TryGetValue(lower, out var list)) byName[lower] = list = [];
                list.Add((name, FlowExpression.IsString(value, out var text) ? text : JsStringify(value)));
            }
        }
        var sent = new JsonObject();
        foreach (var (lower, list) in byName)
            sent[lower] = string.Join(", ", list.OrderBy(e => Encoding.UTF8.GetBytes(e.Name), ByteOrder).Select(e => e.Value));
        var method = FlowExpression.IsString(config["method"], out var m) && m.Length > 0 ? m : "GET";
        return CanonicalJson(new JsonObject { ["method"] = method, ["url"] = TextOf(config["url"], ""), ["headers"] = sent, ["body"] = config["body"]?.DeepClone() });
    }

    /// <summary>The SHA-256 of the text as UTF-8, in lower case hex.</summary>
    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// The entry key inside the namespace: <c>&lt;flowId&gt;:&lt;version&gt;:&lt;nodeId&gt;:&lt;lower case hex of HMAC-SHA-256&gt;</c> (contract 39). The HMAC's key is the 32 bytes of the step cache's
    /// key (<paramref name="secret"/>, see <see cref="FlowStepCacheKey"/>); its message is the UTF-8 bytes of the rendered key, a NUL byte, and the sha256 hex of <paramref name="request"/>.
    /// <c>version</c> is the flow version the run executes (0 for a draft), so a rotated secret, another URL or an edited draft never reads another request's result (contract 36), and nobody
    /// who can only read the cache's key names can work out what a request was.
    /// </summary>
    public static string EntryKey(string flowId, int version, string nodeId, string key, string request, byte[] secret) =>
        $"{flowId}:{version.ToString(CultureInfo.InvariantCulture)}:{nodeId}:{Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"{key}\u0000{Sha256Hex(request)}"))).ToLowerInvariant()}";

    /// <summary>The tag of every entry of a flow; publishing, disabling or deleting the flow deletes it.</summary>
    public static string Tag(string flowId) => $"flow:{flowId}";

    /// <summary>Wraps an executor with the <c>cache</c> option. <paramref name="cache"/> is the view of <see cref="Namespace"/>; null (no cache service): the step just runs. <paramref name="secretKey"/> is the key the entry keys are keyed with; null or a failure: the step runs uncached.</summary>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Wrap(Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> execute, Func<IQdCache?> cache, FlowStepCacheKind kind, Func<Task<byte[]?>> secretKey) => async (ctx, ct) =>
    {
        if (ctx.Config["cache"] is not JsonObject spec || cache() is not { } store) return await execute(ctx, ct);
        var key = FlowExpression.IsString(spec["key"], out var text) ? text : null;
        var ttl = FlowExpression.IsNumber(spec["ttlSeconds"], out var seconds) && seconds >= 1 && seconds == Math.Floor(seconds) ? (int)Math.Min(seconds, MaxTtlSeconds) : (int?)null;
        if (key == null || ttl == null) return await execute(ctx, ct);
        // Without the key (no cache service, or the key cannot be read or made) the step runs uncached and never fails; the warning never carries the key
        byte[]? secret = null;
        try
        {
            secret = await secretKey();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Logger?.Log("warn", $"flows: reading the key of the step cache failed: {ex.Message}");
        }
        if (secret == null) return await execute(ctx, ct);
        var entryKey = EntryKey(ctx.Flow.Id, ctx.Flow.Version, ctx.NodeId, key, Request(kind, ctx.Config), secret);
        if (ctx.Debug)
        {
            // A debug run reads and never stores (and so never holds the lock)
            try
            {
                var hit = await store.GetAsync<JsonNode>(entryKey, ct);
                if (hit.Found && hit.Value != null) return HitOutput(hit.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.Logger?.Log("warn", $"flows: reading the step cache failed: {ex.Message}");
            }
            return await execute(ctx, ct);
        }
        // The wait for another call is bounded by the step's own timeout, which is also the lock's time (contract 40)
        var waitSeconds = Math.Max(1, (int)Math.Ceiling((ctx.TimeoutMs is > 0 ? ctx.TimeoutMs.Value : 300_000) / 1000d));
        while (true)
        {
            var called = false;
            FlowStepResult? own = null;
            try
            {
                // One call per key: the call is the factory of the cache's get-or-create, so concurrent first runs of one key (in this process by its single flight, on other copies
                // by the store's lock) make one call and the others answer its stored result
                var value = await store.GetOrCreateAsync<JsonNode>(entryKey, async () =>
                {
                    called = true;
                    try
                    {
                        own = await execute(ctx, ct);
                    }
                    catch (Exception ex)
                    {
                        throw new StepCallFailed(ex);
                    }
                    // Not stored: thrown out of the factory, the result travels in `own`
                    if (!Storable(own)) throw new StepResultNotStored();
                    return ((FlowStepNext)own).Output!;
                }, new QdCacheOptions { Ttl = ttl, Tags = [Tag(ctx.Flow.Id)], LockSeconds = waitSeconds, FactoryTimeout = waitSeconds + 5 }, ct);
                return called ? own! : HitOutput(value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || called)
            {
                if (called)
                {
                    if (ex is StepCallFailed failed) ExceptionDispatchInfo.Capture(failed.Original).Throw();
                    if (ex is StepResultNotStored) return own!;
                    // The call succeeded but the cache could not keep it: the step is served uncached; a call that did not finish in the cache's time fails the step
                    if (own != null)
                    {
                        ctx.Logger?.Log("warn", $"flows: storing a step result in the cache failed: {ex.Message}");
                        return own;
                    }
                    throw;
                }
                // A caller that waited on another's call whose result was not stored calls itself (nothing will be stored, so without the lock)
                if (ex is StepResultNotStored) return await execute(ctx, ct);
                // The call of the caller it waited on failed: this one calls in turn (the next waiter), unless the run was cancelled meanwhile
                if (ex is StepCallFailed failedBefore)
                {
                    if (ct.IsCancellationRequested) ExceptionDispatchInfo.Capture(failedBefore.Original).Throw();
                    continue;
                }
                ctx.Logger?.Log("warn", $"flows: the step cache failed: {ex.Message}");
                return await execute(ctx, ct);
            }
        }
    };

    /// <summary>The call of this caller failed: the error is shared by the callers that waited on it, and each of them calls in turn (contract 40).</summary>
    private sealed class StepCallFailed(Exception original) : Exception(original.Message)
    {
        public Exception Original { get; } = original;
    }

    /// <summary>The call of this caller succeeded but its result must not be stored (not the <c>out</c> port, no output, too large): thrown out of the factory so nothing is kept.</summary>
    private sealed class StepResultNotStored : Exception;

    /// <summary>A success on the <c>out</c> port with an output (not absent, not null) of at most 256 KB.</summary>
    private static bool Storable(FlowStepResult? result) =>
        result is FlowStepNext { Port: "out", Output: { } output } && Encoding.UTF8.GetByteCount(output.ToJsonString(Measure)) <= MaxBytes;

    private static FlowStepResult HitOutput(JsonNode stored)
    {
        if (stored is JsonObject obj) obj["cached"] = true;
        else stored = new JsonObject { ["value"] = stored, ["cached"] = true };
        return FlowStepResult.Next("out", stored);
    }
}

/// <summary><c>cache.invalidate</c>: deletes entries of a cache namespace by tag and by key (tags and keys are those of the namespace).</summary>
public static class FlowCacheInvalidateStep
{
    /// <summary>At most this many tags and this many keys in one step.</summary>
    public const int Max = 50;

    /// <summary>The namespaces a flow may invalidate: <c>flows.steps</c> and those of the option.</summary>
    public static IReadOnlyList<string> Allowed(IEnumerable<string> options) => [FlowStepCache.Namespace, .. options.Where(n => n != FlowStepCache.Namespace)];

    private static List<string> Strings(JsonNode? node) => node is JsonArray a ? [.. a.Select(x => FlowExpression.IsString(x, out var s) && s.Length > 0 ? s : null).OfType<string>()] : [];

    /// <param name="cache">The server's cache as plugins get it; null: the step is unavailable.</param>
    /// <param name="namespaces">The plugin option <c>cacheNamespaces</c>.</param>
    public static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Create(Func<IQdCache?> cache, Func<IReadOnlyList<string>> namespaces) => async (ctx, ct) =>
    {
        var ns = FlowExpression.IsString(ctx.Config["namespace"], out var text) ? text : "";
        // Checked again here: the definition may predate a change of the option
        var allowed = Allowed(namespaces());
        if (!allowed.Contains(ns)) throw new FlowStepException("namespace_not_allowed", $"a flow may invalidate only {string.Join(", ", allowed)}, not {ns}");
        var tags = Strings(ctx.Config["tags"]);
        var keys = Strings(ctx.Config["keys"]);
        if (tags.Count > Max || keys.Count > Max) throw new FlowStepException("config_error", $"at most {Max} tags and {Max} keys");
        if (tags.Count == 0 && keys.Count == 0) throw new FlowStepException("config_error", "give tags or keys");
        if (cache() is not { } root) throw new FlowStepException("step_unavailable", "the server has no cache service");
        var deleted = 0;
        try
        {
            var view = root.Namespace(ns);
            foreach (var tag in tags) deleted += await view.DeleteByTagAsync(tag, ct);
            foreach (var key in keys) if (await view.DeleteAsync(key, ct)) deleted++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FlowStepException("cache_error", ex.Message);
        }
        return FlowStepResult.Next("out", new JsonObject { ["namespace"] = ns, ["deleted"] = deleted });
    };
}
