using Microsoft.Extensions.Logging;
using Qodalis.Cli.Security;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Services;

/// <summary>
/// Server-push sockets (events, logs) bound to the authentication session that opened them. When
/// that session ends (logout, revoke, user disabled/deleted, expiry) the socket is closed with
/// 4401 <c>session ended</c>. Sockets opened with an API token are bound to that token the same way.
/// Sockets without a session or token id are never checked.
/// </summary>
public interface ICliSessionBoundSockets
{
    /// <summary>
    /// Re-checks every socket bound to a session and closes (4401 <c>session ended</c>) those whose
    /// session <paramref name="isSessionActive"/> reports as ended; a failing check also closes the
    /// socket. Called by authentication plugins whenever sessions, users or groups change.
    /// </summary>
    Task CloseEndedSessionsAsync(Func<CliPrincipal, Task<bool>> isSessionActive);

    /// <summary>
    /// Closes (4401 <c>permission removed</c>) the sockets bound to a session or token whose account
    /// <paramref name="hasServerAccess"/> reports as no longer allowed to use the server (the users plugin's
    /// <c>ServerAccessPermission</c>). A failing check keeps the socket. The default does nothing.
    /// </summary>
    Task CloseWithoutServerAccessAsync(Func<CliPrincipal, Task<bool>> hasServerAccess) => Task.CompletedTask;
}

/// <summary>Helpers shared by the session-bound socket managers.</summary>
internal static class SessionBoundSockets
{
    public const string SessionEndedReason = "session ended";
    public const string PermissionRemovedReason = "permission removed";

    /// <summary>Only principals carrying a session or API token id are bound to it.</summary>
    public static bool IsBound(CliPrincipal? principal) => principal?.SessionId != null || principal?.TokenId != null;

    /// <summary>Runs the check; an exception counts as an ended session.</summary>
    public static async Task<bool> IsActiveAsync(CliPrincipal principal, Func<CliPrincipal, Task<bool>> isSessionActive,
        ILogger? logger)
    {
        try
        {
            return await isSessionActive(principal);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Socket session check failed; closing the socket: {Failure}", CliLogSafe.Failure(ex));
            return false;
        }
    }

    /// <summary>The check of <see cref="ICliSessionBoundSockets.CloseWithoutServerAccessAsync"/>; an exception keeps the socket.</summary>
    public static async Task<bool> HasAccessAsync(CliPrincipal principal, Func<CliPrincipal, Task<bool>> hasServerAccess, ILogger? logger)
    {
        try
        {
            return await hasServerAccess(principal);
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Socket server-access check failed; keeping the socket: {Failure}", CliLogSafe.Failure(ex));
            return true;
        }
    }

    /// <summary>Closes with 4401 after any send in progress; best effort.</summary>
    public static async Task CloseAsync(SerializedWebSocketSender sender, ILogger? logger, string reason = SessionEndedReason)
    {
        try
        {
            await sender.CloseAsync(CliShellCloseCodes.Unauthorized, reason);
        }
        catch (Exception ex)
        {
            logger?.LogDebug("Failed to close the socket of an ended session: {Failure}", CliLogSafe.Failure(ex));
        }
    }
}
