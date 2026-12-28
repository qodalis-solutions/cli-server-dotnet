using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Qodalis.Cli.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The review fixes of the plugin sockets and the interfaces plugins implement (H1, H2, L8, L9, personalizers).</summary>
public sealed class PluginSocketsReviewTests
{
    private const string Echo = "/ws/v1/qcli/demo/echo";

    // ---- H1 ----

    [Fact]
    public async Task H1_OnAServerThatIsNotProtected_ATicketedCallerWithoutTheSocketsPermissionIs4403()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = false, configureCli: cli => cli.AddSocket(new CliPluginSocket
        {
            Path = Echo,
            Permission = "demo:use",
            Handle = c => c.SendTextAsync($"{{\"hello\":\"{c.Principal?.UserName ?? "anonymous"}\"}}"),
        }));
        var root = await h.RootTokenAsync();
        var plain = await h.UserWithPermissionsAsync(root, "plain", "commands:execute");
        var allowed = await h.UserWithPermissionsAsync(root, "allowed", "commands:execute", "demo:use");

        await using (var denied = await WsSession.OpenAsync(h.Host, Echo + "?ticket=" + await h.TicketAsync(plain)))
        {
            Assert.Equal((4403, "forbidden"), await denied.ClosedAsync());
            Assert.Empty(denied.Messages);
        }
        await using (var ok = await WsSession.OpenAsync(h.Host, Echo + "?ticket=" + await h.TicketAsync(allowed)))
            Assert.Equal("{\"hello\":\"allowed\"}", (await ok.UntilAsync(_ => true)).GetRawText());
        // no ticket: an anonymous caller of an unprotected server is still served
        await using var anon = await WsSession.OpenAsync(h.Host, Echo);
        Assert.Equal("{\"hello\":\"anonymous\"}", (await anon.UntilAsync(_ => true)).GetRawText());
    }

    // ---- H2 ----

    private sealed class HoldSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        public WebSocketCloseStatus? ClosedWith { get; private set; }
        public string? ClosedReason { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => ClosedWith;
        public override string? CloseStatusDescription => ClosedReason;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => CloseOutputAsync(s, d, ct);
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct)
        {
            if (_state == WebSocketState.Open) { ClosedWith = s; ClosedReason = d; }
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override void Dispose() { }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
        public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool e, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StrippingBridge(CliPrincipal current) : ICliAuthBridge
    {
        public Task<CliAuthLogin> LoginAsync(HttpContext context, string username, string password) => throw new NotSupportedException();
        public Task<CliPrincipal?> AuthenticateAsync(HttpContext context) => throw new NotSupportedException();
        public Task LogoutAsync(HttpContext context, string token) => throw new NotSupportedException();
        public Task<CliPrincipal?> RevalidateAsync(CliPrincipal principal, bool touch) => Task.FromResult<CliPrincipal?>(current);
    }

    [Fact]
    public async Task H2_APrincipalAuthenticatedByAnAdapter_NoSessionNoToken_IsRechecked_PermissionRemoved()
    {
        var sessions = new CliPluginSocketSessions();
        var socket = new HoldSocket();
        var endpoint = new CliPluginSocket
        {
            Path = Echo,
            Permission = "demo:use",
            Handle = async c =>
            {
                try { await Task.Delay(Timeout.Infinite, c.Ended); } catch (OperationCanceledException) { }
            },
        };
        // an adapter's principal: neither a session nor a token
        var before = new CliPrincipal("u1", "alice", ["demo:use"]);
        Assert.False(SessionBoundSockets.IsBound(before));
        var connection = new CliPluginSocketConnection(new DefaultHttpContext(), socket, before);
        await sessions.RunAsync(endpoint, connection, new StrippingBridge(new CliPrincipal("u1", "alice", [])), TimeSpan.FromMilliseconds(50))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4401, (int?)socket.ClosedWith);
        Assert.Equal("permission removed", socket.ClosedReason);
    }

    // ---- L8 ----

    [Fact]
    public void L8_SessionsAndSessionHaveDefaultImplementations_ForExistingImplementers()
    {
        var sessions = typeof(ICliOutput).GetProperty(nameof(ICliOutput.Sessions))!.GetMethod!;
        var session = typeof(ICliOutput).GetMethod(nameof(ICliOutput.Session))!;
        Assert.False(sessions.IsAbstract);
        Assert.False(session.IsAbstract);
        // the others stay abstract
        Assert.True(typeof(ICliOutput).GetMethod(nameof(ICliOutput.Text))!.IsAbstract);
    }

    // ---- L9 ----

    [Theory]
    [InlineData("/ws/v1/qcli/x")]
    [InlineData("/ws/qcli/x")]
    public void L9_AddRoutePermission_RefusesAWebSocketPath_Clearly(string path)
    {
        var cli = new CliBuilder(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        var ex = Assert.Throws<ArgumentException>(() => cli.AddRoutePermission(path, "x:read"));
        Assert.Contains("invalid route permission", ex.Message);
    }

    // ---- personalizer that throws ----

    [Fact]
    public async Task APersonalizerThatThrows_SkipsThatSocket_NeverFallsBackToTheRawEvent()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = false, realEventSockets: true, configureCli: cli => cli.AddEventsOnce("test", e => e
            .Add("test:secret", "secret", "Test", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields("log"), publishable: true)
            .Add("test:public", "public", "Test", audience: CliEventAudienceSpec.Authenticated, publishable: true)));
        var manager = h.Host.Services.GetRequiredService<ICliEventSocketManager>();
        manager.SetPersonalizer("test:secret", (e, _) => throw new InvalidOperationException("boom"));
        // An unprotected server with a sign-in still wants a ticket on the events socket
        var root = await h.RootTokenAsync();
        await using var socket = await WsSession.OpenAsync(h.Host, $"/ws/v1/qcli/events?ticket={await h.TicketAsync(root)}");
        // The upgrade is answered before the server registers the connection: an event published in between is not for this socket, so wait for the greeting (sent once it is registered)
        await socket.UntilAsync(m => WsSession.Type(m) == "connected");
        var bus = h.Host.Services.GetRequiredService<ICliEventBus>();
        await bus.PublishAsync("test:secret", new { log = "top secret" });
        await bus.PublishAsync("test:public", new { });
        await socket.UntilAsync(m => WsSession.Type(m) == "test:public");
        Assert.DoesNotContain(socket.Messages, m => WsSession.Type(m) == "test:secret");
    }
}
