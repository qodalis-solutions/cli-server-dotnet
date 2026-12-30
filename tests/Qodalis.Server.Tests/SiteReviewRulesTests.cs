using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The review rules of the Node plugin that the .NET plugin must keep (CHOICES "Last review rules" and "Batch 14 rules": 14a-14f, the form post's JSON, the ASCII
/// <c>Location</c>, the upload size from <c>maxUploadMb</c>), on the in-memory store and on SQLite. The two that only a real listener shows run on Kestrel.
/// </summary>
public abstract class SiteReviewRulesTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static async Task<(string SiteId, string Home)> Basic(SiteApi a)
    {
        var site = await a.Site();
        return (Id(site), Id(site, "homePageId"));
    }

    // ------------------------------------------------------------------ 14f: the public form post takes JSON as well as urlencoded

    [Fact]
    public async Task T14f_the_public_form_post_takes_JSON_as_well_as_urlencoded_with_the_same_64_KB_limit_and_reads_only_the_declared_fields()
    {
        await Start();
        var (siteId, _) = await Basic(A);
        var form = await A.Form(siteId);
        var json = await A.PostJsonBody(Id(form), """{ "a": "x", "extra": "ignored" }""");
        Assert.Equal(201, json.Status);
        Assert.True((await A.Get($"/forms/{Id(form)}/submissions")).Items[0]!["data"].Same("""{ "a": "x" }"""));
        var big = await A.PostJsonBody(Id(form), "{\"a\":\"" + new string('x', 70 * 1024) + "\"}");
        Assert.Equal((413, "too_large"), (big.Status, big.Code));
        // the field count is bounded by the 64 KB and by the form, not by a count of keys
        var many = "{" + string.Join(",", Enumerable.Range(0, 5000).Select(i => $"\"k{i}\":\"v\"")) + ",\"a\":\"y\"}";
        var wide = await A.PostJsonBody(Id(form), many);
        Assert.Equal((201, 2), (wide.Status, (await A.Get($"/forms/{Id(form)}/submissions")).Body!["total"]!.GetValue<int>()));
        // a declared length over the limit is refused whatever the type, before the body is read
        var declared = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{Id(form)}") { Content = new StringContent("a=" + new string('x', 65 * 1024), Encoding.UTF8, "application/x-www-form-urlencoded") };
        declared.Headers.TryAddWithoutValidation("Accept", "application/json");
        var response = await H.Client.SendAsync(declared);
        Assert.Equal(413, (int)response.StatusCode);
        Assert.Equal(2, (await A.Get($"/forms/{Id(form)}/submissions")).Body!["total"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------ 14a, 14b: the publish state

    [Fact]
    public async Task T14a_a_save_that_runs_while_a_publish_or_an_activation_commits_never_writes_the_publish_state_back()
    {
        await Start();
        var (siteId, home) = await Basic(A);
        var page = Id(await A.Page(siteId, """{ "title": "P", "slug": "p" }"""));
        await A.Publish(siteId, [home, page]);
        var store = H.Service.Store;
        // a save that read the records before the publish (stale publish state) finishes after it
        var staleSite = (await store.GetSiteAsync(siteId))!;
        var stalePage = (await store.GetPageAsync(page))!;
        await A.Publish(siteId, [home, page]);
        var activeAfter = (await store.GetSiteAsync(siteId))!.ActiveVersionId;
        Assert.NotEqual(staleSite.ActiveVersionId, activeAfter);
        await store.SaveSiteAsync(staleSite with { Title = "Renamed", Revision = staleSite.Revision + 1 }, false);
        var siteNow = (await store.GetSiteAsync(siteId))!;
        Assert.Equal(("Renamed", activeAfter), (siteNow.Title, siteNow.ActiveVersionId));
        // a page saved from a draft state while it was published meanwhile
        await store.SavePageAsync(stalePage with { Status = "draft", PublishedRevision = null, PublishedAt = null, Title = "Edited" }, false, null, 50);
        var stored = (await store.GetPageAsync(page))!;
        Assert.Equal(("Edited", "published", true), (stored.Title, stored.Status, stored.PublishedRevision != null));
        Assert.NotNull(stored.PublishedAt);
        // an activation that finishes before a save: the save does not take it back
        var old = (await A.Get($"/sites/{siteId}/versions")).Items.First(v => !v!["active"]!.GetValue<bool>())!;
        var beforeActivate = (await store.GetSiteAsync(siteId))!;
        Assert.Equal(200, (await A.Post($"/versions/{Id(old)}/activate")).Status);
        await store.SaveSiteAsync(beforeActivate with { Description = "late", Revision = beforeActivate.Revision + 1 }, false);
        Assert.Equal(Id(old), (await store.GetSiteAsync(siteId))!.ActiveVersionId);
        // a create writes the publish state it is given
        var created = (await store.GetPageAsync(page))! with { Id = "01ARZ3NDEKTSV4RRFFQ69G5FD1", Slug = "q", Status = "published", PublishedRevision = 1, PublishedAt = "2026-12-01T00:00:00.000Z" };
        await store.SavePageAsync(created, true, null, 50);
        Assert.Equal(("published", 1), ((await store.GetPageAsync(created.Id))!.Status, (await store.GetPageAsync(created.Id))!.PublishedRevision));
    }

    [Fact]
    public async Task T14a_the_revision_pruning_of_a_save_keeps_the_published_revision_as_stored()
    {
        await Start();
        var (siteId, home) = await Basic(A);
        var page = Id(await A.Page(siteId, """{ "title": "P", "slug": "p" }"""));
        await A.Publish(siteId, [home, page]);
        var store = H.Service.Store;
        var published = (await store.GetPageAsync(page))!.PublishedRevision!.Value;
        for (var i = 2; i <= 5; i++)
        {
            var current = (await store.GetPageAsync(page))! with { Revision = i, Title = $"T{i}" };
            await store.SavePageAsync(current, false, new RevisionRecord(page, i, current.Snapshot(), current.UpdatedAt, null), 50, i - 1);
        }
        // the saved record says "not published" (it read the page before the publish); keeping only the last revision still keeps the stored published one
        var stale = (await store.GetPageAsync(page))! with { Revision = 6, Title = "T6", Status = "draft", PublishedRevision = null };
        await store.SavePageAsync(stale, false, new RevisionRecord(page, 6, stale.Snapshot(), stale.UpdatedAt, null), 1, 5);
        Assert.NotNull(await store.GetRevisionAsync(page, published));
        Assert.NotNull(await store.GetRevisionAsync(page, 6));
        Assert.Null(await store.GetRevisionAsync(page, 3));
        Assert.Equal(published, (await store.GetPageAsync(page))!.PublishedRevision);
    }

    [Fact]
    public async Task T14b_activations_and_publishes_of_one_site_are_serialised_two_activations_at_once_leave_one_consistent_active_version()
    {
        await Start();
        var (siteId, home) = await Basic(A);
        for (var i = 0; i < 3; i++) await A.Publish(siteId, [home]);
        var inactive = (await A.Get($"/sites/{siteId}/versions")).Items.Where(v => !v!["active"]!.GetValue<bool>()).Take(2).Select(v => Id(v!)).ToArray();
        var results = await Task.WhenAll(inactive.Select(v => A.Post($"/versions/{v}/activate")));
        Assert.All(results, r => Assert.Equal(200, r.Status));
        var after = (await A.Get($"/sites/{siteId}/versions")).Items.Where(v => v!["active"]!.GetValue<bool>()).ToList();
        Assert.Single(after);
        Assert.Contains(Id(after[0]!), inactive);
        // a version that is gone is read again inside the lock: 404, never an active version that does not exist
        var gone = (await A.Get($"/sites/{siteId}/versions")).Items.First(v => !v!["active"]!.GetValue<bool>())!;
        Assert.Equal(204, (await A.Delete($"/versions/{Id(gone)}")).Status);
        Assert.Equal(404, (await A.Post($"/versions/{Id(gone)}/activate")).Status);
        Assert.NotEqual(Id(gone), (await H.Service.Store.GetSiteAsync(siteId))!.ActiveVersionId);
    }

    // ------------------------------------------------------------------ 14c: the content type of a build file

    [Fact]
    public async Task T14c_the_content_type_of_an_uploaded_file_is_decided_by_its_path_stored_and_served_with_charset_utf_8_whatever_the_upload_claims()
    {
        await Start();
        var (siteId, home) = await Basic(A);
        var claims = new[] { "text/html; charset=utf-16le", "TEXT/HTML ; foo=bar", "text/html;\r\nX-Injected: 1" };
        foreach (var claim in claims)
        {
            var res = await A.TryPublish(siteId, [home], null, null, (files, _) =>
            {
                foreach (var f in files.OfType<JsonObject>().Where(f => f["contentType"]!.GetValue<string>().StartsWith("text/html", StringComparison.Ordinal))) f["contentType"] = claim;
            });
            Assert.Equal((claim, 201), (claim, res.Status));
            var stored = await H.Service.Store.ListVersionFilesAsync(res.Id);
            Assert.Equal(["text/html; charset=utf-8"], stored.Where(f => f.Path == "/").Select(f => f.ContentType));
            Assert.All(stored, f => Assert.EndsWith("; charset=utf-8", f.ContentType));
            var served = await A.Fetch("/demo", "demo.example.com");
            Assert.Equal((200, "text/html; charset=utf-8"), (served.Status, served.Header("Content-Type")));
        }
        // the claimed base type still has to be the path's
        var wrong = await A.TryPublish(siteId, [home], null, null, (files, _) =>
        {
            foreach (var f in files.OfType<JsonObject>().Where(f => f["path"]!.GetValue<string>() == "/")) f["contentType"] = "text/plain; charset=utf-8";
        });
        Assert.Equal((400, "invalid_build"), (wrong.Status, wrong.Code));
        Assert.Equal("text/html; charset=utf-8", SiteService.StoredContentType("/", "text/html; charset=utf-16le"));
        Assert.Equal("text/html; charset=utf-8", SiteService.StoredContentType("/a/b", "TEXT/HTML"));
        Assert.Equal("text/css; charset=utf-8", SiteService.StoredContentType("/style.css", "text/css; charset=iso-8859-1"));
    }

    // ------------------------------------------------------------------ the Location of a redirect is ASCII

    [Fact]
    public async Task A_redirect_to_a_non_ASCII_target_is_a_301_with_an_ASCII_Location_on_a_real_Kestrel_listener()
    {
        await Start(kestrel: true);
        var (siteId, home) = await Basic(A);
        await A.Publish(siteId, [home]);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/old", "toPath": "/über" }""")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/ext", "toPath": "https://例子.com/a b?q=é" }""")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/pct", "toPath": "/a%20b%zz" }""")).Status);
        var internalTarget = await A.Fetch("/demo/old");
        Assert.Equal((301, "/demo/%C3%BCber"), (internalTarget.Status, internalTarget.Location));
        var external = await A.Fetch("/demo/ext");
        Assert.Equal((301, "https://xn--fsqu00a.com/a%20b?q=%C3%A9"), (external.Status, external.Location));
        var escapes = await A.Fetch("/demo/pct");
        Assert.Equal((301, "/demo/a%20b%25zz"), (escapes.Status, escapes.Location));
        // an ASCII target is untouched
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/redirects", """{ "fromPath": "/plain", "toPath": "/new?a=1#top" }""")).Status);
        Assert.Equal("/demo/new?a=1#top", (await A.Fetch("/demo/plain")).Location);
    }

    [Theory]
    [InlineData("/über", "/%C3%BCber")]
    [InlineData("/a b", "/a%20b")]
    [InlineData("/a%20b", "/a%20b")]
    [InlineData("/100%", "/100%25")]
    [InlineData("/x?y=ü&z=1#é", "/x?y=%C3%BC&z=1#%C3%A9")]
    [InlineData("/a\"b<c>d", "/a%22b%3Cc%3Ed")]
    [InlineData("/😀", "/%F0%9F%98%80")]
    [InlineData("https://例子.com/", "https://xn--fsqu00a.com/")]
    [InlineData("https://user@例子.com:8080/p", "https://user@xn--fsqu00a.com:8080/p")]
    [InlineData("https://example.com/ü", "https://example.com/%C3%BC")]
    [InlineData("/ok/path?a=1", "/ok/path?a=1")]
    public void SiteLocation_encodes_as_encodeurl_does_with_a_punycode_host(string location, string expected) => Assert.Equal(expected, SiteLocation.Encode(location));

    [Fact]
    public async Task An_unsafe_request_path_answers_the_sites_own_404_design_as_node_does()
    {
        await Start();
        var (siteId, home) = await Basic(A);
        await A.Publish(siteId, [home]);
        foreach (var path in new[] { "/demo//evil.com", "/demo/a%5Cb", "/demo/%2F%2Fevil.com" })
        {
            var res = await A.Fetch(path);
            Assert.Equal((path, 404, true), (path, res.Status, res.Text.Contains("Page not found")));
            Assert.Null(res.Location);
        }
    }

    // ------------------------------------------------------------------ uploads are limited by maxUploadMb, not by Kestrel's 30 MB

    [Fact]
    public async Task An_upload_above_Kestrels_30_MB_default_is_taken_when_maxUploadMb_allows_it_and_refused_as_too_large_above_it()
    {
        await Start(o => o.MaxUploadMb = 40, kestrel: true);
        var (siteId, _) = await Basic(A);
        var bytes = new byte[35 * 1024 * 1024];
        SiteTestHost.Png.CopyTo(bytes, 0);
        var ok = await A.Upload(siteId, bytes);
        Assert.Equal(201, ok.Status);
        var huge = new byte[41 * 1024 * 1024];
        SiteTestHost.Png.CopyTo(huge, 0);
        var refused = await A.Upload(siteId, huge);
        Assert.Equal((413, "too_large"), (refused.Status, refused.Code));
    }
}

public sealed class SiteReviewRulesMemoryTests() : SiteReviewRulesTests(SiteStoreKind.Memory);

public sealed class SiteReviewRulesSqliteTests() : SiteReviewRulesTests(SiteStoreKind.Sqlite);

/// <summary>Contract 14d: the iframe check reads whole attribute names.</summary>
public class SiteIframeCheckTests
{
    private const string Yt = "https://www.youtube-nocookie.com/embed/x";
    private const string Outside = "an <iframe> outside the video hosts";

    [Theory]
    [InlineData("<iframe src=\"" + Yt + "\"></iframe>", null)]
    [InlineData("<iframe class=a SRC='" + Yt + "' title=t></iframe>", null)]
    [InlineData("<iframe\nsrc=" + Yt + "></iframe>", null)]
    [InlineData("<iframe data-src=\"" + Yt + "\" src=\"https://evil.example/\"></iframe>", Outside)]
    [InlineData("<iframe data-src=\"" + Yt + "\"></iframe>", Outside)]
    [InlineData("<iframe xsrc=\"" + Yt + "\" src=\"https://evil.example/\"></iframe>", Outside)]
    [InlineData("<iframe src=\"https://evil.example/\" src=\"" + Yt + "\"></iframe>", Outside)]
    [InlineData("<iframe src=\"" + Yt + "\" src=\"https://evil.example/\"></iframe>", null)]
    [InlineData("<iframe title=\"src=" + Yt + "\" src=\"https://evil.example/\"></iframe>", Outside)]
    [InlineData("<iframe></iframe>", Outside)]
    [InlineData("<iframe ſrc=\"" + Yt + "\"></iframe>", Outside)]
    public void T14d_data_src_is_not_src_the_first_real_src_counts_a_tag_without_one_is_refused(string html, string? verdict) => Assert.Equal(verdict, SiteHtmlChecks.UnsafeHtml(html));

    [Fact]
    public void T14d_the_check_stays_linear_on_2_MB_of_attributes()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        SiteHtmlChecks.UnsafeHtml("<iframe " + string.Concat(Enumerable.Repeat("a=\"", 700_000)) + ">");
        SiteHtmlChecks.UnsafeHtml(string.Concat(Enumerable.Repeat("<iframe a=b", 150_000)));
        SiteHtmlChecks.UnsafeHtml(string.Concat(Enumerable.Repeat("<iframe " + string.Concat(Enumerable.Repeat("x ", 10)), 100_000)));
        Assert.True(watch.ElapsedMilliseconds < 1500, $"took {watch.ElapsedMilliseconds} ms");
    }
}
