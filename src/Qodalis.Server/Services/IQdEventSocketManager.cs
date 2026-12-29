using System.Net.WebSockets;

namespace Qodalis.Server.Services;

/// <summary>
/// Manages WebSocket connections for server-push event broadcasting to connected clients.
/// </summary>
/// <summary>An open events socket as the subscribers list sees it: its protocol and the patterns it holds (no user data).</summary>
public sealed record QdSocketPatterns(int Protocol, IReadOnlyList<string> Patterns);

public interface IQdEventSocketManager : IQdSessionBoundSockets, IDisposable
{
    /// <summary>
    /// Accepts and manages a WebSocket connection, keeping it alive until the client disconnects or the server shuts down.
    /// </summary>
    /// <param name="socket">The WebSocket connection.</param>
    /// <param name="cancellationToken">A token to signal server shutdown.</param>
    /// <param name="remoteAddress">The client's remote address for tracking.</param>
    /// <param name="principal">The authenticated caller, when the server is protected; used for user-scoped events.
    /// A principal with a session id binds the socket to that session.</param>
    Task HandleConnectionAsync(WebSocket socket, CancellationToken cancellationToken, string? remoteAddress = null,
        Qodalis.Server.Security.QdPrincipal? principal = null);

    /// <summary>
    /// Sends a text message only to event sockets authenticated as <paramref name="userId"/>
    /// (user-scoped events such as <c>session-kicked</c>).
    /// </summary>
    [Obsolete("Publish an event through IQdEventBus with the user as audience: this path now does exactly that for a JSON object with a type, and an undeclared type reaches nobody.")]
    Task SendToUserAsync(string userId, string message);

    /// <summary>
    /// Broadcasts a text message to all connected WebSocket clients.
    /// </summary>
    /// <param name="message">The message to broadcast.</param>
    [Obsolete("Publish an event through IQdEventBus: this path now does exactly that for a JSON object with a type, and an undeclared type reaches nobody.")]
    Task BroadcastMessageAsync(string message);

    /// <summary>
    /// Sends a disconnect message to all connected clients and closes their connections.
    /// </summary>
    Task BroadcastDisconnectAsync();

    /// <summary>
    /// Sends a disconnect message to all connected clients and closes their connections with <paramref name="closeCode"/>
    /// (1000 on shutdown, 1012 on a restart).
    /// </summary>
    Task BroadcastDisconnectAsync(int closeCode, string reason) => BroadcastDisconnectAsync();

    /// <summary>
    /// Returns information about all currently connected event clients.
    /// </summary>
    IReadOnlyList<QdWebSocketClientInfo> GetClients();

    /// <summary>
    /// The patterns each open events socket holds, for <c>GET /events/subscribers</c>: counts per pattern, never who. A version-1 socket holds none of its own
    /// (it gets everything it may see: the listing counts it under <c>*</c>).
    /// </summary>
    IReadOnlyList<QdSocketPatterns> GetSubscriptionPatterns() => [];

    /// <summary>
    /// Rewrites every event of <paramref name="type"/> for each socket it is sent to (one hook per type; null removes
    /// it): the server's <c>notification:changed</c> carries each reader's own unread count. The hook gets the socket's
    /// principal on a protected server, else null; returning null skips that socket. A manager without hooks ignores it.
    /// </summary>
    void SetPersonalizer(string type, Func<Qodalis.Server.Abstractions.Events.QdEvent, Qodalis.Server.Security.QdPrincipal?, Qodalis.Server.Abstractions.Events.QdEvent?>? personalizer)
    {
    }

    /// <summary>Serves a socket of the given protocol version (1: flat messages, 2: subscriptions).</summary>
    Task HandleConnectionAsync(WebSocket socket, CancellationToken cancellationToken, string? remoteAddress,
        Qodalis.Server.Security.QdPrincipal? principal, int protocol) => HandleConnectionAsync(socket, cancellationToken, remoteAddress, principal);

    /// <summary>Whether another socket of <paramref name="principal"/> may be opened (20 per user, 1000 in all); false is HTTP 429.</summary>
    bool CanAccept(Qodalis.Server.Security.QdPrincipal? principal) => true;

    /// <summary>The account of <paramref name="userId"/> changed (permissions, groups, deletion): its sockets read their permissions again at once.</summary>
    Task PrincipalChangedAsync(string userId) => Task.CompletedTask;

    /// <summary>Accounts changed: every socket reads its permissions again at once.</summary>
    Task PrincipalsChangedAsync() => Task.CompletedTask;
}
