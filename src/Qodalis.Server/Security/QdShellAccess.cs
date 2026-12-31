using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Security;

/// <summary>Close codes of the shell WebSocket (readable by browsers, unlike HTTP upgrade statuses).</summary>
public static class QdShellCloseCodes
{
    /// <summary>Login required, or the bound session ended.</summary>
    public const int Unauthorized = 4401;

    /// <summary>Forbidden: missing <c>shell:execute</c>, bad token or authorize returned false.</summary>
    public const int Forbidden = 4403;

    /// <summary>The shell is disabled on this server.</summary>
    public const int Disabled = 4404;

    /// <summary>Idle timeout or maximum duration reached.</summary>
    public const int Timeout = 4408;

    /// <summary>Too many shell sessions (per user/address or total).</summary>
    public const int TooManySessions = 4429;
}

/// <summary>Shell access modes as reported by <c>/capabilities</c> (<c>shellAuth</c>).</summary>
public static class QdShellAuthModes
{
    public const string Users = "users";
    public const string Token = "token";
    public const string Custom = "custom";
    public const string Anonymous = "anonymous";
    public const string Locked = "locked";
}

/// <summary>Outcome of a shell access check.</summary>
public sealed record QdShellAccessResult(bool Allowed, string Mode, int CloseCode, string Reason, QdPrincipal? Principal)
{
    public static QdShellAccessResult Allow(string mode, QdPrincipal? principal) => new(true, mode, 0, string.Empty, principal);

    public static QdShellAccessResult Deny(string mode, int code, string reason) => new(false, mode, code, reason, null);
}

/// <summary>
/// An authentication failure recorded by an authentication plugin for a shell upgrade, so the
/// shell endpoint can accept the socket and close it with a readable code (C5) instead of the
/// plugin answering with an HTTP status.
/// </summary>
public sealed record QdAuthFailure(int StatusCode, string Message)
{
    /// <summary><see cref="HttpContext.Items"/> key.</summary>
    public const string ItemKey = "Qodalis.Server.AuthFailure";
}

/// <summary>
/// Shell access decisions (web-cli spec Appendix C1): mode resolution, token check
/// (constant time) and the host <see cref="QdShellOptions.Authorize"/> callback.
/// </summary>
public static class QdShellAccess
{
    /// <summary>Query parameter used by browser clients to forward an Authorization header.</summary>
    public const string HeaderQueryParameter = "_header_Authorization";

    /// <summary>Query parameter carrying a single-use ticket from <c>POST /api/v1/qd/sessions/ws-ticket</c>.</summary>
    public const string TicketQueryParameter = "ticket";

    public const string LoginRequired = "login required";
    public const string Forbidden = "forbidden";
    public const string NotConfigured = "shell access is not configured";
    public const string ShellDisabled = "shell disabled";

    /// <summary>The longest WebSocket close reason, in UTF-8 bytes (RFC 6455).</summary>
    public const int MaxCloseReasonBytes = 123;

    internal static string CloseReason(string? message) =>
        string.IsNullOrEmpty(message) || System.Text.Encoding.UTF8.GetByteCount(message) > MaxCloseReasonBytes
            ? Forbidden
            : message;

    /// <summary>
    /// The access mode: <c>users</c> when an authentication plugin is installed, otherwise
    /// <c>token</c>, then <c>custom</c>, then <c>anonymous</c> (explicit opt-in), else <c>locked</c>.
    /// </summary>
    public static string ResolveMode(QdShellOptions options, bool usersMode)
    {
        if (usersMode) return QdShellAuthModes.Users;
        // AllowAnonymous is ignored once a token or authorize callback is configured.
        if (!string.IsNullOrEmpty(options.Token)) return QdShellAuthModes.Token;
        if (options.Authorize != null) return QdShellAuthModes.Custom;
        if (options.AllowAnonymous) return QdShellAuthModes.Anonymous;
        return QdShellAuthModes.Locked;
    }

    /// <summary>
    /// Decides whether the shell upgrade in <paramref name="context"/> is allowed. In users mode
    /// the principal must have been set by the authentication plugin and hold <c>shell:execute</c>.
    /// A configured token and/or authorize callback must pass in every mode.
    /// </summary>
    public static async Task<QdShellAccessResult> AuthorizeAsync(HttpContext context, QdShellOptions options,
        bool usersMode, ILogger? logger = null, QdShellTickets? tickets = null)
    {
        var mode = ResolveMode(options, usersMode);
        QdPrincipal? principal = null;

        if (mode == QdShellAuthModes.Locked)
            return QdShellAccessResult.Deny(mode, QdShellCloseCodes.Unauthorized, NotConfigured);

        if (usersMode)
        {
            principal = context.GetQdPrincipal();
            if (principal == null)
            {
                var failure = context.Items.TryGetValue(QdAuthFailure.ItemKey, out var f) ? f as QdAuthFailure : null;
                // A 403 closes with the plugin's own text (e.g. host tokens, origin not allowed, password change),
                // unless it does not fit a WebSocket close reason (123 UTF-8 bytes).
                return failure?.StatusCode == StatusCodes.Status403Forbidden
                    ? QdShellAccessResult.Deny(mode, QdShellCloseCodes.Forbidden, CloseReason(failure.Message))
                    : QdShellAccessResult.Deny(mode, QdShellCloseCodes.Unauthorized, LoginRequired);
            }
            if (!principal.Can(QdRoutePolicy.ShellExecute))
                return QdShellAccessResult.Deny(mode, QdShellCloseCodes.Forbidden, Forbidden);
        }

        if (!string.IsNullOrEmpty(options.Token) && mode == QdShellAuthModes.Token && tickets != null
            && context.Request.Query.TryGetValue(TicketQueryParameter, out var ticket))
        {
            // A ticket decides alone (bearer headers are not read), as a correct token would; unknown, used or expired: login again
            if (!tickets.Consume(ticket.FirstOrDefault()))
                return QdShellAccessResult.Deny(mode, QdShellCloseCodes.Unauthorized, LoginRequired);
        }
        else if (!string.IsNullOrEmpty(options.Token))
        {
            var presented = PresentedBearerToken(context.Request);
            if (presented == null)
                return QdShellAccessResult.Deny(mode, QdShellCloseCodes.Unauthorized, LoginRequired);
            if (!TokenMatches(presented, options.Token))
                return QdShellAccessResult.Deny(mode, QdShellCloseCodes.Forbidden, Forbidden);
        }

        if (options.Authorize != null)
        {
            bool allowed;
            try
            {
                allowed = await options.Authorize(context);
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Shell authorize callback failed; access denied: {Failure}", QdLogSafe.Failure(ex));
                allowed = false;
            }
            if (!allowed)
                return QdShellAccessResult.Deny(mode, QdShellCloseCodes.Forbidden, Forbidden);
        }

        return QdShellAccessResult.Allow(mode, principal);
    }

    /// <summary>
    /// The bearer token from the <c>Authorization</c> header or, for browser clients, the
    /// <c>_header_Authorization</c> query parameter. Null when absent or not a bearer token.
    /// </summary>
    public static string? PresentedBearerToken(HttpRequest request, bool readQuery = true)
    {
        var value = request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrEmpty(value) && readQuery)
            value = request.Query[HeaderQueryParameter].FirstOrDefault();
        if (string.IsNullOrEmpty(value) || !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = value["Bearer ".Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    /// <summary>
    /// Constant-time token comparison: both values are hashed (SHA-256) so neither the content
    /// nor the length of the secret leaks through timing, then compared with
    /// <see cref="CryptographicOperations.FixedTimeEquals"/>.
    /// </summary>
    public static bool TokenMatches(string? presented, string? expected)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(expected)) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
