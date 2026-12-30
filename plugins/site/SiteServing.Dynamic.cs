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
    /// <summary>The regions of a built file; the JSON escapes <c>-</c>, <c>&lt;</c> and <c>&gt;</c>, so a region never holds <c>--&gt;</c> itself.</summary>
    [GeneratedRegex(@"<!--qs:(list|item) (\{[\s\S]*?\})-->")]
    private static partial Regex RegionPattern();

    [GeneratedRegex(@"^<!--qs:item (\{[\s\S]*?\})-->")]
    private static partial Regex ItemMarker();

    [GeneratedRegex(@"^[1-9][0-9]{0,8}\z")]
    private static partial Regex PageNumber();

    private const int MaxRegionCache = 2000;
    private static readonly ConcurrentDictionary<string, string[]?> RegionCache = new(StringComparer.Ordinal);

    /// <summary>The collections the regions of a file name (null: the file has no regions), found once per file and kept by its etag.</summary>
    internal static string[]? RegionCollections(VersionFileRecord file)
    {
        if (RegionCache.TryGetValue(file.Etag, out var cached)) return cached;
        string[]? result = null;
        if (file.Content.Contains("<!--qs:", StringComparison.Ordinal))
        {
            var names = new List<string>();
            foreach (Match m in RegionPattern().Matches(file.Content))
            {
                try
                {
                    if (JsonNode.Parse(m.Groups[2].Value) is JsonObject o && o["collection"] is JsonValue v && v.TryGetValue<string>(out var c) && !names.Contains(c)) names.Add(c);
                }
                catch (JsonException)
                {
                    // an invalid region fills to nothing
                }
            }
            result = names.ToArray();
        }
        if (RegionCache.Count > MaxRegionCache) RegionCache.Clear();
        RegionCache[file.Etag] = result;
        return result;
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
            var marker = ItemMarker().Match(file.Content);
            var id = "";
            try
            {
                if (marker.Success && JsonNode.Parse(marker.Groups[1].Value) is JsonObject o && o["collection"] is JsonValue v && v.TryGetValue<string>(out var c)) id = c;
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
        if (request.Headers.IfNoneMatch.ToString() == etag)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        await Write(response, file.Status == 0 ? 200 : file.Status, TypeOf(file), body, head, ct);
    }
}
