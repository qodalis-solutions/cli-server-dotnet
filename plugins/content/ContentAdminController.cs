using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Content;

/// <summary>The body of the bulk routes.</summary>
public sealed class ContentBulkRequest
{
    public List<string>? Ids { get; set; }
    public string? Action { get; set; }
}

/// <summary>
/// The content admin API at <c>/api/v1/qd/content</c>: articles, revisions, categories, taxonomies, sources, comments to
/// moderate, settings and statistics. Errors answer <c>{ "error": "...", "field"?: "..." }</c>: 400 bad input, 403 a
/// permission the route needs (the finer ones are checked here: <c>content:publish</c>, <c>content:admin</c>,
/// <c>content:sources</c>, <c>comments:moderate</c>), 404 unknown id, 409 a taken slug or a stale revision.
/// </summary>
[ApiController]
[Route(Prefix)]
[ContentErrors]
[ContentJson]
public sealed class ContentAdminController(ContentService content) : ControllerBase
{
    public const string Prefix = "/api/v1/qd/content";

    internal static readonly string[] Sorts = ["publishedAt", "-publishedAt", "updatedAt", "-updatedAt", "title"];

    private ContentActor Actor => ContentActor.Of(HttpContext.GetQdPrincipal());

    internal static int Page(int? page) =>
        page is null ? 1 : page >= 1 ? page.Value : throw ContentException.BadRequest("page is at least 1", "page");

    /// <summary>One page of an already loaded list: <c>{ items, total }</c> (page from 1, size 1..100, else 400).</summary>
    private static object PageOf<T, R>(IReadOnlyList<T> all, int? page, int? size, Func<T, R> map)
    {
        var (p, s) = (Page(page), Size(size));
        return new { items = all.Skip((p - 1) * s).Take(s).Select(map).ToList(), total = all.Count };
    }

    internal static int Size(int? size) =>
        size is null ? 20 : size is >= 1 and <= 100 ? size.Value : throw ContentException.BadRequest("size is 1-100", "size");

    // ---------------------------------------------------------------- articles

    [HttpGet("articles")]
    public async Task<IActionResult> ListArticles([FromQuery] string? status, [FromQuery] string? kind, [FromQuery] string? language, [FromQuery] string? category,
        [FromQuery] string? tag, [FromQuery] string? source, [FromQuery] string? q, [FromQuery] int? page, [FromQuery] int? size, [FromQuery] string? sort, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(status) && !ContentStatuses.All.Contains(status)) throw ContentException.BadRequest("unknown status", "status");
        if (!string.IsNullOrEmpty(kind) && !ContentKinds.All.Contains(kind)) throw ContentException.BadRequest("unknown kind", "kind");
        if (!string.IsNullOrEmpty(sort) && !Sorts.Contains(sort)) throw ContentException.BadRequest($"sort is one of {string.Join(", ", Sorts)}", "sort");
        var query = new ContentArticleQuery
        {
            Status = status, Kind = kind, Language = language, CategoryId = category, Tag = tag, SourceId = source, Q = q,
            Terms = TaxonomyFilters(Request.Query), Sort = string.IsNullOrEmpty(sort) ? "-updatedAt" : sort, Page = Page(page), Size = Size(size),
        };
        var result = await content.ListArticlesAsync(query, Actor, ct);
        var sources = await content.SourcesOfAsync(result.Items, ct);
        return Ok(new { items = result.Items.Select(a => ContentViews.Summary(a, a.SourceId != null ? sources.GetValueOrDefault(a.SourceId) : null)), total = result.Total });
    }

    /// <summary>The <c>taxonomy.&lt;key&gt;=&lt;value&gt;</c> parameters.</summary>
    internal static Dictionary<string, string> TaxonomyFilters(IQueryCollection query) =>
        query.Where(p => p.Key.StartsWith("taxonomy.", StringComparison.OrdinalIgnoreCase) && p.Key.Length > "taxonomy.".Length && p.Value.Count > 0)
            .ToDictionary(p => p.Key["taxonomy.".Length..], p => p.Value[0]!);

    [HttpPost("articles")]
    public async Task<IActionResult> CreateArticle([FromBody] JsonElement body, CancellationToken ct)
    {
        var article = await content.CreateArticleAsync(ReadInput(body), Actor, ct);
        return Created($"{Prefix}/articles/{article.Id}", ContentViews.Article(article, null, await SourceOfAsync(article, ct)));
    }

    private static ContentArticleInput ReadInput(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw ContentException.BadRequest("the body must be a JSON object");
        try
        {
            return ContentArticleInput.FromJson(body);
        }
        catch (JsonException ex)
        {
            throw ContentException.BadRequest($"invalid article: {ex.Message}");
        }
    }

    [HttpGet("articles/{id}")]
    public async Task<IActionResult> GetArticle(string id, CancellationToken ct)
    {
        var (article, from) = await content.GetArticleAsync(id, Actor, ct);
        return Ok(ContentViews.Article(article, from, await SourceOfAsync(article, ct)));
    }

    [HttpPut("articles/{id}")]
    public async Task<IActionResult> UpdateArticle(string id, [FromBody] JsonElement body, CancellationToken ct) =>
        await ArticleResultAsync(await content.UpdateArticleAsync(id, ReadInput(body), Actor, ct), ct);

    [HttpDelete("articles/{id}")]
    public async Task<IActionResult> DeleteArticle(string id, CancellationToken ct)
    {
        await content.DeleteArticleAsync(id, Actor, ct);
        return NoContent();
    }

    [HttpPost("articles/bulk")]
    public async Task<IActionResult> BulkArticles([FromBody] ContentBulkRequest body, CancellationToken ct) =>
        Ok(new { updated = await content.BulkArticlesAsync(body.Ids ?? [], body.Action ?? "", Actor, ct) });

    [HttpGet("articles/{id}/revisions")]
    public async Task<IActionResult> Revisions(string id, [FromQuery] int? page, [FromQuery] int? size, CancellationToken ct) =>
        Ok(PageOf(await content.ListRevisionsAsync(id, Actor, ct), page, size, r => new RevisionInfoDto(r.Revision, r.CreatedAt, r.CreatedBy)));

    [HttpGet("articles/{id}/revisions/{rev:int}")]
    public async Task<IActionResult> GetRevision(string id, int rev, CancellationToken ct)
    {
        var revision = await content.GetRevisionAsync(id, rev, Actor, ct);
        return Ok(new { revision = revision.Revision, createdAt = revision.CreatedAt, createdBy = revision.CreatedBy, snapshot = JsonNode.Parse(revision.Snapshot) });
    }

    [HttpPost("articles/{id}/revisions/{rev:int}/restore")]
    public async Task<IActionResult> Restore(string id, int rev, CancellationToken ct) =>
        await ArticleResultAsync(await content.RestoreRevisionAsync(id, rev, Actor, ct), ct);

    private async Task<ContentSource?> SourceOfAsync(ContentArticle article, CancellationToken ct) =>
        article.SourceId == null ? null : await content.Store.GetSourceAsync(article.SourceId, ct);

    private async Task<IActionResult> ArticleResultAsync(ContentArticle article, CancellationToken ct) =>
        Ok(ContentViews.Article(article, null, await SourceOfAsync(article, ct)));

    // ---------------------------------------------------------------- categories, taxonomies

    [HttpGet("categories")]
    public async Task<IActionResult> Categories([FromQuery] int? page, [FromQuery] int? size, CancellationToken ct) =>
        Ok(PageOf([.. (await content.ListCategoriesAsync(Actor, ct)).OrderBy(c => c.Category.Position).ThenBy(c => c.Category.Name, StringComparer.Ordinal).ThenBy(c => c.Category.Id, StringComparer.Ordinal)], page, size, ContentViews.Category));

    [HttpPost("categories")]
    public async Task<IActionResult> CreateCategory([FromBody] JsonElement body, CancellationToken ct)
    {
        var category = await content.SaveCategoryAsync(null, body, Actor, ct);
        return Created($"{Prefix}/categories/{category.Category.Id}", ContentViews.Category(category));
    }

    [HttpPut("categories/{id}")]
    public async Task<IActionResult> UpdateCategory(string id, [FromBody] JsonElement body, CancellationToken ct) =>
        Ok(ContentViews.Category(await content.SaveCategoryAsync(id, body, Actor, ct)));

    [HttpDelete("categories/{id}")]
    public async Task<IActionResult> DeleteCategory(string id, CancellationToken ct)
    {
        await content.DeleteCategoryAsync(id, Actor, ct);
        return NoContent();
    }

    /// <summary>A case-insensitive <c>q</c> filter ordered prefix matches first, then the others, each by name (ordinal).</summary>
    private static List<T> Searched<T>(IEnumerable<T> all, string? q, Func<T, string> name)
    {
        q = q?.Trim();
        if (string.IsNullOrEmpty(q)) return [.. all.OrderBy(name, StringComparer.Ordinal)];
        return [.. all.Where(x => name(x).Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => name(x).StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(name, StringComparer.Ordinal)];
    }

    [HttpGet("taxonomies")]
    public async Task<IActionResult> Taxonomies([FromQuery] int? page, [FromQuery] int? size, [FromQuery] string? q, CancellationToken ct) =>
        Ok(PageOf(Searched(await content.ListTaxonomiesAsync(Actor, ct), q, t => t.Key), page, size,
            t => new { key = t.Key, valueCount = t.Values.Count, values = t.Values.OrderBy(v => v.Value, StringComparer.Ordinal).Take(100).Select(v => new { value = v.Value, count = v.Count }) }));

    /// <summary>The values of one taxonomy, paged (a taxonomy can have thousands); <c>q</c> filters them, prefix matches first.</summary>
    [HttpGet("taxonomies/{key}/values")]
    public async Task<IActionResult> TaxonomyValues(string key, [FromQuery] int? page, [FromQuery] int? size, [FromQuery] string? q, CancellationToken ct)
    {
        var taxonomy = (await content.ListTaxonomiesAsync(Actor, ct)).FirstOrDefault(t => t.Key == key) ?? throw ContentException.NotFound("taxonomy not found");
        var (p, s) = (Page(page), Size(size));
        var values = Searched(taxonomy.Values, q, v => v.Value);
        return Ok(new { key = taxonomy.Key, items = values.Skip((p - 1) * s).Take(s).Select(v => new { value = v.Value, count = v.Count }).ToList(), total = values.Count });
    }

    // ---------------------------------------------------------------- sources

    [HttpGet("sources")]
    public async Task<IActionResult> Sources([FromQuery] int? page, [FromQuery] int? size, CancellationToken ct) =>
        Ok(PageOf([.. (await content.ListSourcesAsync(Actor, ct)).OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal)], page, size, ContentViews.Source));

    [HttpPost("sources")]
    public async Task<IActionResult> CreateSource([FromBody] JsonElement body, CancellationToken ct)
    {
        var source = await content.SaveSourceAsync(null, body, Actor, ct);
        return Created($"{Prefix}/sources/{source.Id}", ContentViews.Source(source));
    }

    [HttpGet("sources/{id}")]
    public async Task<IActionResult> GetSource(string id, CancellationToken ct) =>
        Ok(ContentViews.Source(await content.GetSourceAsync(id, Actor, ct)));

    [HttpPut("sources/{id}")]
    public async Task<IActionResult> UpdateSource(string id, [FromBody] JsonElement body, CancellationToken ct) =>
        Ok(ContentViews.Source(await content.SaveSourceAsync(id, body, Actor, ct)));

    [HttpDelete("sources/{id}")]
    public async Task<IActionResult> DeleteSource(string id, CancellationToken ct)
    {
        await content.DeleteSourceAsync(id, Actor, ct);
        return NoContent();
    }

    [HttpPost("sources/{id}/fetch")]
    public async Task<IActionResult> Fetch(string id, CancellationToken ct) => Ok(await content.FetchSourceAsync(id, Actor, ct));

    // ---------------------------------------------------------------- comments, settings, statistics

    [HttpGet("comments")]
    public async Task<IActionResult> Comments([FromQuery] string? status, [FromQuery] string? articleId, [FromQuery] string? sort, [FromQuery] int? page, [FromQuery] int? size, CancellationToken ct)
    {
        var (items, total) = await content.ListCommentsAsync(new ContentCommentQuery { Status = status, ArticleId = articleId, Sort = string.IsNullOrEmpty(sort) ? "newest" : sort, Page = Page(page), Size = Size(size) }, Actor, ct);
        return Ok(new { items, total });
    }

    [HttpPost("comments/bulk")]
    public async Task<IActionResult> BulkComments([FromBody] ContentBulkRequest body, CancellationToken ct) =>
        Ok(new { updated = await content.ModerateCommentsAsync(body.Ids ?? [], body.Action ?? "", Actor, ct) });

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct) => Ok(await content.GetSettingsAsync(Actor, ct));

    [HttpPut("settings")]
    public async Task<IActionResult> PutSettings([FromBody] JsonElement body, CancellationToken ct) =>
        Ok(await content.UpdateSettingsAsync(body, Actor, ct));

    [HttpGet("stats")]
    public async Task<IActionResult> Stats(CancellationToken ct) => Ok(await content.StatsAsync(Actor, ct));
}
