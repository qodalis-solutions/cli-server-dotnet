using System.Text.Json.Nodes;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Sites: create, read, update, delete, addresses, paging, info, catalog, stats (port of the Node <c>site-sites.test.ts</c>).</summary>
public abstract class SiteSitesTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task Creates_a_site_with_a_home_page_the_default_theme_and_its_address()
    {
        await Start();
        var site = await A.Site("""{ "name": "My site", "pathPrefix": "/blog", "language": "fr" }""");
        site.AssertHolds("""{ "name": "My site", "pathPrefix": "/blog", "hosts": [], "baseUrl": "", "language": "fr", "title": "My site", "indexable": true, "revision": 1, "activeVersionId": null, "pageCount": 1, "url": "/blog" }""");
        Assert.StartsWith("#", site["theme"]!["colors"]!["primary"]!.GetValue<string>());
        var home = await A.Get($"/pages/{Id(site, "homePageId")}");
        home.Body.AssertHolds("""{ "slug": "", "path": "/", "state": "draft", "parentId": null, "revision": 1 }""");
        Assert.True(home["document"].Same("""{ "version": 1, "blocks": [] }"""));
    }

    [Fact]
    public async Task Answers_the_shape_of_the_spec_on_read_and_the_list_is_paged()
    {
        await Start();
        foreach (var n in new[] { 1, 2, 3 }) await A.Site($$"""{ "name": "S{{n}}", "pathPrefix": "/s{{n}}" }""");
        var res = await A.Get("/sites?page=2&size=2");
        Assert.Equal(200, res.Status);
        Assert.Equal(3, res["total"].GetValue<int>());
        Assert.Single(res.Items);
        Assert.Equal(new[] { "id", "name", "pathPrefix", "hosts", "baseUrl", "dataCollections", "language", "title", "description", "logoMediaId", "mediaFolder", "maintenance", "faviconMediaId", "headerMenuId", "footerMenuId", "footerText", "header", "footer", "indexable", "isolateHost", "sharesConsoleAddress", "scriptsShareConsole", "theme", "homePageId", "activeVersionId", "revision", "createdAt", "updatedAt", "themeId", "themeVersion", "themeScheme", "scripts", "consent", "pageCount", "url", "rebuildNeeded" }.Order(StringComparer.Ordinal), res.Items[0]!.SortedKeys());
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("page=x")]
    [InlineData("size=0")]
    [InlineData("size=101")]
    [InlineData("size=abc")]
    [InlineData("page=-1")]
    public async Task A_bad_paging_query_is_400_and_never_clamped(string query)
    {
        await Start();
        var res = await A.Get($"/sites?{query}");
        Assert.Equal((400, "invalid"), (res.Status, res.Code));
    }

    [Fact]
    public async Task Two_sites_conflict_409_address_taken_when_their_prefixes_are_equal_and_either_has_no_hosts_or_they_share_a_host()
    {
        await Start();
        await A.Site("""{ "pathPrefix": "/a", "hosts": ["a.example.com"] }""");
        // the same prefix, and the new site has no hosts
        var noHosts = await A.Post("/sites", """{ "name": "B", "pathPrefix": "/a" }""");
        Assert.Equal((409, "address_taken"), (noHosts.Status, noHosts.Code));
        // the same prefix and a shared host
        var shared = await A.Post("/sites", """{ "name": "C", "pathPrefix": "/a", "hosts": ["x.example.com", "a.example.com"] }""");
        Assert.Equal((409, "address_taken"), (shared.Status, shared.Code));
        // the same prefix on other hosts, another prefix on the same host: other addresses
        Assert.Equal(201, (await A.Post("/sites", """{ "name": "D", "pathPrefix": "/a", "hosts": ["d.example.com"] }""")).Status);
        Assert.Equal(201, (await A.Post("/sites", """{ "name": "E", "pathPrefix": "/e", "hosts": ["a.example.com"] }""")).Status);
        // a site with no hosts at a prefix blocks every site at that prefix
        await A.Site("""{ "name": "F", "pathPrefix": "/f" }""");
        Assert.Equal(409, (await A.Post("/sites", """{ "name": "G", "pathPrefix": "/f", "hosts": ["g.example.com"] }""")).Status);
    }

    public static IEnumerable<object[]> BadSites() =>
    [
        ["a prefix with a capital", """{ "pathPrefix": "/Blog" }""", "pathPrefix"],
        ["a prefix without a slash", """{ "pathPrefix": "blog" }""", "pathPrefix"],
        ["a prefix with a trailing slash", """{ "pathPrefix": "/blog/" }""", "pathPrefix"],
        ["a prefix four segments deep", """{ "pathPrefix": "/a/b/c/d" }""", "pathPrefix"],
        ["the reserved /api", """{ "pathPrefix": "/api" }""", "pathPrefix"],
        ["the reserved /qd", """{ "pathPrefix": "/qd/x" }""", "pathPrefix"],
        ["the reserved /ws", """{ "pathPrefix": "/ws" }""", "pathPrefix"],
        ["a host with a port", """{ "hosts": ["a.example.com:8080"] }""", "hosts"],
        ["a host that is not a name", """{ "hosts": ["not a host"] }""", "hosts"],
        ["hosts that are not a list", """{ "hosts": "a.example.com" }""", "hosts"],
        ["twenty-one hosts", $$"""{ "hosts": {{Json(Enumerable.Range(0, 21).Select(i => $"h{i}.example.com").ToArray())}} }""", "hosts"],
        ["a baseUrl that is not http", """{ "baseUrl": "ftp://x.example.com" }""", "baseUrl"],
        ["a baseUrl with a trailing slash", """{ "baseUrl": "https://x.example.com/" }""", "baseUrl"],
        ["an empty name", """{ "name": "" }""", "name"],
        ["a language that is not a tag", """{ "language": "en_US" }""", "language"],
    ];

    [Theory]
    [MemberData(nameof(BadSites))]
    public async Task Refuses_bad_sites_400(string label, string body, string field)
    {
        await Start();
        var json = new JsonObject { ["name"] = "X", ["pathPrefix"] = "/x" }.MergeWith(body);
        var res = await A.Post("/sites", json);
        Assert.Equal((label, 400, field), (label, res.Status, res.Field));
    }

    [Fact]
    public async Task A_site_with_no_prefix_and_no_host_is_the_whole_server_the_empty_prefix()
    {
        await Start();
        var site = await A.Site("""{ "pathPrefix": "" }""");
        Assert.Equal("", site["pathPrefix"]!.GetValue<string>());
        Assert.Equal("/", site["url"]!.GetValue<string>());
        Assert.Equal(409, (await A.Post("/sites", """{ "name": "Second", "pathPrefix": "" }""")).Status);
    }

    [Fact]
    public async Task BaseUrl_when_set_is_the_url()
    {
        await Start();
        var site = await A.Site("""{ "baseUrl": "https://example.com/demo" }""");
        Assert.Equal("https://example.com/demo", site["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Updates_a_site_with_the_revision_it_read_an_old_revision_is_409_conflict_a_bad_theme_is_400_invalid_theme()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var theme = (JsonObject)site["theme"]!.DeepClone();
        theme["colors"]!["primary"] = "#112233";
        var saved = await A.Put($"/sites/{siteId}", new JsonObject { ["revision"] = 1, ["title"] = "Hello", ["footerText"] = "Bye", ["theme"] = theme });
        Assert.Equal(200, saved.Status);
        saved.Body.AssertHolds("""{ "title": "Hello", "footerText": "Bye", "revision": 2 }""");
        Assert.Equal("#112233", saved["theme"]!["colors"]!["primary"]!.GetValue<string>());
        var stale = await A.Put($"/sites/{siteId}", """{ "revision": 1, "title": "Late" }""");
        Assert.Equal((409, "conflict"), (stale.Status, stale.Code));
        var bad = await A.Put($"/sites/{siteId}", """{ "revision": 2, "theme": { "colors": { "primary": "red" } } }""");
        Assert.Equal((400, "invalid_theme"), (bad.Status, bad.Code));
        Assert.True(bad["errors"]!.AsArray().Count > 0);
    }

    [Fact]
    public async Task Changing_the_address_to_one_another_site_has_is_a_conflict_the_site_itself_may_keep_its_own()
    {
        await Start();
        var one = await A.Site("""{ "pathPrefix": "/one" }""");
        await A.Site("""{ "name": "Two", "pathPrefix": "/two" }""");
        Assert.Equal("address_taken", (await A.Put($"/sites/{Id(one)}", """{ "pathPrefix": "/two" }""")).Code);
        Assert.Equal(200, (await A.Put($"/sites/{Id(one)}", """{ "pathPrefix": "/one", "title": "Same address" }""")).Status);
    }

    [Fact]
    public async Task Deletes_a_site_with_everything_in_it_a_missing_site_is_404()
    {
        await Start();
        var site = await A.Site();
        var page = await A.Page(Id(site), """{ "title": "About" }""");
        Assert.Equal(204, (await A.Delete($"/sites/{Id(site)}")).Status);
        Assert.Equal(404, (await A.Get($"/sites/{Id(site)}")).Status);
        Assert.Equal(404, (await A.Get($"/pages/{Id(page)}")).Status);
        Assert.Equal(0, (await A.Get("/sites")).Body!["total"]!.GetValue<int>());
        Assert.Equal("not_found", (await A.Get($"/sites/{Id(site)}")).Code);
    }

    [Fact]
    public async Task Info_catalog_and_stats()
    {
        await Start();
        var info = await A.Get("/info");
        Assert.Equal(200, info.Status);
        // this server never renders: render is client (the Node server says server)
        info.Body.AssertHolds($$"""{ "engine": 1, "render": "client", "maxUploadBytes": {{10 * 1024 * 1024}} }""");
        Assert.False(string.IsNullOrEmpty(info["engineVersion"].GetValue<string>()));
        var types = info["mediaTypes"]!.Strings();
        Assert.Contains("image/png", types);
        Assert.Contains("application/pdf", types);
        var catalog = await A.Get("/catalog");
        Assert.Equal(200, catalog.Status);
        Assert.Contains("\"hero\"", catalog.Body!.ToJsonString());
        await A.Site();
        Assert.True((await A.Get("/stats")).Body.Same("""{ "sites": 1, "pages": 1, "newSubmissions": 0 }"""));
    }

    [Fact]
    public async Task Audits_create_update_and_delete_as_site_site_star()
    {
        await Start();
        var site = await A.Site();
        await A.Put($"/sites/{Id(site)}", """{ "title": "T" }""");
        await A.Delete($"/sites/{Id(site)}");
        var events = await H.AuditEventsAsync();
        Assert.Contains("site.site.create", events);
        Assert.Contains("site.site.update", events);
        Assert.Contains("site.site.delete", events);
    }
}

public sealed class SiteSitesMemoryTests() : SiteSitesTests(SiteStoreKind.Memory);

public sealed class SiteSitesSqliteTests() : SiteSitesTests(SiteStoreKind.Sqlite);
