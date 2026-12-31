using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Tests;

/// <summary>The origin a page, a preview and the address check name in their policy, from the request (port of Node's <c>requestOrigin</c> in <c>serve.ts</c>): the Host header is never put in a policy as it is.</summary>
public class SiteRequestOriginTests
{
    private static readonly string[] Shop = ["shop.example"];

    [Theory]
    [InlineData("https", "shop.example", "https://shop.example")]
    [InlineData("http", "shop.example:8080", "http://shop.example:8080")]
    [InlineData("http", "SHOP.example", "http://SHOP.example")]
    public void A_host_of_the_site_is_taken_from_the_request_as_it_is(string scheme, string host, string expected) =>
        Assert.Equal(expected, SiteServing.RequestOrigin(scheme, host, Shop, "", ""));

    [Theory]
    [InlineData("a.com; script-src *")]
    [InlineData("x'unsafe-inline'")]
    [InlineData("a.com,b.com")]
    [InlineData("a.com\r\nX: y")]
    [InlineData("a.com:99999999")]
    [InlineData("")]
    public void A_host_that_is_not_a_plain_host_never_reaches_the_policy(string hostile)
    {
        // a site with no address: any plain host is the site's own, a hostile one is replaced by the fallback
        Assert.Equal("", SiteServing.RequestOrigin("http", hostile, [], "", ""));
        Assert.Equal("http://localhost", SiteServing.RequestOrigin("http", hostile, [], "", "http://localhost"));
        // a site with hosts: its own first host
        Assert.Equal("https://shop.example", SiteServing.RequestOrigin("https", hostile, Shop, "", ""));
    }

    [Fact]
    public void A_host_that_is_not_one_of_the_sites_is_replaced_by_the_sites_own_address()
    {
        Assert.Equal("https://shop.example", SiteServing.RequestOrigin("https", "attacker.example", Shop, "", ""));
        Assert.Equal("https://shop.example", SiteServing.RequestOrigin("https", "attacker.example:443", Shop, "", ""));
        // the base address wins over the first host
        Assert.Equal("https://www.shop.example", SiteServing.RequestOrigin("https", "attacker.example", Shop, "https://www.shop.example/en", ""));
        Assert.Equal("https://www.shop.example:8443", SiteServing.RequestOrigin("http", "attacker.example", [], "https://www.shop.example:8443/", ""));
        // a site with only a base address: no host is its own
        Assert.Equal("https://www.shop.example", SiteServing.RequestOrigin("https", "attacker.example", [], "https://www.shop.example", ""));
        Assert.Equal("https://www.shop.example", SiteServing.RequestOrigin("https", "shop.example", [], "https://www.shop.example", ""));
        // a base address that is not http(s) names nothing
        Assert.Equal("", SiteServing.RequestOrigin("https", "attacker.example", [], "javascript:alert(1)", ""));
    }

    [Fact]
    public void A_site_without_addresses_takes_any_plain_host_and_an_address_literal()
    {
        Assert.Equal("http://localhost:5000", SiteServing.RequestOrigin("http", "localhost:5000", [], "", ""));
        Assert.Equal("http://[::1]:8080", SiteServing.RequestOrigin("http", "[::1]:8080", [], "", ""));
        Assert.Equal("http://127.0.0.1", SiteServing.RequestOrigin("http", "127.0.0.1", [], "", ""));
        // only the two schemes exist
        Assert.Equal("http://localhost", SiteServing.RequestOrigin("gopher", "localhost", [], "", ""));
    }

    [Fact]
    public void The_host_digits_are_ascii_only()
    {
        Assert.Equal("", SiteServing.RequestOrigin("http", "shop.example:\u0661\u0662", [], "", ""));
        Assert.Equal("", SiteServing.RequestOrigin("http", "\u0661\u0662.example", [], "", ""));
    }

    private static DefaultHttpContext Context(string host, string scheme, string? forwardedHost, bool enabled)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        if (enabled) services.Configure<ForwardedHeadersOptions>(o => { o.ForwardedHeaders = ForwardedHeaders.XForwardedHost; o.KnownProxies.Clear(); o.KnownNetworks.Clear(); });
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Host = new HostString(host);
        context.Request.Scheme = scheme;
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        if (forwardedHost != null) context.Request.Headers["X-Forwarded-Host"] = forwardedHost;
        return context;
    }

    [Fact]
    public async Task Behind_a_proxy_the_forwarded_host_is_checked_like_any_other_and_a_forged_one_is_ignored()
    {
        // the proxy rewrote the Host to its own name: the visitor's name is the site's, so it is the origin
        Assert.Equal("https://shop.example", await SiteServing.RequestOriginAsync(Context("internal", "https", "shop.example", true), Shop, "", ""));
        // a forwarded host that is not the site's, or not a plain host, is replaced
        Assert.Equal("https://shop.example", await SiteServing.RequestOriginAsync(Context("internal", "https", "attacker.example", true), Shop, "", ""));
        Assert.Equal("https://shop.example", await SiteServing.RequestOriginAsync(Context("internal", "https", "a.com;sandbox", true), Shop, "", ""));
        // the host did not enable X-Forwarded-Host: the connection's own host counts, the forged header does not
        Assert.Equal("", await SiteServing.RequestOriginAsync(Context("x'unsafe-inline'", "http", "shop.example", false), [], "", ""));
        Assert.Equal("http://shop.example", await SiteServing.RequestOriginAsync(Context("internal", "http", "shop.example", false), Shop, "", ""));
    }
}
