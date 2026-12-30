using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.ErrorPages;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// A live site at the root answers its own 404 for every address no route serves (not <c>/api</c>, <c>/ws</c>, <c>/qd</c>); the server's page answers the rest; maintenance answers sites
/// with the server's 503 page (port of the Node <c>site-root-not-found.test.ts</c>).
/// </summary>
public sealed class SiteRootNotFoundTests() : SiteTestBase(SiteStoreKind.Memory)
{
    private const string Html = "text/html";
    private const string NotFoundJson = """{"error":"Not found","code":"not_found"}""";

    private async Task<string> StartSite(bool live = true)
    {
        // a route mounted after the site handler, as a plugin installed later would be
        await Start(afterRouting: app => app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/late") await context.Response.WriteAsync("late route");
            else await next();
        }));
        var site = await A.Site("""{ "name": "Plain", "pathPrefix": "" }""");
        if (live) await A.Publish(Id(site), [Id(site, "homePageId")]);
        return Id(site);
    }

    private Task<Res> Page(string path, string? accept = Html, HttpMethod? method = null) =>
        A.Fetch(path, method: method, configure: r => { if (accept != null) r.Headers.TryAddWithoutValidation("Accept", accept); });

    [Fact]
    public async Task Answers_its_own_404_page_for_html_and_for_other_requests_and_a_route_another_plugin_serves_still_wins()
    {
        await StartSite();
        Assert.Equal("late route", (await A.Fetch("/late")).Text);
        foreach (var accept in new string?[] { Html, null })
        {
            var res = await Page("/nothing/here", accept);
            Assert.Equal(404, res.Status);
            Assert.Contains("frame-src https://www.youtube-nocookie.com", res.Header("Content-Security-Policy"));
            Assert.DoesNotContain("{{serverName}}", res.Text);
        }
        Assert.Equal(404, (await Page("/nothing/here", Html, HttpMethod.Head)).Status);
    }

    [Fact]
    public async Task Qd_api_and_ws_are_not_the_sites_the_server_page_for_a_browser_the_json_answer_under_api_and_ws()
    {
        await StartSite();
        var qd = await Page("/qd/nope");
        Assert.Equal(404, qd.Status);
        Assert.Contains("Page not found", qd.Text);
        Assert.Contains("form-action 'none'", qd.Header("Content-Security-Policy"));
        var api = await Page("/api/nope");
        Assert.Equal(404, api.Status);
        Assert.Equal(NotFoundJson, api.Text);
        Assert.Equal(NotFoundJson, (await Page("/ws/nope")).Text);
    }

    [Fact]
    public async Task Without_a_live_site_the_server_page_answers()
    {
        await StartSite(live: false);
        var res = await Page("/nothing");
        Assert.Equal(404, res.Status);
        Assert.Contains("Page not found", res.Text);
        Assert.Contains("form-action 'none'", res.Header("Content-Security-Policy"));
    }

    [Fact]
    public async Task Maintenance_the_site_answers_the_503_page_and_api_still_works()
    {
        var siteId = await StartSite();
        var pages = H.Host.Services.GetRequiredService<QdErrorPages>();
        pages.Maintenance = () => true;
        var home = await Page("/");
        Assert.Equal((503, "120"), (home.Status, home.Header("Retry-After")));
        Assert.Contains("Maintenance", home.Text);
        Assert.Equal(503, (await Page("/missing")).Status);
        Assert.Equal(200, (await A.Get($"/sites/{siteId}")).Status);
        pages.Maintenance = () => false;
        Assert.Equal(200, (await Page("/")).Status);
    }
}
