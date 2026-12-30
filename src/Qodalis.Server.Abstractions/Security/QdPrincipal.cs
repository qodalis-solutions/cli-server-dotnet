namespace Qodalis.Server.Security;

/// <summary>
/// The authenticated caller of a CLI server request or WebSocket, as established by an
/// authentication plugin (e.g. the users plugin). Absent when the server is unprotected.
/// </summary>
public sealed class QdPrincipal
{
    /// <summary>The <c>HttpContext.Items</c> key holding the principal.</summary>
    public const string ItemKey = "Qodalis.Server.Principal";

    public QdPrincipal(string userId, string userName, IReadOnlyList<string> permissions, string? sessionId = null)
        : this(userId, userName, permissions, sessionId, null)
    {
    }

    /// <summary>Creates a principal authenticated by a session (<paramref name="sessionId"/>) or an API token (<paramref name="tokenId"/>).</summary>
    public QdPrincipal(string userId, string userName, IReadOnlyList<string> permissions, string? sessionId, string? tokenId)
    {
        UserId = userId;
        UserName = userName;
        Permissions = permissions;
        SessionId = sessionId;
        TokenId = tokenId;
    }

    public string UserId { get; }
    public string UserName { get; }
    public string? SessionId { get; }

    /// <summary>Id of the API token that authenticated the caller (no session), when applicable.</summary>
    public string? TokenId { get; }

    /// <summary>Effective permissions (<c>resource:action</c> with <c>*</c> wildcards).</summary>
    public IReadOnlyList<string> Permissions { get; }

    /// <summary>
    /// Set by the authentication plugin when the account has server access whatever its permissions say (a member of the
    /// group <c>admin</c>): see <c>QdServerAccess.Holds</c>.
    /// </summary>
    public bool ServerAccessGranted { get; init; }

    /// <summary>The names of the groups the account belongs to (the access rules of the secrets vault judge them); null when the account has none or the authentication plugin does not say.</summary>
    public IReadOnlyList<string>? Groups { get; init; }

    /// <summary>
    /// Set when a step of a flow run acts (a command or a tool it runs): the plugins that know flows (tasks) treat the call as the flow's, with its memberships, its
    /// name and one more level of depth. Only the flows engine can make one (the setter and the constructor of <see cref="QdPrincipalFlow"/> are internal to it): a request,
    /// a token or a host's own authentication adapter cannot produce a flow identity.
    /// </summary>
    public QdPrincipalFlow? Flow { get; internal init; }

    /// <summary>
    /// Set while a tool runs on behalf of something other than the person's own request (the assistant): the audit store copies it into every
    /// entry written during the call as <c>metadata.via</c> and <c>metadata.viaId</c>.
    /// </summary>
    public QdToolOrigin? Origin { get; init; }

    /// <summary>A copy of this caller that carries <paramref name="origin"/> (a flow caller stays one).</summary>
    public QdPrincipal WithOrigin(QdToolOrigin? origin) =>
        new(UserId, UserName, Permissions, SessionId, TokenId)
        {
            ServerAccessGranted = ServerAccessGranted,
            Groups = Groups,
            Flow = Flow,
            Origin = origin,
        };

    public bool Can(string permission) => QdPermissionMatcher.HasPermission(Permissions, permission);
}

/// <summary>The flow behind a call made by a step of a run: its id and name, the run, how deep the run is (<c>Hops</c>) and the run's correlation id.</summary>
public sealed record QdPrincipalFlow
{
    internal QdPrincipalFlow(string id, string name, string? runId = null, int? hops = null, string? correlationId = null)
    {
        Id = id;
        Name = name;
        RunId = runId;
        Hops = hops;
        CorrelationId = correlationId;
    }

    public string Id { get; }
    public string Name { get; }
    public string? RunId { get; }
    public int? Hops { get; }
    public string? CorrelationId { get; }
}

/// <summary>
/// Permission matching. Permissions are <c>resource:action</c>; a trailing <c>*</c> segment matches
/// that level and everything below (<c>*</c>, <c>users:*</c>); a <c>*</c> in any other segment matches
/// exactly one segment (<c>*:read</c> matches <c>users:read</c> only). Case-insensitive. Same semantics as <c>qdPermissionMatches</c> in
/// <c>@qodalis/cli-core</c>.
/// </summary>
public static class QdPermissionMatcher
{
    public static bool Matches(string granted, string required)
    {
        var g = (granted ?? string.Empty).Trim().ToLowerInvariant().Split(':');
        var r = (required ?? string.Empty).Trim().ToLowerInvariant().Split(':');
        for (var i = 0; i < g.Length; i++)
        {
            // Only a trailing '*' grants everything below; elsewhere it matches one segment.
            if (g[i] == "*" && i == g.Length - 1) return true;
            if (i >= r.Length) return false;
            if (g[i] != "*" && g[i] != r[i]) return false;
        }
        return g.Length == r.Length;
    }

    public static bool HasPermission(IEnumerable<string>? granted, string required) =>
        granted?.Any(p => Matches(p, required)) == true;

    /// <summary>Permissions of <paramref name="required"/> not matched by any of <paramref name="granted"/>.</summary>
    public static List<string> Missing(IEnumerable<string>? granted, IEnumerable<string> required)
    {
        var list = granted?.ToList() ?? [];
        return required.Where(r => !HasPermission(list, r)).ToList();
    }

    /// <summary>True when every permission in <paramref name="target"/> is matched by <paramref name="granted"/>.</summary>
    public static bool Covers(IEnumerable<string>? granted, IEnumerable<string> target) =>
        Missing(granted, target).Count == 0;
}
