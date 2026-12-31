using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Serving published sites at the server's root: choosing the site (prefix, host), 301/304/404, headers, caching, fall-through (port of the Node <c>site-serve.test.ts</c>).
/// The files are the hand-made build of the test helper (this server never renders), so the tests that read rendered text read the helper's markup.
/// </summary>
public abstract class SiteServeTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string Csp = "default-src 'none'; img-src 'self' data: https:; font-src 'self'; style-src 'self'; frame-src https://www.youtube-nocookie.com https://player.vimeo.com; form-action 'self'; base-uri 'none'; frame-ancestors 'self'";

    private string _siteId = "";
    private string _home = "";
    private string _about = "";

    private async Task StartPublished(string? siteJson = null, Action<SiteOptions>? options = null, bool spy = false, Action<IApplicationBuilder>? beforeRouting = null)
    {
        await Start(options, spy: spy, beforeRouting: beforeRouting);
        var site = await A.Site(siteJson);
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        _about = Id(await A.Page(_siteId, $$"""{ "title": "About", "document": {{Doc(("b1", "About us"))}} }"""));
        await A.Publish(_siteId, [_home, _about]);
    }

    private static string? TitleOf(Res res) => Regex.Match(res.Text, "<title>([^<]*)</title>") is { Success: true } m ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value) : null;

    [Fact]
    public async Task Serves_the_home_page_and_a_page_below_the_prefix_with_the_spec_headers()
    {
        await StartPublished();
        var home = await A.Fetch("/demo");
        Assert.Equal(200, home.Status);
        Assert.Equal("text/html; charset=utf-8", home.Header("Content-Type"));
        Assert.Equal(Csp, home.Header("Content-Security-Policy"));
        Assert.Equal("nosniff", home.Header("X-Content-Type-Options"));
        Assert.Equal("strict-origin-when-cross-origin", home.Header("Referrer-Policy"));
        Assert.Equal("public, max-age=60", home.Header("Cache-Control"));
        Assert.Matches("^\"?[0-9a-f]+\"?$", home.Header("ETag"));
        Assert.Contains("<!doctype html>", home.Text);
        var about = await A.Fetch("/demo/about");
        Assert.Equal(200, about.Status);
        Assert.Contains("About us", about.Text);
    }

    [Fact]
    public async Task Serves_the_stylesheet_under_assets_as_text_css_with_the_ordinary_cache_when_its_name_holds_no_checked_hash()
    {
        await StartPublished();
        var html = (await A.Fetch("/demo")).Text;
        var href = Regex.Match(html, "href=\"(/demo/assets/[^\"]+\\.css)\"").Groups[1].Value;
        var css = await A.Fetch(href);
        Assert.Equal(200, css.Status);
        Assert.StartsWith("text/css", css.Header("Content-Type"));
        Assert.StartsWith("public, max-age=", css.Header("Cache-Control"));
        Assert.DoesNotContain("immutable", css.Header("Cache-Control"));
        // a file that is not a page is sent sandboxed with nothing loadable
        Assert.Equal("sandbox; default-src 'none'", css.Header("Content-Security-Policy"));
    }

    [Fact]
    public async Task Serves_robots_txt_and_answers_HEAD_without_a_body()
    {
        await StartPublished();
        var robots = await A.Fetch("/demo/robots.txt");
        Assert.Equal(200, robots.Status);
        Assert.StartsWith("text/plain", robots.Header("Content-Type"));
        var head = await A.Fetch("/demo/about", method: HttpMethod.Head);
        Assert.Equal(200, head.Status);
        Assert.Empty(head.Bytes);
        Assert.Contains("text/html", head.Header("Content-Type"));
    }

    [Fact]
    public async Task A_trailing_slash_is_a_301_to_the_path_without_it_the_query_kept()
    {
        await StartPublished();
        var res = await A.Fetch("/demo/about/?x=1");
        Assert.Equal((301, "/demo/about?x=1"), (res.Status, res.Location));
        var prefix = await A.Fetch("/demo/");
        Assert.Equal((301, "/demo"), (prefix.Status, prefix.Location));
    }

    [Fact]
    public async Task If_None_Match_with_the_ETag_is_a_304_without_a_body()
    {
        await StartPublished();
        var first = await A.Fetch("/demo/about");
        var second = await A.Fetch("/demo/about", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", first.Header("ETag")));
        Assert.Equal(304, second.Status);
        Assert.Empty(second.Bytes);
        Assert.Equal(200, (await A.Fetch("/demo/about", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"other\""))).Status);
    }

    [Fact]
    public async Task An_unknown_path_inside_the_site_is_the_versions_404_page_with_status_404_and_the_headers()
    {
        await StartPublished();
        var res = await A.Fetch("/demo/missing");
        Assert.Equal(404, res.Status);
        Assert.Contains("text/html", res.Header("Content-Type"));
        Assert.Equal(Csp, res.Header("Content-Security-Policy"));
        Assert.Contains("<!doctype html>", res.Text);
        Assert.Equal(404, (await A.Fetch("/demo/assets/missing.css")).Status);
    }

    [Fact]
    public async Task A_redirect_automatic_or_manual_is_a_301_with_the_prefix_an_external_target_is_kept_a_published_page_wins_over_a_redirect()
    {
        await StartPublished();
        await A.Put($"/pages/{_about}", """{ "revision": 1, "slug": "team" }""");
        await A.Publish(_siteId, [_about]);
        var old = await A.Fetch("/demo/about");
        Assert.Equal((301, "/demo/team"), (old.Status, old.Location));
        await A.Post($"/sites/{_siteId}/redirects", """{ "fromPath": "/ext", "toPath": "https://example.com/x" }""");
        var ext = await A.Fetch("/demo/ext");
        Assert.Equal((301, "https://example.com/x"), (ext.Status, ext.Location));
        Assert.Equal(200, (await A.Fetch("/demo/team")).Status);
    }

    [Fact]
    public async Task Never_answers_paths_of_the_server_api_ws_qd_go_on_to_the_host_application()
    {
        await StartPublished("""{ "pathPrefix": "" }""");
        foreach (var path in new[] { "/api/qd/unknown", "/qd/unknown", "/ws/unknown" })
        {
            var res = await A.Fetch(path);
            Assert.NotEqual(Csp, res.Header("Content-Security-Policy") ?? "");
        }
        Assert.Equal(200, (await A.Fetch("/")).Status);
    }

    [Fact]
    public async Task Only_GET_and_HEAD_other_methods_go_on()
    {
        await StartPublished();
        var res = await A.Fetch("/demo/about", method: HttpMethod.Post);
        Assert.NotEqual(Csp, res.Header("Content-Security-Policy") ?? "");
    }

    [Fact]
    public async Task A_site_with_no_prefix_and_no_hosts_hands_unknown_paths_on_and_answers_its_own_404_when_no_route_serves_them()
    {
        await StartPublished("""{ "pathPrefix": "" }""", beforeRouting: app => app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/host-route") await context.Response.WriteAsync("host");
            else await next();
        }));
        Assert.Equal(200, (await A.Fetch("/")).Status);
        Assert.Equal(200, (await A.Fetch("/about")).Status);
        Assert.Equal("host", (await A.Fetch("/host-route")).Text);
        var unknown = await A.Fetch("/nothing-here");
        Assert.Equal((404, Csp), (unknown.Status, unknown.Header("Content-Security-Policy")));
    }

    [Fact]
    public async Task A_site_that_was_never_published_is_not_served_the_request_goes_on()
    {
        await Start();
        await A.Site();
        var res = await A.Fetch("/demo");
        Assert.NotEqual(Csp, res.Header("Content-Security-Policy") ?? "");
    }

    [Fact]
    public async Task Chooses_by_host_a_site_listing_the_host_wins_over_one_with_no_hosts_then_the_longest_prefix()
    {
        await Start();
        async Task Make(string name, string body)
        {
            var site = await A.Site($$"""{ "name": "{{name}}", {{body}} }""");
            await A.Publish(Id(site), [Id(site, "homePageId")]);
        }
        await Make("Everywhere", "\"pathPrefix\": \"/shop\"");
        await Make("Deep", "\"pathPrefix\": \"/shop/deep\"");
        await Make("Root of A", "\"pathPrefix\": \"\", \"hosts\": [\"a.example.com\"]");
        await Make("Root of B", "\"pathPrefix\": \"\", \"hosts\": [\"b.example.com\"]");
        // no site lists host C: the longest matching prefix wins
        Assert.Equal("Everywhere", TitleOf(await A.Fetch("/shop", "c.example.com")));
        Assert.Equal("Deep", TitleOf(await A.Fetch("/shop/deep", "c.example.com")));
        // the sites listing A and B win for their host whatever the prefix: /shop is no file of theirs, so it is their 404 page
        var onA = await A.Fetch("/shop", "a.example.com");
        Assert.Equal((404, "Page not found · Root of A"), (onA.Status, TitleOf(onA)));
        Assert.Equal("Root of A", TitleOf(await A.Fetch("/", "a.example.com")));
        Assert.Equal("Root of B", TitleOf(await A.Fetch("/", "b.example.com")));
        // a host that is not allowed is refused by a server without sign-in, before any site
        Assert.Equal(403, (await A.Fetch("/shop", "unknown.example.org")).Status);
    }

    [Fact]
    public async Task A_host_only_site_answers_its_own_404_page_for_unknown_paths()
    {
        await Start();
        var site = await A.Site("""{ "pathPrefix": "", "hosts": ["a.example.com"] }""");
        await A.Publish(Id(site), [Id(site, "homePageId")]);
        var res = await A.Fetch("/nothing", "a.example.com");
        Assert.Equal(404, res.Status);
        Assert.Equal(Csp, res.Header("Content-Security-Policy"));
    }

    [Fact]
    public async Task CacheSeconds_sets_Cache_Control_of_the_pages()
    {
        await Start(o => o.CacheSeconds = 5);
        var site = await A.Site();
        await A.Publish(Id(site), [Id(site, "homePageId")]);
        Assert.Equal("public, max-age=5", (await A.Fetch("/demo")).Header("Cache-Control"));
    }

    [Fact]
    public async Task The_routing_table_is_cached_for_5_seconds_and_dropped_on_every_write()
    {
        await StartPublished(spy: true);
        Assert.Equal(200, (await A.Fetch("/demo/about")).Status);
        var before = H.Spy!.CallsOf("RoutingTableAsync");
        await A.Fetch("/demo/about");
        await A.Fetch("/demo");
        Assert.Equal(before, H.Spy.CallsOf("RoutingTableAsync"));
        // a write through the API drops the cache (the routing table is read again)
        await A.Put($"/sites/{_siteId}", """{ "title": "Changed" }""");
        await A.Fetch("/demo/about");
        Assert.Equal(before + 1, H.Spy.CallsOf("RoutingTableAsync"));
        // and the cache expires by itself
        H.Time.Advance(TimeSpan.FromMilliseconds(6000));
        await A.Fetch("/demo/about");
        Assert.Equal(before + 2, H.Spy.CallsOf("RoutingTableAsync"));
    }

    [Fact]
    public async Task A_change_of_the_address_shows_at_once()
    {
        await StartPublished();
        await A.Put($"/sites/{_siteId}", """{ "pathPrefix": "/moved" }""");
        Assert.Equal(200, (await A.Fetch("/moved/about")).Status);
        Assert.NotEqual(Csp, (await A.Fetch("/demo/about")).Header("Content-Security-Policy") ?? "");
    }

    [Fact]
    public async Task The_site_changed_event_of_another_copy_drops_the_routing_table()
    {
        await StartPublished(spy: true);
        await A.Fetch("/demo");
        var before = H.Spy!.CallsOf("RoutingTableAsync");
        await A.Fetch("/demo");
        Assert.Equal(before, H.Spy.CallsOf("RoutingTableAsync"));
        await H.Host.Services.GetRequiredService<IQdEventBus>().PublishAsync("site:changed", new { kind = "site", action = "update", siteId = "x" });
        for (var i = 0; i < 100 && H.Spy.CallsOf("RoutingTableAsync") == before; i++)
        {
            await A.Fetch("/demo");
            await Task.Delay(20);
        }
        Assert.Equal(before + 1, H.Spy.CallsOf("RoutingTableAsync"));
    }

    [Fact]
    public async Task Rolling_back_changes_what_is_served()
    {
        await StartPublished();
        var v1 = (await A.Get($"/sites/{_siteId}/versions")).Items[0]!;
        await A.Put($"/pages/{_about}", $$"""{ "revision": 1, "document": {{Doc(("b1", "New text"))}} }""");
        await A.Publish(_siteId, [_about]);
        Assert.Contains("New text", (await A.Fetch("/demo/about")).Text);
        await A.Post($"/versions/{Id(v1)}/activate");
        Assert.Contains("About us", (await A.Fetch("/demo/about")).Text);
    }

    [Fact]
    public async Task Noindex_a_site_that_is_not_indexable_serves_robots_txt_that_disallows_everything()
    {
        await StartPublished();
        await A.Put($"/sites/{_siteId}", """{ "indexable": false }""");
        await A.Publish(_siteId);
        Assert.Matches("Disallow: /", (await A.Fetch("/demo/robots.txt")).Text);
    }

    // ---- a site that lists a host, behind a proxy: the host is the one the host application resolves

    private async Task StartBehindProxy(bool forwardedHeaders)
    {
        await Start(
            qd: c =>
            {
                if (forwardedHeaders) c.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedHost);
            },
            beforeRouting: forwardedHeaders ? app => app.UseForwardedHeaders() : null,
            // the serving middleware runs first, before the test host gives the connection its address: a filter in front of everything does it (a real listener has the address already)
            afterSite: c => c.Services.Insert(0, ServiceDescriptor.Transient<Microsoft.AspNetCore.Hosting.IStartupFilter, TestAddressFilter>()));
        var site = await A.Site("""{ "hosts": ["demo.example.com"] }""");
        await A.Publish(Id(site), [Id(site, "homePageId")]);
    }

    private sealed class TestAddressFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, go) =>
            {
                context.Connection.RemoteIpAddress ??= context.Request.Headers.TryGetValue("X-Test-Ip", out var ip) && System.Net.IPAddress.TryParse(ip, out var parsed) ? parsed : System.Net.IPAddress.Loopback;
                return go();
            });
            next(app);
        };
    }

    private Task<Res> ThroughProxy(string forwardedHost, string? from = null) =>
        // the proxy reaches the server under its own name (an allowed one); the visitor's name is in X-Forwarded-Host
        A.Fetch("/demo", "a.example.com", null, r =>
        {
            r.Headers.TryAddWithoutValidation("X-Forwarded-Host", forwardedHost);
            if (from != null) r.Headers.TryAddWithoutValidation("X-Test-Ip", from);
        });

    [Fact]
    public async Task A_site_that_lists_a_host_is_served_behind_a_proxy_that_rewrites_the_Host_when_the_host_application_trusts_X_Forwarded_Host()
    {
        await StartBehindProxy(forwardedHeaders: true);
        var served = await ThroughProxy("demo.example.com");
        Assert.Equal((200, Csp), (served.Status, served.Header("Content-Security-Policy")));
        // the connection's own host is not a host of the site
        Assert.NotEqual(Csp, (await A.Fetch("/demo", "a.example.com")).Header("Content-Security-Policy"));
        // a proxy the host does not trust is not believed
        Assert.NotEqual(Csp, (await ThroughProxy("demo.example.com", "203.0.113.9")).Header("Content-Security-Policy"));
    }

    [Fact]
    public async Task Without_forwarded_headers_enabled_by_the_host_application_a_forged_X_Forwarded_Host_does_not_select_a_site()
    {
        await StartBehindProxy(forwardedHeaders: false);
        Assert.NotEqual(Csp, (await ThroughProxy("demo.example.com")).Header("Content-Security-Policy"));
        // the Host itself still does
        Assert.Equal(200, (await A.Fetch("/demo", "demo.example.com")).Status);
    }

    [Theory]
    [InlineData("/demo/%2e%2e/api/qd/versions")]
    [InlineData("//evil.example.com/")]
    [InlineData("/demo//evil.example.com/x/")]
    [InlineData("/demo/a%5Cb/")]
    public async Task A_request_path_that_could_send_a_visitor_to_another_host_is_never_redirected(string path)
    {
        // the Node contract's unsafe-path serving rule: no 301 whose Location a browser reads as another host
        await StartPublished();
        var res = await A.Fetch(path);
        if (res.Status is 301 or 302 or 307 or 308) Assert.True(SiteServing.IsSafeInternalLocation(res.Location ?? ""), $"{path} redirected to {res.Location}");
    }
}

public sealed class SiteServeMemoryTests() : SiteServeTests(SiteStoreKind.Memory);

public sealed class SiteServeSqliteTests() : SiteServeTests(SiteStoreKind.Sqlite);
