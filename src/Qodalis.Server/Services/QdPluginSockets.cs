using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Security;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Services;

/// <summary>
/// A WebSocket endpoint a plugin serves (<c>QdBuilder.AddSocket</c>). The server maps it next to its own sockets, at
/// <see cref="Path"/> (<c>/ws/v1/qd/&lt;plugin&gt;/&lt;name&gt;</c>) and without the version (<c>/ws/qd/&lt;plugin&gt;/&lt;name&gt;</c>),
/// with the same origin check (403 before the upgrade) and the same sign-in as the shell socket: the upgrade is accepted
/// and a failure closes it with a code a browser can read (4401 <c>login required</c>, 4403 <c>forbidden</c> or the
/// auth plugin's own text). On a protected server the caller needs <see cref="Permission"/>; it is checked again while the
/// socket is open and the socket ends with 4401 <c>permission removed</c> when the user loses it (4401 <c>session ended</c>
/// when the session ends), as the shell does.
/// </summary>
public sealed class QdPluginSocket
{
    /// <summary>The versioned path, <c>/ws/v1/qd/...</c> (never one of the server's own: events, shell, logs).</summary>
    public required string Path { get; init; }

    /// <summary>The permission the caller needs on a protected server (else 4403); null: any signed-in caller.</summary>
    public string? Permission { get; init; }

    /// <summary>
    /// Serves one accepted connection: returns when the session is over (the socket is then closed with 1000 if the handler
    /// left it open). An exception closes the socket with 1011 <c>socket error</c>.
    /// </summary>
    public required Func<QdPluginSocketConnection, Task> Handle { get; init; }
}

/// <summary>
/// An accepted plugin socket: the WebSocket, the request it came on and the caller. Send through <see cref="SendTextAsync"/>
/// and <see cref="CloseAsync"/> (serialized with the close the server may send when the session ends); read
/// <see cref="Socket"/> directly with <see cref="Ended"/> as the token.
/// </summary>
public sealed class QdPluginSocketConnection
{
    private readonly SerializedWebSocketSender _sender;
    private readonly CancellationTokenSource _ended;

    internal QdPluginSocketConnection(HttpContext context, WebSocket socket, QdPrincipal? principal)
    {
        HttpContext = context;
        Socket = socket;
        Principal = principal;
        _sender = new SerializedWebSocketSender(socket);
        _ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    }

    /// <summary>The upgrade request (query, headers, services).</summary>
    public HttpContext HttpContext { get; }

    /// <summary>The accepted WebSocket: read from it; send through <see cref="SendTextAsync"/>.</summary>
    public WebSocket Socket { get; }

    /// <summary>The signed-in caller, null on a server without sign-in (or an anonymous caller). Refreshed by the session checks.</summary>
    public QdPrincipal? Principal { get; internal set; }

    /// <summary>Cancelled when the client leaves or the server ends the session (its session ended, its permission was removed).</summary>
    public CancellationToken Ended => _ended.Token;

    /// <summary>Sends one text message after any send in progress; false when the socket is not open.</summary>
    public Task<bool> SendTextAsync(string text, CancellationToken cancellationToken = default) =>
        _sender.SendTextAsync(Encoding.UTF8.GetBytes(text), cancellationToken);

    /// <summary>Sends the close frame (without waiting for the client's reply); a no-op when the socket is not open.</summary>
    public Task CloseAsync(int code, string reason) => _sender.CloseAsync(code, reason);

    internal async Task EndAsync(int code, string reason, ILogger logger)
    {
        try
        {
            await _sender.CloseAsync(code, reason);
        }
        catch (Exception ex)
        {
            logger.LogDebug("Failed to close a plugin socket: {Failure}", QdLogSafe.Failure(ex));
        }
        try { _ended.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal void Release()
    {
        _sender.Dispose();
        _ended.Dispose();
    }
}

/// <summary>The plugin sockets' sessions: bound to the authentication session like the events and logs sockets.</summary>
public interface IQdPluginSocketSessions : IQdSessionBoundSockets
{
}

/// <summary>
/// Runs the plugin sockets and keeps their sessions honest: a socket opened by a signed-in caller ends with 4401
/// <c>session ended</c> when the session is over and 4401 <c>permission removed</c> when the user no longer holds the
/// socket's permission (checked every session check interval and when an authentication plugin reports a change).
/// </summary>
public sealed class QdPluginSocketSessions : IQdPluginSocketSessions
{
    public const string PermissionRemovedReason = "permission removed";

    private sealed class Entry(QdPluginSocket endpoint, QdPluginSocketConnection connection, IQdAuthBridge? bridge)
    {
        public QdPluginSocket Endpoint { get; } = endpoint;
        public QdPluginSocketConnection Connection { get; } = connection;
        public IQdAuthBridge? Bridge { get; } = bridge;
        public int Checking;
    }

    private readonly ConcurrentDictionary<QdPluginSocketConnection, Entry> _entries = new();
    private readonly ILogger _logger;

    public QdPluginSocketSessions(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger("Qodalis.Server.PluginSockets") ?? NullLogger.Instance;
    }

    /// <summary>The open sockets (tests).</summary>
    public int Count => _entries.Count;

    /// <summary>Serves an accepted socket until its handler returns, then closes it if it is still open.</summary>
    internal async Task RunAsync(QdPluginSocket endpoint, QdPluginSocketConnection connection, IQdAuthBridge? bridge, TimeSpan checkInterval)
    {
        var entry = new Entry(endpoint, connection, bridge);
        var bound = SessionBoundSockets.IsBound(connection.Principal);
        if (bound) _entries[connection] = entry;
        using var stopWatching = new CancellationTokenSource();
        Task? watch = connection.Principal != null && bridge != null ? WatchAsync(entry, checkInterval, stopWatching.Token) : null;
        try
        {
            await endpoint.Handle(connection);
            // The handler is done: close what it left open (also answering a close the client sent)
            await ShellSessionManager.CloseWithAsync(connection.Socket, (int)WebSocketCloseStatus.NormalClosure, "done");
        }
        catch (Exception ex)
        {
            _logger.LogError("Plugin socket {Path} failed: {Failure}", endpoint.Path, QdLogSafe.Failure(ex));
            await connection.CloseAsync(1011, "socket error");
        }
        finally
        {
            _entries.TryRemove(connection, out _);
            stopWatching.Cancel();
            if (watch != null)
            {
                try { await watch; } catch (OperationCanceledException) { }
            }
            connection.Release();
        }
    }

    /// <inheritdoc />
    public Task CloseEndedSessionsAsync(Func<QdPrincipal, Task<bool>> isSessionActive) =>
        Task.WhenAll(_entries.Values.ToArray().Select(e => CheckAsync(e, isSessionActive)));

    private async Task WatchAsync(Entry entry, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
            await CheckAsync(entry, null);
    }

    private async Task CheckAsync(Entry entry, Func<QdPrincipal, Task<bool>>? isSessionActive)
    {
        var connection = entry.Connection;
        if (connection.Principal is not { } principal || connection.Ended.IsCancellationRequested) return;
        if (Interlocked.Exchange(ref entry.Checking, 1) == 1) return;
        try
        {
            if (isSessionActive != null && !await SessionBoundSockets.IsActiveAsync(principal, isSessionActive, _logger))
            {
                await connection.EndAsync(QdShellCloseCodes.Unauthorized, SessionBoundSockets.SessionEndedReason, _logger);
                return;
            }
            if (entry.Bridge == null) return;

            QdPrincipal? fresh;
            try
            {
                fresh = await entry.Bridge.RevalidateAsync(principal, false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Plugin socket session re-validation failed; closing the socket: {Failure}", QdLogSafe.Failure(ex));
                fresh = null;
            }
            if (fresh == null)
            {
                await connection.EndAsync(QdShellCloseCodes.Unauthorized, SessionBoundSockets.SessionEndedReason, _logger);
                return;
            }
            connection.Principal = fresh;
            if (entry.Bridge.ServerAccessPermission is { } access && !QdServerAccess.Holds(fresh, access)
                || entry.Endpoint.Permission != null && !fresh.Can(entry.Endpoint.Permission))
                await connection.EndAsync(QdShellCloseCodes.Unauthorized, PermissionRemovedReason, _logger);
        }
        finally
        {
            Interlocked.Exchange(ref entry.Checking, 0);
        }
    }
}
