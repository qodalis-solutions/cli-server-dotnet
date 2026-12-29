using System.Net;
using Qodalis.Server.Abstractions.Cache;
using Microsoft.Extensions.DependencyInjection;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The public content API is kept in the response cache and every change drops it (<c>content:changed</c>).</summary>
public sealed class ContentResponseCacheTests
{
    private static string XCache(HttpResponseMessage r) => r.Headers.TryGetValues("X-Cache", out var v) ? v.Single() : "none";

    [Fact]
    public async Task APublicGet_IsAMissThenAHit_AFlowOfCredentialsIsNeverCached_AndAChangeDropsIt()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("First");
        var url = $"{Public}/articles";
        var first = await h.SendAsync(HttpMethod.Get, url);
        Assert.Equal("MISS", XCache(first));
        var second = await h.SendAsync(HttpMethod.Get, url);
        Assert.Equal("HIT", XCache(second));
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(first.Headers.ETag, second.Headers.ETag);

        // a conditional request on a hit answers 304
        var conditional = await h.SendAsync(HttpMethod.Get, url, configure: r => r.Headers.IfNoneMatch.Add(first.Headers.ETag!));
        Assert.Equal(HttpStatusCode.NotModified, conditional.StatusCode);

        // a request with credentials passes through untouched
        var signedIn = await h.SendAsync(HttpMethod.Get, url, configure: r => r.Headers.Add("Authorization", "Bearer x"));
        Assert.Equal("none", XCache(signedIn));
        var cookie = await h.SendAsync(HttpMethod.Get, url, configure: r => r.Headers.Add("Cookie", "a=b"));
        Assert.Equal("none", XCache(cookie));

        // a change drops it at once, on this copy
        await h.PublishedAsync("Second");
        var after = await h.SendAsync(HttpMethod.Get, url);
        Assert.Equal("MISS", XCache(after));
        Assert.Contains("Second", await after.Content.ReadAsStringAsync());
        Assert.Equal("HIT", XCache(await h.SendAsync(HttpMethod.Get, url)));
    }

    [Fact]
    public async Task ContentChanged_FromAnotherCopy_DropsTheAnswersToo_AndIsInternal()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("First");
        var url = $"{Public}/articles";
        await h.SendAsync(HttpMethod.Get, url);
        Assert.Equal("HIT", XCache(await h.SendAsync(HttpMethod.Get, url)));
        // another copy published: only the event reaches this one
        var bus = Qodalis.Server.Abstractions.Events.QdEventBusSourceExtensions.ForSource(h.Host.Services.GetRequiredService<Qodalis.Server.Abstractions.Events.IQdEventBus>(), "Qodalis.Server.Plugin.Content")!;
        await bus.PublishAsync("content:changed", new Dictionary<string, object?> { ["kind"] = "article", ["action"] = "publish" }, new Qodalis.Server.Abstractions.Events.QdEventAudience(Internal: true));
        await h.Host.Services.GetRequiredService<Qodalis.Server.Services.QdEventBus>().IdleAsync();
        await Task.Delay(50);
        Assert.Equal("MISS", XCache(await h.SendAsync(HttpMethod.Get, url)));
    }

    [Fact]
    public async Task TheCommentsOfASiteWithACommenterHook_AreNotCached_AndCacheSecondsZeroTurnsItOff()
    {
        await using var hooked = await StartAsync(options: o => o.Commenter((_, _) => ValueTask.FromResult<Qodalis.Server.Plugin.Content.ContentCommenter?>(null)));
        var article = await hooked.PublishedAsync("Hooked");
        var comments = $"{Public}/articles/{Str(article, "slug")}/comments";
        Assert.Equal("none", XCache(await hooked.SendAsync(HttpMethod.Get, comments)));
        Assert.Equal("MISS", XCache(await hooked.SendAsync(HttpMethod.Get, $"{Public}/articles")));

        await using var off = await StartAsync(options: o => o.MaxAgeSeconds = 0);
        await off.PublishedAsync("Off");
        Assert.Equal("none", XCache(await off.SendAsync(HttpMethod.Get, $"{Public}/articles")));
    }
}

/// <summary>Contract 22: an answer with the request's own scheme, host or port is cached only when the server has a public URL to build it from.</summary>
public sealed class ContentFeedCacheTests
{
    private static string CacheControl(HttpResponseMessage r) => r.Headers.CacheControl?.ToString() ?? "";

    [Fact]
    public async Task FeedsAndSitemap_AreNoStoreWithoutAPublicUrl_AndTheSitemapIsCachedWithOne()
    {
        await using var without = await ContentTestHost.StartAsync(options: o => o.PublicBaseUrlValue = null);
        await without.PublishedAsync("A");
        foreach (var path in new[] { "feed.xml", "atom.xml", "sitemap.xml" })
        {
            var a = await without.SendAsync(HttpMethod.Get, $"{ContentTestHost.Public}/{path}");
            var b = await without.SendAsync(HttpMethod.Get, $"{ContentTestHost.Public}/{path}");
            Assert.Contains("no-store", CacheControl(a));
            Assert.False(b.Headers.TryGetValues("X-Cache", out var hit) && hit.Single() == "HIT", path);
        }
        await using var with = await ContentTestHost.StartAsync();
        await with.PublishedAsync("A");
        await with.SendAsync(HttpMethod.Get, $"{ContentTestHost.Public}/sitemap.xml");
        var second = await with.SendAsync(HttpMethod.Get, $"{ContentTestHost.Public}/sitemap.xml");
        Assert.Equal("HIT", second.Headers.GetValues("X-Cache").Single());
    }
}
