using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The events sockets (contract 3A.4): audience through the declaration, wire fields, protocol v2, bounded queues and limits.</summary>
public class EventSocketTests
{
    private static readonly (string, Action<Qodalis.Server.Events.QdEventCatalogBuilder>) Jobs = (Qodalis.Server.Plugin.Jobs.JobsEvents.Source, Qodalis.Server.Plugin.Jobs.JobsEvents.Declare);

    private static QdPrincipal Person(string id, params string[] permissions) => new(id, id, permissions);

    private static async Task<List<string>> UntilAsync(ScriptedSocket socket, Func<List<string>, bool> done)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!done(socket.Sent.ToList()))
        {
            if (DateTime.UtcNow > end) Assert.Fail("not reached: " + string.Join(" | ", socket.Sent));
            await Task.Delay(5);
        }
        return socket.Sent.ToList();
    }

    [Fact]
    public async Task ARawBroadcast_ReachesOnlyThePeopleTheDeclarationAllows_AndAnUndeclaredTypeReachesNobody()
    {
        var (manager, rawBus) = EventTestBuses.SocketsWith(new QdServerOptions { RequireAuthentication = true }, Jobs);
        using var _m = manager;
        // the raw path is not the server (source core): a type another plugin declares goes through it only when the host trusts it
        rawBus.Trust(Qodalis.Server.Abstractions.Events.QdEventPublishOptions.RawBroadcastSource, ["job:completed"]);
        var reader = new ScriptedSocket();
        var plain = new ScriptedSocket();
        using var cts = new CancellationTokenSource();
        var c1 = manager.HandleConnectionAsync(reader, cts.Token, "x", Person("r", "jobs:read"));
        var c2 = manager.HandleConnectionAsync(plain, cts.Token, "x", Person("p", "files:read"));
        await UntilAsync(reader, s => s.Count == 1);
        await UntilAsync(plain, s => s.Count == 1);

        // the legacy raw path: the bus applies the declaration (jobs:read), and a type nobody declared is internal
        await manager.BroadcastMessageAsync("""{"type":"job:completed","jobId":"j","secret":"x"}""");
        await manager.BroadcastMessageAsync("""{"type":"made:up","jobId":"j"}""");

        var got = await UntilAsync(reader, s => s.Count == 2);
        Assert.Contains("\"jobId\":\"j\"", got[1]);
        Assert.DoesNotContain("secret", got[1]); // only the schema's fields leave
        await Task.Delay(50);
        Assert.Single(plain.Sent);
        Assert.Equal(2, reader.Sent.Count);
        cts.Cancel();
        await Task.WhenAll(c1, c2);
    }

    [Fact]
    public async Task ProtocolV2_SaysHello_SubscribesAndGetsEventFramesForItsSubscriptionsOnly()
    {
        var (manager, bus) = EventTestBuses.SocketsWith(null, Jobs);
        using var _m = manager;
        var socket = new ScriptedSocket();
        using var cts = new CancellationTokenSource();
        var connection = manager.HandleConnectionAsync(socket, cts.Token, "x", null, 2);
        var hello = JsonDocument.Parse((await UntilAsync(socket, s => s.Count == 1))[0]).RootElement;
        Assert.Equal(("hello", 2), (hello.GetProperty("op").GetString(), hello.GetProperty("v").GetInt32()));
        Assert.Equal(32, hello.GetProperty("limits").GetProperty("subscriptions").GetInt32());

        await bus.PublishAsync("job:started", new { jobId = "j" }); // no subscription yet: nothing is sent
        socket.Receive("""{"op":"subscribe","id":"s1","patterns":["job:c*"]}"""); // bad pattern
        socket.Receive("""{"op":"subscribe","id":"s1","patterns":["job:*"]}""");
        var frames = await UntilAsync(socket, s => s.Count == 3);
        Assert.Contains("bad_pattern", frames[1]);
        Assert.Contains("\"op\":\"subscribed\"", frames[2]);

        await bus.PublishAsync("job:completed", new { jobId = "j", duration = 5L });
        await bus.PublishAsync("other:thing");
        var all = await UntilAsync(socket, s => s.Count == 4);
        var frame = JsonDocument.Parse(all[3]).RootElement;
        Assert.Equal("event", frame.GetProperty("op").GetString());
        Assert.Equal("s1", frame.GetProperty("subs")[0].GetString());
        var ev = frame.GetProperty("event");
        Assert.Equal(("job:completed", "core"), (ev.GetProperty("type").GetString(), ev.GetProperty("source").GetString()));
        Assert.Equal("j", ev.GetProperty("data").GetProperty("jobId").GetString());
        await Task.Delay(30);
        Assert.Equal(4, socket.Sent.Count);
        cts.Cancel();
        await connection;
    }

    [Fact]
    public async Task ASocketThatDoesNotDrain_IsBounded_TheEventsAreDroppedAndTheSocketTold()
    {
        var options = new QdServerOptions();
        options.Sockets.QueueEvents = 5;
        var (manager, bus) = EventTestBuses.SocketsWith(options, Jobs);
        using var _m = manager;
        var socket = new ScriptedSocket { Gate = new TaskCompletionSource() };
        using var cts = new CancellationTokenSource();
        var connection = manager.HandleConnectionAsync(socket, cts.Token, "x", null, 2);
        socket.Receive("""{"op":"subscribe","id":"a","patterns":["*"]}""");
        for (var i = 0; i < 400 && manager.GetClients().SingleOrDefault()?.Subscriptions.Count != 1; i++) await Task.Delay(25); // hello and subscribed are held by the gate

        var started = DateTime.UtcNow;
        for (var i = 0; i < 50; i++) await bus.PublishAsync("job:started", new { jobId = "j" + i });
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2), "a publisher never waits for a slow socket");
        Assert.True(manager.GetClients().Single().Dropped >= 40);

        socket.Gate.SetResult();
        var sent = await UntilAsync(socket, s => s.Any(m => m.Contains("\"op\":\"lagged\"")));
        Assert.Contains(sent, m => m.Contains("\"op\":\"lagged\""));
        cts.Cancel();
        await connection;
    }

    [Fact]
    public async Task TheEventNumbers_CountTheFramesQueuedForSocketsAndTheOnesDropped()
    {
        var options = new QdServerOptions();
        options.Sockets.QueueEvents = 5;
        var (manager, bus) = EventTestBuses.SocketsWith(options, Jobs);
        using var _m = manager;
        var socket = new ScriptedSocket { Gate = new TaskCompletionSource() };
        using var cts = new CancellationTokenSource();
        var connection = manager.HandleConnectionAsync(socket, cts.Token, "x", null, 2);
        socket.Receive("""{"op":"subscribe","id":"a","patterns":["*"]}""");
        for (var i = 0; i < 400 && manager.GetClients().SingleOrDefault()?.Subscriptions.Count != 1; i++) await Task.Delay(25);
        for (var i = 0; i < 50; i++) await bus.PublishAsync("job:started", new { jobId = "j" + i });
        var stats = bus.Stats!;
        // the control frames (hello, subscribed) are not events; every event is queued or dropped
        Assert.Equal(50, stats.SocketsSent + stats.SocketsDropped);
        Assert.True(stats.SocketsDropped >= 40 && stats.SocketsSent >= 1);
        Assert.Equal(manager.GetClients().Single().Dropped, stats.SocketsDropped);
        socket.Gate.SetResult();
        cts.Cancel();
        await connection;
    }

    [Fact]
    public async Task MoreThan20FramesIn10Seconds_CloseTheSocketWith4408()
    {
        var (manager, _) = EventTestBuses.SocketsWith(null, Jobs);
        using var _m = manager;
        var socket = new ScriptedSocket();
        using var cts = new CancellationTokenSource();
        var connection = manager.HandleConnectionAsync(socket, cts.Token, "x", null, 2);
        for (var i = 0; i < 25; i++) socket.Receive("""{"op":"ping"}""");
        await connection.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((WebSocketCloseStatus)4408, socket.SentCloseStatus);
    }

    [Fact]
    public void TheSocketLimits_AreTwentyPerUser_And1000InAll()
    {
        var options = new QdServerOptions();
        var (manager, _) = EventTestBuses.SocketsWith(options, Jobs);
        using var _m = manager;
        Assert.True(manager.CanAccept(Person("u")));
        Assert.True(manager.CanAccept(null));
        Assert.Equal((20, 1000), (options.Sockets.PerUser, options.Sockets.Total));
    }

    [Fact]
    public async Task ManySocketsConnectingAtOnce_NeverGoPastThePerUserLimit()
    {
        var options = new QdServerOptions();
        options.Sockets.PerUser = 3;
        var (manager, _) = EventTestBuses.SocketsWith(options, Jobs);
        using var _m = manager;
        using var cts = new CancellationTokenSource();
        var sockets = Enumerable.Range(0, 12).Select(_ => new ScriptedSocket()).ToList();
        var connections = sockets.Select(s => Task.Run(() => manager.HandleConnectionAsync(s, cts.Token, "x", Person("same")))).ToList();
        // wait for the refusals themselves (9 of 12), not for a margin of time
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (sockets.Count(s => s.SentCloseStatus == WebSocketCloseStatus.PolicyViolation) < 9 && DateTime.UtcNow < deadline) await Task.Delay(10);
        await Task.Delay(50); // and a moment in which a tenth refusal, or a wrong admission, would show
        var accepted = sockets.Count(s => s.SentCloseStatus != WebSocketCloseStatus.PolicyViolation);
        cts.Cancel();
        await Task.WhenAll(connections);
        Assert.Equal(3, accepted);
    }

    /// <summary>A socket a test drives: frames it receives are queued by <see cref="Receive"/>, what the server sends is listed, and a <see cref="Gate"/> can hold the sends.</summary>
    private sealed class SwitchBridge : IQdAuthBridge
    {
        public volatile QdPrincipal? Current;
        public TimeSpan Delay { get; set; }
        public Task<QdAuthLogin> LoginAsync(Microsoft.AspNetCore.Http.HttpContext context, string username, string password) => throw new NotSupportedException();
        public Task<QdPrincipal?> AuthenticateAsync(Microsoft.AspNetCore.Http.HttpContext context) => throw new NotSupportedException();
        public Task LogoutAsync(Microsoft.AspNetCore.Http.HttpContext context, string token) => throw new NotSupportedException();
        public async Task<QdPrincipal?> RevalidateAsync(QdPrincipal principal, bool touch)
        {
            var seen = Current;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
            return seen;
        }
    }

    private static (Qodalis.Server.Services.QdEventSocketManager Manager, Qodalis.Server.Services.QdEventBus Bus) WithBridge(SwitchBridge bridge)
    {
        var catalog = new Qodalis.Server.Events.QdEventCatalog();
        var builder = new Qodalis.Server.Events.QdEventCatalogBuilder();
        Jobs.Item2(builder);
        catalog.Add("jobs", builder.Entries);
        var users = new Qodalis.Server.Events.QdEventCatalogBuilder();
        users.Add("user:updated", "u", "Users", audience: QdEventAudienceSpec.WithPermission("users:read"), schema: QdEventPolicy.Fields("userId"));
        catalog.Add("users", users.Entries);
        var bus = new Qodalis.Server.Services.QdEventBus(null, null, new Qodalis.Server.Services.QdEventBusOptions { Catalog = () => catalog });
        var services = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IQdAuthBridge>(new Microsoft.Extensions.DependencyInjection.ServiceCollection(), bridge));
        return (new Qodalis.Server.Services.QdEventSocketManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<Qodalis.Server.Services.QdEventSocketManager>.Instance, bus, new QdServerOptions { RequireAuthentication = true }, catalog, services), bus);
    }

    [Fact]
    public async Task ASocketWhoseUserWasDisabled_IsClosedAtOnce_WhenTheEventArrives_NotAtTheNextSweep()
    {
        var bridge = new SwitchBridge { Current = Person("u1", "jobs:read") };
        var (manager, bus) = WithBridge(bridge);
        using var _m = manager;
        var socket = new ScriptedSocket();
        using var cts = new CancellationTokenSource();
        var connection = manager.HandleConnectionAsync(socket, cts.Token, "x", Person("u1", "jobs:read"));
        await UntilAsync(socket, s => s.Count == 1);
        bridge.Current = null; // disabled or deleted, on this copy or another
        await bus.PublishAsync("user:updated", new { userId = "u1" });
        await connection.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((WebSocketCloseStatus)4401, socket.SentCloseStatus);
    }

    [Fact]
    public async Task RevalidationsOfOneSocket_RunOneAtATime_AndTheNewestAnswerWins()
    {
        var bridge = new SwitchBridge { Current = Person("u1", "jobs:read"), Delay = TimeSpan.FromMilliseconds(200) };
        var (manager, bus) = WithBridge(bridge);
        using var _m = manager;
        var socket = new ScriptedSocket();
        using var cts = new CancellationTokenSource();
        var connection = manager.HandleConnectionAsync(socket, cts.Token, "x", Person("u1", "jobs:read"));
        await UntilAsync(socket, s => s.Count == 1);
        // the first revalidation reads the old permission and finishes last; a change in between must not be undone by it
        var first = manager.PrincipalChangedAsync("u1");
        await Task.Delay(50);
        bridge.Current = Person("u1", "files:read");
        var second = manager.PrincipalChangedAsync("u1");
        await Task.WhenAll(first, second);
        await bus.PublishAsync("job:completed", new { jobId = "j" });
        await Task.Delay(100);
        Assert.Single(socket.Sent); // only the hello: the person lost jobs:read and the old answer did not bring it back
        cts.Cancel();
        await connection;
    }

    private sealed class ScriptedSocket : WebSocket
    {
        private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
        private WebSocketState _state = WebSocketState.Open;
        private readonly object _lock = new();
        private readonly List<string> _sent = [];

        public TaskCompletionSource? Gate { get; set; }
        public List<string> Sent { get { lock (_lock) return [.. _sent]; } }
        public WebSocketCloseStatus? SentCloseStatus { get; private set; }

        public void Receive(string text) => _inbound.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public override WebSocketCloseStatus? CloseStatus => SentCloseStatus;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            SentCloseStatus = closeStatus;
            _state = WebSocketState.CloseSent;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await _inbound.Reader.WaitToReadAsync(cancellationToken))
            {
                _state = WebSocketState.Closed;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, SentCloseStatus, null);
            }
            _inbound.Reader.TryRead(out var bytes);
            bytes!.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes!.Length, WebSocketMessageType.Text, true);
        }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (Gate != null) await Gate.Task.WaitAsync(cancellationToken);
            lock (_lock) _sent.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
        }
    }
}
