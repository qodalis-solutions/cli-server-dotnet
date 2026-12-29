using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Plugin.Content;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Import options (exclude patterns, max age, hook, image fallback), source display fields, background switch and the public API's source block, multi-value filters and language fallback.</summary>
public abstract partial class ContentTests
{
    private const string FeedUrl = "https://feeds.example.com/one.xml";

    private static string Item(string title, string link, DateTimeOffset? date = null, string? html = null) =>
        $"<item><title>{title}</title><link>{link}</link>{(date is { } d ? $"<pubDate>{d.UtcDateTime:R}</pubDate>" : "")}"
        + (html == null ? "" : $"<description><![CDATA[{html}]]></description>") + "</item>";

    private static string Feed(params string[] items) => $"<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>t</title>{string.Concat(items)}</channel></rss>";

    private static void Serve(ContentTestHost h, string url, params string[] items) => h.Feeds.Answers[url] = new(HttpStatusCode.OK, Feed(items), "application/rss+xml");

    private static async Task AddSourceAsync(ContentTestHost h, string id, string url, object? more = null)
    {
        var (status, body) = await h.PostAsync($"{Admin}/sources", Source(id, url, more));
        Assert.True(status == HttpStatusCode.Created, body.ToString());
    }

    private static async Task<JsonElement> ArticleByTitleAsync(ContentTestHost h, string title) =>
        (await ArticlesAsync(h)).Single(a => Str(a, "title") == title);

    // ---------------------------------------------------------------- importer

    [Fact]
    public async Task AFutureDate_IsClampedToNow()
    {
        await using var h = await StartAsync();
        Serve(h, FeedUrl, Item("Future", "https://x.example/1", Start.AddDays(30)), Item("Past", "https://x.example/2", Start.AddDays(-1)));
        await AddSourceAsync(h, "one", FeedUrl);
        await FetchAsync(h, "one");
        Assert.Equal(Start, (await ArticleByTitleAsync(h, "Future")).GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal(Start.AddDays(-1), (await ArticleByTitleAsync(h, "Past")).GetProperty("publishedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task MaxAgeDays_SkipsOldItems_WithoutATombstone()
    {
        await using var h = await StartAsync();
        Serve(h, FeedUrl, Item("Fresh", "https://x.example/1", Start.AddDays(-2)), Item("Old", "https://x.example/2", Start.AddDays(-20)), Item("Undated", "https://x.example/3"));
        await AddSourceAsync(h, "one", FeedUrl, new { maxAgeDays = 7 });
        var result = await FetchAsync(h, "one");
        Assert.Equal((3, 2, 1), (result.GetProperty("fetched").GetInt32(), result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
        Assert.Equal(["Fresh", "Undated"], (await ArticlesAsync(h)).Select(a => Str(a, "title")).Order().ToList());

        // nothing was stored for the old item: lifting the limit imports it
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/sources/one", new { maxAgeDays = (int?)null })).Status);
        Assert.Equal(1, (await FetchAsync(h, "one")).GetProperty("added").GetInt32());
        Assert.Equal(3, (await ArticlesAsync(h)).Count);
    }

    [Fact]
    public async Task ExcludeUrlPatterns_SkipItems_CaseInsensitively()
    {
        await using var h = await StartAsync();
        Serve(h, FeedUrl, Item("A", "https://x.example/news/1"), Item("B", "https://x.example/Sports/2"), Item("C", "https://x.example/video/3"));
        await AddSourceAsync(h, "one", FeedUrl, new { excludeUrlPatterns = new[] { "/sports/", "VIDEO" } });
        var result = await FetchAsync(h, "one");
        Assert.Equal((1, 2), (result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
        Assert.Equal(["A"], (await ArticlesAsync(h)).Select(a => Str(a, "title")));
    }

    [Fact]
    public async Task TheFirstImageOfTheHtml_IsTheCover_WhenImagesAreAllowed()
    {
        await using var h = await StartAsync();
        var tooLong = "https://img.example/" + new string('a', 700) + ".jpg";
        Serve(h, FeedUrl,
            Item("Abs", "https://x.example/1", html: "<p>Hi</p><img alt='x' src=\"https://img.example/a.jpg\"><img src=\"https://img.example/b.jpg\">"),
            Item("Relative", "https://x.example/2", html: "<img src=\"/local/a.jpg\">"),
            Item("Long", "https://x.example/3", html: $"<img src=\"{tooLong}\">"),
            Item("Plain", "https://x.example/4", html: "<p>none</p>"),
            Item("RelFirst", "https://x.example/5", html: "<img src=\"/a.jpg\"><img src=\"https://img.example/later.jpg\">"));
        await AddSourceAsync(h, "one", FeedUrl, new { allowImages = true });
        await FetchAsync(h, "one");
        Assert.Equal("https://img.example/a.jpg", Str(await ArticleByTitleAsync(h, "Abs"), "coverUrl"));
        Assert.Equal(JsonValueKind.Null, (await ArticleByTitleAsync(h, "Relative")).GetProperty("coverUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await ArticleByTitleAsync(h, "Long")).GetProperty("coverUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await ArticleByTitleAsync(h, "Plain")).GetProperty("coverUrl").ValueKind);
        // only the first image counts
        Assert.Equal(JsonValueKind.Null, (await ArticleByTitleAsync(h, "RelFirst")).GetProperty("coverUrl").ValueKind);

        // without allowImages the fallback is not used either
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/sources/one", new { allowImages = false })).Status);
        foreach (var a in await ArticlesAsync(h)) await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{Str(a, "id")}");
        await FetchAsync(h, "one");
        Assert.Equal(JsonValueKind.Null, (await ArticleByTitleAsync(h, "Abs")).GetProperty("coverUrl").ValueKind);
    }

    [Fact]
    public async Task TheImportHook_ChangesTerms_CanSkip_AndAThrowFailsOnlyThatItem()
    {
        await using var h = await StartAsync(options: o => o.OnImport((ctx, _) =>
        {
            if (ctx.Title.StartsWith("Skip", StringComparison.Ordinal)) ctx.Skip = true;
            else if (ctx.Title.StartsWith("Boom", StringComparison.Ordinal)) throw new InvalidOperationException("hook broke");
            else
            {
                ctx.Terms["topic"] = ["rates"];
                ctx.Terms["currencies"].Add("USD");
                Assert.Equal("ecb", ctx.Source.Id);
                Assert.Equal("en", ctx.Language);
            }
            return ValueTask.CompletedTask;
        }));
        Serve(h, FeedUrl, Item("Skip me", "https://x.example/1"), Item("Boom now", "https://x.example/2"), Item("Keep", "https://x.example/3"));
        await AddSourceAsync(h, "ecb", FeedUrl);
        var result = await FetchAsync(h, "ecb");
        Assert.Equal((3, 1, 2), (result.GetProperty("fetched").GetInt32(), result.GetProperty("added").GetInt32(), result.GetProperty("skipped").GetInt32()));
        // the fetch does not fail; the source's last error tells
        Assert.False(result.TryGetProperty("error", out _));
        Assert.Equal("1 item(s) failed in the import hook: hook broke", Str((await h.GetAsync($"{Admin}/sources/ecb")).Body, "lastError"));

        var keep = await ArticleByTitleAsync(h, "Keep");
        var terms = keep.GetProperty("terms");
        Assert.Equal(["rates"], Strings(terms.GetProperty("topic")));
        Assert.Equal(["EUR", "USD"], Strings(terms.GetProperty("currencies")));
        Assert.Single(await ArticlesAsync(h));
    }

    // ---------------------------------------------------------------- background

    [Fact]
    public async Task BackgroundFalse_RegistersNoJobs_ButFetchNowStillWorks_AndCodeSourcesAreStored()
    {
        await using var on = await StartAsync(jobs: true, options: o => o.AddSource("code", "Code", RssUrl));
        var registry = on.Host.Services.GetRequiredService<IQdJobRegistry>();
        Assert.True(registry.IsRegistered("content-publish-scheduled"));
        Assert.True(registry.IsRegistered("content-import:code"));

        await using var off = await StartAsync(jobs: true, options: o =>
        {
            o.Background = false;
            o.AddSource("code", "Code", RssUrl, s => s.RequireApproval = false);
        });
        var jobs = off.Host.Services.GetRequiredService<IQdJobRegistry>();
        Assert.False(jobs.IsRegistered("content-publish-scheduled"));
        Assert.False(jobs.IsRegistered("content-import:code"));
        Assert.NotNull(await off.Store.GetSourceAsync("code"));
        Assert.Equal(3, (await FetchAsync(off, "code")).GetProperty("added").GetInt32());
    }

    // ---------------------------------------------------------------- source fields

    [Fact]
    public async Task TheNewSourceFields_AreValidated_AndRoundTrip()
    {
        await using var h = await StartAsync();
        var (status, created) = await h.PostAsync($"{Admin}/sources", Source("one", FeedUrl, new
        {
            excludeUrlPatterns = new[] { "/a/", "b" }, maxAgeDays = 30, shortName = "ONE", color = "#A1b2C3", website = "https://one.example", group = "pub_1",
        }));
        Assert.Equal(HttpStatusCode.Created, status);
        foreach (var source in new[] { created, (await h.GetAsync($"{Admin}/sources/one")).Body, (await h.GetAsync($"{Admin}/sources")).Body.GetProperty("items").EnumerateArray().Single() })
        {
            Assert.Equal(["/a/", "b"], Strings(source.GetProperty("excludeUrlPatterns")));
            Assert.Equal(30, source.GetProperty("maxAgeDays").GetInt32());
            Assert.Equal(("ONE", "#A1b2C3", "https://one.example", "pub_1"), (Str(source, "shortName"), Str(source, "color"), Str(source, "website"), Str(source, "group")));
        }

        // an update that does not mention them keeps them; null clears
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/sources/one", new { name = "Renamed" })).Status);
        var kept = (await h.GetAsync($"{Admin}/sources/one")).Body;
        Assert.Equal(30, kept.GetProperty("maxAgeDays").GetInt32());
        Assert.Equal("ONE", Str(kept, "shortName"));
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/sources/one", new { maxAgeDays = (int?)null, shortName = (string?)null, excludeUrlPatterns = Array.Empty<string>() })).Status);
        var cleared = (await h.GetAsync($"{Admin}/sources/one")).Body;
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("maxAgeDays").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("shortName").ValueKind);
        Assert.Empty(cleared.GetProperty("excludeUrlPatterns").EnumerateArray());

        // a source with none of them reads as defaults
        await AddSourceAsync(h, "plain", FeedUrl);
        var plain = (await h.GetAsync($"{Admin}/sources/plain")).Body;
        Assert.Empty(plain.GetProperty("excludeUrlPatterns").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("maxAgeDays").ValueKind);
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("group").ValueKind);

        async Task Bad(string field, object? value)
        {
            var (s, error) = await h.PutAsync($"{Admin}/sources/one", new Dictionary<string, object?> { [field] = value });
            Assert.True(s == HttpStatusCode.BadRequest, $"{field}={value}: {s}");
            Assert.Equal(field, Str(error, "field"));
        }
        await Bad("excludeUrlPatterns", Enumerable.Range(0, 21).Select(i => $"p{i}").ToArray());
        await Bad("excludeUrlPatterns", new[] { "" });
        await Bad("excludeUrlPatterns", new[] { new string('x', 201) });
        await Bad("excludeUrlPatterns", "text");
        await Bad("maxAgeDays", 0);
        await Bad("maxAgeDays", 3651);
        await Bad("maxAgeDays", "7");
        await Bad("shortName", new string('x', 33));
        await Bad("color", "red");
        await Bad("color", "#12345");
        await Bad("color", "#12345g");
        await Bad("website", "ftp://x.example");
        await Bad("website", "/relative");
        await Bad("website", "https://x.example/" + new string('a', 300));
        await Bad("group", "has space");
        await Bad("group", new string('g', 65));
    }

    [Fact]
    public async Task CodeSources_TakeTheNewFields_AndAnInvalidOneIsIgnored()
    {
        await using var h = await StartAsync(options: o =>
        {
            o.AddSource("good", "Good", RssUrl, s =>
            {
                s.ExcludeUrlPatterns = ["/x/"]; s.MaxAgeDays = 14; s.ShortName = "G"; s.Color = "#00ff00"; s.Website = "https://good.example"; s.Group = "g1";
            });
            o.AddSource("bad", "Bad", RssUrl, s => s.Color = "green");
        });
        var good = (await h.GetAsync($"{Admin}/sources/good")).Body;
        Assert.Equal(["/x/"], Strings(good.GetProperty("excludeUrlPatterns")));
        Assert.Equal(14, good.GetProperty("maxAgeDays").GetInt32());
        Assert.Equal(("G", "#00ff00", "https://good.example", "g1"), (Str(good, "shortName"), Str(good, "color"), Str(good, "website"), Str(good, "group")));
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/sources/bad")).Status);
    }

    // ---------------------------------------------------------------- public API

    [Fact]
    public async Task PublicArticles_CarryTheirSource_NullWhenThereIsNone()
    {
        await using var h = await StartAsync();
        Serve(h, FeedUrl, Item("Imported", "https://x.example/1", Start.AddDays(-1)));
        await AddSourceAsync(h, "one", FeedUrl, new { shortName = "ONE", color = "#112233", website = "https://one.example" });
        await FetchAsync(h, "one");
        await h.PublishedAsync("Own");
        var (_, list) = await h.GetAsync($"{Public}/articles");
        var items = list.GetProperty("items").EnumerateArray().ToList();
        var imported = items.Single(a => Str(a, "title") == "Imported");
        var source = imported.GetProperty("source");
        Assert.Equal(("one", "ONE", "ONE", "#112233", "https://one.example"), (Str(source, "id"), Str(source, "name"), Str(source, "shortName"), Str(source, "color"), Str(source, "website")));
        Assert.True(!items.Single(a => Str(a, "title") == "Own").TryGetProperty("source", out var none) || none.ValueKind == JsonValueKind.Null);
        var single = (await h.GetAsync($"{Public}/articles/{Str(imported, "slug")}")).Body;
        Assert.Equal("one", Str(single.GetProperty("source"), "id"));

        // the admin list and article carry it too
        var admin = (await h.GetAsync($"{Admin}/articles?size=100")).Body.GetProperty("items").EnumerateArray().Single(a => Str(a, "title") == "Imported");
        Assert.Equal(("one", "ONE"), (Str(admin.GetProperty("source"), "id"), Str(admin.GetProperty("source"), "shortName")));
        Assert.Equal("#112233", Str((await h.GetAsync($"{Admin}/articles/{Str(admin, "id")}")).Body.GetProperty("source"), "color"));

        // a deleted source: no block
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/sources/one")).StatusCode);
        var after = (await h.GetAsync($"{Public}/articles/{Str(imported, "slug")}")).Body;
        Assert.True(!after.TryGetProperty("source", out var gone) || gone.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task TaxonomyFilters_TakeSeveralValues_AndMatchAnyOrAll()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Eur", new { terms = new { currency = new[] { "EUR" } } });
        await h.PublishedAsync("Mdl", new { terms = new { currency = new[] { "MDL" } } });
        await h.PublishedAsync("Usd", new { terms = new { currency = new[] { "USD" } } });
        await h.PublishedAsync("EurNews", new { terms = new { currency = new[] { "EUR" }, kind = new[] { "news" } } });
        await h.PublishedAsync("UsdNews", new { terms = new { currency = new[] { "USD" }, kind = new[] { "news" } } });
        await h.PublishedAsync("Bare", new { terms = new { other = new[] { "x" } } });

        async Task<List<string>> Titles(string query) =>
            [.. (await h.GetAsync($"{Public}/articles?{query}")).Body.GetProperty("items").EnumerateArray().Select(a => Str(a, "title")).Order()];

        Assert.Equal(["Eur", "EurNews", "Mdl"], await Titles("taxonomy.currency=MDL,EUR"));
        Assert.Equal(["Eur", "EurNews"], await Titles("taxonomy.currency=EUR"));
        // all (default): every key must match; any: one is enough
        Assert.Equal(["EurNews"], await Titles("taxonomy.currency=MDL,EUR&taxonomy.kind=news"));
        Assert.Equal(["EurNews"], await Titles("taxonomy.currency=EUR&taxonomy.kind=news&match=all"));
        Assert.Equal(["Eur", "EurNews", "Mdl", "UsdNews"], await Titles("taxonomy.currency=MDL,EUR&taxonomy.kind=news&match=any"));
        Assert.Equal(["Eur", "EurNews"], await Titles("taxonomy.currency=EUR&match=any"));
        var (status, error) = await h.GetAsync($"{Public}/articles?taxonomy.currency=EUR&match=bad");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("match", Str(error, "field"));
    }

    [Fact]
    public async Task LanguageFallback_PicksOneSourcePerGroup_AndKeepsUngroupedArticlesOnThePlainFilter()
    {
        await using var h = await StartAsync();
        string Url(string id) => $"https://feeds.example.com/{id}.xml";
        foreach (var (id, lang, group) in new[] { ("pub-en", "en", "pub"), ("pub-ro", "ro", "pub"), ("pub-ru", "ru", "pub"), ("solo-ru", "ru", "solo"), ("zz", "de", "other1"), ("aa", "fr", "other1") })
        {
            Serve(h, Url(id), Item($"T-{id}", $"https://x.example/{id}", Start.AddDays(-1)));
            await AddSourceAsync(h, id, Url(id), new { language = lang, group });
            await FetchAsync(h, id);
        }
        await h.PublishedAsync("Own en", new { language = "en" });
        await h.PublishedAsync("Own ro", new { language = "ro" });

        async Task<List<string>> Titles(string query) =>
            [.. (await h.GetAsync($"{Public}/articles?size=100&{query}")).Body.GetProperty("items").EnumerateArray().Select(a => Str(a, "title")).Order()];

        // no fallback: the plain language filter
        Assert.Equal(["Own ro", "T-pub-ro"], await Titles("language=ro"));
        // ro: the group "pub" uses its ro source; "solo" (only ru) has none in ro nor en, so its first source; "other1" has neither: first by id (aa)
        Assert.Equal(["Own ro", "T-aa", "T-pub-ro", "T-solo-ru"], await Titles("language=ro&languageFallback=en"));
        // en: the group's en source; no source of its own in en for "solo"/"other1"
        Assert.Equal(["Own en", "T-aa", "T-pub-en", "T-solo-ru"], await Titles("language=en&languageFallback=ro"));
        // ru group sources fall back to ru-less group "other1" through the fallback language de
        Assert.Equal(["Own ro", "T-pub-ro", "T-solo-ru", "T-zz"], await Titles("language=ro&languageFallback=de"));
        // the fallback needs a language
        Assert.Equal(8, (await h.GetAsync($"{Public}/articles?size=100&languageFallback=en")).Body.GetProperty("total").GetInt32());
        // an article of a deleted source falls back to the plain filter
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/sources/pub-ro");
        // (the group "pub" now has pub-en and pub-ru: no ro source, so the en one; T-pub-ro is plain-filtered by its language)
        Assert.Equal(["Own ro", "T-aa", "T-pub-en", "T-pub-ro", "T-solo-ru"], await Titles("language=ro&languageFallback=en"));
    }
}
