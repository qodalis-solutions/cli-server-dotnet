namespace Qodalis.Cli.Security;

/// <summary>Access rule for a CLI server route (see <see cref="CliRoutePolicy"/>).</summary>
/// <param name="IsCliRoute">The path belongs to the CLI server namespace.</param>
/// <param name="IsPublic">Reachable without authentication.</param>
/// <param name="Permission">Required permission, or null for "authenticated".</param>
/// <param name="IsWebSocket">A WebSocket endpoint.</param>
/// <param name="OptionalIdentity">A public route of a plugin (<c>CliBuilder.AddPublicRoute</c>) that still reads the caller's identity when the request carries a user's bearer token.</param>
public sealed record CliRouteRule(bool IsCliRoute, bool IsPublic, string? Permission, bool IsWebSocket, bool OptionalIdentity = false)
{
    public static readonly CliRouteRule NotCli = new(false, true, null, false);
}

/// <summary>
/// A plugin's routes and the permissions they need on a protected server: <paramref name="Read"/> for GET and HEAD,
/// <paramref name="Write"/> (default: <paramref name="Read"/>) for the other methods. Added with
/// <c>CliBuilder.AddRoutePermission</c>; the longest matching path wins over shorter ones and over the core table.
/// </summary>
/// <param name="Path">A path under a CLI prefix, e.g. <c>/api/v1/qcli/databases</c>, covering everything below it.</param>
/// <param name="Read">Permission for GET and HEAD.</param>
/// <param name="Write">Permission for the other methods; null = <paramref name="Read"/>.</param>
/// <param name="Public">The routes are anonymous (<c>CliBuilder.AddPublicRoute</c>): no sign-in, no permission; a user's bearer token is still read for the routes that want to know who calls.</param>
public sealed record CliRoutePermission(string Path, string Read, string? Write = null, bool Public = false);

/// <summary>
/// A route a signed-in caller may use even when they lack the users plugin's <c>ServerAccessPermission</c>
/// (<c>CliBuilder.AddSelfServiceRoute</c>): the exact method and an exact path, or, when <see cref="Prefix"/> is set, the path
/// and everything below it (declared with a trailing <c>/*</c>).
/// </summary>
public sealed record CliSelfServiceRoute(string Method, string Path, bool Prefix = false)
{
    /// <summary>Whether this request is the route's.</summary>
    public bool Matches(string method, string path)
    {
        var normalized = (path ?? string.Empty).TrimEnd('/');
        return string.Equals(Method, method, StringComparison.OrdinalIgnoreCase)
            && (normalized.Equals(Path, StringComparison.OrdinalIgnoreCase)
                || Prefix && normalized.StartsWith(Path + "/", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>What the users plugin's <c>ServerAccessPermission</c> refuses with, and how it tells the Console.</summary>
public static class CliServerAccess
{
    public const string Message = "forbidden: this account cannot use this server";
    public const string Code = "server_access";
    /// <summary><see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> key: a <c>bool</c>, set only when the option is set (what <c>auth/me</c> reports as <c>serverAccess</c>).</summary>
    public const string ItemKey = "Qodalis.Cli.ServerAccess";

    /// <summary>Whether the principal may use the server given the option's permission: it holds it, or the plugin vouches for it.</summary>
    public static bool Holds(CliPrincipal principal, string permission) => principal.ServerAccessGranted || principal.Can(permission);

    /// <summary><c>GET</c> (and <c>HEAD</c>) <c>/api/v1/qcli/auth/me</c>.</summary>
    public static bool IsAuthMe(string method, string? path) =>
        (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        && string.Equals((path ?? string.Empty).TrimEnd('/'), "/api/v1/qcli/auth/me", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Permission table for CLI server routes when the server is protected
/// (users plugin <c>ProtectServer</c>). Users-plugin routes are authenticated here and
/// authorized by their own controllers.
/// </summary>
public static class CliRoutePolicy
{
    public const string CommandsExecute = "commands:execute";
    public const string FilesRead = "files:read";
    public const string FilesWrite = "files:write";
    public const string DataQuery = "data:query";
    /// <summary>Share, change and delete shared saved queries of the data explorer.</summary>
    public const string DataManage = "data:manage";
    public const string JobsRead = "jobs:read";
    public const string JobsEdit = "jobs:edit";
    public const string JobsManage = "jobs:manage";
    public const string LogsRead = "logs:read";
    public const string AuditRead = "audit:read";
    /// <summary>See the event catalog (<c>GET /api/v1/qcli/events/catalog</c>).</summary>
    public const string EventsRead = "events:read";
    public const string AuditClear = "audit:clear";
    /// <summary>Publish an event by hand (<c>POST /api/v1/qcli/events/publish</c>, <c>events publish</c>).</summary>
    public const string EventsPublish = "events:publish";
    /// <summary>Custom event types, the transport, history, connections and dead letters of the event bus.</summary>
    public const string EventsAdmin = "events:admin";

    /// <summary>Pause, resume and purge event groups, replay or discard all dead letters and cancel scheduled events (these can stop every flow and job).</summary>
    public const string EventsOperate = "events:operate";
    /// <summary>See the cache's statistics and keys (<c>GET /api/v1/qcli/cache/stats</c>, <c>/keys</c>, <c>cache stats</c>, <c>cache keys</c>).</summary>
    public const string CacheRead = "cache:read";
    /// <summary>Read an entry's value and clear entries (<c>GET /cache/entry</c>, <c>POST /cache/clear</c>, <c>cache get</c>, <c>cache clear</c>).</summary>
    public const string CacheManage = "cache:manage";
    /// <summary>See the connections to databases and other systems: types, fields and where each is used, never secret values (<c>GET /api/v1/qcli/connections</c>, <c>connections list</c>).</summary>
    public const string ConnectionsRead = "connections:read";
    /// <summary>Create, change, delete, test and set the default of connections.</summary>
    public const string ConnectionsWrite = "connections:write";
    /// <summary>Besides <see cref="ConnectionsRead"/> and config:read, reads the names of the connections for a picker.</summary>
    public const string DataAdmin = "data:admin";
    /// <summary>See the secrets vault: names, owners, versions and where each secret is used, never a value (<c>/api/v1/qcli/secrets</c>, <c>secrets list</c>, <c>secrets status</c>).</summary>
    public const string SecretsRead = "secrets:read";
    /// <summary>Create, change and delete secrets.</summary>
    public const string SecretsWrite = "secrets:write";
    /// <summary>Read the value of a secret (<c>POST /secrets/{name}/reveal</c>, <c>secrets reveal</c>): asks for a reason, audited.</summary>
    public const string SecretsReveal = "secrets:reveal";
    /// <summary>Move plain-text settings into the vault and re-wrap the vault under a new master key.</summary>
    public const string SecretsAdmin = "secrets:admin";
    public const string ShellExecute = "shell:execute";
    public const string AdminAccess = "admin:access";
    /// <summary>Install, update and remove Console plugins from the marketplace (the admin plugin).</summary>
    public const string ConsoleInstall = "console:install";
    /// <summary>
    /// The old name of <see cref="ConsoleInstall"/>, with its old value: equivalent wherever a permission is checked or
    /// granted (<see cref="Qodalis.Cli.Abstractions.CliPermissionAliases"/>), so a grant of it passes a
    /// <c>console:install</c> requirement.
    /// </summary>
    [Obsolete("Use CliRoutePolicy.ConsoleInstall (console:install); dashboard:install stays equivalent.")]
    public const string DashboardInstall = "dashboard:install";
    /// <summary>Restart the server (<c>POST /api/v1/qcli/server/restart</c>, <c>admin restart</c>).</summary>
    public const string ServerRestart = "server:restart";
    /// <summary>Install, update and remove server plugins from the marketplace (the admin plugin; a restart loads them).</summary>
    public const string PluginsInstall = "plugins:install";
    /// <summary>See the available updates and check for them (<c>/api/v1/qcli/updates</c>, the admin plugin; <c>plugins:install</c> may too).</summary>
    public const string UpdatesRead = Qodalis.Cli.Abstractions.Notifications.CliNotificationConstants.UpdatesReadPermission;
    /// <summary>Clear a system notification for every user (<c>DELETE /api/v1/qcli/notifications/{id}?scope=all</c>).</summary>
    public const string NotificationsManage = Qodalis.Cli.Abstractions.Notifications.CliNotificationConstants.ManagePermission;

    /// <summary>The MCP endpoint (Streamable HTTP, stateless).</summary>
    public const string McpPath = "/api/qcli/mcp";

    private static readonly string[] CliPrefixes = ["/api/v1/qcli", "/api/v2/qcli", "/api/qcli", "/api/cli", "/ws/v1/qcli", "/ws/qcli", "/ws/v2/qcli/events"];

    private static readonly string[] PublicGet =
    [
        "/api/qcli/versions", "/api/cli/versions", "/api/v1/qcli/version", "/api/v1/qcli/capabilities",
        "/api/qcli/health", "/api/v1/qcli/health", "/api/cli/health",
        // The probes of a load balancer or an orchestrator: nothing of the server is revealed (contract 29.1); /status/copies stays admin:access
        "/api/v1/qcli/status/live", "/api/v1/qcli/status/ready",
        // The Qodalis Console: which sign-in to show (password form or the host's sign-in).
        "/api/v1/qcli/auth/mode",
    ];

    private static readonly string[] PublicPost = ["/api/v1/qcli/sessions", "/api/v1/qcli/auth/login"];

    private static readonly string[] AdminPrefixes =
    [
        "/api/v1/qcli/status", "/api/v1/qcli/attention", "/api/v1/qcli/plugins", "/api/v1/qcli/config", "/api/v1/qcli/logs",
        "/api/v1/qcli/ws/clients", "/api/v1/qcli/auth/me", "/api/v1/qcli/console",
        "/api/v1/qcli/dashboard",
    ];

    private static readonly string[] FsReadActions = ["ls", "cat", "stat", "download"];

    public static bool IsCliPath(string path) => CliPrefixes.Any(p => IsUnder(path, p));

    /// <summary>The first path segments the server itself uses (<c>/api/v1/qcli/execute</c>, <c>/api/qcli/fs</c>, …): a plugin's public route can never be under them.</summary>
    private static readonly string[] CoreSegments =
    [
        "execute", "fs", "data-explorer", "mcp", "jobs", "audit", "config", "users", "admin", "auth", "sessions", "version", "versions", "capabilities", "commands",
        "health", "status", "attention", "plugins", "logs", "console", "dashboard", "server", "link", "tokens", "notifications", "updates", "events", "shell", "ws", "databases",
        "docker", "portal", "docs", "public-api", "filesystem", "marketplace", "cache", "secrets", "choices", "connections",
    ];

    /// <summary>
    /// Whether a plugin may declare <paramref name="normalizedPath"/> as a public route: it has a plugin segment under a CLI prefix
    /// (not the prefix itself) and that segment is not one the server uses.
    /// </summary>
    public static bool IsPluginOwnedPath(string normalizedPath)
    {
        var prefix = CliPrefixes.FirstOrDefault(p => IsUnder(normalizedPath, p));
        if (prefix == null || normalizedPath.Length <= prefix.Length + 1) return false;
        var first = normalizedPath[(prefix.Length + 1)..].Split('/')[0];
        return first.Length > 0 && !CoreSegments.Contains(first, StringComparer.OrdinalIgnoreCase);
    }

    public static CliRouteRule Resolve(string method, string? rawPath) => Resolve(method, rawPath, null);

    /// <summary>
    /// The rule of a route, with the plugins' <paramref name="routePermissions"/> (<see cref="CliServerOptions.RoutePermissions"/>)
    /// taking precedence over the core table for the paths they declare.
    /// </summary>
    public static CliRouteRule Resolve(string method, string? rawPath, IReadOnlyList<CliRoutePermission>? routePermissions)
    {
        var path = (rawPath ?? string.Empty).TrimEnd('/').ToLowerInvariant();
        if (path.Length == 0 || !IsCliPath(path)) return CliRouteRule.NotCli;

        var isGet = HttpMethodsEquals(method, "GET") || HttpMethodsEquals(method, "HEAD");

        // Changing or deleting a job defined at runtime is jobs:edit, whatever the job is named (a job called `test` is not the `/test` route: only a POST to it is)
        if (IsUnder(path, "/api/v1/qcli/jobs/definitions") && path.Length > "/api/v1/qcli/jobs/definitions/".Length && (HttpMethodsEquals(method, "PUT") || HttpMethodsEquals(method, "DELETE")))
            return new(true, false, JobsEdit, false);

        if (routePermissions is { Count: > 0 } && !HttpMethodsEquals(method, "OPTIONS"))
        {
            CliRoutePermission? match = null;
            foreach (var route in routePermissions)
            {
                if (IsUnder(path, route.Path.TrimEnd('/')) && (match == null || route.Path.Length > match.Path.Length))
                    match = route;
            }
            if (match is { Public: true }) return new(true, true, null, false, OptionalIdentity: true);
            if (match != null) return new(true, false, isGet ? match.Read : match.Write ?? match.Read, false);
        }

        if (path.StartsWith("/ws/", StringComparison.Ordinal))
        {
            if (path is "/ws/v1/qcli/events" or "/ws/qcli/events" or "/ws/v2/qcli/events") return new(true, false, null, true);
            if (path is "/ws/v1/qcli/logs" or "/ws/qcli/logs") return new(true, false, LogsRead, true);
            if (path is "/ws/v1/qcli/shell" or "/ws/qcli/shell" or "/ws/v1/qcli" or "/ws/qcli")
                return new(true, false, ShellExecute, true);
            return new(true, false, null, true);
        }

        if (isGet && PublicGet.Contains(path)) return new(true, true, null, false);
        if (HttpMethodsEquals(method, "POST") && PublicPost.Contains(path)) return new(true, true, null, false);
        if (HttpMethodsEquals(method, "OPTIONS")) return new(true, true, null, false);
        if (IsPublicLinkRoute(method, path)) return new(true, true, null, false);

        if (path is "/api/v1/qcli/execute" or "/api/v1/qcli/execute/stream" or "/api/v1/qcli/execute/stream/answer") return new(true, false, CommandsExecute, false);
        // MCP: POST needs commands:execute (tools are further filtered per command); GET/DELETE only answer 405.
        if (path == McpPath)
            return HttpMethodsEquals(method, "POST") ? new(true, false, CommandsExecute, false) : new(true, true, null, false);
        if (IsUnder(path, "/api/qcli/fs"))
        {
            var action = path.Length > "/api/qcli/fs/".Length ? path["/api/qcli/fs/".Length..].Split('/')[0] : string.Empty;
            return new(true, false, isGet && FsReadActions.Contains(action) ? FilesRead : FilesWrite, false);
        }
        if (IsUnder(path, "/api/qcli/data-explorer")) return new(true, false, DataQuery, false);
        if (IsUnder(path, "/api/v1/qcli/jobs")) return new(true, false, isGet ? JobsRead : JobsManage, false);
        if (IsUnder(path, "/api/v1/qcli/events"))
        {
            var rest = path.Length > "/api/v1/qcli/events/".Length ? path["/api/v1/qcli/events/".Length..] : "";
            var first = rest.Split('/')[0];
            if (first == "publish") return new(true, false, EventsPublish, false);
            // The actions (contract 34): pause, resume, purge and replay-all / discard-all of a group, and the older replay / discard by ids. The gate asks only events:read; the controller asks events:operate and
            // audits the refusal, so a holder of events:operate without events:admin can use them, as the commands already allow
            if (!isGet && IsEventAction(rest)) return new(true, false, EventsRead, false);
            if (first is "connections" or "dead-letters" or "subscribers" or "stats") return new(true, false, EventsAdmin, false);
            // The queues (contract 28 and 32): the groups and the scheduled list need events:admin. Acting on a group and cancelling a scheduled event need events:operate, which the controller
            // checks and audits itself (a refusal must leave its entry, so the gate in front asks only what a reader of the list has)
            if (first == "groups" || (first == "scheduled" && isGet)) return new(true, false, EventsAdmin, false);
            // The numbers of one type (`/types/<type>/stats`); `/history?subscriber=` is admin too, which the route checks itself
            if (first == "types" && rest.EndsWith("/stats", StringComparison.Ordinal)) return new(true, false, EventsAdmin, false);
            // Custom types: read to list, admin to change; catalog, transport and history are read
            if (first == "types" && !isGet) return new(true, false, EventsAdmin, false);
            return new(true, false, EventsRead, false);
        }
        // The connected sockets (the old name of events/connections)
        if (IsUnder(path, "/api/v1/qcli/ws/clients")) return new(true, false, EventsAdmin, false);
        // The cache: statistics and keys are read, an entry's value and clearing are manage
        if (IsUnder(path, "/api/v1/qcli/cache"))
        {
            var rest = path.Length > "/api/v1/qcli/cache/".Length ? path["/api/v1/qcli/cache/".Length..].Split('/')[0] : "";
            return new(true, false, isGet && rest is "stats" or "keys" ? CacheRead : CacheManage, false);
        }
        // The secrets vault: every route needs secrets:read at the gate, each route then asks for its own permission (write, reveal, admin)
        if (IsUnder(path, "/api/v1/qcli/secrets")) return new(true, false, SecretsRead, false);
        // Connections: reads need connections:read, everything else connections:write. The names of the connections feed pickers: any one of connections:read, config:read or data:admin
        // reads them (the route checks which), so a signed-in caller passes the gate
        if (IsUnder(path, "/api/v1/qcli/connections"))
            return isGet && string.Equals(path.TrimEnd('/'), "/api/v1/qcli/connections/choices", StringComparison.OrdinalIgnoreCase)
                ? new(true, false, null, false)
                : new(true, false, isGet ? ConnectionsRead : ConnectionsWrite, false);
        if (IsUnder(path, "/api/v1/qcli/audit")) return new(true, false, isGet ? AuditRead : AuditClear, false);
        // Config providers: config:read to see, config:write to change (the admin plugin's auth also applies)
        if (IsUnder(path, "/api/v1/qcli/config"))
            return new(true, false, isGet ? Qodalis.Cli.Abstractions.Config.CliConfigPermissions.Read : Qodalis.Cli.Abstractions.Config.CliConfigPermissions.Write, false);
        // Restart: admin:access to see the status, server:restart to restart
        if (IsUnder(path, "/api/v1/qcli/server/restart")) return new(true, false, isGet ? AdminAccess : ServerRestart, false);
        if (AdminPrefixes.Any(p => IsUnder(path, p))) return new(true, false, AdminAccess, false);

        return new(true, false, null, false);
    }

    /// <summary>
    /// Users plugin link requests: <c>POST /api/v1/qcli/link</c> (a terminal asks to be linked) and
    /// <c>GET /api/v1/qcli/link/{linkId}</c> (it polls; the link id is the secret). The approval routes
    /// under <c>/link/code/</c> stay authenticated.
    /// </summary>
    private static bool IsPublicLinkRoute(string method, string path)
    {
        const string link = "/api/v1/qcli/link";
        if (HttpMethodsEquals(method, "POST")) return path == link;
        if (!HttpMethodsEquals(method, "GET") && !HttpMethodsEquals(method, "HEAD")) return false;
        if (!path.StartsWith(link + "/", StringComparison.Ordinal)) return false;
        var rest = path[(link.Length + 1)..];
        return rest.Length > 0 && !rest.Contains('/') && rest != "code";
    }

    /// <summary>The paths under <c>/events</c> of an action: <c>groups/&lt;g&gt;/pause|resume|purge|dead-letters/replay-all|discard-all</c> and <c>dead-letters/replay|discard</c>.</summary>
    private static bool IsEventAction(string rest)
    {
        var parts = rest.Split('/');
        if (parts is ["dead-letters", "replay" or "discard"]) return true;
        return parts is ["groups", _, "pause" or "resume" or "purge"] || parts is ["groups", _, "dead-letters", "replay-all" or "discard-all"];
    }

    private static bool HttpMethodsEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
}
