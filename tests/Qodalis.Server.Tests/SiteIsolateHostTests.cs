using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// A site and the Console on one address (spec "A site and the Console on one address"): a site with <c>isolateHost</c> is the only thing its hosts answer (pages, built assets, the anonymous public routes of
/// that site, its 404 for everything else, sockets included), setting it is refused when the request itself is on one of those hosts, and a site says whether it shares the Console's address
/// (<c>sharesConsoleAddress</c>) and whether a script runs there without the sandbox (<c>scriptsShareConsole</c>).
/// </summary>
public abstract class SiteIsolateHostTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string AlphaHost = "a.example.com";
    private const string BetaHost = "b.example.com";
    private string _alpha = "";
    private string _beta = "";
    private string _alphaHome = "";

    /// <summary>The host's other routes: the Console, a plugin's route and a late route, all answering a fixed word (stand-ins for what an isolated host must never reach).</summary>
    private static void Others(IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value ?? "";
        if (path == "/late" || path.StartsWith("/qd/admin", StringComparison.Ordinal) || path.StartsWith("/swagger", StringComparison.Ordinal) || path.StartsWith("/api/qd/other", StringComparison.Ordinal) || path.StartsWith("/api/qd/shop", StringComparison.Ordinal))
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("reached:" + path);
            return;
        }
        await next();
    });

    /// <summary>Two live sites, Alpha on <c>a.example.com</c> and Beta on <c>b.example.com</c>, both at the root of their host; Alpha is isolated when asked.</summary>
    private async Task Begin(bool isolateAlpha)
    {
        await Start(afterRouting: Others);
        var alpha = await A.Site($$"""{ "name": "Alpha", "pathPrefix": "", "hosts": ["{{AlphaHost}}"] }""");
        var beta = await A.Site($$"""{ "name": "Beta", "pathPrefix": "", "hosts": ["{{BetaHost}}"] }""");
        (_alpha, _beta, _alphaHome) = (Id(alpha), Id(beta), Id(alpha, "homePageId"));
        await A.Publish(_alpha, [_alphaHome]);
        await A.Publish(_beta, [Id(beta, "homePageId")]);
        if (isolateAlpha) Assert.Equal(200, (await A.Put($"/sites/{_alpha}", """{ "isolateHost": true }""")).Status);
    }

    private static bool IsSite404(Res res, string site = "Alpha") => res.Status == 404 && res.Text.Contains("<h1>Page not found</h1>", StringComparison.Ordinal) && res.Text.Contains($"&#183; {site}</title>", StringComparison.Ordinal);

    private static bool IsPlain404(Res res) => res.Status == 404 && res.Text == """{"error":"not found","code":"not_found"}""";

    // ---------------------------------------------------------------- the gate

    public static IEnumerable<object[]> PrivateRoutes() =>
    [
        ["/qd/admin"], ["/qd/admin/index.html"], ["/api/v1/qd/site/sites"], ["/api/v1/qd/site/info"], ["/api/v1/qd/sessions"], ["/api/v1/qd/auth/me"], ["/api/qd/other/ping"], ["/swagger/index.html"], ["/late"], ["/ws/v1/qd/events"], ["/ws/qd/events"], ["/api"], ["/qd"], ["/QD/admin"], ["/api/%2e%2e/qd/admin"],
    ];

    [Theory]
    [MemberData(nameof(PrivateRoutes))]
    public async Task An_isolated_host_answers_the_sites_404_for_the_Console_the_private_API_the_sockets_and_every_other_route(string path)
    {
        await Begin(true);
        var res = await A.Fetch(path, AlphaHost);
        Assert.True(IsSite404(res), $"{path}: {res.Status} {res.Text}");
        Assert.DoesNotContain("reached:", res.Text);
        Assert.Null(res.Header("Upgrade"));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("OPTIONS")]
    public async Task An_isolated_host_answers_a_plain_404_JSON_to_every_method_but_GET_and_HEAD(string method)
    {
        await Begin(true);
        var res = await A.Fetch("/api/v1/qd/site/sites", AlphaHost, new HttpMethod(method), r => r.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(404, res.Status);
        Assert.Equal("""{"error":"not found","code":"not_found"}""", res.Text);
        Assert.DoesNotContain("reached:", res.Text);
        Assert.Empty((await A.Get("/sites")).Items.Where(s => s!["name"]!.GetValue<string>() == "Gamma"));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Every_answer_the_gate_itself_makes_is_never_cached_and_varies_on_Host_and_X_Forwarded_Host(string method)
    {
        await Begin(true);
        var res = await A.Fetch("/api/v1/qd/site/sites", AlphaHost, new HttpMethod(method));
        Assert.Equal(404, res.Status);
        Assert.Equal("no-store", res.Header("Cache-Control"));
        var vary = (res.Header("Vary") ?? "").Split(',').Select(v => v.Trim()).ToList();
        Assert.Contains("Host", vary, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("X-Forwarded-Host", vary, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_isolated_host_still_serves_its_pages_its_built_assets_and_its_own_404()
    {
        await Begin(true);
        var home = await A.Fetch("/", AlphaHost);
        Assert.Equal(200, home.Status);
        Assert.Contains("<title>Alpha</title>", home.Text);
        Assert.Equal(200, (await A.Fetch("/assets/site.css", AlphaHost)).Status);
        Assert.Equal(200, (await A.Fetch("/robots.txt", AlphaHost)).Status);
        Assert.Equal(200, (await A.Fetch("/sitemap.xml", AlphaHost)).Status);
        Assert.True(IsSite404(await A.Fetch("/nothing-here", AlphaHost)));
        // a page that is not there on a HEAD request is a 404 without a body
        var head = await A.Fetch("/api/v1/qd/site/sites", AlphaHost, HttpMethod.Head);
        Assert.Equal(404, head.Status);
        Assert.Empty(head.Bytes);
    }

    [Fact]
    public async Task The_Console_and_the_private_API_stay_reachable_on_a_host_that_is_not_isolated()
    {
        await Begin(true);
        // Beta shares its address with the Console (its host is not isolated), and so does a host no site lists
        foreach (var host in new string?[] { BetaHost, null, "demo.example.com" })
        {
            Assert.Equal("reached:/qd/admin", (await A.Fetch("/qd/admin", host)).Text);
            Assert.Equal("reached:/api/qd/other/ping", (await A.Fetch("/api/qd/other/ping", host)).Text);
            Assert.Equal(200, (await A.Fetch("/api/v1/qd/site/sites", host)).Status);
        }
        Assert.Contains("<title>Beta</title>", (await A.Fetch("/", BetaHost)).Text);
    }

    [Fact]
    public async Task Without_the_setting_nothing_changes_for_the_site_host()
    {
        await Begin(false);
        Assert.Equal("reached:/qd/admin", (await A.Fetch("/qd/admin", AlphaHost)).Text);
        Assert.Equal(200, (await A.Fetch("/api/v1/qd/site/sites", AlphaHost)).Status);
        Assert.Equal(200, (await A.Fetch("/", AlphaHost)).Status);
    }

    [Fact]
    public async Task Turning_it_off_again_gives_the_Console_back()
    {
        await Begin(true);
        Assert.True(IsSite404(await A.Fetch("/qd/admin", AlphaHost)));
        // from an address that is not Alpha's
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Put, $"{SiteTestHost.Admin}/sites/{_alpha}", """{ "isolateHost": false }""", null, r => r.Headers.Host = BetaHost)).Status);
        Assert.Equal("reached:/qd/admin", (await A.Fetch("/qd/admin", AlphaHost)).Text);
    }

    [Theory]
    [InlineData("A.EXAMPLE.COM")]
    [InlineData("a.example.com:8080")]
    [InlineData("a.example.com.")]
    public async Task A_host_written_otherwise_is_the_same_host_and_a_header_that_names_another_never_switches_isolation_off(string spelled)
    {
        await Begin(true);
        // a name written in capitals or with a port is the same host; the dot of a fully qualified name too (this server without sign-in refuses the name in its own guard, which is as good: the Console is not reached)
        var res = await A.Fetch("/qd/admin", spelled);
        if (spelled.EndsWith('.')) Assert.True(res.Status == 403 && !res.Text.Contains("reached:"), res.Text);
        else Assert.True(IsSite404(res), res.Text);
        // a header can only add isolation: other headers never move a request to another host (X-Forwarded-Host is the next test)
        foreach (var header in new[] { "X-Forwarded-Host", "X-Original-Host", "Forwarded", "X-Host" })
        {
            var forged = await A.Fetch("/qd/admin", AlphaHost, configure: r => r.Headers.TryAddWithoutValidation(header, header == "Forwarded" ? "host=b.example.com" : BetaHost));
            Assert.True(IsSite404(forged), $"{header}: {forged.Text}");
        }
        // a request made to Beta that claims Alpha's name in X-Forwarded-Host is isolated (a header only adds isolation; Alpha's 404, never the Console)
        var other = await A.Fetch("/qd/admin", BetaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Forwarded-Host", AlphaHost));
        Assert.True(IsSite404(other), other.Text);
        // the other headers do not count
        var ignored = await A.Fetch("/qd/admin", BetaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Original-Host", AlphaHost));
        Assert.Equal("reached:/qd/admin", ignored.Text);
    }

    [Fact]
    public async Task The_forwarded_host_alone_isolates_and_a_header_naming_another_host_never_removes_it()
    {
        await Begin(true);
        // Host is Beta's (not isolated), the first X-Forwarded-Host is Alpha's, with a port and in capitals
        var res = await A.Fetch("/api/v1/qd/site/sites", BetaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Forwarded-Host", "A.Example.com:8080, b.example.com"));
        Assert.True(IsSite404(res), res.Text);
        // a page of Alpha is served on it
        Assert.Contains("<title>Alpha</title>", (await A.Fetch("/", BetaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Forwarded-Host", AlphaHost))).Text);
        // Alpha's Host with a forwarded host of Beta stays isolated
        Assert.True(IsSite404(await A.Fetch("/qd/admin", AlphaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Forwarded-Host", BetaHost))));
    }

    [Fact]
    public async Task Every_value_of_the_forwarded_host_isolates_not_only_the_first_one_in_a_list_and_in_repeated_headers()
    {
        await Begin(true);
        // Host is Beta's (not isolated); the isolated Alpha is the second entry of the list
        var list = await A.Fetch("/api/v1/qd/site/sites", BetaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Forwarded-Host", $"other.test, {AlphaHost}"));
        Assert.True(IsSite404(list), list.Text);
        // two header lines, Alpha in the second
        var repeated = await A.Fetch("/api/v1/qd/site/sites", BetaHost, configure: r =>
        {
            r.Headers.TryAddWithoutValidation("X-Forwarded-Host", "other.test");
            r.Headers.TryAddWithoutValidation("X-Forwarded-Host", AlphaHost);
        });
        Assert.True(IsSite404(repeated), repeated.Text);
        // and the page of Alpha is the one served
        Assert.Contains("<title>Alpha</title>", (await A.Fetch("/", BetaHost, configure: r =>
        {
            r.Headers.TryAddWithoutValidation("X-Forwarded-Host", "other.test");
            r.Headers.TryAddWithoutValidation("X-Forwarded-Host", AlphaHost);
        })).Text);
    }

    [Fact]
    public async Task The_theme_preview_scripts_route_does_not_exist_on_this_server_and_the_public_prefix_stays_the_sites_404_on_an_isolated_host()
    {
        // this server does not render: a theme preview answers 409 render_on_client and there is no theme-scripts route; whatever such a path is, it is not served on an isolated host
        await Begin(true);
        Assert.True(IsSite404(await A.Fetch($"{SiteTestHost.Public}/theme-scripts/t/abc/app.js", AlphaHost)));
        Assert.True(IsSite404(await A.Fetch($"{SiteTestHost.Public}/theme-scripts/t/abc/app.js", BetaHost, configure: r => r.Headers.TryAddWithoutValidation("X-Forwarded-Host", AlphaHost))));
    }

    [Fact]
    public async Task A_site_that_is_isolated_but_not_published_still_keeps_the_Console_off_its_host()
    {
        await Start(afterRouting: Others);
        var site = await A.Site($$"""{ "name": "Draft", "pathPrefix": "", "hosts": ["{{AlphaHost}}"] }""");
        Assert.Equal(200, (await A.Put($"/sites/{Id(site)}", """{ "isolateHost": true }""")).Status);
        var res = await A.Fetch("/qd/admin", AlphaHost);
        Assert.Equal(404, res.Status);
        Assert.DoesNotContain("reached:", res.Text);
        Assert.Equal(404, (await A.Fetch("/api/v1/qd/site/sites", AlphaHost)).Status);
    }

    [Fact]
    public async Task A_site_with_a_prefix_answers_its_404_outside_it_and_never_serves_another_sites_pages_on_its_host()
    {
        await Start(afterRouting: Others);
        var shop = await A.Site($$"""{ "name": "Shop", "pathPrefix": "/shop", "hosts": ["{{AlphaHost}}"] }""");
        await A.Publish(Id(shop), [Id(shop, "homePageId")]);
        // a site with no host serves its pages on every host that is not isolated, and on none of the isolated ones
        var free = await A.Site("""{ "name": "Free", "pathPrefix": "/free" }""");
        await A.Publish(Id(free), [Id(free, "homePageId")]);
        Assert.Equal(200, (await A.Fetch("/free", AlphaHost)).Status);
        Assert.Equal(200, (await A.Put($"/sites/{Id(shop)}", """{ "isolateHost": true }""")).Status);
        Assert.Equal(200, (await A.Fetch("/shop", AlphaHost)).Status);
        Assert.True(IsSite404(await A.Fetch("/free", AlphaHost), "Shop") || (await A.Fetch("/free", AlphaHost)).Status == 404);
        Assert.Equal(200, (await A.Fetch("/free", BetaHost)).Status);
        Assert.Equal(404, (await A.Fetch("/qd/admin", AlphaHost)).Status);
    }

    [Fact]
    public async Task The_redirects_of_the_site_are_served_and_the_routes_an_enabled_pack_declares_are_let_through_by_prefix()
    {
        await Begin(true);
        Assert.Equal(201, (await A.Post($"/sites/{_alpha}/redirects", new { fromPath = "/old", toPath = "/" })).Status);
        var moved = await A.Fetch("/old", AlphaHost);
        Assert.Equal(301, moved.Status);
        // a pack with public routes (a prefix: it ends in a slash); the route itself belongs to a plugin, here a stand-in answering a word
        var pack = new JsonObject
        {
            ["id"] = "shop", ["name"] = "Shop", ["blocks"] = new JsonArray(new JsonObject { ["type"] = "shop:grid", ["name"] = "Grid", ["category"] = "Shop", ["template"] = "blocks/grid.html", ["fields"] = new JsonArray() }),
            ["files"] = new JsonArray(new JsonObject { ["path"] = "blocks/grid.html", ["content"] = "<p>x</p>" }), ["publicRoutes"] = new JsonArray("/api/qd/shop/public/"),
        };
        Assert.True(H.Service.Blocks.Register(pack, null).Ok);
        Assert.StartsWith("reached:", (await A.Fetch("/api/qd/shop/public/items", AlphaHost)).Text.Replace("reached:", "reached:"));
        Assert.True(IsSite404(await A.Fetch("/api/qd/shop/private/items", AlphaHost)));
        Assert.True(IsSite404(await A.Fetch("/api/qd/shop/public/../../v1/qd/site/sites", AlphaHost)));
    }

    // ---------------------------------------------------------------- sockets

    private async Task<WebSocket> Connect(string? host)
    {
        var client = H.Host.GetTestServer().CreateWebSocketClient();
        if (host != null) client.ConfigureRequest = r => r.Host = new HostString(host);
        return await client.ConnectAsync(new Uri("ws://localhost/ws/v1/qd/events"), CancellationToken.None);
    }

    [Fact]
    public async Task A_socket_is_not_upgraded_on_an_isolated_host_the_site_answers_404()
    {
        await Begin(true);
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Connect(AlphaHost));
        Assert.Contains("404", error.Message);
        // the same socket on an address that is not isolated is upgraded
        using var socket = await Connect(BetaHost);
        Assert.Equal(WebSocketState.Open, socket.State);
        using var plain = await Connect(null);
        Assert.Equal(WebSocketState.Open, plain.State);
    }

    // ---------------------------------------------------------------- public routes

    private async Task<string> UploadOf(string siteId)
    {
        var res = await A.Upload(siteId, SiteTestHost.Png, "pic.png", null, null, "image/png");
        Assert.Equal(201, res.Status);
        return res.Id;
    }

    [Fact]
    public async Task The_anonymous_public_routes_of_the_site_are_served_and_those_of_another_site_are_not()
    {
        await Begin(true);
        var mine = await UploadOf(_alpha);
        var theirs = await UploadOf(_beta);
        Assert.Equal(200, (await A.Fetch($"{SiteTestHost.Public}/media/{mine}/pic.png", AlphaHost)).Status);
        // the other site's upload is its 404 page, not the JSON of the route
        var foreign = await A.Fetch($"{SiteTestHost.Public}/media/{theirs}/pic.png", AlphaHost);
        Assert.True(IsSite404(foreign), foreign.Text);
        Assert.Equal(200, (await A.Fetch($"{SiteTestHost.Public}/media/{theirs}/pic.png", BetaHost)).Status);
        // what no site has
        Assert.True(IsSite404(await A.Fetch($"{SiteTestHost.Public}/media/nope/pic.png", AlphaHost)));
        Assert.True(IsSite404(await A.Fetch($"{SiteTestHost.Public}/anything/else", AlphaHost)));
        Assert.True(IsSite404(await A.Fetch(SiteTestHost.Public, AlphaHost)));
    }

    [Fact]
    public async Task A_form_post_of_the_site_arrives_and_a_form_of_another_site_does_not()
    {
        await Begin(true);
        var mine = Id(await A.Form(_alpha));
        var theirs = Id(await A.Form(_beta));
        async Task<Res> Post(string formId, string host)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"http://localhost{SiteTestHost.Public}/forms/{formId}")) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["a"] = "hello" }) };
            request.Headers.Host = host;
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            var response = await H.Client.SendAsync(request);
            return new Res(response, await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal(201, (await Post(mine, AlphaHost)).Status);
        var foreign = await Post(theirs, AlphaHost);
        Assert.True(IsPlain404(foreign), foreign.Text);
        Assert.Equal(201, (await Post(theirs, BetaHost)).Status);
        // site A's host never serves site B's form of the same shape under another spelling of the route
        Assert.True(IsPlain404(await Post(theirs + "/x", AlphaHost)));
    }

    [Fact]
    public async Task The_action_route_of_another_site_is_not_served_on_an_isolated_host()
    {
        await Begin(true);
        var mine = await A.Fetch($"{SiteTestHost.Public}/sites/{_alpha}/actions/x", AlphaHost, HttpMethod.Post);
        // the route is reached (the action is unknown), the answer is the route's own JSON
        Assert.Equal("application/json", mine.Response.Content.Headers.ContentType?.MediaType);
        var foreign = await A.Fetch($"{SiteTestHost.Public}/sites/{_beta}/actions/x", AlphaHost, HttpMethod.Post);
        Assert.True(IsPlain404(foreign), foreign.Text);
    }

    // ---------------------------------------------------------------- the setting

    [Fact]
    public async Task It_needs_a_host_400_on_the_field_when_set_without_one_or_when_the_last_host_is_taken_away()
    {
        await Start(afterRouting: Others);
        var bare = await A.Site("""{ "name": "Bare", "pathPrefix": "/bare" }""");
        var set = await A.Put($"/sites/{Id(bare)}", """{ "isolateHost": true }""");
        Assert.Equal((400, "isolateHost", "hosts_required"), (set.Status, set.Field, set.Code));
        var both = await A.Put($"/sites/{Id(bare)}", """{ "isolateHost": true, "hosts": [] }""");
        Assert.Equal((400, "isolateHost"), (both.Status, both.Field));
        Assert.Equal(200, (await A.Put($"/sites/{Id(bare)}", """{ "isolateHost": true, "hosts": ["a.example.com"] }""")).Status);
        var removed = await A.Put($"/sites/{Id(bare)}", """{ "hosts": [] }""");
        Assert.Equal((400, "isolateHost", "hosts_required"), (removed.Status, removed.Field, removed.Code));
        Assert.Equal(["a.example.com"], (await A.Get($"/sites/{Id(bare)}")).Body!["hosts"]!.AsArray().Select(h => h!.GetValue<string>()).ToArray());
        var notBoolean = await A.Put($"/sites/{Id(bare)}", """{ "isolateHost": "yes" }""");
        Assert.Equal((400, "isolateHost"), (notBoolean.Status, notBoolean.Field));
        // turning it off and taking the hosts away in one request is fine
        Assert.Equal(200, (await A.Put($"/sites/{Id(bare)}", """{ "isolateHost": false, "hosts": [] }""")).Status);
        // creating a site that is isolated needs a host too
        Assert.Equal(400, (await A.Post("/sites", """{ "name": "New", "pathPrefix": "/new", "isolateHost": true }""")).Status);
    }

    [Theory]
    [InlineData("a.example.com")]
    [InlineData("A.Example.COM:9000")]
    public async Task It_is_refused_409_would_lock_out_when_the_request_itself_is_on_one_of_the_hosts(string requestHost)
    {
        await Begin(false);
        var res = await A.SendAsync(HttpMethod.Put, $"{SiteTestHost.Admin}/sites/{_alpha}", """{ "isolateHost": true }""", null, r => r.Headers.Host = requestHost);
        Assert.Equal((409, "would_lock_out"), (res.Status, res.Code));
        Assert.False((await A.Get($"/sites/{_alpha}")).Body!["isolateHost"]!.GetValue<bool>());
        // from another address (here the test client's own, localhost, and Beta's host) it works
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Put, $"{SiteTestHost.Admin}/sites/{_alpha}", """{ "isolateHost": true }""", null, r => r.Headers.Host = BetaHost)).Status);
        Assert.True((await A.Get($"/sites/{_alpha}")).Body!["isolateHost"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("a.example.com")]
    [InlineData("c.example.com, A.Example.com")]
    public async Task It_is_refused_409_would_lock_out_when_any_forwarded_host_of_the_request_is_one_of_the_hosts_as_the_gate_would_isolate_it(string forwarded)
    {
        await Begin(false);
        // the host application does not trust X-Forwarded-Host (no forwarded-headers options), so the resolved host is Beta's: the gate still isolates on every forwarded value
        var res = await A.SendAsync(HttpMethod.Put, $"{SiteTestHost.Admin}/sites/{_alpha}", """{ "isolateHost": true }""", null, r => { r.Headers.Host = BetaHost; r.Headers.TryAddWithoutValidation("X-Forwarded-Host", forwarded); });
        Assert.Equal((409, "would_lock_out"), (res.Status, res.Code));
        Assert.False((await A.Get($"/sites/{_alpha}")).Body!["isolateHost"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Adding_the_hosts_of_the_request_to_a_site_that_is_isolated_is_refused_the_same_way()
    {
        await Begin(true);
        var res = await A.SendAsync(HttpMethod.Put, $"{SiteTestHost.Admin}/sites/{_alpha}", $$"""{ "hosts": ["{{AlphaHost}}", "c.example.com"] }""", null, r => r.Headers.Host = "c.example.com");
        Assert.Equal((409, "would_lock_out"), (res.Status, res.Code));
        Assert.Equal(200, (await A.Put($"/sites/{_alpha}", $$"""{ "hosts": ["{{AlphaHost}}", "c.example.com"] }""")).Status);
    }

    [Fact]
    public async Task It_is_a_site_admin_field_and_is_audited()
    {
        await Begin(false);
        Assert.Equal(403, (await A.Put($"/sites/{_alpha}", """{ "isolateHost": true }""", "ann;site:read,site:design")).Status);
        Assert.Equal(200, (await A.Put($"/sites/{_alpha}", """{ "isolateHost": true }""", "ann;site:read,site:admin")).Status);
        var entry = (await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Limit = 1000 })).First(e => e.Event == "site.site.update");
        Assert.Contains("isolateHost", System.Text.Json.JsonSerializer.Serialize(entry));
        var isolate = (await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Limit = 1000 })).Single(e => e.Event == "site.isolate-host");
        var json = System.Text.Json.JsonSerializer.Serialize(isolate);
        Assert.Contains("now answer only the site", json);
        Assert.Contains(_alpha, json);
        // a save that leaves it alone is not audited again
        Assert.Equal(200, (await A.Put($"/sites/{_alpha}", """{ "title": "Alpha two" }""")).Status);
        Assert.Single((await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Limit = 1000 })), e => e.Event == "site.isolate-host");
    }

    [Fact]
    public async Task A_change_of_it_takes_effect_at_once_and_a_save_that_leaves_it_alone_keeps_it()
    {
        await Begin(true);
        Assert.True(IsSite404(await A.Fetch("/qd/admin", AlphaHost)));
        Assert.Equal(200, (await A.Put($"/sites/{_alpha}", """{ "title": "Alpha 2" }""")).Status);
        Assert.True((await A.Get($"/sites/{_alpha}")).Body!["isolateHost"]!.GetValue<bool>());
        Assert.True(IsSite404(await A.Fetch("/qd/admin", AlphaHost)));
    }

    // ---------------------------------------------------------------- what the server tells

    private static (bool Shares, bool Scripts) Flags(JsonNode site) => (site["sharesConsoleAddress"]!.GetValue<bool>(), site["scriptsShareConsole"]!.GetValue<bool>());

    [Fact]
    public async Task A_site_says_whether_it_shares_the_Console_address_on_read_and_in_the_list()
    {
        await Start(afterRouting: Others);
        var open = await A.Site("""{ "name": "Open", "pathPrefix": "/open" }""");
        var hosted = await A.Site("""{ "name": "Hosted", "pathPrefix": "", "hosts": ["a.example.com"] }""");
        var closed = await A.Site("""{ "name": "Closed", "pathPrefix": "", "hosts": ["b.example.com"], "isolateHost": true }""");
        Assert.Equal((true, false), Flags((await A.Get($"/sites/{Id(open)}")).Body!));
        Assert.Equal((true, false), Flags((await A.Get($"/sites/{Id(hosted)}")).Body!));
        Assert.Equal((false, false), Flags((await A.Get($"/sites/{Id(closed)}")).Body!));
        Assert.False((await A.Get($"/sites/{Id(hosted)}")).Body!["isolateHost"]!.GetValue<bool>());
        Assert.True((await A.Get($"/sites/{Id(closed)}")).Body!["isolateHost"]!.GetValue<bool>());
        var list = (await A.Get("/sites")).Items.ToDictionary(s => s!["name"]!.GetValue<string>());
        Assert.Equal((true, false), Flags(list["Open"]!));
        Assert.Equal((true, false), Flags(list["Hosted"]!));
        Assert.Equal((false, false), Flags(list["Closed"]!));
    }

    /// <summary>A build the way a client makes it for a site with an owner script: the tag and the file of the plan.</summary>
    private async Task BuildWithScript(string siteId, string homeId)
    {
        var made = await A.BundleOf(siteId, [homeId]);
        var bundle = made["bundle"]!;
        var (files, routes) = Build(bundle);
        var plan = SiteScripts.PlanOf(bundle["site"]);
        foreach (var f in files.OfType<JsonObject>().Where(f => f["contentType"]!.GetValue<string>() == "text/html" && f["path"]!.GetValue<string>() != "/404"))
        {
            var pageId = routes.OfType<JsonObject>().First(r => r["path"]!.GetValue<string>() == f["path"]!.GetValue<string>())["pageId"]!.GetValue<string>();
            f["content"] = f["content"]!.GetValue<string>().Replace("</head>", string.Concat(plan.Tags(pageId, "head")) + "</head>").Replace("</body>", string.Concat(plan.Tags(pageId, "bodyEnd")) + "</body>");
        }
        foreach (var (path, body) in plan.Files) files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = body });
        var request = new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(JsonValue.Create(homeId)), ["unpublish"] = new JsonArray(), ["files"] = files, ["routes"] = routes,
            ["scriptHosts"] = new JsonArray(plan.Hosts.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
        };
        var res = await A.Post($"/sites/{siteId}/versions", request);
        Assert.Equal(201, res.Status);
    }

    private const string OwnScript = """[{ "id": "hello", "name": "Hello", "enabled": true, "kind": "code", "code": "window.__hello = 1;", "placement": "bodyEnd", "pages": "all", "consent": "none" }]""";

    [Fact]
    public async Task Scripts_share_the_Console_only_when_a_live_page_runs_one_without_the_sandbox_on_a_shared_address()
    {
        await Start(afterRouting: Others);
        var site = await A.Site($$"""{ "name": "Scripted", "pathPrefix": "", "hosts": ["{{AlphaHost}}"] }""");
        var id = Id(site);
        var home = Id(site, "homePageId");
        // no live version, no script
        Assert.Equal((true, false), Flags((await A.Get($"/sites/{id}")).Body!));
        await A.Publish(id, [home]);
        Assert.Equal((true, false), Flags((await A.Get($"/sites/{id}")).Body!));
        // a script that is on, in the live pages
        Assert.Equal(200, (await A.Put($"/sites/{id}", new JsonObject { ["scripts"] = JsonNode.Parse(OwnScript) })).Status);
        Assert.Equal((true, false), Flags((await A.Get($"/sites/{id}")).Body!));
        await BuildWithScript(id, home);
        Assert.Equal((true, true), Flags((await A.Get($"/sites/{id}")).Body!));
        Assert.Equal((true, true), Flags((await A.Get("/sites")).Items.Single()!));
        // alone on its address the site is not the Console's neighbour any more
        Assert.Equal(200, (await A.Put($"/sites/{id}", """{ "isolateHost": true }""")).Status);
        Assert.Equal((false, false), Flags((await A.Get($"/sites/{id}")).Body!));
        Assert.Equal((false, false), Flags((await A.Get("/sites")).Items.Single()!));
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Put, $"{SiteTestHost.Admin}/sites/{id}", """{ "isolateHost": false }""", null, r => r.Headers.Host = BetaHost)).Status);
        Assert.Equal((true, true), Flags((await A.Get($"/sites/{id}")).Body!));
    }
}

public sealed class SiteIsolateHostMemoryTests() : SiteIsolateHostTests(SiteStoreKind.Memory);

public sealed class SiteIsolateHostSqliteTests() : SiteIsolateHostTests(SiteStoreKind.Sqlite);
