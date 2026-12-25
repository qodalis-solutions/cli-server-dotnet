using System.Text;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>
/// Plugins serve WebSockets (<c>CliBuilder.AddSocket</c>): both paths, the origin and ticket checks, the permission, the
/// permission re-check, the server's own paths and the plugin's own refusals (the port of the socket tests of
/// cli-server-node's <c>plugin-sockets-audit.test.ts</c>; plugins record audit entries through <c>IAuditStore</c>, so there
/// is no audit hook to test here).
/// </summary>
public sealed class PluginSocketsTests
{
    private const string Echo = "/ws/v1/qcli/demo/echo";

    private static CliPluginSocket EchoSocket(string? permission = null, string path = Echo) => new()
    {
        Path = path,
        Permission = permission,
        Handle = async c =>
        {
            await c.SendTextAsync($"{{\"hello\":\"{c.Principal?.UserName ?? "anonymous"}\"}}");
        },
    };

    private static Task<UsersTestHost> Start(Action<CliBuilder> cli, bool protect = false) =>
        UsersTestHost.StartAsync(o => o.ProtectServer = protect, configureCli: cli);

    private static async Task<string> FirstAsync(UsersTestHost h, string pathAndQuery, string? origin = null)
    {
        await using var s = await WsSession.OpenAsync(h.Host, pathAndQuery, origin);
        return (await s.UntilAsync(_ => true)).GetRawText();
    }

    private static async Task<(int? Code, string? Reason)> CloseOfAsync(UsersTestHost h, string pathAndQuery)
    {
        await using var s = await WsSession.OpenAsync(h.Host, pathAndQuery);
        return await s.ClosedAsync();
    }

    [Fact]
    public async Task ServesTheVersionedAndTheUnversionedPath_AndLeavesOtherPathsAlone()
    {
        await using var h = await Start(cli => cli.AddSocket(EchoSocket()));
        Assert.Equal("{\"hello\":\"anonymous\"}", await FirstAsync(h, Echo));
        Assert.Equal("{\"hello\":\"anonymous\"}", await FirstAsync(h, "/ws/qcli/demo/echo"));
        // the socket is closed with 1000 once the handler returns
        Assert.Equal((1000, "done"), await CloseOfAsync(h, Echo));
        Assert.Equal(404, await h.RejectedUpgradeStatusAsync("/ws/v1/qcli/demo/other"));
    }

    [Fact]
    public async Task ForeignOrigin_IsRefusedWith403_EvenWhenNoOriginsAreListed()
    {
        // contract 23: the origin rule holds for every socket, on a server that lists no origins too
        await using var h = await Start(cli => cli.AddSocket(EchoSocket()));
        Assert.Equal(403, await h.RejectedUpgradeStatusAsync(Echo, "https://evil.example"));
        Assert.Equal("{\"hello\":\"anonymous\"}", await FirstAsync(h, Echo));
    }

    [Fact]
    public async Task ForeignOrigin_IsRefusedWith403_LikeTheServersOwnSockets()
    {
        await using var h = await Start(cli => cli.SetAllowedOrigins("https://console.example").AddSocket(EchoSocket()));
        Assert.Equal(403, await h.RejectedUpgradeStatusAsync(Echo, "https://evil.example"));
        Assert.Equal("{\"hello\":\"anonymous\"}", await FirstAsync(h, Echo, "https://console.example"));
    }

    [Fact]
    public async Task AProtectedServer_NoOrBadTicket_4401_MissingPermission_4403_TheTicketIsSingleUse()
    {
        await using var h = await Start(cli => cli.AddSocket(EchoSocket("demo:use")), protect: true);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        var allowed = await h.UserWithPermissionsAsync(root, "allowed", "commands:execute", "demo:use");

        Assert.Equal((4401, "login required"), await CloseOfAsync(h, Echo));
        Assert.Equal((4401, "login required"), await CloseOfAsync(h, Echo + "?ticket=bogus"));
        Assert.Equal((4403, "forbidden"), await CloseOfAsync(h, Echo + "?ticket=" + await h.TicketAsync(plain)));
        Assert.Equal("{\"hello\":\"allowed\"}", await FirstAsync(h, "/ws/qcli/demo/echo?ticket=" + await h.TicketAsync(allowed)));
        Assert.Equal("{\"hello\":\"root\"}", await FirstAsync(h, Echo + "?ticket=" + await h.TicketAsync(root)));

        var used = await h.TicketAsync(allowed);
        Assert.Equal("{\"hello\":\"allowed\"}", await FirstAsync(h, Echo + "?ticket=" + used));
        Assert.Equal((4401, "login required"), await CloseOfAsync(h, Echo + "?ticket=" + used));
    }

    [Fact]
    public async Task ASocketWithoutPermission_OnAProtectedServer_NeedsASignedInCaller()
    {
        await using var h = await Start(cli => cli.AddSocket(EchoSocket()), protect: true);
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        Assert.Equal((4401, "login required"), await CloseOfAsync(h, Echo));
        Assert.Equal("{\"hello\":\"plain\"}", await FirstAsync(h, Echo + "?ticket=" + await h.TicketAsync(plain)));
    }

    [Fact]
    public async Task ASessionEnds_4401PermissionRemoved_WhenItsUserLosesThePermission()
    {
        await using var h = await Start(cli => cli.AddSocket(new CliPluginSocket
        {
            Path = "/ws/v1/qcli/demo/hold",
            Permission = "demo:use",
            Handle = async c =>
            {
                try { await Task.Delay(Timeout.Infinite, c.Ended); } catch (OperationCanceledException) { }
            },
        }), protect: true);
        var root = await h.RootTokenAsync();
        var allowed = await h.UserWithPermissionsAsync(root, "allowed", "commands:execute", "demo:use");
        await using var s = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/demo/hold?ticket=" + await h.TicketAsync(allowed));
        await Task.Delay(100);
        Assert.False(s.Closed.IsCompleted);

        Assert.Equal(200, (int)(await h.PutAsync("groups/allowed-group", root, new { permissions = new[] { "commands:execute" } })).StatusCode);
        Assert.Equal((4401, "permission removed"), await s.ClosedAsync(3000));
    }

    [Fact]
    public async Task ASessionEnds_4401SessionEnded_WhenItsSessionIsLoggedOut()
    {
        await using var h = await Start(cli => cli.AddSocket(new CliPluginSocket
        {
            Path = "/ws/v1/qcli/demo/hold",
            Handle = async c =>
            {
                try { await Task.Delay(Timeout.Infinite, c.Ended); } catch (OperationCanceledException) { }
            },
        }), protect: true);
        var root = await h.RootTokenAsync();
        var user = await h.UserWithPermissionsAsync(root, "someone", "commands:execute");
        await using var s = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/demo/hold?ticket=" + await h.TicketAsync(user));
        await Task.Delay(100);
        Assert.Equal(204, (int)(await h.DeleteAsync("sessions/current", user)).StatusCode);
        Assert.Equal((4401, "session ended"), await s.ClosedAsync(3000));
    }

    [Theory]
    [InlineData("events")]
    [InlineData("shell")]
    [InlineData("logs")]
    public void APlugin_CannotTakeTheServersOwnSocketPaths(string name)
    {
        var cli = new CliBuilder(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        var ex = Assert.Throws<ArgumentException>(() => cli.AddSocket(EchoSocket(path: $"/ws/v1/qcli/{name}")));
        Assert.Contains("belongs to the server", ex.Message);
        Assert.Throws<ArgumentException>(() => cli.AddSocket(EchoSocket(path: $"/ws/v1/qcli/{name.ToUpperInvariant()}")));
    }

    [Theory]
    [InlineData("/ws/qcli/demo/echo")]
    [InlineData("/ws/v1/qcli/")]
    [InlineData("/ws/v1/qcli")]
    [InlineData("/api/v1/qcli/demo")]
    [InlineData("demo")]
    public void AnInvalidPath_IsRefused(string path)
    {
        var cli = new CliBuilder(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        Assert.Contains("invalid socket path", Assert.Throws<ArgumentException>(() => cli.AddSocket(EchoSocket(path: path))).Message);
    }

    [Fact]
    public async Task APathAlreadyServed_KeepsItsFirstHandler()
    {
        await using var h = await Start(cli =>
        {
            cli.AddSocket(EchoSocket());
            cli.AddSocket(new CliPluginSocket { Path = Echo, Handle = c => c.SendTextAsync("{\"second\":true}") });
        });
        Assert.Equal("{\"hello\":\"anonymous\"}", await FirstAsync(h, Echo));
    }

    [Fact]
    public async Task ThePluginRefusesWhatIsItsOwn_WithAMessageAndANormalClose()
    {
        await using var h = await Start(cli => cli.AddSocket(new CliPluginSocket
        {
            Path = "/ws/v1/qcli/demo/refuse",
            Handle = async c =>
            {
                await c.SendTextAsync("{\"type\":\"error\",\"message\":\"nope\"}");
                await c.CloseAsync(1000, "error");
            },
        }));
        await using var s = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/demo/refuse");
        Assert.Equal((1000, "error"), await s.ClosedAsync());
        Assert.Equal("{\"type\":\"error\",\"message\":\"nope\"}", Assert.Single(s.Messages).GetRawText());
    }

    [Fact]
    public async Task AFailingHandler_ClosesTheSocketWith1011()
    {
        await using var h = await Start(cli => cli.AddSocket(new CliPluginSocket
        {
            Path = "/ws/v1/qcli/demo/boom",
            Handle = _ => throw new InvalidOperationException("boom"),
        }));
        Assert.Equal((1011, "socket error"), await CloseOfAsync(h, "/ws/v1/qcli/demo/boom"));
    }

    [Fact]
    public async Task TheHandler_ReadsTheClientsMessages_AndTheQuery()
    {
        await using var h = await Start(cli => cli.AddSocket(new CliPluginSocket
        {
            Path = "/ws/v1/qcli/demo/talk",
            Handle = async c =>
            {
                var buffer = new byte[1024];
                var result = await c.Socket.ReceiveAsync(buffer, c.Ended);
                var said = Encoding.UTF8.GetString(buffer, 0, result.Count);
                await c.SendTextAsync(System.Text.Json.JsonSerializer.Serialize(new { said, q = c.HttpContext.Request.Query["x"].ToString() }));
            },
        }));
        await using var s = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/demo/talk?x=1");
        await s.SendAsync("hi");
        var reply = await s.UntilAsync(_ => true);
        Assert.Equal(("\"hi\"", "1"), (reply.GetProperty("said").GetString(), reply.GetProperty("q").GetString()));
    }
}
