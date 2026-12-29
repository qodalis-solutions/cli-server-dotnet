using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Qodalis.Server.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The review fixes of the plugin sockets and the interfaces plugins implement (H1, H2, L8, L9, personalizers).</summary>
public sealed class PluginSocketsReviewTests
{
    private const string Echo = "/ws/v1/qd/demo/echo";

    // ---- H1 ----

    [Fact]
    public async Task H1_OnAServerThatIsNotProtected_ATicketedCallerWithoutTheSocketsPermissionIs4403()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = false, configureQd: qd => qd.AddSocket(new QdPluginSocket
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

    private sealed class StrippingBridge(QdPrincipal current) : IQdAuthBridge
    {
        public Task<QdAuthLogin> LoginAsync(HttpContext context, string username, string password) => throw new NotSupportedException();
        public Task<QdPrincipal?> AuthenticateAsync(HttpContext context) => throw new NotSupportedException();
        public Task LogoutAsync(HttpContext context, string token) => throw new NotSupportedException();
        public Task<QdPrincipal?> RevalidateAsync(QdPrincipal principal, bool touch) => Task.FromResult<QdPrincipal?>(current);
    }

    [Fact]
    public async Task H2_APrincipalAuthenticatedByAnAdapter_NoSessionNoToken_IsRechecked_PermissionRemoved()
    {
        var sessions = new QdPluginSocketSessions();
        var socket = new HoldSocket();
        var endpoint = new QdPluginSocket
        {
            Path = Echo,
            Permission = "demo:use",
            Handle = async c =>
            {
                try { await Task.Delay(Timeout.Infinite, c.Ended); } catch (OperationCanceledException) { }
            },
        };
        // an adapter's principal: neither a session nor a token
        var before = new QdPrincipal("u1", "alice", ["demo:use"]);
        Assert.False(SessionBoundSockets.IsBound(before));
        var connection = new QdPluginSocketConnection(new DefaultHttpContext(), socket, before);
        await sessions.RunAsync(endpoint, connection, new StrippingBridge(new QdPrincipal("u1", "alice", [])), TimeSpan.FromMilliseconds(50))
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
    [InlineData("/ws/v1/qd/x")]
    [InlineData("/ws/qd/x")]
    public void L9_AddRoutePermission_RefusesAWebSocketPath_Clearly(string path)
    {
        var qd = new QdBuilder(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        var ex = Assert.Throws<ArgumentException>(() => qd.AddRoutePermission(path, "x:read"));
        Assert.Contains("invalid route permission", ex.Message);
    }

    // ---- personalizer that throws ----

    [Fact]
    public async Task APersonalizerThatThrows_SkipsThatSocket_NeverFallsBackToTheRawEvent()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = false, realEventSockets: true, configureQd: qd => qd.AddEventsOnce("test", e => e
            .Add("test:secret", "secret", "Test", audience: QdEventAudienceSpec.Authenticated, schema: QdEventPolicy.Fields("log"), publishable: true)
            .Add("test:public", "public", "Test", audience: QdEventAudienceSpec.Authenticated, publishable: true)));
        var manager = h.Host.Services.GetRequiredService<IQdEventSocketManager>();
        manager.SetPersonalizer("test:secret", (e, _) => throw new InvalidOperationException("boom"));
        // An unprotected server with a sign-in still wants a ticket on the events socket
        var root = await h.RootTokenAsync();
        await using var socket = await WsSession.OpenAsync(h.Host, $"/ws/v1/qd/events?ticket={await h.TicketAsync(root)}");
        // The upgrade is answered before the server registers the connection: an event published in between is not for this socket, so wait for the greeting (sent once it is registered)
        await socket.UntilAsync(m => WsSession.Type(m) == "connected");
        var bus = h.Host.Services.GetRequiredService<IQdEventBus>();
        await bus.PublishAsync("test:secret", new { log = "top secret" });
        await bus.PublishAsync("test:public", new { });
        await socket.UntilAsync(m => WsSession.Type(m) == "test:public");
        Assert.DoesNotContain(socket.Messages, m => WsSession.Type(m) == "test:secret");
    }
}
