using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>A compiled builder query: SQL text and named parameters (<c>p0</c>, <c>p1</c>, ..., without the <c>@</c>) in the order they were bound.</summary>
public sealed class CompiledQuery
{
    public string Sql { get; set; } = "";
    public Dictionary<string, object?> Parameters { get; set; } = [];
}

public sealed class CompileOptions
{
    /// <summary><c>limit</c> above this answers invalid_definition.</summary>
    public int? MaxRows { get; init; }

    /// <summary>A <c>{ param }</c> without a value binds null instead of failing (the Console's "Show SQL" before any parameter is set).</summary>
    public bool Lenient { get; init; }
}

/// <summary>
/// The visual query builder's compiler (contract section 4): a <see cref="ReportQueryModel"/> to SQL text and named parameters
/// (<c>@p0</c>, <c>@p1</c>, ...) for postgres, mssql, mysql and sqlite. Identifiers are checked against the source's schema and
/// quoted per dialect; values are always bound parameters. The text is fixed by the shared vectors.
/// </summary>
public static partial class ReportsQueryBuilder
{
    public static string QuoteIdentifier(string dialect, string name) => dialect switch
    {
        "mssql" => $"[{name.Replace("]", "]]")}]",
        "mysql" => $"`{name.Replace("`", "``")}`",
        _ => $"\"{name.Replace("\"", "\"\"")}\"",
    };

    /// <summary>The SQL that truncates <paramref name="col"/> to the start of its bucket (UTC, weeks start on Monday).</summary>
    public static string BucketSql(string dialect, string bucket, string col, string? columnType = null)
    {
        switch (dialect)
        {
            case "postgres":
                // timestamptz is truncated in UTC whatever the session time zone is (the three-argument form, Postgres 12+)
                return IsTimestamptz(columnType) ? $"date_trunc('{bucket}', {col}, 'UTC')" : $"date_trunc('{bucket}', {col})";
            case "mssql":
                if (bucket == "week") return $"DATEADD(day, -((DATEDIFF(day, 0, {col})) % 7), CAST({col} AS date))";
                return $"DATEADD({bucket}, DATEDIFF({bucket}, 0, {col}), 0)";
            case "mysql":
                return bucket switch
                {
                    "hour" => $"DATE_FORMAT({col}, '%Y-%m-%d %H:00:00')",
                    "day" => $"DATE({col})",
                    "week" => $"DATE_SUB(DATE({col}), INTERVAL WEEKDAY({col}) DAY)",
                    "month" => $"DATE_FORMAT({col}, '%Y-%m-01')",
                    "quarter" => $"DATE_ADD(MAKEDATE(YEAR({col}), 1), INTERVAL (QUARTER({col}) - 1) QUARTER)",
                    _ => $"DATE_FORMAT({col}, '%Y-01-01')",
                };
            default:
                return bucket switch
                {
                    "hour" => $"strftime('%Y-%m-%d %H:00:00', {col})",
                    "day" => $"date({col})",
                    "week" => $"date({col}, '-6 days', 'weekday 1')",
                    "month" => $"strftime('%Y-%m-01', {col})",
                    "quarter" => $"strftime('%Y-', {col}) || substr('01040710', (CAST(strftime('%m', {col}) AS INTEGER) - 1) / 3 * 2 + 1, 2) || '-01'",
                    _ => $"strftime('%Y-01-01', {col})",
                };
        }
    }

    /// <summary><c>timestamp with time zone</c> / <c>timestamptz</c> (also with a precision, <c>timestamp(3) with time zone</c>).</summary>
    public static bool IsTimestamptz(string? type) => !string.IsNullOrEmpty(type) && TimestamptzPattern().IsMatch(type);

    [GeneratedRegex("timestamptz|with time zone", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimestamptzPattern();

    /// <summary>A literal of the model as a CLR value (text, number, boolean, null).</summary>
    private static object? Literal(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static object? Member(object? v, string sub)
    {
        switch (v)
        {
            case ReportRange r:
                return sub switch { "from" => r.From, "to" => r.To, _ => throw new KeyNotFoundException() };
            case IReadOnlyDictionary<string, object?> d:
                return d.TryGetValue(sub, out var x) ? x : throw new KeyNotFoundException();
        }
        throw new KeyNotFoundException();
    }

    private static bool HasMember(object? v, string sub) => v switch
    {
        ReportRange => sub is "from" or "to",
        IReadOnlyDictionary<string, object?> d => d.ContainsKey(sub),
        _ => false,
    };

    /// <summary>The value of a report parameter reference: <c>range.from</c> / <c>range.to</c> reach into a dateRange.</summary>
    private static object? ParamValue(string reference, IReadOnlyDictionary<string, object?> values, bool lenient)
    {
        var parts = reference.Split('.');
        var name = parts[0];
        var sub = parts.Length > 1 ? parts[1] : null;
        if (!values.TryGetValue(name, out var v))
        {
            if (lenient) return null;
            throw ReportException.Of("invalid_parameter", $"the parameter \"{name}\" has no value", ("parameter", name));
        }
        if (sub == null) return v;
        if (v != null && HasMember(v, sub)) return Member(v, sub);
        throw ReportException.Of("invalid_parameter", $"the parameter \"{reference}\" has no value", ("parameter", name));
    }

    private sealed class TableInfo(string alias, Dictionary<string, string?> columns)
    {
        public string Alias { get; } = alias;
        public Dictionary<string, string?> Columns { get; } = columns;
    }

    /// <summary>Compiles <paramref name="model"/> for <paramref name="dialect"/>; identifiers must exist in <paramref name="schema"/>; <paramref name="paramValues"/> are the resolved report parameters.</summary>
    public static CompiledQuery Compile(ReportQueryModel model, string dialect, SourceSchema schema, IReadOnlyDictionary<string, object?>? paramValues = null, CompileOptions? options = null)
    {
        options ??= new CompileOptions();
        paramValues ??= new Dictionary<string, object?>();
        if (!ReportsModel.Dialects.Contains(dialect)) throw Invalid($"unknown dialect \"{dialect}\"", "dialect");
        CheckQueryModel(model, "model", options.MaxRows);
        string Q(string name) => QuoteIdentifier(dialect, name);
        var parameters = new Dictionary<string, object?>();
        string Bind(object? value)
        {
            var name = $"p{parameters.Count}";
            parameters[name] = value;
            return $"@{name}";
        }

        var tables = new Dictionary<string, TableInfo>();
        string TableSql(string table, string? tableSchema, string? tableAlias, string path)
        {
            var found = schema.Tables.FirstOrDefault(s => s.Name == table && (tableSchema == null || s.Schema == tableSchema));
            if (found == null) throw ReportException.Of("unknown_column", $"unknown table \"{(tableSchema != null ? tableSchema + "." : "")}{table}\"", ("column", table), ("path", path));
            var alias = tableAlias ?? table;
            if (tables.ContainsKey(alias)) throw Invalid($"duplicate table alias \"{alias}\"", path);
            var columns = new Dictionary<string, string?>();
            foreach (var c in found.Columns) columns[c.Name] = c.Type;
            tables[alias] = new TableInfo(alias, columns);
            var qualified = tableSchema != null ? $"{Q(tableSchema)}.{Q(table)}" : Q(table);
            return !string.IsNullOrEmpty(tableAlias) && tableAlias != table ? $"{qualified} AS {Q(tableAlias)}" : qualified;
        }
        var fromSql = TableSql(model.From.Table, model.From.Schema, model.From.Alias, "model.from");
        var fromAlias = model.From.Alias ?? model.From.Table;
        var joinSql = (model.Joins ?? []).Select((j, i) => (j, sql: TableSql(j.Table, j.Schema, j.Alias, $"model.joins[{i}]"))).ToList();

        string Ref(string column)
        {
            var dot = column.IndexOf('.');
            var alias = dot < 0 ? fromAlias : column[..dot];
            var name = dot < 0 ? column : column[(dot + 1)..];
            if (!tables.TryGetValue(alias, out var t) || !t.Columns.ContainsKey(name)) throw ReportException.Of("unknown_column", $"unknown column \"{column}\"", ("column", column));
            return $"{Q(alias)}.{Q(name)}";
        }

        string? TypeOf(string column)
        {
            var dot = column.IndexOf('.');
            return tables.TryGetValue(dot < 0 ? fromAlias : column[..dot], out var t) && t.Columns.TryGetValue(dot < 0 ? column : column[(dot + 1)..], out var type) ? type : null;
        }

        var joins = joinSql.Select(x => $"{(x.j.Type == "inner" ? "INNER" : "LEFT")} JOIN {x.sql} ON {string.Join(" AND ", x.j.On.Select(o => $"{Ref(o.Left!)} = {Ref(o.Right!)}"))}").ToList();

        var select = new List<string>();
        var group = new List<string>();
        var outputs = new HashSet<string>();
        var aggregated = false;
        foreach (var c in model.Columns)
        {
            var output = OutputName(c);
            outputs.Add(output);
            string expr;
            if (!string.IsNullOrEmpty(c.Aggregate))
            {
                aggregated = true;
                var target = c.Column == "*" ? "*" : Ref(c.Column);
                expr = c.Aggregate == "countDistinct" ? $"COUNT(DISTINCT {target})" : $"{c.Aggregate.ToUpperInvariant()}({target})";
            }
            else
            {
                expr = !string.IsNullOrEmpty(c.Bucket) ? BucketSql(dialect, c.Bucket, Ref(c.Column), TypeOf(c.Column)) : Ref(c.Column);
                group.Add(expr);
            }
            select.Add($"{expr} AS {Q(output)}");
        }

        var where = new List<string>();
        string Operand(JsonElement v) => IsParamRef(v) ? Bind(ParamValue(v.GetProperty("param").GetString()!, paramValues, options.Lenient)) : Bind(Literal(v));
        string EscapeLike(string s)
        {
            var o = s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            if (dialect == "mssql") o = o.Replace("[", "\\[");
            return o;
        }
        var likeEscape = dialect == "mysql" ? "ESCAPE '\\\\'" : "ESCAPE '\\'";
        foreach (var w in model.Where ?? [])
        {
            var col = Ref(w.Column);
            var v = w.Value;
            switch (w.Op)
            {
                case "isNull":
                    where.Add($"{col} IS NULL");
                    break;
                case "isNotNull":
                    where.Add($"{col} IS NOT NULL");
                    break;
                case "=":
                case "!=":
                    if (v.ValueKind == JsonValueKind.Null) where.Add($"{col} IS {(w.Op == "=" ? "" : "NOT ")}NULL");
                    else where.Add($"{col} {(w.Op == "=" ? "=" : "<>")} {Operand(v)}");
                    break;
                case "<":
                case "<=":
                case ">":
                case ">=":
                    where.Add($"{col} {w.Op} {Operand(v)}");
                    break;
                case "in":
                case "notIn":
                {
                    List<object?> items;
                    if (IsParamRef(v))
                    {
                        var list = ParamValue(v.GetProperty("param").GetString()!, paramValues, options.Lenient);
                        items = list switch
                        {
                            null => [],
                            string => [list],
                            System.Collections.IEnumerable e => e.Cast<object?>().Select(x => x is JsonElement je ? Literal(je) : x).ToList(),
                            _ => [list],
                        };
                    }
                    else items = v.EnumerateArray().Select(Literal).ToList();
                    if (items.Count == 0) where.Add(w.Op == "in" ? "1 = 0" : "1 = 1");
                    else where.Add($"{col} {(w.Op == "in" ? "IN" : "NOT IN")} ({string.Join(", ", items.Select(Bind))})");
                    break;
                }
                case "contains":
                case "startsWith":
                case "endsWith":
                {
                    var raw = IsParamRef(v) ? ParamValue(v.GetProperty("param").GetString()!, paramValues, options.Lenient) : Literal(v);
                    var text = EscapeLike(raw == null ? "" : Js.Str(raw));
                    var pattern = w.Op == "contains" ? $"%{text}%" : w.Op == "startsWith" ? $"{text}%" : $"%{text}";
                    var p = Bind(pattern);
                    where.Add(dialect == "postgres" ? $"{col} ILIKE {p} {likeEscape}" : $"LOWER({col}) LIKE LOWER({p}) {likeEscape}");
                    break;
                }
                case "between":
                {
                    var a = Operand(v[0]);
                    var b = Operand(v[1]);
                    where.Add($"{col} BETWEEN {a} AND {b}");
                    break;
                }
                default:
                {
                    var range = ParamValue(v.GetProperty("param").GetString()!, paramValues, options.Lenient);
                    object? from = null, to = null;
                    if (range != null)
                    {
                        if (HasMember(range, "from")) from = Member(range, "from");
                        if (HasMember(range, "to")) to = Member(range, "to");
                    }
                    var a = Bind(from);
                    var b = Bind(to);
                    where.Add($"{col} >= {a} AND {col} < {b}");
                    break;
                }
            }
        }

        var order = new List<string>();
        foreach (var o in model.OrderBy ?? [])
        {
            var target = outputs.Contains(o.Column) ? Q(o.Column) : Ref(o.Column);
            order.Add($"{target}{(o.Desc == true ? " DESC" : "")}");
        }

        var top = dialect == "mssql" && model.Limit != null ? $"TOP ({model.Limit}) " : "";
        var sql = new StringBuilder($"SELECT {top}{string.Join(", ", select)} FROM {fromSql}");
        if (joins.Count > 0) sql.Append(' ').Append(string.Join(' ', joins));
        if (where.Count > 0) sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        if (aggregated && group.Count > 0) sql.Append(" GROUP BY ").Append(string.Join(", ", group));
        if (order.Count > 0) sql.Append(" ORDER BY ").Append(string.Join(", ", order));
        if (dialect != "mssql" && model.Limit != null) sql.Append($" LIMIT {model.Limit}");
        return new CompiledQuery { Sql = sql.ToString(), Parameters = parameters };
    }
}
