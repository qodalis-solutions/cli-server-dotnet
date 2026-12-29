using System.Net.WebSockets;

namespace Qodalis.Server.Services;

/// <summary>
/// Manages WebSocket connections for real-time log streaming, supporting per-client level filtering.
/// </summary>
public interface IQdLogSocketManager : IQdSessionBoundSockets, IDisposable
{
    /// <summary>
    /// Accepts a WebSocket connection for log streaming with an optional minimum log level filter.
    /// </summary>
    /// <param name="socket">The WebSocket connection.</param>
    /// <param name="levelFilter">Optional minimum log level (e.g., "warning" to receive warning, error, and fatal only).</param>
    /// <param name="cancellationToken">A token to signal server shutdown.</param>
    /// <param name="principal">The authenticated caller, when the server is protected. A principal with a
    /// session id binds the socket to that session.</param>
    Task HandleConnectionAsync(WebSocket socket, string? levelFilter, CancellationToken cancellationToken,
        Qodalis.Server.Security.QdPrincipal? principal = null);

    /// <summary>
    /// Broadcasts a log message to all connected clients whose level filter permits it.
    /// </summary>
    /// <param name="level">The log level (e.g., "information", "error").</param>
    /// <param name="message">The log message text.</param>
    /// <param name="category">The logger category name.</param>
    Task BroadcastLogAsync(string level, string message, string category);

    /// <summary>
    /// Sends a disconnect message to all connected log clients and closes their connections.
    /// </summary>
    Task BroadcastDisconnectAsync();

    /// <summary>
    /// Sends a disconnect message to all connected log clients and closes their connections with
    /// <paramref name="closeCode"/> (1000 on shutdown, 1012 on a restart).
    /// </summary>
    Task BroadcastDisconnectAsync(int closeCode, string reason) => BroadcastDisconnectAsync();
}
