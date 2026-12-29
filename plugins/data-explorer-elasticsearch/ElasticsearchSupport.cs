using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Elasticsearch;

/// <summary>A request line and its optional JSON body, read.</summary>
/// <param name="Method">The HTTP method, upper case.</param>
/// <param name="Path">The path as written (no query string, no fragment).</param>
/// <param name="Querystring">The query string parameters, in order.</param>
/// <param name="Body">The JSON body, or <c>null</c> when there is none.</param>
internal sealed record ElasticsearchRequest(string Method, string Path, Dictionary<string, string> Querystring, JsonNode? Body);

/// <summary>An error the cluster answered (status 400 and above), carrying the engine's reason as its message.</summary>
internal sealed class ElasticsearchEngineException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Pure helpers of the Elasticsearch data explorer provider: reading a request line, flattening a mapping, turning a search
/// response into rows, and reading an error answer. Nothing here talks to a cluster.
/// </summary>
internal static class ElasticsearchSupport
{
    /// <summary>The most documents a <c>from</c>/<c>size</c> search reaches (<c>index.max_result_window</c>).</summary>
    public const int MaxResultWindow = 10000;

    private static readonly string[] AllowedMethods = ["GET", "POST", "PUT", "DELETE", "HEAD"];

    /// <summary>Reads <c>VERB /path?x=y</c> (or a bare path) plus an optional JSON body, the form the explorer has always accepted.</summary>
    public static ElasticsearchRequest ParseRequest(string query)
    {
        var lines = query.Trim().Split('\n');
        var firstLine = lines[0].Trim();
        var bodyText = string.Join('\n', lines.Skip(1)).Trim();
        var body = bodyText.Length > 0 ? ParseJsonKeepingBigIntegers(bodyText) : null;

        string method;
        string target;
        // Convenience shortcut: bare path without verb (starts with _ or /)
        if (firstLine.StartsWith('_') || firstLine.StartsWith('/'))
        {
            method = "GET";
            target = firstLine.StartsWith('/') ? firstLine : "/" + firstLine;
        }
        else
        {
            var space = firstLine.IndexOf(' ');
            if (space == -1) throw new InvalidOperationException($"Invalid query format. Expected \"VERB /path\" or a bare path starting with \"_\" or \"/\". Got: {firstLine}");
            method = firstLine[..space].ToUpperInvariant();
            target = firstLine[(space + 1)..].Trim();
            if (!target.StartsWith('/')) target = "/" + target;
            if (!AllowedMethods.Contains(method)) throw new InvalidOperationException($"Unsupported HTTP method: {method}. Allowed: {string.Join(", ", AllowedMethods)}");
        }

        var hash = target.IndexOf('#');
        var noFragment = hash < 0 ? target : target[..hash];
        var mark = noFragment.IndexOf('?');
        var path = mark < 0 ? noFragment : noFragment[..mark];
        // A "." or ".." segment (also percent-encoded, up to three times) would walk out of the index the checks looked at
        foreach (var segment in path.Split('/'))
        {
            var text = segment;
            for (var i = 0; i < 3; i++)
            {
                string decoded;
                try
                {
                    decoded = Uri.UnescapeDataString(text);
                }
                catch (UriFormatException)
                {
                    break;
                }
                if (decoded == text) break;
                text = decoded;
            }
            if (text is "." or "..") throw new InvalidOperationException("Invalid query format: the path holds a \".\" or \"..\" segment");
        }
        var querystring = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mark >= 0)
        {
            foreach (var pair in noFragment[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var name = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
                var value = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                querystring[name] = value;
            }
        }
        return new ElasticsearchRequest(method, path, querystring, body);
    }

    /// <summary>The segments of a path.</summary>
    public static string[] SegmentsOf(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Whether a path is a <c>_cat</c> endpoint.</summary>
    public static bool IsCatPath(string path) => path.Contains("/_cat/", StringComparison.Ordinal) || path == "/_cat";

    /// <summary>Whether a path is a search (its answer holds <c>hits.hits</c>): <c>_search</c>, and the scroll and template forms of it.</summary>
    public static bool IsSearchPath(string path)
    {
        var segments = SegmentsOf(path);
        var at = Array.LastIndexOf(segments, "_search");
        return at >= 0 && (at == segments.Length - 1 || (at == segments.Length - 2 && segments[at + 1] is "scroll" or "template"));
    }

    /// <summary>Whether a path is exactly <c>[/&lt;indices&gt;]/_search</c>: the request whose size and timeout the provider may set.</summary>
    public static bool IsPlainSearchPath(string path)
    {
        var segments = SegmentsOf(path);
        return segments.Length > 0 && segments[^1] == "_search" && segments[..^1].All(s => !s.StartsWith('_') || s == "_all");
    }

    /// <summary>The index part of a <c>_search</c> path as written (<c>/a,b</c>), or an empty text for a cluster-wide search.</summary>
    public static string IndexPartOf(string path)
    {
        var segments = SegmentsOf(path);
        return segments.Length > 1 ? "/" + string.Join('/', segments[..^1]) : string.Empty;
    }

    // ── Mapping ─────────────────────────────────────────────────────

    /// <summary>Flattens mapping properties with dots (objects and nested alike); a multi-field is <c>name.sub</c>.</summary>
    public static List<DataExplorerField> FlattenMapping(JsonObject? properties, string prefix = "")
    {
        var fields = new List<DataExplorerField>();
        foreach (var (key, node) in properties ?? [])
        {
            var name = prefix.Length > 0 ? $"{prefix}.{key}" : key;
            if (node is not JsonObject value) continue;
            if (value["properties"] is JsonObject nested)
            {
                fields.AddRange(FlattenMapping(nested, name));
                continue;
            }
            fields.Add(new DataExplorerField { Name = name, Type = value["type"]?.GetValue<string>() ?? "object", Nullable = true });
            if (value["fields"] is JsonObject subs)
            {
                foreach (var (sub, def) in subs)
                    fields.Add(new DataExplorerField { Name = $"{name}.{sub}", Type = (def as JsonObject)?["type"]?.GetValue<string>() ?? "object", Nullable = true });
            }
        }
        return fields;
    }

    /// <summary>The mapping properties of an index answer: the entry named <paramref name="index"/>, else the only entry.</summary>
    public static JsonObject? PropertiesOf(JsonNode? answer, string index)
    {
        if (answer is not JsonObject data) return null;
        var entry = data[index] ?? data.Select(p => p.Value).FirstOrDefault();
        return entry?["mappings"]?["properties"] as JsonObject;
    }

    // ── Hits ────────────────────────────────────────────────────────

    /// <summary>
    /// Hits as a table: <c>_id</c>, <c>_index</c>, <c>_score</c>, then the keys of <c>_source</c> in the order first seen, then <c>fields</c>,
    /// <c>highlight</c> and <c>sort</c> when some hit has them (a key of <c>_source</c> of the same name wins). When <paramref name="columns"/> is
    /// given the rows are laid out on those columns (a later chunk of an export keeps the header of the first).
    /// </summary>
    public static (List<string> Columns, List<object?[]> Rows) HitsToTable(IReadOnlyList<JsonObject> hits, List<string>? columns = null, bool includeSort = true)
    {
        var layout = columns;
        if (layout == null)
        {
            var seen = new HashSet<string>(["_id", "_index", "_score"], StringComparer.Ordinal);
            var sources = new List<string>();
            foreach (var hit in hits)
            {
                if (hit["_source"] is not JsonObject source) continue;
                foreach (var (key, _) in source)
                {
                    if (seen.Add(key)) sources.Add(key);
                }
            }
            var extras = new[] { "fields", "highlight", "sort" }.Where(name => !seen.Contains(name) && (includeSort || name != "sort") && hits.Any(hit => hit.ContainsKey(name))).ToList();
            layout = ["_id", "_index", "_score", .. sources, .. extras];
        }
        var rows = hits.Select(hit => layout.Select(column =>
        {
            if (column is "_id" or "_index" or "_score") return ToPlain(hit[column]);
            if (hit["_source"] is JsonObject source && source.ContainsKey(column)) return ToPlain(source[column]);
            return column is "fields" or "highlight" or "sort" && (includeSort || column != "sort") ? ToPlain(hit[column]) : null;
        }).ToArray()).ToList();
        return (layout, rows);
    }

    // ── Errors ──────────────────────────────────────────────────────

    /// <summary>The message of a failed request: the status and the engine's reason, as <c>Elasticsearch answered 400: reason (type)</c>.</summary>
    public static string EngineMessage(int status, JsonNode? body, string fallback)
    {
        var engine = (body as JsonObject)?["error"];
        string reason;
        var type = string.Empty;
        if (engine is JsonObject error)
        {
            var errorReason = error["reason"]?.GetValue<string>();
            var errorType = error["type"]?.GetValue<string>();
            reason = errorReason ?? errorType ?? fallback;
            if (errorReason != null && errorType != null) type = $" ({errorType})";
        }
        else if (engine is JsonValue text && text.TryGetValue<string>(out var value)) reason = value;
        else reason = fallback;
        return $"Elasticsearch answered {status}: {reason}{type}";
    }

    // ── Big integers ────────────────────────────────────────────────

    private static bool BeyondSafeInteger(ReadOnlySpan<char> digits)
    {
        var significant = digits.TrimStart('0');
        const string max = "9007199254740991";
        return significant.Length > max.Length || (significant.Length == max.Length && significant.CompareTo(max, StringComparison.Ordinal) > 0);
    }

    /// <summary>
    /// Rewrites JSON text so an integer literal beyond 2^53 - 1 (a <c>long</c> field's value, a document count of a huge index) becomes a string
    /// holding its digits instead of a number a reader may round. Every other value is left as written.
    /// </summary>
    public static string QuoteBigIntegers(string text, bool marked = false) => QuoteBigIntegers(text, marked ? BigIntegerMarkEscapedOf(NewMark()) : null);

    /// <summary>As above, with the (escaped) mark to put in front of each big integer, or null for none.</summary>
    internal static string QuoteBigIntegers(string text, string? markEscaped)
    {
        StringBuilder? output = null;
        var last = 0;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch == '"')
            {
                i++;
                while (i < text.Length && text[i] != '"') i += text[i] == '\\' ? 2 : 1;
                i++;
            }
            else if (ch == '-' || (ch >= '0' && ch <= '9'))
            {
                var j = i + (ch == '-' ? 1 : 0);
                var digitsStart = j;
                while (j < text.Length && text[j] >= '0' && text[j] <= '9') j++;
                var integerOnly = j >= text.Length || text[j] is not ('.' or 'e' or 'E');
                if (integerOnly && j > digitsStart && BeyondSafeInteger(text.AsSpan(digitsStart, j - digitsStart)))
                {
                    output ??= new StringBuilder();
                    output.Append(text, last, i - last).Append('"').Append(markEscaped ?? string.Empty).Append(text, i, j - i).Append('"');
                    last = j;
                }
                while (j < text.Length && (char.IsAsciiDigit(text[j]) || text[j] is '.' or 'e' or 'E' or '+' or '-')) j++;
                i = j;
            }
            else
            {
                i++;
            }
        }
        if (output == null) return text;
        return output.Append(text, last, text.Length - last).ToString();
    }

    /// <summary>
    /// Parses JSON text keeping big integers exact (see <see cref="QuoteBigIntegers"/>). With <paramref name="marked"/> (an answer's values) a big
    /// integer is a marked string that <see cref="ToPlain"/> reads as a <see cref="BigInteger"/>, so the engine sends the exact digits and names the
    /// type <c>bigint</c>, as the other servers do.
    /// </summary>
    public static JsonNode? ParseJsonKeepingBigIntegers(string text, bool marked = false)
    {
        // A mark of this call only (random, kept with the parsed answer): a stored text that starts with a fixed mark cannot turn into a big integer
        var mark = marked ? NewMark() : null;
        var node = JsonNode.Parse(QuoteBigIntegers(text, mark == null ? null : BigIntegerMarkEscapedOf(mark)), null, new JsonDocumentOptions { AllowTrailingCommas = false });
        if (node != null && mark != null) Marks.AddOrUpdate(node, mark);
        return node;
    }

    private static string NewMark() => "\u0001bigint" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant() + ":";

    private static string BigIntegerMarkEscapedOf(string mark) => "\\u0001" + mark["\u0001".Length..];

    /// <summary>The mark of each parsed answer (keyed by its root node).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonNode, string> Marks = new();

    /// <summary>Finds every mark an outgoing body can still hold (a big integer of an earlier answer, sent back) so it can go as plain digits.</summary>
    internal static readonly System.Text.RegularExpressions.Regex AnyMarkEscaped = new(@"\\u0001bigint[0-9a-f]{12}:", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // ── Plain values ────────────────────────────────────────────────

    /// <summary>A JSON node as plain values the engine normalises: text, <c>long</c>, <c>double</c>, <c>bool</c>, lists and ordered dictionaries.</summary>
    public static object? ToPlain(JsonNode? node) => ToPlain(node, node != null && Marks.TryGetValue(node.Root, out var found) ? found : null);

    private static object? ToPlain(JsonNode? node, string? mark)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
            {
                var map = new OrderedDictionary<string, object?>();
                foreach (var (key, value) in obj) map[key] = ToPlain(value, mark);
                return map;
            }
            case JsonArray array:
                return array.Select(n => ToPlain(n, mark)).ToList();
            case JsonValue value:
            {
                if (value.TryGetValue<JsonElement>(out var element)) return FromElement(element, mark);
                if (value.TryGetValue<string>(out var text)) return mark != null && text.StartsWith(mark, StringComparison.Ordinal) ? BigInteger.Parse(text.AsSpan(mark.Length), CultureInfo.InvariantCulture) : text;
                if (value.TryGetValue<bool>(out var flag)) return flag;
                if (value.TryGetValue<long>(out var number)) return number;
                return value.TryGetValue<double>(out var real) ? real : value.ToJsonString();
            }
            default:
                return null;
        }
    }

    private static object? FromElement(JsonElement element, string? mark) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() is { } s && mark != null && s.StartsWith(mark, StringComparison.Ordinal) ? BigInteger.Parse(s.AsSpan(mark.Length), CultureInfo.InvariantCulture) : element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => element.TryGetInt64(out var number) && !element.GetRawText().AsSpan().ContainsAny('.', 'e', 'E') ? number : element.GetDouble(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => ToPlain(JsonNode.Parse(element.GetRawText()), mark),
    };

    /// <summary>A number as text, as the cat answers it (<c>docs.count</c> is a text there).</summary>
    public static string? Cell(JsonNode? value)
    {
        if (value is null) return null;
        var plain = ToPlain(value);
        var text = plain switch { string s => s, IFormattable f => f.ToString(null, CultureInfo.InvariantCulture), _ => plain?.ToString() };
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
