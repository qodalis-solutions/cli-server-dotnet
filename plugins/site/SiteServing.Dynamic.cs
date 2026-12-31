using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Dynamic data in the published sites (port of the Node plugin's <c>serve.ts</c>): a built file with regions (<c>&lt;!--qs:list {json}--&gt;</c>, <c>&lt;!--qs:item {json}--&gt;</c>) is filled
/// for every request with <see cref="SiteTemplate.Fill"/>, from the rows of the collections the site may use; an item file (<c>&lt;parent path&gt;/[key]</c>) needs the row of the
/// key in the address. A file without regions is served as it is.
/// </summary>
public static partial class SiteServing
{
    private const string Marker = "<!--qs:";

    /// <summary>
    /// The data regions of a built file as the JSON texts of their markers (port of the Node <c>scanRegions</c>, rule 16a): one forward scan with <c>IndexOf</c>, never a lazy regular
    /// expression. A <c>&lt;!--qs:list</c> or <c>&lt;!--qs:item</c> marker is followed by <c> {</c> and a JSON object up to the first <c>--&gt;</c> (the JSON escapes <c>-</c>, <c>&lt;</c> and
    /// <c>&gt;</c>); any other word (<c>if</c>, <c>each</c>, <c>empty</c>, <c>pager</c> and their closers) is another directive of the engine and is skipped.
    /// <paramref name="error"/> says what is wrong with the first malformed marker (null: none).
    /// </summary>
    internal static List<string> RegionJsons(string content, out string? error)
    {
        error = null;
        var found = new List<string>();
        var from = content.IndexOf(Marker, StringComparison.Ordinal);
        while (from >= 0)
        {
            var kindEnd = from + Marker.Length;
            var word = string.CompareOrdinal(content, kindEnd, "list", 0, 4) == 0 || string.CompareOrdinal(content, kindEnd, "item", 0, 4) == 0;
            if (!word)
            {
                from = content.IndexOf(Marker, kindEnd, StringComparison.Ordinal);
                continue;
            }
            if (string.CompareOrdinal(content, kindEnd + 4, " {", 0, 2) != 0)
            {
                error = $"a data region marker at offset {from} is not <!--qs:list {{...}}--> or <!--qs:item {{...}}-->";
                return found;
            }
            var start = kindEnd + 5;
            var end = content.IndexOf("-->", start, StringComparison.Ordinal);
            if (end < 0)
            {
                error = $"the data region at offset {from} has no closing -->";
                return found;
            }
            var json = content.Substring(start, end - start);
            if (!IsJsonObject(json))
            {
                error = $"the data region at offset {from} does not hold a JSON object";
                return found;
            }
            found.Add(json);
            from = content.IndexOf(Marker, end + 3, StringComparison.Ordinal);
        }
        return found;
    }

    private static bool IsJsonObject(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The JSON of the marker an item file starts with (null: it does not start with one, or it is not closed).</summary>
    private static string? ItemMarkerJson(string content)
    {
        if (!content.StartsWith("<!--qs:item {", StringComparison.Ordinal)) return null;
        var end = content.IndexOf("-->", 13, StringComparison.Ordinal);
        return end < 0 ? null : content.Substring(12, end - 12);
    }

    [GeneratedRegex(@"^[1-9][0-9]{0,8}\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PageNumber();

    private const int MaxRegionCache = 2000;
    // one parse per file etag, however many first visits arrive together (single flight)
    private static readonly ConcurrentDictionary<string, Lazy<string[]?>> RegionCache = new(StringComparer.Ordinal);

    /// <summary>The collections the regions of a file name (null: the file has no regions), found once per file and kept by its etag.</summary>
    internal static string[]? RegionCollections(VersionFileRecord file)
    {
        if (RegionCache.Count > MaxRegionCache) RegionCache.Clear();
        return RegionCache.GetOrAdd(file.Etag, _ => new Lazy<string[]?>(() => FindCollections(file.Content), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private static string[]? FindCollections(string content)
    {
        if (!content.Contains("<!--qs:", StringComparison.Ordinal)) return null;
        var names = new List<string>();
        foreach (var json in RegionJsons(content, out _))
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject o && o["collection"] is JsonValue v && v.TryGetValue<string>(out var c) && !names.Contains(c)) names.Add(c);
            }
            catch (JsonException)
            {
                // an invalid region fills to nothing
            }
        }
        return names.ToArray();
    }

    /// <summary>
    /// A file with regions, filled for this request: rows only of the collections the site may use (any other is "unavailable", whatever the file says). An item file needs its
    /// row: none is a 404 of the site, a source that is down (or a collection the site no longer may use) a 503 with <c>Retry-After: 30</c> and the 404 design.
    /// </summary>
    private static async Task SendFilledAsync(HttpContext context, SiteService service, RoutingEntry entry, VersionFileRecord file, IReadOnlyList<string> collections, string? key, string url, string maxAge)
    {
        var ct = context.RequestAborted;
        var request = context.Request;
        var response = context.Response;
        var head = HttpMethods.IsHead(request.Method);
        var site = await service.Store.GetSiteAsync(entry.SiteId, ct);
        var fetched = new Dictionary<string, SiteRowSet?>(StringComparer.Ordinal);
        var allowed = site != null ? await service.Data.AllowedAsync(site, ct) : null;
        if (site != null && allowed != null)
        {
            foreach (var id in collections)
            {
                if (!allowed.TryGetValue(id, out var c))
                {
                    fetched[id] = null;
                    continue;
                }
                try
                {
                    var (rows, _) = await service.Data.RowsAsync(site, id, null, allowed, ct);
                    fetched[id] = new SiteRowSet(rows.Select(r => SiteService.RowJson(r) as JsonObject).ToList(), c.Fields.Select(f => f.Name).ToList());
                }
                catch (SiteSourceUnavailableException)
                {
                    fetched[id] = null;
                }
            }
        }
        JsonObject? row = null;
        if (key != null)
        {
            var markerJson = ItemMarkerJson(file.Content);
            var id = "";
            try
            {
                if (markerJson != null && JsonNode.Parse(markerJson) is JsonObject o && o["collection"] is JsonValue v && v.TryGetValue<string>(out var c)) id = c;
            }
            catch (JsonException)
            {
                id = "";
            }
            SiteRow? found = null;
            var down = site == null || id == "" || (fetched.TryGetValue(id, out var set) && set == null);
            if (!down)
            {
                try
                {
                    found = await service.Data.RowAsync(site!, id, key, allowed, ct);
                }
                catch (SiteSourceUnavailableException)
                {
                    down = true;
                }
            }
            if (down || found == null)
            {
                var notFound = await service.Store.GetVersionFileAsync(entry.ActiveVersionId, "/404", ct);
                BaseHeaders(response, down ? "no-store" : $"public, max-age={Math.Min(service.CacheSeconds, service.DataCacheSeconds)}");
                if (down) response.Headers["Retry-After"] = "30";
                if (notFound != null) await ApplyPagePolicyAsync(context, service, entry, notFound.Content);
                await Write(response, down ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound, "text/html; charset=utf-8",
                    notFound?.Content ?? (down ? "Unavailable" : "Not found"), head, ct);
                return;
            }
            row = SiteService.RowJson(found) as JsonObject;
        }
        var raw = request.Query["p"].ToString();
        var page = PageNumber().IsMatch(raw) ? double.Parse(raw, System.Globalization.CultureInfo.InvariantCulture) : 1;
        var body = SiteTemplate.Fill(file.Content, new SiteFillContext { Rows = c => fetched.GetValueOrDefault(c), Row = row, Page = page, Url = url });
        var etag = $"\"{SiteBundles.Sha256(body)[..32]}\"";
        BaseHeaders(response, $"public, max-age={Math.Min(service.CacheSeconds, service.DataCacheSeconds)}");
        response.Headers.ETag = etag;
        // only a page gets the page policy: the sitemap is sandboxed with nothing loadable
        if (SiteService.ImpliedContentType(file.Path) == "text/html") await ApplyPagePolicyAsync(context, service, entry, body);
        else response.Headers.ContentSecurityPolicy = NonHtmlCsp;
        if (request.Headers.IfNoneMatch.ToString() == etag)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        await Write(response, file.Status == 0 ? 200 : file.Status, TypeOf(file), body, head, ct);
    }
}
