using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Http;

namespace Qodalis.Cli.Tests;

[ApiController]
[Route("rc")]
public sealed class ResponseCacheTestController : ControllerBase
{
    public static int Calls;

    [HttpGet("plain"), HttpHead("plain"), CliResponseCache(Ttl = 60, Tags = ["rc:plain"])]
    public IActionResult Plain([FromQuery] string? a)
    {
        Interlocked.Increment(ref Calls);
        Response.Headers["X-Handler"] = "yes";
        return Content($"plain {a} {Request.Headers.AcceptLanguage}", "text/plain; charset=utf-8");
    }

    /// <summary>Like <c>plain</c>, with a TTL no slow machine can outlast while a test writes 200 variants.</summary>
    [HttpGet("variants"), CliResponseCache(Ttl = 3600)]
    public IActionResult Variants([FromQuery] string? a)
    {
        Interlocked.Increment(ref Calls);
        return Content($"variants {a}", "text/plain; charset=utf-8");
    }

    [HttpGet("item/{id}"), CliResponseCache(Ttl = 60, Tags = ["rc:item:{id}"])]
    public IActionResult Item(string id)
    {
        Interlocked.Increment(ref Calls);
        return Content($"item {id} v{Calls}", "text/plain");
    }

    [HttpGet("cookie"), CliResponseCache(Ttl = 60)]
    public IActionResult WithCookie()
    {
        Interlocked.Increment(ref Calls);
        Response.Cookies.Append("s", "1");
        return Content("cookie", "text/plain");
    }

    [HttpGet("private"), CliResponseCache(Ttl = 60)]
    public IActionResult Private()
    {
        Interlocked.Increment(ref Calls);
        Response.Headers.CacheControl = "private, max-age=0";
        return Content("private", "text/plain");
    }

    [HttpGet("missing"), CliResponseCache(Ttl = 60)]
    public IActionResult Missing()
    {
        Interlocked.Increment(ref Calls);
        return NotFound("nope");
    }

    [HttpGet("own-etag"), CliResponseCache(Ttl = 60)]
    public IActionResult OwnEtag()
    {
        Interlocked.Increment(ref Calls);
        Response.Headers.ETag = "\"mine\"";
        Response.Headers.CacheControl = "public, max-age=5";
        return Content("etag", "text/plain");
    }

    [HttpGet("known"), CliResponseCache(Ttl = 60, Query = ["page"])]
    public IActionResult Known([FromQuery] int page)
    {
        Interlocked.Increment(ref Calls);
        return Content($"page {page}", "text/plain");
    }

    [HttpGet("cors"), CliResponseCache(Ttl = 60)]
    public IActionResult Cors()
    {
        Interlocked.Increment(ref Calls);
        Response.Headers["Access-Control-Allow-Origin"] = Request.Headers.Origin.ToString();
        Response.Headers["X-Request-Id"] = Guid.NewGuid().ToString();
        return Content("cors", "text/plain");
    }

    [HttpGet("mixed/{id}"), CliResponseCache(Ttl = 60)]
    public IActionResult Mixed(string id)
    {
        Interlocked.Increment(ref Calls);
        return id.StartsWith("bad", StringComparison.Ordinal) ? NotFound("nope") : Content("ok " + id, "text/plain");
    }

    [HttpGet("big"), CliResponseCache(Ttl = 60)]
    public async Task Big()
    {
        Interlocked.Increment(ref Calls);
        Response.ContentType = "text/plain";
        var chunk = new byte[256 * 1024];
        Array.Fill(chunk, (byte)'x');
        for (var i = 0; i < 6; i++) await Response.Body.WriteAsync(chunk);
    }
}

/// <summary>The response cache (contract 12.1 and 20.2).</summary>
public sealed class ResponseCacheTests : IAsyncLifetime
{
    private IHost _host = null!;
    private HttpClient _client = null!;
    private CliCache _cache = null!;

    public async Task InitializeAsync()
    {
        ResponseCacheTestController.Calls = 0;
        _cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() });
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s =>
            {
                s.AddSingleton<ICliCache>(_cache);
                s.AddControllers().AddApplicationPart(typeof(ResponseCacheTests).Assembly);
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
            });
        }).StartAsyncOrDispose();
        _client = _host.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private static string XCache(HttpResponseMessage r) => r.Headers.TryGetValues("X-Cache", out var v) ? v.Single() : "none";

    [Fact]
    public async Task AMiss_IsStored_AHitReplaysTheHandlersAnswer_WithItsHeaders_AndAgeAndXCache()
    {
        var first = await _client.GetAsync("/rc/plain?a=1");
        var second = await _client.GetAsync("/rc/plain?a=1");
        Assert.Equal(("MISS", "HIT"), (XCache(first), XCache(second)));
        Assert.Equal(1, ResponseCacheTestController.Calls);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal("yes", second.Headers.GetValues("X-Handler").Single());
        Assert.True(second.Headers.Contains("Age"));
        Assert.Equal(first.Headers.ETag, second.Headers.ETag);
        Assert.Equal("text/plain; charset=utf-8", second.Content.Headers.ContentType?.ToString());
    }

    [Fact]
    public async Task AMatchingConditionalRequest_GetsA304_FromTheCachedEntry()
    {
        var first = await _client.GetAsync("/rc/plain");
        var etag = first.Headers.ETag!.ToString();
        var request = new HttpRequestMessage(HttpMethod.Get, "/rc/plain");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var second = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Equal("HIT", XCache(second));
        Assert.Equal(1, ResponseCacheTestController.Calls);
    }

    [Theory]
    [InlineData("Authorization", "Bearer x")]
    [InlineData("Cookie", "a=b")]
    [InlineData("X-Api-Key", "k")]
    public async Task ARequestWithCredentials_PassesThroughUntouched_NeverStoredNeverServed_NoXCacheHeader(string header, string value)
    {
        await _client.GetAsync("/rc/plain");
        var request = new HttpRequestMessage(HttpMethod.Get, "/rc/plain");
        request.Headers.TryAddWithoutValidation(header, value);
        var response = await _client.SendAsync(request);
        Assert.Equal("none", XCache(response));
        Assert.Equal(2, ResponseCacheTestController.Calls);
        var again = new HttpRequestMessage(HttpMethod.Get, "/rc/plain");
        again.Headers.TryAddWithoutValidation(header, value);
        await _client.SendAsync(again);
        Assert.Equal(3, ResponseCacheTestController.Calls);
    }

    [Fact]
    public async Task SetCookie_NonOkAndPrivateAnswers_AreNotStored()
    {
        foreach (var path in new[] { "/rc/cookie", "/rc/private", "/rc/missing" })
        {
            var before = ResponseCacheTestController.Calls;
            await _client.GetAsync(path);
            var second = await _client.GetAsync(path);
            Assert.Equal("MISS", XCache(second));
            Assert.Equal(before + 2, ResponseCacheTestController.Calls);
        }
    }

    [Fact]
    public async Task TheHandlersOwnETagIsKept_OneIsComputedOnlyWhenItSetNone()
    {
        var own = await _client.GetAsync("/rc/own-etag");
        Assert.Equal("\"mine\"", own.Headers.ETag!.Tag);
        var hit = await _client.GetAsync("/rc/own-etag");
        Assert.Equal(("HIT", "\"mine\""), (XCache(hit), hit.Headers.ETag!.Tag));
        Assert.Equal("public, max-age=5", hit.Headers.CacheControl!.ToString());
        var computed = await _client.GetAsync("/rc/plain");
        Assert.StartsWith("\"", computed.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task QueryValuesWithSeparators_AreDifferentEntries_AndSoAreDifferentHosts()
    {
        await _client.GetAsync("/rc/plain?a=1%26b%3D2");
        await _client.GetAsync("/rc/plain?a=1&b=2");
        await _client.GetAsync("/rc/plain?a=x%7Cy");
        Assert.Equal(3, ResponseCacheTestController.Calls);
        await _client.GetAsync("/rc/plain?a=1%26b%3D2");
        Assert.Equal(3, ResponseCacheTestController.Calls);

        var other = new HttpRequestMessage(HttpMethod.Get, "/rc/plain?a=1%26b%3D2");
        other.Headers.Host = "evil.example";
        Assert.Equal("MISS", XCache(await _client.SendAsync(other)));
        Assert.Equal(4, ResponseCacheTestController.Calls);
    }

    [Fact]
    public async Task AcceptLanguageMakesTheAnswerDiffer_AcceptEncodingDoesNot()
    {
        var de = new HttpRequestMessage(HttpMethod.Get, "/rc/plain");
        de.Headers.TryAddWithoutValidation("Accept-Language", "de");
        var en = new HttpRequestMessage(HttpMethod.Get, "/rc/plain");
        en.Headers.TryAddWithoutValidation("Accept-Language", "en");
        Assert.Equal("MISS", XCache(await _client.SendAsync(de)));
        Assert.Equal("MISS", XCache(await _client.SendAsync(en)));
        var encoded = new HttpRequestMessage(HttpMethod.Get, "/rc/plain");
        encoded.Headers.TryAddWithoutValidation("Accept-Language", "de");
        encoded.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        Assert.Equal("HIT", XCache(await _client.SendAsync(encoded)));
    }

    [Fact]
    public async Task TheQueryList_LetsOnlyItsParametersThrough_AnotherParameterIsNotCached()
    {
        await _client.GetAsync("/rc/known?page=1");
        Assert.Equal("HIT", XCache(await _client.GetAsync("/rc/known?page=1")));
        var before = ResponseCacheTestController.Calls;
        var unknown = await _client.GetAsync("/rc/known?page=1&junk=1");
        Assert.Equal("none", XCache(unknown));
        await _client.GetAsync("/rc/known?page=1&junk=2");
        Assert.Equal(before + 2, ResponseCacheTestController.Calls);
    }

    [Fact]
    public async Task APathHoldsAtMost200Variants_BeyondThatAnswersAreNotStored()
    {
        for (var i = 0; i < 200; i++) await _client.GetAsync($"/rc/variants?a={i}");
        Assert.Equal(200, ResponseCacheTestController.Calls);
        await _client.GetAsync("/rc/variants?a=extra");
        var again = await _client.GetAsync("/rc/variants?a=extra");
        Assert.Equal("none", XCache(again)); // over the bound it runs uncaptured
        Assert.Equal(202, ResponseCacheTestController.Calls);
        Assert.Equal("HIT", XCache(await _client.GetAsync("/rc/variants?a=7")));
    }

    [Fact]
    public async Task AHeadRequest_IsAnsweredFromGetsEntry_AndNeverMakesOne()
    {
        var head = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/rc/plain?a=h"));
        Assert.Equal(1, ResponseCacheTestController.Calls);
        Assert.Equal("none", XCache(head)); // a HEAD miss runs the handler uncaptured and stores nothing
        Assert.Equal("MISS", XCache(await _client.GetAsync("/rc/plain?a=h")));
        var hit = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/rc/plain?a=h"));
        Assert.Equal("HIT", XCache(hit));
        Assert.Equal("", await hit.Content.ReadAsStringAsync());
        Assert.Equal(2, ResponseCacheTestController.Calls);
    }

    [Fact]
    public async Task ALargeAnswer_IsPassedThroughAsItComes_AndNotStored()
    {
        var big = await _client.GetAsync("/rc/big");
        Assert.Equal(6 * 256 * 1024, (await big.Content.ReadAsByteArrayAsync()).Length);
        await _client.GetAsync("/rc/big");
        Assert.Equal(2, ResponseCacheTestController.Calls);
    }

    [Fact]
    public async Task DeletingATag_DropsTheEntriesOfThatTag()
    {
        await _client.GetAsync("/rc/item/1");
        await _client.GetAsync("/rc/item/2");
        Assert.Equal("HIT", XCache(await _client.GetAsync("/rc/item/1")));
        Assert.Equal(1, await _cache.DeleteByTagAsync("rc:item:1"));
        Assert.Equal("MISS", XCache(await _client.GetAsync("/rc/item/1")));
        Assert.Equal("HIT", XCache(await _client.GetAsync("/rc/item/2")));
    }

    [Fact]
    public async Task AKeyOverTheLengthLimit_IsAnsweredUncached_NotWith500()
    {
        var url = "/rc/plain?a=" + new string('x', 700);
        var first = await _client.GetAsync(url);
        var second = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(2, ResponseCacheTestController.Calls);
        Assert.Equal("none", XCache(second));
    }

    [Fact]
    public async Task ManyDistinctPathsThatAreNotStored_NeverStopANewPathFromBeingCached()
    {
        for (var i = 0; i < 10_050; i++) await _client.GetAsync($"/rc/mixed/bad{i}");
        await _client.GetAsync("/rc/mixed/good");
        var second = await _client.GetAsync("/rc/mixed/good");
        Assert.Equal("HIT", XCache(second));
    }

    [Fact]
    public async Task AccessControlAndRequestIdHeaders_AreNeverStored_SoAHitCarriesNoOtherCallersOrigin()
    {
        var first = new HttpRequestMessage(HttpMethod.Get, "/rc/cors");
        first.Headers.TryAddWithoutValidation("Origin", "https://a.example");
        var a = await _client.SendAsync(first);
        Assert.Equal("https://a.example", a.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var hit = await _client.GetAsync("/rc/cors");
        Assert.Equal("HIT", XCache(hit));
        Assert.False(hit.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(hit.Headers.Contains("X-Request-Id"));
    }
}
