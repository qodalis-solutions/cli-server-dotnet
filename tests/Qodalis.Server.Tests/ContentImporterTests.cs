using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Content;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The feed importer over recorded RSS and Atom files (never the network).</summary>
public abstract partial class ContentTests
{
    private static object Source(string id = "ecb", string url = RssUrl, object? more = null)
    {
        var body = new Dictionary<string, object?> { ["id"] = id, ["name"] = id.ToUpperInvariant(), ["feedUrl"] = url, ["language"] = "en", ["requireApproval"] = false, ["terms"] = new Dictionary<string, string[]> { ["currencies"] = ["EUR"] } };
        if (more != null) foreach (var p in more.GetType().GetProperties()) body[p.Name] = p.GetValue(more);
        return body;
    }

    private static async Task<JsonElement> FetchAsync(ContentTestHost h, string id = "ecb")
    {
        var (status, result) = await h.PostAsync($"{Admin}/sources/{id}/fetch");
        Assert.Equal(HttpStatusCode.OK, status);
        return result;
    }

    private static async Task<List<JsonElement>> ArticlesAsync(ContentTestHost h, string query = "") =>
        [.. (await h.GetAsync($"{Admin}/articles?size=100&sort=title{query}")).Body.GetProperty("items").EnumerateArray()];

    [Fact]
    public async Task RssItems_BecomeLinks_WithTheSourcesLanguageAndTerms_AndDuplicatesAreSkipped()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/sources", Source(more: new { summaryLength = 100 }))).Status);

        var result = await FetchAsync(h);
        // six items: the third is a repeat of the first link, one has no link, one is an ftp link
        Assert.Equal((6, 3, 3), (result.GetProperty("fetched").GetInt32(), result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
        Assert.False(result.TryGetProperty("error", out _));

        var articles = await ArticlesAsync(h);
        Assert.Equal(["Key rate held at 4.25%", "Reserve requirements unchanged", "Țara și monedă: raport anual"], articles.Select(a => Str(a, "title")).Order(StringComparer.Ordinal).ToList());
        var rate = articles.Single(a => Str(a, "title").StartsWith("Key rate", StringComparison.Ordinal));
        Assert.Equal("link", Str(rate, "kind"));
        Assert.Equal("published", Str(rate, "status"));
        Assert.Equal("ecb", Str(rate, "sourceId"));
        Assert.Equal("en", Str(rate, "language"));
        Assert.Equal("https://bank.example.com/news/2026/12/key-rate-held", Str(rate, "sourceUrl"));
        Assert.Equal(["EUR"], Strings(rate.GetProperty("terms").GetProperty("currencies")));
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 9, 30, 0, TimeSpan.Zero), rate.GetProperty("publishedAt").GetDateTimeOffset());
        var (_, full) = await h.GetAsync($"{Admin}/articles/{Str(rate, "id")}");
        Assert.Equal("importer:ecb", Str(full, "createdBy"));
        Assert.Equal(1, full.GetProperty("revision").GetInt32());

        // HTML stripped, entities decoded, scripts dropped, cut to 100 characters at a word boundary
        var excerpt = Str(rate, "excerpt");
        Assert.StartsWith("The Monetary Policy Committee decided to keep the key rate unchanged at 4.25% & to continue", excerpt);
        Assert.EndsWith("…", excerpt);
        Assert.DoesNotContain("alert", excerpt);
        Assert.DoesNotContain("<", excerpt);
        Assert.True(excerpt.Length <= 101);
        Assert.DoesNotContain("  ", excerpt);

        // the feed's dates in RFC 822 with a zone name or an offset
        var reserves = articles.Single(a => Str(a, "title").StartsWith("Reserve", StringComparison.Ordinal));
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), reserves.GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal("Short note.", Str(reserves, "excerpt"));
        var raport = articles.Single(a => Str(a, "title").StartsWith("Țara", StringComparison.Ordinal));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero), raport.GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal("Raportul anual – cifre & analize pentru anul 2026.", Str(raport, "excerpt"));
        Assert.Equal("tara-si-moneda-raport-anual", Str(raport, "slug"));

        // a second fetch adds nothing
        var again = await FetchAsync(h);
        Assert.Equal((6, 0, 6), (again.GetProperty("fetched").GetInt32(), again.GetProperty("added").GetInt32(), again.GetProperty("skipped").GetInt32()));
        Assert.Equal(3, (await ArticlesAsync(h)).Count);
    }

    [Fact]
    public async Task TheFetch_SendsTheUserAgent_RecordsTheTime_AndAFailureIsRecorded()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/sources", Source());
        h.Time.Advance(TimeSpan.FromMinutes(5));
        await FetchAsync(h);
        var request = Assert.Single(h.Feeds.Requests);
        Assert.StartsWith("QodalisCLI-Content/", request.Headers.UserAgent.ToString());
        var (_, source) = await h.GetAsync($"{Admin}/sources/ecb");
        Assert.Equal(h.Time.GetUtcNow(), source.GetProperty("lastFetchedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, source.GetProperty("lastError").ValueKind);

        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.InternalServerError, "oops");
        var failed = await FetchAsync(h);
        Assert.Equal(0, failed.GetProperty("added").GetInt32());
        Assert.Equal("not a valid RSS/Atom feed (HTTP 500, content-type application/xml)", Str(failed, "error"));
        Assert.Equal("not a valid RSS/Atom feed (HTTP 500, content-type application/xml)", Str((await h.GetAsync($"{Admin}/sources/ecb")).Body, "lastError"));

        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.OK, "<html><body>not a feed");
        Assert.Equal("not a valid RSS/Atom feed (HTTP 200, content-type application/xml)", Str(await FetchAsync(h), "error"));
        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.OK, "<root/>");
        Assert.Equal("not a valid RSS/Atom feed (HTTP 200, content-type application/xml)", Str(await FetchAsync(h), "error"));

        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.OK, FakeFeedHandler.Fixture("rates.rss.xml"));
        Assert.False((await FetchAsync(h)).TryGetProperty("error", out _));
        Assert.Equal(JsonValueKind.Null, (await h.GetAsync($"{Admin}/sources/ecb")).Body.GetProperty("lastError").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsync($"{Admin}/sources/nope/fetch")).Status);
    }

    [Fact]
    public async Task HiddenArticles_AreTombstones_ADeletedOneIsImportedAgain()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/sources", Source());
        await FetchAsync(h);
        var articles = await ArticlesAsync(h);
        var rate = Str(articles.Single(a => Str(a, "title").StartsWith("Key rate", StringComparison.Ordinal)), "id");
        var reserves = Str(articles.Single(a => Str(a, "title").StartsWith("Reserve", StringComparison.Ordinal)), "id");
        await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { rate }, action = "hide" });
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{reserves}");

        var result = await FetchAsync(h);
        Assert.Equal(1, result.GetProperty("added").GetInt32());
        var after = await ArticlesAsync(h);
        Assert.Equal(3, after.Count);
        Assert.Equal("hidden", Str(after.Single(a => Str(a, "id") == rate), "status"));
        Assert.Contains(after, a => Str(a, "title").StartsWith("Reserve", StringComparison.Ordinal) && Str(a, "id") != reserves);
    }

    [Fact]
    public async Task ASourceThatNeedsApproval_AddsDrafts()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/sources", Source(more: new { requireApproval = true }));
        await FetchAsync(h);
        Assert.All(await ArticlesAsync(h), a => Assert.Equal("draft", Str(a, "status")));
        Assert.Equal(0, (await h.GetAsync($"{Public}/articles")).Body.GetProperty("total").GetInt32());
        // approving one makes it public, with the feed's date
        var first = (await ArticlesAsync(h, "&q=Reserve"))[0];
        await h.PostAsync($"{Admin}/articles/bulk", new { ids = new[] { Str(first, "id") }, action = "publish" });
        var (_, list) = await h.GetAsync($"{Public}/articles");
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), list.GetProperty("items")[0].GetProperty("publishedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Images_AreKeptOnlyWhenTheSourceAllowsThem()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/sources", Source());
        await FetchAsync(h);
        Assert.All(await ArticlesAsync(h), a => Assert.Equal(JsonValueKind.Null, a.GetProperty("coverUrl").ValueKind));
        await h.PostAsync($"{Admin}/articles/bulk", new { ids = (await ArticlesAsync(h)).Select(a => Str(a, "id")).ToArray(), action = "delete" });

        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/sources/ecb", Source(more: new { allowImages = true }))).Status);
        await FetchAsync(h);
        var covers = (await ArticlesAsync(h)).ToDictionary(a => Str(a, "title").Split(' ')[0], a => a.GetProperty("coverUrl").GetString());
        Assert.Equal("https://bank.example.com/img/key-rate.jpg", covers["Key"]);
        Assert.Equal("https://bank.example.com/img/reserves.png", covers["Reserve"]);
        Assert.Null(covers["Țara"]);
    }

    [Fact]
    public async Task AtomEntries_AreImportedToo()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/sources", Source("blog", AtomUrl, new { allowImages = true, language = "ro" }));
        var result = await FetchAsync(h, "blog");
        Assert.Equal((2, 2, 0), (result.GetProperty("fetched").GetInt32(), result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
        var articles = await ArticlesAsync(h);
        var hello = articles.Single(a => Str(a, "title") == "Hello Atom");
        Assert.Equal("https://blog.example.org/hello-atom", Str(hello, "sourceUrl"));
        Assert.Equal("A first entry with markup and an entity: café.", Str(hello, "excerpt"));
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero), hello.GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal("https://blog.example.org/img/hello.png", Str(hello, "coverUrl"));
        Assert.Equal("ro", Str(hello, "language"));
        var only = articles.Single(a => Str(a, "title") == "Only content");
        Assert.Equal("The body has no summary.", Str(only, "excerpt"));
        Assert.Equal("https://blog.example.org/img/thumb.jpg", Str(only, "coverUrl"));
    }

    [Fact]
    public async Task SourcesAreValidated_AndTheCodesSourcesAreStoredAtStartup()
    {
        await using var h = await StartAsync(o =>
        {
            o.AddSource("coded", "Coded", RssUrl, s => { s.RequireApproval = true; s.Terms["currencies"] = ["EUR"]; });
            o.AddSource("ftp", "Ftp", "ftp://example.com/feed");
        });
        var (_, sources) = await h.GetAsync($"{Admin}/sources");
        var coded = Assert.Single(sources.GetProperty("items").EnumerateArray());
        Assert.Equal("coded", Str(coded, "id"));
        Assert.True(coded.GetProperty("requireApproval").GetBoolean());

        var (ftp, body) = await h.PostAsync($"{Admin}/sources", new { name = "X", feedUrl = "ftp://example.com/feed" });
        Assert.Equal(HttpStatusCode.BadRequest, ftp);
        Assert.Equal("feedUrl", Str(body, "field"));
        Assert.Equal("id", Str((await h.PostAsync($"{Admin}/sources", new { id = "bad id", name = "X", feedUrl = RssUrl })).Body, "field"));
        Assert.Equal("name", Str((await h.PostAsync($"{Admin}/sources", new { feedUrl = RssUrl })).Body, "field"));
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/sources", new { id = "coded", name = "Again", feedUrl = RssUrl })).Status);
        Assert.Equal("intervalMinutes", Str((await h.PostAsync($"{Admin}/sources", new { name = "X", feedUrl = RssUrl, intervalMinutes = 0 })).Body, "field"));
        // a source without an id gets an uppercase ULID (names may repeat); disabled sources stay in the list
        var (_, made) = await h.PostAsync($"{Admin}/sources", new { name = "Central Bank", feedUrl = RssUrl, enabled = false });
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", Str(made, "id"));
        var (_, same) = await h.PostAsync($"{Admin}/sources", new { name = "Central Bank", feedUrl = RssUrl });
        Assert.NotEqual(Str(made, "id"), Str(same, "id"));
        Assert.False(made.GetProperty("enabled").GetBoolean());
        Assert.Equal(60, made.GetProperty("intervalMinutes").GetInt32());
        Assert.Equal(300, made.GetProperty("summaryLength").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/sources/{Str(made, "id")}")).StatusCode);
    }

    [Fact]
    public async Task EachSourceIsAJob_AndTheCodeSourcesAreUpsertedKeepingWhatTheRunsRecorded()
    {
        await using var h = await StartAsync(o => o.AddSource("coded", "Coded", RssUrl), jobs: true);
        var (_, jobs) = await h.GetAsync("/api/v1/qd/jobs");
        var job = jobs.EnumerateArray().Single(j => Str(j, "id") == "content-import:coded");
        Assert.Equal(3_600_000, job.GetProperty("interval").GetInt64());
        Assert.Equal(["content", "import"], Strings(job.GetProperty("tags")));

        // a source made later is scheduled at once, and an interval change reaches its job
        await h.PostAsync($"{Admin}/sources", Source("later", AtomUrl, new { intervalMinutes = 15 }));
        var (_, after) = await h.GetAsync("/api/v1/qd/jobs/content-import:later");
        Assert.Equal(900_000, after.GetProperty("interval").GetInt64());
        await h.PutAsync($"{Admin}/sources/later", Source("later", AtomUrl, new { intervalMinutes = 30 }));
        await Task.Delay(100);
        Assert.Equal(1_800_000, (await h.GetAsync("/api/v1/qd/jobs/content-import:later")).Body.GetProperty("interval").GetInt64());

        // the job's run: fetched, added and skipped as the run's properties
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync("/api/v1/qd/jobs/content-import:coded/trigger")).Status);
        await h.Host.Services.GetRequiredService<Qodalis.Server.Plugin.Jobs.QdJobScheduler>().WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var (_, runs) = await h.GetAsync("/api/v1/qd/jobs/content-import:coded/history");
        var run = runs.GetProperty("items")[0];
        Assert.Equal("completed", Str(run, "status"));
        Assert.Equal(3, run.GetProperty("properties").GetProperty("added").GetInt32());
        Assert.Equal(3, (await ArticlesAsync(h)).Count);
    }

    [Fact]
    public async Task WithoutTheJobsPlugin_ATimerImportsDueSourcesAndPublishes()
    {
        await using var h = await StartAsync(o =>
        {
            o.AddSource("coded", "Coded", RssUrl);
            o.PublishPollInterval = TimeSpan.FromMilliseconds(50);
        });
        for (var i = 0; i < 100 && (await ArticlesAsync(h)).Count < 3; i++) await Task.Delay(50);
        Assert.Equal(3, (await ArticlesAsync(h)).Count);
    }

    [Theory]
    [InlineData("<p>Hello&nbsp;<b>world</b> &amp; <i>all</i></p>", "Hello world & all")]
    [InlineData("a<script>var x = '</b>';</script>b<style>p{}</style>c", "a b c")]
    [InlineData("  many \n\n  spaces\t here ", "many spaces here")]
    [InlineData(null, "")]
    public void StripHtml_RemovesTagsAndScripts_DecodesAndCollapses(string? html, string expected) =>
        Assert.Equal(expected, ContentImporter.StripHtml(html));

    [Theory]
    [InlineData("one two three four five", 100, "one two three four five")]
    [InlineData("one two three four five", 13, "one two three…")]
    [InlineData("one two three four five", 14, "one two three…")]
    [InlineData("one two three four five", 9, "one two…")]
    [InlineData("<p>abcdefghijkl</p>", 5, "abcde…")]
    public void Summarize_CutsAtAWordBoundary(string text, int length, string expected) =>
        Assert.Equal(expected, ContentImporter.Summarize(text, length));

    [Theory]
    [InlineData("Fri, 12 Dec 2026 09:30:00 GMT", "2026-12-12T09:30:00Z")]
    [InlineData("Thu, 11 Dec 2026 07:00:00 EST", "2026-12-11T12:00:00Z")]
    [InlineData("Wed, 10 Dec 2026 12:00:00 +0200", "2026-12-10T10:00:00Z")]
    [InlineData("2026-12-12T08:00:00+02:00", "2026-12-12T06:00:00Z")]
    [InlineData("2026-12-12", "2026-12-12T00:00:00Z")]
    public void ParseDate_ReadsRfc822AndIso(string text, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), ContentImporter.ParseDate(text));

    [Fact]
    public void ParseDate_AnswersNullForGarbage() => Assert.Null(ContentImporter.ParseDate("yesterday-ish"));

    [Fact]
    public void Parse_RefusesDtdsAndForeignDocuments()
    {
        Assert.Throws<InvalidOperationException>(() => ContentImporter.Parse("<!DOCTYPE rss [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><rss><channel><item><title>&x;</title></item></channel></rss>"));
        Assert.Throws<InvalidOperationException>(() => ContentImporter.Parse("<html/>"));
        Assert.Empty(ContentImporter.Parse("<rss><channel></channel></rss>"));
    }
}
