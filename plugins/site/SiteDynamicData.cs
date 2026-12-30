using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A filter of <see cref="SiteDynamicData.QueryRows"/>: <c>Op</c> is eq, ne, contains, gt, lt, empty or notEmpty (any other matches no row); <c>Value</c> is text, null counts as <c>""</c>.</summary>
public sealed record SiteDataFilter(string Field, string Op, string? Value = null);

/// <summary>A sort: <c>Dir</c> is <c>desc</c> or anything else (ascending).</summary>
public sealed record SiteDataSort(string Field, string Dir = "asc");

/// <summary>
/// Options of <see cref="SiteDynamicData.QueryRows"/>. <c>Skip</c> / <c>Take</c>: below 0 is 0, decimals are rounded down, <c>Take</c> null is all rows.
/// <c>Fields</c>: the only fields that may be read (a filter on another field matches no row, a sort on one is ignored) and the exact fields of the rows
/// returned, in that order; null: no limit and the rows are returned as they are.
/// </summary>
public sealed record SiteQueryOptions
{
    public IReadOnlyList<SiteDataFilter>? Filters { get; init; }
    public SiteDataSort? Sort { get; init; }
    public double? Skip { get; init; }
    public double? Take { get; init; }
    public IReadOnlyList<string>? Fields { get; init; }
}

/// <summary>The rows after the filters, skip and take (<c>Total</c>: the count after the filters, before skip and take).</summary>
public sealed record SiteQueryResult(IReadOnlyList<JsonObject?> Items, int Total);

/// <summary>What a list region may read: its rows and the fields it may read.</summary>
public sealed record SiteRowSet(IReadOnlyList<JsonObject?> Rows, IReadOnlyList<string> Fields);

/// <summary>
/// Rows of a collection in memory: <c>queryRows</c> of the site engine (port of <c>data.ts</c>; <c>vectors/data/query.json</c> is the contract).
/// <para>
/// <b>Rows are <see cref="JsonObject"/>s</b> (a null row counts as an object without fields). A field is read as an own property only; its value is
/// one of <c>string</c> (lone surrogates replaced by U+FFFD), <c>double</c> (a finite JSON number, read as an IEEE double), <c>bool</c>,
/// <c>IReadOnlyList&lt;string&gt;</c> (a JSON array keeps only its string items) or <c>null</c> (missing, JSON null, an object, a non-finite number).
/// This is the "value" type of every function here. Rows are never changed; without <c>Fields</c> the result holds the input objects themselves,
/// with <c>Fields</c> new objects.
/// </para>
/// A string that holds a lone surrogate written as a JSON escape (<c>\ud800</c>) cannot be read from a <see cref="JsonNode"/> backed by a parsed
/// document in .NET (<c>GetValue</c> throws); such a value reads as null. Build rows from strings if that matters.
/// </summary>
public static class SiteDynamicData
{
    private static readonly string[] Ops = ["eq", "ne", "contains", "gt", "lt", "empty", "notEmpty"];

    /// <summary>The value of a field of a row (see the class comment); null when missing or not usable.</summary>
    public static object? RowValue(JsonObject? row, string name)
    {
        if (row == null || !row.TryGetPropertyValue(name, out var v) || v == null) return null;
        try
        {
            switch (v)
            {
                case JsonValue value:
                    switch (value.GetValueKind())
                    {
                        case JsonValueKind.String: return SiteFormat.Scrub(value.GetValue<string>());
                        case JsonValueKind.True: return true;
                        case JsonValueKind.False: return false;
                        case JsonValueKind.Number:
                        {
                            var d = Number(value);
                            return double.IsFinite(d) ? d : null;
                        }
                        default: return null;
                    }
                case JsonArray array:
                {
                    var list = new List<string>();
                    foreach (var item in array)
                        if (item is JsonValue iv && iv.GetValueKind() == JsonValueKind.String) list.Add(SiteFormat.Scrub(iv.GetValue<string>()));
                    return list;
                }
                default: return null;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static double Number(JsonValue value)
    {
        if (value.TryGetValue<double>(out var d)) return d;
        return double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>The text of a value: a number as <see cref="SiteFormat.FormatNumber"/>, a boolean as <c>true</c>/<c>false</c>, a list joined with <c>, </c>, null as <c>""</c>.</summary>
    public static string ValueText(object? v) => v switch
    {
        null => "",
        double d => SiteFormat.FormatNumber(d),
        bool b => b ? "true" : "false",
        IReadOnlyList<string> list => string.Join(", ", list),
        string s => s,
        _ => "",
    };

    /// <summary>Compares two strings by code point (not by UTF-16 unit): negative, 0 or positive. Lone surrogates compare as their own values.</summary>
    public static int CompareCodePoints(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            var x = CodePointAt(a, i);
            var y = CodePointAt(b, j);
            if (x != y) return x < y ? -1 : 1;
            i += x > 0xffff ? 2 : 1;
            j += y > 0xffff ? 2 : 1;
        }
        var ra = a.Length - i;
        var rb = b.Length - j;
        return ra == rb ? 0 : ra < rb ? -1 : 1;
    }

    private static int CodePointAt(string s, int i) =>
        char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? char.ConvertToUtf32(s[i], s[i + 1]) : s[i];

    private static string Fold(string s)
    {
        var any = false;
        foreach (var c in s)
            if (c is >= 'A' and <= 'Z') { any = true; break; }
        return any ? string.Create(s.Length, s, (span, src) => { for (var i = 0; i < src.Length; i++) span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i]; }) : s;
    }

    /// <summary><c>-?[0-9]+(\.[0-9]+)?</c> as a number, else null.</summary>
    private static double? ParseNumber(string s)
    {
        var i = s.Length > 0 && s[0] == '-' ? 1 : 0;
        var start = i;
        while (i < s.Length && s[i] is >= '0' and <= '9') i++;
        if (i == start) return null;
        if (i < s.Length)
        {
            if (s[i] != '.') return null;
            var f = ++i;
            while (i < s.Length && s[i] is >= '0' and <= '9') i++;
            if (i == f || i != s.Length) return null;
        }
        return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static bool IsEmptyValue(object? v) => v == null || v is "" || v is IReadOnlyList<string> { Count: 0 };

    private static bool Equal(object? v, string value) => v switch
    {
        IReadOnlyList<string> list => list.Contains(value, StringComparer.Ordinal),
        string s => s == value,
        double d => ParseNumber(value) is { } n && n == d,
        bool b => value == (b ? "true" : "false"),
        _ => false,
    };

    private static bool Matches(object? v, string op, string value)
    {
        switch (op)
        {
            case "empty": return IsEmptyValue(v);
            case "notEmpty": return !IsEmptyValue(v);
            case "eq": return Equal(v, value);
            case "ne": return !Equal(v, value);
            case "contains":
            {
                if (v == null) return false;
                var needle = Fold(value);
                var texts = v is IReadOnlyList<string> list ? list : [ValueText(v)];
                return texts.Any(t => Fold(t).Contains(needle, StringComparison.Ordinal));
            }
            case "gt" or "lt":
            {
                int c;
                if (v is string s) c = CompareCodePoints(s, value);
                else if (v is double d)
                {
                    if (ParseNumber(value) is not { } n) return false;
                    c = d < n ? -1 : d > n ? 1 : 0;
                }
                else return false;
                return op == "gt" ? c > 0 : c < 0;
            }
            default: return false;
        }
    }

    private static int Rank(object v) => v is double ? 0 : v is bool ? 1 : 2;

    private static object? SortKey(object? v) => v is IReadOnlyList<string> list ? (list.Count > 0 ? list[0] : null) : v;

    private static int CompareKeys(object a, object b)
    {
        if (Rank(a) != Rank(b)) return Rank(a) < Rank(b) ? -1 : 1;
        if (a is string sa) return CompareCodePoints(sa, (string)b);
        var x = a is bool ba ? (ba ? 1d : 0d) : (double)a;
        var y = b is bool bb ? (bb ? 1d : 0d) : (double)b;
        return x < y ? -1 : x > y ? 1 : 0;
    }

    private static double Count(double? n, double fallback) => n is { } v && double.IsFinite(v) ? Math.Max(0, Math.Floor(v)) : fallback;

    private static List<JsonObject?> Filter(IEnumerable<JsonObject?>? rows, SiteQueryOptions options, HashSet<string>? allowed)
    {
        var filters = options.Filters ?? [];
        var list = new List<JsonObject?>();
        foreach (var row in rows ?? [])
        {
            var ok = true;
            foreach (var f in filters)
            {
                if (f == null || Array.IndexOf(Ops, f.Op) < 0 || (allowed != null && !allowed.Contains(f.Field))
                    || !Matches(RowValue(row, f.Field), f.Op, f.Value == null ? "" : SiteFormat.Scrub(f.Value)))
                { ok = false; break; }
            }
            if (ok) list.Add(row);
        }
        return list;
    }

    /// <summary>
    /// Filters, sorts and pages rows in memory. The filters are ANDed; <c>Total</c> is the count after them. Strings compare by code point,
    /// <c>contains</c> folds ASCII capitals only, numbers compare as numbers (a filter value that is not <c>-?digits[.digits]</c> never equals or orders
    /// against a number), dates are strings (ISO text); <c>eq</c> on a list matches an item, <c>contains</c> an item that contains the text, <c>ne</c> is not
    /// <c>eq</c>; <c>eq</c> on a boolean takes <c>true</c> or <c>false</c>; null equals nothing; <c>empty</c> is null, <c>""</c> or an empty list;
    /// <c>gt</c>/<c>lt</c> work on strings and numbers only. A filter on a field outside <c>Fields</c>, or with an unknown operator, matches no row; a sort on
    /// a field outside <c>Fields</c> is not applied. Null (and an empty list) sorts last in both directions, a list sorts by its first item, values of
    /// different types order number, boolean, string; the sort is stable; without a sort the rows keep their order.
    /// </summary>
    public static SiteQueryResult QueryRows(IEnumerable<JsonObject?>? rows, SiteQueryOptions? options = null)
    {
        options ??= new SiteQueryOptions();
        var allowed = options.Fields == null ? null : new HashSet<string>(options.Fields, StringComparer.Ordinal);
        var list = Filter(rows, options, allowed);
        var total = list.Count;
        var skip = Count(options.Skip, 0);
        var take = options.Take == null ? list.Count : Count(options.Take, 0);
        if (take == 0 || skip >= list.Count) return new SiteQueryResult([], total);
        var sort = options.Sort;
        if (sort != null && (allowed == null || allowed.Contains(sort.Field)))
        {
            var desc = sort.Dir == "desc";
            var keyed = list.Select((row, index) => (Row: row, Index: index, Key: SortKey(RowValue(row, sort.Field)))).ToList();
            keyed.Sort((a, b) =>
            {
                if (a.Key == null || b.Key == null) return a.Key == b.Key ? a.Index - b.Index : a.Key == null ? 1 : -1;
                var c = CompareKeys(a.Key, b.Key);
                return c != 0 ? (desc ? -c : c) : a.Index - b.Index;
            });
            list = keyed.Select(k => k.Row).ToList();
        }
        var from = (int)skip;
        var count = (int)Math.Min(take, list.Count - from);
        var items = list.GetRange(from, count);
        if (options.Fields != null)
        {
            var names = options.Fields;
            items = items.Select(row =>
            {
                var o = new JsonObject();
                foreach (var n in names) o[n] = ToNode(RowValue(row, n));
                return (JsonObject?)o;
            }).ToList();
        }
        return new SiteQueryResult(items, total);
    }

    /// <summary>The number of rows the filters keep (what <see cref="QueryRows"/> reports as <c>Total</c>), without sorting.</summary>
    public static int CountRows(IEnumerable<JsonObject?>? rows, SiteQueryOptions? options = null)
    {
        options ??= new SiteQueryOptions();
        var allowed = options.Fields == null ? null : new HashSet<string>(options.Fields, StringComparer.Ordinal);
        return Filter(rows, options, allowed).Count;
    }

    private static JsonNode? ToNode(object? v) => v switch
    {
        null => null,
        string s => JsonValue.Create(s),
        double d => JsonValue.Create(d),
        bool b => JsonValue.Create(b),
        IReadOnlyList<string> list => new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        _ => null,
    };
}
