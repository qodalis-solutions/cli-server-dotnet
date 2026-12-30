using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The site plugin on a test server: the admin API, the public routes and the served site, over HTTP.</summary>
public sealed class SiteTestHost : IAsyncDisposable
{
    public const string Admin = "/api/v1/qd/site";
    public const string Public = "/api/qd/site/public";

    /// <summary>A 1x1 transparent PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    public const string Csp = SiteServing.Csp;

    private SiteTestHost(IHost host)
    {
        Host = host;
        Client = host.GetTestClient();
    }

    public IHost Host { get; }
    public HttpClient Client { get; }
    public SiteService Service => Host.Services.GetRequiredService<SiteService>();

    public static async Task<SiteTestHost> StartAsync(Action<SiteOptions>? options = null, Action<QdBuilder>? qd = null)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddControllers().AddQd(c =>
                {
                    c.ConfigureNotifications(n => n.Persist = false);
                    c.AddAudit();
                    c.ServerOptions.AllowedHosts.Add("demo.example.com");
                    qd?.Invoke(c);
                    c.AddSite(options);
                });
            });
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user) && user.ToString() is { Length: > 0 } text)
                    {
                        var parts = text.Split(';');
                        var permissions = parts.Length > 1 ? parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
                        context.SetQdPrincipal(new QdPrincipal(parts[0], parts[0], permissions));
                    }
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        return new SiteTestHost(host);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body)> JsonAsync(HttpMethod method, string path, object? body = null, string? user = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user != null) request.Headers.Add("X-Test-User", user);
        if (body != null) request.Content = new StringContent(body as string ?? System.Text.Json.JsonSerializer.Serialize(body, System.Text.Json.JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 || response.Content.Headers.ContentType?.MediaType != "application/json" ? null : JsonNode.Parse(text));
    }

    public Task<(HttpStatusCode Status, JsonNode? Body)> GetAsync(string path, string? user = null) => JsonAsync(HttpMethod.Get, path, null, user);
    public Task<(HttpStatusCode Status, JsonNode? Body)> PostAsync(string path, object? body = null, string? user = null) => JsonAsync(HttpMethod.Post, path, body ?? new { }, user);

    /// <summary>A GET of an absolute URI (so a path such as <c>//evil.com/</c> is not read as a host) with an optional Host header.</summary>
    public Task<HttpResponseMessage> RawGetAsync(string pathAndQuery, string? host = null, HttpMethod? method = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri("http://localhost" + pathAndQuery));
        if (host != null) request.Headers.Host = host;
        configure?.Invoke(request);
        return Client.SendAsync(request);
    }

    public async Task<JsonNode> CreateSiteAsync(string name, string prefix, string[]? hosts = null)
    {
        var (status, site) = await PostAsync($"{Admin}/sites", new { name, pathPrefix = prefix, hosts = hosts ?? [] });
        Assert.Equal(HttpStatusCode.Created, status);
        return site!;
    }

    public async Task<JsonNode> CreatePageAsync(string siteId, string title, string? slug = null)
    {
        var (status, page) = await PostAsync($"{Admin}/sites/{siteId}/pages", new { title, slug });
        Assert.Equal(HttpStatusCode.Created, status);
        return page!;
    }

    /// <summary>Publishes pages the way a client does: the bundle, a hand-made build of it, then <c>POST /versions</c> (201).</summary>
    public async Task<JsonNode> PublishAsync(string siteId, IEnumerable<string> pageIds, Func<string, string>? html = null, IEnumerable<object>? extraFiles = null)
    {
        var ids = pageIds.ToArray();
        var (bundleStatus, made) = await PostAsync($"{Admin}/sites/{siteId}/bundle", new { publish = ids });
        Assert.Equal(HttpStatusCode.OK, bundleStatus);
        var files = new List<object>();
        var routes = new List<object>();
        foreach (var page in made!["bundle"]!["pages"]!.AsArray())
        {
            var path = page!["path"]!.GetValue<string>();
            files.Add(new { path, contentType = "text/html", content = (html ?? (p => $"<!doctype html><html><head><title>{p}</title></head><body><h1>{p}</h1></body></html>"))(path) });
            routes.Add(new { pageId = page["id"]!.GetValue<string>(), path });
        }
        files.Add(new { path = "/404", contentType = "text/html", content = "<!doctype html><html><body>Page not found</body></html>", status = 404 });
        files.Add(new { path = "/assets/site.css", contentType = "text/css", content = "body{margin:0}" });
        if (extraFiles != null) files.AddRange(extraFiles);
        var (status, version) = await PostAsync($"{Admin}/sites/{siteId}/versions", new { stamp = made["stamp"]!.GetValue<string>(), publish = ids, files, routes });
        Assert.Equal(HttpStatusCode.Created, status);
        return version!;
    }
}

public sealed class SiteHttpSmokeTests
{
    private static string Id(JsonNode node, string name = "id") => node[name]!.GetValue<string>();

    private static MultipartFormDataContent Upload(byte[] bytes, string fileName, string? alt = "A pixel")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        if (alt != null) content.Add(new StringContent(alt), "alt");
        return content;
    }

    [Fact]
    public async Task A_published_site_is_served_at_its_prefix_with_the_headers_of_the_spec()
    {
        await using var h = await SiteTestHost.StartAsync();
        var site = await h.CreateSiteAsync("Demo", "/demo");
        var about = await h.CreatePageAsync(Id(site), "About", "about");
        await h.PublishAsync(Id(site), [Id(site, "homePageId"), Id(about)]);

        var home = await h.RawGetAsync("/demo");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal("text/html; charset=utf-8", home.Content.Headers.ContentType!.ToString());
        Assert.Equal(SiteTestHost.Csp, string.Join("", home.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", home.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("strict-origin-when-cross-origin", home.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("public, max-age=60", home.Headers.CacheControl!.ToString());
        Assert.Contains("<h1>/</h1>", await home.Content.ReadAsStringAsync());
        Assert.Contains("<h1>/about</h1>", await (await h.RawGetAsync("/demo/about")).Content.ReadAsStringAsync());

        // 304 on the ETag, a body on another one
        var etag = home.Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.NotModified, (await h.RawGetAsync("/demo", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.RawGetAsync("/demo", configure: r => r.Headers.TryAddWithoutValidation("If-None-Match", "\"other\""))).StatusCode);

        // the stylesheet is immutable, HEAD has no body
        var css = await h.RawGetAsync("/demo/assets/site.css");
        Assert.Equal("text/css; charset=utf-8", css.Content.Headers.ContentType!.ToString());
        Assert.Equal("public, max-age=31536000, immutable", css.Headers.CacheControl!.ToString());
        var head = await h.RawGetAsync("/demo/about", method: HttpMethod.Head);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal("", await head.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unknown_paths_trailing_slashes_and_redirects()
    {
        await using var h = await SiteTestHost.StartAsync();
        var site = await h.CreateSiteAsync("Demo", "/demo");
        await h.PublishAsync(Id(site), [Id(site, "homePageId")]);

        var missing = await h.RawGetAsync("/demo/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Page not found", await missing.Content.ReadAsStringAsync());
        Assert.Equal(SiteTestHost.Csp, string.Join("", missing.Headers.GetValues("Content-Security-Policy")));

        var slash = await h.RawGetAsync("/demo/about/?x=1");
        Assert.Equal(HttpStatusCode.MovedPermanently, slash.StatusCode);
        Assert.Equal("/demo/about?x=1", slash.Headers.Location!.OriginalString);
        Assert.Equal("/demo", (await h.RawGetAsync("/demo/")).Headers.Location!.OriginalString);

        var (status, _) = await h.PostAsync($"{SiteTestHost.Admin}/sites/{Id(site)}/redirects", new { fromPath = "/old", toPath = "/" });
        Assert.Equal(HttpStatusCode.Created, status);
        var moved = await h.RawGetAsync("/demo/old");
        Assert.Equal(HttpStatusCode.MovedPermanently, moved.StatusCode);
        Assert.Equal("/demo/", moved.Headers.Location!.OriginalString);
        await h.PostAsync($"{SiteTestHost.Admin}/sites/{Id(site)}/redirects", new { fromPath = "/ext", toPath = "https://example.com/x" });
        Assert.Equal("https://example.com/x", (await h.RawGetAsync("/demo/ext")).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_path_that_could_mean_another_host_is_never_redirected()
    {
        await using var h = await SiteTestHost.StartAsync();
        var plain = await h.CreateSiteAsync("Plain", "");
        await h.PublishAsync(Id(plain), [Id(plain, "homePageId")]);
        foreach (var path in new[] { "//evil.com/", "/\\evil.com/", "///evil.com//", "/%5Cevil.com/", "/%2F%2Fevil.com/", "/a%5Cb/", "/%01x/", "//evil.com", "/%ZZ/" })
        {
            var response = await h.RawGetAsync(path);
            Assert.False(response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther, path);
            Assert.Null(response.Headers.Location);
        }
        // the normal case on a site with no prefix: the home page, and the request goes on for an unknown path
        Assert.Equal(HttpStatusCode.OK, (await h.RawGetAsync("/")).StatusCode);
        Assert.False((await h.RawGetAsync("/nothing-here")).Headers.Contains("Content-Security-Policy"));

        // a hosted site answers its own 404 (with the CSP) instead of passing the request on
        var hosted = await h.CreateSiteAsync("Hosted", "/h", ["demo.example.com"]);
        await h.PublishAsync(Id(hosted), [Id(hosted, "homePageId")]);
        foreach (var path in new[] { "/h/%5Cevil.com/", "/h/a%5Cb/" })
        {
            var response = await h.RawGetAsync(path, "demo.example.com");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.True(response.Headers.Contains("Content-Security-Policy"), path);
        }
        Assert.Equal("/h/x", (await h.RawGetAsync("/h/x/", "demo.example.com")).Headers.Location!.OriginalString);
        // a host the server does not answer is refused before any site
        Assert.Equal(HttpStatusCode.Forbidden, (await h.RawGetAsync("/h", "unknown.example.org")).StatusCode);
    }

    [Fact]
    public async Task The_paths_of_the_server_and_other_methods_go_on_to_the_host()
    {
        await using var h = await SiteTestHost.StartAsync();
        var plain = await h.CreateSiteAsync("Plain", "");
        await h.PublishAsync(Id(plain), [Id(plain, "homePageId")]);
        foreach (var path in new[] { "/api/qd/unknown", "/qd/unknown", "/ws/unknown" })
            Assert.False((await h.RawGetAsync(path)).Headers.Contains("Content-Security-Policy"), path);
        var post = await h.Client.PostAsync("/", new StringContent(""));
        Assert.False(post.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task Errors_are_json_with_code_and_field()
    {
        await using var h = await SiteTestHost.StartAsync();
        var (status, body) = await h.GetAsync($"{SiteTestHost.Admin}/sites/x");
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), (status, body!["code"]!.GetValue<string>()));
        var (invalid, invalidBody) = await h.JsonAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites", "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, invalid);
        Assert.Equal("the body is not valid JSON", invalidBody!["error"]!.GetValue<string>());
        Assert.Equal("invalid", invalidBody["code"]!.GetValue<string>());
        var (noName, noNameBody) = await h.PostAsync($"{SiteTestHost.Admin}/sites", new { pathPrefix = "/x" });
        Assert.Equal((HttpStatusCode.BadRequest, "name"), (noName, noNameBody!["field"]!.GetValue<string>()));
        var (unknown, unknownBody) = await h.GetAsync($"{SiteTestHost.Admin}/nothing/here");
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), (unknown, unknownBody!["code"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync($"{SiteTestHost.Admin}/sites?size=101")).Status);
        // an ordinary body is at most 2 MB
        var (big, bigBody) = await h.JsonAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites", "{\"name\":\"" + new string('x', 3 * 1024 * 1024) + "\"}");
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "too_large"), (big, bigBody!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_form_post_goes_back_to_the_page_or_answers_json()
    {
        await using var h = await SiteTestHost.StartAsync();
        var site = await h.CreateSiteAsync("Demo", "/demo");
        var contact = await h.CreatePageAsync(Id(site), "Contact", "contact");
        var (formStatus, form) = await h.PostAsync($"{SiteTestHost.Admin}/sites/{Id(site)}/forms", new { name = "F", fields = new[] { new { name = "email", label = "Email", type = "email", required = true } } });
        Assert.Equal(HttpStatusCode.Created, formStatus);
        await h.PublishAsync(Id(site), [Id(site, "homePageId"), Id(contact)]);

        async Task<HttpResponseMessage> Post(Dictionary<string, string> fields, string? accept = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{Id(form!)}") { Content = new FormUrlEncodedContent(fields) };
            if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
            return await h.Client.SendAsync(request);
        }

        var sent = await Post(new() { ["email"] = "a@b.co", ["_page"] = "/contact", ["_block"] = "form-1" });
        Assert.Equal(HttpStatusCode.SeeOther, sent.StatusCode);
        Assert.Equal("/demo/contact#form-1-sent", sent.Headers.Location!.OriginalString);
        Assert.Equal("no-store", sent.Headers.CacheControl!.ToString());
        var failed = await Post(new() { ["email"] = "nope", ["_page"] = "/contact", ["_block"] = "form-1" });
        Assert.Equal("/demo/contact#form-1-error", failed.Headers.Location!.OriginalString);
        var elsewhere = await Post(new() { ["email"] = "a@b.co", ["_page"] = "//evil.com", ["_block"] = "b1" });
        Assert.Equal("/demo#b1-sent", elsewhere.Headers.Location!.OriginalString);

        var ok = await Post(new() { ["email"] = "a@b.co" }, "application/json");
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.True(JsonNode.Parse(await ok.Content.ReadAsStringAsync())!["ok"]!.GetValue<bool>());
        var invalid = await Post(new() { ["email"] = "nope" }, "application/json");
        var invalidBody = JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!;
        Assert.Equal((HttpStatusCode.BadRequest, "invalid", "email"), (invalid.StatusCode, invalidBody["code"]!.GetValue<string>(), invalidBody["field"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PostAsync($"{SiteTestHost.Public}/forms/01ARZ3NDEKTSV4RRFFQ69G5FAV", new FormUrlEncodedContent(new Dictionary<string, string>()))).StatusCode);
        var (_, submissions) = await h.GetAsync($"{SiteTestHost.Admin}/forms/{Id(form!)}/submissions");
        Assert.Equal(3, submissions!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task An_upload_is_checked_by_its_bytes_and_served_with_the_public_headers()
    {
        await using var h = await SiteTestHost.StartAsync(o => o.MaxUploadMb = 1);
        var site = await h.CreateSiteAsync("Demo", "/demo");
        var url = $"{SiteTestHost.Admin}/sites/{Id(site)}/media";

        var created = await h.Client.PostAsync(url, Upload(SiteTestHost.Png, "x.bin"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var media = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
        Assert.Equal(("image/png", "x.png"), (media["contentType"]!.GetValue<string>(), media["fileName"]!.GetValue<string>()));

        var file = await h.Client.GetAsync(media["url"]!.GetValue<string>());
        Assert.Equal(SiteTestHost.Png, await file.Content.ReadAsByteArrayAsync());
        Assert.Equal("public, max-age=31536000, immutable", file.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", file.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("default-src 'none'; sandbox", file.Headers.GetValues("Content-Security-Policy").Single());
        var etag = file.Headers.ETag!.ToString();
        var again = new HttpRequestMessage(HttpMethod.Get, media["url"]!.GetValue<string>());
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await h.Client.SendAsync(again)).StatusCode);

        var svg = await h.Client.PostAsync(url, Upload(Encoding.UTF8.GetBytes("<svg/>"), "a.svg", "x"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, svg.StatusCode);
        Assert.Equal("unsupported_type", JsonNode.Parse(await svg.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        var noAlt = await h.Client.PostAsync(url, Upload(SiteTestHost.Png, "a.png", null));
        Assert.Equal("alt", JsonNode.Parse(await noAlt.Content.ReadAsStringAsync())!["field"]!.GetValue<string>());
        var bigBytes = SiteTestHost.Png.Concat(new byte[1024 * 1024 + 10]).ToArray();
        var big = await h.Client.PostAsync(url, Upload(bigBytes, "big.png"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        var bigBody = JsonNode.Parse(await big.Content.ReadAsStringAsync())!;
        Assert.Equal(("too_large", "file"), (bigBody["code"]!.GetValue<string>(), bigBody["field"]!.GetValue<string>()));
        var noFile = await h.Client.PostAsync(url, new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal("file", JsonNode.Parse(await noFile.Content.ReadAsStringAsync())!["field"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_build_of_several_megabytes_is_accepted_and_one_over_the_limit_is_refused()
    {
        await using var h = await SiteTestHost.StartAsync();
        var site = await h.CreateSiteAsync("Demo", "/demo");
        // a 5 MB stylesheet: far over the 1-2 MB of an ordinary body
        var version = await h.PublishAsync(Id(site), [Id(site, "homePageId")], extraFiles: [new { path = "/assets/big.css", contentType = "text/css", content = "a{}" + new string(' ', 5 * 1024 * 1024) }]);
        Assert.Equal(1, version["number"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.OK, (await h.RawGetAsync("/demo/assets/big.css")).StatusCode);

        var (status, body) = await h.JsonAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{Id(site)}/versions", "{\"stamp\":\"" + new string('x', 30 * 1024 * 1024) + "\"}");
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "too_large"), (status, body!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Rollback_changes_what_is_served()
    {
        await using var h = await SiteTestHost.StartAsync();
        var site = await h.CreateSiteAsync("Demo", "/demo");
        var first = await h.PublishAsync(Id(site), [Id(site, "homePageId")], p => "<!doctype html><html><body>one</body></html>");
        await h.PublishAsync(Id(site), [Id(site, "homePageId")], p => "<!doctype html><html><body>two</body></html>");
        Assert.Contains("two", await (await h.RawGetAsync("/demo")).Content.ReadAsStringAsync());
        var (status, _) = await h.PostAsync($"{SiteTestHost.Admin}/versions/{Id(first)}/activate");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("one", await (await h.RawGetAsync("/demo")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_service_checks_the_permission_of_each_action_and_nothing_is_read_for_a_reader_who_cannot_publish()
    {
        await using var h = await SiteTestHost.StartAsync();
        var reader = "reader;site:read";
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{SiteTestHost.Admin}/sites", reader)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync($"{SiteTestHost.Admin}/sites", new { name = "X" }, reader)).Status);
        var site = await h.CreateSiteAsync("Demo", "/demo");
        // a body far over the limit is not read for a caller without site:publish: 403, never 413
        var (status, _) = await h.JsonAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{Id(site)}/versions", "{\"stamp\":\"" + new string('x', 28 * 1024 * 1024) + "\"}", reader);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        var upload = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{Id(site)}/media") { Content = Upload(SiteTestHost.Png, "a.png") };
        upload.Headers.Add("X-Test-User", reader);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(upload)).StatusCode);
    }

    [Fact]
    public async Task The_admin_api_needs_sign_in_and_site_read_on_a_protected_server_while_the_public_routes_and_the_site_do_not()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = true, configureQd: qd => qd.AddSite());
        var root = await h.RootTokenAsync();
        var created = await h.PostAsync($"{SiteTestHost.Admin}/sites", root, new { name = "Demo", pathPrefix = "/demo" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var site = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;

        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetAsync($"{SiteTestHost.Admin}/sites")).StatusCode);
        var none = await h.UserWithPermissionsAsync(root, "nobody", "jobs:read");
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{SiteTestHost.Admin}/sites", none)).StatusCode);
        var reader = await h.UserWithPermissionsAsync(root, "reader", "site:read");
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{SiteTestHost.Admin}/sites", reader)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync($"{SiteTestHost.Admin}/sites", reader, new { name = "X" })).StatusCode);
        // the build upload: site:publish first, the body is not read for a reader
        var big = await h.SendAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{Id(site)}/versions", reader, "{\"stamp\":\"" + new string('x', 28 * 1024 * 1024) + "\"}");
        Assert.Equal(HttpStatusCode.Forbidden, big.StatusCode);

        // anonymous: the public routes answer (404 for an unknown form, never 401), a site that was never published is not served
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Post, $"{SiteTestHost.Public}/forms/01ARZ3NDEKTSV4RRFFQ69G5FAV", null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{SiteTestHost.Public}/media/01ARZ3NDEKTSV4RRFFQ69G5FAV/x.png")).StatusCode);
    }
}
