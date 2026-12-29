using System.Net;
using Qodalis.Server.Plugin.Content;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

public class ContentUrlsTests
{
    [Theory]
    [InlineData("http://bank.example.com/a", "https://bank.example.com/a")]
    [InlineData("https://www.ecb.europa.eu//press/x//y", "https://www.ecb.europa.eu/press/x/y")]
    [InlineData("https://Bank.EXAMPLE.com/A", "https://bank.example.com/A")]
    [InlineData("https://bank.example.com:443/a", "https://bank.example.com/a")]
    [InlineData("http://bank.example.com:80/a", "https://bank.example.com/a")]
    [InlineData("https://bank.example.com:8443/a", "https://bank.example.com:8443/a")]
    [InlineData("https://bank.example.com/a#top", "https://bank.example.com/a")]
    [InlineData("https://bank.example.com/a?x=1&y=2", "https://bank.example.com/a?x=1&y=2")]
    [InlineData("https://bank.example.com", "https://bank.example.com/")]
    [InlineData("ftp://x//y", "ftp://x//y")]
    [InlineData("not a url", "not a url")]
    public void Canonical(string input, string expected) => Assert.Equal(expected, ContentUrls.Canonical(input));
}

public abstract partial class ContentTests
{
    private static string RssWith(params string[] links) =>
        "<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>t</title>" +
        string.Concat(links.Select((l, i) => $"<item><title>Item {i}</title><link>{l}</link><pubDate>Mon, 14 Dec 2026 09:00:00 GMT</pubDate></item>")) +
        "</channel></rss>";

    [Fact]
    public async Task Importer_StoresCanonical_AndSkipsAddressVariants()
    {
        await using var h = await StartAsync();
        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.OK, RssWith("https://www.ecb.europa.eu//press/a", "http://bank.example.com/b", "https://bank.example.com/b#x", "https://bank.example.com/c"), "application/rss+xml");
        await h.PostAsync($"{Admin}/sources", Source());

        var first = await FetchAsync(h);
        Assert.Equal((4, 3, 1), (first.GetProperty("fetched").GetInt32(), first.GetProperty("added").GetInt32(), first.GetProperty("skipped").GetInt32()));
        var urls = (await ArticlesAsync(h)).Select(a => Str(a, "sourceUrl")).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["https://bank.example.com/b", "https://bank.example.com/c", "https://www.ecb.europa.eu/press/a"], urls);

        // the same items again, written differently: nothing new
        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.OK, RssWith("https://www.ecb.europa.eu/press/a", "https://bank.example.com//b", "http://bank.example.com/c"), "application/rss+xml");
        var second = await FetchAsync(h);
        Assert.Equal((0, 3), (second.GetProperty("added").GetInt32(), second.GetProperty("skipped").GetInt32()));
    }

    [Fact]
    public async Task Importer_SkipsItems_WhoseArticleWasStoredNonCanonical()
    {
        await using var h = await StartAsync();
        var now = h.Time.GetUtcNow();
        await h.Store.SaveArticleAsync(new ContentArticle
        {
            Id = "old1", Kind = ContentKinds.Link, Slug = "old", Title = "Old", SourceUrl = "http://bank.example.com/old", Status = ContentStatuses.Hidden,
            CreatedAt = now, UpdatedAt = now,
        }, [], null, 5);
        h.Feeds.Answers[RssUrl] = new(HttpStatusCode.OK, RssWith("https://bank.example.com//old", "https://bank.example.com/old"), "application/rss+xml");
        await h.PostAsync($"{Admin}/sources", Source());
        var result = await FetchAsync(h);
        Assert.Equal((0, 2), (result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
    }

    [Fact]
    public async Task Admin_StoresSourceUrlCanonical_AndConflictsOnCanonicalTwin()
    {
        await using var h = await StartAsync();
        var created = await h.CreateAsync(new { title = "L", kind = "link", sourceUrl = "http://News.Example.com//a#frag" });
        Assert.Equal("https://news.example.com/a", Str(created, "sourceUrl"));
        var (conflict, _) = await h.PostAsync($"{Admin}/articles", new { title = "L2", kind = "link", sourceUrl = "https://news.example.com/a" });
        Assert.Equal(HttpStatusCode.Conflict, conflict);
        var (conflict2, _) = await h.PostAsync($"{Admin}/articles", new { title = "L3", kind = "link", sourceUrl = "http://news.example.com//a" });
        Assert.Equal(HttpStatusCode.Conflict, conflict2);
    }
}
