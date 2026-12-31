using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Only a page (<c>text/html</c> by its path) is ever filled and sent with the page policy: every other file of a version is sandboxed with nothing loadable and never sniffed, an upload refuses a region
/// marker or an XML document (but the engine's <c>sitemap.xml</c>) in a file that is not a page, and the page policy takes outside script hosts only from the version's recorded <c>scriptHosts</c>.
/// </summary>
public abstract class SiteNonHtmlFilesTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string NonHtmlCsp = "sandbox; default-src 'none'";
    private const string Xhtml = """<html xmlns="http://www.w3.org/1999/xhtml"><!--qs:x--><body><script src="https://evil.example/x.js"></script></body></html>""";

    private async Task<(string SiteId, string Home)> Begin()
    {
        await Start(spy: true);
        var site = await A.Site("""{ "pathPrefix": "/demo" }""");
        return (Id(site), Id(site, "homePageId"));
    }

    private static JsonObject File(string path, string type, string content) => new() { ["path"] = path, ["contentType"] = type, ["content"] = content };

    /// <summary>What an older release (or a bug) could have stored: the files go into the version as they are, past the build check.</summary>
    private void Force(params VersionFileRecord[] files) =>
        H.Spy!.Before["CommitPublishAsync"] = args =>
        {
            var command = (PublishCommit)args[0]!;
            args[0] = command with { Files = command.Files.Concat(files).ToList() };
            return Task.CompletedTask;
        };

    [Fact]
    public async Task An_uploaded_xml_with_an_xhtml_root_a_region_marker_and_an_https_script_is_refused()
    {
        var (siteId, home) = await Begin();
        var res = await A.TryPublish(siteId, [home], change: (files, _) => files.Add(File("/feed.xml", "application/xml", Xhtml)));
        Assert.Equal((400, "invalid_build"), (res.Status, res.Code));
    }

    [Theory]
    [InlineData("/feed.xml", "application/xml", "<rss/>")]
    [InlineData("/doc.xhtml", "application/xml", "<html/>")]
    [InlineData("/doc.htm", "text/html", "<html/>")]
    [InlineData("/doc.svg", "application/xml", "<svg/>")]
    [InlineData("/notes.txt", "text/plain", "a <!--qs:x--> b")]
    [InlineData("/assets/a.css", "text/css", "/* <!--qs:x--> */")]
    public async Task Other_non_HTML_files_that_are_documents_or_hold_a_region_marker_are_refused(string path, string type, string content)
    {
        var (siteId, home) = await Begin();
        var res = await A.TryPublish(siteId, [home], change: (files, _) => files.Add(File(path, type, content)));
        Assert.Equal(400, res.Status);
    }

    [Fact]
    public async Task The_engines_sitemap_and_robots_still_upload_and_are_sent_sandboxed()
    {
        var (siteId, home) = await Begin();
        await A.Publish(siteId, [home]);
        foreach (var (path, type) in new[] { ("/demo/sitemap.xml", "application/xml"), ("/demo/robots.txt", "text/plain") })
        {
            var got = await A.Fetch(path);
            Assert.Equal(200, got.Status);
            Assert.StartsWith(type, got.Header("Content-Type"));
            Assert.Equal(NonHtmlCsp, got.Header("Content-Security-Policy"));
            Assert.Equal("nosniff", got.Header("X-Content-Type-Options"));
        }
    }

    [Theory]
    [InlineData("/feed.xml", "application/xml", "application/xml")]
    [InlineData("/doc.xhtml", "application/xhtml+xml", "application/octet-stream")]
    [InlineData("/pic.svg", "image/svg+xml", "application/octet-stream")]
    [InlineData("/page.htm", "text/html", "application/octet-stream")]
    public async Task A_file_already_stored_is_sent_sandboxed_unfilled_and_with_the_type_of_its_path(string path, string storedType, string servedType)
    {
        var (siteId, home) = await Begin();
        Force(new VersionFileRecord(path, storedType, 200, Xhtml, "\"forced\""));
        Assert.Equal(201, (await A.TryPublish(siteId, [home])).Status);
        var got = await A.Fetch("/demo" + path);
        Assert.Equal(200, got.Status);
        var csp = got.Header("Content-Security-Policy")!;
        Assert.Equal(NonHtmlCsp, csp);
        Assert.DoesNotContain("evil.example", csp);
        Assert.Equal("nosniff", got.Header("X-Content-Type-Options"));
        Assert.StartsWith(servedType, got.Header("Content-Type"));
        Assert.Equal(Xhtml, got.Text);
    }

    [Fact]
    public async Task A_stored_page_links_an_https_script_only_from_a_host_the_version_recorded()
    {
        var (siteId, home) = await Begin();
        Force(new VersionFileRecord("/forced", "text/html; charset=utf-8", 200, "<!doctype html><html><body><script src=\"https://evil.example/x.js\"></script></body></html>", "\"forced\""));
        Assert.Equal(201, (await A.TryPublish(siteId, [home])).Status);
        var got = await A.Fetch("/demo/forced");
        Assert.Equal(200, got.Status);
        Assert.DoesNotContain("evil.example", got.Header("Content-Security-Policy"));
    }
    private const string Region = "<!--qs:list {\"collection\":\"fake/posts\",\"filters\":[],\"sort\":null,\"size\":1000,\"paged\":false,\"months\":[],\"unavailable\":\"\"}--><!--qs:each--><url><loc>https://demo.example.com/p/{{key|seg}}</loc></url><!--/qs:each--><!--/qs:list-->";

    private static string Sitemap(string inner) => $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n{inner}\n</urlset>\n";

    private static void SetSitemap(JsonArray files, string content) => files.OfType<JsonObject>().Single(f => f["path"]!.GetValue<string>() == "/sitemap.xml")["content"] = content;

    [Fact]
    public async Task A_site_with_a_base_address_and_a_dynamic_list_publishes_its_sitemap_with_the_engines_region_and_serves_it_sandboxed()
    {
        var (siteId, home) = await Begin();
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", new { baseUrl = "https://demo.example.com" })).Status);
        var res = await A.TryPublish(siteId, [home], change: (files, _) => SetSitemap(files, Sitemap("<url><loc>https://demo.example.com/demo</loc></url>\n" + Region)));
        Assert.True(res.Status == 201, res.Text);
        var got = await A.Fetch("/demo/sitemap.xml");
        Assert.Equal(200, got.Status);
        Assert.Equal(NonHtmlCsp, got.Header("Content-Security-Policy"));
        Assert.Equal("nosniff", got.Header("X-Content-Type-Options"));
        Assert.StartsWith("application/xml", got.Header("Content-Type"));
        Assert.DoesNotContain("<!--qs:", got.Text);
    }

    [Theory]
    [InlineData("<script src=\"https://evil.example/x.js\"></script>")]
    [InlineData("<html xmlns=\"http://www.w3.org/1999/xhtml\"></html>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]
    [InlineData("<!--qs:item {\"collection\":\"fake/posts\"}-->")]
    [InlineData("<!--qs:if x-->y<!--/qs:if-->")]
    public async Task The_sitemap_may_hold_only_the_engines_markers_and_no_script_or_document(string extra)
    {
        var (siteId, home) = await Begin();
        var res = await A.TryPublish(siteId, [home], change: (files, _) => SetSitemap(files, Sitemap(Region + extra)));
        Assert.Equal((400, "invalid_build"), (res.Status, res.Code));
    }
}

public sealed class SiteNonHtmlFilesMemoryTests() : SiteNonHtmlFilesTests(SiteStoreKind.Memory);

public sealed class SiteNonHtmlFilesSqliteTests() : SiteNonHtmlFilesTests(SiteStoreKind.Sqlite);
