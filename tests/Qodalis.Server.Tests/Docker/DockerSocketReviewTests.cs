using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The review fixes of the exec socket and the operation log: docker:exec in the socket itself (H1), the cap on a client
/// message (L2) and on <c>user</c>, cross-site requests without a signed-in caller (M3), the log shown to a caller who is
/// not signed in only under allowUnprotected (M2) and the hidden ids refreshed while following events (L10).
/// </summary>
public sealed class DockerSocketReviewTests
{
    private const string Path = "/ws/v1/qd/docker/exec";

    private static Task<WsSession> Open(DockerHarness h, string query, string? origin = null) =>
        WsSession.OpenAsync(h.Users.Host, $"{Path}?{query}", origin);

    // ---- H1 ----

    private sealed class RecordingSocket : WebSocket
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

    [Fact]
    public async Task H1_TheSocketItself_RefusesAPrincipalWithoutDockerExec_WhateverTheHookDid()
    {
        await using var h = await DockerHarness.StartAsync();
        var context = new DefaultHttpContext { RequestServices = h.Services };
        context.Request.QueryString = new QueryString("?container=web");
        var socket = new RecordingSocket();
        var connection = new QdPluginSocketConnection(context, socket, new QdPrincipal("u1", "reader", ["docker:read", "docker:manage", "docker:admin"], "s1"));
        await DockerExecSocket.HandleAsync(connection).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((4403, "forbidden"), ((int?)socket.ClosedWith, socket.ClosedReason));
        Assert.Empty(h.Engine.Requests);
    }

    [Fact]
    public async Task H1_OnAServerThatIsNotProtected_ATicketedUserWithoutDockerExecGetsNoShell()
    {
        await using var h = await DockerHarness.StartAsync();
        var root = await h.Users.RootTokenAsync();
        var reader = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read", "docker:admin");
        await using var s = await Open(h, $"container=web&ticket={await h.Users.TicketAsync(reader)}");
        Assert.Equal((4403, "forbidden"), await s.ClosedAsync());
        Assert.Empty(s.Messages);
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
    }

    // ---- L2 and user ----

    [Fact]
    public async Task L2_AClientMessageOverOneMegabyte_ClosesTheSocketWith1009()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await Open(h, "container=web");
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        await s.SendAsync(new { type = "stdin", data = new string('a', 1024 * 1024 + 4096) });
        var close = await s.ClosedAsync();
        Assert.Equal(1009, close.Code);
        Assert.DoesNotContain(h.Engine.Stdin, x => x.Length > 1000);
    }

    [Fact]
    public async Task TheUserParameter_IsCappedAt256Characters()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await Open(h, "container=web&user=" + new string('u', 257));
        Assert.Equal((1000, "error"), await s.ClosedAsync());
        Assert.Equal("user must be a string", Assert.Single(s.Messages).GetProperty("message").GetString());
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
        await using var ok = await Open(h, "container=web&user=" + new string('u', 256));
        await ok.UntilAsync(m => WsSession.Type(m) == "ready");
    }

    // ---- M3 ----

    [Theory]
    [InlineData("http://localhost", "localhost", false)]
    [InlineData("http://LOCALHOST:80", "localhost", false)]
    [InlineData("http://localhost:3000", "localhost:3000", false)]
    [InlineData("http://localhost:3000", "localhost", true)]
    [InlineData("https://evil.example", "localhost", true)]
    [InlineData("null", "localhost", true)]
    [InlineData("", "localhost", true)]
    [InlineData(null, "localhost", false)]
    public void M3_IsCrossSite_ComparesTheOriginsHostAndPortWithTheHostHeader(string? origin, string host, bool expected) =>
        Assert.Equal(expected, DockerCrossSite.IsCrossSite(origin, host));

    [Fact]
    public async Task M3_TheExecSocket_RefusesACrossSiteOriginWithoutASignedInCaller_4403()
    {
        await using var h = await DockerHarness.StartAsync();
        // the server refuses the upgrade itself now (HTTP 403, contract 3A.4 and 23); the plugin's own check stays as a second line
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Open(h, "container=web", "https://evil.example"));
        Assert.Contains("403", refused.Message);
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
        // the same site and an absent Origin pass
        await using var same = await Open(h, "container=web", "http://localhost");
        await same.UntilAsync(m => WsSession.Type(m) == "ready");
        await using var none = await Open(h, "container=web");
        await none.UntilAsync(m => WsSession.Type(m) == "ready");
    }

    private static async Task<(int Status, string Body)> SendAsync(DockerHarness h, HttpMethod method, string path, string? origin, string? bearer = null)
    {
        var req = new HttpRequestMessage(method, DockerHarness.Api + path);
        if (origin != null) req.Headers.Add("Origin", origin);
        if (bearer != null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        var res = await h.Client.SendAsync(req);
        return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task M3_ARouteThatChangesSomething_IsRefusedWith403ForACrossSiteOrigin_ReadsAndAbsentOriginsPass()
    {
        await using var h = await DockerHarness.StartAsync();
        var (status, body) = await SendAsync(h, HttpMethod.Post, "/containers/web/restart", "https://evil.example");
        Assert.Equal(403, status);
        Assert.Equal("""{"error":"cross-site requests are refused"}""", body);
        Assert.Equal(403, (await SendAsync(h, HttpMethod.Delete, "/admin/volumes/old_data", "https://evil.example")).Status);
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
        Assert.Empty((await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")));
        // reads, the same site and no Origin pass
        Assert.Equal(200, (await SendAsync(h, HttpMethod.Get, "/containers", "https://evil.example")).Status);
        Assert.Equal(200, (await SendAsync(h, HttpMethod.Post, "/containers/web/restart", "http://localhost")).Status);
        Assert.Equal(200, (await SendAsync(h, HttpMethod.Post, "/containers/web/restart", null)).Status);
    }

    [Fact]
    public async Task M3_ASignedInCaller_IsNotAffected()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true });
        var token = await h.Users.UserWithPermissionsAsync(await h.Users.RootTokenAsync(), "ops", "commands:execute", "docker:read", "docker:manage");
        Assert.Equal(200, (await SendAsync(h, HttpMethod.Post, "/containers/web/restart", "https://evil.example", token)).Status);
    }

    // ---- M2 ----

    [Fact]
    public async Task M2_ANullPrincipalGetsTheFullLog_OnlyWhenAllowUnprotectedIsOn()
    {
        await using var h = await DockerHarness.StartAsync();
        var e = new QdEvent
        {
            Type = DockerService.OperationEvent,
            Data = new Dictionary<string, object?> { ["kind"] = "stack-up", ["log"] = new[] { "secret" }, ["message"] = "m" },
        };
        Assert.Same(e, h.Service.PersonalizeOperationEvent(e, null));
        h.Settings = h.Settings with { AllowUnprotected = false };
        var blank = h.Service.PersonalizeOperationEvent(e, null);
        Assert.NotSame(e, blank);
        Assert.Empty((string[])blank.Data["log"]!);
        Assert.False(blank.Data.ContainsKey("message"));
        // a signed-in admin is unaffected, a reader is blanked
        Assert.Same(e, h.Service.PersonalizeOperationEvent(e, new QdPrincipal("a", "a", ["docker:admin"], "s")));
        Assert.NotSame(e, h.Service.PersonalizeOperationEvent(e, new QdPrincipal("r", "r", ["docker:read"], "s")));
    }

    [Fact]
    public async Task M2_RestShownTo_ACallerWithoutSignInSeesTheLogOnlyUnderAllowUnprotected()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        var id = (await api.Post("/admin/stacks/analytics/up", new { }))["operation"]!["id"]!.ToString();
        await DockerApi.UntilAsync(async () => (await api.Get($"/operations/{id}"))["operation"]!["state"]!.ToString() != "running", 10000);
        Assert.NotEmpty((await api.Get($"/operations/{id}"))["operation"]!["log"]!.AsArray());
        var anonymousAdmin = DockerCaller.Of(null);
        Assert.NotEmpty(h.Service.Operation(id, anonymousAdmin).Operation.Log);
        h.Settings = h.Settings with { AllowUnprotected = false };
        var shown = h.Service.Operation(id, anonymousAdmin).Operation;
        Assert.Empty(shown.Log);
        Assert.Null(shown.Message);
        Assert.Empty(h.Service.Operations(anonymousAdmin).Operations.First(o => o.Id == id).Log);
        // a signed-in admin still sees it
        Assert.NotEmpty(h.Service.Operation(id, new DockerCaller("a", true, true)).Operation.Log);
    }

    // ---- L10 ----

    [Fact]
    public async Task L10_AHiddenContainerCreatedWhileFollowing_DoesNotLeakItsLaterEvents()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = x => x with { Hide = ["ghost"] } });
        var seen = new List<DockerEvent>();
        using var cts = new CancellationTokenSource();
        var follow = h.Service.FollowEventsAsync(null, 1, events => { lock (seen) seen.AddRange(events); }, cts.Token);
        const string ghost = "ee11ee11ee11ee11ee11ee11ee11ee11";
        // the follower may register just after its request is seen: push probes until one shows
        await DockerHarness.UntilAsync(() =>
        {
            h.Engine.PushEvent(new { Type = "container", Action = "start", Actor = new { ID = "abc123abc123abc123", Attributes = new { name = "probe" } }, time = 1796000000 });
            Thread.Sleep(50);
            lock (seen) return seen.Any(e => e.Name == "probe");
        }, 5000);
        h.Engine.PushEvent(new { Type = "container", Action = "create", Actor = new { ID = ghost, Attributes = new Dictionary<string, string> { ["name"] = "ghost" } }, time = 1796000001 });
        h.Engine.PushEvent(new { Type = "network", Action = "connect", Actor = new { ID = "n1", Attributes = new Dictionary<string, string> { ["container"] = ghost, ["name"] = "bridge" } }, time = 1796000002 });
        h.Engine.PushEvent(new { Type = "container", Action = "start", Actor = new { ID = "abc123abc123abc123", Attributes = new { name = "sentinel" } }, time = 1796000003 });
        await DockerHarness.UntilAsync(() => { lock (seen) return seen.Any(e => e.Name == "sentinel"); }, 5000);
        cts.Cancel();
        await follow.WaitAsync(TimeSpan.FromSeconds(5));
        lock (seen)
        {
            Assert.DoesNotContain(seen, e => e.Name == "ghost" || e.Attributes.GetValueOrDefault("container") == ghost);
        }
    }
}
