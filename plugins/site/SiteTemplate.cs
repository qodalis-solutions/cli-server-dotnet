using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// What a request gives <see cref="SiteTemplate.Fill"/>. <c>Rows</c>: the rows of a collection (null result: the source is unavailable; absent: every source is);
/// <c>Row</c>: the row of an item file; <c>Page</c>: the visitor's page number (<c>?p=</c>), an integer from 1, anything else is 1; <c>Url</c>: the request's path
/// and query (<c>/blog?tag=a&amp;p=2</c>) from which the pager's addresses are made (null: <c>/</c>).
/// </summary>
public sealed record SiteFillContext
{
    public Func<string, SiteRowSet?>? Rows { get; init; }
    public JsonObject? Row { get; init; }
    public double Page { get; init; } = 1;
    public string? Url { get; init; }
}

/// <summary>
/// <c>fillTemplate</c> of the site engine: fills the regions of a built file with rows (port of <c>template.ts</c>; <c>vectors/template/*.json</c> are the contract).
/// A file that starts with <c>&lt;!--qs:item {json}--&gt;</c> is an item file: the marker is removed and the text is filled with the row. A list is
/// <c>&lt;!--qs:list {json}--&gt;</c> ... <c>&lt;!--/qs:list--&gt;</c> with the sub-regions <c>qs:each</c>, <c>qs:empty</c> and <c>qs:pager</c>; tokens are <c>{{name}}</c> and
/// <c>{{name|date}}</c>, <c>|url</c>, <c>|seg</c>, <c>|text</c>, <c>|md</c>; <c>&lt;!--qs:if name--&gt;...&lt;!--/qs:if--&gt;</c> keeps its text when the value is not empty.
/// A value is written once and never read again as a template, and every <c>{</c> of a written value is <c>&amp;#123;</c>. Rows are <see cref="JsonObject"/>s,
/// see <see cref="SiteDynamicData"/>. Pure, linear, no locale (month names come from the file).
/// </summary>
public static class SiteTemplate
{
    private const string IfClose = "<!--/qs:if-->";

    private static bool NameStart(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool NameChar(char c) => NameStart(c) || c is >= '0' and <= '9' or '_';

    /// <summary>The name <c>[A-Za-z][A-Za-z0-9_]{0,63}</c> at a position: its end (exclusive), or -1.</summary>
    private static int NameEnd(string s, int at)
    {
        if (at >= s.Length || !NameStart(s[at])) return -1;
        var i = at + 1;
        while (i < s.Length && NameChar(s[i]) && i - at < 65) i++;
        return i - at > 64 ? -1 : i;
    }

    /// <summary>Paragraphs and line breaks of plain text, escaped: runs of two or more line feeds separate paragraphs, a single one is <c>&lt;br&gt;</c>; each paragraph loses spaces, tabs and line feeds at both ends and empty ones are dropped.</summary>
    public static string PlainTextHtml(string s)
    {
        var text = SiteFormat.Scrub(s).Replace("\r\n", "\n").Replace('\r', '\n');
        var o = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var j = i;
            while (j < text.Length && !(text[j] == '\n' && j + 1 < text.Length && text[j + 1] == '\n')) j++;
            var a = i;
            var b = j;
            while (a < b && text[a] is ' ' or '\t' or '\n') a++;
            while (b > a && text[b - 1] is ' ' or '\t' or '\n') b--;
            if (b > a) o.Append("<p>").Append(SiteFormat.Escape(text[a..b]).Replace("\n", "<br>")).Append("</p>");
            while (j < text.Length && text[j] == '\n') j++;
            i = j;
        }
        return o.ToString();
    }

    private static string TokenValue(object? v, string? mod, IReadOnlyList<string> months)
    {
        switch (mod)
        {
            case null:
                return v switch
                {
                    null => "",
                    string s => SiteFormat.Escape(s),
                    IReadOnlyList<string> list => string.Join(", ", list.Select(SiteFormat.Escape)),
                    _ => SiteFormat.Escape(SiteDynamicData.ValueText(v)),
                };
            case "date": return v is string d ? SiteFormat.FormatDate(d, months) ?? "" : "";
            case "url": return v is string u && SiteMarkdownLite.IsLiteUrl(u, false) ? SiteFormat.Escape(u) : "";
            case "seg": return SiteFormat.EncodeSegment(SiteDynamicData.ValueText(v));
            case "text": return PlainTextHtml(SiteDynamicData.ValueText(v));
            case "md": return SiteMarkdownLite.Render(SiteDynamicData.ValueText(v));
            default: return "";
        }
    }

    private static bool Truthy(object? v) => v != null && v is not "" && v is not false && v is not IReadOnlyList<string> { Count: 0 };

    /// <summary><c>{{name}}</c> and <c>{{name|mod}}</c> (mod: <c>[a-z]+</c>) of a piece of template, replaced; anything else with braces is text.</summary>
    private static string Tokens(string s, Func<string, object?> scope, IReadOnlyList<string> months)
    {
        var o = new StringBuilder();
        var i = 0;
        var last = 0;
        while (true)
        {
            var at = s.IndexOf("{{", i, StringComparison.Ordinal);
            if (at < 0) break;
            i = at + 1;
            var nameEnd = NameEnd(s, at + 2);
            if (nameEnd < 0) continue;
            var end = nameEnd;
            string? mod = null;
            if (end < s.Length && s[end] == '|')
            {
                var m = end + 1;
                while (m < s.Length && s[m] is >= 'a' and <= 'z') m++;
                if (m == end + 1) continue;
                mod = s[(end + 1)..m];
                end = m;
            }
            if (!(end + 1 < s.Length && s[end] == '}' && s[end + 1] == '}')) continue;
            o.Append(s, last, at - last).Append(TokenValue(scope(s[(at + 2)..nameEnd]), mod, months));
            last = end + 2;
            i = last;
        }
        return o.Append(s, last, s.Length - last).ToString();
    }

    /// <summary>The name of an <c>&lt;!--qs:if name--&gt;</c> opening marker at a position, with its length, or null.</summary>
    private static (string Name, int Length)? IfOpen(string s, int at)
    {
        const string head = "<!--qs:if ";
        if (string.CompareOrdinal(s, at, head, 0, head.Length) != 0) return null;
        var nameStart = at + head.Length;
        var nameEnd = NameEnd(s, nameStart);
        if (nameEnd < 0 || string.CompareOrdinal(s, nameEnd, "-->", 0, 3) != 0) return null;
        return (s[nameStart..nameEnd], nameEnd + 3 - at);
    }

    /// <summary>Tokens and <c>qs:if</c> of a piece of template. <c>qs:if</c> does not nest: the first closing marker ends it.</summary>
    private static string Scoped(string s, Func<string, object?> scope, IReadOnlyList<string> months)
    {
        var o = new StringBuilder();
        var i = 0;
        var closeless = false;
        while (i < s.Length)
        {
            var at = closeless ? -1 : s.IndexOf("<!--qs:if ", i, StringComparison.Ordinal);
            if (at < 0)
            {
                o.Append(Tokens(s[i..], scope, months));
                break;
            }
            var m = IfOpen(s, at);
            var end = m == null ? -1 : s.IndexOf(IfClose, at + m.Value.Length, StringComparison.Ordinal);
            if (m != null && end < 0) closeless = true;
            if (m == null || end < 0)
            {
                o.Append(Tokens(s[i..(at + 1)], scope, months));
                i = at + 1;
                continue;
            }
            o.Append(Tokens(s[i..at], scope, months));
            if (Truthy(scope(m.Value.Name))) o.Append(Tokens(s[(at + m.Value.Length)..end], scope, months));
            i = end + IfClose.Length;
        }
        return o.ToString();
    }

    private sealed record ListSpec(string Collection, List<SiteDataFilter> Filters, SiteDataSort? Sort, int Size, bool Paged, IReadOnlyList<string> Months, string Unavailable);

    private static IReadOnlyList<string> ReadMonths(JsonNode? v)
    {
        if (v is JsonArray a && a.Count == 12)
        {
            var list = new List<string>();
            foreach (var x in a)
            {
                if (x is JsonValue jv && jv.GetValueKind() == JsonValueKind.String) list.Add(jv.GetValue<string>());
                else return SiteFormat.EnglishMonths;
            }
            return list;
        }
        return SiteFormat.EnglishMonths;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static JsonNode? ParseJson(string json)
    {
        try { return SiteDocuments.Parse(json); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static ListSpec? ParseSpec(string json)
    {
        if (ParseJson(json) is not JsonObject r) return null;
        try
        {
            if (Str(r["collection"]) is not { Length: > 0 } collection) return null;
            if (r["size"] is not JsonValue sv || sv.GetValueKind() != JsonValueKind.Number) return null;
            var size = double.Parse(sv.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
            if (!double.IsFinite(size) || size != Math.Floor(size) || size < 1 || size > 1000) return null;
            var filters = new List<SiteDataFilter>();
            if (r["filters"] != null)
            {
                if (r["filters"] is not JsonArray fa || fa.Count > 5) return null;
                foreach (var f in fa)
                {
                    if (f is not JsonObject fo || Str(fo["field"]) is not { } field || Str(fo["op"]) is not { } op) return null;
                    if (fo.ContainsKey("value") && Str(fo["value"]) == null) return null;
                    filters.Add(new SiteDataFilter(field, op, Str(fo["value"]) ?? ""));
                }
            }
            SiteDataSort? sort = null;
            if (r["sort"] != null)
            {
                if (r["sort"] is not JsonObject so || Str(so["field"]) is not { } sf || Str(so["dir"]) is not { } dir || (dir != "asc" && dir != "desc")) return null;
                sort = new SiteDataSort(sf, dir);
            }
            var paged = false;
            if (r.ContainsKey("paged"))
            {
                if (r["paged"] is not JsonValue pv || pv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return null;
                paged = pv.GetValueKind() == JsonValueKind.True;
            }
            var unavailable = "";
            if (r.ContainsKey("unavailable"))
            {
                if (Str(r["unavailable"]) is not { } u) return null;
                unavailable = u;
            }
            return new ListSpec(collection, filters, sort, (int)size, paged, ReadMonths(r["months"]), unavailable);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static string FillList(ListSpec spec, string body, SiteFillContext ctx)
    {
        var source = ctx.Rows?.Invoke(spec.Collection);
        if (source == null) return spec.Unavailable.Length == 0 ? "" : $"<p class=\"qs-data-unavailable\">{SiteFormat.Escape(spec.Unavailable)}</p>";
        var fields = source.Fields ?? [];
        var baseOptions = new SiteQueryOptions { Filters = spec.Filters, Sort = spec.Sort, Fields = fields };
        var total = SiteDynamicData.CountRows(source.Rows, baseOptions);
        var pages = Math.Max(1, (total + spec.Size - 1) / spec.Size);
        var wantedValue = ctx.Page;
        var wanted = double.IsFinite(wantedValue) && wantedValue == Math.Floor(wantedValue) && wantedValue >= 1 ? wantedValue : 1;
        var page = spec.Paged ? (int)Math.Min(wanted, pages) : 1;
        var items = SiteDynamicData.QueryRows(source.Rows, baseOptions with { Skip = (double)(page - 1) * spec.Size, Take = spec.Size }).Items;
        var pager = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["pages"] = pages.ToString(CultureInfo.InvariantCulture),
            ["prevUrl"] = page > 1 ? SiteFormat.PagerUrl(ctx.Url, page - 1) : "",
            ["nextUrl"] = page < pages ? SiteFormat.PagerUrl(ctx.Url, page + 1) : "",
        };

        var used = new HashSet<string>(StringComparer.Ordinal);
        var o = new StringBuilder();
        var i = 0;
        while (i < body.Length)
        {
            var best = -1;
            var kind = "";
            foreach (var k in new[] { "each", "empty", "pager" })
            {
                var at = used.Contains(k) ? -1 : body.IndexOf($"<!--qs:{k}-->", i, StringComparison.Ordinal);
                if (at >= 0 && (best < 0 || at < best)) { best = at; kind = k; }
            }
            if (best < 0) { o.Append(body, i, body.Length - i); break; }
            used.Add(kind);
            var openEnd = best + $"<!--qs:{kind}-->".Length;
            var close = body.IndexOf($"<!--/qs:{kind}-->", openEnd, StringComparison.Ordinal);
            if (close < 0)
            {
                o.Append(body, i, openEnd - i);
                i = openEnd;
                continue;
            }
            o.Append(body, i, best - i);
            var inner = body[openEnd..close];
            if (kind == "each")
                foreach (var row in items) o.Append(Scoped(inner, n => SiteDynamicData.RowValue(row, n), spec.Months));
            else if (kind == "empty")
            {
                if (items.Count == 0) o.Append(inner);
            }
            else if (spec.Paged && pages > 1)
                o.Append(Scoped(inner, n => pager.TryGetValue(n, out var pv) ? pv : null, spec.Months));
            i = close + $"<!--/qs:{kind}-->".Length;
        }
        return o.ToString();
    }

    /// <summary>
    /// Fills the regions of a built file (see the class comment). Edge cases: an opening marker without its closing marker (each, empty, pager, if) is
    /// left as it is, and for a list the rest of the file is left as it is; only the first <c>each</c>, <c>empty</c> and <c>pager</c> of a list count, later
    /// ones stay as text; a list whose JSON is invalid or incomplete gives nothing; an unavailable source gives its text in
    /// <c>&lt;p class="qs-data-unavailable"&gt;</c> (nothing when empty); a field the row lacks, an unknown modifier give <c>""</c>, a name of a bad form is not a
    /// token; the text outside regions of a file that is not an item file is left exactly as it is.
    /// </summary>
    public static string Fill(string html, SiteFillContext? context = null)
    {
        context ??= new SiteFillContext();
        var s = html ?? "";
        Func<string, object?>? scope = null;
        IReadOnlyList<string> months = SiteFormat.EnglishMonths;
        if (s.StartsWith("<!--qs:item ", StringComparison.Ordinal))
        {
            var end = s.IndexOf("-->", StringComparison.Ordinal);
            if (end >= 0)
            {
                const int head = 12;
                months = ParseJson(s[head..end]) is JsonObject o ? ReadMonths(o["months"]) : SiteFormat.EnglishMonths;
                s = s[(end + 3)..];
                var row = context.Row;
                scope = n => SiteDynamicData.RowValue(row, n);
            }
        }
        string Text(string t) => scope != null ? Scoped(t, scope, months) : t;
        var outp = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            var at = s.IndexOf("<!--qs:list ", i, StringComparison.Ordinal);
            if (at < 0)
            {
                outp.Append(Text(s[i..]));
                break;
            }
            var markEnd = s.IndexOf("-->", at, StringComparison.Ordinal);
            var close = markEnd < 0 ? -1 : s.IndexOf("<!--/qs:list-->", markEnd + 3, StringComparison.Ordinal);
            if (close < 0)
            {
                outp.Append(Text(s[i..at])).Append(s, at, s.Length - at);
                break;
            }
            outp.Append(Text(s[i..at]));
            var spec = ParseSpec(s[(at + 12)..markEnd]);
            if (spec != null) outp.Append(FillList(spec, s[(markEnd + 3)..close], context));
            i = close + "<!--/qs:list-->".Length;
        }
        return outp.ToString();
    }
}
