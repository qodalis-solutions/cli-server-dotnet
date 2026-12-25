using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Plugin.Users.Authorization;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;
using static Qodalis.Cli.Tests.Helpers.UsersTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>A host/plugin route declared self-service (<c>CliBuilder.AddSelfServiceRoute</c>).</summary>
[ApiController]
[Route("api/v1/qcli/selfsvc")]
public class SelfServiceProbeController : ControllerBase
{
    [HttpGet("ping")]
    public IActionResult Ping() => Ok(new { pong = true });

    [HttpGet("other")]
    public IActionResult Other() => Ok(new { other = true });
}

/// <summary>A public route that reports who the gate says calls (R4).</summary>
[ApiController]
[Route("api/v1/qcli/pubprobe")]
public class PublicProbeController : ControllerBase
{
    [HttpGet("who")]
    public IActionResult Who() => Ok(new { who = HttpContext.GetCliPrincipal()?.UserName ?? "anonymous" });
}

/// <summary>
/// The users plugin's <c>ServerAccessPermission</c>: an account without it is refused (403 <c>server_access</c>) on every
/// route and socket the gate protects, except the self-service routes.
/// </summary>
public sealed class ServerAccessTests
{
    private const string Message = "forbidden: this account cannot use this server";
    private const string Socket = "/ws/v1/qcli/demo/echo";

    private static Task<UsersTestHost> Start(string? permission = "server:use") => UsersTestHost.StartAsync(
        o => o.ServerAccessPermission = permission,
        configureCli: cli =>
        {
            cli.AddMcp();
            cli.AddAdmin(a => { a.Username = "admin"; a.Password = "admin-pass"; a.JwtSecret = "server-access-test-secret-that-is-long-enough"; });
            cli.AddSelfServiceRoute("GET", "/api/v1/qcli/selfsvc/ping");
            cli.AddPublicRoute("/api/v1/qcli/pubprobe");
            cli.AddSocket(new CliPluginSocket { Path = Socket, Handle = c => c.SendTextAsync("{\"hello\":true}") });
        },
        configureMvc: mvc => { mvc.AddApplicationPart(typeof(SelfServiceProbeController).Assembly); mvc.AddApplicationPart(typeof(PublicProbeController).Assembly); },
        configureApp: app => app.UseQodalisAdmin());

    private static async Task AssertRefusedAsync(HttpResponseMessage res)
    {
        Assert.Equal(403, (int)res.StatusCode);
        var body = await ReadJsonAsync(res);
        Assert.Equal(Message, body.GetProperty("error").GetString());
        Assert.Equal("server_access", body.GetProperty("code").GetString());
    }

    private static Task<HttpResponseMessage> McpAsync(UsersTestHost h, string token) =>
        h.SendAsync(HttpMethod.Post, "/api/qcli/mcp", token,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}");

    [Fact]
    public async Task OptionUnset_NothingChanges()
    {
        await using var h = await Start(permission: null);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        Assert.Equal(200, (int)(await h.GetAsync("commands", plain)).StatusCode);
        var me = await h.GetAsync("auth/me", root);
        Assert.Equal(200, (int)me.StatusCode);
        Assert.False((await ReadJsonAsync(me)).TryGetProperty("serverAccess", out _));
    }

    [Fact]
    public async Task AUserWithoutThePermission_IsRefusedOnTheGatedRoutes()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute", "jobs:read");

        await AssertRefusedAsync(await h.GetAsync("commands", plain));
        await AssertRefusedAsync(await h.GetAsync("permissions", plain));
        await AssertRefusedAsync(await h.GetAsync("groups", plain));
        await AssertRefusedAsync(await h.GetAsync("jobs", plain));
        await AssertRefusedAsync(await h.PostAsync("execute", plain, new { command = "echo", value = "", args = new { }, chainCommands = Array.Empty<string>() }));
        await AssertRefusedAsync(await h.GetAsync("selfsvc/other", plain));
        await AssertRefusedAsync(await McpAsync(h, plain));
        await AssertRefusedAsync(await h.GetAsync("users", plain));
        await AssertRefusedAsync(await h.GetAsync("sessions/current", plain));
        await AssertRefusedAsync(await h.PostAsync("sessions/ws-ticket", plain));
        // public GET routes stay public: unchanged, signed in or not
        Assert.Equal(200, (int)(await h.GetAsync("version", plain)).StatusCode);
        Assert.Equal(200, (int)(await h.GetAsync("capabilities", plain)).StatusCode);
        Assert.Equal(200, (int)(await h.GetAsync("capabilities")).StatusCode);

        // with the permission, or in admin: unaffected
        Assert.Equal(200, (int)(await h.GetAsync("commands", root)).StatusCode);
        Assert.Equal(200, (int)(await McpAsync(h, root)).StatusCode);
        var allowed = await h.UserWithPermissionsAsync(root, "allowed", "commands:execute", "server:use");
        Assert.Equal(200, (int)(await h.GetAsync("commands", allowed)).StatusCode);
    }

    [Fact]
    public async Task AdminGroupMember_IsUnaffected()
    {
        await using var h = await Start("nobody:holds");
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "boss", "pass1234", ["admin"]);
        var boss = (await h.LoginAsync("boss", "pass1234")).Token;
        Assert.Equal(200, (int)(await h.GetAsync("commands", boss)).StatusCode);
    }

    [Fact]
    public async Task SelfServiceRoutes_Work()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "pub", "pass1234");
        var (token, session) = await h.LoginAsync("pub", "pass1234");
        var id = session.GetProperty("user").GetProperty("id").GetString()!;

        // auth/me answers, with the field
        var me = await h.GetAsync("auth/me", token);
        Assert.True(200 == (int)me.StatusCode, await me.Content.ReadAsStringAsync());
        Assert.False((await ReadJsonAsync(me)).GetProperty("serverAccess").GetBoolean());

        // own API tokens
        var created = await h.PostAsync("tokens", token, new { name = "mine" });
        Assert.Equal(201, (int)created.StatusCode);
        var apiToken = (await ReadJsonAsync(created));
        Assert.Equal(200, (int)(await h.GetAsync("tokens", token)).StatusCode);
        var tokenId = apiToken.GetProperty("apiToken").GetProperty("id").GetString()!;
        Assert.Equal(204, (int)(await h.DeleteAsync($"tokens/{tokenId}", token)).StatusCode);

        // own password change; somebody else's is refused by the access rule
        Assert.Equal(204, (int)(await h.PutAsync($"users/{id}/password", token, new { password = "newpass1234", currentPassword = "pass1234" })).StatusCode);
        await AssertRefusedAsync(await h.PutAsync("users/root/password", token, new { password = "hacked-pass-1", currentPassword = "x" }));

        // a registered self-service route works, and still needs sign-in
        Assert.Equal(200, (int)(await h.GetAsync("selfsvc/ping", token)).StatusCode);
        Assert.Equal(401, (int)(await h.GetAsync("selfsvc/ping")).StatusCode);

        // sign-out
        Assert.Equal(204, (int)(await h.DeleteAsync("sessions/current", token)).StatusCode);
        Assert.Equal(401, (int)(await h.GetAsync("auth/me", token)).StatusCode);
    }

    [Fact]
    public async Task AuthMe_TellsAUserWithTheAccess_True()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        var me = await ReadJsonAsync(await h.GetAsync("auth/me", root));
        Assert.True(me.GetProperty("serverAccess").GetBoolean());
    }

    [Fact]
    public async Task AnApiTokenOfSuchAUser_IsRefusedTheSameWay()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "pub", "pass1234");
        var session = (await h.LoginAsync("pub", "pass1234")).Token;
        var created = await ReadJsonAsync(await h.PostAsync("tokens", session, new { name = "ci" }));
        var pat = created.GetProperty("token").GetString()!;
        await AssertRefusedAsync(await h.GetAsync("commands", pat));
        Assert.Equal(200, (int)(await h.GetAsync("tokens", pat)).StatusCode);
    }

    [Fact]
    public async Task APluginSocket_ClosesWith4403_AndTheEventsSocketIsRefused()
    {
        // tickets are issued before the option is set (an account without server access cannot ask for one)
        await using var h = await Start(permission: null);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        var (t1, t2, t3) = (await h.TicketAsync(plain), await h.TicketAsync(plain), await h.TicketAsync(root));
        h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>().ServerAccessPermission = "server:use";
        await AssertRefusedAsync(await h.PostAsync("sessions/ws-ticket", plain));
        await using (var s = await WsSession.OpenAsync(h.Host, Socket + "?ticket=" + t1))
            Assert.Equal((4403, Message), await s.ClosedAsync());
        Assert.Equal(403, await h.RejectedUpgradeStatusAsync("/ws/v1/qcli/events?ticket=" + t2));
        await using var ok = await WsSession.OpenAsync(h.Host, Socket + "?ticket=" + t3);
        Assert.True((await ok.UntilAsync(_ => true)).GetProperty("hello").GetBoolean());
    }

    [Fact]
    public async Task PasswordChangeRequired_WinsOverServerAccess()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "pub", "pass1234");
        Assert.Equal(204, (int)(await h.PutAsync("users/pub/password", root, new { password = "reset-pass-1" })).StatusCode);
        var token = (await h.LoginAsync("pub", "reset-pass-1")).Token;
        Assert.Equal("password change required", await AssertErrorAsync(await h.GetAsync("commands", token), 403));
    }

    [Fact]
    public async Task TheSettingChangesAtRunTime()
    {
        await using var h = await Start(permission: null);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        Assert.Equal(200, (int)(await h.GetAsync("commands", plain)).StatusCode);

        var options = h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>();
        var set = await h.SendAsync(HttpMethod.Patch, "config/users/serverAccess", root, new { changes = new { serverAccessPermission = "server:use" } });
        Assert.True((int)set.StatusCode is 200 or 204, await set.Content.ReadAsStringAsync());
        Assert.Equal("server:use", options.ServerAccessPermission);
        await AssertRefusedAsync(await h.GetAsync("commands", plain));

        var cleared = await h.SendAsync(HttpMethod.Patch, "config/users/serverAccess", root, new { changes = new { serverAccessPermission = "" } });
        Assert.True((int)cleared.StatusCode is 200 or 204);
        Assert.Null(options.ServerAccessPermission);
        Assert.Equal(200, (int)(await h.GetAsync("commands", plain)).StatusCode);
    }

    [Fact]
    public async Task SelfServiceRegistration_ValidatesThePath_ExactOrWithAWildcardSuffix()
    {
        await using var h = await Start();
        var options = h.Service<Qodalis.Cli.Security.CliServerOptions>();
        var builder = (CliBuilder)Activator.CreateInstance(typeof(CliBuilder), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            null, [new ServiceCollection()], null)!;
        Assert.Throws<ArgumentException>(() => builder.AddSelfServiceRoute("GET", "/not-cli/x"));
        Assert.Throws<ArgumentException>(() => builder.AddSelfServiceRoute("GET", "/ws/v1/qcli/x"));
        builder.AddSelfServiceRoute("get", "/api/v1/qcli/x/");
        builder.AddSelfServiceRoute("GET", "/api/v1/qcli/x");
        builder.AddSelfServiceRoute("DELETE", "/api/v1/qcli/y/*");
        var routes = builder.ServerOptions.SelfServiceRoutes;
        Assert.Equal(2, routes.Count);
        Assert.True(routes[0].Matches("GET", "/api/v1/qcli/x"));
        Assert.False(routes[0].Matches("GET", "/api/v1/qcli/x/y"));
        Assert.False(routes[0].Matches("POST", "/api/v1/qcli/x"));
        Assert.True(routes[1].Matches("DELETE", "/api/v1/qcli/y/z"));
        Assert.True(routes[1].Matches("DELETE", "/api/v1/qcli/y"));
        Assert.False(routes[1].Matches("DELETE", "/api/v1/qcli/yz"));
        Assert.NotNull(options);
    }

    [Fact]
    public async Task APluginSocket_LosingAccessWhileOpen_EndsWithPermissionRemoved()
    {
        await using var h = await UsersTestHost.StartAsync(
            o => { },
            configureCli: cli =>
            {
                cli.ServerOptions.Shell.SessionCheckInterval = TimeSpan.FromMilliseconds(100);
                cli.AddSocket(new CliPluginSocket
                {
                    Path = "/ws/v1/qcli/demo/hold",
                    Handle = async c => { try { await Task.Delay(Timeout.Infinite, c.Ended); } catch (OperationCanceledException) { } },
                });
            });
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        await using var s = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/demo/hold?ticket=" + await h.TicketAsync(plain));
        h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>().ServerAccessPermission = "server:use";
        Assert.Equal((4401, "permission removed"), await s.ClosedAsync(10000));
    }

    // ------------------------------------------------------------------ review amendments R1-R11

    [Fact]
    public async Task R1_OthersPasswordAndTokens_AreRefusedWhateverOtherPermissionsAreHeld()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        await h.CreateGroupAsync(root, "powerful", "users:update", "tokens:read", "tokens:revoke");
        await h.CreateUserAsync(root, "boss", "pass1234", ["powerful"]);
        var victim = await h.CreateUserAsync(root, "victim", "pass1234");
        var victimId = victim.GetProperty("id").GetString()!;
        var boss = (await h.LoginAsync("boss", "pass1234")).Token;
        var victimToken = (await h.LoginAsync("victim", "pass1234")).Token;

        // somebody else's password, by id and by name
        await AssertRefusedAsync(await h.PutAsync($"users/{victimId}/password", boss, new { password = "hacked-pass-1" }));
        await AssertRefusedAsync(await h.PutAsync("users/victim/password", boss, new { password = "hacked-pass-1" }));

        // an account whose NAME is another account's id is not that account
        var lookalike = (await h.CreateUserAsync(root, "x" + victimId, "pass1234"));
        _ = lookalike;
        await h.CreateGroupAsync(root, "none");
        var fake = (await h.LoginAsync("x" + victimId, "pass1234")).Token;
        await AssertRefusedAsync(await h.PutAsync($"users/{victimId}/password", fake, new { password = "hacked-pass-1" }));

        // tokens: all=true refused, somebody else's token refused, an unknown one is a plain 404, own works
        var victimPat = await ReadJsonAsync(await h.PostAsync("tokens", victimToken, new { name = "v" }));
        var victimPatId = victimPat.GetProperty("apiToken").GetProperty("id").GetString()!;
        await AssertRefusedAsync(await h.GetAsync("tokens?all=true", boss));
        await AssertRefusedAsync(await h.DeleteAsync($"tokens/{victimPatId}", boss));
        Assert.Equal(404, (int)(await h.DeleteAsync("tokens/nope", boss)).StatusCode);
        Assert.Equal(200, (int)(await h.GetAsync("tokens", boss)).StatusCode);
        var own = await ReadJsonAsync(await h.PostAsync("tokens", boss, new { name = "mine" }));
        Assert.Equal(204, (int)(await h.DeleteAsync($"tokens/{own.GetProperty("apiToken").GetProperty("id").GetString()}", boss)).StatusCode);
        // the victim's token is still there
        Assert.Equal(200, (int)(await h.GetAsync("tokens", victimToken)).StatusCode);
        // a caller WITH access keeps today's rules
        Assert.Equal(204, (int)(await h.DeleteAsync($"tokens/{victimPatId}", root)).StatusCode);
    }

    [Fact]
    public async Task R2_AuthMe_CarriesTheFieldInExternalSignInToo()
    {
        await using var h = await UsersTestHost.StartAsync(
            o =>
            {
                o.ServerAccessPermission = "server:use";
                o.UseExternalAuth(context =>
                {
                    var name = context.Request.Headers["X-Test-User"].FirstOrDefault();
                    if (string.IsNullOrEmpty(name)) return null;
                    return new Qodalis.Cli.Plugin.Users.Models.ExternalAuthResult
                    {
                        User = new Qodalis.Cli.Plugin.Users.Models.User { Id = $"ext-{name}", Name = name, Email = $"{name}@x.com", Groups = [] },
                        IsAdmin = context.Request.Headers["X-Test-Admin"].FirstOrDefault() == "true",
                    };
                });
            },
            configureCli: cli => cli.AddAdmin(a => { a.Username = "admin"; a.Password = "admin-pass"; a.JwtSecret = "server-access-test-secret-that-is-long-enough"; }),
            configureApp: app => app.UseQodalisAdmin());

        async Task<HttpResponseMessage> MeAsync(string user, bool admin)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/qcli/auth/me");
            req.Headers.Add("X-Test-User", user);
            if (admin) req.Headers.Add("X-Test-Admin", "true");
            return await h.Client.SendAsync(req);
        }

        var plain = await MeAsync("pat", admin: false);
        Assert.True(200 == (int)plain.StatusCode, await plain.Content.ReadAsStringAsync());
        Assert.False((await ReadJsonAsync(plain)).GetProperty("serverAccess").GetBoolean());
        var boss = await MeAsync("boss", admin: true);
        Assert.True(200 == (int)boss.StatusCode, await boss.Content.ReadAsStringAsync());
        Assert.True((await ReadJsonAsync(boss)).GetProperty("serverAccess").GetBoolean());
    }

    [Fact]
    public async Task R3_AnUnprotectedServer_AppliesNothing()
    {
        await using var h = await UsersTestHost.StartAsync(
            o => { o.ProtectServer = false; o.ServerAccessPermission = "server:use"; },
            configureCli: cli =>
            {
                cli.AddAdmin(a => { a.Username = "admin"; a.Password = "admin-pass"; a.JwtSecret = "server-access-test-secret-that-is-long-enough"; });
                cli.AddSocket(new CliPluginSocket { Path = Socket, Handle = c => c.SendTextAsync("{\"hello\":true}") });
            },
            configureApp: app => app.UseQodalisAdmin());
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        // users routes: no refusal
        Assert.Equal(200, (int)(await h.GetAsync("sessions/current", plain)).StatusCode);
        var ticket = await h.TicketAsync(plain);
        // no field on auth/me
        var me = await h.GetAsync("auth/me", plain);
        if ((int)me.StatusCode == 200) Assert.False((await ReadJsonAsync(me)).TryGetProperty("serverAccess", out _));
        // a plugin socket opens
        await using var ok = await WsSession.OpenAsync(h.Host, Socket + "?ticket=" + ticket);
        Assert.True((await ok.UntilAsync(_ => true)).GetProperty("hello").GetBoolean());
        // the bridge reports no permission
        Assert.Null(h.Service<Qodalis.Cli.Security.ICliAuthBridge>().ServerAccessPermission);
    }

    [Fact]
    public async Task R4_OnAPublicRoute_AnAccountWithoutAccessIsAnonymous()
    {
        await using var h = await Start();
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        Assert.Equal("anonymous", (await ReadJsonAsync(await h.GetAsync("pubprobe/who", plain))).GetProperty("who").GetString());
        Assert.Equal("anonymous", (await ReadJsonAsync(await h.GetAsync("pubprobe/who"))).GetProperty("who").GetString());
        Assert.Equal("root", (await ReadJsonAsync(await h.GetAsync("pubprobe/who", root))).GetProperty("who").GetString());
    }

    [Fact]
    public async Task R5_AHostToken_IsNeverSubjectToTheRule_AndAScopedCliTokenIs()
    {
        await using var h = await UsersTestHost.StartAsync(
            o => o.ServerAccessPermission = "server:use",
            configureCli: cli => cli.AddPermissions(p => p.Group("Rates").Add("rates:read", "Rates")),
            configureApp: app => app.UseEndpoints(e => e.MapGet("/host/rates", () => "ok").RequireQcliAuthorization("rates:read")));
        var root = await h.RootTokenAsync();
        await h.CreateGroupAsync(root, "rates", "rates:read", "commands:execute");
        var id = (await h.CreateUserAsync(root, "alice", groups: ["rates"])).GetProperty("id").GetString()!;
        var manager = h.Service<Qodalis.Cli.Plugin.Users.Services.IApiTokenManager>();
        var host = (await manager.CreateAsync(id, new Qodalis.Cli.Plugin.Users.Services.ApiTokenCreateOptions
        {
            Name = "site", Audience = Qodalis.Cli.Plugin.Users.Models.ApiTokenAudience.Host, Permissions = ["rates:read"],
        })).Token;
        // alice lacks server:use, her host token still passes the host's guard
        Assert.Equal(200, (int)(await h.GetAsync("/host/rates", host)).StatusCode);
        // a cli token scoped without the access permission is refused everywhere
        var cli = (await manager.CreateAsync(id, new Qodalis.Cli.Plugin.Users.Services.ApiTokenCreateOptions { Name = "ci", Permissions = ["commands:execute"] })).Token;
        await AssertRefusedAsync(await h.GetAsync("commands", cli));
    }

    [Fact]
    public async Task R6_OpenEventsAndLogsSockets_CloseWith4401WhenAccessIsLost()
    {
        await using var h = await UsersTestHost.StartAsync(
            o => { },
            configureCli: cli => cli.ServerOptions.Shell.SessionCheckInterval = TimeSpan.FromMilliseconds(100),
            realEventSockets: true);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute", "logs:read");
        await using var events = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/events?ticket=" + await h.TicketAsync(plain));
        await using var logs = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/logs?ticket=" + await h.TicketAsync(plain));
        await using var rootEvents = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/events?ticket=" + await h.TicketAsync(root));
        h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>().ServerAccessPermission = "server:use";
        Assert.Equal((4401, "permission removed"), await events.ClosedAsync(10000));
        Assert.Equal((4401, "permission removed"), await logs.ClosedAsync(10000));
        Assert.False(rootEvents.Closed.IsCompleted);
    }

    [Fact]
    public async Task R7_AdminMembersAlwaysPass_AndASettingTheCallerLacksIsRefused()
    {
        await using var h = await Start(permission: null);
        var root = await h.RootTokenAsync();
        // admin group stripped of every permission: membership alone gives access
        await h.CreateUserAsync(root, "boss", "pass1234", ["admin"]);
        var boss = (await h.LoginAsync("boss", "pass1234")).Token;
        var options = h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>();
        options.ServerAccessPermission = "nobody:holds";
        Assert.Equal(200, (int)(await h.GetAsync("commands", boss)).StatusCode);
        Assert.True((await ReadJsonAsync(await h.GetAsync("auth/me", boss))).GetProperty("serverAccess").GetBoolean());

        // naming a permission the caller does not hold is refused; their own is accepted; empty always
        options.ServerAccessPermission = null;
        await h.CreateGroupAsync(root, "cfg", "config:read", "config:write", "admin:access", "server:use");
        await h.CreateUserAsync(root, "cfgr", "pass1234", ["cfg"]);
        var cfgr = (await h.LoginAsync("cfgr", "pass1234")).Token;
        var refused = await h.SendAsync(HttpMethod.Patch, "config/users/serverAccess", cfgr, new { changes = new { serverAccessPermission = "other:perm" } });
        Assert.Equal(400, (int)refused.StatusCode);
        Assert.Contains("you do not hold this permission yourself", await refused.Content.ReadAsStringAsync());
        Assert.Null(options.ServerAccessPermission);
        var ok = await h.SendAsync(HttpMethod.Patch, "config/users/serverAccess", cfgr, new { changes = new { serverAccessPermission = "server:use" } });
        Assert.True((int)ok.StatusCode is 200 or 204, await ok.Content.ReadAsStringAsync());
        var cleared = await h.SendAsync(HttpMethod.Patch, "config/users/serverAccess", cfgr, new { changes = new { serverAccessPermission = "" } });
        Assert.True((int)cleared.StatusCode is 200 or 204);
    }

    [Fact]
    public void R8_APluginsSelfServiceRoutes_StayInsideThePlugin_TheHostsMayBeAnywhere()
    {
        CliBuilder NewBuilder() => (CliBuilder)Activator.CreateInstance(typeof(CliBuilder), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            null, [new ServiceCollection()], null)!;
        var plugin = NewBuilder();
        Assert.Throws<ArgumentException>(() => plugin.AddPluginSelfServiceRoute("GET", "/api/v1/qcli/commands"));
        Assert.Throws<ArgumentException>(() => plugin.AddPluginSelfServiceRoute("GET", "/api/v1/qcli/users/*"));
        Assert.Throws<ArgumentException>(() => plugin.AddPluginSelfServiceRoute("GET", "/api/v1/qcli/*"));
        Assert.Throws<ArgumentException>(() => plugin.AddPluginSelfServiceRoute("GET", "/api/v1/qcli"));
        Assert.Throws<ArgumentException>(() => plugin.AddPluginSelfServiceRoute("GET", "/*"));
        plugin.AddPluginSelfServiceRoute("GET", "/api/v1/qcli/myplugin/me");
        plugin.AddPluginSelfServiceRoute("DELETE", "/api/v1/qcli/myplugin/links/*");
        Assert.Equal(2, plugin.ServerOptions.SelfServiceRoutes.Count);
        // the host keeps any path under a CLI prefix
        var host = NewBuilder();
        host.AddSelfServiceRoute("GET", "/api/v1/qcli/commands");
        host.AddSelfServiceRoute("GET", "/api/v1/qcli/*");
        Assert.Equal(2, host.ServerOptions.SelfServiceRoutes.Count);
    }

    [Fact]
    public async Task R9_HeadAuthMe_AnswersLikeGetWithoutABody_AndSocketRefusalsAreBare()
    {
        await using var h = await Start(permission: null);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute", "logs:read");
        var t1 = await h.TicketAsync(plain);
        var t2 = await h.TicketAsync(plain);
        h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>().ServerAccessPermission = "server:use";

        var head = await h.SendAsync(HttpMethod.Head, "auth/me", plain);
        Assert.Equal(200, (int)head.StatusCode);
        Assert.Equal("", await head.Content.ReadAsStringAsync());

        foreach (var (path, ticket) in new[] { ("events", t1), ("logs", t2) })
        {
            var refused = await h.GetAsync($"/ws/v1/qcli/{path}?ticket={ticket}");
            Assert.Equal(403, (int)refused.StatusCode);
            Assert.Equal("", await refused.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task R10_TheConsole_IsFramedOnlyBySelf_UnlessOriginsAreAllowed()
    {
        async Task<(string? Csp, string? Xfo, string? ApiCsp)> HeadersAsync(Action<Qodalis.Cli.Plugin.Admin.Services.AdminConfig>? more)
        {
            await using var h = await UsersTestHost.StartAsync(
                o => o.ProtectServer = false,
                configureCli: cli => cli.AddAdmin(a => { a.Username = "admin"; a.Password = "admin-pass"; a.JwtSecret = "server-access-test-secret-that-is-long-enough"; more?.Invoke(a); }),
                configureApp: app => app.UseQodalisAdmin());
            var page = await h.GetAsync("/qcli/admin/");
            var api = await h.GetAsync("capabilities");
            page.Headers.TryGetValues("Content-Security-Policy", out var csp);
            page.Headers.TryGetValues("X-Frame-Options", out var xfo);
            api.Headers.TryGetValues("Content-Security-Policy", out var apiCsp);
            return (csp?.SingleOrDefault(), xfo?.SingleOrDefault(), apiCsp?.SingleOrDefault());
        }

        var def = await HeadersAsync(null);
        Assert.Equal("frame-ancestors 'self'", def.Csp);
        Assert.Equal("SAMEORIGIN", def.Xfo);
        Assert.Null(def.ApiCsp);
        var allowed = await HeadersAsync(a => a.AllowFraming = ["https://portal.example"]);
        Assert.Equal("frame-ancestors 'self' https://portal.example", allowed.Csp);
        Assert.Null(allowed.Xfo);
    }

    [Fact]
    public async Task R11_TheShellSocket_Closes4403AtUpgrade_And4401OnLoss()
    {
        await using var h = await UsersTestHost.StartAsync(
            o => { },
            configureCli: cli => cli.EnableShell(o => { o.Shell = "/bin/sh"; o.SessionCheckInterval = TimeSpan.FromMilliseconds(200); }));
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "shell:execute");
        var denied = await h.TicketAsync(plain);
        var held = await h.TicketAsync(plain);
        const string Path = "/ws/v1/qcli/shell";

        // open before the option is set, then lose access while open: 4401
        var open = await ShellTestClient.ConnectAsync(h.Host, $"{Path}?ticket={held}");
        await ShellTestClient.ExpectReadyAsync(open);
        var options = h.Service<Qodalis.Cli.Plugin.Users.UsersModuleOptions>();
        options.ServerAccessPermission = "server:use";
        // (the option is set directly, so the principal cache of the users plugin, 10 s, is what delays the loss)
        Assert.Equal(4401, (await ShellTestClient.ReadUntilCloseAsync(open, 40000)).Code);

        // opening without access: 4403 at the upgrade
        var close = await ShellTestClient.CloseOfAsync(h.Host, $"{Path}?ticket={denied}");
        Assert.Equal(4403, close.Code);
        Assert.Equal(Message, close.Reason);
    }
}
