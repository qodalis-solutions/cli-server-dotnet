using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Abstractions.DataExplorer;

/// <summary>How a SQL driver takes parameters: <c>$1, $2…</c> (PostgreSQL), <c>@name</c> by name (SQL Server, SQLite), <c>?</c> (MySQL).</summary>
public enum SqlParameterStyle
{
    /// <summary><c>$1, $2…</c>; the same name reuses its number.</summary>
    Dollar,

    /// <summary><c>?</c>, the value repeated per occurrence.</summary>
    Question,

    /// <summary><c>@name</c> stays; the values are by the names the SQL uses.</summary>
    Named,
}

/// <summary>A query with its placeholders rewritten for a driver.</summary>
public sealed class BoundSqlQuery
{
    /// <summary>The rewritten SQL.</summary>
    public required string Sql { get; init; }

    /// <summary><see cref="SqlParameterStyle.Dollar"/> and <see cref="SqlParameterStyle.Question"/>: the values in placeholder order.</summary>
    public required IReadOnlyList<object?> Values { get; init; }

    /// <summary><see cref="SqlParameterStyle.Named"/>: the values by the names the SQL uses (<c>ids_0</c>… for an array).</summary>
    public required IReadOnlyDictionary<string, object?> NamedValues { get; init; }
}

/// <summary>A name the query uses has no value (<see cref="DataExplorerErrorCodes.MissingParameter"/>).</summary>
public sealed class MissingParameterException(string parameter)
    : DataExplorerException($"Missing parameter: @{parameter}", DataExplorerErrorCodes.MissingParameter)
{
    /// <summary>The name without the <c>@</c>.</summary>
    public string Parameter { get; } = parameter;
}

/// <summary>
/// Binds <c>@name</c> parameters of a SQL query to a driver's placeholders (the contract the three servers share:
/// <c>2026-12-19-reports-param-binding-vectors.json</c>).
/// <para>
/// <c>@name</c> (<c>[A-Za-z_][A-Za-z0-9_]*</c>) outside single-quoted strings, quoted identifiers (<c>"x"</c>, <c>`x`</c>, and
/// <c>[x]</c> for <see cref="SqlParameterStyle.Named"/>), <c>--</c> and <c>/* */</c> comments (and MySQL's <c>#</c>, PostgreSQL's
/// <c>$$…$$</c>) is a parameter; <c>@@x</c> (SQL Server variables) and a <c>@</c> that is not followed by a name are left alone.
/// The quoting follows the style: <c>Dollar</c> reads PostgreSQL (<c>E'…'</c> strings take backslashes, nested comments),
/// <c>Question</c> MySQL (backslash escapes, <c>"…"</c> strings), <c>Named</c> SQL Server and SQLite (<c>[x]</c> identifiers).
/// </para>
/// <para>
/// An array value expands to a comma list (<c>IN (@ids)</c> becomes <c>IN ($1, $2, $3)</c>; for <c>Named</c>:
/// <c>@ids_0, @ids_1, …</c>); an empty array becomes <c>NULL</c>, so <c>IN (NULL)</c> matches nothing. Values nothing uses
/// are ignored. <see cref="JsonElement"/> values (what a JSON body holds) become plain .NET values.
/// </para>
/// </summary>
public static class DataExplorerParameterBinder
{
    private static readonly Regex DollarQuote = new(@"^\$(?:[A-Za-z_][A-Za-z0-9_]*)?\$", RegexOptions.Compiled);

    /// <summary>Whether <paramref name="parameters"/> holds something to bind (a query without parameters runs untouched).</summary>
    public static bool HasParameters(IReadOnlyDictionary<string, object?>? parameters) => parameters is { Count: > 0 };

    /// <summary>Binds <paramref name="parameters"/> into <paramref name="query"/>.</summary>
    /// <exception cref="MissingParameterException">A name the query uses has no value (<c>null</c> is a value).</exception>
    public static BoundSqlQuery Bind(string query, IReadOnlyDictionary<string, object?>? parameters, SqlParameterStyle style)
    {
        var postgres = style == SqlParameterStyle.Dollar;
        var mysql = style == SqlParameterStyle.Question;
        var sqlServer = style == SqlParameterStyle.Named;
        var values = new List<object?>();
        var named = new Dictionary<string, object?>(StringComparer.Ordinal);
        var numbers = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var sql = query;
        var output = new StringBuilder(sql.Length + 16);
        var i = 0;

        object? ValueOf(string name)
        {
            if (parameters == null || !parameters.TryGetValue(name, out var value)) throw new MissingParameterException(name);
            return Normalize(value);
        }

        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var end = -1;

            if (c == '\'') end = SkipQuoted(sql, i, '\'', mysql);
            else if (c == '"') end = SkipQuoted(sql, i, '"', mysql);
            else if (c == '`') end = SkipQuoted(sql, i, '`', false);
            else if (c == '[' && sqlServer) end = SkipBracket(sql, i);
            else if (c == '-' && next == '-') end = LineEnd(sql, i);
            else if (c == '#' && mysql) end = LineEnd(sql, i);
            else if (c == '/' && next == '*') end = SkipBlockComment(sql, i, postgres || sqlServer);
            else if (postgres && (c == 'E' || c == 'e') && next == '\'' && !(i > 0 && IsNamePart(sql[i - 1])))
            {
                end = SkipQuoted(sql, i + 1, '\'', true);
            }
            else if (postgres && c == '$')
            {
                var tag = DollarQuote.Match(sql.Substring(i, Math.Min(64, sql.Length - i)));
                if (tag.Success && !(i > 0 && IsNamePart(sql[i - 1])))
                {
                    var close = sql.IndexOf(tag.Value, i + tag.Length, StringComparison.Ordinal);
                    end = close < 0 ? sql.Length : close + tag.Length;
                }
            }
            else if (c == '@')
            {
                if (next == '@')
                {
                    // SQL Server variable (@@ROWCOUNT): left alone
                    var j = i + 2;
                    while (j < sql.Length && IsNamePart(sql[j])) j++;
                    end = j;
                }
                else if (IsNameStart(next) && !(i > 0 && IsNamePart(sql[i - 1])))
                {
                    var j = i + 2;
                    while (j < sql.Length && IsNamePart(sql[j])) j++;
                    var name = sql.Substring(i + 1, j - i - 1);
                    var value = ValueOf(name);
                    var items = value as List<object?>;
                    if (style == SqlParameterStyle.Dollar)
                    {
                        if (!numbers.TryGetValue(name, out var list))
                        {
                            list = [];
                            foreach (var item in items ?? [value])
                            {
                                values.Add(item);
                                list.Add(values.Count);
                            }
                            numbers[name] = list;
                        }
                        output.Append(list.Count > 0 ? string.Join(", ", list.Select(n => "$" + n)) : "NULL");
                    }
                    else if (style == SqlParameterStyle.Question)
                    {
                        if (items != null)
                        {
                            output.Append(items.Count == 0 ? "NULL" : string.Join(", ", items.Select(_ => "?")));
                            values.AddRange(items);
                        }
                        else
                        {
                            output.Append('?');
                            values.Add(value);
                        }
                    }
                    else if (items != null)
                    {
                        if (items.Count == 0) output.Append("NULL");
                        else
                        {
                            output.Append(string.Join(", ", items.Select((_, n) => $"@{name}_{n}")));
                            for (var n = 0; n < items.Count; n++) named[$"{name}_{n}"] = items[n];
                        }
                    }
                    else
                    {
                        output.Append('@').Append(name);
                        named[name] = value;
                    }
                    i = j;
                    continue;
                }
                else end = i + 1;
            }

            if (end >= 0)
            {
                output.Append(sql, i, end - i);
                i = end;
            }
            else
            {
                output.Append(c);
                i++;
            }
        }

        return new BoundSqlQuery { Sql = output.ToString(), Values = values, NamedValues = named };
    }

    /// <summary>JSON values as plain .NET values; arrays (not strings or bytes) as <c>List&lt;object?&gt;</c>.</summary>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case null: return null;
            case JsonElement element: return FromJson(element);
            case string or byte[]: return value;
            case IDictionary: return value;
            case IEnumerable sequence: return sequence.Cast<object?>().Select(Normalize).ToList();
            default: return value;
        }
    }

    private static object? FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.TryGetDecimal(out var d) ? d : element.GetDouble(),
        JsonValueKind.Array => element.EnumerateArray().Select(FromJson).ToList(),
        _ => element.GetRawText(),
    };

    private static bool IsNameStart(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';

    private static bool IsNamePart(char c) => IsNameStart(c) || c is >= '0' and <= '9';

    private static int LineEnd(string sql, int i)
    {
        var end = sql.IndexOf('\n', i);
        return end < 0 ? sql.Length : end;
    }

    /// <summary>The index after the <paramref name="quote"/>-delimited text starting at <paramref name="i"/> (a doubled quote is an escape; <paramref name="backslash"/> also escapes).</summary>
    private static int SkipQuoted(string sql, int i, char quote, bool backslash)
    {
        var j = i + 1;
        while (j < sql.Length)
        {
            if (backslash && sql[j] == '\\') j += 2;
            else if (sql[j] == quote && j + 1 < sql.Length && sql[j + 1] == quote) j += 2;
            else if (sql[j] == quote) return j + 1;
            else j++;
        }
        return sql.Length;
    }

    /// <summary>The index after the <c>[name]</c> starting at <paramref name="i"/> (<c>]]</c> is an escape).</summary>
    private static int SkipBracket(string sql, int i)
    {
        var j = i + 1;
        while (j < sql.Length)
        {
            if (sql[j] == ']' && j + 1 < sql.Length && sql[j + 1] == ']') j += 2;
            else if (sql[j] == ']') return j + 1;
            else j++;
        }
        return sql.Length;
    }

    /// <summary>The index after the block comment starting at <paramref name="i"/>; they nest where <paramref name="nested"/>.</summary>
    private static int SkipBlockComment(string sql, int i, bool nested)
    {
        var depth = 0;
        var j = i;
        while (j < sql.Length)
        {
            if (string.CompareOrdinal(sql, j, "/*", 0, 2) == 0 && (nested || depth == 0))
            {
                depth++;
                j += 2;
            }
            else if (string.CompareOrdinal(sql, j, "*/", 0, 2) == 0)
            {
                depth--;
                j += 2;
                if (depth == 0) return j;
            }
            else j++;
        }
        return sql.Length;
    }
}
