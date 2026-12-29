using System.Collections;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>Allowed objects, masked and dropped columns in results and schemas, and the name case fix.</summary>
internal static class Results
{
    /// <summary>
    /// Whether an object of the source may be shown: no <c>AllowedObjects</c> allows all; otherwise the name the database
    /// opens it by must be allowed by <see cref="Patterns.IsObjectAllowed"/>, the rule queries are checked by. A bare name
    /// (no dot) with a namespace is also allowed when <c>&lt;namespace&gt;.&lt;label&gt;</c> is: it is reachable as that. Give the
    /// object from the provider's own listing, never one built from what a client sent.
    /// </summary>
    internal static bool ObjectAllowed(DataExplorerObject obj, IReadOnlyCollection<string>? allowedObjects, DataExplorerLanguage? language)
    {
        if (allowedObjects == null || allowedObjects.Count == 0) return true;
        if (Patterns.IsObjectAllowed(obj.Name, allowedObjects, language)) return true;
        return !string.IsNullOrEmpty(obj.Namespace) && !obj.Name.Contains('.') && Patterns.IsObjectAllowed($"{obj.Namespace}.{obj.Label}", allowedObjects, language);
    }

    // ── Results ─────────────────────────────────────────────────────

    internal const string Mask = "***";

    /// <summary>How many enclosing keys a key's dotted path is matched against (the whole path is matched as well).</summary>
    private const int MaxPathSuffixParts = 16;

    /// <summary>Values nested deeper than this inside a result are replaced by the mask: nothing walks further than that.</summary>
    private const int MaxResultDepth = 400;

    /// <summary>
    /// Whether a key at <paramref name="path"/> (the keys from the root to it, the key last) is covered by the patterns: by the
    /// key alone (<c>email</c>), by a dotted path that ends with it (<c>contact.email</c>, <c>*.email</c>, <c>contact.*</c>) or by the
    /// last part of a key that is itself a dotted name (a flattened <c>contact.email</c> of Elasticsearch's <c>fields</c>). The whole
    /// path counts too, so a pattern spelled from the root works.
    /// </summary>
    internal static bool PathHit(PatternSet set, IReadOnlyList<string> path)
    {
        if (set.Size == 0) return false;
        var key = path[^1];
        if (set.Matches(key)) return true;
        var dot = key.LastIndexOf('.');
        if (dot >= 0 && set.Matches(key[(dot + 1)..])) return true;
        var suffix = key;
        var n = 0;
        for (var k = path.Count - 2; k >= 0 && n < MaxPathSuffixParts; k--, n++)
        {
            suffix = $"{path[k]}.{suffix}";
            if (set.Matches(suffix)) return true;
        }
        return path.Count - 1 > MaxPathSuffixParts && set.Matches(string.Join('.', path));
    }

    /// <summary>
    /// Whether a column (or top-level field) name is covered by a mask or drop pattern set: the one rule of every path that hides a column,
    /// the rows of a result, the described fields and the sort of a browse. SQL: the name alone, or the last part of a dotted pattern
    /// (<c>users.ssn</c> and <c>*.ssn</c> match <c>ssn</c>); documents: <see cref="PathHit"/>.
    /// </summary>
    internal static bool ColumnHit(PatternSet set, DataExplorerProviderOptions options, string name) =>
        options.Language == DataExplorerLanguage.Sql ? set.MatchesColumnName(name) : DocumentPathHit(set, name);

    /// <summary>
    /// Documents (Mongo, Elasticsearch, JSON): the field <paramref name="name"/> (a dotted path such as <c>address.city.zip</c>) is meant by a
    /// rule when the rule matches the path or any parent of it: for each prefix of the path (<c>address</c>, <c>address.city</c>,
    /// <c>address.city.zip</c>) <see cref="PathHit"/> says whether the rule hits it (the last key, or the path suffix of any length:
    /// <c>b.c</c> hits <c>a.b.c</c> and <c>x.a.b.c</c>). So masking or dropping a parent field covers every sub-field, as the rows do.
    /// </summary>
    internal static bool DocumentPathHit(PatternSet set, string name)
    {
        if (set.Size == 0) return false;
        if (!name.Contains('.')) return PathHit(set, [name]);
        var path = name.Split('.');
        for (var k = 1; k <= path.Length; k++) if (PathHit(set, path.AsSpan(0, k).ToArray())) return true;
        return false;
    }

    private static bool IsNullish(object? value) => value is null || value is DBNull;

    private static object? MaskValue(object? value, PatternSet mask, PatternSet drop, List<string> path, int depth)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return MaskJson(text, mask, drop, path);
            case byte[]:
                return value;
            case JsonNode node:
                return MaskNode(node, mask, drop, path, depth);
            case System.Text.Json.JsonElement element:
                return MaskNode(JsonNode.Parse(element.GetRawText()), mask, drop, path, depth);
        }
        if (depth > MaxResultDepth) return Mask;
        if (value is IDictionary<string, object?> or IReadOnlyDictionary<string, object?> or IDictionary)
        {
            var output = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, v) in Entries(value))
            {
                path.Add(key);
                var dropped = PathHit(drop, path);
                if (!dropped) output[key] = PathHit(mask, path) ? (IsNullish(v) ? v : Mask) : MaskValue(v, mask, drop, path, depth + 1);
                path.RemoveAt(path.Count - 1);
            }
            return output;
        }
        if (value is IEnumerable and not IDictionary)
        {
            return ((IEnumerable)value).Cast<object?>().Select(v => MaskValue(v, mask, drop, path, depth + 1)).ToList();
        }
        return value;
    }

    private static IEnumerable<(string Key, object? Value)> Entries(object dictionary)
    {
        switch (dictionary)
        {
            case IDictionary<string, object?> generic:
                foreach (var pair in generic) yield return (pair.Key, pair.Value);
                break;
            case IReadOnlyDictionary<string, object?> readOnly:
                foreach (var pair in readOnly) yield return (pair.Key, pair.Value);
                break;
            default:
                foreach (DictionaryEntry entry in (IDictionary)dictionary) yield return (entry.Key.ToString() ?? string.Empty, entry.Value);
                break;
        }
    }

    private static JsonNode? MaskNode(JsonNode? node, PatternSet mask, PatternSet drop, List<string> path, int depth)
    {
        if (depth > MaxResultDepth) return JsonValue.Create(Mask);
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                {
                    var output = new JsonObject();
                    foreach (var (key, v) in obj)
                    {
                        path.Add(key);
                        var dropped = PathHit(drop, path);
                        if (!dropped) output[key] = PathHit(mask, path) ? (v is null ? null : JsonValue.Create(Mask)) : MaskNode(v, mask, drop, path, depth + 1);
                        path.RemoveAt(path.Count - 1);
                    }
                    return output;
                }
            case JsonArray array:
                {
                    var output = new JsonArray();
                    foreach (var item in array) output.Add(MaskNode(item, mask, drop, path, depth + 1));
                    return output;
                }
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return JsonValue.Create(MaskJson(text, mask, drop, path));
            default:
                return node.DeepClone();
        }
    }

    /// <summary>
    /// The value with the keys that match <paramref name="mask"/> replaced by <see cref="Mask"/> and the ones that match
    /// <paramref name="drop"/> removed, at any depth. A key matches by its own name, by a dotted path from any ancestor
    /// (<c>contact.email</c>, <c>*.email</c>, <c>contact.*</c>, see <see cref="PathHit"/>) or by its whole path.
    /// </summary>
    internal static object? MaskObject(object? value, IReadOnlyCollection<string> mask, IReadOnlyCollection<string> drop, IReadOnlyList<string>? path = null) =>
        MaskValue(value, Patterns.CompilePatterns(mask), Patterns.CompilePatterns(drop), path is null ? [] : [.. path], 0);

    private static string MaskJson(string text, PatternSet mask, PatternSet drop, List<string> path)
    {
        var at = 0;
        while (at < text.Length && JsText.IsSpace(text[at])) at++;
        if (at >= text.Length || (text[at] != '{' && text[at] != '[')) return text;
        var status = StrictJson.TryParse(text, out var parsed);
        // A document too deep to read cannot be masked by key: withheld
        if (status == StrictJsonStatus.TooDeep) return Mask;
        if (status != StrictJsonStatus.Ok || parsed is not (JsonObject or JsonArray)) return text;
        var maskedNode = MaskNode(parsed, mask, drop, path, 0);
        var masked = RelaxedJson.Stringify(maskedNode);
        return masked == RelaxedJson.Stringify(parsed) ? text : masked;
    }

    /// <summary>
    /// A string holding a JSON object or array (a JSON column, an Elasticsearch answer) masked like a document and written
    /// back compact; kept as written when nothing changed or it is not JSON.
    /// </summary>
    internal static string MaskJsonText(string text, IReadOnlyCollection<string> mask, IReadOnlyCollection<string> drop) =>
        MaskJson(text, Patterns.CompilePatterns(mask), Patterns.CompilePatterns(drop), []);

    /// <summary>
    /// Masks and drops columns (<c>MaskColumns</c>, <c>DropColumns</c>) in a result, in place; returns it. A SQL result says which
    /// column a value is in, not which table it came from, so a dotted pattern works by its last part there (<c>users.ssn</c> and
    /// <c>*.ssn</c> match a column called <c>ssn</c>); in documents (Mongo, Elasticsearch, JSON columns) a dotted pattern is a
    /// path (<c>contact.email</c> is masked by <c>email</c>, <c>contact.email</c>, <c>*.email</c> and <c>contact.*</c>).
    /// </summary>
    internal static DataExplorerResult ApplyColumnPolicy(DataExplorerResult result, DataExplorerProviderOptions options)
    {
        var (mask, drop, _) = Patterns.ColumnPatternsOf(options);
        if (mask.Size == 0 && drop.Size == 0) return result;
        if (result.Rows == null) return result;
        Func<PatternSet, string, bool> column = (set, name) => ColumnHit(set, options, name);
        if (result.Columns != null)
        {
            var names = result.Columns;
            var keep = names.Select(c => !column(drop, c)).ToArray();
            var masked = names.Select(c => column(mask, c)).ToArray();
            result.Columns = names.Where((_, i) => keep[i]).ToList();
            result.Rows = result.Rows.Select(row =>
            {
                if (row is IList cells and not byte[])
                {
                    var output = new List<object?>();
                    for (var i = 0; i < cells.Count; i++)
                    {
                        var v = cells[i];
                        var cell = i < masked.Length && masked[i] && !IsNullish(v) ? Mask : MaskValue(v, mask, drop, [i < names.Count ? names[i] : string.Empty], 0);
                        if (i >= keep.Length || keep[i]) output.Add(cell);
                    }
                    return (object)output.ToArray();
                }
                return MaskRow(row, mask, drop, column);
            }).ToList();
        }
        else
        {
            result.Rows = result.Rows.Select(row => MaskRow(row, mask, drop, column)).ToList();
        }
        return result;
    }

    /// <summary>A row that is an object: its keys are the top level (columns of a SQL row, fields of a document).</summary>
    private static object MaskRow(object? row, PatternSet mask, PatternSet drop, Func<PatternSet, string, bool> column)
    {
        if (row is JsonObject jobj)
        {
            var output = new JsonObject();
            foreach (var (key, v) in jobj)
            {
                if (column(drop, key)) continue;
                output[key] = column(mask, key) ? (v is null ? null : JsonValue.Create(Mask)) : MaskNode(v, mask, drop, [key], 1);
            }
            return output;
        }
        if (row is IDictionary<string, object?> or IReadOnlyDictionary<string, object?> or IDictionary)
        {
            var output = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, v) in Entries(row))
            {
                if (column(drop, key)) continue;
                output[key] = column(mask, key) ? (IsNullish(v) ? v : Mask) : MaskValue(v, mask, drop, [key], 1);
            }
            return output;
        }
        return MaskValue(row, mask, drop, [], 0)!;
    }

    // ── Names that differ only in case ──────────────────────────────

    /// <summary>The characters JavaScript's <c>\s</c> matches, as the inside of a regular expression class.</summary>
    private static readonly string Ws = string.Concat(
        "\t\n\v\f\r ", (char)0xa0, (char)0x1680, (char)0x2000, '-', (char)0x200a, (char)0x2028, (char)0x2029, (char)0x202f, (char)0x205f, (char)0x3000, (char)0xfeff);

    private const RegexOptions Linear = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    // PostgreSQL: 'relation "users" does not exist', 'column "countrycode" does not exist', 'column u.countrycode does not exist'
    private static readonly Regex MissingNamePostgres = new(
        "(relation|column) (?:\"?[^\"" + Ws + ".]+\"?\\.)?\"?([^\"" + Ws + ".]+)\"? does not exist", Linear);

    // MySQL (table names are case-sensitive on Linux): "Table 'shop.users' doesn't exist"
    private static readonly Regex MissingTableMysql = new("Table '(?:[^'.]+\\.)?([^'.]+)' doesn't exist", Linear);

    // SQL Server with a case-sensitive collation: "Invalid object name 'users'.", "Invalid column name 'countrycode'."
    private static readonly Regex MissingNameMssql = new("Invalid (object|column) name '(?:[^'.]+\\.)*([^'.]+)'", Linear);

    /// <summary>The first match of <paramref name="regex"/> that does not start inside a word (a JavaScript <c>\b</c> before a letter).</summary>
    private static Match? FirstAtWordStart(Regex regex, string text)
    {
        var from = 0;
        while (from <= text.Length)
        {
            var m = regex.Match(text, from);
            if (!m.Success) return null;
            if (m.Index == 0 || !JsText.IsWordChar(text[m.Index - 1])) return m;
            from = m.Index + 1;
        }
        return null;
    }

    /// <summary>The table (<c>Table</c> true) or column an error says does not exist, as the database reports it.</summary>
    internal static (bool Table, string Name)? MissingNameIn(string error)
    {
        var m = FirstAtWordStart(MissingNamePostgres, error);
        if (m is not null) return (m.Groups[1].Value == "relation", m.Groups[2].Value);
        m = FirstAtWordStart(MissingTableMysql, error);
        if (m is not null) return (true, m.Groups[1].Value);
        m = FirstAtWordStart(MissingNameMssql, error);
        if (m is not null) return (m.Groups[1].Value == "object", m.Groups[2].Value);
        return null;
    }

    /// <summary>The name of <paramref name="schema"/> that differs from the missing one only in case; null for none, the same name, or several.</summary>
    internal static string? CaseMatch((bool Table, string Name) missing, DataExplorerSchemaResult schema)
    {
        var lower = JsText.ToLower(missing.Name);
        var names = missing.Table
            ? schema.Tables.Select(t => t.Name[(t.Name.LastIndexOf('.') + 1)..])
            : schema.Tables.SelectMany(t => t.Columns).Select(c => c.Name);
        var matches = names.Where(n => JsText.ToLower(n) == lower).Distinct(StringComparer.Ordinal).ToList();
        return matches.Count == 1 && matches[0] != missing.Name ? matches[0] : null;
    }

    /// <summary>
    /// For an error saying a table or column does not exist (PostgreSQL folds unquoted names to lower case): the hint naming
    /// the same name with its capitals, from <paramref name="schema"/> as the source shows it (<see cref="FilterSchema"/>), so a
    /// hidden table or dropped column is never named. Null when nothing matches.
    /// </summary>
    internal static string? NameCaseHint(string error, DataExplorerSchemaResult? schema)
    {
        var missing = schema is not null ? MissingNameIn(error) : null;
        var match = missing is not null ? CaseMatch(missing.Value, schema!) : null;
        return match is null ? null : $"Names with capital letters need double quotes: \"{match}\"";
    }

    /// <summary>ANSI quoting of a name: <c>"Users"</c> (the default of <see cref="IDataExplorerProvider.QuoteName"/>).</summary>
    internal static string AnsiQuoteName(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>
    /// The query with the name an error says does not exist written as <paramref name="schema"/> spells it and quoted by
    /// <paramref name="quote"/>, so <c>select * from Users</c> runs as <c>select * from "Users"</c>; null when the error names no
    /// such table or column. Only an unquoted name outside strings and comments under every dialect's reading is changed,
    /// never a function name (<c>count(</c>).
    /// </summary>
    internal static string? FixNameCase(string query, string error, DataExplorerSchemaResult? schema, Func<string, string>? quote = null)
    {
        quote ??= AnsiQuoteName;
        var missing = schema is not null ? MissingNameIn(error) : null;
        var match = missing is not null ? CaseMatch(missing.Value, schema!) : null;
        if (missing is null || match is null) return null;
        var lower = JsText.ToLower(missing.Value.Name);
        HashSet<int>? starts = null;
        foreach (var reading in SqlLexer.Readings)
        {
            var tokens = SqlLexer.Tokenize(query, reading);
            var here = new HashSet<int>();
            for (var i = 0; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Kind == SqlTokenKind.Word && JsText.ToLower(t.Raw) == lower && !SqlLexer.IsPunct(SqlLexer.At(tokens, i + 1), "(")) here.Add(t.Start);
            }
            if (starts is null) starts = here;
            else starts.IntersectWith(here);
        }
        if (starts is not { Count: > 0 }) return null;
        var quoted = quote(match);
        var length = missing.Value.Name.Length;
        var fixedQuery = new StringBuilder();
        var from = 0;
        foreach (var start in starts.OrderBy(s => s))
        {
            fixedQuery.Append(query, from, start - from).Append(quoted);
            from = start + length;
        }
        fixedQuery.Append(query, from, query.Length - from);
        return fixedQuery.ToString();
    }

    /// <summary>A schema table as the object the policy matches <c>AllowedObjects</c> against.</summary>
    internal static DataExplorerObject SchemaTableObject(DataExplorerSchemaTable table)
    {
        var label = !string.IsNullOrEmpty(table.Namespace) ? table.Name[(table.Name.LastIndexOf('.') + 1)..] : table.Name;
        return new DataExplorerObject { Name = table.Name, Namespace = table.Namespace, Label = label, Type = table.Type };
    }

    /// <summary>Whether a column is dropped: by its name, or by <c>table.column</c> (a pattern with a dot, <c>users.ssn</c>, <c>*.ssn</c>).</summary>
    private static bool DroppedColumn(PatternSet drop, string table, string column) =>
        // The table is known here, so a dotted pattern is read as a path and not by its last part
        drop.Matches(column) || drop.Matches($"{table}.{column}") || drop.Matches($"{table[(table.LastIndexOf('.') + 1)..]}.{column}");

    /// <summary>The schema as the source shows it: allowed tables only, without dropped columns (a copy).</summary>
    internal static DataExplorerSchemaResult FilterSchema(DataExplorerSchemaResult schema, DataExplorerProviderOptions options)
    {
        var drop = Patterns.CompilePatterns(Patterns.RuleColumns(options).DropColumns);
        return new DataExplorerSchemaResult
        {
            Source = schema.Source,
            Tables = schema.Tables
                .Where(t => ObjectAllowed(SchemaTableObject(t), options.AllowedObjects, options.Language))
                .Select(t => drop.Size == 0
                    ? t
                    : new DataExplorerSchemaTable
                    {
                        Name = t.Name,
                        Type = t.Type,
                        Namespace = t.Namespace,
                        Columns = t.Columns.Where(c => !DroppedColumn(drop, t.Name, c.Name)).ToList(),
                    })
                .ToList(),
        };
    }

    private static bool StartsWithShowCollections(string trimmed)
    {
        static bool IgnoreCaseAt(string text, int at, string word)
        {
            if (at + word.Length > text.Length) return false;
            for (var i = 0; i < word.Length; i++)
            {
                var c = text[at + i];
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                if (c != word[i]) return false;
            }
            return true;
        }
        if (!IgnoreCaseAt(trimmed, 0, "show")) return false;
        var j = 4;
        var spaces = j;
        while (j < trimmed.Length && JsText.IsSpace(trimmed[j])) j++;
        return j > spaces && IgnoreCaseAt(trimmed, j, "collections");
    }

    private static string? ListingName(object? row) => row switch
    {
        IDictionary dictionary when dictionary.Contains("name") => dictionary["name"] as string,
        IDictionary<string, object?> generic when generic.TryGetValue("name", out var name) => name as string,
        JsonObject obj => obj["name"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null,
        _ => null,
    };

    /// <summary><c>show collections</c> (MongoDB) lists only the allowed collections.</summary>
    internal static DataExplorerResult FilterListing(DataExplorerResult result, DataExplorerProviderOptions options, string query)
    {
        var allowed = options.AllowedObjects;
        if (allowed == null || allowed.Count == 0 || result.Rows == null
            || options.Language is not (DataExplorerLanguage.Shell or DataExplorerLanguage.Json)
            || !StartsWithShowCollections(JsText.Trim(query)))
        {
            return result;
        }
        result.Rows = result.Rows.Where(row => ListingName(row) is { } name && Patterns.IsObjectAllowed(name, allowed, options.Language)).ToList();
        result.RowCount = result.Rows.Count;
        return result;
    }
}
