using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// The data source <c>content</c> for the site plugin, shared as the service <c>site.sources:content</c>: one collection, <c>articles</c>, the published articles newest first
/// (key <c>slug</c>). Only articles a visitor may read are served (drafts, scheduled and hidden ones never), and the category column holds the category names, not ids.
/// </summary>
public sealed class ContentSiteSource : ISiteDataSourceLookup
{
    private static readonly SiteCollectionField[] Fields =
    [
        new("title", "Title", SiteFieldType.Text), new("slug", "Slug", SiteFieldType.Text), new("excerpt", "Excerpt", SiteFieldType.LongText), new("body", "Body", SiteFieldType.Markdown),
        new("coverUrl", "Cover image", SiteFieldType.Image), new("publishedAt", "Published", SiteFieldType.Date), new("authors", "Authors", SiteFieldType.List),
        new("categories", "Categories", SiteFieldType.List), new("tags", "Tags", SiteFieldType.List), new("language", "Language", SiteFieldType.Text), new("sourceUrl", "Source address", SiteFieldType.Url),
    ];

    private Func<ContentService>? _service;

    /// <summary>The source id.</summary>
    public const string SourceId = "content";

    /// <summary>The collection of the published articles.</summary>
    public const string Articles = "articles";

    public string Id => SourceId;

    public string Label => "Content";

    /// <summary>Gives the source the content service (resolved when first needed: the service is built after the plugin registers).</summary>
    internal void Bind(Func<ContentService> service) => _service = service;

    private ContentService Service => _service?.Invoke() ?? throw new InvalidOperationException("the content plugin has not started");

    public Task<IReadOnlyList<SiteCollection>> CollectionsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SiteCollection>>([new SiteCollection(Articles, "Articles", "slug", Fields)]);

    public async Task<IReadOnlyList<SiteRow>> RowsAsync(string collection, int limit, CancellationToken ct = default)
    {
        if (collection != Articles) return [];
        var content = Service;
        var rows = new List<SiteRow>();
        var names = await CategoryNamesAsync(content, ct);
        var want = Math.Max(1, limit);
        for (var page = 1; rows.Count < want; page++)
        {
            var result = await content.ListPublicArticlesAsync(new ContentArticleQuery { Sort = "-publishedAt", Size = 100, Page = page }, ct);
            rows.AddRange(result.Items.Select(a => Row(a, names)));
            if (result.Items.Count < 100 || page * 100 >= result.Total) break;
        }
        return rows.Take(want).ToList();
    }

    public async Task<SiteRow?> GetAsync(string collection, string key, CancellationToken ct = default)
    {
        if (collection != Articles) return null;
        try
        {
            var content = Service;
            var (article, redirectTo) = await content.GetPublicArticleAsync(key, ct);
            // An old slug is not the article: it answers no row (404). The site serves a redirect from its own list first; nothing creates one automatically
            if (article == null || redirectTo != null) return null;
            return Row(article, await CategoryNamesAsync(content, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, string>> CategoryNamesAsync(ContentService content, CancellationToken ct) =>
        (await content.Store.ListCategoriesAsync(ct)).ToDictionary(c => c.Category.Id, c => c.Category.Name);

    private static SiteRow Row(ContentArticle a, Dictionary<string, string> names) => new()
    {
        ["title"] = a.Title, ["slug"] = a.Slug, ["excerpt"] = a.Excerpt, ["body"] = a.Body, ["coverUrl"] = a.CoverUrl,
        ["publishedAt"] = a.PublishedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        ["authors"] = a.Authors.ToList(), ["categories"] = a.Categories.Select(id => names.GetValueOrDefault(id)).Where(n => n != null).Select(n => n!).ToList(),
        ["tags"] = a.Tags.ToList(), ["language"] = a.Language, ["sourceUrl"] = a.SourceUrl,
    };
}

/// <summary>Binds the shared source to the content service once the server has built its services.</summary>
internal sealed class ContentSiteSourceBinder(ContentSiteSource source, IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        source.Bind(() => services.GetRequiredService<ContentService>());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
