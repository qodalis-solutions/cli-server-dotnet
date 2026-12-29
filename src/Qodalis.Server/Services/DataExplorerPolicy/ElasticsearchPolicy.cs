using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>The request line of an Elasticsearch query text, as the server will read it.</summary>
internal sealed record EsRequestLine(string Verb, string Path, bool Undecodable, List<(string Name, string Value)> Parameters);

/// <summary>The Elasticsearch checks: read-only by the decoded path, the indices named, the masked fields.</summary>
internal static class ElasticsearchPolicy
{
    /// <summary>The Elasticsearch endpoints that return values of fields as text or by their own query language, which the mask of result keys does not read.</summary>
    internal static readonly HashSet<string> MaskRefusedSegments = new(StringComparer.Ordinal) { "_sql", "_xpack", "_eql", "_esql", "_terms_enum", "_termvectors", "_mtermvectors", "_graph" };

    /// <summary>Body keys whose whole value is refused on a source with masks: new fields built by scripts.</summary>
    internal static readonly HashSet<string> ScriptKeys = new(StringComparer.Ordinal) { "script_fields", "runtime_mappings" };

    /// <summary>Body keys holding a field name or a list of them (strings, or documents with a <c>field</c>): <c>field</c>, <c>fields</c>, <c>docvalue_fields</c>, <c>stored_fields</c> and <c>default_field</c>.</summary>
    internal static readonly HashSet<string> FieldListKeys = new(StringComparer.Ordinal) { "field", "fields", "docvalue_fields", "stored_fields", "default_field" };

    /// <summary>The <c>_source</c> filter: its names are exact or masked in the result by key, so only a wildcard is refused there.</summary>
    internal static readonly HashSet<string> SourceFilterKeys = new(StringComparer.Ordinal) { "_source", "includes", "excludes" };

    /// <summary>URL parameters that name fields, as a comma separated list (<c>sort</c> items may end in <c>:asc</c> or <c>:desc</c>, in any case).</summary>
    internal static readonly HashSet<string> FieldParameters = new(StringComparer.Ordinal) { "sort", "docvalue_fields", "stored_fields", "fields" };

    /// <summary>URL parameters of the <c>_source</c> filter.</summary>
    internal static readonly HashSet<string> SourceParameters = new(StringComparer.Ordinal) { "_source", "_source_includes", "_source_excludes", "_source_include", "_source_exclude" };

    /// <summary>URL parameters that name the default field of a query string <c>q</c>.</summary>
    internal static readonly HashSet<string> DefaultFieldParameters = new(StringComparer.Ordinal) { "df", "default_field" };

    /// <summary>Whether a body key holds script code: <c>script</c>, <c>source</c>, <c>inline</c> and every <c>*_script</c>.</summary>
    internal static bool IsScriptKey(string key) => key == "script" || key == "source" || key == "inline" || key.EndsWith("_script", StringComparison.Ordinal);

    /// <summary>The first name in a script's text (identifiers and dotted names, also inside quotes) that is a masked field.</summary>
    internal static string? ScriptMaskHit(string text, PatternSet patterns)
    {
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (!(JsText.IsAsciiLetter(c) || c == '_'))
            {
                i++;
                continue;
            }
            var j = i + 1;
            while (j < text.Length && (JsText.IsWordChar(text[j]) || text[j] == '.' || text[j] == '-')) j++;
            var hit = Patterns.FieldMaskHit(text[i..j], patterns);
            if (hit is not null) return hit;
            i = j;
        }
        return null;
    }

    /// <summary>
    /// Why a field name written in a request is refused on a source with masks or drops: it holds a wildcard (the request must
    /// name fields exactly, so the name can be checked exactly: <c>fields: ["c*"]</c> covers <c>contact.email</c> without saying
    /// so), or it is (or goes through) a masked field, or it is longer than the policy reads.
    /// </summary>
    internal static string? FieldError(string field, PatternSet patterns)
    {
        if (Patterns.HasWildcard(field)) return Limits.MaskedRefusal("a wildcard field name (name the fields exactly)");
        return Patterns.FieldPathError(field, patterns);
    }

    private static string StripSign(string value) => value.Length > 0 && (value[0] == '+' || value[0] == '-') ? value[1..] : value;

    private static bool IsText(JsonNode? node, out string text)
    {
        text = string.Empty;
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            text = s;
            return true;
        }
        return false;
    }

    /// <summary>Walks a parsed Elasticsearch body for a masked field named in a place that returns its values under another key.</summary>
    internal static string? MaskWalk(JsonNode? value, string? key, PatternSet patterns, int depth, bool inAggs, bool inScript)
    {
        if (depth > Limits.MaxMaskWalkDepth) return Limits.MaskedRefusal("a request nested this deeply");
        if (IsText(value, out var text))
        {
            if (inScript)
            {
                var hit = ScriptMaskHit(text, patterns);
                return hit is not null ? Limits.MaskedColumnMessage(hit) : Limits.MaskedRefusal("a script (it can build a field name)");
            }
            if (key is not null && (FieldListKeys.Contains(key) || key == "sort")) return FieldError(StripSign(text), patterns);
            if (key is not null && SourceFilterKeys.Contains(key) && Patterns.HasWildcard(text)) return Limits.MaskedRefusal("a wildcard field name (name the fields exactly)");
            return null;
        }
        if (value is JsonArray array)
        {
            foreach (var item in array)
            {
                var error = MaskWalk(item, key, patterns, depth + 1, inAggs, inScript);
                if (error is not null) return error;
            }
            return null;
        }
        if (value is not JsonObject obj) return null;
        foreach (var (k, v) in obj)
        {
            if (ScriptKeys.Contains(k)) return Limits.MaskedRefusal(k);
            // A key under `sort` is a field name (exact); under an aggregation any key may be one
            if ((key == "sort" || inAggs) && !k.StartsWith('_'))
            {
                var error = key == "sort" ? FieldError(k, patterns) : Patterns.FieldPathError(k, patterns);
                if (error is not null) return error;
            }
            // highlight: { fields: { email: {} } } (or a list of such documents)
            if (k == "highlight" && v is JsonObject highlight)
            {
                highlight.TryGetPropertyValue("fields", out var fields);
                var documents = new List<JsonNode?>();
                if (fields is JsonArray list) documents.AddRange(list);
                else documents.Add(fields);
                foreach (var document in documents)
                {
                    if (document is not JsonObject names) continue;
                    foreach (var (name, _) in names)
                    {
                        var error = FieldError(name, patterns);
                        if (error is not null) return error;
                    }
                }
            }
            var inner = MaskWalk(v, k, patterns, depth + 1, inAggs || k == "aggs" || k == "aggregations", inScript || IsScriptKey(k));
            if (inner is not null) return inner;
        }
        return null;
    }

    /// <summary>The JSON documents of an Elasticsearch body (one, or one per line for <c>_msearch</c>); null when a line is not JSON.</summary>
    internal static List<JsonNode?>? BodyDocuments(string body)
    {
        if (StrictJson.TryParse(body, out var whole) == StrictJsonStatus.Ok) return [whole];
        // newline-delimited
        var documents = new List<JsonNode?>();
        var start = 0;
        while (start <= body.Length)
        {
            var nl = body.IndexOf('\n', start);
            var end = nl < 0 ? body.Length : nl;
            var line = body[start..end];
            if (JsText.Trim(line).Length > 0)
            {
                if (StrictJson.TryParse(line, out var doc) != StrictJsonStatus.Ok) return null;
                documents.Add(doc);
            }
            if (nl < 0) break;
            start = nl + 1;
        }
        return documents;
    }

    /// <summary>The text after the first line of a query text (the body of the request), trimmed.</summary>
    internal static string BodyOf(string query)
    {
        var trimmed = JsText.Trim(query);
        var nl = trimmed.IndexOf('\n');
        return nl < 0 ? string.Empty : trimmed[(nl + 1)..];
    }

    /// <summary>
    /// Why an Elasticsearch request is refused on a source with <c>MaskColumns</c> or <c>DropColumns</c>: it names a masked field
    /// where its values come back under another key, or in a language the mask does not read. Read from the parsed JSON body (a
    /// body that is not valid JSON is refused): the string value of a <c>field</c> key (aggregations, <c>collapse</c>) and <c>fields</c>,
    /// <c>docvalue_fields</c>, <c>stored_fields</c>, <c>sort</c> (also as URL parameters), a key under <c>highlight</c> or <c>aggs</c>/<c>aggregations</c>,
    /// every <c>script_fields</c> and <c>runtime_mappings</c>, and any <c>script</c> or <c>source</c> text (a script can build the name of a
    /// field); the SQL, EQL and terms endpoints (<c>_sql</c>, <c>_eql</c>, <c>_terms_enum</c>, <c>_termvectors</c>, ...).
    /// </summary>
    internal static string? MaskError(DataExplorerProviderOptions options, string query)
    {
        var patterns = Patterns.ColumnPatternsOf(options).All;
        if (patterns.Size == 0) return null;
        var line = RequestLine(query);
        if (line.Undecodable) return Limits.MaskedRefusal("an encoded path");
        var segment = line.Path.Split('/').FirstOrDefault(s => MaskRefusedSegments.Contains(JsText.ToLower(s)));
        if (segment is not null) return Limits.MaskedRefusal(segment);
        string? queryString = null;
        var defaultField = false;
        foreach (var (name, text) in line.Parameters)
        {
            if (name == "source")
            {
                var error = BodyError(text, patterns);
                if (error is not null) return error;
            }
            else if (FieldParameters.Contains(name))
            {
                foreach (var item in text.Split(','))
                {
                    var error = ParameterFieldError(item, name == "sort", patterns);
                    if (error is not null) return error;
                }
            }
            else if (SourceParameters.Contains(name))
            {
                if (text.Split(',').Any(Patterns.HasWildcard)) return Limits.MaskedRefusal("a wildcard field name (name the fields exactly)");
            }
            else if (name == "q")
            {
                queryString = text;
            }
            else if (DefaultFieldParameters.Contains(name))
            {
                // The default field decides which field a bare `q` searches: a masked one refuses every `q`
                if (FieldError(text, patterns) is not null) defaultField = true;
            }
        }
        if (queryString is not null)
        {
            var error = defaultField ? Limits.MaskedRefusal("a query string `q` with a masked or wildcard default field (df)") : QueryStringError(queryString, patterns);
            if (error is not null) return error;
        }
        var body = JsText.Trim(BodyOf(query));
        return body.Length > 0 ? BodyError(body, patterns) : null;
    }

    /// <summary>
    /// Why one item of a field list parameter is refused: a sign (<c>-email</c>) and, for <c>sort</c>, a direction (<c>email:asc</c>, in
    /// any case: Elasticsearch takes <c>:ASC</c> and <c>:Desc</c> too) are not part of the field name.
    /// </summary>
    internal static string? ParameterFieldError(string item, bool sort, PatternSet patterns)
    {
        // `+email` arrives as ` email` (a `+` in a URL is a space)
        var unsigned = JsText.Trim(StripSign(JsText.Trim(item)));
        var field = sort ? StripDirection(unsigned) : unsigned;
        return FieldError(field, patterns) ?? (field == unsigned ? null : FieldError(unsigned, patterns));
    }

    /// <summary>The text without a trailing <c>:letters</c> (<c>:asc</c>, <c>:DESC</c>).</summary>
    private static string StripDirection(string text)
    {
        var colon = text.LastIndexOf(':');
        if (colon < 0) return text;
        for (var i = colon + 1; i < text.Length; i++) if (!JsText.IsAsciiLetter(text[i])) return text;
        return text[..colon];
    }

    private static bool IsQueryStringChar(char c) => JsText.IsAsciiLetter(c) || JsText.IsAsciiDigit(c) || c == '_' || c == '.' || c == '@' || c == '*' || c == '?' || c == '-';

    /// <summary>
    /// Why a query string <c>q</c> is refused on a source with masks: it names a masked field (<c>email:foo</c>, <c>_exists_:email</c>,
    /// <c>contact.email:x</c>) or writes a wildcard where a field goes (<c>em*:foo</c>). Read word by word in one pass: a word followed
    /// by a colon is a field; <c>_exists_</c> and <c>_missing_</c> take the next word as one.
    /// </summary>
    internal static string? QueryStringError(string text, PatternSet patterns)
    {
        var previousIsExists = false;
        var i = 0;
        while (i < text.Length)
        {
            if (!IsQueryStringChar(text[i]))
            {
                i++;
                continue;
            }
            var start = i;
            while (i < text.Length && IsQueryStringChar(text[i])) i++;
            var word = text[start..i];
            var j = i;
            while (j < text.Length && JsText.IsSpace(text[j])) j++;
            var field = j < text.Length && text[j] == ':';
            if (field || previousIsExists)
            {
                var error = FieldError(word, patterns);
                if (error is not null) return error;
            }
            previousIsExists = field && (word == "_exists_" || word == "_missing_");
        }
        return null;
    }

    internal static string? BodyError(string body, PatternSet patterns)
    {
        var documents = BodyDocuments(body);
        if (documents is null) return Limits.MaskedRefusal("a body that is not JSON");
        foreach (var document in documents)
        {
            var error = MaskWalk(document, null, patterns, 0, false, false);
            if (error is not null) return error;
        }
        return null;
    }

    // ── Elasticsearch ───────────────────────────────────────────────

    private static readonly string[] ReadPostEndpoints = ["_search", "_count", "_msearch", "_mget", "_field_caps", "_validate/query"];

    private static bool IsLineTerminator(char c) => c == '\n' || c == '\r' || c == 0x2028 || c == 0x2029;

    /// <summary>
    /// The index part of a POST read endpoint (<c>^(.*)\/(_search|_count|_msearch|_mget|_field_caps|_validate\/query)$</c>), or
    /// null when the path is not one. The index part may hold no line terminator (a regular expression dot).
    /// </summary>
    internal static string? ReadPostPrefix(string path)
    {
        foreach (var endpoint in ReadPostEndpoints)
        {
            if (path.Length < endpoint.Length + 1) continue;
            if (!path.EndsWith(endpoint, StringComparison.Ordinal) || path[path.Length - endpoint.Length - 1] != '/') continue;
            var prefix = path[..(path.Length - endpoint.Length - 1)];
            if (prefix.Any(IsLineTerminator)) continue;
            return prefix;
        }
        return null;
    }

    /// <summary>Percent-decodes a text again and again (at most 3 times); null when it still holds a <c>%</c> after that, or is no valid encoding.</summary>
    internal static string? DecodeRepeatedly(string text)
    {
        var current = text;
        for (var n = 0; n < 3 && current.Contains('%'); n++)
        {
            if (!JsText.TryDecodeUriComponent(current, out var decoded)) return null;
            current = decoded;
        }
        return current.Contains('%') ? null : current;
    }

    /// <summary>The URL parameters of a request line, decoded as written (a parameter that does not decode is kept as it is).</summary>
    internal static List<(string Name, string Value)> Parameters(string rawQuery)
    {
        string Decode(string text) => JsText.TryDecodeUriComponent(text.Replace('+', ' '), out var decoded) ? decoded : text;
        var result = new List<(string, string)>();
        var start = 0;
        while (start <= rawQuery.Length && result.Count < 256)
        {
            var amp = rawQuery.IndexOf('&', start);
            var end = amp < 0 ? rawQuery.Length : amp;
            if (end > start)
            {
                var pair = rawQuery[start..end];
                var eq = pair.IndexOf('=');
                result.Add(eq < 0 ? (Decode(pair), string.Empty) : (Decode(pair[..eq]), Decode(pair[(eq + 1)..])));
            }
            if (amp < 0) break;
            start = amp + 1;
        }
        return result;
    }

    private static readonly string[] Verbs = ["GET", "POST", "PUT", "DELETE", "HEAD", "PATCH"];

    /// <summary>
    /// The verb, the path with each segment's percent-encoding decoded (Elasticsearch decodes the path: <c>/orders%2Csecret/_search</c>
    /// searches two indices, <c>/logs/%5Fdoc/x</c> indexes a document) and the URL parameters. The path is cut at <c>?</c> or <c>#</c> (the
    /// HTTP client drops the fragment). <c>Undecodable</c> when a segment still holds a <c>%</c> after 3 rounds, is not a valid encoding,
    /// or holds a <c>/</c> or <c>\</c> once decoded (an encoded slash would change the segments).
    /// </summary>
    internal static EsRequestLine RequestLine(string query)
    {
        var trimmed = JsText.Trim(query);
        var nl = trimmed.IndexOf('\n');
        var first = JsText.Trim(nl < 0 ? trimmed : trimmed[..nl]);
        // ^(GET|POST|PUT|DELETE|HEAD|PATCH)\s+(\S+) without regard to the case of ASCII letters
        string? verb = null;
        string? raw = null;
        foreach (var candidate in Verbs)
        {
            if (first.Length > candidate.Length && string.Compare(first, 0, candidate, 0, candidate.Length, StringComparison.OrdinalIgnoreCase) == 0
                && JsText.IsSpace(first[candidate.Length]) && first[..candidate.Length].All(c => c < 0x80))
            {
                var at = candidate.Length;
                while (at < first.Length && JsText.IsSpace(first[at])) at++;
                var end = at;
                while (end < first.Length && !JsText.IsSpace(first[end])) end++;
                if (end > at)
                {
                    verb = candidate;
                    raw = first[at..end];
                    break;
                }
            }
        }
        verb ??= "GET";
        raw ??= first;
        var full = raw.StartsWith('/') ? raw : "/" + raw;
        var hash = full.IndexOf('#');
        var noFragment = hash < 0 ? full : full[..hash];
        var mark = noFragment.IndexOf('?');
        var rawPath = mark < 0 ? noFragment : noFragment[..mark];
        // A leading and a trailing slash are no segment; an empty one (`//`), `.` and `..` (also written `%2e%2e`) are refused
        var parts = rawPath.Split('/').ToList();
        if (parts[0].Length == 0) parts.RemoveAt(0);
        if (parts.Count > 0 && parts[^1].Length == 0) parts.RemoveAt(parts.Count - 1);
        var segments = parts.Select(DecodeRepeatedly).ToList();
        var undecodable = segments.Any(s => s is null || s.Contains('\\') || s.Contains('/') || s.Length == 0 || s == "." || s == "..");
        return new EsRequestLine(
            verb,
            undecodable ? rawPath : "/" + string.Join('/', segments),
            undecodable,
            mark < 0 ? [] : Parameters(noFragment[(mark + 1)..]));
    }

    internal static string? ReadOnlyError(string query)
    {
        var line = RequestLine(query);
        if (line.Undecodable) return $"Read-only source: {line.Verb} {line.Path} is not allowed (the path holds an encoding that cannot be read)";
        if (line.Verb == "GET" || line.Verb == "HEAD") return null;
        var prefix = ReadPostPrefix(line.Path);
        // Only index names before the endpoint: `/logs/_doc/_search` indexes a document
        if (line.Verb == "POST" && prefix is not null && prefix.Split('/').Where(s => s.Length > 0).All(s => !s.StartsWith('_') || s == "_all")) return null;
        return $"Read-only source: {line.Verb} {line.Path} is not allowed";
    }

    /// <summary>Whether the text holds <c>"index"</c> or <c>"_index"</c> followed by optional white space and a colon (<c>"_?index"\s*:</c>).</summary>
    private static bool NamesIndexInBody(string body)
    {
        var from = 0;
        while (from < body.Length)
        {
            var at = body.IndexOf("index\"", from, StringComparison.Ordinal);
            if (at < 0) return false;
            from = at + 1;
            var quote = at - 1;
            if (quote >= 0 && body[quote] == '_') quote--;
            if (quote < 0 || body[quote] != '"') continue;
            var j = at + "index\"".Length;
            while (j < body.Length && JsText.IsSpace(body[j])) j++;
            if (j < body.Length && body[j] == ':') return true;
        }
        return false;
    }

    /// <summary>
    /// The indices a request names: the first path segment, percent-decoded and split at <c>,</c>, each part matched as it stands
    /// (so <c>orders*</c> is covered by an allowed <c>orders*</c> and <c>*</c>, <c>_all</c>, <c>&lt;logs-{now/d}&gt;</c>, <c>-secret</c> and an empty part,
    /// which no allowed pattern covers literally, are refused). Null (refused) for a request that names no index (a cluster-wide
    /// <c>/_search</c>), an index with a <c>/</c> or <c>\</c> after decoding, an undecodable path, or a body that names indices itself.
    /// </summary>
    internal static List<string>? Objects(string query)
    {
        var line = RequestLine(query);
        if (line.Undecodable) return null;
        var first = line.Path.Split('/').FirstOrDefault(s => s.Length > 0);
        if (string.IsNullOrEmpty(first) || first.StartsWith('_')) return null;
        // `_msearch` headers, `_mget` docs and terms lookups name indices in the body
        var body = Limits.DecodeJsonEscapes(BodyOf(query));
        if (NamesIndexInBody(body)) return null;
        var parts = first.Split(',').ToList();
        // `cluster:index` (cross-cluster search) and `index::failures` name an index of another cluster or its failure store: no pattern covers them
        return parts.Any(p => p.Length == 0 || p.Contains('\\') || p.Contains('/') || p.Contains(':')) ? null : parts;
    }
}
