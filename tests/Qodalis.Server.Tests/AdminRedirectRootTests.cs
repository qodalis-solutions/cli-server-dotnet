using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// The admin plugin's setting <c>address.redirectRoot</c> (provider <c>console</c>): for a server that serves only the Console, <c>GET</c> and <c>HEAD</c> of exactly <c>/</c> answer 302 to
/// <c>/qd/admin/</c> (behind the path base too); nothing else is touched, and when it is off the request falls through to the host. The builder's <c>RedirectRoot()</c> is the default; a stored value wins.
/// </summary>
public sealed class AdminRedirectRootTests : IAsyncLifetime
{
    private readonly List<IHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var h in _hosts) { await h.StopAsync(); h.Dispose(); }
    }

    private async Task<HttpClient> StartAsync(bool? builderDefault, string? pathBase = null)
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                TestMarker.Declare(qd);
                qd.AddAdmin(a => { if (builderDefault != null) a.RedirectRoot(builderDefault.Value); });
            }));
            web.Configure(app =>
            {
                if (pathBase != null) app.UsePathBase(pathBase);
                app.UseWebSockets();
                app.UseRouting();
                app.UseQodalisAdmin();
                app.UseEndpoints(e =>
                {
                    e.MapControllers();
                    e.MapGet("/", () => "the host's own page");
                    e.MapGet("/other", () => "other");
                });
                app.UseQd();
            });
        });
        var host = await builder.StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<Qodalis.Server.Config.QdConfigService>().ReadyAsync();
        var client = host.GetTestClient();
        var res = await client.PostAsJsonAsync("/api/v1/qd/auth/login", new { username = "admin", password = "admin" });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> Send(HttpClient c, HttpMethod method, string path) => c.SendAsync(new HttpRequestMessage(method, path));

    private static Task<HttpResponseMessage> Setting(HttpClient c, string json) =>
        c.SendAsync(ConfigApi.Patch("console/address", "{\"changes\":{\"redirectRoot\":" + json + "}}"));

    [Fact]
    public async Task IsADeclaredBooleanSetting_Off_WithItsLabelAndDescription()
    {
        var client = await StartAsync(null);
        var body = await client.GetFromJsonAsync<JsonElement>("/api/v1/qd/config/console");
        var section = body.GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "address");
        var entry = Assert.Single(section.GetProperty("entries").EnumerateArray());
        Assert.Equal(("redirectRoot", "boolean", "Open the Console at the server's address",
            "For a server that only serves the Console: its root address (/) redirects to the Console."),
            (entry.GetProperty("key").GetString(), entry.GetProperty("type").GetString(), entry.GetProperty("label").GetString(), entry.GetProperty("description").GetString()));
        Assert.False(entry.GetProperty("default").GetBoolean());
        Assert.False(entry.GetProperty("value").GetBoolean());
    }

    [Fact]
    public async Task Off_TheRootFallsThroughToTheHost()
    {
        var client = await StartAsync(null);
        var res = await Send(client, HttpMethod.Get, "/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("the host's own page", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task On_GetAndHeadOfTheRoot_AnswerFoundToTheConsole_WithOrWithoutAQueryString()
    {
        var client = await StartAsync(true);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        foreach (var path in new[] { "/", "/?a=1&b=2" })
        {
            var res = await Send(client, method, path);
            Assert.Equal(HttpStatusCode.Found, res.StatusCode);
            Assert.Equal("/qd/admin/", res.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public async Task On_OtherPathsAndMethodsAreNotTouched()
    {
        var client = await StartAsync(true);
        Assert.Equal("other", await (await Send(client, HttpMethod.Get, "/other")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Get, "/nothing-here")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Found, (await Send(client, HttpMethod.Post, "/")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Found, (await Send(client, HttpMethod.Get, "/qd/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/api/v1/qd/version")).StatusCode);
    }

    [Fact]
    public async Task APathBase_IsKeptInTheTarget()
    {
        var client = await StartAsync(true, "/app");
        var res = await Send(client, HttpMethod.Get, "/app/");
        Assert.Equal(HttpStatusCode.Found, res.StatusCode);
        Assert.Equal("/app/qd/admin/", res.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task ChangingTheSetting_AppliesAtOnce_WithoutARestart_AndAStoredValueBeatsTheBuilder()
    {
        var client = await StartAsync(false);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Setting(client, "true")).StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await Send(client, HttpMethod.Get, "/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Setting(client, "false")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/")).StatusCode);

        // The builder says on; a stored false wins, and a reset returns to the builder's value
        var builderOn = await StartAsync(true);
        Assert.Equal(HttpStatusCode.Found, (await Send(builderOn, HttpMethod.Get, "/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Setting(builderOn, "false")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(builderOn, HttpMethod.Get, "/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Setting(builderOn, "null")).StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await Send(builderOn, HttpMethod.Get, "/")).StatusCode);
    }
}
