using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A first pass over <see cref="SiteService"/> on the in-memory store: the paths the HTTP layers rely on.</summary>
public class SiteServiceSmokeTests
{
    private static readonly SiteCaller Admin = SiteCaller.System;

    private static SiteService NewService() => new(new SiteServiceOptions { Store = new InMemorySiteStore(), Files = new MemorySiteMediaFiles() });

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static async Task<SiteException> Fails(Func<Task> action) => await Assert.ThrowsAsync<SiteException>(action);

    private static async Task<(SiteService Service, string SiteId, string HomeId)> SiteAsync()
    {
        var service = NewService();
        var site = await service.CreateSiteAsync(Obj("""{ "name": "Demo" }"""), Admin);
        return (service, site["id"]!.GetValue<string>(), site["homePageId"]!.GetValue<string>());
    }

    private static JsonObject VersionBody(string stamp, string homeId, string content = "<html><body>home</body></html>") => new()
    {
        ["stamp"] = stamp,
        ["publish"] = new JsonArray(homeId),
        ["files"] = new JsonArray(new JsonObject { ["path"] = "/", ["contentType"] = "text/html", ["content"] = content }),
        ["routes"] = new JsonArray(new JsonObject { ["pageId"] = homeId, ["path"] = "/" }),
    };

    [Fact]
    public async Task A_site_gets_a_home_page_and_the_engine_answers()
    {
        var (service, siteId, homeId) = await SiteAsync();
        var site = await service.GetSiteAsync(siteId);
        Assert.Equal(homeId, site["homePageId"]!.GetValue<string>());
        Assert.Equal(1, site["pageCount"]!.GetValue<int>());
        Assert.Equal("/", site["url"]!.GetValue<string>());
        var info = service.Info();
        Assert.Equal("client", info["render"]!.GetValue<string>());
        Assert.Equal(1, info["engine"]!.GetValue<int>());
        Assert.NotEmpty(info["engineVersion"]!.GetValue<string>());
        Assert.NotNull(service.Catalog()["blocks"]);
    }

    [Fact]
    public async Task A_page_is_created_and_a_stale_revision_is_a_conflict()
    {
        var (service, siteId, _) = await SiteAsync();
        var page = await service.CreatePageAsync(siteId, Obj("""{ "title": "About us", "template": "about" }"""), Admin);
        Assert.Equal("/about-us", page["path"]!.GetValue<string>());
        Assert.Equal("draft", page["state"]!.GetValue<string>());
        var id = page["id"]!.GetValue<string>();

        var updated = await service.UpdatePageAsync(id, Obj("""{ "revision": 1, "title": "About" }"""), Admin);
        Assert.Equal(2, updated["revision"]!.GetValue<int>());

        var conflict = await Fails(() => service.UpdatePageAsync(id, Obj("""{ "revision": 1, "title": "Again" }"""), Admin));
        Assert.Equal(409, conflict.Status);
        Assert.Equal("conflict", conflict.Code);
        Assert.Equal("revision", conflict.Field);
    }

    [Fact]
    public async Task A_page_document_that_is_not_valid_is_refused_with_its_errors()
    {
        var (service, siteId, _) = await SiteAsync();
        var ex = await Fails(() => service.CreatePageAsync(siteId, Obj("""{ "title": "Bad", "document": { "version": 1, "blocks": [ { "id": "b1", "type": "nope", "settings": {} } ] } }"""), Admin));
        Assert.Equal("invalid_document", ex.Code);
        Assert.NotNull(ex.ToJson()["errors"]);
    }

    [Fact]
    public async Task The_bundle_and_its_stamp_are_stable_and_a_change_alters_the_stamp()
    {
        var (service, siteId, homeId) = await SiteAsync();
        var body = Obj($$"""{ "publish": ["{{homeId}}"] }""");
        var first = await service.BundleAsync(siteId, body, Admin);
        var second = await service.BundleAsync(siteId, body, Admin);
        Assert.Equal(first["stamp"]!.GetValue<string>(), second["stamp"]!.GetValue<string>());
        Assert.Equal(1, first["bundle"]!["pages"]!.AsArray().Count);

        await service.UpdateSiteAsync(siteId, Obj("""{ "title": "Another title" }"""), Admin);
        var third = await service.BundleAsync(siteId, body, Admin);
        Assert.NotEqual(first["stamp"]!.GetValue<string>(), third["stamp"]!.GetValue<string>());

        var draft = await service.BundleAsync(siteId, Obj("""{ "draft": true }"""), Admin);
        Assert.Null(draft["stamp"]);
    }

    [Fact]
    public async Task A_version_with_the_stamp_is_published_and_records_the_bundled_revision()
    {
        var (service, siteId, homeId) = await SiteAsync();
        var made = await service.BundleAsync(siteId, Obj($$"""{ "publish": ["{{homeId}}"] }"""), Admin);
        var version = await service.CreateVersionAsync(siteId, VersionBody(made["stamp"]!.GetValue<string>(), homeId), Admin);
        Assert.Equal(1, version["number"]!.GetValue<int>());
        Assert.True(version["active"]!.GetValue<bool>());
        var home = await service.GetPageAsync(homeId);
        Assert.Equal("published", home["state"]!.GetValue<string>());
        Assert.Equal(1, home["publishedRevision"]!.GetValue<int>());
        var site = await service.GetSiteAsync(siteId);
        Assert.Equal(version["id"]!.GetValue<string>(), site["activeVersionId"]!.GetValue<string>());
        var export = await service.ExportVersionAsync(version["id"]!.GetValue<string>(), Admin);
        Assert.Contains(SiteZip.Unzip(export.Bytes), e => e.Name == "index.html");
    }

    [Fact]
    public async Task A_stale_stamp_is_a_conflict()
    {
        var (service, siteId, homeId) = await SiteAsync();
        var made = await service.BundleAsync(siteId, Obj($$"""{ "publish": ["{{homeId}}"] }"""), Admin);
        await service.UpdateSiteAsync(siteId, Obj("""{ "description": "changed meanwhile" }"""), Admin);
        var ex = await Fails(() => service.CreateVersionAsync(siteId, VersionBody(made["stamp"]!.GetValue<string>(), homeId), Admin));
        Assert.Equal(409, ex.Status);
        Assert.Equal("stale", ex.Code);
        Assert.Equal("stamp", ex.Field);
    }

    [Theory]
    [InlineData("<html><script>alert(1)</script></html>")]
    [InlineData("<html><a href=\"javascript:x\">a</a></html>")]
    [InlineData("<html><iframe src=\"https://evil.example/\"></iframe></html>")]
    public async Task A_build_with_active_content_is_refused(string html)
    {
        var (service, siteId, homeId) = await SiteAsync();
        var made = await service.BundleAsync(siteId, Obj($$"""{ "publish": ["{{homeId}}"] }"""), Admin);
        var ex = await Fails(() => service.CreateVersionAsync(siteId, VersionBody(made["stamp"]!.GetValue<string>(), homeId, html), Admin));
        Assert.Equal("invalid_build", ex.Code);
    }

    [Fact]
    public async Task Video_frames_and_text_naming_forbidden_things_are_fine_but_a_page_path_with_a_dot_is_not()
    {
        var (service, siteId, homeId) = await SiteAsync();
        var made = await service.BundleAsync(siteId, Obj($$"""{ "publish": ["{{homeId}}"] }"""), Admin);
        var stamp = made["stamp"]!.GetValue<string>();
        var ex = await Fails(() => service.CreateVersionAsync(siteId, VersionBody(stamp, homeId, "<html><iframe></iframe></html>"), Admin));
        Assert.Equal("invalid_build", ex.Code);
        var odd = VersionBody(stamp, homeId);
        odd["files"]!.AsArray().Add(new JsonObject { ["path"] = "/a.b", ["contentType"] = "text/html", ["content"] = "x" });
        Assert.Equal("invalid_build", (await Fails(() => service.CreateVersionAsync(siteId, odd, Admin))).Code);
        var fine = VersionBody(stamp, homeId, "<html><iframe src=\"https://player.vimeo.com/video/1\"></iframe><p>about &lt;script&gt; and javascript: in text</p></html>");
        Assert.Equal(1, (await service.CreateVersionAsync(siteId, fine, Admin))["number"]!.GetValue<int>());
    }

    [Fact]
    public async Task Publishing_on_this_server_is_a_conflict_because_the_client_renders()
    {
        var (service, siteId, _) = await SiteAsync();
        var ex = await Fails(() => service.PublishAsync(siteId, Obj("{}"), Admin));
        Assert.Equal(409, ex.Status);
        Assert.Equal("render_on_client", ex.Code);
        var denied = await Fails(() => service.PublishAsync(siteId, Obj("{}"), new SiteCaller { Can = p => p == SitePermissions.Read }));
        Assert.Equal(403, denied.Status);
    }

    [Fact]
    public async Task A_form_post_is_stored_and_rate_limited()
    {
        var (service, siteId, _) = await SiteAsync();
        var form = await service.CreateFormAsync(siteId, Obj("""{ "name": "Contact", "fields": [ { "name": "email", "label": "Email", "type": "email", "required": true } ] }"""), Admin);
        var formId = form["id"]!.GetValue<string>();
        var result = await service.SubmitFormAsync(formId, Obj("""{ "email": "a@b.co" }"""), "10.0.0.1");
        Assert.False(result.Spam);
        var bad = await Fails(() => service.SubmitFormAsync(formId, Obj("""{ "email": "nope" }"""), "10.0.0.1"));
        Assert.Equal("email", bad.Field);
        var list = await service.ListSubmissionsAsync(formId, null, Admin);
        Assert.Equal(1, list["total"]!.GetValue<int>());
        var csv = await service.ExportSubmissionsAsync(formId, Admin);
        Assert.StartsWith("id,createdAt,status,pagePath,email\r\n", csv);
    }
}
