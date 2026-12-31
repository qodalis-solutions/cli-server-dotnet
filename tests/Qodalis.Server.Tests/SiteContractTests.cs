using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// THE CONTRACT (port of the Node <c>site-contract.test.ts</c>): what every server (Node, Python, .NET) must answer the same way. The same requests, the exact
/// JSON keys, statuses, error codes and headers, on the in-memory store and on SQLite. This server never renders: where the Node test publishes through the
/// engine, these publish a hand-made build by <c>POST /bundle</c> then <c>POST /versions</c>.
/// </summary>
public abstract partial class SiteContractTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string Missing = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private static readonly Regex Ulid = new("^[0-9A-HJKMNP-TV-Z]{26}$");
    private static readonly Regex Iso = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z$");

    private static string[] Keys(JsonNode node) => node.SortedKeys();
    private static string[] Sorted(params string[] keys) => keys.Order(StringComparer.Ordinal).ToArray();

    // ------------------------------------------------------------------ 1. errors

    [SkippableFact]
    public async Task T1_every_error_is_error_code_field_with_camelCase_json_and_the_code_defaults_from_the_status()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var cases = new List<(string Label, Func<Task<Res>> Run, int Status, string Code, string? Field)>
        {
            ("a missing site", () => A.Get($"/sites/{Missing}"), 404, "not_found", null),
            ("an id that is not an id", () => A.Get("/sites/x"), 404, "not_found", null),
            ("a body that is not an object", () => A.Post("/sites", "[1]"), 400, "invalid", null),
            ("a missing name", () => A.Post("/sites", """{ "pathPrefix": "/x" }"""), 400, "invalid", "name"),
            ("an invalid prefix", () => A.Post("/sites", """{ "name": "X", "pathPrefix": "/Bad" }"""), 400, "invalid", "pathPrefix"),
            ("an address taken", () => A.Post("/sites", """{ "name": "X", "pathPrefix": "/demo" }"""), 409, "address_taken", "pathPrefix"),
            ("a stale site revision", () => A.Put($"/sites/{siteId}", """{ "revision": 99, "title": "x" }"""), 409, "conflict", "revision"),
            ("a missing page revision", () => A.Put($"/pages/{home}", """{ "title": "x" }"""), 400, "invalid", "revision"),
            ("a stale page revision", () => A.Put($"/pages/{home}", """{ "revision": 9, "title": "x" }"""), 409, "conflict", "revision"),
            ("a reserved slug", () => A.Post($"/sites/{siteId}/pages", """{ "title": "x", "slug": "api" }"""), 400, "reserved_slug", "slug"),
            ("a taken slug", async () =>
            {
                await A.Post($"/sites/{siteId}/pages", """{ "title": "x", "slug": "dup" }""");
                return await A.Post($"/sites/{siteId}/pages", """{ "title": "x", "slug": "dup" }""");
            }, 409, "slug_taken", "slug"),
            ("the home page deleted", () => A.Delete($"/pages/{home}"), 409, "home_page", null),
            ("the home page moved", () => A.Post($"/pages/{home}/move", """{ "parentId": null }"""), 400, "home_page", null),
            ("a bad document", () => A.Post($"/sites/{siteId}/pages", """{ "title": "x", "document": { "version": 2, "blocks": [] } }"""), 400, "invalid_document", "document"),
            ("an unknown template", () => A.Post($"/sites/{siteId}/pages", """{ "title": "x", "template": "nope" }"""), 400, "invalid", "template"),
            ("the home page not published", () => A.Post($"/sites/{siteId}/bundle", """{ "publish": [] }"""), 409, "home_not_published", null),
            ("a missing version", () => A.Get($"/versions/{Missing}"), 404, "not_found", null),
            ("a bad redirect", () => A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/", "toPath": "/x" }"""), 400, "invalid", "fromPath"),
            ("a missing submission", () => A.Patch($"/submissions/{Missing}", """{ "status": "read" }"""), 404, "not_found", null),
        };
        foreach (var (label, run, status, code, field) in cases)
        {
            var res = await run();
            Assert.Equal((label, status, code, field), (label, res.Status, res.Code, res.Field));
            Assert.False(string.IsNullOrEmpty(res.Body!["error"]!.GetValue<string>()));
            Assert.Contains("application/json", res.Header("Content-Type"));
        }
    }

    // ------------------------------------------------------------------ 2. paging

    [SkippableFact]
    public async Task T2_every_list_takes_page_and_size_and_answers_items_total_anything_else_is_400_invalid_never_clamped()
    {
        await Start();
        var site = await A.Site();
        var id = Id(site);
        var lists = new[] { "/sites", $"/sites/{id}/pages", $"/sites/{id}/versions", $"/sites/{id}/menus", $"/sites/{id}/forms", $"/sites/{id}/media", $"/sites/{id}/redirects" };
        foreach (var path in lists)
        {
            var ok = await A.Get(path);
            Assert.Equal((path, 200), (path, ok.Status));
            Assert.Equal(new[] { "items", "total" }, Keys(ok.Body!));
            foreach (var query in new[] { "page=0", "page=-1", "page=1.5", "page=a", "size=0", "size=101", "size=-5", "size=x" })
            {
                var bad = await A.Get($"{path}?{query}");
                Assert.Equal((path, query, 400, "invalid"), (path, query, bad.Status, bad.Code));
            }
            Assert.Equal(200, (await A.Get($"{path}?page=1&size=100")).Status);
            Assert.Empty((await A.Get($"{path}?page=999")).Items);
        }
        for (var i = 0; i < 25; i++) await A.Page(id, $$"""{ "title": "P{{i}}" }""");
        Assert.Equal(20, (await A.Get($"/sites/{id}/pages")).Items.Count);
        Assert.Equal(6, (await A.Get($"/sites/{id}/pages?page=2")).Items.Count);
        Assert.Equal(26, (await A.Get($"/sites/{id}/pages")).Body!["total"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------ 3. shapes

    [SkippableFact]
    public async Task T3_the_json_shapes_have_exactly_these_keys_ids_are_uppercase_ulids_and_times_utc_iso_text_nulls_are_kept()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var page = await A.Page(siteId, """{ "title": "About" }""");
        var menu = (await A.Post($"/sites/{siteId}/menus", """{ "name": "M", "items": [] }""")).Body!;
        var form = (await A.Post($"/sites/{siteId}/forms", """{ "name": "F", "fields": [{ "name": "a", "label": "A", "type": "text" }] }""")).Body!;
        var media = (await A.Upload(siteId, SiteTestHost.Png)).Body!;
        var redirect = (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/old", "toPath": "/new" }""")).Body!;
        var version = await A.Publish(siteId, [home, Id(page)]);
        await A.PostForm(Id(form), new() { ["a"] = "x" });
        var submission = (await A.Get($"/forms/{Id(form)}/submissions")).Items[0]!;
        var summary = (await A.Get($"/sites/{siteId}/pages")).Items[0]!;
        Assert.Equal(Sorted("activeVersionId", "baseUrl", "consent", "createdAt", "dataCollections", "description", "faviconMediaId", "footer", "footerMenuId", "footerText", "header", "headerMenuId", "hosts", "homePageId", "id", "indexable", "isolateHost", "language", "logoMediaId", "maintenance", "mediaFolder", "mediaFolderResolved", "name", "packWarnings", "pageCount", "pathPrefix", "rebuildNeeded", "revision", "scripts", "scriptsShareConsole", "sharesConsoleAddress", "theme", "themeId", "themeScheme", "themeScripts", "themeVersion", "title", "updatedAt", "url"), Keys((await A.Get($"/sites/{siteId}")).Body!));
        Assert.Equal(Sorted("childCount", "id", "itemCollection", "kind", "layout", "parentId", "path", "position", "publishedAt", "siteId", "slug", "state", "title", "updatedAt", "updatedBy"), Keys(summary));
        var fullPage = (await A.Get($"/pages/{Id(page)}")).Body!;
        Assert.Equal(Sorted("childCount", "createdAt", "createdBy", "document", "footer", "header", "id", "inSitemap", "itemCollection", "kind", "layout", "parentId", "path", "position", "publishedAt", "publishedRevision", "revision", "seo", "siteId", "slug", "state", "title", "updatedAt", "updatedBy"), Keys(fullPage));
        Assert.Equal(Sorted("canonicalUrl", "description", "noindex", "ogImageMediaId", "title"), Keys(fullPage["seo"]!));
        Assert.Equal(Sorted("active", "createdAt", "createdBy", "engineVersion", "fileCount", "id", "note", "number", "routes", "siteId", "siteRevision", "warnings"), Keys(version));
        Assert.Equal(Sorted("id", "items", "name", "siteId", "updatedAt"), Keys(menu));
        Assert.Equal(Sorted("consentLabel", "errorMessage", "fields", "id", "moderation", "name", "newCount", "notify", "publicFields", "retentionDays", "siteId", "submissionCount", "submitLabel", "successMessage", "updatedAt"), Keys(form));
        Assert.Equal(Sorted("createdAt", "data", "formId", "id", "pagePath", "status"), Keys(submission));
        Assert.Equal(Sorted("alt", "createdAt", "createdBy", "decorative", "etag", "height", "id", "mime", "name", "path", "siteId", "size", "status", "url", "width"), Keys(media));
        Assert.Equal(Sorted("auto", "createdAt", "fromPath", "id", "siteId", "toPath"), Keys(redirect));
        foreach (var id in new[] { siteId, home, Id(page), Id(menu), Id(form), Id(media), Id(redirect), Id(version), Id(submission) }) Assert.Matches(Ulid, id);
        foreach (var t in new[] { Id(site, "createdAt"), Id(page, "updatedAt"), Id(version, "createdAt"), Id(media, "createdAt"), Id(redirect, "createdAt"), Id(submission, "createdAt") }) Assert.Matches(Iso, t);
        // nulls are kept, not dropped
        Assert.Null(site["logoMediaId"]);
        Assert.True(site.AsObject().ContainsKey("logoMediaId"));
        Assert.Null(summary["parentId"]);
        Assert.Matches(Iso, summary["publishedAt"]!.GetValue<string>());
        var draft = await A.Page(siteId, """{ "title": "Draft" }""");
        Assert.Null(draft["publishedAt"]);
        Assert.Null(draft["publishedRevision"]);
        Assert.Equal("draft", draft["state"]!.GetValue<string>());
        Assert.Equal($"/api/qd/site/public/media/{Id(media)}/pic.png", media["url"]!.GetValue<string>());
        Assert.True(version["routes"].Same($$"""[{ "pageId": "{{home}}", "path": "/" }, { "pageId": "{{Id(page)}}", "path": "/about" }]"""));
        Assert.True((await A.Get("/stats")).Body.Same("""{ "sites": 1, "pages": 3, "newSubmissions": 1 }"""));
    }

    [SkippableFact]
    public async Task T3b_status_codes_of_the_actions_creates_201_publish_and_versions_201_reads_and_updates_200_move_activate_restore_bundle_200_deletes_204()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var page = await A.Page(siteId, """{ "title": "P" }""");
        var pageId = Id(page);
        Assert.Equal(201, (await A.Post("/sites", """{ "name": "Two", "pathPrefix": "/two" }""")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/pages", """{ "title": "Q" }""")).Status);
        Assert.Equal(201, (await A.Post($"/pages/{pageId}/duplicate")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/menus", """{ "name": "M", "items": [] }""")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/forms", """{ "name": "F", "fields": [{ "name": "a", "label": "A", "type": "text" }] }""")).Status);
        Assert.Equal(201, (await A.Upload(siteId, SiteTestHost.Png)).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/a", "toPath": "/b" }""")).Status);
        Assert.Equal(201, (await A.TryPublish(siteId, [home, pageId])).Status);
        Assert.Equal(200, (await A.Put($"/pages/{pageId}", """{ "revision": 1, "title": "P2" }""")).Status);
        Assert.Equal(200, (await A.Post($"/pages/{pageId}/move", """{ "parentId": null, "position": 0 }""")).Status);
        Assert.Equal(200, (await A.Post($"/pages/{pageId}/revisions/1/restore")).Status);
        Assert.Equal(200, (await A.Post($"/sites/{siteId}/bundle", """{ "draft": true }""")).Status);
        var v = (await A.Get($"/sites/{siteId}/versions")).Items[0]!;
        Assert.Equal(200, (await A.Post($"/versions/{Id(v)}/activate")).Status);
        Assert.Equal(409, (await A.Delete($"/pages/{pageId}")).Status); // published
        Assert.Equal(204, (await A.Delete($"/sites/{siteId}")).Status);
    }

    // ------------------------------------------------------------------ 4. publishing

    [SkippableFact]
    public async Task T4_the_stamp_is_a_sha256_hex_of_the_bundle_a_different_stamp_is_409_stale_field_stamp()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var page = await A.Page(siteId, $$"""{ "title": "About", "document": {{Doc(("t", "Hello"))}} }""");
        var ids = new[] { home, Id(page) };
        var made = await A.BundleOf(siteId, ids);
        var bundle = made["bundle"]!;
        Assert.Matches("^[0-9a-f]{64}$", made["stamp"]!.GetValue<string>());
        Assert.Equal(Sorted("collections", "engine", "forms", "media", "menus", "pages", "parts", "site"), Keys(bundle));
        Assert.Equal(Sorted("baseUrl", "basePath", "description", "faviconMediaId", "flows", "footer", "footerMenuId", "footerText", "header", "headerMenuId", "homePageId", "id", "indexable", "language", "logoMediaId", "name", "theme", "title"), Keys(bundle["site"]!));
        Assert.Equal(new[] { "document", "footer", "header", "id", "inSitemap", "itemCollection", "kind", "layout", "path", "seo", "title", "updatedAt" }, Keys(bundle["pages"]![0]!));
        var (files, routes) = Build(bundle);
        var stale = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = new string('f', 64), ["publish"] = JsonNode.Parse(Json(ids)), ["files"] = files, ["routes"] = routes });
        Assert.Equal(Res.Err(409, "stale", "stamp"), stale.Error);
        var (files2, routes2) = Build(bundle);
        var client = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = JsonNode.Parse(Json(ids)), ["files"] = files2, ["routes"] = routes2 });
        Assert.Equal((201, 1), (client.Status, client.Body!["number"]!.GetValue<int>()));
        // the same build again (a publish with no pages): same files, same routes
        var again = await A.Publish(siteId);
        Assert.Equal(client.Body["fileCount"]!.GetValue<int>(), again["fileCount"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(client.Body["routes"], again["routes"]));
        Assert.Equal(201, (await A.TryPublish(siteId)).Status);
    }

    [SkippableFact]
    public async Task T4b_the_build_checks_give_400_invalid_build_2500_files_paths_content_types_status_only_404_on_404_every_route_has_a_file()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var made = await A.BundleOf(siteId, [home]);
        var stamp = made["stamp"]!.GetValue<string>();
        Task<Res> Up(Action<JsonArray, JsonArray> change)
        {
            var (files, routes) = Build(made["bundle"]!);
            change(files, routes);
            return A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = stamp, ["publish"] = JsonNode.Parse(Json(home)), ["files"] = files, ["routes"] = routes });
        }
        static JsonObject File(string path, string type = "text/plain", int? status = null)
        {
            var o = new JsonObject { ["path"] = path, ["contentType"] = type, ["content"] = "x" };
            if (status != null) o["status"] = status;
            return o;
        }
        var bad = new List<(string Label, Action<JsonArray, JsonArray> Change)>
        {
            ("2501 files", (f, _) => { for (var i = 0; i < 2501; i++) f.Add(File($"/f{i}")); }),
            ("a path with ..", (f, _) => f.Add(File("/a/../b"))),
            ("a path with //", (f, _) => f.Add(File("/a//b"))),
            ("a path without a slash", (f, _) => f.Add(File("a"))),
            ("a path with a space", (f, _) => f.Add(File("/a b"))),
            ("a content type that is not allowed", (f, _) => f.Add(File("/a.js", "application/javascript"))),
            ("a status on /about", (f, _) => f.Add(File("/about", "text/html", 404))),
            ("a status that is not 404", (f, _) => f.First(x => x!["path"]!.GetValue<string>() == "/404")!["status"] = 410),
        };
        foreach (var (label, change) in bad)
        {
            var res = await Up(change);
            Assert.Equal((label, 400, "invalid_build"), (label, res.Status, res.Code));
        }
        var noFile = await Up((f, _) =>
        {
            var root = f.First(x => x!["path"]!.GetValue<string>() == "/")!;
            f.Remove(root);
        });
        Assert.Equal((400, "invalid_build"), (noFile.Status, noFile.Code));
        Assert.Equal(201, (await Up((_, _) => { })).Status);
    }

    [SkippableFact]
    public async Task T4c_automatic_redirects_old_to_new_when_a_page_path_changes_a_live_path_loses_its_redirect_deleting_the_active_version_is_409()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var page = await A.Page(siteId, """{ "title": "About" }""");
        var v1 = await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "slug": "team" }""");
        var v2 = await A.Publish(siteId, [Id(page)]);
        var redirects = (await A.Get($"/sites/{siteId}/redirects")).Items;
        Assert.Single(redirects);
        Assert.Equal(("/about", "/team", true), (redirects[0]!["fromPath"]!.GetValue<string>(), redirects[0]!["toPath"]!.GetValue<string>(), redirects[0]!["auto"]!.GetValue<bool>()));
        var active = await A.Delete($"/versions/{Id(v2)}");
        Assert.Equal((409, "active_version"), (active.Status, active.Code));
        Assert.Equal(204, (await A.Delete($"/versions/{Id(v1)}")).Status);
        // activating changes what visitors see, not the pages
        Assert.Equal("/team", (await A.Get($"/pages/{Id(page)}")).Body!["path"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task T4d_render_on_the_client_publish_is_409_render_on_client()
    {
        await Start();
        var site = await A.Site();
        var res = await A.Post($"/sites/{Id(site)}/publish", $$"""{ "publish": [{{Json(Id(site, "homePageId"))[1..^1]}}] }""");
        Assert.Equal((409, "render_on_client"), (res.Status, res.Code));
        Assert.Equal("client", (await A.Get("/info")).Body!["render"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task T4e_uses_deleting_what_is_in_use_is_409_in_use_with_usage_pages_siteFields()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var media = (await A.Upload(siteId, SiteTestHost.Png)).Body!;
        var form = (await A.Post($"/sites/{siteId}/forms", """{ "name": "F", "fields": [{ "name": "a", "label": "A", "type": "text" }] }""")).Body!;
        var page = await A.Page(siteId, $$"""{ "title": "Uses", "slug": "uses", "document": {{DocOf(ImageBlock("i", Id(media)), FormBlock("f", Id(form)))}} }""");
        await A.Put($"/sites/{siteId}", $$"""{ "logoMediaId": "{{Id(media)}}" }""");
        var m = await A.Delete($"/media/{Id(media)}");
        Assert.Equal((409, "in_use"), (m.Status, m.Code));
        Assert.True(m.Body!["usage"].Same($$"""{ "pages": [{ "id": "{{Id(page)}}", "title": "Uses", "path": "/uses" }], "parts": [], "siteFields": ["logoMediaId"] }"""));
        var f = await A.Delete($"/forms/{Id(form)}");
        Assert.Equal((409, "in_use"), (f.Status, f.Code));
        Assert.True(f.Body!["usage"]!["pages"].Same($$"""[{ "id": "{{Id(page)}}", "title": "Uses", "path": "/uses" }]"""));
        var menu = (await A.Post($"/sites/{siteId}/menus", """{ "name": "M", "items": [] }""")).Body!;
        await A.Put($"/sites/{siteId}", $$"""{ "headerMenuId": "{{Id(menu)}}" }""");
        var gone = await A.Delete($"/menus/{Id(menu)}");
        Assert.Equal("in_use", gone.Code);
        Assert.True(gone.Body!["usage"].Same("""{ "pages": [], "parts": [], "siteFields": ["headerMenuId"] }"""));
    }

    // ------------------------------------------------------------------ 5. serving

    [SkippableFact]
    public async Task T5_serving_the_headers_200_301_304_404_the_redirect_target_and_the_cache_rules()
    {
        await Start();
        var site = await A.Site("""{ "hosts": ["demo.example.com"] }""");
        var siteId = Id(site);
        var page = await A.Page(siteId, """{ "title": "About", "slug": "about" }""");
        await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        Task<Res> Get(string path, Action<HttpRequestMessage>? configure = null) => A.Fetch(path, "demo.example.com", null, configure);
        var home = await Get("/demo");
        Assert.Equal(200, home.Status);
        Assert.Equal(SiteTestHost.Csp, home.Header("Content-Security-Policy"));
        Assert.Equal("nosniff", home.Header("X-Content-Type-Options"));
        Assert.Equal("strict-origin-when-cross-origin", home.Header("Referrer-Policy"));
        Assert.Equal("public, max-age=60", home.Header("Cache-Control"));
        var etag = home.Header("ETag");
        Assert.False(string.IsNullOrEmpty(etag));
        Assert.Equal(304, (await Get("/demo", r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);
        var css = Regex.Match(home.Text, "href=\"(/demo/assets/[^\"]+)\"").Groups[1].Value;
        // the hand-made stylesheet has no hash in its name: ordinary cache seconds, immutable only for a checked hash
        Assert.Equal("public, max-age=60", (await Get(css)).Header("Cache-Control"));
        // a trailing slash: 301 to the path without it, the query string kept
        var slash = await Get("/demo/about/?a=1");
        Assert.Equal((301, "/demo/about?a=1"), (slash.Status, slash.Location));
        // an unknown path: the version's /404 file, status 404, the same headers
        var missing = await Get("/demo/nope");
        Assert.Equal((404, SiteTestHost.Csp), (missing.Status, missing.Header("Content-Security-Policy")));
        // never /api, /ws or /qd
        Assert.NotEqual(SiteTestHost.Csp, (await Get("/api/qd/nothing-here")).Header("Content-Security-Policy"));
        // GET and HEAD only
        var post = await A.Fetch("/demo/about", "demo.example.com", HttpMethod.Post, r => r.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.NotEqual(SiteTestHost.Csp, post.Header("Content-Security-Policy"));
        // a redirect: 301 to the prefix + target; an external target as it is
        await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/old", "toPath": "/about" }""");
        await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/away", "toPath": "https://example.com/x" }""");
        var old = await Get("/demo/old");
        Assert.Equal((301, "/demo/about"), (old.Status, old.Location));
        Assert.Equal("https://example.com/x", (await Get("/demo/away")).Location);
    }

    [SkippableFact]
    public async Task T5b_choosing_the_site_the_host_listing_site_wins_then_the_longest_prefix_a_site_with_no_prefix_and_no_hosts_answers_its_own_404_for_what_no_route_serves()
    {
        await Start();
        var one = await A.Site("""{ "name": "Plain", "pathPrefix": "" }""");
        await A.Publish(Id(one), [Id(one, "homePageId")]);
        Assert.Equal(200, (await A.Fetch("/")).Status);
        // a root site has the server's not-found handler answer its own 404 page (it still hands the request on first, so a route of another plugin can serve it)
        var unknown = await A.Fetch("/unknown-path");
        Assert.Equal((404, SiteTestHost.Csp), (unknown.Status, unknown.Header("Content-Security-Policy")));
        // the same prefix as another site is a conflict when either has no hosts; another prefix is fine, and the site listing the host wins
        Assert.Equal("address_taken", (await A.Post("/sites", """{ "name": "Clash", "pathPrefix": "", "hosts": ["demo.example.com"] }""")).Code);
        var hosted = await A.Site("""{ "name": "Hosted", "pathPrefix": "/x", "hosts": ["demo.example.com"] }""");
        await A.Publish(Id(hosted), [Id(hosted, "homePageId")]);
        var res = await A.Fetch("/x/unknown-path", "demo.example.com");
        Assert.Equal((404, SiteTestHost.Csp), (res.Status, res.Header("Content-Security-Policy")));
        Assert.Equal("Hosted", Regex.Match((await A.Fetch("/x", "demo.example.com")).Text, "<title>([^<]*)</title>").Groups[1].Value);
        // for other hosts the plain site has no /x: it answers its own 404 (after every route)
        Assert.Equal(404, (await A.Fetch("/x")).Status);
    }

    // ------------------------------------------------------------------ 6. public routes

    [SkippableFact]
    public async Task T6_uploads_type_by_magic_bytes_415_for_the_rest_alt_required_for_images_the_public_file_has_the_spec_headers()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var png = await A.Upload(siteId, SiteTestHost.Png, "x.bin", new() { ["alt"] = "ok" });
        Assert.Equal((201, "image/png", "x.png"), (png.Status, png.Body!["mime"]!.GetValue<string>(), png.Body["name"]!.GetValue<string>()));
        // an SVG is a media type now, checked by the engine's svgProblem: a bare <svg/> has no namespace, a hostile one has a script
        var svg = await A.Upload(siteId, System.Text.Encoding.UTF8.GetBytes("<svg/>"), "a.svg", new() { ["alt"] = "x" });
        Assert.Equal((400, "unsafe_svg"), (svg.Status, svg.Code));
        var html = await A.Upload(siteId, System.Text.Encoding.UTF8.GetBytes("<html></html>"), "a.png", new() { ["alt"] = "x" });
        Assert.Equal((415, "unsupported_type"), (html.Status, html.Code));
        var noAlt = await A.Upload(siteId, SiteTestHost.Png, "a.png", new());
        Assert.Equal((400, "alt"), (noAlt.Status, noAlt.Field));
        var file = await A.Fetch(png.Body["url"]!.GetValue<string>());
        Assert.Equal("public, max-age=300", file.Header("Cache-Control"));
        Assert.Equal("nosniff", file.Header("X-Content-Type-Options"));
        Assert.Equal("default-src 'none'; sandbox", file.Header("Content-Security-Policy"));
    }

    [SkippableFact]
    public async Task T6b_form_posts_303_to_prefix_page_block_sent_or_error_json_mode_201_ok_or_the_error_the_honeypot_is_a_success()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var form = (await A.Post($"/sites/{siteId}/forms", """{ "name": "F", "fields": [{ "name": "email", "label": "Email", "type": "email", "required": true }, { "name": "ok", "label": "Ok", "type": "checkbox" }] }""")).Body!;
        var formId = Id(form);
        var page = await A.Page(siteId, $$"""{ "title": "Contact", "slug": "contact", "document": {{DocOf(FormBlock("form-1", formId))}} }""");
        await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        var sent = await A.PostForm(formId, new() { ["email"] = "a@b.co", ["_page"] = "/contact", ["_block"] = "form-1" });
        Assert.Equal((303, "/demo/contact#form-1-sent"), (sent.Status, sent.Location));
        var failed = await A.PostForm(formId, new() { ["email"] = "nope", ["_page"] = "/contact", ["_block"] = "form-1" });
        Assert.Equal((303, "/demo/contact#form-1-error"), (failed.Status, failed.Location));
        var elsewhere = await A.PostForm(formId, new() { ["email"] = "a@b.co", ["_page"] = "/not-a-page", ["_block"] = "!bad" });
        Assert.Equal((303, "/demo"), (elsewhere.Status, elsewhere.Location));
        Assert.True((await A.PostFormJson(formId, new() { ["email"] = "a@b.co" })).Body.Same("""{ "ok": true }"""));
        var invalid = await A.PostFormJson(formId, new() { ["email"] = "nope" });
        Assert.Equal(Res.Err(400, "invalid", "email"), invalid.Error);
        var missing = await A.PostFormJson(formId, new());
        Assert.Equal(Res.Err(400, "required", "email"), missing.Error);
        var spam = await A.PostFormJson(formId, new() { ["email"] = "x", ["website"] = "http://spam" });
        Assert.Equal(201, spam.Status);
        Assert.True(spam.Body.Same("""{ "ok": true }"""));
        var items = (await A.Get($"/forms/{formId}/submissions")).Items;
        Assert.Contains(items, s => s!["status"]!.GetValue<string>() == "new" && s["data"].Same("""{ "email": "a@b.co", "ok": false }"""));
        Assert.Contains(items, s => s!["status"]!.GetValue<string>() == "spam" && s["data"].Same("""{ "email": "x" }"""));
        Assert.Equal(404, (await A.PostForm(Missing, new())).Status);
    }

    [SkippableFact]
    public async Task T6c_the_rate_limit_more_than_submissionsPerHour_10_from_one_address_to_one_form_is_429_too_many_requests()
    {
        await Start();
        var site = await A.Site();
        var form = await A.Form(Id(site));
        for (var i = 0; i < 10; i++) Assert.Equal(201, (await A.PostFormJson(Id(form), new() { ["a"] = "x" })).Status);
        var limited = await A.PostFormJson(Id(form), new() { ["a"] = "x" });
        Assert.Equal((429, "too_many_requests"), (limited.Status, limited.Code));
    }

    // ------------------------------------------------------------------ 9. review fixes: redirects stay on this server, publish records what it built, build checks

    [SkippableFact]
    public async Task T9a_a_request_path_that_could_mean_another_host_is_never_redirected()
    {
        await Start();
        var site = await A.Site("""{ "name": "Plain", "pathPrefix": "" }""");
        await A.Publish(Id(site), [Id(site, "homePageId")]);
        foreach (var path in new[] { "//evil.com/", "/\\evil.com/", "///evil.com//", "/%5Cevil.com/", "/%2F%2Fevil.com/", "/%2f%5cevil.com/", "/a%5Cb/", "/%01x/", "//evil.com", "/%ZZ/" })
        {
            var res = await A.Fetch(path);
            Assert.False(res.Status is 301 or 302 or 303, path);
            Assert.Null(res.Location);
        }
        // a hosted site answers its own 404 (with the CSP) instead of passing the request on
        var hosted = await A.Site("""{ "name": "Hosted", "pathPrefix": "/h", "hosts": ["demo.example.com"] }""");
        await A.Publish(Id(hosted), [Id(hosted, "homePageId")]);
        foreach (var path in new[] { "/h/%5Cevil.com/", "/h/a%5Cb/" })
        {
            var res = await A.Fetch(path, "demo.example.com");
            Assert.Equal((path, 404, null, SiteTestHost.Csp), (path, res.Status, res.Location, res.Header("Content-Security-Policy")));
        }
        // the normal case is still a 301 to one slash and a name
        var ok = await A.Fetch("/h/x/", "demo.example.com");
        Assert.Equal((301, "/h/x"), (ok.Status, ok.Location));
    }

    [SkippableFact]
    public async Task T9b_every_Location_of_an_internal_target_stays_on_this_server_a_bad_toPath_is_400_and_is_never_followed()
    {
        await Start();
        var site = await A.Site("""{ "name": "Plain", "pathPrefix": "" }""");
        var siteId = Id(site);
        await A.Publish(siteId, [Id(site, "homePageId")]);
        foreach (var toPath in new[] { "/\\evil.com", "//evil.com", "/a//b", "/a\\b", "/a\tb", "/a b", "/a\u0001b", "/a\u007fb", "evil.com", "javascript:alert(1)", "" })
        {
            var res = await A.Post($"/sites/{siteId}/redirects", new JsonObject { ["fromPath"] = "/old", ["toPath"] = toPath });
            Assert.Equal((System.Text.Json.JsonSerializer.Serialize(toPath), 400, "toPath"), (System.Text.Json.JsonSerializer.Serialize(toPath), res.Status, res.Field));
        }
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/ok", "toPath": "/new?x=1#top" }""")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/ext", "toPath": "https://example.com/x" }""")).Status);
        // a row written behind the API's back (an old version of the plugin, a restored backup) is still not followed
        await H.Service.Store.SaveRedirectAsync(new RedirectRecord(SiteIds.NewId(), siteId, "/bad", "//evil.com", false, SiteIds.Iso(DateTimeOffset.UtcNow)));
        var bad = await A.Fetch("/bad");
        Assert.Equal((false, null), (bad.Status == 301, bad.Location));
        Assert.Equal("/new?x=1#top", (await A.Fetch("/ok")).Location);
        Assert.Equal("https://example.com/x", (await A.Fetch("/ext")).Location);
        // the form redirect: prefix + a path of the live version, else the root
        var form = await A.Form(siteId);
        var res2 = await A.PostForm(Id(form), new() { ["a"] = "x", ["_page"] = "//evil.com", ["_block"] = "b1" });
        Assert.Equal((303, "/#b1-sent"), (res2.Status, res2.Location));
    }

    [SkippableFact]
    public async Task T9c_a_publish_records_the_revisions_it_built_from_a_page_saved_while_the_publish_runs_is_changed_not_published()
    {
        await Start(spy: true);
        var site = await A.Site();
        var siteId = Id(site);
        var page = await A.Page(siteId, $$"""{ "title": "About", "slug": "about", "document": {{Doc(("t1", "Old text"))}} }""");
        var pageId = Id(page);
        var revision = page["revision"]!.GetValue<int>();
        var saved = false;
        H.Spy!.Before["CommitPublishAsync"] = async _ =>
        {
            if (saved) return;
            saved = true;
            var put = await A.Put($"/pages/{pageId}", $$"""{ "revision": {{revision}}, "document": {{Doc(("t1", "New text"))}} }""");
            Assert.Equal(200, put.Status);
        };
        await A.Publish(siteId, [Id(site, "homePageId"), pageId]);
        H.Spy.Before.Clear();
        var after = (await A.Get($"/pages/{pageId}")).Body!;
        Assert.Equal(("changed", revision, revision + 1), (after["state"]!.GetValue<string>(), after["publishedRevision"]!.GetValue<int>(), after["revision"]!.GetValue<int>()));
        var live = await A.Fetch("/demo/about");
        Assert.Contains("Old text", live.Text);
        Assert.DoesNotContain("New text", live.Text);
        await A.Publish(siteId, [pageId]);
        Assert.Contains("New text", (await A.Fetch("/demo/about")).Text);
        var final = (await A.Get($"/pages/{pageId}")).Body!;
        Assert.Equal(("published", revision + 1), (final["state"]!.GetValue<string>(), final["publishedRevision"]!.GetValue<int>()));
    }

    [SkippableFact]
    public async Task T9d_an_uploaded_build_is_checked_the_content_type_is_the_one_the_path_implies_and_the_html_has_no_script_http_equiv_base_javascript_address_or_foreign_iframe()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var home = Id(site, "homePageId");
        var made = await A.BundleOf(siteId, [home]);
        var stamp = made["stamp"]!.GetValue<string>();
        Task<Res> Upload(Action<JsonArray> change)
        {
            var (files, routes) = Build(made["bundle"]!);
            change(files);
            return A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = stamp, ["publish"] = JsonNode.Parse(Json(home)), ["files"] = files, ["routes"] = routes });
        }
        Action<JsonArray> WithHome(string extra) => files =>
        {
            var root = files.First(f => f!["path"]!.GetValue<string>() == "/")!;
            root["content"] = root["content"]!.GetValue<string>().Replace("</body>", extra + "</body>");
        };
        Action<JsonArray> Add(string path, string type, string content) => files => files.Add(new JsonObject { ["path"] = path, ["contentType"] = type, ["content"] = content });
        var refused = new List<(string Label, Action<JsonArray> Change)>
        {
            ("a page as text/plain", files => files.First(f => f!["path"]!.GetValue<string>() == "/")!["contentType"] = "text/plain"),
            ("a .css as text/html", Add("/assets/a.css", "text/html", "a{}")),
            ("a .txt as text/css", Add("/x.txt", "text/css", "x")),
            ("an .xml as text/plain", Add("/x.xml", "text/plain", "<a/>")),
            ("a file with another extension", Add("/x.png", "text/plain", "x")),
            ("a file with a dot in a page path", Add("/a.b", "text/html", "x")),
            ("<script", WithHome("<script>alert(1)</script>")),
            ("<SCRIPT upper case", WithHome("<SCRIPT src=/x.js></SCRIPT>")),
            ("http-equiv", WithHome("<meta http-equiv=\"refresh\" content=\"0;url=https://evil.com\">")),
            ("<base", WithHome("<base href=\"https://evil.com/\">")),
            ("javascript: address", WithHome("<a href=\"JavaScript:alert(1)\">x</a>")),
            ("javascript: unquoted", WithHome("<a href=javascript:alert(1)>x</a>")),
            ("an iframe on another host", WithHome("<iframe src=\"https://evil.com/x\"></iframe>")),
            ("an iframe without src", WithHome("<iframe></iframe>")),
            ("an iframe on a look-alike host", WithHome("<iframe src=\"https://www.youtube-nocookie.com.evil.com/x\"></iframe>")),
        };
        foreach (var (label, change) in refused)
        {
            var res = await Upload(change);
            Assert.Equal((label, 400, "invalid_build"), (label, res.Status, res.Code));
        }
        // the video hosts, text that merely names these things, and the engine's own files are fine
        var fine = WithHome("<iframe src=\"https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ\"></iframe><iframe src=\"https://player.vimeo.com/video/1\"></iframe><p>about &lt;script&gt; and javascript: in text</p>");
        Assert.Equal(201, (await Upload(fine)).Status);
    }

    [SkippableFact]
    public async Task T9e_a_form_export_has_the_consent_column_only_when_the_form_asks_for_consent_the_rate_limit_counts_and_saves_in_one_step()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var plain = await A.Form(siteId, null, "Plain");
        var consent = await A.Form(siteId, """{ "consentLabel": "I agree" }""", "Consent");
        await A.PostForm(Id(plain), new() { ["a"] = "x" });
        await A.PostForm(Id(consent), new() { ["a"] = "x", ["_consent"] = "on" });
        async Task<string> Header(string id) => (await A.Get($"/forms/{id}/submissions/export")).Text.Split("\r\n")[0];
        Assert.Equal("id,createdAt,status,pagePath,a", await Header(Id(plain)));
        Assert.Equal("id,createdAt,status,pagePath,a,_consent", await Header(Id(consent)));
        // 25 posts at once: exactly submissionsPerHour (10) are stored, the rest are 429
        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => A.PostFormJson(Id(plain), new() { ["a"] = "y" })));
        Assert.Equal(9, results.Count(r => r.Status == 201)); // one was already stored above
        Assert.Equal(16, results.Count(r => r.Status == 429));
    }

    // ------------------------------------------------------------------ 10. porter findings (CHOICES.md)

    [SkippableFact]
    public async Task T10a_the_audit_entry_of_a_move_records_the_position_the_page_really_has_never_minus_1()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var p1 = await A.Page(siteId, """{ "title": "A" }""");
        var p2 = await A.Page(siteId, """{ "title": "B" }""");
        var p3 = await A.Page(siteId, """{ "title": "C" }""");
        var p4 = await A.Page(siteId, """{ "title": "D" }""");
        async Task<string> Position(string body, JsonNode page)
        {
            Assert.Equal(200, (await A.Post($"/pages/{Id(page)}/move", body)).Status);
            var entries = await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Event = "site.page.move", Limit = 1 });
            return Convert.ToString(entries[0].Properties!["position"], System.Globalization.CultureInfo.InvariantCulture)!;
        }
        Assert.Equal("0", await Position("""{ "parentId": null, "position": 0 }""", p4));
        Assert.Equal("2", await Position("""{ "parentId": null, "position": 2 }""", p4));
        Assert.Equal("4", await Position("""{ "parentId": null }""", p1)); // appended: the home page is a root page too, so the five root pages are 0..4
        Assert.Equal("4", await Position("""{ "parentId": null, "position": 100 }""", p2));
        Assert.Equal("0", await Position($$"""{ "parentId": "{{Id(p3)}}" }""", p1)); // the only child of C
        Assert.Equal("0", await Position($$"""{ "parentId": "{{Id(p3)}}", "position": 0 }""", p2));
    }

    [SkippableFact]
    public async Task T10b_a_move_or_a_rename_that_would_give_the_page_or_any_descendant_a_path_over_400_characters_is_400_path_too_long_nothing_changes()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        static string Slug(char c, int n = 100) => new(c, n);
        var m = await A.Page(siteId, $$"""{ "title": "M", "slug": "{{Slug('m')}}" }""");
        var x = await A.Page(siteId, $$"""{ "title": "X", "slug": "{{Slug('x')}}" }""");
        var y = await A.Page(siteId, $$"""{ "title": "Y", "slug": "{{Slug('y')}}", "parentId": "{{Id(x)}}" }""");
        await A.Page(siteId, $$"""{ "title": "Z", "slug": "{{Slug('z')}}", "parentId": "{{Id(y)}}" }"""); // /x/y/z = 302 characters
        var move = await A.Post($"/pages/{Id(x)}/move", $$"""{ "parentId": "{{Id(m)}}" }"""); // /m/x/y/z = 403
        Assert.Equal(Res.Err(400, "path_too_long", "parentId"), move.Error);
        Assert.Null((await A.Get($"/pages/{Id(x)}")).Body!["parentId"]);
        var a1 = await A.Page(siteId, """{ "title": "A", "slug": "a" }""");
        var b = await A.Page(siteId, $$"""{ "title": "B", "slug": "{{Slug('b')}}", "parentId": "{{Id(a1)}}" }""");
        var c = await A.Page(siteId, $$"""{ "title": "C", "slug": "{{Slug('c')}}", "parentId": "{{Id(b)}}" }""");
        await A.Page(siteId, $$"""{ "title": "D", "slug": "{{Slug('d')}}", "parentId": "{{Id(c)}}" }"""); // /a/b/c/d = 305
        var rename = await A.Put($"/pages/{Id(a1)}", $$"""{ "revision": {{a1["revision"]}}, "slug": "{{Slug('a')}}" }"""); // 404
        Assert.Equal(Res.Err(400, "path_too_long", "slug"), rename.Error);
        Assert.Equal("a", (await A.Get($"/pages/{Id(a1)}")).Body!["slug"]!.GetValue<string>());
        Assert.Equal(200, (await A.Put($"/pages/{Id(a1)}", $$"""{ "revision": {{a1["revision"]}}, "slug": "{{Slug('a', 90)}}" }""")).Status); // 395: fine
    }

    [SkippableFact]
    public async Task T10c_restoring_a_revision_whose_media_or_form_was_deleted_since_is_refused_400_invalid_document_with_the_errors_the_page_does_not_change()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var media = (await A.Upload(siteId, SiteTestHost.Png)).Body!;
        var form = await A.Form(siteId);
        var page = await A.Page(siteId, $$"""{ "title": "P", "document": {{DocOf(ImageBlock("i1", Id(media)), FormBlock("f1", Id(form)))}} }""");
        var revision = page["revision"]!.GetValue<int>();
        var saved = await A.Put($"/pages/{Id(page)}", $$"""{ "revision": {{revision}}, "document": {{Doc(("t1", "Plain"))}} }""");
        Assert.Equal(200, saved.Status);
        Assert.Equal(204, (await A.Delete($"/media/{Id(media)}")).Status);
        Assert.Equal(204, (await A.Delete($"/forms/{Id(form)}")).Status);
        var restore = await A.Post($"/pages/{Id(page)}/revisions/{revision}/restore");
        Assert.Equal((400, "invalid_document"), (restore.Status, restore.Code));
        Assert.Equal(["unknown_form", "unknown_media"], restore.Body!["errors"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Equal(saved["revision"]!.GetValue<int>(), (await A.Get($"/pages/{Id(page)}")).Body!["revision"]!.GetValue<int>());
        // a revision whose references are still there restores
        var okPage = await A.Page(siteId, $$"""{ "title": "Q", "document": {{Doc(("t1", "One"))}} }""");
        await A.Put($"/pages/{Id(okPage)}", $$"""{ "revision": {{okPage["revision"]}}, "document": {{Doc(("t1", "Two"))}} }""");
        Assert.Equal(200, (await A.Post($"/pages/{Id(okPage)}/revisions/1/restore")).Status);
    }

    [SkippableFact]
    public async Task T10d_publishing_a_site_that_does_not_exist_is_404_not_found_so_are_the_bundle_and_the_versions_upload()
    {
        await Start();
        foreach (var (path, body) in new[] { ($"/sites/{Missing}/publish", """{ "publish": [] }"""), ($"/sites/{Missing}/bundle", """{ "publish": [] }"""), ($"/sites/{Missing}/versions", """{ "stamp": "x", "files": [], "routes": [] }""") })
        {
            var res = await A.Post(path, body);
            Assert.Equal((path, 404, "not_found"), (path, res.Status, res.Code));
        }
        Assert.Equal(404, (await A.Post("/sites/not-an-id/publish", """{ "publish": [] }""")).Status);
    }

    [SkippableFact]
    public async Task T10e_an_uploaded_build_with_two_routes_for_one_page_or_for_one_path_is_400_invalid_build_field_routes()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var page = await A.Page(siteId, """{ "title": "About", "slug": "about" }""");
        var ids = new[] { Id(site, "homePageId"), Id(page) };
        var made = await A.BundleOf(siteId, ids);
        Task<Res> Up(Action<JsonArray> change)
        {
            var (files, routes) = Build(made["bundle"]!);
            change(routes);
            return A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = JsonNode.Parse(Json(ids)), ["files"] = files, ["routes"] = routes });
        }
        foreach (var change in new Action<JsonArray>[]
        {
            routes => routes.Add(routes[0]!.DeepClone()),
            routes => routes.Add(new JsonObject { ["pageId"] = Id(page), ["path"] = "/" }),
        })
        {
            var res = await Up(change);
            Assert.Equal(Res.Err(400, "invalid_build", "routes"), res.Error);
        }
        Assert.Equal(201, (await Up(_ => { })).Status);
    }

    [SkippableFact]
    public async Task T10f_creating_a_site_page_menu_form_or_media_record_with_an_id_that_exists_is_a_store_conflict_in_both_stores_http_409_conflict()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var store = H.Service.Store;
        await Assert.ThrowsAsync<SiteStoreConflictException>(async () => await store.SaveSiteAsync((await store.GetSiteAsync(siteId))!, true));
        var page = await A.Page(siteId, """{ "title": "P" }""");
        var pageRecord = (await store.GetPageAsync(Id(page)))!;
        await Assert.ThrowsAsync<SiteStoreConflictException>(async () => await store.SavePageAsync(pageRecord, true, null, 50));
        var menu = (await A.Post($"/sites/{siteId}/menus", """{ "name": "M", "items": [] }""")).Body!;
        await Assert.ThrowsAsync<SiteStoreConflictException>(async () => await store.SaveMenuAsync((await store.GetMenuAsync(Id(menu)))!, true));
        var form = await A.Form(siteId);
        await Assert.ThrowsAsync<SiteStoreConflictException>(async () => await store.SaveFormAsync((await store.GetFormAsync(Id(form)))!, true));
        var media = (await A.Upload(siteId, SiteTestHost.Png)).Body!;
        await Assert.ThrowsAsync<SiteStoreConflictException>(async () => await store.SaveMediaAsync((await store.GetMediaAsync(Id(media)))!, true));
        // the HTTP layer answers a store conflict as 409 conflict
        var result = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(SiteHttp.ErrorResult(new SiteStoreConflictException("site")));
        Assert.Equal(409, result.StatusCode);
        Assert.Equal("conflict", JsonNode.Parse(result.Content!)!["code"]!.GetValue<string>());
    }

    [SkippableFact]
    public async Task T10g_a_public_form_post_null_json_for_a_non_checkbox_field_is_empty_required_applies_an_optional_one_is_left_out_not_a_type_error()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var form = (await A.Post($"/sites/{siteId}/forms", """{ "name": "F", "fields": [{ "name": "name", "label": "Name", "type": "text", "required": true }, { "name": "note", "label": "Note", "type": "text" }] }""")).Body!;
        var required = await A.PostJsonBody(Id(form), """{ "name": null, "note": null }""");
        Assert.Equal(Res.Err(400, "required", "name"), required.Error);
        var ok = await A.PostJsonBody(Id(form), """{ "name": "Ann", "note": null }""");
        Assert.Equal(201, ok.Status);
        Assert.True((await A.Get($"/forms/{Id(form)}/submissions")).Items[0]!["data"].Same("""{ "name": "Ann" }"""));
        var notOne = await A.PostJsonBody(Id(form), """{ "name": ["a", "b"] }""");
        Assert.Equal((400, "name"), (notOne.Status, notOne.Field));
    }

    [SkippableFact]
    public async Task T10h_a_date_field_takes_a_real_calendar_date_yyyy_mm_dd()
    {
        await Start();
        var site = await A.Site();
        var form = (await A.Post($"/sites/{Id(site)}/forms", """{ "name": "F", "fields": [{ "name": "day", "label": "Day", "type": "date" }] }""")).Body!;
        foreach (var day in new[] { "2026-02-31", "2026-13-01", "2026-00-10", "2027-02-29", "2026-04-31", "2026-2-3", "20260203", "2026-02-03T00:00" })
        {
            var res = await A.PostFormJson(Id(form), new() { ["day"] = day });
            Assert.Equal((day, 400, "day"), (day, res.Status, res.Field));
        }
        foreach (var day in new[] { "2028-02-29", "2026-12-31", "2026-01-01" })
            Assert.Equal((day, 201), (day, (await A.PostFormJson(Id(form), new() { ["day"] = day })).Status));
    }

    // ------------------------------------------------------------------ 7. limits

    [SkippableFact]
    public void T7_the_limits_and_constants()
    {
        Assert.Equal((2000, 4, 20, 50, 30, 50, 2500, 20 * 1024 * 1024, 50, 64 * 1024), (SiteLimits.MaxPagesPerSite, SiteLimits.MaxDepth, SiteLimits.MaxHosts, SiteLimits.MaxMenuItems, SiteLimits.MaxFormFields, SiteLimits.MaxSelectOptions, SiteLimits.MaxBuildFiles, SiteLimits.MaxBuildBytes, SiteLimits.MaxRevisions, SiteLimits.MaxFormBodyBytes));
        Assert.Equal(["404", "api", "assets", "qd", "ws"], SiteConstants.ReservedRootSlugs.Order(StringComparer.Ordinal));
        Assert.Equal(["default", "narrow", "landing"], SiteConstants.PageLayouts);
        Assert.Equal(["new", "read", "approved", "rejected", "spam", "done"], SiteConstants.SubmissionStatuses);
    }
}

public sealed class SiteContractMemoryTests() : SiteContractTests(SiteStoreKind.Memory);

public sealed class SiteContractSqliteTests() : SiteContractTests(SiteStoreKind.Sqlite);
