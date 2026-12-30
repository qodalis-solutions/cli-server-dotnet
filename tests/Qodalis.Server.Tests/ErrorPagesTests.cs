using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.ErrorPages;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// The server's own pages (404, 403, 500, 503): negotiation, headers, languages, the escaped tokens, customized pages and the refusals on save, builder defaults, the
/// Maintenance switch, and a 500 that shows no detail. The cases of the Node server's <c>error-pages.test.ts</c>.
/// </summary>
public sealed class ErrorPagesTests : IAsyncLifetime
{
    private const string V1 = "/api/v1/qd";
    private const string PageCsp = "default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:; base-uri 'none'; form-action 'none'";
    private const string Html = "text/html,application/xhtml+xml";
    private readonly List<IHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var h in _hosts) { await h.StopAsync(); h.Dispose(); }
    }

    private sealed record Setup(HttpClient Client, HttpClient Anonymous, IHost Host)
    {
        public Task<HttpResponseMessage> Save(string changesJson) => Client.SendAsync(ConfigApi.Patch("console/errorPages", "{\"changes\":" + changesJson + "}"));
        public Task<HttpResponseMessage> Get(string path, string? accept = null, string? language = null, HttpMethod? method = null) =>
            Anonymous.SendAsync(Req(method ?? HttpMethod.Get, path, accept, language));
        public async Task<string> Text(string path, string? accept = Html, string? language = null) => await (await Get(path, accept, language)).Content.ReadAsStringAsync();
    }

    private static HttpRequestMessage Req(HttpMethod method, string path, string? accept, string? language = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (language != null) request.Headers.TryAddWithoutValidation("Accept-Language", language);
        return request;
    }

    private async Task<Setup> StartAsync(Action<Plugin.Admin.Services.AdminConfig>? configure = null, string? appName = "Demo Server")
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                TestMarker.Declare(qd);
                if (appName != null) qd.SetAppInfo(appName, "1.0.0");
                qd.AddAdmin(a => configure?.Invoke(a));
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseQodalisAdmin();
                app.UseEndpoints(e =>
                {
                    e.MapControllers();
                    e.MapGet("/served", () => "a route of the host");
                    e.MapGet("/boom", (HttpContext _) => { throw new InvalidOperationException("database password is hunter2"); });
                });
                app.UseQd();
            });
        });
        var host = await builder.StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<Qodalis.Server.Config.QdConfigService>().ReadyAsync();
        var client = host.GetTestClient();
        var login = await client.PostAsJsonAsync($"{V1}/auth/login", new { username = "admin", password = "admin" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var signedIn = host.GetTestClient();
        signedIn.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return new Setup(signedIn, client, host);
    }

    private static string? Header(HttpResponseMessage res, string name) =>
        res.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : res.Content.Headers.TryGetValues(name, out var c) ? string.Join(",", c) : null;

    [Fact]
    public async Task A404ForABrowser_IsHtml_WithTheSpecifiedHeaders_AndNoScript()
    {
        var s = await StartAsync();
        var res = await s.Get("/nope", Html);
        var text = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.StartsWith("text/html", res.Content.Headers.ContentType!.ToString());
        Assert.Equal("no-store", Header(res, "Cache-Control"));
        Assert.Equal("nosniff", Header(res, "X-Content-Type-Options"));
        Assert.Equal(PageCsp, Header(res, "Content-Security-Policy"));
        Assert.Equal("no-referrer", Header(res, "Referrer-Policy"));
        Assert.Contains("Page not found", text);
        Assert.Contains("Demo Server", text);
        Assert.Contains("/nope", text);
        Assert.Contains("prefers-color-scheme:dark", text);
        Assert.DoesNotContain("<script", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"/qd/admin/\"", text);
    }

    [Fact]
    public async Task Head_HasTheHeaders_AndNoBody()
    {
        var s = await StartAsync();
        var res = await s.Get("/nope", Html, method: HttpMethod.Head);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("", await res.Content.ReadAsStringAsync());
        Assert.NotNull(Header(res, "Content-Security-Policy"));
    }

    [Fact]
    public async Task ARequestThatDoesNotAcceptHtml_KeepsTheFrameworkAnswer_AndApiAndWsAreJson()
    {
        var s = await StartAsync();
        foreach (var accept in new string?[] { null, "application/json", "*/*" })
        {
            var res = await s.Get("/nope", accept);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            Assert.NotEqual(PageCsp, Header(res, "Content-Security-Policy"));
            Assert.Equal("", await res.Content.ReadAsStringAsync());
        }
        // /api and /ws answer JSON, never the HTML page
        foreach (var path in new[] { "/api/nope", "/api/v1/qd/nope", "/ws/nope" })
        {
            var res = await s.Get(path, Html);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            Assert.Equal("""{"error":"Not found","code":"not_found"}""", await res.Content.ReadAsStringAsync());
        }
        // not a GET: the framework's too
        var post = await s.Get("/nope", Html, method: HttpMethod.Post);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Equal("", await post.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AQdPath_AnswersThePageToo_TheConsoleIsUnderQdAdmin()
    {
        var s = await StartAsync();
        var res = await s.Get("/qd/nope", Html);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("Page not found", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TheAddressIsEscaped_AlsoAHostileOne()
    {
        var s = await StartAsync();
        var res = await s.Get("/%3Cscript%3Ealert(1)%3C/script%3E%22%27", Html);
        var text = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;&quot;&#39;", text);
        Assert.DoesNotContain("<script", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IsTranslatedByAcceptLanguage_IntoTheConsoleLanguages_EnglishForTheOthers()
    {
        var s = await StartAsync();
        Assert.Contains("Seite nicht gefunden", await s.Text("/nope", Html, "de-DE,de;q=0.9,en;q=0.5"));
        Assert.Contains("Pagina nu a fost găsită", await s.Text("/nope", Html, "ro"));
        Assert.Contains("ページが見つかりません", await s.Text("/nope", Html, "xx-YY, ja;q=0.8"));
        Assert.Contains("Page not found", await s.Text("/nope", Html, "sv"));
        Assert.Equal("fr", QdErrorPageText.PickLanguage("en;q=0.2, fr;q=0.9"));
        Assert.Equal("en", QdErrorPageText.PickLanguage("*"));
        foreach (var lang in QdErrorPageText.Languages)
            foreach (var status in QdErrorPageText.Statuses)
                Assert.Null(QdErrorPageText.Refusal(QdErrorPageText.DefaultPage(status, lang)));
    }

    [Fact]
    public async Task A500_ShowsAPageWithoutTheCause_ForABrowser_AndJsonClientsKeepThePlainAnswer()
    {
        var s = await StartAsync();
        var html = await s.Get("/boom", Html);
        var text = await html.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, html.StatusCode);
        Assert.Contains("Something went wrong", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("default-src 'none'", Header(html, "Content-Security-Policy"));
        var json = await s.Get("/boom", "application/json");
        Assert.Equal(HttpStatusCode.InternalServerError, json.StatusCode);
        Assert.NotEqual(PageCsp, Header(json, "Content-Security-Policy"));
        Assert.DoesNotContain("hunter2", await json.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A403_ForAHostTheServerDoesNotAnswer_IsAPageForABrowser_AndJsonUnderApi()
    {
        var s = await StartAsync();
        var page = Req(HttpMethod.Get, "/anything", Html);
        page.Headers.Host = "evil.example:8047";
        var res = await s.Anonymous.SendAsync(page);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Contains("No access", await res.Content.ReadAsStringAsync());
        Assert.Equal(PageCsp, Header(res, "Content-Security-Policy"));
        var api = Req(HttpMethod.Get, $"{V1}/version", Html);
        api.Headers.Host = "evil.example:8047";
        var json = await s.Anonymous.SendAsync(api);
        Assert.Equal(HttpStatusCode.Forbidden, json.StatusCode);
        Assert.Equal("host_not_allowed", JsonDocument.Parse(await json.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AStoredPage_IsUsedWithItsTokensFilledInEscaped_AndResetBringsTheDefaultBack()
    {
        var s = await StartAsync();
        const string page = "<!doctype html><title>{{status}}</title><h1>{{serverName}}</h1><p>{{path}}</p><a href=\"{{homeUrl}}\">home</a>{{status}}";
        Assert.Equal(HttpStatusCode.OK, (await s.Save(JsonSerializer.Serialize(new { notFound = page }))).StatusCode);
        var res = await s.Get("/a%3Cb%3E", Html);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("<!doctype html><title>404</title><h1>Demo Server</h1><p>/a&lt;b&gt;</p><a href=\"/qd/admin/\">home</a>404", await res.Content.ReadAsStringAsync());
        // a value is never read as a token again
        Assert.Contains("<p>/{{status}}</p>", await s.Text("/%7B%7Bstatus%7D%7D"));
        Assert.Equal(HttpStatusCode.OK, (await s.Save("""{"notFound":null}""")).StatusCode);
        Assert.Contains("Page not found", await s.Text("/a"));
    }

    [Fact]
    public async Task TheRefusalsOnSave_Script_Iframe_Object_Embed_Base_HttpEquiv_OnAttributes_MoreThan256Kb()
    {
        var s = await StartAsync();
        var bad = new (string Html, string Word)[]
        {
            ("<p><script>x()</script></p>", "script"),
            ("<IFRAME src=x></iframe>", "iframe"),
            ("<object data=x></object>", "object"),
            ("<embed src=x>", "embed"),
            ("<base href=\"/\">", "base"),
            ("<meta http-equiv=\"refresh\" content=\"0\">", "http-equiv"),
            ("<body onload=\"x()\">", "on"),
            ("<a title=\">\" onclick=x>t</a>", "on"),
            (new string('a', 256 * 1024 + 1), "256 KB"),
        };
        foreach (var (html, word) in bad)
        {
            var res = await s.Save(JsonSerializer.Serialize(new { serverError = html }));
            Assert.Equal((word, HttpStatusCode.BadRequest), (word, res.StatusCode));
            Assert.Contains(word, await res.Content.ReadAsStringAsync());
        }
        // text that only looks like it is fine, and exactly 256 KB is allowed
        Assert.Equal(HttpStatusCode.OK, (await s.Save(JsonSerializer.Serialize(new { serverError = "<p>one = two, a once = 1, scripts are fine</p>" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Save(JsonSerializer.Serialize(new { serverError = new string('a', 256 * 1024) }))).StatusCode);
        // nothing refused was kept
        Assert.Equal(HttpStatusCode.NotFound, (await s.Get("/nope", Html)).StatusCode);
        Assert.Contains("Page not found", await s.Text("/nope"));
    }

    [Fact]
    public async Task SetErrorPage_SetsTheDefaultOfAKind_AStoredPageWins_ARefusedPageThrows()
    {
        var s = await StartAsync(a => a.SetErrorPage(404, "<h1>custom {{status}} {{path}}</h1>"));
        Assert.Equal("<h1>custom 404 /x</h1>", await s.Text("/x"));
        await s.Save("""{"notFound":"<h1>stored</h1>"}""");
        Assert.Equal("<h1>stored</h1>", await s.Text("/x"));
        await s.Save("""{"notFound":null}""");
        Assert.Equal("<h1>custom 404 /x</h1>", await s.Text("/x"));
        var thrown = await Assert.ThrowsAsync<ArgumentException>(() => StartAsync(a => a.SetErrorPage(503, "<script>1</script>")));
        Assert.Matches("503 page must not contain <script>", thrown.Message);
        Assert.Throws<ArgumentException>(() => new Plugin.Admin.Services.AdminConfig(Microsoft.Extensions.Logging.Abstractions.NullLogger<Plugin.Admin.Services.AdminConfig>.Instance).SetErrorPage(418, "x"));
    }

    [Fact]
    public async Task TheBuiltInPages_AreOfferedForTheEditor_InTheVisitorLanguage_ForASignedInCaller()
    {
        var s = await StartAsync();
        var res = await s.Client.GetFromJsonAsync<JsonElement>($"{V1}/console/error-pages/defaults?language=de");
        Assert.Equal(4, res.GetProperty("total").GetInt32());
        var items = res.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([404, 403, 500, 503], items.Select(i => i.GetProperty("status").GetInt32()));
        Assert.Contains("Seite nicht gefunden", items[0].GetProperty("html").GetString());
        Assert.Contains("{{path}}", items[0].GetProperty("html").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Anonymous.GetAsync($"{V1}/console/error-pages/defaults")).StatusCode);
    }

    [Fact]
    public async Task IsASettingOfTheConsoleProvider_FiveEntries_ThePagesAreStringsWithAnHtmlEditor()
    {
        var s = await StartAsync();
        var body = await s.Client.GetFromJsonAsync<JsonElement>($"{V1}/config/console");
        var section = body.GetProperty("sections").EnumerateArray().Single(x => x.GetProperty("id").GetString() == "errorPages");
        var entries = section.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal([("notFound", "string"), ("noAccess", "string"), ("serverError", "string"), ("maintenancePage", "string"), ("maintenance", "boolean")],
            entries.Select(e => (e.GetProperty("key").GetString()!, e.GetProperty("type").GetString()!)));
        Assert.Equal("html", entries[0].GetProperty("editor").GetString());
    }

    [Fact]
    public async Task Maintenance_Answers503WithRetryAfter_ForUnmatchedAddresses_WhileQdApiAndWsKeepWorking_AndOffAgainAfter()
    {
        var s = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await s.Save("""{"maintenance":true}""")).StatusCode);
        var res = await s.Get("/anything", Html);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("120", Header(res, "Retry-After"));
        Assert.Equal("no-store", Header(res, "Cache-Control"));
        Assert.Contains("Maintenance", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await s.Get("/qd/nope", Html)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Get("/api/nope", Html)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Get($"{V1}/version")).StatusCode);
        Assert.Equal("a route of the host", await s.Text("/served", null));
        // a custom maintenance page
        await s.Save("""{"maintenancePage":"<h1>Back at {{status}}</h1>"}""");
        Assert.Equal("<h1>Back at 503</h1>", await s.Text("/anything"));
        await s.Save("""{"maintenance":false}""");
        Assert.Equal(HttpStatusCode.NotFound, (await s.Get("/anything", Html)).StatusCode);
    }
}
