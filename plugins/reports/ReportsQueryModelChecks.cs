using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>Syntactic checks of a visual query builder model (no schema needed): used by the definition validator and the compiler.</summary>
public static partial class ReportsQueryBuilder
{
    /// <summary>The output name of a builder column: <c>as</c>, the column name, or <c>${aggregate}_${column}</c> (<c>count</c> for <c>count(*)</c>).</summary>
    public static string OutputName(ReportQueryColumn col)
    {
        if (!string.IsNullOrEmpty(col.As)) return col.As;
        var name = col.Column.Contains('.') ? col.Column[(col.Column.LastIndexOf('.') + 1)..] : col.Column;
        if (string.IsNullOrEmpty(col.Aggregate)) return name;
        return name == "*" ? col.Aggregate : $"{col.Aggregate}_{name}";
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_ ]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex OutputNamePattern();

    private static ReportException Invalid(string message, string path) => ReportException.Of("invalid_definition", message, ("path", path));

    private static readonly string[] Aggregates = ["count", "countDistinct", "sum", "avg", "min", "max"];

    /// <summary>Syntactic checks of a builder model that need no schema (also used by the definition validator).</summary>
    public static void CheckQueryModel(ReportQueryModel? m, string path, int? maxRows = null)
    {
        if (m == null) throw Invalid("the model must be an object", path);
        if (m.From == null || string.IsNullOrEmpty(m.From.Table)) throw Invalid("from.table is required", $"{path}.from");
        var joins = m.Joins ?? [];
        for (var i = 0; i < joins.Count; i++)
        {
            var j = joins[i];
            var p = $"{path}.joins[{i}]";
            if (j == null || string.IsNullOrEmpty(j.Table)) throw Invalid("a join needs a table", p);
            if (string.IsNullOrEmpty(j.Alias)) throw Invalid("a join needs an alias", p);
            if (j.Type != "inner" && j.Type != "left") throw Invalid("a join is inner or left", p);
            if (j.On == null || j.On.Count == 0) throw Invalid("a join needs at least one on condition", p);
            foreach (var o in j.On)
                if (o == null || o.Left == null || o.Right == null) throw Invalid("on needs left and right columns", p);
        }
        if (m.Columns == null || m.Columns.Count == 0) throw Invalid("at least one column is required", $"{path}.columns");
        var names = new HashSet<string>();
        for (var i = 0; i < m.Columns.Count; i++)
        {
            var c = m.Columns[i];
            var p = $"{path}.columns[{i}]";
            if (c == null || string.IsNullOrEmpty(c.Column)) throw Invalid("column is required", p);
            if (!string.IsNullOrEmpty(c.Aggregate) && !Aggregates.Contains(c.Aggregate)) throw Invalid($"unknown aggregate \"{c.Aggregate}\"", p);
            if (!string.IsNullOrEmpty(c.Bucket) && !ReportsModel.Buckets.Contains(c.Bucket)) throw Invalid($"unknown bucket \"{c.Bucket}\"", p);
            if (!string.IsNullOrEmpty(c.Bucket) && !string.IsNullOrEmpty(c.Aggregate)) throw Invalid("a column is bucketed or aggregated, not both", p);
            if (c.Column == "*" && c.Aggregate != "count") throw Invalid("\"*\" is only allowed with the count aggregate", p);
            if (c.As != null && !OutputNamePattern().IsMatch(c.As)) throw Invalid("invalid output name", p);
            var name = OutputName(c);
            if (!names.Add(name)) throw Invalid($"duplicate output name \"{name}\"", p);
        }
        var where = m.Where ?? [];
        for (var i = 0; i < where.Count; i++)
        {
            var w = where[i];
            var p = $"{path}.where[{i}]";
            if (w == null || string.IsNullOrEmpty(w.Column)) throw Invalid("column is required", p);
            if (!ReportsModel.QueryOps.Contains(w.Op)) throw Invalid($"unknown operator \"{w.Op}\"", p);
            CheckConditionValue(w, p);
        }
        var order = m.OrderBy ?? [];
        for (var i = 0; i < order.Count; i++)
            if (order[i] == null || string.IsNullOrEmpty(order[i].Column)) throw Invalid("column is required", $"{path}.orderBy[{i}]");
        if (m.Limit is { } limit)
        {
            if (limit < 1) throw Invalid("limit must be a positive integer", $"{path}.limit");
            if (maxRows is { } max && limit > max) throw Invalid($"limit is above the maximum of {max} rows", $"{path}.limit");
        }
    }

    internal static bool IsParamRef(JsonElement v) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("param", out var p) && p.ValueKind == JsonValueKind.String;

    private static void CheckConditionValue(ReportQueryCondition w, string p)
    {
        var v = w.Value;
        switch (w.Op)
        {
            case "isNull":
            case "isNotNull":
                return;
            case "between":
                if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 2) throw Invalid("between needs [low, high]", p);
                return;
            case "inRange":
                if (!IsParamRef(v)) throw Invalid("inRange needs { param } of a dateRange parameter", p);
                return;
            case "in":
            case "notIn":
                if (v.ValueKind != JsonValueKind.Array && !IsParamRef(v)) throw Invalid($"{w.Op} needs an array or {{ param }}", p);
                return;
            default:
                if (v.ValueKind == JsonValueKind.Undefined) throw Invalid("a value is required", p);
                if (v.ValueKind == JsonValueKind.Array) throw Invalid($"{w.Op} takes one value", p);
                if (!IsParamRef(v) && v.ValueKind == JsonValueKind.Object) throw Invalid("the value must be a literal or { param }", p);
                if (w.Op is "contains" or "startsWith" or "endsWith")
                    if (!IsParamRef(v) && v.ValueKind != JsonValueKind.String) throw Invalid($"{w.Op} needs a text value", p);
                return;
        }
    }

    /// <summary>The report parameter names a builder model refers to (<c>range.from</c> becomes <c>range</c>).</summary>
    public static List<string> ReferencedParams(ReportQueryModel model)
    {
        var output = new List<string>();
        void Add(JsonElement v)
        {
            if (!IsParamRef(v)) return;
            var name = v.GetProperty("param").GetString()!.Split('.')[0];
            if (!output.Contains(name)) output.Add(name);
        }
        foreach (var w in model.Where ?? [])
        {
            if (w.Value.ValueKind == JsonValueKind.Array)
                foreach (var e in w.Value.EnumerateArray()) Add(e);
            else Add(w.Value);
        }
        return output;
    }
}
