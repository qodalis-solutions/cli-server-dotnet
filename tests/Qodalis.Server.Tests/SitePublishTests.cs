using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Publishing: the stamp, the build checks, the transaction, automatic and manual redirects, rollback, version pruning, deleting, export (port of the Node
/// <c>site-publish.test.ts</c>). This server never renders: a publish is <c>POST /bundle</c> then <c>POST /versions</c> with a hand-made build. The Node tests of the
/// server path against the client path, and of a bundle the engine cannot build, have no counterpart (the one path here is the client path).
/// </summary>
public abstract class SitePublishTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private string _siteId = "";
    private string _home = "";
    private string _about = "";

    private async Task StartAbout(Action<SiteOptions>? options = null)
    {
        await Start(options);
        var site = await A.Site();
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        _about = Id(await A.Page(_siteId, $$"""{ "title": "About", "document": {{Doc(("b1", "About us"))}} }"""));
    }

    private Task<Res> Bundle(object body) => A.Post($"/sites/{_siteId}/bundle", body);

    [SkippableFact]
    public async Task A_publish_builds_the_whole_site_and_makes_the_version_active()
    {
        await StartAbout();
        var res = await A.TryPublish(_siteId, [_home, _about], note: "First");
        Assert.Equal(201, res.Status);
        res.Body.AssertHolds($$"""{ "number": 1, "active": true, "note": "First", "siteId": "{{_siteId}}" }""");
        Assert.True(res["routes"].Same($$"""[{ "pageId": "{{_home}}", "path": "/" }, { "pageId": "{{_about}}", "path": "/about" }]"""));
        Assert.True(res["fileCount"].GetValue<int>() >= 4); // /, /about, /404, the stylesheet, sitemap and robots
        (await A.Get($"/sites/{_siteId}")).Body.AssertHolds($$"""{ "activeVersionId": "{{res.Id}}" }""");
        (await A.Get($"/pages/{_about}")).Body.AssertHolds("""{ "state": "published", "publishedRevision": 1 }""");
    }

    [SkippableFact]
    public async Task The_server_path_of_publishing_does_not_exist_here_POST_publish_is_409_render_on_client()
    {
        await StartAbout();
        var res = await A.Post($"/sites/{_siteId}/publish", $$"""{ "publish": ["{{_home}}"] }""");
        Assert.Equal((409, "render_on_client"), (res.Status, res.Code));
        Assert.Equal("client", (await A.Get("/info"))["render"].GetValue<string>());
    }

    [SkippableFact]
    public async Task Bundle_returns_the_pages_that_would_be_published_the_menus_forms_and_media_and_a_stamp_that_is_stable()
    {
        await StartAbout();
        var first = await Bundle(new { publish = new[] { _home, _about } });
        Assert.Equal(200, first.Status);
        Assert.Equal(["/", "/about"], first["bundle"]!["pages"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));
        first["bundle"].AssertHolds("""{ "engine": 1, "site": { "basePath": "/demo" }, "menus": [], "forms": [], "media": {} }""");
        Assert.Matches("^[0-9a-f]{64}$", first["stamp"].GetValue<string>());
        var second = await Bundle(new { publish = new[] { _home, _about } });
        Assert.Equal(first["stamp"].GetValue<string>(), second["stamp"].GetValue<string>());
        // a different set of pages is a different stamp
        Assert.NotEqual(first["stamp"].GetValue<string>(), (await Bundle(new { publish = new[] { _home } }))["stamp"].GetValue<string>());
    }

    [SkippableFact]
    public async Task Bundle_with_draft_true_holds_every_page_at_its_current_revision_and_no_stamp()
    {
        await StartAbout();
        await A.Page(_siteId, """{ "title": "Draft only" }""");
        var res = await Bundle(new { draft = true });
        Assert.Equal(200, res.Status);
        Assert.False(res.Body!.AsObject().ContainsKey("stamp"));
        Assert.Equal(["/", "/about", "/draft-only"], res["bundle"]!["pages"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [SkippableFact]
    public async Task A_changed_site_makes_the_stamp_stale_409_stale()
    {
        await StartAbout();
        var made = (await Bundle(new { publish = new[] { _home, _about } })).Body!;
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        await A.Put($"/pages/{_about}", """{ "revision": 1, "title": "Changed" }""");
        JsonObject Upload(string stamp) => new() { ["stamp"] = stamp, ["publish"] = new JsonArray(_home, _about), ["files"] = files.DeepClone(), ["routes"] = routes.DeepClone() };
        // `about` is published at its current revision (2), the bundle held 1
        var stillFine = await A.Post($"/sites/{_siteId}/versions", Upload(made["stamp"]!.GetValue<string>()));
        Assert.Equal((409, "stale"), (stillFine.Status, stillFine.Code));
        var fresh = (await Bundle(new { publish = new[] { _home, _about } })).Body!;
        await A.Put($"/sites/{_siteId}", """{ "title": "New title" }""");
        var stale = await A.Post($"/sites/{_siteId}/versions", Upload(fresh["stamp"]!.GetValue<string>()));
        Assert.Equal((409, "stale", "stamp"), (stale.Status, stale.Code, stale.Field));
    }

    [SkippableFact]
    public async Task A_menu_or_theme_change_is_part_of_the_stamp_too()
    {
        await StartAbout();
        var before = (await Bundle(new { publish = new[] { _home, _about } }))["stamp"].GetValue<string>();
        var menu = await A.Post($"/sites/{_siteId}/menus", """{ "name": "Main", "items": [{ "label": "About", "link": { "type": "url", "url": "/about" } }] }""");
        Assert.Equal(201, menu.Status);
        await A.Put($"/sites/{_siteId}", $$"""{ "headerMenuId": "{{menu.Id}}" }""");
        var after = (await Bundle(new { publish = new[] { _home, _about } }))["stamp"].GetValue<string>();
        Assert.NotEqual(before, after);
    }

    [SkippableFact]
    public async Task The_home_page_must_be_published_a_publish_naming_a_page_twice_an_unknown_page_or_a_bad_list_is_400_409()
    {
        await StartAbout();
        var noHome = await A.Post($"/sites/{_siteId}/bundle", $$"""{ "publish": ["{{_about}}"] }""");
        Assert.Equal((409, "home_not_published"), (noHome.Status, noHome.Code));
        var both = await A.Post($"/sites/{_siteId}/bundle", $$"""{ "publish": ["{{_home}}"], "unpublish": ["{{_home}}"] }""");
        Assert.Equal((400, "unpublish"), (both.Status, both.Field));
        var unknown = await A.Post($"/sites/{_siteId}/bundle", $$"""{ "publish": ["{{_home}}", "nope"] }""");
        Assert.Equal((400, "unknown_page"), (unknown.Status, unknown.Code));
        var notList = await A.Post($"/sites/{_siteId}/bundle", """{ "publish": "x" }""");
        Assert.Equal((400, "publish"), (notList.Status, notList.Field));
    }

    [SkippableFact]
    public async Task The_pages_of_a_publish_are_the_named_ones_at_their_current_revision_and_the_others_at_their_published_revision()
    {
        await StartAbout();
        await A.Publish(_siteId, [_home, _about]);
        await A.Put($"/pages/{_about}", $$"""{ "revision": 1, "document": {{Doc(("b1", "Edited, not published"))}} }""");
        var draft = await A.Page(_siteId, """{ "title": "Draft" }""");
        string BodyOf(JsonNode bundle) => bundle["pages"]![1]!["document"]!["blocks"]![0]!["settings"]!["body"]!.GetValue<string>();
        var plain = (await A.BundleOf(_siteId))["bundle"]!;
        Assert.Equal(["/", "/about"], plain["pages"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));
        Assert.Equal("About us", BodyOf(plain)); // the published revision
        var withDraft = (await A.BundleOf(_siteId, [Id(draft)]))["bundle"]!;
        Assert.Equal(["/", "/about", "/draft"], withDraft["pages"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        var edited = (await A.BundleOf(_siteId, [_about]))["bundle"]!;
        Assert.Equal("Edited, not published", BodyOf(edited));
    }

    [SkippableFact]
    public async Task Publishing_again_without_pages_builds_the_site_again_a_menu_or_theme_change()
    {
        await StartAbout();
        await A.Publish(_siteId, [_home, _about]);
        var again = await A.Publish(_siteId);
        Assert.Equal(2, again["number"]!.GetValue<int>());
        Assert.Equal(2, again["routes"]!.AsArray().Count);
    }

    [SkippableFact]
    public async Task The_build_checks_of_an_uploaded_build_paths_types_size_status_routes_400_invalid_build()
    {
        await StartAbout();
        var made = (await Bundle(new { publish = new[] { _home, _about } })).Body!;
        var (good, goodRoutes) = SiteApi.Build(made["bundle"]!);
        Task<Res> Upload(JsonNode files, JsonNode? routes = null) => A.Post($"/sites/{_siteId}/versions", new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(),
            ["publish"] = new JsonArray(_home, _about),
            ["files"] = files.DeepClone(),
            ["routes"] = (routes ?? goodRoutes).DeepClone(),
        });
        JsonArray With(JsonObject extra) { var copy = (JsonArray)good.DeepClone(); copy.Add(extra); return copy; }
        JsonObject File(string path, string type, string content = "x") => new() { ["path"] = path, ["contentType"] = type, ["content"] = content };
        JsonArray Mapped(Func<JsonObject, int, JsonObject> f) => new(((JsonArray)good.DeepClone()).Select((x, i) => (JsonNode)f((JsonObject)x!.DeepClone(), i)).ToArray());
        var bad = new List<(string Label, JsonNode Files, JsonNode? Routes)>
        {
            ("files not a list", JsonValue.Create("x")!, null),
            ("a path with ..", With(File("/a/../b", "text/plain")), null),
            ("a path with //", With(File("/a//b", "text/plain")), null),
            ("a path without a leading slash", With(File("a.txt", "text/plain")), null),
            ("a path with a space", With(File("/a b", "text/plain")), null),
            ("a content type that is not allowed", With(File("/x.js", "application/javascript")), null),
            ("a status on a path that is not /404", Mapped((f, i) => { if (i == 0) f["status"] = 404; return f; }), null),
            ("a status other than 404", Mapped((f, _) => { if (f["path"]!.GetValue<string>() == "/404") f["status"] = 500; return f; }), null),
            ("a route whose page has no file", good, new JsonArray(new JsonObject { ["pageId"] = _about, ["path"] = "/missing" })),
            ("a route of a page that is not in the bundle", good, new JsonArray(new JsonObject { ["pageId"] = _about, ["path"] = "/about" }, new JsonObject { ["pageId"] = "nope", ["path"] = "/about" })),
            ("more than 2500 files", new JsonArray(Enumerable.Range(0, 2501).Select(i => (JsonNode)File($"/f{i}", "text/plain")).ToArray()), null),
            ("more than 20 MB", With(File("/big.txt", "text/plain", new string('x', 20 * 1024 * 1024 + 1))), null),
        };
        foreach (var (label, files, routes) in bad)
        {
            var res = await Upload(files, routes);
            Assert.Equal((label, 400, "invalid_build"), (label, res.Status, res.Code));
        }
        // and the good one still goes through, a status 404 on /404 included
        Assert.Contains(good, f => f!["path"]!.GetValue<string>() == "/404" && f["status"]?.GetValue<int>() == 404);
        Assert.Equal(201, (await Upload(good)).Status);
    }

    [SkippableFact]
    public async Task Automatic_redirects_a_page_that_moves_is_redirected_old_to_new_a_path_that_is_live_again_loses_its_redirect()
    {
        await StartAbout();
        await A.Publish(_siteId, [_home, _about]);
        await A.Put($"/pages/{_about}", """{ "revision": 1, "slug": "about-us" }""");
        var v2 = await A.Publish(_siteId, [_about]);
        Assert.Equal(["/", "/about-us"], v2["routes"]!.AsArray().Select(r => r!["path"]!.GetValue<string>()));
        var redirects = (await A.Get($"/sites/{_siteId}/redirects")).Body!;
        redirects["items"].AssertHolds("""[{ "fromPath": "/about", "toPath": "/about-us", "auto": true }]""");
        // a second move retargets: /about -> /team and /about-us -> /team
        await A.Put($"/pages/{_about}", """{ "revision": 2, "slug": "team" }""");
        await A.Publish(_siteId, [_about]);
        Assert.Equal(["/about,/team,true", "/about-us,/team,true"], await Redirects(true));
        // moving it back to a path that has a redirect removes that redirect
        await A.Put($"/pages/{_about}", """{ "revision": 3, "slug": "about" }""");
        await A.Publish(_siteId, [_about]);
        Assert.Equal(["/about-us,/about", "/team,/about"], await Redirects(false));
    }

    private async Task<string[]> Redirects(bool withAuto) =>
        (await A.Get($"/sites/{_siteId}/redirects")).Items.Select(r => $"{r!["fromPath"]},{r["toPath"]}" + (withAuto ? $",{r["auto"]!.GetValue<bool>().ToString().ToLowerInvariant()}" : "")).Order(StringComparer.Ordinal).ToArray();

    [SkippableFact]
    public async Task Manual_redirects_created_with_a_path_or_an_absolute_URL_listed_paged_deleted_invalid_ones_are_400_a_duplicate_409()
    {
        await StartAbout();
        var r = await A.Post($"/sites/{_siteId}/redirects", """{ "fromPath": "/old", "toPath": "/about" }""");
        Assert.Equal(201, r.Status);
        r.Body.AssertHolds($$"""{ "fromPath": "/old", "toPath": "/about", "auto": false, "siteId": "{{_siteId}}" }""");
        Assert.Equal(201, (await A.Post($"/sites/{_siteId}/redirects", """{ "fromPath": "/ext", "toPath": "https://example.com/x" }""")).Status);
        var dup = await A.Post($"/sites/{_siteId}/redirects", """{ "fromPath": "/old", "toPath": "/x" }""");
        Assert.Equal((409, "conflict"), (dup.Status, dup.Code));
        foreach (var body in new[]
        {
            """{ "fromPath": "/", "toPath": "/x" }""",
            """{ "fromPath": "old", "toPath": "/x" }""",
            """{ "fromPath": "/a/", "toPath": "/x" }""",
            """{ "fromPath": "/a/../b", "toPath": "/x" }""",
            """{ "fromPath": "/a", "toPath": "x" }""",
            """{ "fromPath": "/a", "toPath": "javascript:alert(1)" }""",
            """{ "fromPath": "/a", "toPath": "/a" }""",
        })
        {
            var res = await A.Post($"/sites/{_siteId}/redirects", body);
            Assert.Equal((body, 400), (body, res.Status));
        }
        var page = await A.Get($"/sites/{_siteId}/redirects?size=1");
        Assert.Equal((2, 1), (page["total"].GetValue<int>(), page.Items.Count));
        Assert.False(string.IsNullOrEmpty(page.Items[0]!["fromPath"]!.GetValue<string>()));
        Assert.Equal(204, (await A.Delete($"/redirects/{r.Id}")).Status);
        Assert.Equal(404, (await A.Delete($"/redirects/{r.Id}")).Status);
    }

    [SkippableFact]
    public async Task A_manual_redirect_whose_path_becomes_a_live_path_is_removed_by_the_publish_a_manual_one_is_never_overwritten_by_an_automatic_one()
    {
        await StartAbout();
        await A.Post($"/sites/{_siteId}/redirects", """{ "fromPath": "/about", "toPath": "/elsewhere" }""");
        await A.Publish(_siteId, [_home, _about]);
        Assert.Equal(0, (await A.Get($"/sites/{_siteId}/redirects")).Body!["total"]!.GetValue<int>());
        await A.Post($"/sites/{_siteId}/redirects", """{ "fromPath": "/about-us", "toPath": "/keep" }""");
        await A.Put($"/pages/{_about}", """{ "revision": 1, "slug": "team" }""");
        // the page moved from /about to /team; the manual /about-us stays
        await A.Publish(_siteId, [_about]);
        Assert.Equal(["/about,/team,true", "/about-us,/keep,false"], await Redirects(true));
    }

    [SkippableFact]
    public async Task Rollback_activating_an_older_version_switches_what_visitors_see_and_leaves_the_pages_as_they_are()
    {
        await StartAbout();
        var v1 = await A.Publish(_siteId, [_home, _about]);
        await A.Put($"/pages/{_about}", """{ "revision": 1, "title": "Second" }""");
        var v2 = await A.Publish(_siteId, [_about]);
        Assert.Equal(Id(v2), (await A.Get($"/sites/{_siteId}")).Body!["activeVersionId"]!.GetValue<string>());
        var back = await A.Post($"/versions/{Id(v1)}/activate");
        Assert.Equal(200, back.Status);
        back.Body.AssertHolds($$"""{ "id": "{{Id(v1)}}", "active": true }""");
        Assert.Equal(Id(v1), (await A.Get($"/sites/{_siteId}")).Body!["activeVersionId"]!.GetValue<string>());
        Assert.False((await A.Get($"/versions/{Id(v2)}")).Body!["active"]!.GetValue<bool>());
        (await A.Get($"/pages/{_about}")).Body.AssertHolds("""{ "state": "published", "publishedRevision": 2, "title": "Second" }""");
        var list = (await A.Get($"/sites/{_siteId}/versions")).Items.Select(v => $"{v!["number"]}:{v["active"]!.GetValue<bool>()}");
        Assert.Equal(["2:False", "1:True"], list);
    }

    [SkippableFact]
    public async Task Deleting_a_version_the_active_one_is_refused_409_active_version_another_is_removed()
    {
        await StartAbout();
        var v1 = await A.Publish(_siteId, [_home, _about]);
        var v2 = await A.Publish(_siteId);
        var active = await A.Delete($"/versions/{Id(v2)}");
        Assert.Equal((409, "active_version"), (active.Status, active.Code));
        Assert.Equal(204, (await A.Delete($"/versions/{Id(v1)}")).Status);
        Assert.Equal(404, (await A.Get($"/versions/{Id(v1)}")).Status);
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/versions")).Body!["total"]!.GetValue<int>());
        Assert.Equal(404, (await A.Post("/versions/nope/activate")).Status);
    }

    [SkippableFact]
    public async Task Keeps_the_newest_keepVersions_versions_and_never_deletes_the_active_one()
    {
        await StartAbout(o => o.KeepVersions = 3);
        var first = await A.Publish(_siteId, [_home, _about]);
        for (var i = 0; i < 5; i++) await A.Publish(_siteId);
        async Task<int[]> Numbers() => (await A.Get($"/sites/{_siteId}/versions")).Items.Select(v => v!["number"]!.GetValue<int>()).ToArray();
        Assert.Equal([6, 5, 4], await Numbers());
        Assert.Equal(404, (await A.Get($"/versions/{Id(first)}")).Status);
        // the active one is the newest after a publish, so pruning never meets it; an activated old version stays until the next publish
        var four = (await A.Get($"/sites/{_siteId}/versions")).Items.First(v => v!["number"]!.GetValue<int>() == 4)!;
        await A.Post($"/versions/{Id(four)}/activate");
        Assert.Equal([6, 5, 4], await Numbers());
        await A.Publish(_siteId);
        Assert.Equal([7, 6, 5], await Numbers());
    }

    [SkippableFact]
    public async Task Version_numbers_go_on_counting_and_the_list_is_paged()
    {
        await StartAbout();
        await A.Publish(_siteId, [_home, _about]);
        for (var i = 0; i < 3; i++) await A.Publish(_siteId);
        var page = await A.Get($"/sites/{_siteId}/versions?page=2&size=3");
        Assert.Equal(4, page["total"].GetValue<int>());
        Assert.Equal([1], page.Items.Select(v => v!["number"]!.GetValue<int>()));
        Assert.Equal(400, (await A.Get($"/sites/{_siteId}/versions?size=0")).Status);
    }

    [SkippableFact]
    public async Task Publishing_is_audited_and_published_as_the_event_site_published()
    {
        await StartAbout();
        var events = new List<QdEvent>();
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("site:published", (e, _) =>
        {
            lock (events) events.Add(e);
            return Task.CompletedTask;
        });
        await A.Publish(_siteId, [_home, _about]);
        Assert.Contains("site.publish", await H.AuditEventsAsync());
        for (var i = 0; i < 100 && events.Count == 0; i++) await Task.Delay(20);
        var e = Assert.Single(events);
        Assert.Equal(_siteId, e.Data["siteId"]?.ToString());
        Assert.Equal("1", e.Data["number"]?.ToString());
    }

    [SkippableFact]
    public async Task The_export_is_a_zip_of_the_version_the_paths_become_files_index_html_about_index_html_404_html()
    {
        await StartAbout();
        var v = await A.Publish(_siteId, [_home, _about]);
        var res = await A.Get($"/versions/{Id(v)}/export");
        Assert.Equal(200, res.Status);
        Assert.Contains("zip", res.Header("Content-Type"));
        Assert.Matches("attachment; filename=\".*\\.zip\"", res.Header("Content-Disposition"));
        using var zip = new ZipArchive(new MemoryStream(res.Bytes));
        var names = zip.Entries.Select(e => e.FullName).ToList();
        foreach (var expected in new[] { "index.html", "about/index.html", "404.html", "robots.txt" }) Assert.Contains(expected, names);
        Assert.Contains(names, n => n.StartsWith("assets/"));
        using var about = new StreamReader(zip.GetEntry("about/index.html")!.Open());
        Assert.Contains("About us", about.ReadToEnd());
    }
}

public sealed class SitePublishMemoryTests() : SitePublishTests(SiteStoreKind.Memory);

public sealed class SitePublishSqliteTests() : SitePublishTests(SiteStoreKind.Sqlite);
