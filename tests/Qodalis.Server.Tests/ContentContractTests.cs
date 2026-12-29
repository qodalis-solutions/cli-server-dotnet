using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Plugin.Content;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The details the three servers agree on: ids, defaults, restore, concurrency, reports, public identity, audit, SSRF, source jobs.</summary>
public abstract partial class ContentTests
{
    [Fact]
    public async Task Ids_AreUppercaseUlids()
    {
        await using var h = await StartAsync();
        var article = await h.CreateAsync(new { title = "Ids" });
        var id = Str(article, "id");
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", id);
        var (_, category) = await h.PostAsync($"{Admin}/categories", new { name = "C" });
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", Str(category, "id"));
        var second = Str(await h.CreateAsync(new { title = "Ids 2" }), "id");
        Assert.True(string.CompareOrdinal(id, second) < 0);
    }

    [Fact]
    public async Task ASourceWithoutRequireApproval_DefaultsToTrue()
    {
        await using var h = await StartAsync();
        var (_, source) = await h.PostAsync($"{Admin}/sources", new { name = "S", feedUrl = RssUrl });
        Assert.True(source.GetProperty("requireApproval").GetBoolean());
        await FetchAsync(h, Str(source, "id"));
        Assert.All(await ArticlesAsync(h), a => Assert.Equal("draft", Str(a, "status")));
    }

    [Fact]
    public async Task Restore_BringsBackTheContent_ButKeepsTheCurrentStatusAndSchedule()
    {
        await using var h = await StartAsync();
        var article = await h.CreateAsync(new { title = "First", body = "one", tags = new[] { "x" }, status = "published" });
        var id = Str(article, "id");
        var published = article.GetProperty("publishedAt").GetDateTimeOffset();
        await h.PutAsync($"{Admin}/articles/{id}", new { title = "Second", body = "two", tags = new[] { "y" } });
        await h.PutAsync($"{Admin}/articles/{id}", new { status = "hidden" });
        var (_, restored) = await h.PostAsync($"{Admin}/articles/{id}/revisions/1/restore");
        Assert.Equal("First", Str(restored, "title"));
        Assert.Equal("one", Str(restored, "body"));
        Assert.Equal(["x"], Strings(restored.GetProperty("tags")));
        Assert.Equal("hidden", Str(restored, "status"));
        Assert.Equal(published, restored.GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal(4, restored.GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task ARevisionIsReadAsRevisionCreatedAtCreatedByAndSnapshot()
    {
        await using var h = await StartAsync();
        var id = Str(await h.CreateAsync(new { title = "Rev" }, $"ann;{All}"), "id");
        var (_, rev) = await h.GetAsync($"{Admin}/articles/{id}/revisions/1");
        Assert.Equal(["createdAt", "createdBy", "revision", "snapshot"], rev.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList());
        Assert.Equal("ann", Str(rev, "createdBy"));
        Assert.Equal(Start, rev.GetProperty("createdAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task TheStore_RefusesAWriteOfAStaleRevision()
    {
        await using var h = await StartAsync();
        var article = await h.Content.Store.GetArticleAsync(Str(await h.CreateAsync(new { title = "Race" }), "id"));
        var changed = article!.Clone();
        changed.Title = "Changed";
        changed.Revision = 2;
        await h.Content.Store.SaveArticleAsync(changed, [], null, 5, 1);
        // a second writer that loaded revision 1 as well
        var other = article.Clone();
        other.Title = "Other";
        other.Revision = 2;
        var error = await Assert.ThrowsAsync<ContentException>(() => h.Content.Store.SaveArticleAsync(other, [], null, 5, 1));
        Assert.Equal(409, error.Status);
        Assert.Equal("Changed", (await h.Content.Store.GetArticleAsync(article.Id))!.Title);
    }

    [Fact]
    public async Task ColumnLimits_FitTheValidation()
    {
        await using var h = await StartAsync();
        var long1000 = new string('d', 1000);
        var (ok, article) = await h.PostAsync($"{Admin}/articles", new { title = "Long", metaDescription = long1000 });
        Assert.Equal(HttpStatusCode.Created, ok);
        Assert.Equal(1000, Str(article, "metaDescription").Length);
        Assert.Equal("metaDescription", Str((await h.PostAsync($"{Admin}/articles", new { title = "Long", metaDescription = long1000 + "d" })).Body, "field"));
        await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { Str(article, "id") }, action = "publish" });
        await Settings(h, new { allowGuests = true });
        var email = new string('e', 308) + "@a.example.com"; // 322 > 320
        Assert.Equal("authorEmail", Str((await Say(h, "long", "hi", null, new { authorName = "G", authorEmail = email })).Body, "field"));
        var fine = new string('e', 300) + "@a.example.com";
        Assert.Equal(HttpStatusCode.Created, (await Say(h, "long", "hi", null, new { authorName = "G", authorEmail = fine })).Status);
        var url = "https://example.com/" + new string('f', 1980);
        Assert.Equal("feedUrl", Str((await h.PostAsync($"{Admin}/sources", new { name = "S", feedUrl = url + "ff" })).Body, "field"));
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/sources", new { name = "S", feedUrl = url })).Status);
        // a long user name is cut to the column
        var who = $"{new string('n', 300)};{All}";
        var made = await h.CreateAsync(new { title = "By long" }, who);
        Assert.Equal(256, (await h.GetAsync($"{Admin}/articles/{Str(made, "id")}")).Body.GetProperty("createdBy").GetString()!.Length);
    }

    [Fact]
    public async Task Tags_AreLowercased_Deduplicated_AndTermsKeepTheFirstSpelling_AndFiltersIgnoreCase()
    {
        await using var h = await StartAsync();
        var a = await h.CreateAsync(new { title = "T", tags = new[] { "Rates", "rates", "RATES" }, terms = new Dictionary<string, string[]> { ["c"] = ["Eur", "EUR", "eur"] } });
        Assert.Equal(["rates"], Strings(a.GetProperty("tags")));
        Assert.Equal(["Eur"], Strings(a.GetProperty("terms").GetProperty("c")));
        Assert.Equal(1, (await h.GetAsync($"{Admin}/articles?tag=rATES")).Body.GetProperty("total").GetInt32());
        Assert.Equal(1, (await h.GetAsync($"{Admin}/articles?taxonomy.C=eUR")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task SlugsAndSourceUrls_AreCaseSensitive()
    {
        await using var h = await StartAsync();
        await h.CreateAsync(new { title = "One", kind = "link", sourceUrl = "https://x.example/Path" });
        var (status, _) = await h.PostAsync($"{Admin}/articles", new { title = "Two", kind = "link", sourceUrl = "https://x.example/path" });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/articles", new { title = "Three", kind = "link", sourceUrl = "https://x.example/Path" })).Status);
    }

    // ---------------------------------------------------------------- comments

    [Fact]
    public async Task AReporter_CountsOnce_AndGuestsAreRateLimitedByIp()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var ids = new List<string>();
        for (var i = 0; i < 3; i++) ids.Add(Str((await Say(h, "post", $"c{i}", Moderator)).Body, "id"));
        var alice = "alice;commands:execute";
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{ids[0]}/report", new { reason = "again" }, alice)).StatusCode);
        var (_, queue) = await h.GetAsync($"{Admin}/comments?status=approved&sort=reported");
        Assert.Equal(1, queue.GetProperty("items")[0].GetProperty("reportCount").GetInt32());
        Assert.Equal(ids[0], Str(queue.GetProperty("items")[0], "id"));

        // a guest by IP: the same comment twice counts once; the hourly limit covers reports as well
        await Settings(h, new { guestRateLimitPerHour = 2, allowGuests = true });
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync($"{Public}/comments/{ids[1]}/report", new { reason = "g1" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync($"{Public}/comments/{ids[1]}/report", new { reason = "g1 again" })).Status);
        Assert.Equal(1, (await h.GetAsync($"{Admin}/comments?status=approved&sort=reported")).Body.GetProperty("items").EnumerateArray().Count(c => c.GetProperty("reportCount").GetInt32() > 0 && Str(c, "id") == ids[1]));
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync($"{Public}/comments/{ids[2]}/report", new { reason = "g2" })).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await h.PostAsync($"{Public}/comments/{ids[0]}/report", new { reason = "g3" })).Status);
    }

    [Fact]
    public async Task ACommentsListShowsTheCallersOwnPending_Privately()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Say(h, "post", "approved one", Moderator);
        await Say(h, "post", "mine, waiting", Alice);
        await Say(h, "post", "bobs, waiting", Bob);

        var anonymous = await h.SendAsync(HttpMethod.Get, Comments("post"));
        Assert.StartsWith("public", anonymous.Headers.CacheControl!.ToString());
        Assert.Equal(["approved one"], await Approved(h, "post"));

        var mine = await h.SendAsync(HttpMethod.Get, Comments("post"), user: Alice);
        Assert.True(mine.Headers.CacheControl!.Private && mine.Headers.CacheControl.NoStore);
        Assert.False(mine.Headers.CacheControl.Public);
        var items = JsonDocument.Parse(await mine.Content.ReadAsStringAsync()).RootElement.GetProperty("items");
        Assert.Equal(["approved one", "mine, waiting"], items.EnumerateArray().Select(c => Str(c, "body")).ToList());
        Assert.Equal(["approved", "pending"], items.EnumerateArray().Select(c => Str(c, "status")).ToList());
    }

    [Fact]
    public async Task AdminComments_SortNewestOrByReports_AndRefuseAnUnknownSort()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var first = Str((await Say(h, "post", "first", Moderator)).Body, "id");
        h.Time.Advance(TimeSpan.FromMinutes(1));
        var second = Str((await Say(h, "post", "second", Moderator)).Body, "id");
        h.Time.Advance(TimeSpan.FromMinutes(1));
        var third = Str((await Say(h, "post", "third", Moderator)).Body, "id");
        await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{second}/report", new { reason = "r" }, "r1;commands:execute");
        await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{second}/report", new { reason = "r" }, "r2;commands:execute");
        await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{first}/report", new { reason = "r" }, "r1;commands:execute");

        List<string> Order(JsonElement list) => list.GetProperty("items").EnumerateArray().Select(c => Str(c, "id")).ToList();
        Assert.Equal([third, second, first], Order((await h.GetAsync($"{Admin}/comments")).Body));
        Assert.Equal([third, second, first], Order((await h.GetAsync($"{Admin}/comments?sort=newest")).Body));
        Assert.Equal([second, first, third], Order((await h.GetAsync($"{Admin}/comments?sort=reported")).Body));
        var (status, error) = await h.GetAsync($"{Admin}/comments?sort=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("sort", Str(error, "field"));
    }

    [Fact]
    public async Task MoreIsAudited_AuthorDeletes_Reports_Categories_AndBulkPending()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { autoApproveUsers = true, reportThreshold = 1 });
        var mine = Str((await Say(h, "post", "mine", Alice)).Body, "id");
        var other = Str((await Say(h, "post", "other", Bob)).Body, "id");
        await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{other}/report", new { reason = "bad" }, "carol;commands:execute");
        await h.SendAsync(HttpMethod.Delete, $"{Public}/comments/{mine}", user: Alice);
        var (_, category) = await h.PostAsync($"{Admin}/categories", new { name = "Cat" });
        await h.PutAsync($"{Admin}/categories/{Str(category, "id")}", new { name = "Cat2" });
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/categories/{Str(category, "id")}");
        await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { other }, action = "approve" });
        await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { other }, action = "pending" });

        var entries = await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync();
        var events = entries.Select(e => e.Event).ToList();
        foreach (var expected in new[] { "content.comment.reported", "content.comment.delete", "content.category.create", "content.category.update", "content.category.delete", "content.comment.approve", "content.comment.pending" })
            Assert.Contains(expected, events);
        var byAuthor = entries.Single(e => e.Event == "content.comment.delete");
        Assert.Equal("alice", byAuthor.Actor);
        Assert.Equal(true, byAuthor.Properties!["byAuthor"] is JsonElement j ? j.GetBoolean() : byAuthor.Properties["byAuthor"]);
        // a guest can neither edit nor delete: 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.SendAsync(HttpMethod.Delete, $"{Public}/comments/{other}")).StatusCode);
    }

    // ---------------------------------------------------------------- importer: SSRF, redirects, size

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.8.8.8", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.127.255.255", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("93.184.216.34", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("100.128.0.1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void IsPublicAddress_RefusesLoopbackPrivateLinkLocalAndTheLike(string address, bool expected) =>
        Assert.Equal(expected, ContentImporter.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://127.0.0.1/feed.xml")]
    [InlineData("http://[::1]/feed.xml")]
    [InlineData("http://10.0.0.5:8080/feed.xml")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[::ffff:192.168.0.1]/feed.xml")]
    [InlineData("http://100.64.1.1/feed.xml")]
    public async Task APrivateFeedHost_IsRefusedBeforeAnyRequest(string url)
    {
        await using var h = await StartAsync();
        var (_, source) = await h.PostAsync($"{Admin}/sources", new { name = "Private", feedUrl = url });
        var result = await FetchAsync(h, Str(source, "id"));
        Assert.Equal("the feed host is not allowed", Str(result, "error"));
        Assert.Empty(h.Feeds.Requests);
    }

    [Fact]
    public async Task AHostThatResolvesToAPrivateAddress_IsRefused_AndTheOptionAllowsIt()
    {
        await using var h = await StartAsync(o => o.HostResolver = (host, _) => Task.FromResult(new[] { IPAddress.Parse(host.StartsWith("inner", StringComparison.Ordinal) ? "10.0.0.9" : "93.184.216.34") }));
        h.Feeds.Answers["https://inner.example.com/rss.xml"] = new(HttpStatusCode.OK, FakeFeedHandler.Fixture("rates.rss.xml"), "application/rss+xml");
        var (_, source) = await h.PostAsync($"{Admin}/sources", new { name = "Inner", feedUrl = "https://inner.example.com/rss.xml", requireApproval = false });
        Assert.Equal("the feed host is not allowed", Str(await FetchAsync(h, Str(source, "id")), "error"));
        Assert.Empty(h.Feeds.Requests);

        await using var open = await StartAsync(o =>
        {
            o.AllowPrivateFeedHosts = true;
            o.HostResolver = (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.9") });
        });
        open.Feeds.Answers["https://inner.example.com/rss.xml"] = new(HttpStatusCode.OK, FakeFeedHandler.Fixture("rates.rss.xml"), "application/rss+xml");
        var (_, allowed) = await open.PostAsync($"{Admin}/sources", new { name = "Inner", feedUrl = "https://inner.example.com/rss.xml" });
        Assert.Equal(3, (await FetchAsync(open, Str(allowed, "id"))).GetProperty("added").GetInt32());
    }

    [Fact]
    public async Task Redirects_AreFollowedByHand_EveryHopChecked_AtMostFive()
    {
        await using var h = await StartAsync();
        h.Feeds.Answers["https://moved.example.com/old.xml"] = new(HttpStatusCode.MovedPermanently, "", Location: RssUrl);
        var (_, ok) = await h.PostAsync($"{Admin}/sources", new { name = "Moved", feedUrl = "https://moved.example.com/old.xml" });
        Assert.Equal(3, (await FetchAsync(h, Str(ok, "id"))).GetProperty("added").GetInt32());
        Assert.Equal(["https://moved.example.com/old.xml", RssUrl], h.Feeds.Requests.Select(r => r.RequestUri!.ToString()).ToList());

        // a hop to a private address is refused, and nothing is requested there
        h.Feeds.ClearRequests();
        h.Feeds.Answers["https://evil.example.com/a.xml"] = new(HttpStatusCode.Found, "", Location: "http://169.254.169.254/latest/meta-data");
        var (_, evil) = await h.PostAsync($"{Admin}/sources", new { name = "Evil", feedUrl = "https://evil.example.com/a.xml" });
        Assert.Equal("the feed host is not allowed", Str(await FetchAsync(h, Str(evil, "id")), "error"));
        Assert.Equal(["https://evil.example.com/a.xml"], h.Feeds.Requests.Select(r => r.RequestUri!.ToString()).ToList());

        // a redirect to a non-http scheme, and a loop
        h.Feeds.Answers["https://ftp.example.com/a.xml"] = new(HttpStatusCode.Found, "", Location: "ftp://example.com/feed");
        var (_, ftp) = await h.PostAsync($"{Admin}/sources", new { name = "Ftp", feedUrl = "https://ftp.example.com/a.xml" });
        Assert.Equal("the feed URL must be http or https", Str(await FetchAsync(h, Str(ftp, "id")), "error"));
        h.Feeds.Answers["https://loop.example.com/a.xml"] = new(HttpStatusCode.Found, "", Location: "https://loop.example.com/a.xml");
        var (_, loop) = await h.PostAsync($"{Admin}/sources", new { name = "Loop", feedUrl = "https://loop.example.com/a.xml" });
        Assert.Equal("the feed redirects too many times", Str(await FetchAsync(h, Str(loop, "id")), "error"));
        Assert.Equal(6, h.Feeds.Requests.Count(r => r.RequestUri!.Host == "loop.example.com"));
    }

    [Fact]
    public async Task ABodyOverEightMegabytes_IsCutOffWhileStreaming_AndErrorsDoNotEchoTheBody()
    {
        await using var h = await StartAsync();
        var big = "<rss><channel>" + new string('x', 8 * 1024 * 1024 + 10) + "</channel></rss>";
        h.Feeds.Answers["https://big.example.com/rss.xml"] = new(HttpStatusCode.OK, big, "application/rss+xml");
        var (_, source) = await h.PostAsync($"{Admin}/sources", new { name = "Big", feedUrl = "https://big.example.com/rss.xml" });
        Assert.Equal("the feed is larger than 8 MB", Str(await FetchAsync(h, Str(source, "id")), "error"));

        h.Feeds.Answers["https://html.example.com/rss.xml"] = new(HttpStatusCode.OK, "<html><body>SECRET internal page</body></html>", "text/html");
        var (_, html) = await h.PostAsync($"{Admin}/sources", new { name = "Html", feedUrl = "https://html.example.com/rss.xml" });
        var error = Str(await FetchAsync(h, Str(html, "id")), "error");
        Assert.Equal("not a valid RSS/Atom feed (HTTP 200, content-type text/html)", error);
        Assert.DoesNotContain("SECRET", error);
    }

    // ---------------------------------------------------------------- the jobs of the sources

    [Fact]
    public async Task ADisabledSourcesJob_IsPaused_ResumedWhenEnabled_AndRemovedWhenTheSourceIsDeleted()
    {
        await using var h = await StartAsync(jobs: true);
        await h.PostAsync($"{Admin}/sources", Source("off", RssUrl, new { enabled = false }));
        string JobStatus(JsonElement job) => Str(job, "status");
        async Task<string> Status() => JobStatus((await h.GetAsync("/api/v1/qd/jobs/content-import:off")).Body);
        await WaitAsync(async () => await Status() == "paused");
        await h.PutAsync($"{Admin}/sources/off", Source("off", RssUrl, new { enabled = true }));
        await WaitAsync(async () => await Status() == "active");
        await h.PutAsync($"{Admin}/sources/off", Source("off", RssUrl, new { enabled = false }));
        await WaitAsync(async () => await Status() == "paused");
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/sources/off");
        // deleted: the job is unregistered (not just stopped), and creating the source again registers it anew
        await WaitAsync(async () => (await h.GetAsync("/api/v1/qd/jobs/content-import:off")).Status == HttpStatusCode.NotFound);
        Assert.DoesNotContain("content-import:off", (await h.GetAsync("/api/v1/qd/jobs")).Body.EnumerateArray().Select(j => Str(j, "id")));
        await h.PostAsync($"{Admin}/sources", Source("off", RssUrl, new { enabled = true }));
        await WaitAsync(async () => await Status() == "active");
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.True(await condition(), "the condition did not become true in 5 s");
    }
}
