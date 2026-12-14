using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Plugin.Content;
using Qodalis.Cli.Plugin.Jobs;
using static Qodalis.Cli.Tests.ContentTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The content plugin's articles over the admin and public APIs: slugs and redirects, scheduling, revisions, categories,
/// taxonomies, bulk actions and the audit log. Every test runs on the in-memory store and on EF Core over SQLite.
/// </summary>
public abstract partial class ContentTests(bool sqlite)
{
    protected Task<ContentTestHost> StartAsync(Action<ContentOptions>? options = null, Action<Qodalis.Cli.Extensions.CliBuilder>? cli = null, bool jobs = false) =>
        ContentTestHost.StartAsync(sqlite, options, cli, jobs);

    protected static List<string> Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToList();

    // ---------------------------------------------------------------- slugs

    [Fact]
    public async Task Slug_IsMadeFromTheTitle_AsciiFoldedAndSuffixedOnCollision()
    {
        await using var h = await StartAsync();
        var first = await h.CreateAsync(new { title = "Țara în ăă Köln: Größe!" });
        Assert.Equal("tara-in-aa-koln-grosse", Str(first, "slug"));
        Assert.Equal("tara-in-aa-koln-grosse-2", Str(await h.CreateAsync(new { title = "Țara în ăă Köln: Größe!" }), "slug"));
        Assert.Equal("tara-in-aa-koln-grosse-3", Str(await h.CreateAsync(new { title = "Țara în ăă Köln: Größe!" }), "slug"));
        Assert.Equal("article", Str(await h.CreateAsync(new { title = "!!!" }), "slug"));
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/articles/tara-in-aa-koln-grosse-2")).Status);
    }

    [Fact]
    public async Task Slug_GivenExplicitly_IsValidatedAndUnique()
    {
        await using var h = await StartAsync();
        var (bad, body) = await h.PostAsync($"{Admin}/articles", new { title = "A", slug = "My Slug" });
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Equal("slug", Str(body, "field"));
        await h.CreateAsync(new { title = "A", slug = "taken-slug" });
        var (conflict, taken) = await h.PostAsync($"{Admin}/articles", new { title = "B", slug = "taken-slug" });
        Assert.Equal(HttpStatusCode.Conflict, conflict);
        Assert.Equal("slug", Str(taken, "field"));
        var (_, missingTitle) = await h.PostAsync($"{Admin}/articles", new { slug = "x" });
        Assert.Equal("title", Str(missingTitle, "field"));
    }

    [Fact]
    public async Task ChangingTheSlug_KeepsTheOldOne_ForARedirect()
    {
        await using var h = await StartAsync();
        var article = await h.PublishedAsync("Hello World");
        Assert.Equal("hello-world", Str(article, "slug"));
        var (status, updated) = await h.PutAsync($"{Admin}/articles/{Str(article, "id")}", new { slug = "hello-universe", revision = 1 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["hello-world"], Strings(updated.GetProperty("oldSlugs")));

        var old = await h.SendAsync(HttpMethod.Get, $"{Public}/articles/hello-world");
        Assert.Equal(HttpStatusCode.MovedPermanently, old.StatusCode);
        Assert.Equal($"{Public}/articles/hello-universe", old.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Public}/articles/hello-universe")).Status);

        var (_, admin) = await h.GetAsync($"{Admin}/articles/hello-world");
        Assert.Equal("hello-world", Str(admin, "redirectedFrom"));
        Assert.Equal("hello-universe", Str(admin, "slug"));

        // another article cannot take an old slug; the article can take it back
        var (conflict, _) = await h.PostAsync($"{Admin}/articles", new { title = "x", slug = "hello-world" });
        Assert.Equal(HttpStatusCode.Conflict, conflict);
        var (_, back) = await h.PutAsync($"{Admin}/articles/{Str(article, "id")}", new { slug = "hello-world" });
        Assert.Equal("hello-world", Str(back, "slug"));
        Assert.Equal(["hello-universe"], Strings(back.GetProperty("oldSlugs")));
    }

    // ---------------------------------------------------------------- statuses and scheduling

    [Fact]
    public async Task Scheduled_NeedsPublishAt_AndTheJobPublishesWhatIsDue()
    {
        await using var h = await StartAsync();
        var (status, body) = await h.PostAsync($"{Admin}/articles", new { title = "Later", status = "scheduled" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("publishAt", Str(body, "field"));

        var at = h.Time.GetUtcNow().AddHours(1);
        var article = await h.CreateAsync(new { title = "Later", status = "scheduled", publishAt = at });
        Assert.Equal("scheduled", Str(article, "status"));
        Assert.Equal(JsonValueKind.Null, article.GetProperty("publishedAt").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Public}/articles/later")).Status);

        Assert.Equal(0, await h.Content.PublishDueAsync());
        h.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await h.Content.PublishDueAsync());
        Assert.Equal(0, await h.Content.PublishDueAsync());

        var (_, published) = await h.GetAsync($"{Admin}/articles/{Str(article, "id")}");
        Assert.Equal("published", Str(published, "status"));
        Assert.Equal(at, published.GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal(3, published.GetProperty("revision").GetInt32() + 1);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Public}/articles/later")).Status);
    }

    [Fact]
    public async Task PublishedWithoutADate_GetsNow_AndAFuturePublishedAtIsNotPublicYet()
    {
        await using var h = await StartAsync();
        var article = await h.PublishedAsync("Now");
        Assert.Equal(Start, article.GetProperty("publishedAt").GetDateTimeOffset());
        var (_, list) = await h.GetAsync($"{Public}/articles");
        Assert.Equal(1, list.GetProperty("total").GetInt32());

        // hidden and drafts are never public
        await h.CreateAsync(new { title = "Draft" });
        var hidden = await h.PublishedAsync("Hidden");
        await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { Str(hidden, "id") }, action = "hide" });
        var (_, again) = await h.GetAsync($"{Public}/articles");
        Assert.Equal(1, again.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Public}/articles/hidden")).Status);
    }

    [Fact]
    public async Task TheScheduledJob_IsRegisteredWithTheJobsPlugin_AndPublishes()
    {
        await using var h = await StartAsync(jobs: true);
        var (_, jobs) = await h.GetAsync("/api/v1/qcli/jobs");
        var job = jobs.EnumerateArray().Single(j => Str(j, "id") == "content-publish-scheduled");
        Assert.Equal("content", Str(job, "group"));
        Assert.Equal(60_000, job.GetProperty("interval").GetInt64());

        var article = await h.CreateAsync(new { title = "Soon", status = "scheduled", publishAt = h.Time.GetUtcNow().AddMinutes(5) });
        h.Time.Advance(TimeSpan.FromMinutes(6));
        var (status, _) = await h.PostAsync("/api/v1/qcli/jobs/content-publish-scheduled/trigger");
        Assert.Equal(HttpStatusCode.OK, status);
        await h.Host.Services.GetRequiredService<CliJobScheduler>().WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var (_, published) = await h.GetAsync($"{Admin}/articles/{Str(article, "id")}");
        Assert.Equal("published", Str(published, "status"));
    }

    [Fact]
    public async Task EditingAPublishedArticle_NeedsNoPublishPermission_ButPublishingDoes()
    {
        await using var h = await StartAsync();
        var writer = "w;content:read,content:write";
        var (status, body) = await h.PostAsync($"{Admin}/articles", new { title = "A", status = "published" }, writer);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("content:publish", Str(body, "error"));
        var draft = await h.CreateAsync(new { title = "A" }, writer);
        var (publish, _) = await h.PutAsync($"{Admin}/articles/{Str(draft, "id")}", new { status = "scheduled", publishAt = Start.AddDays(1) }, writer);
        Assert.Equal(HttpStatusCode.Forbidden, publish);

        var article = await h.CreateAsync(new { title = "B", status = "published" }, "p;content:read,content:write,content:publish");
        var (edit, edited) = await h.PutAsync($"{Admin}/articles/{Str(article, "id")}", new { title = "B2", status = "published" }, writer);
        Assert.Equal(HttpStatusCode.OK, edit);
        Assert.Equal("B2", Str(edited, "title"));
    }

    [Fact]
    public async Task LinksNeedASourceUrl_ThatIsUnique_AndHaveNoBody()
    {
        await using var h = await StartAsync();
        var (status, body) = await h.PostAsync($"{Admin}/articles", new { title = "L", kind = "link" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("sourceUrl", Str(body, "field"));
        var link = await h.CreateAsync(new { title = "L", kind = "link", sourceUrl = "https://news.example.com/a", body = "ignored" });
        Assert.Equal(JsonValueKind.Null, link.GetProperty("body").ValueKind);
        var (conflict, _) = await h.PostAsync($"{Admin}/articles", new { title = "L2", kind = "link", sourceUrl = "https://news.example.com/a" });
        Assert.Equal(HttpStatusCode.Conflict, conflict);
        var article = await h.CreateAsync(new { title = "Plain", sourceUrl = "https://news.example.com/a" });
        Assert.Equal(JsonValueKind.Null, article.GetProperty("sourceUrl").ValueKind);
        var (_, ftp) = await h.PostAsync($"{Admin}/articles", new { title = "F", kind = "link", sourceUrl = "ftp://x/y" });
        Assert.Equal("sourceUrl", Str(ftp, "field"));
    }

    // ---------------------------------------------------------------- revisions

    [Fact]
    public async Task EveryUpdateIsARevision_AStaleOneConflicts_AndARestoreIsANewRevision()
    {
        await using var h = await StartAsync();
        var article = await h.CreateAsync(new { title = "One", body = "first", tags = new[] { "A", " b " } });
        var id = Str(article, "id");
        Assert.Equal(1, article.GetProperty("revision").GetInt32());
        Assert.Equal(["a", "b"], Strings(article.GetProperty("tags")).Order(StringComparer.Ordinal).ToList());

        var (_, two) = await h.PutAsync($"{Admin}/articles/{id}", new { title = "Two", body = "second", revision = 1 });
        Assert.Equal(2, two.GetProperty("revision").GetInt32());
        var (stale, conflict) = await h.PutAsync($"{Admin}/articles/{id}", new { title = "Stale", revision = 1 });
        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal("revision", Str(conflict, "field"));
        var (_, three) = await h.PutAsync($"{Admin}/articles/{id}", new { body = "third", revision = 2 });
        Assert.Equal(3, three.GetProperty("revision").GetInt32());
        Assert.Equal("Two", Str(three, "title"));

        var (_, revisions) = await h.GetAsync($"{Admin}/articles/{id}/revisions");
        Assert.Equal([3, 2, 1], revisions.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("revision").GetInt32()).ToList());
        var (_, one) = await h.GetAsync($"{Admin}/articles/{id}/revisions/1");
        Assert.Equal(1, one.GetProperty("revision").GetInt32());
        Assert.Equal("One", Str(one.GetProperty("snapshot"), "title"));
        Assert.Equal("first", Str(one.GetProperty("snapshot"), "body"));
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/articles/{id}/revisions/9")).Status);

        var (restored, back) = await h.PostAsync($"{Admin}/articles/{id}/revisions/1/restore");
        Assert.Equal(HttpStatusCode.OK, restored);
        Assert.Equal("One", Str(back, "title"));
        Assert.Equal("first", Str(back, "body"));
        Assert.Equal(4, back.GetProperty("revision").GetInt32());
        var (_, after) = await h.GetAsync($"{Admin}/articles/{id}/revisions");
        Assert.Equal(4, after.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task OnlyTheNewestRevisionsAreKept()
    {
        await using var h = await StartAsync(o => o.KeepRevisions = 3);
        var article = await h.CreateAsync(new { title = "v1" });
        var id = Str(article, "id");
        for (var i = 2; i <= 6; i++) await h.PutAsync($"{Admin}/articles/{id}", new { title = $"v{i}" });
        var (_, revisions) = await h.GetAsync($"{Admin}/articles/{id}/revisions");
        Assert.Equal([6, 5, 4], revisions.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("revision").GetInt32()).ToList());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/articles/{id}/revisions/1")).Status);
    }

    // ---------------------------------------------------------------- categories, tags, taxonomies, filters

    [Fact]
    public async Task Categories_FormATree_AndArticlesFilterByThem()
    {
        await using var h = await StartAsync();
        var (created, parent) = await h.PostAsync($"{Admin}/categories", new { name = "Économie" });
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("economie", Str(parent, "slug"));
        var (_, child) = await h.PostAsync($"{Admin}/categories", new { name = "Banks", parentId = Str(parent, "id"), position = 2 });
        Assert.Equal(Str(parent, "id"), Str(child, "parentId"));
        var (cycle, _) = await h.PutAsync($"{Admin}/categories/{Str(parent, "id")}", new { parentId = Str(child, "id") });
        Assert.Equal(HttpStatusCode.BadRequest, cycle);
        var (conflict, _) = await h.PostAsync($"{Admin}/categories", new { name = "Other", slug = "banks" });
        Assert.Equal(HttpStatusCode.Conflict, conflict);

        var a = await h.CreateAsync(new { title = "A", categories = new[] { Str(child, "id") } });
        await h.CreateAsync(new { title = "B" });
        var (bad, _) = await h.PostAsync($"{Admin}/articles", new { title = "C", categories = new[] { "nope" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad);

        var (_, byId) = await h.GetAsync($"{Admin}/articles?category={Str(child, "id")}");
        Assert.Equal(["A"], byId.GetProperty("items").EnumerateArray().Select(i => Str(i, "title")).ToList());
        var (_, bySlug) = await h.GetAsync($"{Admin}/articles?category=banks");
        Assert.Equal(1, bySlug.GetProperty("total").GetInt32());
        var (_, list) = await h.GetAsync($"{Admin}/categories");
        var banks = list.GetProperty("items").EnumerateArray().Single(c => Str(c, "slug") == "banks");
        Assert.Equal(1, banks.GetProperty("articleCount").GetInt32());

        // deleting a category moves its children up and unlinks the articles
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/categories/{Str(child, "id")}")).StatusCode);
        var (_, after) = await h.GetAsync($"{Admin}/articles/{Str(a, "id")}");
        Assert.Empty(after.GetProperty("categories").EnumerateArray());
    }

    [Fact]
    public async Task TagsAndTerms_AreNormalized_ListedAsTaxonomies_AndFilterable()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Euro", new { tags = new[] { "Rates", "rates", " ECB " }, terms = new Dictionary<string, string[]> { ["currencies"] = ["EUR", "EUR"], ["countries"] = ["MD"] } });
        await h.PublishedAsync("Dollar", new { tags = new[] { "rates" }, terms = new Dictionary<string, string[]> { ["currencies"] = ["USD", "EUR"] } });
        var (_, euro) = await h.GetAsync($"{Admin}/articles/euro");
        Assert.Equal(["ecb", "rates"], Strings(euro.GetProperty("tags")).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(["EUR"], Strings(euro.GetProperty("terms").GetProperty("currencies")));

        var (_, taxonomies) = await h.GetAsync($"{Admin}/taxonomies");
        var currencies = taxonomies.GetProperty("items").EnumerateArray().Single(t => Str(t, "key") == "currencies");
        Assert.Equal([("EUR", 2), ("USD", 1)], currencies.GetProperty("values").EnumerateArray().Select(v => (Str(v, "value"), v.GetProperty("count").GetInt32())).ToList());

        Assert.Equal(2, (await h.GetAsync($"{Admin}/articles?tag=RATES")).Body.GetProperty("total").GetInt32());
        Assert.Equal(1, (await h.GetAsync($"{Admin}/articles?tag=ecb")).Body.GetProperty("total").GetInt32());
        Assert.Equal(["Dollar"], (await h.GetAsync($"{Admin}/articles?taxonomy.currencies=USD")).Body.GetProperty("items").EnumerateArray().Select(i => Str(i, "title")).ToList());
        Assert.Equal(2, (await h.GetAsync($"{Public}/articles?taxonomy.currencies=EUR")).Body.GetProperty("total").GetInt32());
        Assert.Equal(1, (await h.GetAsync($"{Public}/articles?taxonomy.currencies=EUR&taxonomy.countries=MD")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheListFilters_SortAndPage()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Banana", new { language = "en", excerpt = "yellow fruit" });
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.PublishedAsync("Apple", new { language = "ro", body = "Contains the word Zebra inside" });
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.CreateAsync(new { title = "Cherry", language = "en" });
        Titles(await h.GetAsync($"{Admin}/articles?sort=title"), "Apple", "Banana", "Cherry");
        Titles(await h.GetAsync($"{Admin}/articles?sort=-title"), "Cherry", "Banana", "Apple");
        Titles(await h.GetAsync($"{Admin}/articles?sort=-publishedAt&status=published"), "Apple", "Banana");
        Titles(await h.GetAsync($"{Admin}/articles?language=EN&sort=title"), "Banana", "Cherry");
        Titles(await h.GetAsync($"{Admin}/articles?status=draft"), "Cherry");
        Titles(await h.GetAsync($"{Admin}/articles?q=ZEBRA"), "Apple");
        Titles(await h.GetAsync($"{Admin}/articles?q=yellow"), "Banana");
        Titles(await h.GetAsync($"{Admin}/articles?sort=title&page=2&size=2"), "Cherry");
        Assert.Equal(3, (await h.GetAsync($"{Admin}/articles?sort=title&page=2&size=2")).Body.GetProperty("total").GetInt32());
        Assert.Equal("sort", Str((await h.GetAsync($"{Admin}/articles?sort=bogus")).Body, "field"));
        Titles(await h.GetAsync($"{Public}/articles?from={Uri.EscapeDataString(Start.AddMinutes(30).ToString("o"))}"), "Apple");
        Titles(await h.GetAsync($"{Public}/articles?to={Uri.EscapeDataString(Start.AddMinutes(30).ToString("o"))}"), "Banana");
        Titles(await h.GetAsync($"{Public}/articles?q=apple&language=ro"), "Apple");
    }

    private static void Titles((HttpStatusCode Status, JsonElement Body) response, params string[] expected)
    {
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Equal(expected, response.Body.GetProperty("items").EnumerateArray().Select(i => Str(i, "title")).ToList());
    }

    // ---------------------------------------------------------------- bulk, delete, audit, stats

    [Fact]
    public async Task BulkActions_ChangeTheStatus_AndDeleteRemovesTheRows()
    {
        await using var h = await StartAsync();
        var a = Str(await h.CreateAsync(new { title = "A" }), "id");
        var b = Str(await h.CreateAsync(new { title = "B" }), "id");
        var (_, published) = await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { a, b, "missing" }, action = "publish" });
        Assert.Equal(2, published.GetProperty("updated").GetInt32());
        Assert.Equal(2, (await h.GetAsync($"{Public}/articles")).Body.GetProperty("total").GetInt32());
        Assert.Equal(0, (await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { a }, action = "publish" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(1, (await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { a }, action = "archive" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal("archived", Str((await h.GetAsync($"{Admin}/articles/{a}")).Body, "status"));
        Assert.Equal("action", Str((await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { a }, action = "explode" })).Body, "field"));

        Assert.Equal(1, (await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { a }, action = "delete" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/articles/{a}")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{b}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{b}")).StatusCode);
        Assert.Equal(0, (await h.GetAsync($"{Admin}/articles")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task EveryChange_IsAudited()
    {
        await using var h = await StartAsync();
        var admin = $"root;{All}";
        var article = await h.CreateAsync(new { title = "Audited" }, admin);
        var id = Str(article, "id");
        await h.PutAsync($"{Admin}/articles/{id}", new { excerpt = "e" }, admin);
        await h.PutAsync($"{Admin}/articles/{id}", new { status = "published" }, admin);
        await h.PutAsync($"{Admin}/articles/{id}", new { status = "hidden" }, admin);
        await h.PostAsync($"{Admin}/articles/{id}/revisions/1/restore", null, admin);
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{id}", user: admin);
        await h.PostAsync($"{Admin}/sources", new { id = "s", name = "S", feedUrl = RssUrl }, admin);
        await h.PostAsync($"{Admin}/sources/s/fetch", null, admin);
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/sources/s", user: admin);
        await h.PutAsync($"{Admin}/settings", new { maxLinks = 5 }, admin);

        var entries = await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync();
        var events = entries.Select(e => e.Event).ToList();
        foreach (var expected in new[]
                 {
                     "content.article.create", "content.article.update", "content.article.publish", "content.article.hide", "content.article.restore",
                     "content.article.delete", "content.source.create", "content.source.fetch", "content.source.delete", "content.settings.update",
                 })
            Assert.Contains(expected, events);
        var created = entries.First(e => e.Event == "content.article.create");
        Assert.Equal("root", created.Actor);
        Assert.Equal($"article:{id}", created.Target);
    }

    [Fact]
    public async Task Stats_CountTheArticlesPerStatus()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("A");
        await h.CreateAsync(new { title = "B" });
        var (_, stats) = await h.GetAsync($"{Admin}/stats");
        Assert.Equal(1, stats.GetProperty("articles").GetProperty("published").GetInt32());
        Assert.Equal(1, stats.GetProperty("articles").GetProperty("draft").GetInt32());
        Assert.Equal(0, stats.GetProperty("articles").GetProperty("hidden").GetInt32());
        Assert.Equal(0, stats.GetProperty("pendingComments").GetInt32());
        Assert.Equal(0, stats.GetProperty("sources").GetInt32());
        Assert.Equal(JsonValueKind.Null, stats.GetProperty("lastImport").ValueKind);
    }
}

public sealed class ContentInMemoryTests() : ContentTests(false);

public sealed class ContentSqliteTests() : ContentTests(true);
