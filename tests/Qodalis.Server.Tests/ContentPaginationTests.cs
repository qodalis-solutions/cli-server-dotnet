using System.Net;
using System.Text.Json;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Every list of the content plugin takes page (from 1) and size (1..100, default 20) and answers { items, total }.</summary>
public abstract partial class ContentTests
{
    private static async Task CheckPagedAsync(ContentTestHost h, string url, int total, string? user = null)
    {
        string Url(string query) => $"{url}{(url.Contains('?') ? '&' : '?')}{query}";
        var (_, first) = await h.GetAsync(Url("size=2"), user);
        Assert.Equal(total, first.GetProperty("total").GetInt32());
        Assert.Equal(Math.Min(2, total), first.GetProperty("items").GetArrayLength());
        var lastPage = (total + 1) / 2;
        var (_, last) = await h.GetAsync(Url($"page={lastPage}&size=2"), user);
        Assert.Equal(total - (lastPage - 1) * 2, last.GetProperty("items").GetArrayLength());
        var (_, beyond) = await h.GetAsync(Url($"page={lastPage + 1}&size=2"), user);
        Assert.Equal(0, beyond.GetProperty("items").GetArrayLength());
        Assert.Equal(total, beyond.GetProperty("total").GetInt32());
        var (_, all) = await h.GetAsync(url, user); // the default size is 20
        Assert.Equal(Math.Min(total, 20), all.GetProperty("items").GetArrayLength());
        foreach (var bad in new[] { "size=0", "size=101", "size=x", "page=0", "page=-1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync(Url(bad), user)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(Url("size=100"), user)).Status);
    }

    [Fact]
    public async Task EveryAdminList_IsPaged_WithTotalLastPageAndSizeBounds()
    {
        await using var h = await StartAsync();
        for (var i = 0; i < 5; i++) await h.PostAsync($"{Admin}/categories", new { name = $"Cat {i}", position = 5 - i });
        for (var i = 0; i < 3; i++) await h.PostAsync($"{Admin}/sources", new { name = $"Source {i}", feedUrl = $"https://feeds.example.com/{i}.xml" });
        var article = await h.CreateAsync(new { title = "Rev", body = "v1", tags = new[] { "t1" }, terms = new Dictionary<string, string[]> { ["Currencies"] = ["EUR", "USD", "RON"], ["Banks"] = ["ECB"], ["Topics"] = ["a"] } });
        var id = Str(article, "id");
        for (var i = 2; i <= 5; i++) await h.PutAsync($"{Admin}/articles/{id}", new { body = $"v{i}", revision = i - 1 });
        for (var i = 0; i < 4; i++) await h.CreateAsync(new { title = $"Extra {i}" });

        await CheckPagedAsync(h, $"{Admin}/categories", 5);
        await CheckPagedAsync(h, $"{Admin}/sources", 3);
        await CheckPagedAsync(h, $"{Admin}/taxonomies", 3);
        await CheckPagedAsync(h, $"{Admin}/taxonomies/Currencies/values", 3);
        await CheckPagedAsync(h, $"{Admin}/articles/{id}/revisions", 5);
        await CheckPagedAsync(h, $"{Admin}/articles", 5);
        // categories come ordered by position, then name
        var (_, cats) = await h.GetAsync($"{Admin}/categories?size=100");
        Assert.Equal(["Cat 4", "Cat 3", "Cat 2", "Cat 1", "Cat 0"], cats.GetProperty("items").EnumerateArray().Select(c => Str(c, "name")).ToList());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/taxonomies/Nope/values")).Status);
        Assert.Equal("Currencies", Str((await h.GetAsync($"{Admin}/taxonomies/Currencies/values")).Body, "key"));
    }

    [Fact]
    public async Task TheTaxonomyList_CapsTheInlineValuesAt100_AndTheValuesEndpointPagesTheRest()
    {
        await using var h = await StartAsync();
        var values = Enumerable.Range(0, 130).Select(i => $"v{i:D3}").ToArray();
        for (var i = 0; i < 130; i += 20)
            await h.CreateAsync(new { title = $"Many {i}", terms = new Dictionary<string, string[]> { ["Big"] = values.Skip(i).Take(20).ToArray() } });
        var (_, list) = await h.GetAsync($"{Admin}/taxonomies");
        var big = list.GetProperty("items").EnumerateArray().Single(t => Str(t, "key") == "Big");
        Assert.Equal(130, big.GetProperty("valueCount").GetInt32());
        Assert.Equal(100, big.GetProperty("values").GetArrayLength());
        var (_, rest) = await h.GetAsync($"{Admin}/taxonomies/Big/values?page=2&size=100");
        Assert.Equal(130, rest.GetProperty("total").GetInt32());
        Assert.Equal(30, rest.GetProperty("items").GetArrayLength());
        Assert.Equal("v100", Str(rest.GetProperty("items")[0], "value"));
    }

    [Fact]
    public async Task TheCommentLists_AreAlsoPaged_AdminAndPublic()
    {
        await using var h = await StartAsync();
        await h.PutAsync($"{Admin}/settings", new { autoApproveUsers = true });
        await h.PublishedAsync("Discussed");
        for (var i = 0; i < 5; i++) await h.PostAsync($"{Public}/articles/discussed/comments", new { body = $"c{i}" }, $"u{i};commands:execute");
        await CheckPagedAsync(h, $"{Public}/articles/discussed/comments", 5);
        await CheckPagedAsync(h, $"{Admin}/comments", 5);
        await CheckPagedAsync(h, $"{Public}/articles", 1);
    }

    [Fact]
    public async Task TaxonomyQ_IsCaseInsensitive_PrefixMatchesFirst_ThenContains()
    {
        await using var h = await StartAsync();
        await h.CreateAsync(new { title = "A", terms = new Dictionary<string, string[]> { ["Currencies"] = ["USD", "EUR", "Eurasian", "pound-eur", "RON"], ["Euro-zone"] = ["x"], ["Banks"] = ["ECB"] } });
        var (_, values) = await h.GetAsync($"{Admin}/taxonomies/Currencies/values?q=EUR");
        Assert.Equal(["EUR", "Eurasian", "pound-eur"], values.GetProperty("items").EnumerateArray().Select(v => Str(v, "value")).ToList());
        Assert.Equal(3, values.GetProperty("total").GetInt32());
        var (_, keys) = await h.GetAsync($"{Admin}/taxonomies?q=EU");
        Assert.Equal(["Euro-zone"], keys.GetProperty("items").EnumerateArray().Select(t => Str(t, "key")).ToList());
        var (_, contains) = await h.GetAsync($"{Admin}/taxonomies?q=an");
        Assert.Equal(["Banks"], contains.GetProperty("items").EnumerateArray().Select(t => Str(t, "key")).ToList());
        Assert.Equal(0, (await h.GetAsync($"{Admin}/taxonomies?q=zzz")).Body.GetProperty("total").GetInt32());
    }
}
