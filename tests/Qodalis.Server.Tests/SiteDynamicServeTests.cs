using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The posts source of the Node tests (<c>site-dynamic.test.ts</c>): the collection <c>posts</c> with a key and the collection <c>plain</c> without one, a switch that makes it
/// fail and counted calls.
/// </summary>
public sealed class PostsSource : ISiteDataSourceLookup
{
    private int _rowCalls;
    private int _getCalls;

    public string Id => "fake";

    public string Label => "Fake";

    public volatile bool Down;

    public int RowCalls => Volatile.Read(ref _rowCalls);
    public int GetCalls => Volatile.Read(ref _getCalls);

    public List<SiteRow> Rows { get; set; } =
    [
        Post("Alpha", "alpha", 5, "2026-01-05", ["a", "x"], "Body **of** alpha"),
        Post("Bravo", "bravo", 4, "2026-01-04", ["b"]),
        Post("Charlie", "charlie", 3, "2026-01-03", ["a"]),
        Post("Delta", "delta", 2, "2026-01-02", []),
        Post("Echo <b>", "echo", "not a number", "2026-01-01", ["a"]),
    ];

    /// <summary>A raw row of the source: values of any type, plus a field nobody declared (it must never show).</summary>
    public static SiteRow Post(string title, string slug, object n, string date, string[] tags, string? body = null)
    {
        var row = new SiteRow { ["title"] = title, ["slug"] = slug, ["n"] = n, ["publishedAt"] = date, ["tags"] = tags.ToList(), ["secret"] = "hide-" + slug };
        if (body != null) row["body"] = body;
        return row;
    }

    public Task<IReadOnlyList<SiteCollection>> CollectionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SiteCollection>>(
    [
        new("posts", "Posts", "slug",
        [
            new("title", "Title", SiteFieldType.Text), new("slug", "Slug", SiteFieldType.Text), new("n", "N", SiteFieldType.Number), new("publishedAt", "Date", SiteFieldType.Date),
            new("tags", "Tags", SiteFieldType.List), new("body", "Body", SiteFieldType.Markdown),
        ]),
        new("plain", "Plain", null, [new("name", "Name", SiteFieldType.Text)]),
    ]);

    public Task<IReadOnlyList<SiteRow>> RowsAsync(string collection, int limit, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _rowCalls);
        if (Down) throw new InvalidOperationException("boom");
        IReadOnlyList<SiteRow> rows = collection == "posts" ? Rows.Take(limit).ToList() : [new SiteRow { ["name"] = "one" }];
        return Task.FromResult(rows);
    }

    public Task<SiteRow?> GetAsync(string collection, string key, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _getCalls);
        if (Down) throw new InvalidOperationException("boom");
        return Task.FromResult(collection == "posts" ? Rows.FirstOrDefault(r => r["slug"] as string == key) : null);
    }
}

/// <summary>
/// Dynamic data in the published sites (Node <c>site-dynamic.test.ts</c> parts 9.3 to 9.8, 12b, 12d and 12g, on both stores): documents checked with the collections, the bundle and
/// its stamp, and the files with regions filled for every request. This server never renders, so the files are hand-made with the markup the engine writes (the regions of the
/// spec); what the Node tests read in rendered output (<c>&lt;strong&gt;</c> of a markdown body) is read here in the text the server filled into the region.
/// </summary>
public abstract class SiteDynamicServeTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private PostsSource _posts = new();

    private async Task<string> StartDyn(int cache = 0, bool spy = false)
    {
        _posts = new PostsSource();
        await Start(o => o.DataCacheSeconds = cache, SiteDataHost.With(new SiteTestExplorer(), _posts), spy);
        var site = await A.Site();
        return Id(site);
    }

    private async Task Allow(string siteId, params string[] list)
    {
        var res = await A.Put($"/sites/{siteId}", new { dataCollections = list });
        Assert.Equal(200, res.Status);
    }

    private static JsonObject ListBlock(object? settings = null)
    {
        var s = new JsonObject { ["collection"] = "fake/posts", ["titleField"] = "title", ["layout"] = "list" };
        if (settings != null)
            foreach (var (k, v) in JsonSerializer.SerializeToNode(settings)!.AsObject().ToList())
            {
                s.Remove(k);
                s[k] = v?.DeepClone();
            }
        return new JsonObject { ["id"] = "l1", ["type"] = "data-list", ["settings"] = s };
    }

    private static JsonObject DocOfBlocks(params JsonNode[] blocks) => new() { ["version"] = 1, ["blocks"] = new JsonArray(blocks) };

    private async Task<JsonNode> NewPage(string siteId, object body)
    {
        var res = await A.Post($"/sites/{siteId}/pages", body);
        Assert.True(res.Status == 201, $"create page: {res.Status} {res.Text}");
        return res.Body!;
    }

    // ---------------------------------------------------------------- the files of a hand-made build

    /// <summary>JSON as the engine writes it inside a region: <c>-</c>, <c>&gt;</c> and <c>&lt;</c> escaped, so the JSON never holds <c>--&gt;</c>.</summary>
    private static string RegionJson(JsonNode node) => node.ToJsonString().Replace("-", "\\u002d").Replace(">", "\\u003e").Replace("<", "\\u003c");

    private static string ListRegion(JsonObject settings)
    {
        var sortField = settings["sortField"]?.GetValue<string>();
        var spec = new JsonObject
        {
            ["collection"] = settings["collection"]!.GetValue<string>(),
            ["filters"] = settings["filters"]?.DeepClone() ?? new JsonArray(),
            ["sort"] = string.IsNullOrEmpty(sortField) ? null : new JsonObject { ["field"] = sortField, ["dir"] = settings["sortDir"]?.GetValue<string>() ?? "asc" },
            ["size"] = settings["size"]?.DeepClone() ?? 10,
            ["paged"] = settings["paged"]?.DeepClone() ?? false,
            ["months"] = new JsonArray(),
            ["unavailable"] = "Unavailable",
        };
        var row = settings["linkTo"]?.GetValue<string>() == "item" ? "<li><a href=\"{{slug|seg}}\">{{title}}</a></li>" : "<li>{{title}}</li>";
        return $"<!--qs:list {RegionJson(spec)}--><ul><!--qs:each-->{row}<!--/qs:each--><!--qs:empty--><li>No rows</li><!--/qs:empty--></ul>"
               + "<!--qs:pager--><nav>page {{page}} of {{pages}}<a rel=\"prev\" href=\"{{prevUrl}}\">prev</a><a rel=\"next\" href=\"{{nextUrl}}\">next</a></nav><!--/qs:pager--><!--/qs:list-->";
    }

    /// <summary>The file of an ordinary page of the hand-made build: its title and a list region for each data-list block.</summary>
    private static string PageHtml(JsonNode page)
    {
        var body = new System.Text.StringBuilder($"<h1>{System.Net.WebUtility.HtmlEncode(page["title"]!.GetValue<string>())}</h1>");
        foreach (var block in page["document"]?["blocks"]?.AsArray() ?? [])
        {
            var type = block?["type"]?.GetValue<string>();
            if (type == "data-list") body.Append(ListRegion(block!["settings"]!.AsObject()));
        }
        return $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{System.Net.WebUtility.HtmlEncode(page["title"]!.GetValue<string>())}</title></head><body>{body}</body></html>";
    }

    /// <summary>The item file: starts with its marker and holds tokens of the row (<c>data-text</c> is <c>{{field|md}}</c>, rich text keeps its <c>{{tokens}}</c>).</summary>
    private static string ItemHtml(JsonNode page)
    {
        var body = new System.Text.StringBuilder();
        foreach (var block in page["document"]?["blocks"]?.AsArray() ?? [])
        {
            var settings = block?["settings"];
            switch (block?["type"]?.GetValue<string>())
            {
                case "data-text": body.Append($"<div>{{{{{settings!["field"]!.GetValue<string>()}|md}}}}</div>"); break;
                case "richText": body.Append($"<p>{settings!["body"]!.GetValue<string>()}</p>"); break;
            }
        }
        var marker = new JsonObject { ["collection"] = page["itemCollection"]!.GetValue<string>(), ["months"] = new JsonArray() };
        return $"<!--qs:item {RegionJson(marker)}--><!doctype html><html><head><meta charset=\"utf-8\"><title>{{{{title}}}}</title></head><body><h1>{{{{title}}}}</h1>{body}</body></html>";
    }

    /// <summary>The build of a bundle: the helper's files, with the regions of the data blocks and the item files (<c>&lt;parent&gt;/[key]</c>, routed by that path).</summary>
    private static (JsonArray Files, JsonArray Routes) DynBuild(JsonNode bundle)
    {
        var (files, routes) = Build(bundle);
        foreach (var page in bundle["pages"]!.AsArray())
        {
            var path = page!["path"]!.GetValue<string>();
            var item = page["kind"]?.GetValue<string>() == "item";
            var file = files.First(f => f!["path"]!.GetValue<string>() == path)!;
            var route = routes.First(r => r!["pageId"]!.GetValue<string>() == page["id"]!.GetValue<string>())!;
            if (item)
            {
                var address = SiteService.ItemAddress(path);
                file["path"] = address;
                file["content"] = ItemHtml(page);
                route["path"] = address;
            }
            else file["content"] = PageHtml(page);
        }
        return (files, routes);
    }

    private async Task<Res> TryDynPublish(string siteId, string[] publish, Action<JsonArray, JsonArray>? change = null)
    {
        var made = await A.BundleOf(siteId, publish);
        var (files, routes) = DynBuild(made["bundle"]!);
        change?.Invoke(files, routes);
        return await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(publish.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()), ["files"] = files, ["routes"] = routes });
    }

    private async Task DynPublish(string siteId, params string[] publish)
    {
        var res = await TryDynPublish(siteId, publish);
        Assert.True(res.Status == 201, $"publish: {res.Status} {res.Text}");
    }

    /// <summary>Home, a Blog with an item page under it, a list on the blog page that links to the items, published.</summary>
    private async Task<(string SiteId, string Home, string Blog, string Item)> BlogSite(int cache = 0, bool spy = false)
    {
        var siteId = await StartDyn(cache, spy);
        await Allow(siteId, "fake/posts");
        var site = await A.Get($"/sites/{siteId}");
        var home = site["homePageId"].GetValue<string>();
        var blog = await NewPage(siteId, new { title = "Blog", slug = "blog" });
        var item = await NewPage(siteId, new
        {
            title = "Post", slug = "post", parentId = Id(blog), kind = "item", itemCollection = "fake/posts",
            document = DocOfBlocks(new JsonObject { ["id"] = "r1", ["type"] = "richText", ["settings"] = new JsonObject { ["body"] = "Post {{title}}" } }),
        });
        var upd = await A.Put($"/pages/{Id(blog)}", new { revision = blog["revision"]!.GetValue<int>(), document = DocOfBlocks(ListBlock(new { linkTo = "item", itemPage = new { type = "page", pageId = Id(item) } })) });
        Assert.Equal(200, upd.Status);
        await DynPublish(siteId, home, Id(blog), Id(item));
        return (siteId, home, Id(blog), Id(item));
    }

    // ---------------------------------------------------------------- 9.3 .. 9.5

    [Fact]
    public async Task AFilledListPageGetsThePagePolicyLikeOtherPages_ItsEngineScriptIsListedInTheCsp()
    {
        var siteId = await StartDyn(0);
        await Allow(siteId, "fake/posts");
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        var page = await NewPage(siteId, new { title = "News", slug = "news", document = DocOfBlocks(ListBlock()) });
        var engine = (JsonObject)SiteService.CatalogNode()["engineScripts"]!["forms"]!;
        var address = engine["address"]!.GetValue<string>();
        var res = await TryDynPublish(siteId, [home, Id(page)], (files, _) =>
        {
            var file = files.First(f => f!["path"]!.GetValue<string>() == "/news")!;
            file["content"] = file["content"]!.GetValue<string>().Replace("</body>", $"<script src=\"/demo{address}\" defer></script></body>");
            files.Add(new JsonObject { ["path"] = address, ["contentType"] = "text/javascript", ["content"] = engine["body"]!.GetValue<string>() });
        });
        Assert.True(res.Status == 201, res.Text);
        var served = await A.Fetch("/demo/news");
        Assert.Equal(200, served.Status);
        Assert.Contains("Alpha", served.Text);
        Assert.Matches($@"script-src http://[^ ]+/demo{System.Text.RegularExpressions.Regex.Escape(address)};", served.Header("Content-Security-Policy")!);
    }

    [Fact]
    public async Task APagePolicyNamesTheRequestsOwnPlainHostWithItsPort()
    {
        var siteId = await StartDyn(0);
        await Allow(siteId, "fake/posts");
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        var page = await NewPage(siteId, new { title = "News", slug = "news", document = DocOfBlocks(ListBlock()) });
        var engine = (JsonObject)SiteService.CatalogNode()["engineScripts"]!["forms"]!;
        var address = engine["address"]!.GetValue<string>();
        var res = await TryDynPublish(siteId, [home, Id(page)], (files, _) =>
        {
            var file = files.First(f => f!["path"]!.GetValue<string>() == "/news")!;
            file["content"] = file["content"]!.GetValue<string>().Replace("</body>", $"<script src=\"/demo{address}\" defer></script></body>");
            files.Add(new JsonObject { ["path"] = address, ["contentType"] = "text/javascript", ["content"] = engine["body"]!.GetValue<string>() });
        });
        Assert.True(res.Status == 201, res.Text);
        // a plain host of a site without addresses is its own (the Host header itself, port included); a Host that is not plain never gets here through the host gate, and is replaced where it does (SiteRequestOriginTests)
        var plain = await A.Fetch("/demo/news", "a.example.com:8080");
        Assert.Contains("script-src http://a.example.com:8080/demo", plain.Header("Content-Security-Policy"));
    }

    [Fact]
    public async Task T9_3_a_list_region_is_filled_on_every_request_sort_filters_size_and_paging_cache_control_is_the_smaller_of_the_two_times_the_etag_is_of_the_filled_body_and_HEAD_has_no_body()
    {
        var siteId = await StartDyn(30);
        await Allow(siteId, "fake/posts");
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        var page = await NewPage(siteId, new { title = "News", slug = "news", document = DocOfBlocks(ListBlock(new { sortField = "n", sortDir = "desc", size = 2, paged = true, filters = new[] { new { field = "tags", op = "contains", value = "a" } } })) });
        await DynPublish(siteId, home, Id(page));
        var one = await A.Fetch("/demo/news");
        Assert.Equal(200, one.Status);
        Assert.Contains("Alpha", one.Text);
        Assert.Contains("Charlie", one.Text);
        Assert.DoesNotContain("Bravo", one.Text);
        Assert.DoesNotContain("hide-", one.Text);
        Assert.Equal("public, max-age=30", one.Header("Cache-Control"));
        Assert.Matches("text/html", one.Header("Content-Type"));
        Assert.Contains("default-src 'none'", one.Header("Content-Security-Policy"));
        var etag = one.Header("ETag")!;
        Assert.Matches("^\"[0-9a-f]{32}\"$", etag);
        var cached = await A.Fetch("/demo/news", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag));
        Assert.Equal(304, cached.Status);
        var two = await A.Fetch("/demo/news?p=2");
        Assert.Contains("Echo &lt;b&gt;", two.Text);
        Assert.DoesNotContain("Alpha", two.Text);
        Assert.NotEqual(etag, two.Header("ETag"));
        Assert.Contains("Echo &lt;b&gt;", (await A.Fetch("/demo/news?p=99")).Text);
        Assert.Contains("Alpha", (await A.Fetch("/demo/news?p=abc")).Text);
        // the pager's addresses are made from the request
        Assert.Contains("href=\"/demo/news?p=2\"", one.Text);
        var head = await A.Fetch("/demo/news", method: HttpMethod.Head);
        Assert.Equal((200, etag, ""), (head.Status, head.Header("ETag"), head.Text));
        // the rows are kept for dataCacheSeconds: no second fetch
        var calls = _posts.RowCalls;
        await A.Fetch("/demo/news");
        Assert.Equal(calls, _posts.RowCalls);
        // site:data-changed drops them
        await H.Host.Services.GetRequiredService<IQdEventBus>().PublishAsync(SiteDataConstants.DataChangedEvent, new Dictionary<string, object?> { ["source"] = "fake", ["collection"] = "posts" });
        await Task.Delay(100);
        _posts.Rows = [PostsSource.Post("Zulu", "zulu", 9, "2026-02-01", ["a"])];
        var fresh = await A.Fetch("/demo/news");
        Assert.Contains("Zulu", fresh.Text);
        Assert.DoesNotContain("Alpha", fresh.Text);
        // a page without regions keeps its plain headers
        Assert.Equal("public, max-age=60", (await A.Fetch("/demo/")).Header("Cache-Control"));
    }

    [Fact]
    public async Task T9_4_a_source_that_is_down_is_unavailable_in_a_list_region_200_and_a_collection_the_site_may_not_use_is_unavailable_whatever_the_file_says()
    {
        var siteId = await StartDyn();
        await Allow(siteId, "fake/posts");
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        var page = await NewPage(siteId, new { title = "News", slug = "news", document = DocOfBlocks(ListBlock()) });
        await DynPublish(siteId, home, Id(page));
        _posts.Down = true;
        var down = await A.Fetch("/demo/news");
        Assert.Equal(200, down.Status);
        Assert.Contains("qs-data-unavailable", down.Text);
        _posts.Down = false;
        Assert.Contains("Alpha", (await A.Fetch("/demo/news")).Text);
        // allowed no more: the published file still names it, the server does not give rows
        await A.Put($"/sites/{siteId}", new { dataCollections = Array.Empty<string>() });
        var denied = await A.Fetch("/demo/news");
        Assert.Equal(200, denied.Status);
        Assert.Contains("qs-data-unavailable", denied.Text);
        Assert.DoesNotContain("Alpha", denied.Text);
        // and a new publish is refused: the document names a collection the site may not use
        var again = await A.Post($"/sites/{siteId}/bundle", new { publish = new[] { Id(page) } });
        Assert.Equal((400, "invalid_document"), (again.Status, again.Code));
        Assert.Contains("unknown_collection", again.Body!["errors"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task T9_5_an_uploaded_build_with_a_region_for_a_collection_the_site_may_not_use_is_accepted_and_served_as_unavailable()
    {
        var siteId = await StartDyn();
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        const string region = "<!--qs:list {\"collection\":\"fake/posts\",\"filters\":[],\"sort\":null,\"size\":5,\"paged\":false,\"months\":[],\"unavailable\":\"nope\"}--><!--qs:each--><li>{{title}}</li><!--/qs:each--><!--/qs:list-->";
        var res = await TryDynPublish(siteId, [home], (files, _) =>
        {
            var file = files.First(f => f!["path"]!.GetValue<string>() == "/")!;
            file["content"] = file["content"]!.GetValue<string>().Replace("</body>", region + "</body>");
        });
        Assert.Equal(201, res.Status);
        var served = await A.Fetch("/demo");
        Assert.Contains("qs-data-unavailable", served.Text);
        Assert.Contains("nope", served.Text);
        Assert.DoesNotContain("Alpha", served.Text);
        await Allow(siteId, "fake/posts");
        Assert.Contains("<li>Alpha</li>", (await A.Fetch("/demo")).Text);
    }

    // ---------------------------------------------------------------- 9.6 .. 9.8

    [Fact]
    public async Task T9_6_item_pages_are_addressed_under_their_parent_the_item_file_with_its_row_a_static_child_wins_over_a_key_no_row_is_404_a_source_that_is_down_503_with_Retry_After_30()
    {
        var siteId = await StartDyn();
        await Allow(siteId, "fake/posts");
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        var blog = await NewPage(siteId, new { title = "Blog", slug = "blog" });
        var about = await NewPage(siteId, new { title = "About", slug = "about", parentId = Id(blog) });
        var item = await NewPage(siteId, new
        {
            title = "Post", slug = "post", parentId = Id(blog), kind = "item", itemCollection = "fake/posts",
            document = DocOfBlocks(new JsonObject { ["id"] = "t1", ["type"] = "data-text", ["settings"] = new JsonObject { ["field"] = "body" } }, new JsonObject { ["id"] = "r1", ["type"] = "richText", ["settings"] = new JsonObject { ["body"] = "Post {{title}} of {{publishedAt|date}}" } }),
        });
        item.AssertHolds("""{ "kind": "item", "itemCollection": "fake/posts", "path": "/blog/[key]" }""");
        await DynPublish(siteId, home, Id(blog), Id(about), Id(item));
        var ok = await A.Fetch("/demo/blog/alpha");
        Assert.Equal(200, ok.Status);
        Assert.Contains("<strong>of</strong>", ok.Text);
        Assert.Contains("Post Alpha of 5 January 2026", ok.Text);
        Assert.Equal("public, max-age=0", ok.Header("Cache-Control"));
        Assert.True(_posts.GetCalls > 0);
        Assert.Equal(404, (await A.Fetch("/demo/blog/none")).Status);
        // the parent page is a page of its own; the item page's slug is in no address
        Assert.Equal(200, (await A.Fetch("/demo/blog")).Status);
        Assert.Equal(301, (await A.Fetch("/demo/blog/")).Status);
        Assert.Equal(404, (await A.Fetch("/demo/post/alpha")).Status);
        Assert.Equal(200, (await A.Fetch("/demo/blog/about")).Status);
        // the item file itself is a template and never sent as it is
        Assert.Equal(404, (await A.Fetch("/demo/blog/[key]")).Status);
        Assert.Equal(404, (await A.Fetch("/demo/blog/a%20b")).Status);
        Assert.Equal(404, (await A.Fetch($"/demo/blog/{new string('k', 201)}")).Status);
        _posts.Down = true;
        var down = await A.Fetch("/demo/blog/alpha");
        Assert.Equal((503, "30", "no-store"), (down.Status, down.Header("Retry-After"), down.Header("Cache-Control")));
        Assert.Contains("Page not found", down.Text);
        _posts.Down = false;
        // not allowed any more: the item answers 503 (the site cannot tell a row from a missing source)
        await A.Put($"/sites/{siteId}", new { dataCollections = Array.Empty<string>() });
        Assert.Equal(503, (await A.Fetch("/demo/blog/alpha")).Status);
    }

    [Fact]
    public async Task T9_7_item_page_rules_not_the_home_page_no_children_a_collection_with_a_key_field_a_collection_the_site_may_use_and_the_blocks_of_item_pages()
    {
        var siteId = await StartDyn();
        await Allow(siteId, "fake/posts", "fake/plain");
        var site = await A.Get($"/sites/{siteId}");
        var homeId = site["homePageId"].GetValue<string>();
        var home = await A.Put($"/pages/{homeId}", new { revision = 1, kind = "item", itemCollection = "fake/posts" });
        Assert.Equal((400, "home_page"), (home.Status, home.Code));
        static string[] Codes(Res r) => r.Body!["errors"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()).ToArray();
        var noKey = await A.Post($"/sites/{siteId}/pages", new { title = "X", kind = "item", itemCollection = "fake/plain" });
        Assert.Equal((400, "invalid_document"), (noKey.Status, noKey.Code));
        Assert.Equal(["not_an_item_collection"], Codes(noKey));
        Assert.Equal(["unknown_collection"], Codes(await A.Post($"/sites/{siteId}/pages", new { title = "X", kind = "item", itemCollection = "fake/nope" })));
        Assert.Equal(["required"], Codes(await A.Post($"/sites/{siteId}/pages", new { title = "X", kind = "item" })));
        Assert.Equal(400, (await A.Post($"/sites/{siteId}/pages", new { title = "X", kind = "nope" })).Status);
        var parent = await A.Page(siteId, """{ "title": "Parent", "slug": "parent" }""");
        await NewPage(siteId, new { title = "Child", slug = "child", parentId = Id(parent) });
        var withChildren = await A.Put($"/pages/{Id(parent)}", new { revision = 1, kind = "item", itemCollection = "fake/posts" });
        Assert.Equal((409, "has_children"), (withChildren.Status, withChildren.Code));
        var item = await NewPage(siteId, new { title = "Item", slug = "item", kind = "item", itemCollection = "fake/posts" });
        var underItem = await A.Post($"/sites/{siteId}/pages", new { title = "Under", parentId = Id(item) });
        Assert.Equal((400, "invalid_parent"), (underItem.Status, underItem.Code));
        var moved = await A.Post($"/pages/{Id(parent)}/move", new { parentId = Id(item) });
        Assert.Equal((400, "invalid_parent"), (moved.Status, moved.Code));
        // data-text outside an item page
        var bad = await A.Post($"/sites/{siteId}/pages", new { title = "Y", document = DocOfBlocks(new JsonObject { ["id"] = "d", ["type"] = "data-text", ["settings"] = new JsonObject { ["field"] = "title" } }) });
        Assert.Equal(["item_block_outside_item_page"], Codes(bad));
        // a field the collection does not have
        var field = await A.Post($"/sites/{siteId}/pages", new { title = "Z", document = DocOfBlocks(ListBlock(new { titleField = "nope" })) });
        Assert.Equal(["unknown_field"], Codes(field));
        // a collection the site may not use
        var other = await A.Post($"/sites/{siteId}/pages", new { title = "W", document = DocOfBlocks(ListBlock(new { collection = "fake/missing" })) });
        Assert.Equal("unknown_collection", Codes(other)[0]);
        // at most one paged list on a page
        var twice = await A.Post($"/sites/{siteId}/pages", new { title = "V", document = DocOfBlocks(ListBlock(new { paged = true }), new JsonObject { ["id"] = "l2", ["type"] = "data-list", ["settings"] = ListBlock(new { paged = true })["settings"]!.DeepClone() }) });
        Assert.Contains("multiple_paged_lists", Codes(twice));
        // an item link to a page that is not an item page of the collection
        var linked = await A.Post($"/sites/{siteId}/pages", new { title = "U", document = DocOfBlocks(ListBlock(new { linkTo = "item", itemPage = new { type = "page", pageId = Id(parent) } })) });
        Assert.Contains("not_an_item_collection", Codes(linked));
        // one item page per parent
        var second = await A.Post($"/sites/{siteId}/pages", new { title = "Item 2", slug = "item-2", kind = "item", itemCollection = "fake/posts" });
        Assert.Equal((409, "item_page_exists"), (second.Status, second.Code));
        var plain = await A.Page(siteId, """{ "title": "Plain", "slug": "plain" }""");
        var toItem = await A.Put($"/pages/{Id(plain)}", new { revision = 1, kind = "item", itemCollection = "fake/posts" });
        Assert.Equal((409, "item_page_exists"), (toItem.Status, toItem.Code));
        var elsewhere = await A.Page(siteId, """{ "title": "Else", "slug": "else" }""");
        var nested = await NewPage(siteId, new { title = "Nested item", slug = "nested", parentId = Id(elsewhere), kind = "item", itemCollection = "fake/posts" });
        Assert.Equal("/else/[key]", nested["path"]!.GetValue<string>());
        var moveHere = await A.Post($"/pages/{Id(nested)}/move", new { parentId = (string?)null });
        Assert.Equal((409, "item_page_exists"), (moveHere.Status, moveHere.Code));
        // an ordinary page again
        var back = await A.Put($"/pages/{Id(item)}", new { revision = 1, kind = "page" });
        Assert.Equal(200, back.Status);
        back.Body.AssertHolds("""{ "kind": "page", "itemCollection": null }""");
    }

    [Fact]
    public async Task T9_7b_the_document_of_a_page_is_checked_again_when_its_kind_changes_and_by_every_save_and_restore()
    {
        var siteId = await StartDyn();
        await Allow(siteId, "fake/posts");
        var page = await NewPage(siteId, new { title = "P", slug = "p", document = DocOfBlocks(ListBlock()) });
        // restore and save with the collection gone: the document names a collection the site may not use
        await A.Put($"/sites/{siteId}", new { dataCollections = Array.Empty<string>() });
        var save = await A.Put($"/pages/{Id(page)}", new { revision = 1, title = "Q", document = DocOfBlocks(ListBlock()) });
        Assert.Equal((400, "invalid_document"), (save.Status, save.Code));
        // a text of a block keeps the tokens of an item page only there
        await Allow(siteId, "fake/posts");
        var item = await NewPage(siteId, new { title = "I", slug = "i", kind = "item", itemCollection = "fake/posts", document = DocOfBlocks(new JsonObject { ["id"] = "t", ["type"] = "data-text", ["settings"] = new JsonObject { ["field"] = "body" } }) });
        var toPage = await A.Put($"/pages/{Id(item)}", new { revision = 1, kind = "page" });
        Assert.Equal((400, "invalid_document"), (toPage.Status, toPage.Code));
        Assert.Equal(["item_block_outside_item_page"], toPage.Body!["errors"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task T9_8_the_bundle_carries_the_allowed_collections_and_the_page_kinds_an_item_pages_file_is_needed_its_route_lists_it_and_the_stamp_covers_the_collections()
    {
        var siteId = await StartDyn();
        await Allow(siteId, "fake/posts");
        var home = (await A.Get($"/sites/{siteId}"))["homePageId"].GetValue<string>();
        var blog = await NewPage(siteId, new { title = "Blog", slug = "blog" });
        var item = await NewPage(siteId, new { title = "Post", slug = "post", parentId = Id(blog), kind = "item", itemCollection = "fake/posts", document = DocOfBlocks(new JsonObject { ["id"] = "t1", ["type"] = "data-text", ["settings"] = new JsonObject { ["field"] = "body" } }) });
        var ids = new[] { home, Id(blog), Id(item) };
        var res = await A.Post($"/sites/{siteId}/bundle", new { publish = ids });
        Assert.Equal(200, res.Status);
        var bundle = res.Body!["bundle"]!;
        Assert.Equal(["fake/posts"], bundle["collections"]!.AsObject().Select(p => p.Key).ToArray());
        Assert.Equal("slug", bundle["collections"]!["fake/posts"]!["keyField"]!.GetValue<string>());
        // the public fields only: the undeclared field of the rows is not in the bundle
        Assert.Equal(["body", "n", "publishedAt", "slug", "tags", "title"], bundle["collections"]!["fake/posts"]!["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray());
        var kinds = bundle["pages"]!.AsArray().Select(p => (p!["kind"]!.GetValue<string>(), p["itemCollection"]?.GetValue<string>())).ToList();
        Assert.Contains(("item", "fake/posts"), kinds);
        Assert.Contains(("page", (string?)null), kinds);
        // the bundle keeps the item page's own path (the engine takes the parent from it)
        Assert.Contains("/blog/post", bundle["pages"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()));
        var (files, routes) = DynBuild(bundle);
        Assert.Contains("/blog/[key]", routes.Select(r => r!["path"]!.GetValue<string>()));
        Assert.Contains("/blog/[key]", files.Select(f => f!["path"]!.GetValue<string>()));
        Assert.DoesNotContain("/blog/post", files.Select(f => f!["path"]!.GetValue<string>()));
        var stamp = res.Body["stamp"]!.GetValue<string>();
        // the stamp is stable while nothing changes
        Assert.Equal(stamp, (await A.Post($"/sites/{siteId}/bundle", new { publish = ids })).Body!["stamp"]!.GetValue<string>());
        var client = await TryDynPublish(siteId, [home, Id(item)]);
        Assert.Equal(201, client.Status);
        Assert.Contains("<strong>of</strong>", (await A.Fetch("/demo/blog/alpha")).Text);
        Assert.Equal(200, (await A.Fetch("/demo/blog/bravo")).Status);
        // a route without its file
        var missing = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = stamp, ["publish"] = JsonNode.Parse(Json(ids)), ["files"] = new JsonArray(files.Where(f => f!["path"]!.GetValue<string>() != "/blog/[key]").Select(f => f!.DeepClone()).ToArray()), ["routes"] = routes.DeepClone() });
        Assert.Equal((400, "invalid_build"), (missing.Status, missing.Code));
        // brackets anywhere but the last segment are not a path
        foreach (var odd in new[] { "/[key]/x", "/blog/[key]x", "/blog/a[key]", "/[x]" })
        {
            var more = new JsonArray(files.Select(f => f!.DeepClone()).Append(new JsonObject { ["path"] = odd, ["content"] = "x", ["contentType"] = "text/html" }).ToArray());
            var oddRes = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = stamp, ["publish"] = JsonNode.Parse(Json(ids)), ["files"] = more, ["routes"] = routes.DeepClone() });
            Assert.Equal((400, "invalid_build"), (oddRes.Status, oddRes.Code));
        }
        // the route of an item page is its address, not its own path
        var wrongRoutes = (JsonArray)routes.DeepClone();
        wrongRoutes.First(r => r!["path"]!.GetValue<string>() == "/blog/[key]")!["path"] = "/blog/post";
        var wrong = await A.Post($"/sites/{siteId}/versions", new JsonObject { ["stamp"] = stamp, ["publish"] = JsonNode.Parse(Json(ids)), ["files"] = files.DeepClone(), ["routes"] = wrongRoutes });
        Assert.Equal((400, "invalid_build"), (wrong.Status, wrong.Code));
        // the stamp covers the collections: another allow-list is another stamp
        await Allow(siteId, "fake/posts", "fake/plain");
        var other = (await A.Post($"/sites/{siteId}/bundle", new { publish = ids })).Body!["stamp"]!.GetValue<string>();
        Assert.NotEqual(stamp, other);
        // and a change of the item page (its kind, its collection, its document, its title) too
        await Allow(siteId, "fake/posts");
        // (the allow-list is a feed: the counter moved, so the stamp is not the first one again; it is stable from here)
        var back = (await A.Post($"/sites/{siteId}/bundle", new { publish = ids })).Body!["stamp"]!.GetValue<string>();
        Assert.NotEqual(stamp, back);
        Assert.Equal(back, (await A.Post($"/sites/{siteId}/bundle", new { publish = ids })).Body!["stamp"]!.GetValue<string>());
        Assert.Equal(200, (await A.Put($"/pages/{Id(item)}", new { revision = 1, title = "Entry" })).Status);
        Assert.NotEqual(back, (await A.Post($"/sites/{siteId}/bundle", new { publish = ids })).Body!["stamp"]!.GetValue<string>());
    }

    [Fact]
    public async Task T9_8b_a_publish_leaves_no_automatic_redirect_for_item_routes()
    {
        var (siteId, home, blog, item) = await BlogSite();
        // the item page is renamed: its route (<parent>/[key]) does not change and nothing redirects
        await A.Put($"/pages/{item}", new { revision = 1, slug = "entry" });
        await DynPublish(siteId, home, blog, item);
        var redirects = await A.Get($"/sites/{siteId}/redirects");
        Assert.Equal(0, redirects.Body!["total"]!.GetValue<int>());
        Assert.Equal(200, (await A.Fetch("/demo/blog/alpha")).Status);
    }

    // ---------------------------------------------------------------- 12b, 12d, 12g

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task T12b_the_order_of_serving_is_file_static_child_redirect_item_404_a_redirect_wins_over_a_row_with_the_same_key_an_old_slug_without_a_redirect_is_404(int cache)
    {
        var (siteId, _, _, _) = await BlogSite(cache);
        Assert.Equal(200, (await A.Fetch("/demo/blog/alpha")).Status);
        Assert.Equal(404, (await A.Fetch("/demo/blog/old-alpha")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", new { fromPath = "/blog/old-alpha", toPath = "/blog/alpha" })).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", new { fromPath = "/blog/bravo", toPath = "/blog/alpha" })).Status);
        var old = await A.Fetch("/demo/blog/old-alpha");
        Assert.Equal((301, "/demo/blog/alpha"), (old.Status, old.Location));
        var shadow = await A.Fetch("/demo/blog/bravo");
        Assert.Equal((301, "/demo/blog/alpha"), (shadow.Status, shadow.Location));
        Assert.Equal(200, (await A.Fetch("/demo/blog/charlie")).Status);
    }

    [Fact]
    public async Task T12d_what_a_site_may_use_is_worked_out_once_for_a_request_and_kept_a_file_naming_many_collections_with_warm_caches_reads_the_store_a_fixed_small_number_of_times()
    {
        var (siteId, _, _, _) = await BlogSite(30, spy: true);
        var spy = H.Spy!;
        var cold = spy.CallsOf("ListFormsAsync") + spy.CallsOf("GetSiteAsync");
        await A.Fetch("/demo/blog");
        Assert.True(spy.CallsOf("ListFormsAsync") + spy.CallsOf("GetSiteAsync") > cold, "the counter sees the reads");
        string[] reads = ["AllDatasetsAsync", "ListFormsAsync", "GetSiteAsync"];
        int Reads() => reads.Sum(spy.CallsOf);
        var before = Reads();
        for (var i = 0; i < 5; i++) await A.Fetch("/demo/blog");
        for (var i = 0; i < 5; i++) await A.Fetch("/demo/blog/alpha");
        Assert.True(Reads() - before <= 10, $"the store was read {Reads() - before} times");
        // changing the allow-list shows at once
        await Allow(siteId);
        Assert.Contains("qs-data-unavailable", (await A.Fetch("/demo/blog")).Text);
        await Allow(siteId, "fake/posts");
        Assert.Contains("Alpha", (await A.Fetch("/demo/blog")).Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task T12g_item_keys_that_are_not_keys_are_404_without_reaching_the_source_the_get_of_a_source_is_kept_like_rows_a_miss_too_an_item_404_is_cached_for_the_smaller_of_the_two_times(int cache)
    {
        var (siteId, _, _, _) = await BlogSite(cache);
        var before = _posts.GetCalls;
        // (a %00 never gets through the test server, which refuses it before the site is asked: the data layer check below covers it)
        foreach (var key in new[] { "a%2Fb", new string('x', 201) }) Assert.Equal((key, 404), (key, (await A.Fetch($"/demo/blog/{key}")).Status));
        // a key of dots is a path segment: it never reaches a source (asked of the data layer, since an HTTP client cuts such a segment itself)
        var site = (await H.Service.Store.GetSiteAsync(siteId))!;
        foreach (var key in new[] { ".", "..", "", "a\u0001b" }) Assert.Null(await H.Service.Data.RowAsync(site, "fake/posts", key));
        Assert.Equal(before, _posts.GetCalls);
        var miss = await A.Fetch("/demo/blog/none");
        Assert.Equal((404, $"public, max-age={cache}"), (miss.Status, miss.Header("Cache-Control")));
        await A.Fetch("/demo/blog/none");
        await A.Fetch("/demo/blog/alpha");
        await A.Fetch("/demo/blog/alpha");
        Assert.Equal(cache > 0 ? 2 : 4, _posts.GetCalls - before);
        if (cache > 0)
        {
            H.Time.Advance(TimeSpan.FromSeconds(31));
            await A.Fetch("/demo/blog/alpha");
            Assert.Equal(3, _posts.GetCalls - before);
        }
    }

    [Fact]
    public async Task A_filled_item_page_answers_304_for_its_own_etag_and_a_head_without_a_body_and_the_etag_follows_the_row()
    {
        var (_, _, _, _) = await BlogSite(0);
        var alpha = await A.Fetch("/demo/blog/alpha");
        var etag = alpha.Header("ETag")!;
        Assert.Matches("^\"[0-9a-f]{32}\"$", etag);
        Assert.Equal(304, (await A.Fetch("/demo/blog/alpha", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);
        Assert.Equal(200, (await A.Fetch("/demo/blog/bravo", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);
        var head = await A.Fetch("/demo/blog/alpha", method: HttpMethod.Head);
        Assert.Equal((200, etag, ""), (head.Status, head.Header("ETag"), head.Text));
        // the list on the blog page links to the items by their key
        Assert.Contains("href=\"alpha\"", (await A.Fetch("/demo/blog")).Text);
    }
}

public sealed class SiteDynamicServeMemoryTests() : SiteDynamicServeTests(SiteStoreKind.Memory);

public sealed class SiteDynamicServeSqliteTests() : SiteDynamicServeTests(SiteStoreKind.Sqlite);
