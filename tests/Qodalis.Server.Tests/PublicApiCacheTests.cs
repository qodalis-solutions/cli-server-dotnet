using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Plugin.PublicApi;
using Qodalis.Server.Plugin.Users.Authorization;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Controllers whose answers are cached after the guard: one entry per token, or one shared.</summary>
[ApiController]
[Route("v1/mvc-cache")]
public class CachedPublicController : ControllerBase
{
    public static int Own, Shared, Stacked;

    [HttpGet("own")]
    [RequirePublicApi("rates:read", CacheSeconds = 60, CacheTags = ["rates"])]
    public IActionResult OwnEntry() => Ok(new { n = Interlocked.Increment(ref Own), by = HttpContext.GetQdCaller()!.TokenId });

    [HttpGet("shared")]
    [RequirePublicApi("rates:read", CacheSeconds = 60, CacheShared = true, CacheTags = ["rates"])]
    public IActionResult SharedEntry() => Ok(new { n = Interlocked.Increment(ref Shared) });
}

/// <summary>A controller guard and an action guard with a shared cache: the cache sits after both.</summary>
[ApiController]
[Route("v1/mvc-cache-stacked")]
[RequirePublicApi("banks:read")]
public class StackedCachedController : ControllerBase
{
    public static int Runs;

    [HttpGet]
    [RequirePublicApi("rates:read", CacheSeconds = 60, CacheShared = true)]
    public IActionResult Get() => Ok(new { n = Interlocked.Increment(ref Runs) });
}

/// <summary>The guard's <c>cache</c> option (contract section 20.2): after every guard, token-scoped by default, counted on every hit.</summary>
[Collection("PublicApiCache")]
public class PublicApiCacheTests
{
    private static string XCache(HttpResponseMessage r) => r.Headers.TryGetValues("X-Cache", out var v) ? v.Single() : "none";

    private static void Reset() { CachedPublicController.Own = 0; CachedPublicController.Shared = 0; }

    [Fact]
    public async Task AnAnswer_IsKeptPerToken_EveryHitIsCounted_AndATagDropsIt()
    {
        Reset();
        await using var h = await PublicApiTestHost.StartAsync();
        var (userId, a) = await h.HostTokenAsync("alice");
        var b = await h.NewHostTokenAsync(userId, "second");
        Assert.Equal("MISS", XCache(await h.GetAsync("/v1/mvc-cache/own", a)));
        Assert.Equal("HIT", XCache(await h.GetAsync("/v1/mvc-cache/own", a)));
        Assert.Equal("MISS", XCache(await h.GetAsync("/v1/mvc-cache/own", b))); // the other token has its own entry
        Assert.Equal(2, CachedPublicController.Own);
        var day = PublicApiTestHost.LateEvening.ToString("yyyy-MM-dd");
        Assert.Equal(3, await h.Service<Qodalis.Server.Plugin.PublicApi.IPublicApiUsageStore>().GetAccountCountAsync(userId, day, CancellationToken.None));
        await h.Service<IQdCache>().Namespace("public-api").DeleteByTagAsync("rates");
        Assert.Equal("MISS", XCache(await h.GetAsync("/v1/mvc-cache/own", a)));
    }

    [Fact]
    public async Task ASharedEntry_IsServedToEveryTokenThatPassedTheGuard_ButNeverToOneThatDidNot()
    {
        Reset();
        await using var h = await PublicApiTestHost.StartAsync();
        var (userId, a) = await h.HostTokenAsync("alice", "rates:read", "banks:read");
        var b = await h.NewHostTokenAsync(userId, "second", "rates:read");
        var banksOnly = await h.NewHostTokenAsync(userId, "banks", "banks:read");
        Assert.Equal("MISS", XCache(await h.GetAsync("/v1/mvc-cache/shared", a)));
        Assert.Equal("HIT", XCache(await h.GetAsync("/v1/mvc-cache/shared", b)));
        Assert.Equal(1, CachedPublicController.Shared);
        var refused = await h.GetAsync("/v1/mvc-cache/shared", banksOnly);
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Equal("none", XCache(refused));
        var unauth = await h.GetAsync("/v1/mvc-cache/shared");
        Assert.Equal(401, (int)unauth.StatusCode);
    }

    [Fact]
    public async Task ARequestWithACookie_IsNeverCached()
    {
        Reset();
        await using var h = await PublicApiTestHost.StartAsync();
        var (_, a) = await h.HostTokenAsync("alice");
        for (var i = 0; i < 2; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/v1/mvc-cache/own");
            request.Headers.Add("Authorization", "Bearer " + a);
            request.Headers.Add("Cookie", "x=y");
            Assert.Equal("none", XCache(await h.Client.SendAsync(request)));
        }
        Assert.Equal(2, CachedPublicController.Own);
    }

    [Fact]
    public async Task StackedGuards_AreAllCheckedBeforeACachedAnswerIsServed()
    {
        StackedCachedController.Runs = 0;
        await using var h = await PublicApiTestHost.StartAsync();
        var (userId, both) = await h.HostTokenAsync("alice", "rates:read", "banks:read");
        var ratesOnly = await h.NewHostTokenAsync(userId, "rates", "rates:read");
        Assert.Equal("MISS", XCache(await h.GetAsync("/v1/mvc-cache-stacked", both)));
        Assert.Equal("HIT", XCache(await h.GetAsync("/v1/mvc-cache-stacked", both)));
        // the controller's guard needs banks:read: the entry the first token made is never served to a token without it
        var refused = await h.GetAsync("/v1/mvc-cache-stacked", ratesOnly);
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Equal("none", XCache(refused));
        Assert.Equal(1, StackedCachedController.Runs);
    }
}
