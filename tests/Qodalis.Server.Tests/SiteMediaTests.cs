using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Media = files of Files linked to a site: link and upload, status, usage and follow-up with the filesystem plugin, the public route, in-use unlinks (port of the first half of the Node
/// <c>site-media.test.ts</c>). Not ported: the HTML the engine renders for the image and its alt (this server renders nothing; the bundle half is tested).
/// </summary>
public abstract class SiteMediaTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly byte[] Jpeg = [0xff, 0xd8, 0xff, 0xe0, .. new byte[32]];
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n");
    private static readonly byte[] Gif = [.. Encoding.ASCII.GetBytes("GIF89a"), .. new byte[20]];
    private static readonly byte[] Webp = [.. Encoding.ASCII.GetBytes("RIFF"), 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("WEBPVP8 "), .. new byte[20]];
    private static readonly byte[] Avif = [0, 0, 0, 24, .. Encoding.ASCII.GetBytes("ftypavif"), 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("mif1avif")];
    private static readonly byte[] Svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
    private static readonly byte[] Png = SiteTestHost.Png;
    private const string Fs = "/api/qd/fs";

    private string _siteId = "";
    private string _home = "";

    private async Task StartSite(Action<SiteOptions>? options = null, bool files = true, IFileStorageProvider? storage = null)
    {
        await Start(options, files: files, storage: storage);
        var site = await A.Site();
        _siteId = Id(site);
        _home = Id(site, "homePageId");
    }

    private static Dictionary<string, string> Alt(string alt = "A picture") => new() { ["alt"] = alt };

    private static string Prefix(string etag) => new(etag.Where(char.IsAsciiLetterOrDigit).Take(8).ToArray());

    private Task<Res> Link(string siteId, object body) => A.Post($"/sites/{siteId}/media", body);

    private Task<Res> Fs_(HttpMethod method, string url, object? body = null) => A.SendAsync(method, Fs + url, body);

    [Fact]
    public async Task Uploads_a_PNG_into_the_default_media_folder_the_answer_has_the_shape_of_the_spec_the_url_is_the_public_route()
    {
        await StartSite();
        var res = await A.Upload(_siteId, Png, "My Photo (1).png", new() { ["alt"] = "A photo", ["width"] = "1", ["height"] = "1" });
        Assert.Equal(201, res.Status);
        res.Body.AssertHolds($$"""{ "siteId": "{{_siteId}}", "path": "/site-media/demo/My-Photo-1.png", "name": "My-Photo-1.png", "mime": "image/png", "size": {{Png.Length}}, "width": 1, "height": 1, "alt": "A photo", "status": "ok" }""");
        Assert.Equal($"/api/qd/site/public/media/{res.Id}/My-Photo-1.png", res["url"].GetValue<string>());
        Assert.Equal(new[] { "alt", "createdAt", "createdBy", "etag", "height", "id", "mime", "name", "path", "siteId", "size", "status", "url", "width" }, res.Body!.SortedKeys());
        // the bytes are in Files, with the etag Files gives them
        var stat = await H.Files.StatAsync(res["path"].GetValue<string>());
        Assert.Equal((Png.Length, res["etag"].GetValue<string>()), (stat.Size, stat.Etag));
        // a second upload of the same name is renamed by Files
        var again = await A.Upload(_siteId, Png, "My Photo (1).png", Alt("Again"));
        Assert.Equal(("/site-media/demo/My-Photo-1 (2).png", false), (again["path"].GetValue<string>(), again.Id == res.Id));
        Assert.Equal($"/api/qd/site/public/media/{again.Id}/My-Photo-1-2.png", again["url"].GetValue<string>());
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
        Assert.Equal((type, $"whatever.{ext}"), (res["mime"].GetValue<string>(), res["name"].GetValue<string>()));
    }

    [Fact]
    public async Task A_PDF_needs_no_alt_and_has_no_dimensions_an_image_needs_an_alt_1_to_500()
    {
        await StartSite();
        var pdf = await A.Upload(_siteId, Pdf, "doc.pdf", new());
        Assert.Equal(201, pdf.Status);
        pdf.Body.AssertHolds("""{ "alt": "", "width": null }""");
        var noAlt = await A.Upload(_siteId, Png, "a.png", new());
        Assert.Equal((400, "alt"), (noAlt.Status, noAlt.Field));
        Assert.Equal(400, (await A.Upload(_siteId, Png, "a.png", Alt("   "))).Status);
        Assert.Equal(400, (await A.Upload(_siteId, Png, "a.png", Alt(new string('x', 501)))).Status);
        Assert.Equal(201, (await A.Upload(_siteId, Png, "a.png", Alt(new string('x', 500)))).Status);
    }

    [Fact]
    public async Task Refuses_SVG_HTML_text_and_an_empty_file_with_415_unsupported_type_whatever_the_declared_type_nothing_is_stored()
    {
        await StartSite();
        foreach (var (bytes, name) in new[] { (Svg, "a.svg"), (Encoding.UTF8.GetBytes("<html></html>"), "a.png"), (Encoding.UTF8.GetBytes("hello"), "a.pdf"), ([], "a.png") })
        {
            var res = await A.Upload(_siteId, bytes, name, Alt("x"), contentType: "image/png");
            Assert.Equal((name, 415, "unsupported_type"), (name, res.Status, res.Code));
        }
        await Assert.ThrowsAnyAsync<Exception>(() => H.Files.StatAsync("/site-media"));
    }

    [Fact]
    public async Task A_multipart_request_without_a_file_is_400_width_and_height_must_be_whole_numbers()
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
    public async Task A_file_over_maxUploadMb_is_413_too_large_uploaded_or_linked()
    {
        await StartSite(o => o.MaxUploadMb = 1);
        var big = Png.Concat(new byte[1024 * 1024]).ToArray();
        var res = await A.Upload(_siteId, big, "big.png");
        Assert.Equal((413, "too_large"), (res.Status, res.Code));
        Assert.Equal(201, (await A.Upload(_siteId, Png.Concat(new byte[1024]).ToArray(), "ok.png")).Status);
        await H.PutFileAsync("/in/big.png", big);
        var linked = await Link(_siteId, new { path = "/in/big.png", alt = "x" });
        Assert.Equal((413, "too_large"), (linked.Status, linked.Code));
    }

    [Fact]
    public async Task A_font_over_2_MB_is_413_a_woff2_font_is_accepted()
    {
        await StartSite(o => o.MaxUploadMb = 10);
        byte[] Woff2(int n) => [.. Encoding.ASCII.GetBytes("wOF2"), .. new byte[n]];
        Assert.Equal("font/woff2", (await A.Upload(_siteId, Woff2(100), "f.woff2", new())).Body!["mime"]!.GetValue<string>());
        var big = await A.Upload(_siteId, Woff2(2 * 1024 * 1024), "f.woff2", new());
        Assert.Equal((413, "too_large"), (big.Status, big.Code));
        await H.PutFileAsync("/in/f.woff2", Woff2(2 * 1024 * 1024));
        Assert.Equal(413, (await Link(_siteId, new { path = "/in/f.woff2" })).Status);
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
        Assert.Equal([Id(one)], (await A.Get($"/sites/{_siteId}/media?q=logo")).Items.Select(i => Id(i!)));
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/media?q=our%20team")).Body!["total"]!.GetValue<int>());
        Assert.Single((await A.Get($"/sites/{_siteId}/media?size=1&page=2")).Items);
        Assert.Equal(400, (await A.Get($"/sites/{_siteId}/media?size=0")).Status);
        Assert.Equal("Dark logo", (await A.Get($"/media/{Id(one)}")).Body!["alt"]!.GetValue<string>());
        var changed = await A.Put($"/media/{Id(one)}", """{ "alt": "Light logo" }""");
        Assert.Equal("Light logo", changed.Body!["alt"]!.GetValue<string>());
        Assert.Equal(400, (await A.Put($"/media/{Id(one)}", """{ "alt": "" }""")).Status);
        Assert.Equal(404, (await A.Get("/media/nope")).Status);
    }

    [Fact]
    public async Task Links_an_existing_file_201_with_the_item_200_and_the_same_id_the_second_time_idempotent_per_site_and_path_alt_updated_when_given()
    {
        await StartSite();
        await H.PutFileAsync("/photos/trip/beach.png", Png);
        var first = await Link(_siteId, new { path = "/photos/trip/beach.png", alt = "Beach", width = 1, height = 1 });
        Assert.Equal(201, first.Status);
        first.Body.AssertHolds($$"""{ "siteId": "{{_siteId}}", "path": "/photos/trip/beach.png", "name": "beach.png", "mime": "image/png", "size": {{Png.Length}}, "width": 1, "height": 1, "alt": "Beach", "status": "ok" }""");
        var again = await Link(_siteId, new { path = "/photos//trip/./beach.png" });
        Assert.Equal((200, first.Id, "Beach"), (again.Status, again.Id, again["alt"].GetValue<string>()));
        var renamed = await Link(_siteId, new { path = "/photos/trip/beach.png", alt = "Sandy beach" });
        Assert.Equal((200, first.Id, "Sandy beach"), (renamed.Status, renamed.Id, renamed["alt"].GetValue<string>()));
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/media")).Body!["total"]!.GetValue<int>());
        // another site links the same file: its own item
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var second = await Link(Id(other), new { path = "/photos/trip/beach.png", alt = "Beach" });
        Assert.Equal((201, false), (second.Status, second.Id == first.Id));
    }

    [Theory]
    [InlineData("a file that is not there", """{ "path": "/nope/x.png", "alt": "x" }""", 404, "not_found")]
    [InlineData("a folder", """{ "path": "/photos", "alt": "x" }""", 400, "not_a_file")]
    [InlineData("a file of a type a site refuses", """{ "path": "/photos/note.txt", "alt": "x" }""", 415, "unsupported_type")]
    [InlineData("an image without alt", """{ "path": "/photos/a.png" }""", 400, null)]
    [InlineData("a relative path", """{ "path": "photos/a.png", "alt": "x" }""", 400, null)]
    [InlineData("a path with ..", """{ "path": "/photos/../photos/a.png", "alt": "x" }""", 400, null)]
    [InlineData("no path", """{ "alt": "x" }""", 400, null)]
    [InlineData("the root", """{ "path": "/", "alt": "x" }""", 400, null)]
    public async Task Refuses_to_link(string what, string body, int status, string? code)
    {
        await StartSite();
        await H.PutFileAsync("/photos/a.png", Png);
        await H.PutFileAsync("/photos/note.txt", Encoding.UTF8.GetBytes("hello"));
        var res = await Link(_siteId, body);
        Assert.Equal((what, status), (what, res.Status));
        if (code != null) Assert.Equal(code, res.Code);
    }

    [Fact]
    public async Task A_PDF_is_linked_without_alt()
    {
        await StartSite();
        await H.PutFileAsync("/docs/a.pdf", Pdf);
        var res = await Link(_siteId, new { path = "/docs/a.pdf" });
        Assert.Equal(201, res.Status);
        res.Body.AssertHolds("""{ "mime": "application/pdf", "alt": "" }""");
    }

    [Fact]
    public async Task Status_overwritten_is_changed_once_refreshed_then_ok_deleted_is_missing_back_again_refreshes()
    {
        await StartSite();
        await H.PutFileAsync("/p/a.png", Png);
        var item = (await Link(_siteId, new { path = "/p/a.png", alt = "x", width = 1, height = 1 })).Body!;
        // same size and type, new etag: still the same facts, dimensions kept
        await H.PutFileAsync("/p/a.png", [.. Png[..^1], 1]);
        var changed = (await A.Get($"/sites/{_siteId}/media")).Items[0]!;
        Assert.Equal(("changed", false, (long)Png.Length, 1), (changed["status"]!.GetValue<string>(), changed["etag"]!.GetValue<string>() == item["etag"]!.GetValue<string>(), changed["size"]!.GetValue<long>(), changed["width"]!.GetValue<int>()));
        (await A.Get($"/media/{Id(item)}")).Body.AssertHolds($$"""{ "status": "ok", "etag": "{{changed["etag"]!.GetValue<string>()}}" }""");
        // a bigger file: size refreshed, dimensions unknown again
        await H.PutFileAsync("/p/a.png", [.. Png, .. new byte[100]]);
        var bigger = (await A.Get($"/media/{Id(item)}")).Body!;
        bigger.AssertHolds($$"""{ "status": "changed", "size": {{Png.Length + 100}}, "width": null }""");
        // no longer a picture: missing, nothing changed in the item
        await H.PutFileAsync("/p/a.png", Encoding.UTF8.GetBytes("plain text"));
        (await A.Get($"/media/{Id(item)}")).Body.AssertHolds($$"""{ "status": "missing", "size": {{Png.Length + 100}}, "mime": "image/png" }""");
        // gone
        await H.DropFileAsync("/p/a.png");
        Assert.Equal("missing", (await A.Get($"/media/{Id(item)}")).Body!["status"]!.GetValue<string>());
        // a picture again
        await H.PutFileAsync("/p/a.png", Png);
        (await A.Get($"/media/{Id(item)}")).Body.AssertHolds($$"""{ "status": "changed", "size": {{Png.Length}} }""");
    }

    [Fact]
    public async Task An_upload_onto_a_path_that_already_has_a_link_refreshes_that_link_200_same_id_and_leaves_nothing_orphaned()
    {
        await StartSite();
        var first = await A.Upload(_siteId, Png, "real.png", Alt("First"));
        Assert.Equal(201, first.Status);
        var path = first["path"].GetValue<string>();
        await H.DropFileAsync(path);
        Assert.Equal("missing", (await A.Get($"/media/{first.Id}")).Body!["status"]!.GetValue<string>());
        var again = await A.Upload(_siteId, [.. Png, .. new byte[40]], "real.png", new() { ["alt"] = "Second", ["width"] = "3", ["height"] = "4" });
        Assert.Equal(200, again.Status);
        again.Body.AssertHolds($$"""{ "id": "{{first.Id}}", "path": "{{path}}", "status": "ok", "alt": "Second", "size": {{Png.Length + 40}}, "width": 3, "height": 4 }""");
        Assert.Equal((await H.Files.StatAsync(path)).Etag, again["etag"].GetValue<string>());
        var list = (await A.Get($"/sites/{_siteId}/media")).Body!;
        Assert.Equal((1, 1, "ok"), (list["total"]!.GetValue<int>(), list["items"]!.AsArray().Count, list["items"]![0]!["status"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_missing_file_fails_validation_a_page_that_uses_it_is_invalid_a_logo_cannot_point_at_it_changed_ones_still_work()
    {
        await StartSite();
        await H.PutFileAsync("/p/a.png", Png);
        var item = (await Link(_siteId, new { path = "/p/a.png", alt = "x" })).Body!;
        var page = await A.Page(_siteId, $$"""{ "title": "Pics", "slug": "pics", "document": {{DocOf(ImageBlock("img1", Id(item)))}} }""");
        await H.PutFileAsync("/p/a.png", [.. Png, .. new byte[10]]);
        Assert.Equal(200, (await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "title": "Pics 2" }""")).Status);
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}", $$"""{ "logoMediaId": "{{Id(item)}}" }""")).Status);
        await H.DropFileAsync("/p/a.png");
        var doc2 = DocOf(ImageBlock("img1", Id(item)), """{ "id": "t", "type": "richText", "settings": { "body": "x" } }""");
        var res = await A.Put($"/pages/{Id(page)}", $$"""{ "revision": 2, "document": {{doc2}} }""");
        Assert.Equal((400, "invalid_document"), (res.Status, res.Code));
        var create = await A.Post($"/sites/{_siteId}/pages", $$"""{ "title": "New", "document": {{DocOf(ImageBlock("i", Id(item)))}} }""");
        Assert.Equal((400, "invalid_document"), (create.Status, create.Code));
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        await H.PutFileAsync("/p/b.png", Png);
        var b = (await Link(Id(other), new { path = "/p/b.png", alt = "b" })).Body!;
        await H.DropFileAsync("/p/b.png");
        var logo = await A.Put($"/sites/{Id(other)}", $$"""{ "logoMediaId": "{{Id(b)}}" }""");
        Assert.Equal((400, "unknown_media", "logoMediaId"), (logo.Status, logo.Code, logo.Field));
    }

    [Fact]
    public async Task A_rename_or_a_move_in_Files_is_followed_path_and_name_change_the_id_and_the_public_address_stay()
    {
        await StartSite();
        await H.PutFileAsync("/pics/trip/a.png", Png);
        await H.PutFileAsync("/pics/trip/deep/b.png", Png);
        var one = (await Link(_siteId, new { path = "/pics/trip/a.png", alt = "a" })).Body!;
        var two = (await Link(_siteId, new { path = "/pics/trip/deep/b.png", alt = "b" })).Body!;
        var rename = await Fs_(HttpMethod.Post, "/rename", new { path = "/pics/trip/a.png", name = "renamed.png" });
        Assert.Equal(200, rename.Status);
        (await A.Get($"/media/{Id(one)}")).Body.AssertHolds("""{ "path": "/pics/trip/renamed.png", "name": "renamed.png", "status": "ok" }""");
        await H.Files.MkdirAsync("/archive");
        var move = await Fs_(HttpMethod.Post, "/move", new { from = new[] { "/pics/trip" }, to = "/archive" });
        Assert.Equal(200, move.Status);
        (await A.Get($"/media/{Id(one)}")).Body.AssertHolds("""{ "path": "/archive/trip/renamed.png", "status": "ok" }""");
        (await A.Get($"/media/{Id(two)}")).Body.AssertHolds("""{ "path": "/archive/trip/deep/b.png", "name": "b.png", "status": "ok" }""");
        var bytes = await A.Fetch($"{SiteTestHost.Public}/media/{Id(one)}/a.png");
        Assert.Equal(200, bytes.Status);
        Assert.Equal(Png, bytes.Bytes);
    }

    [Fact]
    public async Task Files_knows_where_a_file_is_used_POST_usage_the_delete_guard_409_in_use_force_folder_queries()
    {
        await StartSite();
        await H.PutFileAsync("/pics/a.png", Png);
        await H.PutFileAsync("/pics/free.png", Png);
        var item = (await Link(_siteId, new { path = "/pics/a.png", alt = "a" })).Body!;
        var page = await A.Page(_siteId, $$"""{ "title": "Pics", "slug": "pics", "document": {{DocOf(ImageBlock("img1", Id(item)))}} }""");
        var usage = await Fs_(HttpMethod.Post, "/usage", new { paths = new[] { "/pics/a.png", "/pics/free.png" } });
        usage.Body!["items"].AssertHolds($$"""
            [{ "path": "/pics/a.png", "usages": [{ "plugin": "site", "label": "Site Demo: 1 page", "link": "/qd/modules/site?site={{_siteId}}&tab=media" }] },
             { "path": "/pics/free.png", "usages": [] }]
            """);
        Assert.Single((await Fs_(HttpMethod.Post, "/usage", new { paths = new[] { "/pics" } })).Body!["items"]![0]!["usages"]!.AsArray());
        await A.Put($"/pages/{Id(page)}", $$"""{ "revision": 1, "document": {{Doc(("t", "No image"))}} }""");
        Assert.Equal("Site Demo: 0 pages", (await Fs_(HttpMethod.Post, "/usage", new { paths = new[] { "/pics/a.png" } })).Body!["items"]![0]!["usages"]![0]!["label"]!.GetValue<string>());
        var refused = await Fs_(HttpMethod.Delete, "/rm?path=/pics/a.png");
        Assert.Equal((409, "in_use"), (refused.Status, refused.Code));
        Assert.True((await Fs_(HttpMethod.Delete, "/rm?path=/pics/free.png")).Status < 300);
        var forced = await Fs_(HttpMethod.Delete, "/rm?path=/pics/a.png&force=1");
        Assert.True(forced.Status < 300);
        Assert.Equal("missing", (await A.Get($"/media/{Id(item)}")).Body!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_overwrite_through_Files_refreshes_the_link_onChanged()
    {
        await StartSite();
        await H.PutFileAsync("/pics/a.png", Png);
        var item = (await Link(_siteId, new { path = "/pics/a.png", alt = "a", width = 1, height = 1 })).Body!;
        var bigger = Png.Concat(new byte[7]).ToArray();
        var res = await A.SendAsync(HttpMethod.Put, $"{Fs}/write?path=/pics/a.png", null, configure: r =>
        {
            r.Headers.TryAddWithoutValidation("If-Match", "*");
            r.Content = new ByteArrayContent(bigger);
            r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        });
        Assert.True(res.Status < 300, res.Text);
        // already refreshed by the hook: the listing shows the new facts as ok
        (await A.Get($"/media/{Id(item)}")).Body.AssertHolds($$"""{ "status": "ok", "size": {{bigger.Length}}, "width": null }""");
    }

    [Fact]
    public async Task The_public_route_reads_the_file_from_Files_spec_headers_ETag_304_HEAD_ranges_cache_rules_by_v_unknown_id_and_missing_file_are_404()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png)).Body!;
        var url = m["url"]!.GetValue<string>();
        var etag = m["etag"]!.GetValue<string>();
        var res = await A.Fetch(url);
        Assert.Equal(200, res.Status);
        Assert.Equal(Png, res.Bytes);
        Assert.Equal("image/png", res.Header("Content-Type"));
        Assert.Equal("public, max-age=300", res.Header("Cache-Control"));
        Assert.Equal("bytes", res.Header("Accept-Ranges"));
        Assert.Equal("nosniff", res.Header("X-Content-Type-Options"));
        Assert.Equal("default-src 'none'; sandbox", res.Header("Content-Security-Policy"));
        Assert.Equal($"\"{etag}\"", res.Header("ETag"));
        var v = Prefix(etag);
        Assert.Equal("public, max-age=31536000, immutable", (await A.Fetch($"{url}?v={v}")).Header("Cache-Control"));
        Assert.Equal("public, max-age=300", (await A.Fetch($"{url}?v=stale000")).Header("Cache-Control"));
        Assert.Equal(304, (await A.Fetch(url, configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", res.Header("ETag")))).Status);
        var head = await A.Fetch(url, method: HttpMethod.Head);
        Assert.Equal((200, (long?)Png.Length), (head.Status, head.Response.Content.Headers.ContentLength));
        var range = await A.Fetch(url, configure: r => r.Headers.TryAddWithoutValidation("Range", "bytes=2-5"));
        Assert.Equal((206, $"bytes 2-5/{Png.Length}"), (range.Status, range.Header("Content-Range")));
        Assert.Equal(Png[2..6], range.Bytes);
        Assert.Equal(4, (await A.Fetch(url, configure: r => r.Headers.TryAddWithoutValidation("Range", "bytes=-4"))).Bytes.Length);
        var bad = await A.Fetch(url, configure: r => r.Headers.TryAddWithoutValidation("Range", $"bytes={Png.Length + 5}-"));
        Assert.Equal((416, $"bytes */{Png.Length}"), (bad.Status, bad.Header("Content-Range")));
        var stale = await A.Fetch(url, configure: r => { r.Headers.TryAddWithoutValidation("Range", "bytes=2-5"); r.Headers.TryAddWithoutValidation("If-Range", "\"other\""); });
        Assert.Equal((200, Png.Length), (stale.Status, stale.Bytes.Length));
        Assert.Equal(404, (await A.Fetch($"{SiteTestHost.Public}/media/01ARZ3NDEKTSV4RRFFQ69G5FAV/x.png")).Status);
        Assert.Equal(404, (await A.Fetch($"{SiteTestHost.Public}/media/not-an-id/x.png")).Status);
        // overwritten: the new bytes and etag are served, the old ?v= is no longer immutable
        var newer = Png.Concat(new byte[3]).ToArray();
        await H.PutFileAsync(m["path"]!.GetValue<string>(), newer);
        var fresh = await A.Fetch($"{url}?v={v}");
        Assert.Equal(newer, fresh.Bytes);
        Assert.Equal("public, max-age=300", fresh.Header("Cache-Control"));
        // gone
        await H.DropFileAsync(m["path"]!.GetValue<string>());
        Assert.Equal(404, (await A.Fetch(url)).Status);
    }

    [Fact]
    public async Task The_bundle_carries_the_media_url_with_v_and_the_zip_export_carries_the_file()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png, "hero.png", new() { ["alt"] = "Hero alt", ["width"] = "1", ["height"] = "1" })).Body!;
        var page = await A.Page(_siteId, $$"""{ "title": "Pics", "slug": "pics", "document": {{DocOf(ImageBlock("img1", Id(m)))}} }""");
        var bundle = (await A.BundleOf(_siteId, [_home, Id(page)]))["bundle"]!;
        var versioned = $"{m["url"]!.GetValue<string>()}?v={Prefix(m["etag"]!.GetValue<string>())}";
        bundle["media"]![Id(m)].AssertHolds($$"""{ "url": "{{versioned}}", "alt": "Hero alt", "width": 1, "height": 1, "contentType": "image/png" }""");
        // a published page that shows the image: the version's zip export carries the file
        var version = await H.PublishAsync(_siteId, [_home, Id(page)], html: p => $"<!doctype html><html><body><img src=\"{versioned}\" alt=\"Hero alt\"></body></html>");
        var zip = await A.Get($"/versions/{Id(version)}/export");
        Assert.Equal(200, zip.Status);
        Assert.Contains($"media/{Id(m)}/hero.png", Encoding.Latin1.GetString(zip.Bytes));
    }

    [Fact]
    public async Task Usage_and_unlinking_a_file_used_by_a_page_draft_or_published_revision_as_a_logo_favicon_or_og_image_is_409_in_use_unlinking_leaves_the_file_in_Files()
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
        // only the link went
        Assert.Equal("file", (await H.Files.StatAsync(m["path"]!.GetValue<string>())).Type);
        Assert.Equal(201, (await Link(_siteId, new { path = m["path"]!.GetValue<string>(), alt = "again" })).Status);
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
    public async Task MediaFolder_uploads_go_there_created_on_the_first_upload_only_a_site_admin_changes_it_it_must_be_an_absolute_path_without_dotdot()
    {
        await StartSite();
        var site = (await A.Get($"/sites/{_siteId}")).Body!;
        Assert.Equal("", site["mediaFolder"]!.GetValue<string>());
        foreach (var bad in new[] { "relative/dir", "/a/../b" })
        {
            var res = await A.Put($"/sites/{_siteId}", new { mediaFolder = bad });
            Assert.Equal((bad, 400, "mediaFolder"), (bad, res.Status, res.Field));
        }
        var set = await A.Put($"/sites/{_siteId}", new { mediaFolder = "/brand//assets/" });
        Assert.Equal((200, "/brand/assets"), (set.Status, set["mediaFolder"].GetValue<string>()));
        await Assert.ThrowsAnyAsync<Exception>(() => H.Files.StatAsync("/brand"));
        var up = await A.Upload(_siteId, Png, "logo.png", Alt("Logo"));
        Assert.Equal("/brand/assets/logo.png", up["path"].GetValue<string>());
        Assert.Equal("file", (await H.Files.StatAsync("/brand/assets/logo.png")).Type);
        Assert.Equal("", (await A.Put($"/sites/{_siteId}", new { mediaFolder = "" })).Body!["mediaFolder"]!.GetValue<string>());
        // only a site administrator sets it
        var denied = await A.Put($"/sites/{_siteId}", new { mediaFolder = "/x" }, "ed;site:read,site:edit,site:design");
        Assert.Equal((403, "mediaFolder"), (denied.Status, denied.Field));
    }

    [Fact]
    public async Task With_no_writable_root_an_upload_is_409_no_writable_root_linking_still_works_an_explicit_folder_on_a_read_only_storage_is_refused()
    {
        var seed = new InMemoryFileStorageProvider();
        await seed.MkdirAsync("/ro", true);
        await seed.WriteFileAsync("/ro/a.png", Png);
        await StartSite(storage: new ReadOnlyFileStorageProvider(seed));
        var up = await A.Upload(_siteId, Png, "x.png");
        Assert.Equal((409, "no_writable_root", "mediaFolder"), (up.Status, up.Code, up.Field));
        Assert.Equal(201, (await Link(_siteId, new { path = "/ro/a.png", alt = "a" })).Status);
        await A.Put($"/sites/{_siteId}", new { mediaFolder = "/ro/up" });
        Assert.True((await A.Upload(_siteId, Png, "y.png")).Status >= 400);
    }

    [Fact]
    public async Task Deleting_a_site_removes_its_links_never_the_files()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png, "one.png")).Body!;
        await A.Delete($"/sites/{_siteId}");
        Assert.Equal("file", (await H.Files.StatAsync(m["path"]!.GetValue<string>())).Type);
        Assert.Equal(404, (await A.Get($"/media/{Id(m)}")).Status);
    }

    [Fact]
    public async Task Without_the_filesystem_service_the_media_routes_answer_503_files_unavailable()
    {
        await StartSite(files: false);
        var res = await A.Upload(_siteId, Png);
        Assert.Equal((503, "files_unavailable"), (res.Status, res.Code));
        Assert.Equal(503, (await Link(_siteId, new { path = "/a.png", alt = "x" })).Status);
    }

    [Fact]
    public async Task GET_site_has_the_read_only_mediaFolderResolved_the_set_folder_the_default_never_written_never_in_the_list_or_the_bundle()
    {
        await StartSite();
        async Task<JsonNode> Got() => (await A.Get($"/sites/{_siteId}")).Body!;
        Assert.Equal("/site-media/demo", (await Got())["mediaFolderResolved"]!.GetValue<string>());
        var set = await A.Put($"/sites/{_siteId}", new { mediaFolder = "/brand/assets", mediaFolderResolved = "/evil" });
        Assert.Equal((200, "/brand/assets"), (set.Status, set["mediaFolder"].GetValue<string>()));
        Assert.Equal("/brand/assets", (await Got())["mediaFolderResolved"]!.GetValue<string>());
        await A.Put($"/sites/{_siteId}", new { mediaFolder = "" });
        Assert.Equal("/site-media/demo", (await Got())["mediaFolderResolved"]!.GetValue<string>());
        Assert.False((await A.Get("/sites")).Items[0]!.AsObject().ContainsKey("mediaFolderResolved"));
        Assert.False(set.Body!.AsObject().ContainsKey("mediaFolderResolved"));
        var bundle = (await A.Post($"/sites/{_siteId}/bundle", new { publish = new[] { _home } })).Body!["bundle"]!;
        Assert.DoesNotContain("mediaFolderResolved", bundle.ToJsonString());
    }

    [Fact]
    public async Task MediaFolderResolved_is_null_with_no_writable_root_and_without_the_Files_service()
    {
        await StartSite(storage: new ReadOnlyFileStorageProvider(new InMemoryFileStorageProvider()));
        Assert.Null((await A.Get($"/sites/{_siteId}")).Body!["mediaFolderResolved"]);
        await H.DisposeAsync();
        await StartSite(files: false);
        Assert.Null((await A.Get($"/sites/{_siteId}")).Body!["mediaFolderResolved"]);
    }

    [Fact]
    public async Task Audits_upload_link_update_and_unlink()
    {
        await StartSite();
        var m = (await A.Upload(_siteId, Png)).Body!;
        await H.PutFileAsync("/x/l.png", Png);
        await Link(_siteId, new { path = "/x/l.png", alt = "l" });
        await A.Put($"/media/{Id(m)}", """{ "alt": "new" }""");
        await A.Delete($"/media/{Id(m)}");
        var events = await H.AuditEventsAsync();
        foreach (var e in new[] { "site.media.upload", "site.media.link", "site.media.update", "site.media.delete" }) Assert.Contains(e, events);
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
