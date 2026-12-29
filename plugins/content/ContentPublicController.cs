using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Content;

/// <summary>The body of <c>PATCH /comments/{id}</c>.</summary>
public sealed class ContentCommentEdit
{
    public string? Body { get; set; }
}

/// <summary>The body of <c>POST /comments/{id}/report</c>.</summary>
public sealed class ContentReportInput
{
    public string? Reason { get; set; }
}

/// <summary>
/// The public read API at <c>/api/qd/content/public</c> for the host's site: published articles, their approved comments,
/// the RSS and Atom feeds and the sitemap. Anonymous (<c>QdBuilder.AddPublicRoute</c>); posting a comment needs a signed-in
/// user, or the <c>allowGuests</c> setting. Every GET carries an <c>ETag</c> (a hash of the body) and
/// <c>Cache-Control: public, max-age=…</c>, and answers 304 to a matching <c>If-None-Match</c>.
/// </summary>
[ApiController]
[Route(Prefix)]
[ContentErrors]
[ContentJson]
[ContentResponseCache]
public sealed class ContentPublicController(ContentService content) : ControllerBase, IActionFilter
{
    public const string Prefix = "/api/qd/content/public";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------- caching

    /// <summary>What a public write answers is never cached (a comment's author, its status).</summary>
    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (!HttpMethods.IsGet(context.HttpContext.Request.Method) && !HttpMethods.IsHead(context.HttpContext.Request.Method))
            context.HttpContext.Response.Headers.CacheControl = "no-store";
    }

    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    private IActionResult Cached(string contentType, string body, bool isPrivate = false)
    {
        var etag = "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..32].ToLowerInvariant() + "\"";
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = isPrivate ? Qodalis.Server.Abstractions.Http.QdCacheControl.NoStore : $"public, max-age={content.Options.MaxAgeSeconds}";
        if (Qodalis.Server.Http.QdHttpCacheExtensions.IsNotModified(Request, new Qodalis.Server.Abstractions.Http.QdValidators(etag))) return StatusCode(StatusCodes.Status304NotModified);
        return new ContentResult { Content = body, ContentType = contentType, StatusCode = 200 };
    }

    private IActionResult CachedJson(object value) => Cached("application/json; charset=utf-8", JsonSerializer.Serialize(value, Json));

    // ---------------------------------------------------------------- articles

    [AcceptVerbs("GET", "HEAD", Route = "articles")]
    public async Task<IActionResult> Articles([FromQuery] string? category, [FromQuery] string? tag, [FromQuery] string? language, [FromQuery] string? kind,
        [FromQuery] string? q, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? page, [FromQuery] int? size, [FromQuery] string? sort, [FromQuery] string? match,
        [FromQuery] string? languageFallback, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(match) && match is not ("any" or "all")) throw ContentException.BadRequest("match is any or all", "match");
        if (!string.IsNullOrEmpty(sort) && !ContentAdminController.Sorts.Contains(sort)) throw ContentException.BadRequest($"sort is one of {string.Join(", ", ContentAdminController.Sorts)}", "sort");
        if (!string.IsNullOrEmpty(kind) && !ContentKinds.All.Contains(kind)) throw ContentException.BadRequest("unknown kind", "kind");
        var query = new ContentArticleQuery
        {
            CategoryId = category, Tag = tag, Language = language, Kind = kind, Q = q, From = Date(from, "from"), To = Date(to, "to"),
            TermValues = TaxonomyValues(Request.Query), MatchAny = match == "any", LanguageFallback = languageFallback,
            Sort = string.IsNullOrEmpty(sort) ? "-publishedAt" : sort, Page = ContentAdminController.Page(page), Size = ContentAdminController.Size(size),
        };
        var result = await content.ListPublicArticlesAsync(query, ct);
        var sources = await content.SourcesOfAsync(result.Items, ct);
        return CachedJson(new { items = result.Items.Select(a => ContentViews.PublicSummary(a, a.SourceId != null ? sources.GetValueOrDefault(a.SourceId) : null)), total = result.Total });
    }

    /// <summary>The <c>taxonomy.&lt;key&gt;=A,B</c> parameters: several values per key, comma separated (repeated parameters add up).</summary>
    private static Dictionary<string, List<string>> TaxonomyValues(IQueryCollection query)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in query.Where(p => p.Key.StartsWith("taxonomy.", StringComparison.OrdinalIgnoreCase) && p.Key.Length > "taxonomy.".Length))
        {
            var values = p.Value.SelectMany(v => (v ?? "").Split(',')).Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
            if (values.Count == 0) continue;
            var key = p.Key["taxonomy.".Length..];
            if (result.TryGetValue(key, out var list)) list.AddRange(values); else result[key] = values;
        }
        return result;
    }

    private static DateTimeOffset? Date(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) return date;
        throw ContentException.BadRequest($"{field} must be an ISO 8601 date", field);
    }

    [AcceptVerbs("GET", "HEAD", Route = "articles/{slug}")]
    public async Task<IActionResult> Article(string slug, CancellationToken ct)
    {
        var (article, redirectTo) = await content.GetPublicArticleAsync(slug, ct);
        if (redirectTo != null)
        {
            Response.Headers.Location = $"{Request.PathBase}{Prefix}/articles/{Uri.EscapeDataString(redirectTo)}";
            Response.Headers.CacheControl = $"public, max-age={content.Options.MaxAgeSeconds}";
            return StatusCode(StatusCodes.Status301MovedPermanently);
        }
        return article == null ? throw ContentException.NotFound("article not found", "article_not_found")
            : CachedJson(ContentViews.PublicArticle(article, article.SourceId == null ? null : await content.Store.GetSourceAsync(article.SourceId, ct)));
    }

    // ---------------------------------------------------------------- comments

    [AcceptVerbs("GET", "HEAD", Route = "articles/{slug}/comments")]
    public async Task<IActionResult> Comments(string slug, [FromQuery] int? page, [FromQuery] int? size, CancellationToken ct)
    {
        // a signed-in caller also sees their own pending comments: such an answer is private
        // the answer depends on who asks, so no cache may reuse an anonymous one for a signed-in caller
        Response.Headers.Vary = "Authorization, Cookie";
        var principal = await content.ResolveCallerAsync(HttpContext, ct);
        var result = await content.ListPublicCommentsAsync(slug, ContentAdminController.Page(page), ContentAdminController.Size(size), principal, ct);
        var window = await content.EditWindowMinutesAsync(ct);
        var avatars = await content.ResolveAuthorAvatarsAsync(result.Items, ct);
        var body = JsonSerializer.Serialize(new { items = result.Items.Select(c => ContentViews.PublicComment(c, null, principal, window, avatars)), total = result.Total }, Json);
        return Cached("application/json; charset=utf-8", body, isPrivate: principal != null);
    }

    [HttpPost("articles/{slug}/comments")]
    public async Task<IActionResult> AddComment(string slug, [FromBody] ContentCommentInput input, CancellationToken ct)
    {
        var caller = await content.ResolveCallerAsync(HttpContext, ct);
        var comment = await content.AddCommentAsync(slug, input, caller, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        // a spam comment looks like a pending one to its author
        return StatusCode(StatusCodes.Status201Created, ContentViews.PublicComment(comment, comment.Status == ContentCommentStatuses.Spam ? ContentCommentStatuses.Pending : null, caller, await content.EditWindowMinutesAsync(ct), await content.ResolveAuthorAvatarsAsync([comment], ct)));
    }

    [HttpPatch("comments/{id}")]
    public async Task<IActionResult> EditComment(string id, [FromBody] ContentCommentEdit input, CancellationToken ct)
    {
        var principal = await content.ResolveCallerAsync(HttpContext, ct);
        var comment = await content.EditCommentAsync(id, input.Body, principal, ct);
        return Ok(ContentViews.PublicComment(comment, null, principal, await content.EditWindowMinutesAsync(ct), await content.ResolveAuthorAvatarsAsync([comment], ct)));
    }

    [HttpDelete("comments/{id}")]
    public async Task<IActionResult> DeleteComment(string id, CancellationToken ct)
    {
        await content.DeleteOwnCommentAsync(id, await content.ResolveCallerAsync(HttpContext, ct), ct);
        return NoContent();
    }

    [HttpPost("comments/{id}/report")]
    public async Task<IActionResult> Report(string id, [FromBody] ContentReportInput input, CancellationToken ct)
    {
        await content.ReportCommentAsync(id, input.Reason, await content.ResolveCallerAsync(HttpContext, ct), HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        return NoContent();
    }

    // ---------------------------------------------------------------- feeds and sitemap

    private string ArticleUrl(string slug)
    {
        if (!string.IsNullOrWhiteSpace(content.Options.PublicBaseUrlValue)) return $"{content.Options.PublicBaseUrlValue.TrimEnd('/')}/{slug}";
        return $"{Request.Scheme}://{Request.Host}{Request.PathBase}{Prefix}/articles/{slug}";
    }

    private string SiteUrl() =>
        string.IsNullOrWhiteSpace(content.Options.PublicBaseUrlValue) ? $"{Request.Scheme}://{Request.Host}{Request.PathBase}{Prefix}/articles" : content.Options.PublicBaseUrlValue.TrimEnd('/');

    private async Task<IReadOnlyList<ContentArticle>> NewestAsync(string? language, string? category, int count, CancellationToken ct) =>
        (await content.ListPublicArticlesAsync(new ContentArticleQuery { Language = language, CategoryId = category, Sort = "-publishedAt", Size = count }, ct)).Items;

    /// <summary>The feed's own absolute URL: <c>publicApiBaseUrl</c> when set, else the request's.</summary>
    private string FeedUrl(string file) =>
        (string.IsNullOrWhiteSpace(content.Options.PublicApiBaseUrl) ? $"{Request.Scheme}://{Request.Host}{Request.PathBase}" : content.Options.PublicApiBaseUrl.TrimEnd('/')) + $"{Prefix}/{file}";

    private async Task<Dictionary<string, string>> CategoryNamesAsync(CancellationToken ct) =>
        (await content.Store.ListCategoriesAsync(ct)).ToDictionary(c => c.Category.Id, c => c.Category.Name);

    /// <summary>
    /// The links of these answers come from the request (its scheme, host and port) unless the server has a public URL to build them from: such an answer is
    /// sent <c>no-store</c> and never kept in a cache a different Host or forwarded scheme could poison (contract 22).
    /// </summary>
    private bool LinksFromRequest(bool feed) =>
        string.IsNullOrWhiteSpace(content.Options.PublicBaseUrlValue) || feed && string.IsNullOrWhiteSpace(content.Options.PublicApiBaseUrl);

    [AcceptVerbs("GET", "HEAD", Route = "feed.xml")]
    public async Task<IActionResult> Rss([FromQuery] string? language, [FromQuery] string? category, CancellationToken ct) =>
        Cached("application/rss+xml; charset=utf-8", ContentFeeds.Rss(content.Options.FeedTitle, content.Options.FeedDescription ?? content.Options.FeedTitle, SiteUrl(), FeedUrl("feed.xml"),
            await NewestAsync(language, category, 50, ct), ArticleUrl, await CategoryNamesAsync(ct)), LinksFromRequest(true));

    [AcceptVerbs("GET", "HEAD", Route = "atom.xml")]
    public async Task<IActionResult> Atom([FromQuery] string? language, [FromQuery] string? category, CancellationToken ct) =>
        Cached("application/atom+xml; charset=utf-8",
            ContentFeeds.Atom(content.Options.FeedTitle, SiteUrl(), FeedUrl("atom.xml"), await NewestAsync(language, category, 50, ct), ArticleUrl, await CategoryNamesAsync(ct)), LinksFromRequest(true));

    [AcceptVerbs("GET", "HEAD", Route = "sitemap.xml")]
    public async Task<IActionResult> Sitemap(CancellationToken ct)
    {
        var all = new List<ContentArticle>();
        for (var page = 1; all.Count < 50000; page++)
        {
            var result = await content.ListPublicArticlesAsync(new ContentArticleQuery { Sort = "-publishedAt", Size = 100, Page = page }, ct);
            all.AddRange(result.Items);
            if (result.Items.Count < 100 || all.Count >= result.Total) break;
        }
        return Cached("application/xml; charset=utf-8", ContentFeeds.Sitemap(all, ArticleUrl), LinksFromRequest(false));
    }
}
