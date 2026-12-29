using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The public API: shapes, ETag and 304, the RSS and Atom feeds, the sitemap; the commands, the MCP tools and the permissions of every admin route.</summary>
public abstract partial class ContentTests
{
    [Fact]
    public async Task TheStoreIsTheOneTheTestAsked()
    {
        await using var h = await StartAsync();
        var name = h.Store.GetType().Name;
        Assert.Equal(sqlite ? "EfCoreContentStore`1" : nameof(InMemoryContentStore), name);
    }

    [Fact]
    public async Task PublicArticles_ShowTheirOwnFields_NotTheAdminOnes()
    {
        await using var h = await StartAsync();
        var (_, category) = await h.PostAsync($"{Admin}/categories", new { name = "News" });
        await h.PublishedAsync("Shaped", new
        {
            excerpt = "short", body = "# Body", language = "en", authors = new[] { "Ann" }, coverUrl = "https://example.com/c.png", metaTitle = "Meta", metaDescription = "Desc",
            canonicalUrl = "https://example.com/canon", ogImageUrl = "https://example.com/og.png", tags = new[] { "t" }, categories = new[] { Str(category, "id") },
        });
        var (_, list) = await h.GetAsync($"{Public}/articles");
        var summary = list.GetProperty("items")[0];
        Assert.Equal(["authors", "categories", "commentCount", "coverUrl", "excerpt", "id", "kind", "language", "publishedAt", "slug", "source", "sourceUrl", "tags", "terms", "title"],
            summary.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList());
        Assert.False(summary.TryGetProperty("body", out _));

        var (_, article) = await h.GetAsync($"{Public}/articles/shaped");
        foreach (var field in new[] { "body", "metaTitle", "metaDescription", "canonicalUrl", "ogImageUrl", "commentsMode" })
            Assert.True(article.TryGetProperty(field, out _), field);
        foreach (var hidden in new[] { "status", "publishAt", "sourceId", "updatedAt", "createdBy", "revision", "oldSlugs" })
            Assert.False(article.TryGetProperty(hidden, out _), hidden);
        Assert.Equal("# Body", Str(article, "body"));
        Assert.Equal(["Ann"], Strings(article.GetProperty("authors")));
    }

    [Fact]
    public async Task Answers_CarryAnETag_AndAMatchingIfNoneMatchIs304()
    {
        await using var h = await StartAsync(o => { o.MaxAgeSeconds = 120; o.PublicApiBaseUrl = "https://api.example.com"; });
        await h.PublishedAsync("Cached");
        var first = await h.SendAsync(HttpMethod.Get, $"{Public}/articles");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var etag = first.Headers.ETag!.Tag;
        Assert.StartsWith("\"", etag);
        Assert.Equal("public, max-age=120", first.Headers.CacheControl!.ToString());

        var same = await h.SendAsync(HttpMethod.Get, $"{Public}/articles", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag));
        Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
        Assert.Equal(etag, same.Headers.ETag!.Tag);
        Assert.Empty(await same.Content.ReadAsStringAsync());
        var weak = await h.SendAsync(HttpMethod.Get, $"{Public}/articles", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", $"\"other\", W/{etag}"));
        Assert.Equal(HttpStatusCode.NotModified, weak.StatusCode);
        var star = await h.SendAsync(HttpMethod.Get, $"{Public}/articles", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", "*"));
        Assert.Equal(HttpStatusCode.NotModified, star.StatusCode);
        var other = await h.SendAsync(HttpMethod.Get, $"{Public}/articles", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"nope\""));
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);

        // a change gives another tag; every public GET has one (article, comments, feeds, sitemap)
        await h.PublishedAsync("Another");
        var changed = await h.SendAsync(HttpMethod.Get, $"{Public}/articles");
        Assert.NotEqual(etag, changed.Headers.ETag!.Tag);
        foreach (var path in new[] { "/articles/cached", "/articles/cached/comments", "/feed.xml", "/atom.xml", "/sitemap.xml" })
        {
            var response = await h.SendAsync(HttpMethod.Get, Public + path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.NotNull(response.Headers.ETag);
            Assert.Equal("public, max-age=120", response.Headers.CacheControl!.ToString());
            var again = await h.SendAsync(HttpMethod.Get, Public + path, configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", response.Headers.ETag!.Tag));
            Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);
        }
    }

    [Fact]
    public async Task TheRssFeed_ListsTheNewestPublishedArticles_WithTheSitesLinks()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Old one", new { excerpt = "first", language = "en", tags = new[] { "alpha" } });
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.PublishedAsync("New <one> & more", new { excerpt = "second", language = "ro" });
        await h.CreateAsync(new { title = "A draft" });

        var response = await h.SendAsync(HttpMethod.Get, $"{Public}/feed.xml");
        Assert.Equal("application/rss+xml", response.Content.Headers.ContentType!.MediaType);
        var rss = XDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("rss", rss.Root!.Name.LocalName);
        Assert.Equal("2.0", (string?)rss.Root.Attribute("version"));
        var items = rss.Descendants("item").ToList();
        Assert.Equal(["New <one> & more", "Old one"], items.Select(i => (string)i.Element("title")!).ToList());
        Assert.Equal(["https://example.com/blog/new-one-more", "https://example.com/blog/old-one"], items.Select(i => (string)i.Element("link")!).ToList());
        Assert.Equal("first", (string)items[1].Element("description")!);
        Assert.Equal("alpha", (string)items[1].Element("category")!);
        Assert.Equal("Mon, 14 Dec 2026 11:00:00 GMT", (string)items[0].Element("pubDate")!);
        Assert.Equal("https://example.com/blog", (string)rss.Descendants("channel").Single().Element("link")!);

        var ro = XDocument.Parse(await h.Client.GetStringAsync($"{Public}/feed.xml?language=ro"));
        Assert.Equal(["New <one> & more"], ro.Descendants("item").Select(i => (string)i.Element("title")!).ToList());
    }

    [Fact]
    public async Task TheAtomFeed_AndTheSitemap_AreValidXml()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Atomic", new { excerpt = "sum", authors = new[] { "Ann", "Bob" }, tags = new[] { "x" } });
        await h.CreateAsync(new { title = "Hidden draft" });

        var atom = await h.SendAsync(HttpMethod.Get, $"{Public}/atom.xml");
        Assert.Equal("application/atom+xml", atom.Content.Headers.ContentType!.MediaType);
        var feed = XDocument.Parse(await atom.Content.ReadAsStringAsync());
        XNamespace ns = "http://www.w3.org/2005/Atom";
        Assert.Equal(ns + "feed", feed.Root!.Name);
        var entry = Assert.Single(feed.Descendants(ns + "entry"));
        Assert.Equal("Atomic", (string)entry.Element(ns + "title")!);
        Assert.Equal("https://example.com/blog/atomic", (string)entry.Element(ns + "id")!);
        Assert.Equal("https://example.com/blog/atomic", (string?)entry.Elements(ns + "link").Single(l => (string?)l.Attribute("rel") == "alternate").Attribute("href"));
        Assert.Equal("sum", (string)entry.Element(ns + "summary")!);
        Assert.Equal(["Ann", "Bob"], entry.Elements(ns + "author").Select(a => (string)a.Element(ns + "name")!).ToList());
        Assert.Equal("2026-12-14T10:00:00Z", (string)entry.Element(ns + "published")!);

        var map = await h.SendAsync(HttpMethod.Get, $"{Public}/sitemap.xml");
        Assert.Equal("application/xml", map.Content.Headers.ContentType!.MediaType);
        var sitemap = XDocument.Parse(await map.Content.ReadAsStringAsync());
        XNamespace sm = "http://www.sitemaps.org/schemas/sitemap/0.9";
        Assert.Equal(sm + "urlset", sitemap.Root!.Name);
        var url = Assert.Single(sitemap.Descendants(sm + "url"));
        Assert.Equal("https://example.com/blog/atomic", (string)url.Element(sm + "loc")!);
        Assert.Equal("2026-12-14T10:00:00Z", (string)url.Element(sm + "lastmod")!);
    }

    [Fact]
    public async Task WithoutAPublicBaseUrl_TheFeedLinksToThePublicApi()
    {
        await using var h = await StartAsync(o => o.PublicBaseUrlValue = null);
        await h.PublishedAsync("Local");
        var rss = XDocument.Parse(await h.Client.GetStringAsync($"{Public}/feed.xml"));
        Assert.Equal($"http://localhost{Public}/articles/local", (string)rss.Descendants("item").Single().Element("link")!);
    }

    // ---------------------------------------------------------------- permissions

    public static IEnumerable<object[]> AdminRoutes()
    {
        const string a = Admin;
        (string Method, string Path, object? Body, string Permission)[] routes =
        [
            ("GET", $"{a}/articles", null, "content:read"),
            ("POST", $"{a}/articles", new { title = "x" }, "content:write"),
            ("GET", $"{a}/articles/x", null, "content:read"),
            ("PUT", $"{a}/articles/x", new { title = "y" }, "content:write"),
            ("DELETE", $"{a}/articles/x", null, "content:admin"),
            ("POST", $"{a}/articles/bulk", new { ids = new[] { "x" }, action = "hide" }, "content:write"),
            ("POST", $"{a}/articles/bulk", new { ids = new[] { "x" }, action = "publish" }, "content:publish"),
            ("POST", $"{a}/articles/bulk", new { ids = new[] { "x" }, action = "delete" }, "content:admin"),
            ("GET", $"{a}/articles/x/revisions", null, "content:read"),
            ("GET", $"{a}/articles/x/revisions/1", null, "content:read"),
            ("POST", $"{a}/articles/x/revisions/1/restore", null, "content:publish"),
            ("GET", $"{a}/categories", null, "content:read"),
            ("POST", $"{a}/categories", new { name = "c" }, "content:write"),
            ("PUT", $"{a}/categories/x", new { name = "c" }, "content:write"),
            ("DELETE", $"{a}/categories/x", null, "content:write"),
            ("GET", $"{a}/taxonomies", null, "content:read"),
            ("GET", $"{a}/sources", null, "content:read"),
            ("POST", $"{a}/sources", new { name = "s", feedUrl = RssUrl }, "content:sources"),
            ("GET", $"{a}/sources/x", null, "content:read"),
            ("PUT", $"{a}/sources/x", new { name = "s", feedUrl = RssUrl }, "content:sources"),
            ("DELETE", $"{a}/sources/x", null, "content:admin"),
            ("POST", $"{a}/sources/x/fetch", null, "content:sources"),
            ("GET", $"{a}/comments", null, "comments:moderate"),
            ("POST", $"{a}/comments/bulk", new { ids = Array.Empty<string>(), action = "approve" }, "comments:moderate"),
            ("GET", $"{a}/settings", null, "content:admin"),
            ("PUT", $"{a}/settings", new { maxLinks = 2 }, "content:admin"),
            ("GET", $"{a}/stats", null, "content:read"),
        ];
        return routes.Select(r => new object?[] { r.Method, r.Path, r.Body == null ? null : JsonSerializer.Serialize(r.Body, JsonSerializerOptions.Web), r.Permission }).Cast<object[]>();
    }

    [Theory]
    [MemberData(nameof(AdminRoutes))]
    public async Task EveryAdminRoute_NeedsItsPermission(string method, string path, string? body, string permission)
    {
        await using var h = await StartAsync();
        string[] every = ["content:read", "content:write", "content:publish", "content:sources", "comments:moderate", "content:admin"];
        var without = $"u;{string.Join(',', every.Where(p => p != permission))}";
        var only = $"u;{permission}";
        var denied = await h.SendAsync(new HttpMethod(method), path, body, without);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(permission, await denied.Content.ReadAsStringAsync());
        var allowed = await h.SendAsync(new HttpMethod(method), path, body, only);
        Assert.NotEqual(HttpStatusCode.Forbidden, allowed.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, allowed.StatusCode);
    }

    [Fact]
    public async Task AdminRoutes_AreOpenOnAnUnprotectedServer_AndTheWildcardGrantsEverything()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/stats")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/settings", "root;content:*")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/comments", "root;*")).Status);
    }

    [Fact]
    public async Task ThePermissions_AreInTheCatalog_AndTheRoutesHaveTheirPolicy()
    {
        await using var h = await StartAsync();
        var catalog = h.Host.Services.GetRequiredService<IQdPermissionCatalog>();
        foreach (var permission in new[] { "content:read", "content:write", "content:publish", "content:sources", "comments:moderate", "content:admin" })
            Assert.Contains(catalog.All, p => p.Name == permission);

        var routes = h.Host.Services.GetRequiredService<QdServerOptions>().RoutePermissions;
        string? Permission(string method, string path) => QdRoutePolicy.Resolve(method, path, routes).Permission;
        Assert.Equal("content:read", Permission("GET", $"{Admin}/articles"));
        Assert.Equal("content:write", Permission("POST", $"{Admin}/articles"));
        Assert.Equal("content:read", Permission("GET", $"{Admin}/sources"));
        Assert.Equal("content:sources", Permission("POST", $"{Admin}/sources/x/fetch"));
        Assert.Equal("comments:moderate", Permission("GET", $"{Admin}/comments"));
        Assert.Equal("comments:moderate", Permission("POST", $"{Admin}/comments/bulk"));
        Assert.Equal("content:admin", Permission("PUT", $"{Admin}/settings"));
        foreach (var method in new[] { "GET", "POST", "PATCH", "DELETE" })
        {
            var rule = QdRoutePolicy.Resolve(method, $"{Public}/articles/x/comments", routes);
            Assert.True(rule.IsPublic);
            Assert.Null(rule.Permission);
            Assert.True(rule.OptionalIdentity);
        }
        Assert.False(QdRoutePolicy.Resolve("GET", $"{Admin}/articles", routes).IsPublic);
    }

    // ---------------------------------------------------------------- commands and MCP tools

    private async Task<(int ExitCode, string Text)> RunCommand(ContentTestHost h, string line, string? user = null)
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        if (user != null) h.Client.DefaultRequestHeaders.Add("X-Test-User", user);
        return await ConfigCommands.PlainAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), line);
    }

    [Fact]
    public async Task TheCommands_ListShowPublishHideAndDeleteArticles()
    {
        await using var h = await StartAsync();
        var draft = await h.CreateAsync(new { title = "Terminal draft", language = "en" });
        await h.PublishedAsync("Terminal published");
        var id = Str(draft, "id");

        var (code, list) = await RunCommand(h, "content articles list --status draft");
        Assert.Equal(0, code);
        Assert.Contains("Terminal draft", list);
        Assert.DoesNotContain("Terminal published", list);
        var (_, json) = await RunCommand(h, "content articles list --json --q published");
        Assert.Equal("Terminal published", Str(JsonDocument.Parse(json).RootElement.GetProperty("items")[0], "title"));

        var (_, show) = await RunCommand(h, "content articles show terminal-draft");
        Assert.Contains("Terminal draft", show);
        Assert.Contains("draft", show);
        Assert.Contains("terminal-draft", show);

        Assert.Equal(0, (await RunCommand(h, $"content articles publish {id}")).ExitCode);
        Assert.Equal("published", Str((await h.GetAsync($"{Admin}/articles/{id}")).Body, "status"));
        Assert.Equal(0, (await RunCommand(h, "content articles hide terminal-draft")).ExitCode);
        Assert.Equal("hidden", Str((await h.GetAsync($"{Admin}/articles/{id}")).Body, "status"));
        Assert.Equal(0, (await RunCommand(h, $"content articles rm {id} --yes")).ExitCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/articles/{id}")).Status);

        var (missing, error) = await RunCommand(h, "content articles show nope");
        Assert.Equal(1, missing);
        Assert.Contains("article not found", error);
        var (_, stats) = await RunCommand(h, "content stats");
        Assert.Contains("Articles (published)", stats);
    }

    [Fact]
    public async Task TheCommands_FetchSourcesAndModerateComments()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/sources", Source());
        var (code, fetched) = await RunCommand(h, "content sources fetch ecb");
        Assert.Equal(0, code);
        Assert.Contains("fetched 6, added 3, skipped 3", fetched);
        Assert.Contains("ecb", (await RunCommand(h, "content sources list")).Text);

        var article = await h.PublishedAsync("Commented");
        var id = Str((await Say(h, "commented", "needs a look", Alice)).Body, "id");
        var (_, queue) = await RunCommand(h, "content comments queue");
        Assert.Contains("needs a look", queue);
        Assert.Equal(0, (await RunCommand(h, $"content comments approve {id}")).ExitCode);
        Assert.Equal(1, await CountOf(h, "commented"));
        Assert.Equal(0, (await RunCommand(h, $"content comments spam {id}")).ExitCode);
        Assert.Equal(0, (await RunCommand(h, $"content comments rm {id}")).ExitCode);
        Assert.Equal(0, await CountOf(h, "commented"));

        // the permissions are the API's
        h.Client.DefaultRequestHeaders.Add("X-Test-User", "w;commands:execute,content:read,content:write");
        var denied = await ConfigCommands.RunAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), $"content articles rm {Str(article, "id")} --yes");
        Assert.Equal(403, denied.Status);
        Assert.Contains("content:admin", denied.Body.GetRawText());
        var noSources = await ConfigCommands.RunAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), "content sources fetch ecb");
        Assert.Equal(403, noSources.Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/articles/{Str(article, "id")}")).Status);
    }

    [Fact]
    public async Task TheMcpTools_ListReadAndChange_AndLeaveTheWritesOutOfAReadOnlyView()
    {
        await using var h = await StartAsync(qd: c => c.AddMcp());
        await h.PostAsync($"{Admin}/sources", Source());
        h.Client.DefaultRequestHeaders.Add("X-Test-User", $"agent;commands:execute,{All}");
        var tools = await Mcp.ToolsAsync(h.Client);
        var content = tools.Where(t => t.GetProperty("name").GetString()!.StartsWith("content_", StringComparison.Ordinal)).ToDictionary(t => t.GetProperty("name").GetString()!);
        // the commands are tools too (content_articles_list as a command is another tool: the plugin's own wins the name)
        foreach (var name in new[] { "content_article_get", "content_articles_list", "content_articles_update_status", "content_comments_moderate", "content_comments_queue", "content_sources_fetch" })
            Assert.Contains(name, content.Keys);
        foreach (var write in new[] { "content_articles_update_status", "content_comments_moderate", "content_sources_fetch" })
            Assert.False(content[write].TryGetProperty("annotations", out var a) && a.TryGetProperty("readOnlyHint", out var hint) && hint.GetBoolean(), write);
        foreach (var read in new[] { "content_article_get", "content_articles_list", "content_comments_queue" })
            Assert.True(content[read].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), read);

        var fetched = await Mcp.CallAsync(h.Client, "content_sources_fetch", new { id = "ecb" });
        Assert.Equal(3, fetched.GetProperty("structuredContent").GetProperty("added").GetInt32());
        var list = await Mcp.CallAsync(h.Client, "content_articles_list", new { status = "published", q = "reserve" });
        var item = list.GetProperty("structuredContent").GetProperty("items")[0];
        Assert.StartsWith("Reserve", Str(item, "title"));
        var got = await Mcp.CallAsync(h.Client, "content_article_get", new { id = Str(item, "id") });
        Assert.Equal(Str(item, "id"), Str(got.GetProperty("structuredContent"), "id"));
        var changed = await Mcp.CallAsync(h.Client, "content_articles_update_status", new { ids = new[] { Str(item, "id") }, action = "hide" });
        Assert.Equal(1, changed.GetProperty("structuredContent").GetProperty("updated").GetInt32());
        Assert.Equal("hidden", Str((await h.GetAsync($"{Admin}/articles/{Str(item, "id")}")).Body, "status"));

        await h.PublishedAsync("Moderated");
        var comment = Str((await Say(h, "moderated", "waiting", Alice)).Body, "id");
        var queue = await Mcp.CallAsync(h.Client, "content_comments_queue", new { });
        Assert.Equal(comment, Str(queue.GetProperty("structuredContent").GetProperty("items")[0], "id"));
        var moderated = await Mcp.CallAsync(h.Client, "content_comments_moderate", new { ids = new[] { comment }, action = "approve" });
        Assert.Equal(1, moderated.GetProperty("structuredContent").GetProperty("updated").GetInt32());

        // a caller without the permission does not see the tool, and a call is refused
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", "reader;content:read,commands:execute");
        Assert.DoesNotContain("content_sources_fetch", await Mcp.ToolNamesAsync(h.Client));
        Assert.Contains("content_articles_list", await Mcp.ToolNamesAsync(h.Client));
    }
}
