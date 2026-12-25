using System.Net;
using Qodalis.Cli.Abstractions.Cache;
using Microsoft.Extensions.DependencyInjection;
using static Qodalis.Cli.Tests.ContentTestHost;

namespace Qodalis.Cli.Tests;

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
        var bus = Qodalis.Cli.Abstractions.Events.CliEventBusSourceExtensions.ForSource(h.Host.Services.GetRequiredService<Qodalis.Cli.Abstractions.Events.ICliEventBus>(), "Qodalis.Cli.Plugin.Content")!;
        await bus.PublishAsync("content:changed", new Dictionary<string, object?> { ["kind"] = "article", ["action"] = "publish" }, new Qodalis.Cli.Abstractions.Events.CliEventAudience(Internal: true));
        await h.Host.Services.GetRequiredService<Qodalis.Cli.Services.CliEventBus>().IdleAsync();
        await Task.Delay(50);
        Assert.Equal("MISS", XCache(await h.SendAsync(HttpMethod.Get, url)));
    }

    [Fact]
    public async Task TheCommentsOfASiteWithACommenterHook_AreNotCached_AndCacheSecondsZeroTurnsItOff()
    {
        await using var hooked = await StartAsync(options: o => o.Commenter((_, _) => ValueTask.FromResult<Qodalis.Cli.Plugin.Content.ContentCommenter?>(null)));
        var article = await hooked.PublishedAsync("Hooked");
        var comments = $"{Public}/articles/{Str(article, "slug")}/comments";
        Assert.Equal("none", XCache(await hooked.SendAsync(HttpMethod.Get, comments)));
        Assert.Equal("MISS", XCache(await hooked.SendAsync(HttpMethod.Get, $"{Public}/articles")));

        await using var off = await StartAsync(options: o => o.MaxAgeSeconds = 0);
        await off.PublishedAsync("Off");
        Assert.Equal("none", XCache(await off.SendAsync(HttpMethod.Get, $"{Public}/articles")));
    }
}
