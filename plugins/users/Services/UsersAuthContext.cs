using Qodalis.Server.Plugin.Users.Models;

namespace Qodalis.Server.Plugin.Users.Services;

/// <summary>
/// The authenticated principal for a users-plugin request, set by
/// <see cref="Middleware.UsersAuthMiddleware"/>. Controllers fail closed (401) without it.
/// </summary>
public sealed class UsersAuthContext
{
    internal const string ItemKey = "Qodalis.Server.Plugin.Users.AuthContext";

    /// <summary>The live user (resolved from the store, or from the external adapter).</summary>
    public required User User { get; init; }

    /// <summary>Effective permissions (union of the user's groups' permissions).</summary>
    public required List<string> Permissions { get; init; }

    /// <summary>The stored session; <c>null</c> for external-auth and API-token requests.</summary>
    public Session? Session { get; init; }

    /// <summary>
    /// The session id; <c>external-{userId}</c> in external mode and <c>api-token-{tokenId}</c> for
    /// requests authenticated by an API token (which have no session).
    /// </summary>
    public required string SessionId { get; init; }

    /// <summary>The API token that authenticated the request (no session), when applicable.</summary>
    public ApiToken? ApiToken { get; init; }

    /// <summary>
    /// Authenticated by an API token that is not a <c>cli</c> token: accepted only by the host's guards, never by CLI
    /// routes. Fails closed: any stored audience other than exactly <c>cli</c> (<c>host</c>, <c>HOST</c>, unknown
    /// values) counts; a missing one reads as <c>cli</c>.
    /// </summary>
    public bool IsHostToken => ApiToken != null && ApiToken.Audience != ApiTokenAudience.Cli;

    /// <summary>Id of the API token that authenticated the request, when applicable.</summary>
    public string? ApiTokenId => ApiToken?.Id;
    public long LoginTime { get; init; }
    public long LastActivity { get; init; }
    public long ExpiresAt { get; init; }

    /// <summary>True when authenticated by an <see cref="IExternalAuthAdapter"/>.</summary>
    public bool IsExternal { get; init; }

    /// <summary>The adapter result (external mode), used to bind WebSocket tickets.</summary>
    public ExternalAuthResult? ExternalResult { get; init; }

    /// <summary>
    /// The request the adapter accepted (external mode), used to re-validate long-lived connections
    /// (open shells) by running the adapter again.
    /// </summary>
    public ExternalRequestSnapshot? ExternalRequest { get; init; }

    public bool Can(string permission) => PermissionMatcher.HasPermission(Permissions, permission);

    public bool IsSelf(User other) => other.Id == User.Id;

    /// <summary>The server-wide principal shared with core and other plugins.</summary>
    public Qodalis.Server.Security.QdPrincipal ToQdPrincipal() => ApiToken != null
        ? new(User.Id, User.Name, Permissions, null, ApiToken.Id) { ServerAccessGranted = IsAdminMember && ApiToken.Permissions == null, Groups = [.. User.Groups] }
        : new(User.Id, User.Name, Permissions, Session?.Id ?? SessionId) { ServerAccessGranted = IsAdminMember, Groups = [.. User.Groups] };

    /// <summary>A member of the group <c>admin</c> (case-insensitive): always has server access, whatever the group's permissions.</summary>
    public bool IsAdminMember => User.Groups.Any(g => string.Equals(g, "admin", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the account may use the server when <paramref name="permission"/> is required (the users plugin's
    /// <c>ServerAccessPermission</c>): it holds the permission (through <c>*</c>, groups, aliases), or is a member of <c>admin</c>.
    /// A token scoped to some permissions needs the permission in its scope; admin membership does not widen a scoped token.
    /// </summary>
    public bool HasServerAccess(string permission) => Can(permission) || IsAdminMember && ApiToken?.Permissions == null;

    public CurrentSession ToCurrentSession() => new()
    {
        Id = SessionId,
        User = User,
        Permissions = [.. Permissions],
        LoginTime = LoginTime,
        LastActivity = LastActivity,
        ExpiresAt = ExpiresAt,
    };
}
