using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Docs;
using Qodalis.Server.Plugin.PublicApi;
using Qodalis.Server.Plugin.Users.Authorization;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>A host's own controller, discovered by MVC with the plugins' controllers.</summary>
[ApiController]
[Route("host/ping")]
public sealed class HostPingController : ControllerBase
{
    [HttpGet]
    public string Get() => "pong";
}

/// <summary>
/// A real host: MVC discovers controllers in every assembly of the application's dependency graph (the application
/// name is this assembly, which references core and every plugin), not only in the parts <c>AddQd</c> adds. With
/// <c>WithoutQdRoutes()</c> none of the CLI's controllers may be routable; without it nothing changes.
/// </summary>
public class QdRoutesDiscoveryTests : IAsyncLifetime
{
    private readonly InMemoryUserStore _users = new();
    private readonly InMemoryGroupStore _groups = new();
    private readonly InMemoryApiTokenStore _tokens = new();
    private UsersTestHost _main = null!;
    private string _rootSession = null!;
    private string _rootToken = null!;
    private string _cliToken = null!;
    private string _hostToken = null!;
    private string _site = null!;

    private static void Rates(QdBuilder qd) =>
        qd.AddPermissions(p => p.Group("Rates").Add("rates:read", "Official exchange rates"));

    public async Task InitializeAsync()
    {
        _site = Path.Combine(Path.GetTempPath(), $"qd-admin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_site);
        await File.WriteAllTextAsync(Path.Combine(_site, "index.html"), "<html>admin</html>");

        _main = await UsersTestHost.StartAsync(o =>
        {
            o.UserStore = _users;
            o.GroupStore = _groups;
            o.ApiTokenStore = _tokens;
        }, configureQd: Rates);
        _rootSession = await _main.RootTokenAsync();
        await _main.CreateGroupAsync(_rootSession, "alice-group", "rates:read");
        var aliceId = (await _main.CreateUserAsync(_rootSession, "alice", groups: ["alice-group"])).GetProperty("id").GetString()!;
        var tokens = _main.Service<IApiTokenManager>();
        _hostToken = (await tokens.CreateAsync(aliceId, new ApiTokenCreateOptions
        {
            Name = "site", Audience = ApiTokenAudience.Host, Permissions = ["rates:read"],
        })).Token;
        var rootId = (await _users.GetUsersAsync()).Single(u => u.Name == "root").Id;
        // Sessions live in the process that created them; tokens are in the shared store.
        _rootToken = (await tokens.CreateAsync(rootId, new ApiTokenCreateOptions { Name = "root terminal" })).Token;
        _cliToken = (await tokens.CreateAsync(aliceId, new ApiTokenCreateOptions
        {
            Name = "terminal", Audience = ApiTokenAudience.Cli, Permissions = ["rates:read"],
        })).Token;
    }

    public async Task DisposeAsync()
    {
        await _main.DisposeAsync();
        Directory.Delete(_site, true);
    }

    private async Task<IHost> StartAsync(bool qdRoutes)
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddOpenApi("public");
                services.AddControllers()
                    .AddApplicationPart(typeof(HostPingController).Assembly) // the host's own controllers
                    .AddQd(qd =>
                {
                    if (!qdRoutes) qd.WithoutQdRoutes();
                    Rates(qd);
                    qd.AddUsers(o =>
                    {
                        if (!qdRoutes) o.UseGuardOnly();
                        o.DefaultAdminPassword = "root";
                        o.SetUserStore(_ => _users);
                        o.SetGroupStore(_ => _groups);
                        o.SetApiTokenStore(_ => _tokens);
                    });
                    qd.AddAdmin(o => o.ConsolePath = _site);
                    qd.AddPublicApi();
                    qd.AddDocs(o => o.AddPage("index", "# Welcome"));
                });
            });
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseQodalisUsers();
                app.UseQodalisAdmin();
                app.UseQodalisPublicApi();
                app.UseQodalisDocs();
                app.UseEndpoints(e =>
                {
                    e.MapControllers();
                    e.MapGet("/host/rates", (HttpContext ctx) => ctx.GetQdCaller()!.UserName)
                        .RequirePublicApi("rates:read");
                });
                if (qdRoutes) app.UseQd();
            });
            // As in a real app: the application is the demo, a Web SDK project whose build lists every referenced
            // assembly that uses MVC ([assembly: ApplicationPart("Qodalis.Server")], "...Plugin.Users", "...Admin", ...);
            // MVC adds those as application parts on its own, whatever AddQd registers. (After Configure, which
            // names the application after the assembly of its delegate.)
            web.UseSetting(WebHostDefaults.ApplicationKey, "Demo");
        });
        return await builder.StartAsyncOrDispose();
    }

    private static Task<HttpResponseMessage> SendAsync(IHost host, string method, string path, string? token = null)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method is "POST" or "PUT") req.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        return host.GetTestClient().SendAsync(req);
    }

    public static TheoryData<string, string> QdRoutes => new()
    {
        { "GET", "/api/v1/qd/version" },
        { "GET", "/api/v1/qd/capabilities" },
        { "GET", "/api/v1/qd/commands" },
        { "GET", "/api/v1/qd/commands/stats" },
        { "POST", "/api/v1/qd/execute" },
        { "POST", "/api/v1/qd/execute/stream" },
        { "GET", "/api/qd/versions" },
        { "GET", "/api/qd/fs/ls?path=/" },
        { "GET", "/api/qd/data-explorer/sources" },
        { "POST", "/api/qd/mcp" },
        { "GET", "/api/qd/mcp" },
        { "GET", "/api/v1/qd/status" },
        { "GET", "/api/v1/qd/plugins" },
        { "GET", "/api/v1/qd/config" },
        { "GET", "/api/v1/qd/logs" },
        { "GET", "/api/v1/qd/ws/clients" },
        { "POST", "/api/v1/qd/auth/login" },
        { "GET", "/api/v1/qd/audit" },
        { "GET", "/api/v1/qd/jobs" },
        { "GET", "/api/v1/qd/users" },
        { "GET", "/api/v1/qd/groups" },
        { "GET", "/api/v1/qd/tokens" },
        { "GET", "/api/v1/qd/permissions" },
        { "POST", "/api/v1/qd/sessions" },
        { "POST", "/api/v1/qd/sessions/ws-ticket" },
        { "GET", "/api/v1/qd/link" },
        { "GET", "/qd/admin" },
        { "GET", "/qd/admin/" },
        { "GET", "/ws/v1/qd/events" },
        { "GET", "/ws/qd/events" },
        { "GET", "/ws/v1/qd/shell" },
        { "GET", "/ws/v1/qd/logs" },
    };

    [Theory]
    [MemberData(nameof(QdRoutes))]
    public async Task WithoutQdRoutes_DiscoveredQdRoutes_Answer404(string method, string path)
    {
        using var host = await StartAsync(qdRoutes: false);

        foreach (var token in new[] { null, _rootSession, _rootToken, _cliToken, _hostToken })
        {
            var res = await SendAsync(host, method, path, token);
            Assert.True(404 == (int)res.StatusCode, $"{method} {path} ({token ?? "anonymous"}): {(int)res.StatusCode}");
        }
        await host.StopAsync();
    }

    [Theory]
    [InlineData("/ws/v1/qd/events")]
    [InlineData("/ws/qd/shell")]
    [InlineData("/ws/v1/qd/logs")]
    public async Task WithoutQdRoutes_SocketUpgrades_Answer404(string path)
    {
        using var host = await StartAsync(qdRoutes: false);
        var client = host.GetTestServer().CreateWebSocketClient();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.ConnectAsync(new Uri($"ws://localhost{path}?token={_rootToken}"), CancellationToken.None));
        Assert.Contains("404", ex.Message);
        await host.StopAsync();
    }

    [Fact]
    public async Task WithoutQdRoutes_HostRoutesAndPluginEndpointsStay()
    {
        using var host = await StartAsync(qdRoutes: false);

        var ping = await SendAsync(host, "GET", "/host/ping");
        Assert.Equal(200, (int)ping.StatusCode);
        Assert.Equal("pong", await ping.Content.ReadAsStringAsync());
        var rates = await SendAsync(host, "GET", "/host/rates", _hostToken);
        Assert.Equal(200, (int)rates.StatusCode);
        Assert.Equal("alice", await rates.Content.ReadAsStringAsync());
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/qd/api/openapi.json")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/qd/api/swagger/")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/qd/docs/pages")).StatusCode);
        await host.StopAsync();
    }

    [Fact]
    public async Task WithQdRoutes_EverythingAsBefore()
    {
        using var host = await StartAsync(qdRoutes: true);

        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/api/v1/qd/commands", _rootToken)).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/api/qd/versions")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/api/v1/qd/users", _rootToken)).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/api/v1/qd/status", _rootToken)).StatusCode);
        Assert.Equal(401, (int)(await SendAsync(host, "GET", "/api/v1/qd/commands")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/qd/admin/")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/host/ping")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/host/rates", _hostToken)).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/qd/api/openapi.json")).StatusCode);
        Assert.Equal(200, (int)(await SendAsync(host, "GET", "/qd/docs/pages")).StatusCode);
        // A host token is still refused on the CLI routes.
        Assert.Equal(403, (int)(await SendAsync(host, "GET", "/api/v1/qd/commands", _hostToken)).StatusCode);
        await host.StopAsync();
    }
}
