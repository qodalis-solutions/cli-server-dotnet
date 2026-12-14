using System.Net;
using System.Text;
using System.Text.Json;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Content;
using static Qodalis.Cli.Tests.ContentTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>The cross-server parity rules of the content spec: limits, races, feeds, public routes, defaults.</summary>
public abstract partial class ContentTests
{
    private static string Long(int n, string prefix = "https://example.com/") => prefix + new string('a', n - prefix.Length);

    // ---------------------------------------------------------------- limits

    [Fact]
    public async Task EveryValue_IsValidatedToItsColumn_AndNulCharactersAreDropped()
    {
        await using var h = await StartAsync();
        async Task<string?> Field(object body) => (await h.PostAsync($"{Admin}/articles", body)).Body.TryGetProperty("field", out var f) ? f.GetString() : null;
        Assert.Equal("sourceUrl", await Field(new { title = "L", kind = "link", sourceUrl = Long(701) }));
        Assert.Equal("coverUrl", await Field(new { title = "L", coverUrl = Long(701) }));
        Assert.Equal("canonicalUrl", await Field(new { title = "L", canonicalUrl = Long(701) }));
        Assert.Equal("ogImageUrl", await Field(new { title = "L", ogImageUrl = Long(701) }));
        Assert.Equal("title", await Field(new { title = new string('t', 501) }));
        Assert.Equal("language", await Field(new { title = "L", language = "en-" + new string('x', 40) }));
        Assert.Equal("excerpt", await Field(new { title = "L", excerpt = new string('e', 2001) }));
        // the longest values fit
        var ok = await h.PostAsync($"{Admin}/articles", new { title = new string('t', 500), kind = "link", sourceUrl = Long(700), coverUrl = Long(700), canonicalUrl = Long(700), ogImageUrl = Long(700), excerpt = new string('e', 2000) });
        Assert.Equal(HttpStatusCode.Created, ok.Status);
        var nul = await h.PostAsync($"{Admin}/articles", new { title = "A\u0000B", body = "x\u0000y", tags = new[] { "t\u0000g" } });
        Assert.Equal("AB", Str(nul.Body, "title"));
        Assert.Equal("xy", Str(nul.Body, "body"));
        Assert.Equal("tg", nul.Body.GetProperty("tags")[0].GetString());
        Assert.Equal("summaryLength", Str((await h.PostAsync($"{Admin}/sources", Source("s1", more: new { summaryLength = 19 }))).Body, "field"));
        Assert.Equal("summaryLength", Str((await h.PostAsync($"{Admin}/sources", Source("s2", more: new { summaryLength = 2001 }))).Body, "field"));
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/sources", Source("s3", more: new { summaryLength = 2000 }))).Status);
    }

    [Fact]
    public async Task TheImporter_SkipsLongLinks_DropsLongImages_CutsTitles_AndNeverFailsTheRun()
    {
        await using var h = await StartAsync();
        var longLink = Long(701);
        h.Feeds.Answers["https://bank.example.com/long.xml"] = new(HttpStatusCode.OK, $$"""
            <?xml version="1.0"?><rss version="2.0"><channel><title>t</title>
            <item><title>Over-long link</title><link>{{longLink}}</link></item>
            <item><title>{{new string('T', 800)}}</title><link>https://example.com/cut</link><enclosure url="{{Long(900, "https://img.example.com/")}}" type="image/png"/></item>
            <item><title>Nul&#x0;char</title><link>https://example.com/nul</link></item>
            <item><title>Fine</title><link>https://example.com/fine</link></item>
            </channel></rss>
            """);
        await h.PostAsync($"{Admin}/sources", Source("long", "https://bank.example.com/long.xml", new { allowImages = true }));
        var result = await FetchAsync(h, "long");
        Assert.False(result.TryGetProperty("error", out _));
        Assert.Equal((4, 3, 1), (result.GetProperty("fetched").GetInt32(), result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
        var articles = await ArticlesAsync(h);
        var cut = articles.Single(a => Str(a, "sourceUrl") == "https://example.com/cut");
        Assert.Equal(500, Str(cut, "title").Length);
        Assert.Equal(JsonValueKind.Null, cut.GetProperty("coverUrl").ValueKind);
        Assert.Contains(articles, a => Str(a, "title") == "Fine");
    }

    // ---------------------------------------------------------------- feeds

    [Fact]
    public void Feeds_DecodeByTheirDeclaredEncoding_IgnoreADoctype_AndDropInvalidCharacters()
    {
        const string xml = """
            <?xml version="1.0" encoding="windows-1251"?>
            <!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <rss version="2.0"><channel><item><title>Курс &#x1;валют</title><link>https://example.com/a</link><description>описание</description></item></channel></rss>
            """;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(1251).GetBytes(xml);
        var item = Assert.Single(ContentImporter.Parse(new MemoryStream(bytes)));
        Assert.Equal("Курс валют", item.Title);
        Assert.Equal("описание", item.Summary);
    }

    [Fact]
    public async Task TheDownload_IsBoundedByTheFetchTimeout_Wholly()
    {
        await using var h = await StartAsync(o =>
        {
            o.FetchTimeout = TimeSpan.FromMilliseconds(300);
            o.FeedHandler = () => new SlowBodyHandler();
        });
        await h.PostAsync($"{Admin}/sources", Source("slow", "https://slow.example.com/feed.xml"));
        var started = DateTime.UtcNow;
        var result = await FetchAsync(h, "slow");
        Assert.Contains("did not answer", Str(result, "error"));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    private sealed class SlowBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(cancellationToken)) });

        private sealed class SlowStream(CancellationToken token) : Stream
        {
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken).Token);
                return 0;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                return 0;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Theory]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("64:ff9b:1::a00:1", false)]
    [InlineData("2002:7f00:1::", false)]
    [InlineData("2002:0808:0808::", true)]
    [InlineData("::10.0.0.1", false)]
    [InlineData("::8.8.8.8", true)]
    [InlineData("::ffff:0:10.0.0.1", false)]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", true)]
    [InlineData("2001:0:4136:e378:8000:63bf:f5ff:fffe", false)]
    [InlineData("100::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("93.184.216.34", true)]
    public void IsPublicAddress_JudgesEmbeddedIPv4(string address, bool expected) =>
        Assert.Equal(expected, ContentImporter.IsPublicAddress(IPAddress.Parse(address)));

    [Fact]
    public async Task RssAndAtom_CarryTheirOwnLinks_TheDescription_AndTheCategories()
    {
        await using var h = await StartAsync(o =>
        {
            o.PublicBaseUrl("https://site.example.com/blog");
            o.PublicApiBaseUrl = "https://api.example.com";
            o.FeedDescription = "Fresh news";
        });
        var cat = Str((await h.PostAsync($"{Admin}/categories", new { name = "Markets" })).Body, "id");
        await h.PublishedAsync("Rates \u0001moved", new { tags = new[] { "euro" }, categories = new[] { cat }, excerpt = "" });
        var rss = await h.Client.GetStringAsync($"{Public}/feed.xml");
        Assert.Contains("href=\"https://api.example.com/api/qcli/content/public/feed.xml\"", rss);
        Assert.Contains("<link>https://site.example.com/blog</link>", rss);
        Assert.Contains("<description>Fresh news</description>", rss);
        Assert.Contains("<category>euro</category>", rss);
        Assert.Contains("<category>Markets</category>", rss);
        Assert.Contains("Rates moved", rss);
        Assert.True(rss.IndexOf((char)1) < 0, "ctrl char at " + rss.IndexOf((char)1) + ": " + rss);
        var itemXml = rss[rss.IndexOf("<item>", StringComparison.Ordinal)..];
        Assert.True(!itemXml.Contains("<description"), itemXml); // an empty excerpt is left out
        var atom = await h.Client.GetStringAsync($"{Public}/atom.xml");
        Assert.Contains("<id>https://site.example.com/blog</id>", atom);
        Assert.Contains("href=\"https://api.example.com/api/qcli/content/public/atom.xml\" rel=\"self\"", atom.Replace("rel=\"self\" href=\"https://api.example.com/api/qcli/content/public/atom.xml\"", "href=\"https://api.example.com/api/qcli/content/public/atom.xml\" rel=\"self\""));
        Assert.Contains("term=\"Markets\"", atom);
        Assert.True(!atom.Contains("<summary"), atom);
    }

    // ---------------------------------------------------------------- races

    [Fact]
    public async Task ConcurrentUpdates_OfOneRevision_AreOneSuccessAndConflicts_NeverAServerError()
    {
        await using var h = await StartAsync();
        var article = await h.CreateAsync(new { title = "Race", body = "start" });
        var id = Str(article, "id");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => h.PutAsync($"{Admin}/articles/{id}", new { body = $"edit {i}", revision = 1 })));
        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.Status));
        Assert.Equal(2, (await h.GetAsync($"{Admin}/articles/{id}")).Body.GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task ConcurrentReports_AreCountedAtomically_AndTheThresholdMovesTheCommentOnce()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var id = Str((await Say(h, "post", "fine words", Moderator)).Body, "id");
        await Settings(h, new { reportThreshold = 100 });
        var reports = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => h.PostAsync($"{Public}/comments/{id}/report", new { reason = "rude" }, $"u{i};commands:execute")));
        Assert.All(reports, r => Assert.Equal(HttpStatusCode.NoContent, r.Status));
        Assert.Equal(12, (await h.GetAsync($"{Admin}/comments?status=approved")).Body.GetProperty("items").EnumerateArray().Single(c => Str(c, "id") == id).GetProperty("reportCount").GetInt32());

        // at the threshold it goes back to pending, once, and the reports that arrive after it find nothing to report
        var second = Str((await Say(h, "post", "second comment", Moderator)).Body, "id");
        await Settings(h, new { reportThreshold = 5 });
        var burst = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => h.PostAsync($"{Public}/comments/{second}/report", new { reason = "rude" }, $"v{i};commands:execute")));
        Assert.All(burst, r => Assert.True(r.Status is HttpStatusCode.NoContent or HttpStatusCode.NotFound));
        var counted = burst.Count(r => r.Status == HttpStatusCode.NoContent);
        Assert.True(counted >= 5);
        var comment = (await h.GetAsync($"{Admin}/comments?status=pending")).Body.GetProperty("items").EnumerateArray().Single(c => Str(c, "id") == second);
        Assert.Equal(counted, comment.GetProperty("reportCount").GetInt32());
        id = second;
        // a comment that is not approved any more does not exist for a reporter
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsync($"{Public}/comments/{id}/report", new { reason = "again" }, "late;commands:execute")).Status);
    }

    // ---------------------------------------------------------------- defaults and rules

    [Fact]
    public async Task Defaults_ArePortableAcrossServers()
    {
        await using var h = await StartAsync();
        var a = await h.CreateAsync(new { title = "Defaults", tags = new[] { "X" } });
        Assert.Equal("en", Str(a, "language"));
        Assert.Equal(JsonValueKind.Null, a.GetProperty("createdBy").ValueKind); // anonymous: null, and the host's null-dropping JSON options do not hide the field
        Assert.Equal(JsonValueKind.Null, a.GetProperty("updatedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, a.GetProperty("excerpt").ValueKind);

        var c1 = Str((await h.PostAsync($"{Admin}/categories", new { name = "One" })).Body, "id");
        var c2 = (await h.PostAsync($"{Admin}/categories", new { name = "Two" })).Body;
        var c3 = (await h.PostAsync($"{Admin}/categories", new { name = "Three" })).Body;
        Assert.Equal((1, 2), (c2.GetProperty("position").GetInt32(), c3.GetProperty("position").GetInt32()));
        Assert.NotEmpty(c1);

        Assert.Equal("sort", Str((await h.GetAsync($"{Admin}/articles?sort=color")).Body, "field"));
        Assert.Equal("sort", Str((await h.GetAsync($"{Admin}/comments?sort=color")).Body, "field"));
        foreach (var size in new[] { 0, 101, -1 })
        {
            Assert.Equal("size", Str((await h.GetAsync($"{Admin}/articles?size={size}")).Body, "field"));
            Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync($"{Public}/articles?size={size}")).Status);
        }
        Assert.Equal("ids", Str((await h.PostAsync($"{Admin}/articles/bulk", new { ids = Array.Empty<string>(), action = "boom" })).Body, "field"));
        Assert.Equal("action", Str((await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { "x" }, action = "boom" })).Body, "field"));
        Assert.Equal("terms", Str((await h.PostAsync($"{Admin}/articles", new { title = "T", terms = new Dictionary<string, string[]> { ["a.b"] = ["x"] } })).Body, "field"));
        // unknown fields are ignored
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/articles", new { title = "Extra", surprise = true })).Status);
    }

    [Fact]
    public async Task PublicRoutes_AnOldSlugRedirectsCacheably_WritesAreNotCached_AndHeadWorks()
    {
        await using var h = await StartAsync();
        var article = await h.PublishedAsync("Original title");
        await h.PutAsync($"{Admin}/articles/{Str(article, "id")}", new { slug = "new-slug" });
        var moved = await h.SendAsync(HttpMethod.Get, $"{Public}/articles/original-title");
        Assert.Equal(HttpStatusCode.MovedPermanently, moved.StatusCode);
        Assert.StartsWith("public, max-age=", moved.Headers.CacheControl!.ToString());

        var posted = await h.SendAsync(HttpMethod.Post, Comments("new-slug"), new { body = "hi" }, "alice;commands:execute");
        Assert.Equal("no-store", posted.Headers.CacheControl!.ToString());

        var head = await h.SendAsync(HttpMethod.Head, $"{Public}/articles/new-slug");
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.NotNull(head.Headers.ETag);
        Assert.Equal(HttpStatusCode.OK, (await h.SendAsync(HttpMethod.Head, $"{Public}/feed.xml")).StatusCode);
        // a guest cannot edit or delete a comment
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.SendAsync(HttpMethod.Patch, $"{Public}/comments/xyz", new { body = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.SendAsync(HttpMethod.Delete, $"{Public}/comments/xyz")).StatusCode);
    }

    [Fact]
    public async Task ThePublicRoutesOfAPlugin_CannotTakeTheServersOwnPaths_OrAnotherPluginsRoutes()
    {
        foreach (var path in new[] { "/api/v1/qcli", "/api/qcli", "/api/v1/qcli/execute", "/api/qcli/fs/x", "/api/qcli/mcp", "/api/v1/qcli/jobs/x", "/api/v1/qcli/users", "/api/v1/qcli/admin/x", "/api/qcli/data-explorer", "/api/v1/qcli/config", "/api/v1/qcli/audit" })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => ContentTestHost.StartAsync(sqlite, cli: c => c.AddPublicRoute(path)));
            Assert.Contains("public route", ex.Message);
        }
        // another plugin's route (the content admin API is declared by the plugin itself, under /api/v1/qcli/content)
        await Assert.ThrowsAsync<ArgumentException>(() => ContentTestHost.StartAsync(sqlite, cli: c => c.AddRoutePermission("/api/qcli/other/area", "x:read").AddPublicRoute("/api/qcli/other/area/sub")));
        await Assert.ThrowsAsync<ArgumentException>(() => ContentTestHost.StartAsync(sqlite, cli: c => c.AddRoutePermission("/api/qcli/other", "x:read").AddPublicRoute("/api/qcli/other")));
        await using var ok = await ContentTestHost.StartAsync(sqlite, cli: c => c.AddPublicRoute("/api/qcli/mine/public"));
        Assert.NotNull(ok);
    }

    // ---------------------------------------------------------------- second review

    [Fact]
    public async Task UnknownSorts_AreRefused_OnAdminAndPublicLists()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync($"{Admin}/articles?sort=-title")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/articles?sort=title")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync($"{Public}/articles?sort=bogus")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Public}/articles?sort=title")).Status);
    }

    [Fact]
    public async Task TheGuestRateLimit_MustBeAtLeastOne()
    {
        await using var h = await StartAsync();
        var (status, body) = await h.PutAsync($"{Admin}/settings", new { guestRateLimitPerHour = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("guestRateLimitPerHour", Str(body, "field"));
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/settings", new { guestRateLimitPerHour = 1 })).Status);
    }

    [Fact]
    public async Task ChangesTakeTheIdOnly_ASlugIsA404()
    {
        await using var h = await StartAsync();
        var created = await h.CreateAsync(new { title = "Slug Target", body = "x" });
        var slug = Str(created, "slug");
        Assert.Equal(HttpStatusCode.NotFound, (await h.PutAsync($"{Admin}/articles/{slug}", new { title = "Changed" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{slug}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/articles/{Str(created, "id")}", new { title = "Changed" })).Status);
    }

    [Fact]
    public async Task APermissionOverlappingAPublicRoute_IsRefused_InEitherOrder()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ContentTestHost.StartAsync(sqlite, cli: c => c.AddPublicRoute("/api/qcli/other/area").AddRoutePermission("/api/qcli/other/area/sub", "x:read")));
        await Assert.ThrowsAsync<ArgumentException>(() => ContentTestHost.StartAsync(sqlite, cli: c => c.AddPublicRoute("/api/qcli/other/area/sub").AddRoutePermission("/api/qcli/other/area", "x:read")));
    }

    [Fact]
    public async Task Tags_AreReturnedSorted_InEveryStore()
    {
        await using var h = await StartAsync();
        var created = await h.CreateAsync(new { title = "Sorted", tags = new[] { "zeta", "alpha", "mid" } });
        var read = (await h.GetAsync($"{Admin}/articles/{Str(created, "id")}")).Body;
        Assert.Equal(["alpha", "mid", "zeta"], read.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!).ToList());
    }
}
