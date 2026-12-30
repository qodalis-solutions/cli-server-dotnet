using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Uploads (type by bytes, size, alt, names, disk), the public file route, usage and in-use deletes (port of the first half of the Node <c>site-media.test.ts</c>).</summary>
public abstract class SiteMediaTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly byte[] Jpeg = [0xff, 0xd8, 0xff, 0xe0, .. new byte[32]];
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n");
    private static readonly byte[] Gif = [.. Encoding.ASCII.GetBytes("GIF89a"), .. new byte[20]];
    private static readonly byte[] Webp = [.. Encoding.ASCII.GetBytes("RIFF"), 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("WEBPVP8 "), .. new byte[20]];
    private static readonly byte[] Avif = [0, 0, 0, 24, .. Encoding.ASCII.GetBytes("ftypavif"), 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("mif1avif")];
    private static readonly byte[] Svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
    private static readonly byte[] Png = SiteTestHost.Png;

    private string _siteId = "";
    private string _home = "";
    private readonly List<string> _dirs = [];

    private async Task StartSite(Action<SiteOptions>? options = null)
    {
        await Start(options);
        var site = await A.Site();
        _siteId = Id(site);
        _home = Id(site, "homePageId");
    }

    private static Dictionary<string, string> Alt(string alt = "A picture") => new() { ["alt"] = alt };

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        foreach (var d in _dirs) if (Directory.Exists(d)) Directory.Delete(d, true);
    }

    [Fact]
    public async Task Uploads_a_PNG_the_answer_has_the_shape_of_the_spec_the_url_is_the_public_route()
    {
        await StartSite();
        var res = await A.Upload(_siteId, Png, "My Photo (1).png", new() { ["alt"] = "A photo", ["width"] = "1", ["height"] = "1" });
        Assert.Equal(201, res.Status);
        res.Body.AssertHolds($$"""{ "siteId": "{{_siteId}}", "fileName": "My-Photo-1.png", "contentType": "image/png", "size": {{Png.Length}}, "width": 1, "height": 1, "alt": "A photo" }""");
        Assert.Equal($"/api/qd/site/public/media/{res.Id}/My-Photo-1.png", res["url"].GetValue<string>());
        Assert.Equal(new[] { "alt", "contentType", "createdAt", "createdBy", "fileName", "height", "id", "siteId", "size", "url", "width" }, res.Body!.SortedKeys());
    }

    [Theory]
    [InlineData("JPEG", "image/jpeg", "jpg")]
    [InlineData("GIF", "image/gif", "gif")]
    [InlineData("WebP", "image/webp", "webp")]
    [InlineData("AVIF", "image/avif", "avif")]
    [InlineData("PDF", "application/pdf", "pdf")]
    public async Task Recognises_a_type_by_its_first_bytes_and_gives_the_file_the_extension_of_its_type_whatever_it_was_called(string name, string type, string ext)
    {
        await StartSite();
        var bytes = name switch { "JPEG" => Jpeg, "GIF" => Gif, "WebP" => Webp, "AVIF" => Avif, _ => Pdf };
        var res = await A.Upload(_siteId, bytes, "whatever.txt", Alt("x"));
        Assert.Equal(201, res.Status);
        Assert.Equal((type, $"whatever.{ext}"), (res["contentType"].GetValue<string>(), res["fileName"].GetValue<string>()));
    }

    [Fact]
    public async Task A_PDF_needs_no_alt_and_has_no_dimensions_an_image_needs_an_alt_1_to_500()
    {
        await StartSite();
        var pdf = await A.Upload(_siteId, Pdf, "doc.pdf", new());
        Assert.Equal(201, pdf.Status);
        Assert.Equal("", pdf["alt"].GetValue<string>());
        Assert.Null(pdf["width"]);
        var noAlt = await A.Upload(_siteId, Png, "a.png", new());
        Assert.Equal((400, "alt"), (noAlt.Status, noAlt.Field));
        Assert.Equal(400, (await A.Upload(_siteId, Png, "a.png", Alt("   "))).Status);
        Assert.Equal(400, (await A.Upload(_siteId, Png, "a.png", Alt(new string('x', 501)))).Status);
        Assert.Equal(201, (await A.Upload(_siteId, Png, "a.png", Alt(new string('x', 500)))).Status);
    }

    [Fact]
    public async Task Refuses_SVG_HTML_text_and_an_empty_file_with_415_unsupported_type_whatever_the_declared_type()
    {
        await StartSite();
        foreach (var (bytes, name) in new[] { (Svg, "a.svg"), (Encoding.UTF8.GetBytes("<html></html>"), "a.png"), (Encoding.UTF8.GetBytes("hello"), "a.pdf"), ([], "a.png") })
        {
            var res = await A.Upload(_siteId, bytes, name, Alt("x"), contentType: "image/png");
            Assert.Equal((name, 415, "unsupported_type"), (name, res.Status, res.Code));
        }
    }

    [Fact]
    public async Task A_request_without_a_file_is_400_width_and_height_must_be_whole_numbers()
    {
        await StartSite();
        var content = new MultipartFormDataContent { { new StringContent("x"), "alt" } };
        var none = await A.SendRaw(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{_siteId}/media", content);
        Assert.Equal((400, "file"), (none.Status, none.Field));
        foreach (var bad in new[] { "0", "-1", "1.5", "abc", "20001" })
        {
            var res = await A.Upload(_siteId, Png, "a.png", new() { ["alt"] = "x", ["width"] = bad });
            Assert.Equal((bad, 400, "width"), (bad, res.Status, res.Field));
        }
    }

    [Fact]
    public async Task A_file_over_maxUploadMb_is_413_too_large()
    {
        await StartSite(o => o.MaxUploadMb = 1);
        var big = Png.Concat(new byte[1024 * 1024]).ToArray();
        var res = await A.Upload(_siteId, big, "big.png");
        Assert.Equal((413, "too_large"), (res.Status, res.Code));
        Assert.Equal(201, (await A.Upload(_siteId, Png.Concat(new byte[1024]).ToArray(), "ok.png")).Status);
    }

    [Fact]
    public async Task An_upload_to_a_site_that_does_not_exist_is_404()
    {
        await StartSite();
        Assert.Equal(404, (await A.Upload("01ARZ3NDEKTSV4RRFFQ69G5FAV", Png)).Status);
    }

    [Fact]
    public async Task Lists_searches_by_file_name_or_alt_pages_reads_one_changes_the_alt()
    {
        await StartSite();
        var one = (await A.Upload(_siteId, Png, "logo-dark.png", Alt("Dark logo"))).Body!;
        await A.Upload(_siteId, Jpeg, "team.jpg", Alt("Our team"));
        Assert.Equal(2, (await A.Get($"/sites/{_siteId}/media")).Body!["total"]!.GetValue<int>());
        Assert.Equal([Id(one)], (await A.Get($"/sites/{_siteId}/media?q=logo")).Items.Select(m => Id(m!)));
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/media?q=our%20team")).Body!["total"]!.GetValue<int>());
        Assert.Single((await A.Get($"/sites/{_siteId}/media?size=1&page=2")).Items);
        Assert.Equal(400, (await A.Get($"/sites/{_siteId}/media?size=0")).Status);
        Assert.Equal("Dark logo", (await A.Get($"/media/{Id(one)}")).Body!["alt"]!.GetValue<string>());
        var changed = await A.Put($"/media/{Id(one)}", """{ "alt": "Light logo" }""");
        Assert.Equal("Light logo", changed["alt"].GetValue<string>());
        Assert.Equal(400, (await A.Put($"/media/{Id(one)}", """{ "alt": "" }""")).Status);
        Assert.Equal(404, (await A.Get("/media/nope")).Status);
    }

    [Fact]
    public async Task The_public_route_serves_the_bytes_with_the_spec_headers_304_on_If_None_Match_HEAD_an_unknown_id_is_404()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png)).Body!;
        var url = m["url"]!.GetValue<string>();
        var res = await A.Fetch(url);
        Assert.Equal(200, res.Status);
        Assert.Equal(Png, res.Bytes);
        Assert.Equal("image/png", res.Header("Content-Type"));
        Assert.Equal("public, max-age=31536000, immutable", res.Header("Cache-Control"));
        Assert.Equal("nosniff", res.Header("X-Content-Type-Options"));
        Assert.Equal("default-src 'none'; sandbox", res.Header("Content-Security-Policy"));
        var etag = res.Header("ETag");
        Assert.Equal(304, (await A.Fetch(url, configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).Status);
        Assert.Equal(200, (await A.Fetch(url, method: HttpMethod.Head)).Status);
        Assert.Equal(404, (await A.Fetch($"{SiteTestHost.Public}/media/01ARZ3NDEKTSV4RRFFQ69G5FAV/x.png")).Status);
        Assert.Equal(404, (await A.Fetch($"{SiteTestHost.Public}/media/not-an-id/x.png")).Status);
    }

    [Fact]
    public async Task The_page_and_the_bundle_carry_the_same_media_url()
    {
        // the Node test also reads the HTML the engine renders (the image and its alt): this server renders nothing, so only the bundle half is ported
        await StartSite();
        var m = (await A.Upload(_siteId, Png, "hero.png", new() { ["alt"] = "Hero alt", ["width"] = "1", ["height"] = "1" })).Body!;
        var page = await A.Page(_siteId, $$"""{ "title": "Pics", "slug": "pics", "document": {{DocOf(ImageBlock("img1", Id(m)))}} }""");
        var bundle = (await A.BundleOf(_siteId, [_home, Id(page)]))["bundle"]!;
        bundle["media"]![Id(m)].AssertHolds($$"""{ "url": "{{m["url"]!.GetValue<string>()}}", "alt": "Hero alt", "width": 1, "height": 1, "contentType": "image/png" }""");
    }

    [Fact]
    public async Task Usage_and_deleting_a_file_used_by_a_page_draft_or_published_revision_as_a_logo_favicon_or_og_image_is_409_in_use_with_the_usage()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png, "u.png")).Body!;
        var id = Id(m);
        Assert.True((await A.Get($"/media/{id}/usage")).Body.Same("""{ "pages": [], "parts": [], "siteFields": [] }"""));
        var page = await A.Page(_siteId, $$"""{ "title": "Pics", "slug": "pics", "document": {{DocOf(ImageBlock("img1", id))}} }""");
        Assert.True((await A.Get($"/media/{id}/usage")).Body.Same($$"""{ "pages": [{ "id": "{{Id(page)}}", "title": "Pics", "path": "/pics" }], "parts": [], "siteFields": [] }"""));
        var inPage = await A.Delete($"/media/{id}");
        Assert.Equal((409, "in_use"), (inPage.Status, inPage.Code));
        Assert.Single(inPage["usage"]!["pages"]!.AsArray());
        // publish, then remove it from the draft: the published revision still uses it
        await A.Publish(_siteId, [_home, Id(page)]);
        await A.Put($"/pages/{Id(page)}", $$"""{ "revision": 1, "document": {{Doc(("t", "No image now"))}} }""");
        Assert.Equal(409, (await A.Delete($"/media/{id}")).Status);
        await A.Publish(_siteId, [Id(page)]);
        Assert.Empty((await A.Get($"/media/{id}/usage")).Body!["pages"]!.AsArray());
        // as a logo, a favicon and an og image
        var fields = await A.Put($"/sites/{_siteId}", $$"""{ "logoMediaId": "{{id}}", "faviconMediaId": "{{id}}" }""");
        Assert.Equal(200, fields.Status);
        Assert.Equal(["faviconMediaId", "logoMediaId"], (await A.Get($"/media/{id}/usage")).Body!["siteFields"]!.Strings().Order(StringComparer.Ordinal));
        Assert.Equal(["faviconMediaId", "logoMediaId"], (await A.Delete($"/media/{id}")).Body!["usage"]!["siteFields"]!.Strings().Order(StringComparer.Ordinal));
        await A.Put($"/sites/{_siteId}", """{ "logoMediaId": null, "faviconMediaId": null }""");
        await A.Put($"/pages/{Id(page)}", $$"""{ "revision": 2, "seo": { "ogImageMediaId": "{{id}}" } }""");
        Assert.Equal(409, (await A.Delete($"/media/{id}")).Status);
        await A.Put($"/pages/{Id(page)}", """{ "revision": 3, "seo": { "ogImageMediaId": null } }""");
        await A.Publish(_siteId, [Id(page)]);
        Assert.Equal(204, (await A.Delete($"/media/{id}")).Status);
        Assert.Equal(404, (await A.Fetch(m["url"]!.GetValue<string>())).Status);
    }

    [Fact]
    public async Task The_logo_must_be_an_image_of_the_site()
    {
        await StartSite();
        var pdf = (await A.Upload(_siteId, Pdf, "a.pdf", new())).Body!;
        var res = await A.Put($"/sites/{_siteId}", $$"""{ "logoMediaId": "{{Id(pdf)}}" }""");
        Assert.Equal((400, "unknown_media", "logoMediaId"), (res.Status, res.Code, res.Field));
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var foreign = (await A.Upload(Id(other), Png, "f.png")).Body!;
        Assert.Equal(400, (await A.Put($"/sites/{_siteId}", $$"""{ "logoMediaId": "{{Id(foreign)}}" }""")).Status);
    }

    [Fact]
    public async Task A_document_that_references_a_file_of_another_site_or_a_missing_file_is_invalid()
    {
        await StartSite();
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var foreign = (await A.Upload(Id(other), Png, "f.png")).Body!;
        var res = await A.Post($"/sites/{_siteId}/pages", $$"""{ "title": "X", "document": {{DocOf(ImageBlock("i", Id(foreign)))}} }""");
        Assert.Equal((400, "invalid_document"), (res.Status, res.Code));
    }

    [Fact]
    public async Task Keeps_the_bytes_on_disk_under_mediaDir_one_file_per_media_id_and_removes_them_with_the_media_and_the_site()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-site-media-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        await StartSite(o => o.MediaDir = dir);
        var m1 = (await A.Upload(_siteId, Png, "one.png")).Body!;
        var m2 = (await A.Upload(_siteId, Jpeg, "two.jpg")).Body!;
        Assert.Equal(new[] { Id(m1), Id(m2) }.Order(StringComparer.Ordinal), Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        await A.Delete($"/media/{Id(m1)}");
        Assert.False(File.Exists(Path.Combine(dir, Id(m1))));
        await A.Delete($"/sites/{_siteId}");
        Assert.Empty(Directory.GetFileSystemEntries(dir));
    }

    [Fact]
    public async Task Audits_upload_update_and_delete()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png)).Body!;
        await A.Put($"/media/{Id(m)}", """{ "alt": "new" }""");
        await A.Delete($"/media/{Id(m)}");
        var events = await H.AuditEventsAsync();
        foreach (var e in new[] { "site.media.upload", "site.media.update", "site.media.delete" }) Assert.Contains(e, events);
    }
}

public sealed class SiteMediaMemoryTests() : SiteMediaTests(SiteStoreKind.Memory);

public sealed class SiteMediaSqliteTests() : SiteMediaTests(SiteStoreKind.Sqlite);

/// <summary>Menus (port of the second half of the Node <c>site-media.test.ts</c>).</summary>
public abstract class SiteMenusTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private string _siteId = "";
    private string _home = "";

    private async Task StartSite()
    {
        await Start();
        var site = await A.Site();
        _siteId = Id(site);
        _home = Id(site, "homePageId");
    }

    private const string Items = """
        [
          { "label": "Home", "link": { "type": "url", "url": "/" } },
          { "label": "More", "link": { "type": "url", "url": "https://example.com" }, "children": [{ "label": "Mail", "link": { "type": "url", "url": "mailto:a@example.com" } }] }
        ]
        """;

    [Fact]
    public async Task Creates_reads_lists_paged_updates_and_deletes_a_menu()
    {
        await StartSite();
        var menu = await A.Post($"/sites/{_siteId}/menus", new JsonObject { ["name"] = "Main", ["items"] = JsonNode.Parse(Items) });
        Assert.Equal(201, menu.Status);
        menu.Body.AssertHolds($$"""{ "siteId": "{{_siteId}}", "name": "Main", "items": {{Items}} }""");
        (await A.Get($"/sites/{_siteId}/menus")).Body.AssertHolds("""{ "total": 1 }""");
        Assert.Equal("Main", (await A.Get($"/menus/{menu.Id}")).Body!["name"]!.GetValue<string>());
        var first = JsonNode.Parse(Items)!.AsArray()[0]!.ToJsonString();
        var updated = await A.Put($"/menus/{menu.Id}", $$"""{ "name": "Primary", "items": [{{first}}] }""");
        updated.Body.AssertHolds($$"""{ "name": "Primary", "items": [{{first}}] }""");
        Assert.Equal(204, (await A.Delete($"/menus/{menu.Id}")).Status);
        Assert.Equal(404, (await A.Get($"/menus/{menu.Id}")).Status);
    }

    public static IEnumerable<object[]> BadMenus() =>
    [
        ["more than 50 items", $$"""{ "items": [{{string.Join(",", Enumerable.Range(0, 51).Select(i => $$"""{ "label": "L{{i}}", "link": { "type": "url", "url": "/" } }"""))}}] }""", "too_many_items"],
        ["two levels of children", """{ "items": [{ "label": "A", "link": { "type": "url", "url": "/" }, "children": [{ "label": "B", "link": { "type": "url", "url": "/" }, "children": [{ "label": "C", "link": { "type": "url", "url": "/" } }] }] }] }""", ""],
        ["a javascript: link", """{ "items": [{ "label": "A", "link": { "type": "url", "url": "javascript:alert(1)" } }] }""", "invalid_link"],
        ["a page link to a page that does not exist", """{ "items": [{ "label": "A", "link": { "type": "page", "pageId": "nope" } }] }""", "unknown_page"],
        ["a link with no type", """{ "items": [{ "label": "A", "link": {} }] }""", "invalid_link"],
        ["items that are not a list", """{ "items": "x" }""", ""],
    ];

    [Theory]
    [MemberData(nameof(BadMenus))]
    public async Task Refuses_a_bad_menu_400(string label, string body, string code)
    {
        await StartSite();
        var res = await A.Post($"/sites/{_siteId}/menus", new JsonObject { ["name"] = "Bad" }.MergeWith(body));
        Assert.Equal((label, 400), (label, res.Status));
        if (code != "") Assert.Equal(code, res.Code);
    }

    [Fact]
    public async Task Fifty_items_children_counted_are_accepted()
    {
        await StartSite();
        var items = string.Join(",", Enumerable.Range(0, 50).Select(i => $$"""{ "label": "L{{i}}", "link": { "type": "url", "url": "/" } }"""));
        Assert.Equal(201, (await A.Post($"/sites/{_siteId}/menus", $$"""{ "name": "Full", "items": [{{items}}] }""")).Status);
    }

    [Fact]
    public async Task A_menu_used_as_the_header_or_footer_is_409_in_use_on_delete_the_site_refuses_a_menu_of_another_site()
    {
        await StartSite();
        var menu = (await A.Post($"/sites/{_siteId}/menus", new JsonObject { ["name"] = "Main", ["items"] = JsonNode.Parse(Items) })).Body!;
        await A.Put($"/sites/{_siteId}", $$"""{ "headerMenuId": "{{Id(menu)}}", "footerMenuId": "{{Id(menu)}}" }""");
        var res = await A.Delete($"/menus/{Id(menu)}");
        Assert.Equal((409, "in_use"), (res.Status, res.Code));
        Assert.Equal(["footerMenuId", "headerMenuId"], res["usage"]!["siteFields"]!.Strings().Order(StringComparer.Ordinal));
        await A.Put($"/sites/{_siteId}", """{ "headerMenuId": null, "footerMenuId": null }""");
        Assert.Equal(204, (await A.Delete($"/menus/{Id(menu)}")).Status);
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var foreign = (await A.Post($"/sites/{Id(other)}/menus", """{ "name": "F", "items": [] }""")).Body!;
        var bad = await A.Put($"/sites/{_siteId}", $$"""{ "headerMenuId": "{{Id(foreign)}}" }""");
        Assert.Equal((400, "headerMenuId"), (bad.Status, bad.Field));
    }

    [Fact]
    public async Task A_page_link_to_an_unpublished_page_is_left_out_of_the_published_menu_a_page_link_to_a_published_page_is_shown()
    {
        // the Node test also reads the rendered HTML; here the bundle (what the Console renders from) holds the published links only
        await StartSite();
        var live = await A.Page(_siteId, """{ "title": "Live", "slug": "live" }""");
        var draft = await A.Page(_siteId, """{ "title": "Draft", "slug": "draft" }""");
        var menu = (await A.Post($"/sites/{_siteId}/menus", $$"""{ "name": "Main", "items": [{ "label": "Live link", "link": { "type": "page", "pageId": "{{Id(live)}}" } }, { "label": "Draft link", "link": { "type": "page", "pageId": "{{Id(draft)}}" } }] }""")).Body!;
        await A.Put($"/sites/{_siteId}", $$"""{ "headerMenuId": "{{Id(menu)}}" }""");
        await A.Publish(_siteId, [_home, Id(live)]);
        var bundle = (await A.BundleOf(_siteId, [_home, Id(live)]))["bundle"]!;
        Assert.Single(bundle["menus"]![0]!["items"]!.AsArray());
        Assert.Equal("Live link", bundle["menus"]![0]!["items"]![0]!["label"]!.GetValue<string>());
    }
}

public sealed class SiteMenusMemoryTests() : SiteMenusTests(SiteStoreKind.Memory);

public sealed class SiteMenusSqliteTests() : SiteMenusTests(SiteStoreKind.Sqlite);
