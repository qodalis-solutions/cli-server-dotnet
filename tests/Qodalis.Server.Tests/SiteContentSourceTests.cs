using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>The <c>content</c> data source of the content plugin, used by a site through the site plugin: published articles only, by slug, with category names, and refreshed when the content changes.</summary>
public abstract class SiteContentSourceTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private ContentService Content => H.Host.Services.GetRequiredService<ContentService>();

    private async Task<string> StartWithContent()
    {
        await Start(null, c => c.AddContent(o => o.PublicBaseUrl("https://example.com/blog")));
        var site = await A.Site();
        await A.Put($"/sites/{Id(site)}", new { dataCollections = new[] { "content/articles" } });
        return Id(site);
    }

    private Task<ContentArticle> Article(string title, string status = "published", string? slug = null, List<string>? categories = null) =>
        Content.CreateArticleAsync(new ContentArticleInput
        {
            Title = title, Slug = slug, Body = $"Body of {title}", Excerpt = $"About {title}", Status = status, Authors = ["Ann"], Tags = ["t1"], Categories = categories, Language = "en",
            Present = new(["title", "slug", "body", "excerpt", "status", "authors", "tags", "categories", "language"], StringComparer.OrdinalIgnoreCase),
        }, ContentActor.System());

    private async Task<SiteRecord> SiteOf(string id) => (await H.Service.Store.GetSiteAsync(id))!;

    [Fact]
    public async Task The_source_is_shared_as_a_service_with_one_collection_and_eleven_fields()
    {
        var siteId = await StartWithContent();
        Assert.Contains(SiteDataConstants.SourceService("content"), H.Host.Services.GetRequiredService<Qodalis.Server.Plugins.QdPluginServices>().Names);
        var collections = await A.Get($"/sites/{siteId}/data/collections");
        var articles = Assert.Single(collections.Items, c => c!["source"]!.GetValue<string>() == "content")!;
        articles.AssertHolds("""{ "id": "content/articles", "collection": "articles", "label": "Articles", "keyField": "slug", "allowed": true }""");
        Assert.Equal(["title", "slug", "excerpt", "body", "coverUrl", "publishedAt", "authors", "categories", "tags", "language", "sourceUrl"],
            articles["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()));
        Assert.Equal(["text", "text", "longtext", "markdown", "image", "date", "list", "list", "list", "text", "url"],
            articles["fields"]!.AsArray().Select(f => f!["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Rows_are_the_published_articles_newest_first_and_never_a_draft()
    {
        var siteId = await StartWithContent();
        await Article("Draft one", "draft");
        await Article("First", slug: "first");
        H.Time.Advance(TimeSpan.FromHours(1));
        await Article("Second", slug: "second");
        var site = await SiteOf(siteId);
        var (rows, _) = await H.Service.Data.RowsAsync(site, "content/articles");
        Assert.Equal(["second", "first"], rows.Select(r => (string?)r["slug"]));
        Assert.Equal("Second", rows[0]["title"]);
        Assert.Equal(["Ann"], Assert.IsAssignableFrom<IEnumerable<object?>>(rows[0]["authors"]).Select(a => (string?)a));
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", (string)rows[0]["publishedAt"]!);
        var sample = await A.Post($"/sites/{siteId}/data/rows", new { collection = "content/articles" });
        Assert.Equal(["second", "first"], sample["rows"].AsArray().Select(r => r!["slug"]!.GetValue<string>()));
    }

    [Fact]
    public async Task One_article_by_slug_and_nothing_for_a_draft_an_old_slug_or_an_unknown_one()
    {
        var siteId = await StartWithContent();
        var published = await Article("Moving", slug: "moving");
        await Article("Hidden", "draft", "hidden");
        var site = await SiteOf(siteId);
        Assert.Equal("Moving", (await H.Service.Data.RowAsync(site, "content/articles", "moving"))!["title"]);
        Assert.Null(await H.Service.Data.RowAsync(site, "content/articles", "hidden"));
        Assert.Null(await H.Service.Data.RowAsync(site, "content/articles", "nope"));
        await Content.UpdateArticleAsync(published.Id, new ContentArticleInput { Slug = "moved", Present = new(["slug"], StringComparer.OrdinalIgnoreCase) }, ContentActor.System());
        H.Service.Data.Invalidate("content", "articles");
        Assert.Equal("Moving", (await H.Service.Data.RowAsync(site, "content/articles", "moved"))!["title"]);
        // the old address is a redirect of the content plugin, not a row
        Assert.Null(await H.Service.Data.RowAsync(site, "content/articles", "moving"));
    }

    [Fact]
    public async Task Categories_are_names_not_ids()
    {
        var siteId = await StartWithContent();
        var category = await Content.SaveCategoryAsync(null, System.Text.Json.JsonDocument.Parse("""{ "name": "Releases" }""").RootElement, ContentActor.System());
        await Article("Categorised", slug: "cat", categories: [category.Category.Id]);
        var row = (await H.Service.Data.RowAsync(await SiteOf(siteId), "content/articles", "cat"))!;
        Assert.Equal(["Releases"], Assert.IsAssignableFrom<IEnumerable<object?>>(row["categories"]).Select(c => (string?)c));
    }

    [Fact]
    public async Task A_change_of_the_content_publishes_data_changed_and_drops_the_kept_rows()
    {
        var siteId = await StartWithContent();
        var seen = new List<IReadOnlyDictionary<string, object?>>();
        using var _ = H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(SiteDataConstants.DataChangedEvent, (e, _) =>
        {
            lock (seen) seen.Add(e.Data);
            return Task.CompletedTask;
        });
        var site = await SiteOf(siteId);
        Assert.Empty((await H.Service.Data.RowsAsync(site, "content/articles")).Rows);
        await Article("Fresh", slug: "fresh");
        await Task.Delay(200);
        lock (seen) Assert.Contains(seen, d => (string?)d["source"] == "content" && (string?)d["collection"] == "articles");
        Assert.Equal(["fresh"], (await H.Service.Data.RowsAsync(site, "content/articles")).Rows.Select(r => (string?)r["slug"]));
    }
}

public sealed class SiteContentSourceMemoryTests() : SiteContentSourceTests(SiteStoreKind.Memory);

public sealed class SiteContentSourceSqliteTests() : SiteContentSourceTests(SiteStoreKind.Sqlite);
