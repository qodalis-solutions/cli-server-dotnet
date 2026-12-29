using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Security;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Services;

/// <summary>
/// Holds metadata about a connected WebSocket client.
/// </summary>
public class CliWebSocketClientInfo
{
    /// <summary>Gets or sets the unique client identifier.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the ISO 8601 timestamp when the client connected.</summary>
    public string ConnectedAt { get; set; } = string.Empty;

    /// <summary>Gets or sets the client's remote address.</summary>
    public string RemoteAddress { get; set; } = string.Empty;

    /// <summary>Gets or sets the connection type (e.g., "events").</summary>
    public string Type { get; set; } = "events";

    /// <summary>The protocol version of the socket: 1 (flat messages) or 2 (subscriptions).</summary>
    public int Protocol { get; set; } = 1;

    /// <summary>Events waiting in the socket's queue.</summary>
    public int Queued { get; set; }

    /// <summary>Events dropped because the queue was full.</summary>
    public long Dropped { get; set; }

    /// <summary>Events sent to the socket.</summary>
    public long Sent { get; set; }

    /// <summary>The signed-in user's name, when known.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UserName { get; set; }

    /// <summary>The ids of a v2 socket's subscriptions.</summary>
    public List<string> Subscriptions { get; set; } = [];

    /// <summary>Gets or sets the authenticated user id, when the server is protected.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UserId { get; set; }
}

/// <summary>
/// Manages the events WebSockets (protocol v1: flat messages; v2: subscriptions). Subscribes to every event of the
/// <see cref="ICliEventBus"/> and sends each to the sockets its audience allows (<see cref="CliEventPolicy.Allows"/>), with only the fields
/// its declaration names. Every socket has a bounded queue and one writer, so events arrive in publish order and a slow client never slows
/// the publisher: over 1000 events or 4 MB queued, events are dropped and counted (a v2 socket is told with <c>lagged</c>), and a socket
/// that does not drain for 30 s is closed with 4409. Sockets authenticated with a session are bound to it
/// (see <see cref="ICliSessionBoundSockets"/>), and their permissions are read again when the account changes and every 30 s.
/// </summary>
public class CliEventSocketManager : ICliEventSocketManager
{
    /// <summary>Close code of a socket that sent too many frames.</summary>
    public const int CloseTooManyMessages = 4408;

    /// <summary>Close code of a socket that does not drain its queue.</summary>
    public const int CloseTooSlow = 4409;

    private const int MaxFrameBytes = 8 * 1024;
    private const int MaxFramesPerWindow = 20;
    private static readonly TimeSpan FrameWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Client> _clients = new();
    private readonly ILogger<CliEventSocketManager> _logger;
    private readonly CliServerOptions? _serverOptions;
    private readonly ICliEventBus? _bus;
    private readonly Qodalis.Cli.Events.CliEventStats? _stats;
    private readonly ICliEventCatalog? _catalog;
    private readonly IServiceProvider? _services;
    private ICliAuthBridge? _bridge;
    private readonly TimeProvider _time;
    private readonly string _instanceId;
    private static readonly TimeSpan SessionKickedGrace = TimeSpan.FromMilliseconds(400);
    private readonly IDisposable? _subscription;
    private readonly IDisposable[] _accountSubscriptions = [];
    private readonly ITimer _watch;
    private readonly ConcurrentDictionary<string, Func<CliEvent, CliPrincipal?, CliEvent?>> _personalizers = new();

    /// <summary>Initializes a new instance of <see cref="CliEventSocketManager"/>.</summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="eventBus">The bus whose events are sent to the sockets; none when null.</param>
    /// <param name="serverOptions">Server options: limits, and on a protected server a socket without a principal receives nothing.</param>
    /// <param name="catalog">The event catalog: the fields of an event that leave the server.</param>
    /// <param name="services">Resolves the auth bridge when needed (it depends on this manager): live permissions.</param>
    /// <param name="timeProvider">The clock of the slow-socket and refresh checks.</param>
    /// <param name="instance">This copy's id, sent in the v2 <c>hello</c>.</param>
    public CliEventSocketManager(ILogger<CliEventSocketManager> logger, ICliEventBus? eventBus = null,
        CliServerOptions? serverOptions = null, ICliEventCatalog? catalog = null, IServiceProvider? services = null,
        TimeProvider? timeProvider = null, CliServerInstance? instance = null)
    {
        _logger = logger;
        _serverOptions = serverOptions;
        _bus = eventBus;
        _catalog = catalog;
        _services = services;
        _time = timeProvider ?? TimeProvider.System;
        _instanceId = instance?.InstanceId ?? Guid.NewGuid().ToString();
        // The fan-out is what the `socket` entries of the subscribers list stand for, so it is not listed as a handler of its own
        _stats = (eventBus as CliEventBus)?.Stats;
        _subscription = eventBus is CliEventBus host ? host.SubscribeUnlisted("*", (e, _) => SendEventAsync(e)) : eventBus?.Subscribe("*", (e, _) => SendEventAsync(e));
        if (eventBus != null)
            _accountSubscriptions = [.. new[] { "user:*", "group:*", "token:*", "session:*" }.Select(p => eventBus.Subscribe(p, (e, _) => OnAccountEventAsync(e),
                new CliEventSubscribeOptions { Title = "Makes the events sockets check again who they belong to", System = true }))];
        _watch = _time.CreateTimer(_ => Watch(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private readonly object _admit = new();

    /// <summary>Revalidations that run at once: a <c>group:*</c> event touches every socket, and that must not become one burst of reads.</summary>
    private readonly SemaphoreSlim _revalidating = new(16, 16);

    private CliSocketLimits Limits => _serverOptions?.Sockets ?? new CliSocketLimits();

    /// <inheritdoc />
    public bool CanAccept(CliPrincipal? principal)
    {
        var limits = Limits;
        if (_clients.Count >= limits.Total) return false;
        return principal?.UserId == null || _clients.Values.Count(c => c.Principal?.UserId == principal.UserId) < limits.PerUser;
    }

    /// <inheritdoc />
    public Task HandleConnectionAsync(WebSocket socket, CancellationToken cancellationToken, string? remoteAddress = null,
        CliPrincipal? principal = null) => HandleConnectionAsync(socket, cancellationToken, remoteAddress, principal, 1);

    /// <inheritdoc />
    public async Task HandleConnectionAsync(WebSocket socket, CancellationToken cancellationToken, string? remoteAddress,
        CliPrincipal? principal, int protocol)
    {
        var client = new Client(Guid.NewGuid().ToString(), socket, principal, protocol, _time)
        {
            Info = new CliWebSocketClientInfo
            {
                ConnectedAt = DateTime.UtcNow.ToString("o"), RemoteAddress = remoteAddress ?? "unknown", Type = "events",
                UserId = principal?.UserId, UserName = principal?.UserName, Protocol = protocol,
            },
        };
        client.Info.Id = client.Id;
        // The limit is checked again here, with the add, under one lock: the check a caller made before is not a place (contract 22)
        bool admitted;
        lock (_admit)
        {
            admitted = CanAccept(principal);
            if (admitted) _clients.TryAdd(client.Id, client);
        }
        if (!admitted)
        {
            _logger.LogWarning("Event WebSocket client refused: the connection limit was reached while it connected");
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "too many connections", CancellationToken.None);
            }
            catch (Exception)
            {
                // gone already
            }
            return;
        }
        _logger.LogInformation("Event WebSocket client connected (id={ClientId}, v{Protocol})", client.Id, protocol);

        var writer = Task.Run(() => WriteLoopAsync(client));
        try
        {
            // v1 keeps its greeting and its implicit subscription to everything; v2 says hello and waits for a subscribe
            Enqueue(client, Encoding.UTF8.GetBytes(protocol == 2
                ? JsonSerializer.Serialize(new { op = "hello", v = 2, instanceId = _instanceId, limits = new { subscriptions = EventSocketProtocol.MaxSubscriptions, patterns = EventSocketProtocol.MaxPatterns } })
                : JsonSerializer.Serialize(new { type = "connected" })), control: true);

            var buffer = new byte[MaxFrameBytes];
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested && !client.Closed)
            {
                var used = 0;
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, used, buffer.Length - used), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close) goto done;
                    used += result.Count;
                    if (!result.EndOfMessage && used >= buffer.Length)
                    {
                        await CloseAsync(client, 1009, "frame too big");
                        goto done;
                    }
                } while (!result.EndOfMessage);

                if (!client.AllowFrame(FrameWindow, MaxFramesPerWindow))
                {
                    await CloseAsync(client, CloseTooManyMessages, "too many messages");
                    goto done;
                }
                if (protocol == 2 && result.MessageType == WebSocketMessageType.Text)
                {
                    foreach (var reply in client.Protocol.Handle(Encoding.UTF8.GetString(buffer, 0, used)))
                        Enqueue(client, Encoding.UTF8.GetBytes(reply.ToJsonString()), control: true);
                    client.Info.Subscriptions = [.. client.Protocol.Ids()];
                }
            }
            done:;
        }
        catch (OperationCanceledException)
        {
            // Server shutting down
        }
        catch (WebSocketException)
        {
            _logger.LogDebug("Event WebSocket client disconnected unexpectedly (id={ClientId})", client.Id);
        }
        finally
        {
            Remove(client);
            client.Queue.Writer.TryComplete();
            try
            {
                await writer.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // the writer ends with the socket
            }
            client.Sender.Dispose();
            _logger.LogInformation("Event WebSocket client disconnected (id={ClientId})", client.Id);
        }
    }

    private void Remove(Client client) => _clients.TryRemove(client.Id, out _);

    /// <summary>Puts a message in the socket's queue; events (not control frames) are dropped and counted when the queue is full.</summary>
    private void Enqueue(Client client, byte[] bytes, bool control = false)
    {
        if (client.Closed) return;
        var limits = Limits;
        if (!control)
        {
            if (client.QueuedEvents >= limits.QueueEvents || client.QueuedBytes + bytes.Length > limits.QueueBytes)
            {
                Interlocked.Increment(ref client.DroppedTotal);
                Interlocked.Increment(ref client.DroppedSinceNotice);
                _stats?.SocketDropped();
                client.LagSince ??= _time.GetUtcNow();
                client.Info.Dropped = Interlocked.Read(ref client.DroppedTotal);
                return;
            }
            Interlocked.Increment(ref client.QueuedEvents);
            Interlocked.Add(ref client.QueuedBytes, bytes.Length);
            _stats?.SocketSent();
        }
        client.Info.Queued = client.QueuedEvents;
        Interlocked.Increment(ref client.Pending);
        if (!client.Queue.Writer.TryWrite(new Outgoing(bytes, control))) Interlocked.Decrement(ref client.Pending);
    }

    private async Task WriteLoopAsync(Client client)
    {
        try
        {
            await foreach (var item in client.Queue.Reader.ReadAllAsync())
            {
                if (!item.Control)
                {
                    Interlocked.Decrement(ref client.QueuedEvents);
                    Interlocked.Add(ref client.QueuedBytes, -item.Bytes.Length);
                    client.Info.Queued = client.QueuedEvents;
                }
                if (client.Closed || client.Socket.State != WebSocketState.Open)
                {
                    Interlocked.Decrement(ref client.Pending);
                    continue;
                }
                if (client.QueuedEvents == 0) client.LagSince = null;
                var sent = await SendAsync(client, item.Bytes);
                Interlocked.Decrement(ref client.Pending);
                if (!sent) break;
                // The queue drained: a v2 socket that lost events is told how many
                if (client.ProtocolVersion == 2 && Volatile.Read(ref client.Pending) == 0)
                {
                    var dropped = Interlocked.Exchange(ref client.DroppedSinceNotice, 0);
                    if (dropped > 0 && !await SendAsync(client, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { op = "lagged", dropped })))) break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("The writer of WebSocket client {ClientId} ended: {Failure}", client.Id, CliLogSafe.Failure(ex));
        }
    }

    /// <summary>One send with a timeout: a client that does not read is cut off.</summary>
    private async Task<bool> SendAsync(Client client, byte[] bytes)
    {
        try
        {
            using var timeout = new CancellationTokenSource(SendTimeout, _time);
            await client.Sender.SendTextAsync(bytes, timeout.Token);
            client.Info.Sent++;
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            _logger.LogDebug("Sending an event to WebSocket client {ClientId} failed: {Failure}", client.Id, CliLogSafe.Failure(ex));
            client.Closed = true;
            try
            {
                client.Socket.Abort();
            }
            catch
            {
                // already gone
            }
            return false;
        }
    }

    /// <summary>Waits (at most 2 s) until what is queued for the socket was sent, so a message that tells why it closes arrives before the close.</summary>
    private static async Task DrainAsync(Client client)
    {
        var until = Environment.TickCount64 + 2000;
        while (Volatile.Read(ref client.Pending) > 0 && !client.Closed && Environment.TickCount64 < until) await Task.Delay(5);
    }

    private async Task CloseAsync(Client client, int code, string reason)
    {
        client.Closed = true;
        Remove(client);
        client.Queue.Writer.TryComplete();
        try
        {
            await client.Sender.CloseAsync(code, reason);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Closing WebSocket client {ClientId} failed: {Failure}", client.Id, CliLogSafe.Failure(ex));
        }
    }

    /// <summary>Closes sockets that do not drain (4409) and reads permissions again every 30 s.</summary>
    private void Watch()
    {
        var now = _time.GetUtcNow();
        foreach (var client in _clients.Values)
        {
            if (client.LagSince is { } since && now - since > SlowAfter) _ = CloseAsync(client, CloseTooSlow, "too slow");
            else if (client.Principal != null && now - client.RefreshedAt > RefreshEvery) _ = RefreshAsync(client);
        }
    }

    /// <summary>
    /// Resolves a socket's principal again. The revalidations of one socket run one at a time and the newest wins: an older one that finishes last never
    /// writes back what it read before a change. A principal that cannot be resolved any more (user disabled or deleted, token revoked, session ended) closes the socket at once.
    /// </summary>
    private async Task RefreshAsync(Client client, bool afterEvent = false)
    {
        // A session socket gets the session binding's session-kicked frame first, then the closing net below
        if (afterEvent && client.Principal is { } bound && SessionBoundSockets.IsBound(bound)) await Task.Delay(SessionKickedGrace, _time);
        var ticket = Interlocked.Increment(ref client.RefreshTicket);
        await client.RefreshGate.WaitAsync();
        try
        {
            if (client.Closed || ticket < Volatile.Read(ref client.RefreshTicket)) return; // a newer revalidation is waiting behind this one
            client.RefreshedAt = _time.GetUtcNow();
            var bridge = _bridge ??= _services?.GetService<ICliAuthBridge>();
            if (bridge == null || client.Principal == null) return;
            try
            {
                CliPrincipal? fresh;
                await _revalidating.WaitAsync();
                try
                {
                    fresh = await bridge.RevalidateAsync(client.Principal, false);
                }
                finally
                {
                    _revalidating.Release();
                }
                if (fresh == null) await CloseAsync(client, 4401, SessionBoundSockets.SessionEndedReason);
                else client.Principal = fresh;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Reading the permissions of WebSocket client {ClientId} again failed; keeping them: {Failure}", client.Id, CliLogSafe.Failure(ex));
            }
        }
        finally
        {
            client.RefreshGate.Release();
        }
    }

    /// <summary>The users plugin's events (a broadcast, so on every copy) make the sockets of the user resolve their principal again at once.</summary>
    private Task OnAccountEventAsync(CliEvent e)
    {
        var userId = e.Data.TryGetValue("userId", out var u) ? u as string : null;
        var targets = _clients.Values.Where(c => c.Principal != null && (string.IsNullOrEmpty(userId) || c.Principal.UserId == userId));
        // Not awaited: the publisher goes on (it may publish session-kicked next, which must reach the socket before the closing net)
        foreach (var client in targets.ToList()) _ = RefreshAsync(client, afterEvent: true);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task PrincipalChangedAsync(string userId) =>
        await Task.WhenAll(_clients.Values.Where(c => c.Principal?.UserId == userId).Select(c => RefreshAsync(c)));

    /// <inheritdoc />
    public async Task PrincipalsChangedAsync() =>
        await Task.WhenAll(_clients.Values.Where(c => c.Principal != null).Select(c => RefreshAsync(c)));

    /// <inheritdoc />
    [Obsolete("Publish through ICliEventBus.")]
    public async Task BroadcastMessageAsync(string message)
    {
        // The raw path of old: the message is now an event of the bus, so the declaration of its type decides who gets it
        if (!TryParse(message, out var type, out var data)) return;
        if (_bus == null)
        {
            _logger.LogWarning("Dropped a raw {Type} message: there is no event bus", type);
            return;
        }
        await _bus.PublishAsync(type, data, null, new CliEventPublishOptions(Source: CliEventPublishOptions.RawBroadcastSource));
    }

    /// <inheritdoc />
    [Obsolete("Publish through ICliEventBus with the user as audience.")]
    public async Task SendToUserAsync(string userId, string message)
    {
        if (!TryParse(message, out var type, out var data)) return;
        if (_bus == null)
        {
            _logger.LogWarning("Dropped a raw {Type} message: there is no event bus", type);
            return;
        }
        await _bus.PublishAsync(type, data, CliEventAudience.User(userId), new CliEventPublishOptions(Source: CliEventPublishOptions.RawBroadcastSource));
    }

    private static bool TryParse(string message, out string type, out JsonObject data)
    {
        type = "";
        data = new JsonObject();
        try
        {
            if (JsonNode.Parse(message) is not JsonObject obj || obj["type"] is not JsonValue t || !t.TryGetValue<string>(out var name) || name.Length == 0) return false;
            type = name;
            foreach (var (key, value) in obj)
                if (key != "type") data[key] = value?.DeepClone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sends an event to the open sockets of its audience, with the fields of its declaration. Returns at once: each socket's queue is
    /// written by its own writer, in publish order.
    /// </summary>
    public Task SendEventAsync(CliEvent cliEvent)
    {
        if (_clients.IsEmpty || cliEvent.Audience.Internal) return Task.CompletedTask;
        var declared = _catalog?.Find(cliEvent.Type);
        // Only the fields the schema names leave the server (and at most 16 KB)
        var wire = new JsonObject();
        foreach (var (key, value) in cliEvent.Data) wire[key] = value == null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), CliEventBus.JsonOptions);
        var limited = CliEventPolicy.LimitWireData(declared?.Schema, wire);
        // The values stay the publisher's own objects (a personalizer reads them); only the allowed names leave, or the truncation marker
        var allowed = limited.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var truncated = allowed.Count == 1 && allowed.Contains("truncated") && !cliEvent.Data.ContainsKey("truncated");
        var wireEvent = cliEvent.WithData(truncated
            ? new Dictionary<string, object?> { ["truncated"] = true }
            : cliEvent.Data.Where(p => allowed.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
        var personalize = _personalizers.GetValueOrDefault(cliEvent.Type);
        var signIn = _serverOptions?.RequireAuthentication == true;
        byte[]? shared = null;

        foreach (var client in _clients.Values)
        {
            if (client.Closed || client.Socket.State != WebSocketState.Open) continue;
            if (!CliEventPolicy.Allows(cliEvent.Audience, client.Principal, signIn)) continue;
            IReadOnlyList<string>? subs = null;
            if (client.ProtocolVersion == 2)
            {
                subs = client.Protocol.Matching(cliEvent.Type);
                if (subs.Count == 0) continue;
            }
            var own = wireEvent;
            if (personalize != null)
            {
                try
                {
                    var result = personalize(wireEvent, signIn ? client.Principal : null);
                    if (result == null) continue;
                    own = result;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Personalizing {Type} for WebSocket client {ClientId} failed; skipping that client: {Failure}", cliEvent.Type, client.Id, CliLogSafe.Failure(ex));
                    continue;
                }
            }
            byte[] bytes;
            if (client.ProtocolVersion == 2) bytes = V2Frame(own, subs!);
            else if (personalize == null) bytes = shared ??= CliEventBus.SerializeToUtf8Bytes(own);
            else bytes = CliEventBus.SerializeToUtf8Bytes(own);
            Enqueue(client, bytes);
        }
        return Task.CompletedTask;
    }

    /// <summary>Whether a socket authenticated as <paramref name="principal"/> (null: none) receives an event of the resolved <paramref name="audience"/>.</summary>
    public bool CanReceive(CliEventAudience audience, CliPrincipal? principal) =>
        CliEventPolicy.Allows(audience, principal, _serverOptions?.RequireAuthentication == true);

    private static object? ToValue(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => JsonSerializer.SerializeToElement(node),
    };

    private static byte[] V2Frame(CliEvent e, IReadOnlyList<string> subs)
    {
        var frame = new JsonObject
        {
            ["op"] = "event",
            ["subs"] = new JsonArray(subs.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
        };
        var ev = new JsonObject { ["id"] = e.Id, ["type"] = e.Type, ["time"] = CliEventBus.FormatTimestamp(e.Timestamp), ["source"] = e.Source };
        if (!string.IsNullOrEmpty(e.CorrelationId)) ev["correlationId"] = e.CorrelationId;
        if (!string.IsNullOrEmpty(e.CausationId)) ev["causationId"] = e.CausationId;
        var data = new JsonObject();
        foreach (var (key, value) in e.Data) data[key] = value == null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), CliEventBus.JsonOptions);
        ev["data"] = data;
        frame["event"] = ev;
        return Encoding.UTF8.GetBytes(frame.ToJsonString(CliEventPolicy.WireJson));
    }

    /// <inheritdoc />
    public void SetPersonalizer(string type, Func<CliEvent, CliPrincipal?, CliEvent?>? personalizer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        if (personalizer != null) _personalizers[type] = personalizer;
        else _personalizers.TryRemove(type, out _);
    }

    /// <inheritdoc />
    public Task BroadcastDisconnectAsync() => BroadcastDisconnectAsync(1000, "Server shutting down");

    /// <inheritdoc />
    public async Task BroadcastDisconnectAsync(int closeCode, string reason)
    {
        _logger.LogInformation("Broadcasting disconnect to {Count} event clients", _clients.Count);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "disconnect" }));
        var tasks = new List<Task>();
        foreach (var client in _clients.Values)
        {
            client.Closed = true;
            if (client.Socket.State == WebSocketState.Open) tasks.Add(SendAndCloseAsync(client.Sender, bytes, closeCode, reason));
            _clients.TryRemove(client.Id, out _);
        }
        await Task.WhenAll(tasks);
    }

    /// <inheritdoc />
    public async Task CloseEndedSessionsAsync(Func<CliPrincipal, Task<bool>> isSessionActive)
    {
        await Task.WhenAll(_clients.Values.Where(c => SessionBoundSockets.IsBound(c.Principal)).ToArray().Select(async client =>
        {
            if (await SessionBoundSockets.IsActiveAsync(client.Principal!, isSessionActive, _logger)) return;
            if (!_clients.TryRemove(client.Id, out _)) return;
            await DrainAsync(client);
            client.Closed = true;
            _logger.LogInformation("Closing event WebSocket client of an ended session (id={ClientId})", client.Id);
            await SessionBoundSockets.CloseAsync(client.Sender, _logger);
        }));
    }

    /// <inheritdoc />
    public async Task CloseWithoutServerAccessAsync(Func<CliPrincipal, Task<bool>> hasServerAccess)
    {
        await Task.WhenAll(_clients.Values.Where(c => SessionBoundSockets.IsBound(c.Principal)).ToArray().Select(async client =>
        {
            if (await SessionBoundSockets.HasAccessAsync(client.Principal!, hasServerAccess, _logger)) return;
            if (!_clients.TryRemove(client.Id, out _)) return;
            await DrainAsync(client);
            client.Closed = true;
            _logger.LogInformation("Closing event WebSocket client that lost server access (id={ClientId})", client.Id);
            await SessionBoundSockets.CloseAsync(client.Sender, _logger, SessionBoundSockets.PermissionRemovedReason);
        }));
    }

    private static async Task SendAndCloseAsync(SerializedWebSocketSender sender, byte[] bytes, int closeCode, string reason)
    {
        try
        {
            await sender.SendAndCloseAsync(bytes, reason, closeCode);
        }
        catch
        {
            // Best effort
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CliSocketPatterns> GetSubscriptionPatterns() =>
        [.. _clients.Values.Where(c => !c.Closed).Select(c => new CliSocketPatterns(c.ProtocolVersion, c.ProtocolVersion == 2 ? c.Protocol.Patterns() : []))];

    /// <inheritdoc />
    public IReadOnlyList<CliWebSocketClientInfo> GetClients() => _clients.Values.Select(c => c.Info).ToList().AsReadOnly();

    /// <inheritdoc />
    public void Dispose()
    {
        _watch.Dispose();
        _subscription?.Dispose();
        foreach (var account in _accountSubscriptions) account.Dispose();
        foreach (var client in _clients.Values)
        {
            client.Closed = true;
            client.Queue.Writer.TryComplete();
            client.Socket.Dispose();
            client.Sender.Dispose();
        }
        _clients.Clear();
    }

    private readonly record struct Outgoing(byte[] Bytes, bool Control);

    private sealed class Client(string id, WebSocket socket, CliPrincipal? principal, int protocol, TimeProvider time)
    {
        private readonly Queue<DateTimeOffset> _frames = new();
        public string Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public SerializedWebSocketSender Sender { get; } = new(socket);
        public volatile CliPrincipal? Principal = principal;
        public int ProtocolVersion { get; } = protocol;
        public EventSocketProtocol Protocol { get; } = new();
        public System.Threading.Channels.Channel<Outgoing> Queue { get; } = System.Threading.Channels.Channel.CreateUnbounded<Outgoing>(new() { SingleReader = true });
        public CliWebSocketClientInfo Info { get; set; } = new();
        public volatile bool Closed;
        public int Pending; // messages queued and not yet sent (events and control frames)
        public int QueuedEvents;
        public long QueuedBytes;
        public long DroppedTotal;
        public long DroppedSinceNotice;
        public DateTimeOffset? LagSince;
        public DateTimeOffset RefreshedAt = time.GetUtcNow();
        public readonly SemaphoreSlim RefreshGate = new(1, 1);
        public int RefreshTicket;

        public bool AllowFrame(TimeSpan window, int max)
        {
            var now = time.GetUtcNow();
            while (_frames.Count > 0 && now - _frames.Peek() > window) _frames.Dequeue();
            if (_frames.Count >= max) return false;
            _frames.Enqueue(now);
            return true;
        }
    }
}
