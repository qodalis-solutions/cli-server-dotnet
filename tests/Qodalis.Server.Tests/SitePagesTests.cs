using System.Text.Json.Nodes;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Pages: slugs, paths, depth, reserved names, saving with revisions, restore, states, move, duplicate, delete rules, filters (port of the Node <c>site-pages.test.ts</c>).</summary>
public abstract class SitePagesTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private string _siteId = "";
    private string _home = "";

    private async Task<JsonNode> StartSite()
    {
        await Start();
        var site = await A.Site();
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        return site;
    }

    private static string Revision(JsonNode page) => page["revision"]!.GetValue<int>().ToString();

    [Fact]
    public async Task Makes_a_slug_from_the_title_ascii_folded_and_numbers_a_collision_within_the_parent()
    {
        await StartSite();
        var first = await A.Page(_siteId, """{ "title": "Café société!" }""");
        first.AssertHolds("""{ "slug": "cafe-societe", "path": "/cafe-societe", "state": "draft", "revision": 1, "layout": "default", "parentId": null }""");
        Assert.Equal("cafe-societe-2", (await A.Page(_siteId, """{ "title": "Café société!" }"""))["slug"]!.GetValue<string>());
        Assert.Equal("cafe-societe-3", (await A.Page(_siteId, """{ "title": "Café société!" }"""))["slug"]!.GetValue<string>());
        // another parent is another namespace
        var child = await A.Page(_siteId, $$"""{ "title": "Child", "parentId": "{{Id(first)}}" }""");
        Assert.Equal("/cafe-societe/child", child["path"]!.GetValue<string>());
        Assert.Equal("child-2", (await A.Page(_siteId, $$"""{ "title": "Child", "parentId": "{{Id(first)}}" }"""))["slug"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_given_slug_is_kept_and_a_taken_one_is_409_slug_taken()
    {
        await StartSite();
        await A.Page(_siteId, """{ "title": "A", "slug": "about" }""");
        var res = await A.Post($"/sites/{_siteId}/pages", """{ "title": "B", "slug": "about" }""");
        Assert.Equal(Res.Err(409, "slug_taken", "slug"), res.Error);
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("has space")]
    [InlineData("under_score")]
    [InlineData("a/b")]
    [InlineData("TOOLONG")]
    public async Task Refuses_a_bad_slug_400(string slug)
    {
        await StartSite();
        if (slug == "TOOLONG") slug = new string('x', 101);
        var res = await A.Post($"/sites/{_siteId}/pages", new JsonObject { ["title"] = "X", ["slug"] = slug });
        Assert.Equal((400, "slug"), (res.Status, res.Field));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("ws")]
    [InlineData("qd")]
    [InlineData("assets")]
    [InlineData("404")]
    public async Task Refuses_the_reserved_root_slug_400_reserved_slug_but_allows_it_below_a_page(string slug)
    {
        await StartSite();
        var res = await A.Post($"/sites/{_siteId}/pages", new JsonObject { ["title"] = "X", ["slug"] = slug });
        Assert.Equal((400, "reserved_slug"), (res.Status, res.Code));
        var parent = await A.Page(_siteId, """{ "title": "Parent" }""");
        Assert.Equal(201, (await A.Post($"/sites/{_siteId}/pages", new JsonObject { ["title"] = "X", ["slug"] = slug, ["parentId"] = Id(parent) })).Status);
    }

    [Fact]
    public async Task Pages_are_at_most_four_levels_deep_the_home_page_cannot_be_a_parent()
    {
        await StartSite();
        var parent = await A.Page(_siteId, """{ "title": "L1" }""");
        foreach (var n in new[] { 2, 3, 4 }) parent = await A.Page(_siteId, $$"""{ "title": "L{{n}}", "parentId": "{{Id(parent)}}" }""");
        Assert.Equal("/l1/l2/l3/l4", parent["path"]!.GetValue<string>());
        var deep = await A.Post($"/sites/{_siteId}/pages", $$"""{ "title": "L5", "parentId": "{{Id(parent)}}" }""");
        Assert.Equal((400, "too_deep"), (deep.Status, deep.Code));
        var underHome = await A.Post($"/sites/{_siteId}/pages", $$"""{ "title": "X", "parentId": "{{_home}}" }""");
        Assert.Equal((400, "home_page"), (underHome.Status, underHome.Code));
    }

    [Fact]
    public async Task A_parent_from_another_site_or_a_missing_one_is_400_unknown_page()
    {
        await StartSite();
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var foreign = await A.Page(Id(other), """{ "title": "Foreign" }""");
        foreach (var parentId in new[] { Id(foreign), "nope" })
        {
            var res = await A.Post($"/sites/{_siteId}/pages", $$"""{ "title": "X", "parentId": "{{parentId}}" }""");
            Assert.Equal((400, "unknown_page"), (res.Status, res.Code));
        }
    }

    [Fact]
    public async Task Creates_from_a_template_or_a_document_and_refuses_an_unknown_template_or_an_invalid_document()
    {
        await StartSite();
        var landing = await A.Page(_siteId, """{ "title": "Landing", "template": "landing" }""");
        Assert.True(landing["document"]!["blocks"]!.AsArray().Count > 0);
        var custom = await A.Page(_siteId, $$"""{ "title": "Custom", "document": {{Doc(("one", "Hello"))}} }""");
        Assert.Equal("Hello", custom["document"]!["blocks"]![0]!["settings"]!["body"]!.GetValue<string>());
        var unknown = await A.Post($"/sites/{_siteId}/pages", """{ "title": "X", "template": "nope" }""");
        Assert.Equal((400, "template"), (unknown.Status, unknown.Field));
        var invalid = await A.Post($"/sites/{_siteId}/pages", """{ "title": "X", "document": { "version": 1, "blocks": [{ "id": "a", "type": "nope", "settings": {} }] } }""");
        Assert.Equal((400, "invalid_document"), (invalid.Status, invalid.Code));
        var first = invalid["errors"]![0]!;
        Assert.NotNull(first["code"]);
        Assert.NotNull(first["path"]);
    }

    [Fact]
    public async Task Every_save_writes_a_revision_and_bumps_it_a_stale_or_missing_revision_is_refused_the_document_is_validated_and_normalized()
    {
        await StartSite();
        var page = await A.Page(_siteId, """{ "title": "Doc" }""");
        var id = Id(page);
        var saved = await A.Put($"/pages/{id}", $$"""{ "revision": 1, "title": "Doc 2", "document": {{Doc(("b1", "Text"))}}, "layout": "narrow", "inSitemap": false, "seo": { "title": "SEO", "description": "About", "noindex": true } }""");
        Assert.Equal(200, saved.Status);
        saved.Body.AssertHolds("""{ "title": "Doc 2", "revision": 2, "layout": "narrow", "inSitemap": false, "seo": { "title": "SEO", "description": "About", "noindex": true, "ogImageMediaId": null, "canonicalUrl": "" } }""");
        var stale = await A.Put($"/pages/{id}", """{ "revision": 1, "title": "Late" }""");
        Assert.Equal((409, "conflict"), (stale.Status, stale.Code));
        var missing = await A.Put($"/pages/{id}", """{ "title": "No revision" }""");
        Assert.Equal((400, "revision"), (missing.Status, missing.Field));
        // unknown settings keys are dropped by the normalization
        var normalized = await A.Put($"/pages/{id}", """{ "revision": 2, "document": { "version": 1, "blocks": [{ "id": "b1", "type": "richText", "settings": { "body": "x", "bogus": 1 } }] } }""");
        Assert.Equal(200, normalized.Status);
        Assert.True(normalized["document"]!["blocks"]![0]!["settings"].Same("""{ "body": "x" }"""));
        var bad = await A.Put($"/pages/{id}", """{ "revision": 3, "document": { "version": 1, "blocks": [{ "id": "b1", "type": "richText", "settings": {} }] } }""");
        Assert.Equal((400, "invalid_document"), (bad.Status, bad.Code));
        var revisions = await A.Get($"/pages/{id}/revisions");
        Assert.Equal([3, 2, 1], revisions.Items.Select(r => r!["revision"]!.GetValue<int>()));
        Assert.Equal(3, revisions["total"].GetValue<int>());
    }

    [Fact]
    public async Task A_slug_change_moves_the_page_and_its_descendants_paths_follow()
    {
        await StartSite();
        var parent = await A.Page(_siteId, """{ "title": "Parent" }""");
        var child = await A.Page(_siteId, $$"""{ "title": "Child", "parentId": "{{Id(parent)}}" }""");
        var res = await A.Put($"/pages/{Id(parent)}", """{ "revision": 1, "slug": "renamed" }""");
        Assert.Equal("/renamed", res["path"]!.GetValue<string>());
        Assert.Equal("/renamed/child", (await A.Get($"/pages/{Id(child)}")).Body!["path"]!.GetValue<string>());
        // the home page keeps its empty slug
        var home = await A.Put($"/pages/{_home}", """{ "revision": 1, "slug": "x" }""");
        Assert.Equal((400, "home_page"), (home.Status, home.Code));
    }

    [Fact]
    public async Task Reads_a_revision_and_restores_it_as_a_new_update_an_unknown_revision_is_404()
    {
        await StartSite();
        var page = await A.Page(_siteId, $$"""{ "title": "First", "document": {{Doc(("b1", "one"))}} }""");
        var id = Id(page);
        await A.Put($"/pages/{id}", $$"""{ "revision": 1, "title": "Second", "document": {{Doc(("b1", "two"))}} }""");
        var old = await A.Get($"/pages/{id}/revisions/1");
        Assert.Equal(200, old.Status);
        old["snapshot"].AssertHolds("""{ "title": "First" }""");
        var restored = await A.Post($"/pages/{id}/revisions/1/restore");
        Assert.Equal(200, restored.Status);
        restored.Body.AssertHolds("""{ "title": "First", "revision": 3 }""");
        Assert.Equal("one", restored["document"]!["blocks"]![0]!["settings"]!["body"]!.GetValue<string>());
        Assert.Equal(404, (await A.Get($"/pages/{id}/revisions/99")).Status);
        Assert.Equal(404, (await A.Post($"/pages/{id}/revisions/99/restore")).Status);
        var events = await H.AuditEventsAsync();
        foreach (var e in new[] { "site.page.create", "site.page.update", "site.page.restore" }) Assert.Contains(e, events);
    }

    [Fact]
    public async Task Keeps_the_last_50_revisions_and_the_published_one()
    {
        await StartSite();
        var page = await A.Page(_siteId, """{ "title": "Busy" }""");
        await A.Publish(_siteId, [_home, Id(page)]);
        var revision = 1;
        for (var i = 0; i < 55; i++) revision = (await A.Put($"/pages/{Id(page)}", $$"""{ "revision": {{revision}}, "title": "T{{i}}" }""")).Body!["revision"]!.GetValue<int>();
        var revisions = await A.Get($"/pages/{Id(page)}/revisions?size=100");
        var numbers = revisions.Items.Select(r => r!["revision"]!.GetValue<int>()).ToList();
        Assert.Equal(56, numbers[0]);
        Assert.Contains(1, numbers); // the published revision is kept
        Assert.Equal(51, numbers.Count);
    }

    [Fact]
    public async Task The_state_is_draft_published_then_changed_when_saved_after_the_publish()
    {
        await StartSite();
        var page = await A.Page(_siteId, """{ "title": "P" }""");
        var id = Id(page);
        Assert.Equal("draft", (await A.Get($"/pages/{id}")).Body!["state"]!.GetValue<string>());
        await A.Publish(_siteId, [_home, id]);
        var published = (await A.Get($"/pages/{id}")).Body!;
        published.AssertHolds("""{ "state": "published", "publishedRevision": 1 }""");
        Assert.False(string.IsNullOrEmpty(published["publishedAt"]!.GetValue<string>()));
        await A.Put($"/pages/{id}", """{ "revision": 1, "title": "P2" }""");
        (await A.Get($"/pages/{id}")).Body.AssertHolds("""{ "state": "changed", "revision": 2, "publishedRevision": 1 }""");
        await A.Publish(_siteId, [id]);
        (await A.Get($"/pages/{id}")).Body.AssertHolds("""{ "state": "published", "publishedRevision": 2 }""");
        await A.Publish(_siteId, [], [id]);
        Assert.Equal("draft", (await A.Get($"/pages/{id}")).Body!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Lists_pages_in_tree_order_with_filters_by_parent_state_and_text_paged()
    {
        await StartSite();
        var b = await A.Page(_siteId, """{ "title": "B" }""");
        var a1 = await A.Page(_siteId, """{ "title": "A" }""");
        var b1 = await A.Page(_siteId, $$"""{ "title": "B child", "parentId": "{{Id(b)}}" }""");
        var all = await A.Get($"/sites/{_siteId}/pages");
        Assert.Equal(["/", "/b", "/b/b-child", "/a"], all.Items.Select(p => p!["path"]!.GetValue<string>()));
        Assert.Equal(1, all.Items.First(p => Id(p!) == Id(b))!["childCount"]!.GetValue<int>());
        Assert.Equal(["/", "/b", "/a"], (await A.Get($"/sites/{_siteId}/pages?parent=root")).Items.Select(p => p!["path"]!.GetValue<string>()));
        Assert.Equal([Id(b1)], (await A.Get($"/sites/{_siteId}/pages?parent={Id(b)}")).Items.Select(p => Id(p!)));
        Assert.Equal([Id(b1)], (await A.Get($"/sites/{_siteId}/pages?q=child")).Items.Select(p => Id(p!)));
        Assert.Equal(0, (await A.Get($"/sites/{_siteId}/pages?state=published")).Body!["total"]!.GetValue<int>());
        Assert.Equal(4, (await A.Get($"/sites/{_siteId}/pages?state=draft")).Body!["total"]!.GetValue<int>());
        Assert.Equal(400, (await A.Get($"/sites/{_siteId}/pages?state=bogus")).Status);
        var paged = await A.Get($"/sites/{_siteId}/pages?page=2&size=3");
        Assert.Equal((4, 1), (paged["total"].GetValue<int>(), paged.Items.Count));
        Assert.Equal("a", a1["slug"]!.GetValue<string>());
    }

    [Fact]
    public async Task Moves_a_page_new_parent_position_descendants_follow_into_itself_under_the_home_page_too_deep_or_a_taken_slug_are_refused()
    {
        await StartSite();
        var x = await A.Page(_siteId, """{ "title": "X" }""");
        var y = await A.Page(_siteId, """{ "title": "Y" }""");
        var xc = await A.Page(_siteId, $$"""{ "title": "XC", "parentId": "{{Id(x)}}" }""");
        var moved = await A.Post($"/pages/{Id(x)}/move", $$"""{ "parentId": "{{Id(y)}}", "position": 0 }""");
        Assert.Equal(200, moved.Status);
        Assert.Equal("/y/x", moved["path"]!.GetValue<string>());
        Assert.Equal("/y/x/xc", (await A.Get($"/pages/{Id(xc)}")).Body!["path"]!.GetValue<string>());
        var self = await A.Post($"/pages/{Id(y)}/move", $$"""{ "parentId": "{{Id(xc)}}" }""");
        Assert.Equal((400, "invalid_parent"), (self.Status, self.Code));
        var home = await A.Post($"/pages/{Id(x)}/move", $$"""{ "parentId": "{{_home}}" }""");
        Assert.Equal((400, "home_page"), (home.Status, home.Code));
        Assert.Equal("home_page", (await A.Post($"/pages/{_home}/move", """{ "parentId": null }""")).Code);
        // back to the root, where a page with the same slug exists
        await A.Page(_siteId, """{ "title": "X again", "slug": "x" }""");
        var clash = await A.Post($"/pages/{Id(x)}/move", """{ "parentId": null }""");
        Assert.Equal((409, "slug_taken"), (clash.Status, clash.Code));
        // too deep: a subtree of height 2 under a depth-3 parent
        var deep = await A.Page(_siteId, """{ "title": "D1" }""");
        foreach (var n in new[] { 2, 3 }) deep = await A.Page(_siteId, $$"""{ "title": "D{{n}}", "parentId": "{{Id(deep)}}" }""");
        var tooDeep = await A.Post($"/pages/{Id(y)}/move", $$"""{ "parentId": "{{Id(deep)}}" }""");
        Assert.Equal((400, "too_deep"), (tooDeep.Status, tooDeep.Code));
    }

    [Fact]
    public async Task Orders_siblings_by_position()
    {
        await StartSite();
        var p1 = await A.Page(_siteId, """{ "title": "One" }""");
        var p2 = await A.Page(_siteId, """{ "title": "Two" }""");
        var p3 = await A.Page(_siteId, """{ "title": "Three" }""");
        await A.Post($"/pages/{Id(p3)}/move", """{ "parentId": null, "position": 0 }""");
        var order = (await A.Get($"/sites/{_siteId}/pages?parent=root")).Items.Where(p => p!["path"]!.GetValue<string>() != "/").Select(p => Id(p!));
        Assert.Equal([Id(p3), Id(p1), Id(p2)], order);
    }

    [Fact]
    public async Task Duplicates_a_page_as_a_draft_with_a_free_slug_below_the_same_parent_the_home_page_cannot_be_duplicated()
    {
        await StartSite();
        var page = await A.Page(_siteId, $$"""{ "title": "Original", "document": {{Doc(("b1", "copy me"))}} }""");
        await A.Publish(_siteId, [_home, Id(page)]);
        var copy = await A.Post($"/pages/{Id(page)}/duplicate");
        Assert.Equal(201, copy.Status);
        copy.Body.AssertHolds("""{ "state": "draft", "revision": 1, "parentId": null }""");
        Assert.Equal("original-2", copy["slug"]!.GetValue<string>());
        Assert.True(copy["document"].Same(Doc(("b1", "copy me"))));
        Assert.Equal("home_page", (await A.Post($"/pages/{_home}/duplicate")).Code);
    }

    [Fact]
    public async Task Deletes_a_draft_page_refuses_the_home_page_a_page_with_children_and_a_published_page()
    {
        await StartSite();
        var parent = await A.Page(_siteId, """{ "title": "Parent" }""");
        var child = await A.Page(_siteId, $$"""{ "title": "Child", "parentId": "{{Id(parent)}}" }""");
        Assert.Equal("home_page", (await A.Delete($"/pages/{_home}")).Code);
        var hasChildren = await A.Delete($"/pages/{Id(parent)}");
        Assert.Equal((409, "has_children"), (hasChildren.Status, hasChildren.Code));
        await A.Publish(_siteId, [_home, Id(child)]);
        var published = await A.Delete($"/pages/{Id(child)}");
        Assert.Equal((409, "published"), (published.Status, published.Code));
        await A.Publish(_siteId, [], [Id(child)]);
        Assert.Equal(204, (await A.Delete($"/pages/{Id(child)}")).Status);
        Assert.Equal(204, (await A.Delete($"/pages/{Id(parent)}")).Status);
        Assert.Equal(404, (await A.Get($"/pages/{Id(parent)}")).Status);
        Assert.Equal(404, (await A.Get($"/pages/{Id(child)}/revisions")).Status);
    }

    [Fact]
    public async Task A_page_is_at_most_400_characters_of_path()
    {
        await StartSite();
        var longPage = await A.Post($"/sites/{_siteId}/pages", new JsonObject { ["title"] = "X", ["slug"] = new string('a', 100) });
        Assert.Equal(201, longPage.Status);
        var parent = longPage.Body!;
        for (var i = 0; i < 3; i++)
        {
            var res = await A.Post($"/sites/{_siteId}/pages", new JsonObject { ["title"] = "X", ["slug"] = new string('b', 100), ["parentId"] = Id(parent) });
            if (res.Status == 201) parent = res.Body!;
            else
            {
                Assert.Equal((400, "path_too_long"), (res.Status, res.Code));
                return;
            }
        }
        Assert.Fail("the path limit was not reached");
    }

    [Fact]
    public async Task Seo_the_canonical_url_must_be_absolute_http_the_og_image_must_be_an_image_of_the_site()
    {
        await StartSite();
        var page = await A.Page(_siteId, """{ "title": "S" }""");
        var bad = await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "seo": { "canonicalUrl": "/relative" } }""");
        Assert.Equal((400, "seo.canonicalUrl"), (bad.Status, bad.Field));
        var og = await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "seo": { "ogImageMediaId": "nope" } }""");
        Assert.Equal((400, "seo.ogImageMediaId"), (og.Status, og.Field));
        Assert.Equal(200, (await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "seo": { "canonicalUrl": "https://example.com/s" } }""")).Status);
    }
}

public sealed class SitePagesMemoryTests() : SitePagesTests(SiteStoreKind.Memory);

public sealed class SitePagesSqliteTests() : SitePagesTests(SiteStoreKind.Sqlite);
