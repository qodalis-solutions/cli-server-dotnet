using Microsoft.AspNetCore.Http;

namespace Qodalis.Cli.Security;

/// <summary>
/// Server-wide security options for the CLI server (configured through <c>CliBuilder</c>).
/// </summary>
public sealed class CliServerOptions
{
    /// <summary>
    /// Enables the interactive shell WebSockets (<c>/ws/v1/qcli/shell</c>, <c>/ws/qcli/shell</c>,
    /// <c>/ws/v1/qcli</c>, <c>/ws/qcli</c>). Default <c>false</c>.
    /// </summary>
    public bool EnableShell { get; set; }

    /// <summary>
    /// This copy's id among the copies of a server: the option, else <c>QCLI_INSTANCE_ID</c>, else a random UUID made at start. It is in
    /// <c>GET /api/v1/qcli/status</c> as <c>instanceId</c> and given to the event transport; it never goes into an event.
    /// </summary>
    public string? InstanceId { get; set; }

    /// <summary>
    /// This deployment's id (letters, digits, <c>-</c> and <c>_</c>, at most 32): the option, else <c>QCLI_DEPLOYMENT_ID</c>, else <c>default</c>. It is part of the default key prefix of
    /// the Redis cache (<c>qcli:cache:&lt;id&gt;:</c>) and of the RabbitMQ events exchange (<c>qcli.events.&lt;id&gt;</c>), so deployments that share a Redis or a broker do not
    /// read each other's data.
    /// </summary>
    public string? DeploymentId { get; set; }

    /// <summary>The deployment id when none is set.</summary>
    public const string DefaultDeploymentId = "default";

    /// <summary>The deployment id (option, else <c>QCLI_DEPLOYMENT_ID</c>, else <c>default</c>); never null; throws <see cref="InvalidOperationException"/> for an id that is not letters, digits, <c>-</c> and <c>_</c>, at most 32.</summary>
    public string ResolveDeploymentId()
    {
        var id = (!string.IsNullOrWhiteSpace(DeploymentId) ? DeploymentId : Environment.GetEnvironmentVariable("QCLI_DEPLOYMENT_ID"))?.Trim();
        if (string.IsNullOrEmpty(id)) return DefaultDeploymentId;
        if (id.Length > 32 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidOperationException("deploymentId is letters, digits, - and _, at most 32 characters");
        return id;
    }

    /// <summary>
    /// The events transport: <c>memory</c> ignores transport plugins; <c>database</c> or <c>rabbitmq</c> fails the start when that plugin is not
    /// mounted; unset (and <c>QCLI_EVENTS_TRANSPORT</c> unset): the mounted transport plugin, else memory.
    /// </summary>
    public string? EventsTransport { get; set; }

    /// <summary>
    /// Keep the event numbers behind <c>GET /events/stats</c> (per type and per subscriber, with a history; contract 27.1). Unset: on, unless <c>QCLI_EVENT_STATS=0</c>;
    /// <c>false</c> turns the counters and the sampler off, and the routes answer <c>{ "enabled": false }</c>.
    /// </summary>
    public bool? EventStats { get; set; }

    /// <summary>Whether the event numbers are kept (the option, else <c>QCLI_EVENT_STATS</c>, on by default).</summary>
    public bool EventStatsEnabled() => EventStats ?? Environment.GetEnvironmentVariable("QCLI_EVENT_STATS")?.Trim() != "0";

    /// <summary>The server's cache (contract section 11): the options and their environment variables.</summary>
    public CliCacheSettings Cache { get; } = new();

    /// <summary>Limits of the events sockets (contract 3A.4).</summary>
    public CliSocketLimits Sockets { get; } = new();

    /// <summary>Shell access, limits and environment (see <see cref="CliShellOptions"/>).</summary>
    public CliShellOptions Shell { get; } = new();

    /// <summary>
    /// Origins allowed for CORS and WebSocket upgrades (e.g. <c>http://localhost:4300</c>;
    /// <c>http://127.0.0.1:*</c> matches any port). Empty = CORS not configured by the library
    /// and no Origin restriction on WebSockets.
    /// </summary>
    public List<string> AllowedOrigins { get; } = [];

    /// <summary>
    /// Host names a server <b>without sign-in</b> answers besides localhost and IP addresses (also <c>QCLI_ALLOWED_HOSTS</c>, comma separated, and the hosts of
    /// <see cref="AllowedOrigins"/>; <c>*</c> accepts every name, <c>*.example.com</c> a domain). Any other <c>Host</c> is refused with 403 <c>host_not_allowed</c>:
    /// DNS rebinding must not make a page "same origin" with a server that treats every caller as its administrator. A protected server is not affected.
    /// </summary>
    public List<string> AllowedHosts { get; } = [];

    /// <summary>
    /// When true (set by an authentication plugin such as the users plugin with
    /// <c>ProtectServer</c>), every CLI route and socket requires an authenticated
    /// <see cref="CliPrincipal"/> except the public routes (fail closed).
    /// </summary>
    public bool RequireAuthentication { get; set; }

    /// <summary>
    /// On a server without authentication, let callers who are not signed in install server and Console plugins and
    /// change settings (<c>plugins:install</c>, <c>dashboard:install</c>, <c>config:write</c>) through <c>/execute</c>,
    /// MCP and the config API. Default <c>false</c>: those need a signed-in caller (the users plugin, or the admin
    /// Console's sign-in); reading stays open. Unsafe: anyone who reaches the server can then run code on it (a startup
    /// warning says so). Set with <c>CliBuilder.AllowAnonymousAdmin()</c>.
    /// </summary>
    public bool AllowAnonymousAdmin { get; set; }

    /// <summary>
    /// Permissions of plugins' routes on a protected server (<c>CliBuilder.AddRoutePermission</c>), checked before
    /// the core table.
    /// </summary>
    public List<CliRoutePermission> RoutePermissions { get; } = [];

    /// <summary>
    /// Routes usable by a signed-in caller who lacks the users plugin's <c>ServerAccessPermission</c>
    /// (<c>CliBuilder.AddSelfServiceRoute</c>).
    /// </summary>
    public List<CliSelfServiceRoute> SelfServiceRoutes { get; } = [];

    /// <summary>
    /// The WebSocket endpoints plugins serve (<c>CliBuilder.AddSocket</c>), by path: the versioned and the unversioned one
    /// (case-insensitive), both pointing at the same endpoint.
    /// </summary>
    public Dictionary<string, Services.CliPluginSocket> PluginSockets { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when requests are authenticated by the host application rather than by the CLI's own
    /// sign-in (set by an authentication plugin, e.g. the users plugin with <c>UseExternalAuth</c>).
    /// The Qodalis Console then signs in through the host (<c>GET /api/v1/qcli/auth/mode</c>).
    /// </summary>
    public bool ExternalAuthentication { get; set; }

    /// <summary>
    /// The most rows a table may return without paging (default 200; 0 = no limit). A larger
    /// table from a command that does not page (<c>WritePagedTable</c>) is cut to this many rows
    /// and marked <c>truncated</c>, so a terminal never receives thousands of rows at once.
    /// </summary>
    public int MaxTableRows { get; set; } = 200;

    /// <summary>
    /// Seconds a command waits for the answer to a prompt on <c>/execute/stream</c> (server output v2) before the
    /// prompt is cancelled. Default 300. Prompts are held in memory: behind a load balancer, use sticky sessions so
    /// the answer reaches the instance that runs the command.
    /// </summary>
    public int PromptTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Serve the CLI's HTTP routes and sockets (<c>/api/qcli/*</c>, <c>/api/v1/qcli/*</c>, <c>/api/v2/qcli/*</c>,
    /// <c>/api/cli/*</c>, <c>/ws/*</c>). Default <c>true</c>; <c>false</c> (set with <c>CliBuilder.WithoutCliRoutes()</c>)
    /// is for a service that only uses the CLI's services and guards: no controller of core or of a plugin is added
    /// and <c>UseCli()</c> throws. The permission catalog, events and services stay.
    /// </summary>
    public bool CliRoutes { get; set; } = true;

    /// <summary>
    /// MCP endpoint options (<c>POST /api/qcli/mcp</c>); <c>null</c> = disabled (default).
    /// Set with <c>CliBuilder.AddMcp()</c>.
    /// </summary>
    public Qodalis.Cli.Mcp.McpOptions? Mcp { get; set; }

    /// <summary>
    /// True when <paramref name="origin"/> is the request's own origin (same-origin requests, such as
    /// the bundled Qodalis Console, are never cross-site and are always allowed) or is listed in
    /// <see cref="AllowedOrigins"/>.
    /// </summary>
    public bool IsOriginAllowed(string? origin, HttpRequest request)
        => IsSameOrigin(origin, request) || IsOriginAllowed(origin);

    /// <summary>
    /// <see cref="IsOriginAllowed(string?, HttpRequest)"/>, but on a server without sign-in (<paramref name="unprotected"/>) the <c>Host</c> header is no proof of the
    /// own origin: the origin must be listed in <see cref="AllowedOrigins"/> or name a loopback host or an IP address (contract 21.2).
    /// </summary>
    public bool IsOriginAllowed(string? origin, HttpRequest request, bool unprotected)
        => !unprotected ? IsOriginAllowed(origin, request) : IsOriginAllowed(origin) || (!string.IsNullOrEmpty(origin) && CliHostPolicy.IsLoopbackOrIp(CliHostPolicy.Hostname(origin)));

    /// <summary>
    /// True when <paramref name="origin"/> equals <c>Request.Scheme://Request.Host</c> (honours
    /// forwarded headers when the host configured <c>ForwardedHeaders</c>). Scheme and host are compared
    /// case-insensitively and default ports (http:80, https:443) are normalized.
    /// </summary>
    public static bool IsSameOrigin(string? origin, HttpRequest request)
    {
        if (string.IsNullOrEmpty(origin) || !request.Host.HasValue || string.IsNullOrEmpty(request.Scheme))
            return false;
        if (!Uri.TryCreate(origin.TrimEnd('/'), UriKind.Absolute, out var o)) return false;
        if (o.AbsolutePath != "/" || !string.IsNullOrEmpty(o.Query) || !string.IsNullOrEmpty(o.Fragment)) return false;

        var scheme = request.Scheme.ToLowerInvariant() switch
        {
            "ws" => "http",
            "wss" => "https",
            var s => s,
        };
        if (!Uri.TryCreate($"{scheme}://{request.Host.ToUriComponent()}", UriKind.Absolute, out var self))
            return false;

        return string.Equals(o.Scheme, self.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.IdnHost, self.IdnHost, StringComparison.OrdinalIgnoreCase)
            && o.Port == self.Port;
    }

    /// <summary>True when <paramref name="origin"/> is listed in <see cref="AllowedOrigins"/>.</summary>
    public bool IsOriginAllowed(string? origin)
    {
        if (string.IsNullOrEmpty(origin)) return false;
        var o = origin.TrimEnd('/');
        // A copy: the cors config provider replaces the list's items at runtime
        foreach (var allowed in AllowedOrigins.ToArray())
        {
            var a = allowed.TrimEnd('/');
            if (string.Equals(a, o, StringComparison.OrdinalIgnoreCase)) return true;
            if (a.EndsWith(":*", StringComparison.Ordinal))
            {
                var prefix = a[..^1]; // keep the colon
                if (o.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    o.Length > prefix.Length && o[prefix.Length..].All(char.IsDigit))
                    return true;
                if (string.Equals(o, a[..^2], StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }
}

/// <summary>Limits of the events sockets: at most <see cref="PerUser"/> per user and <see cref="Total"/> per server (HTTP 429), and per socket <see cref="QueueEvents"/> queued events or <see cref="QueueBytes"/> bytes.</summary>
public sealed class CliSocketLimits
{
    public int PerUser { get; set; } = 20;
    public int Total { get; set; } = 1000;
    public int QueueEvents { get; set; } = 1000;
    public long QueueBytes { get; set; } = 4 * 1024 * 1024;
}


/// <summary>Options of the server's cache; each has an environment variable as its default (<c>QCLI_CACHE_*</c>).</summary>
public sealed class CliCacheSettings
{
    /// <summary>
    /// <c>memory</c> ignores store plugins; <c>redis</c> or <c>hybrid</c> fails the start when the <c>cache-redis</c> plugin is not mounted and sets its mode; unset (and
    /// <c>QCLI_CACHE_BACKEND</c> unset): the mounted store plugin, else memory.
    /// </summary>
    public string? Backend { get; set; }

    /// <summary>Entries of the memory store (default 10,000; <c>QCLI_CACHE_MAX_ENTRIES</c>).</summary>
    public int? MaxEntries { get; set; }

    /// <summary>Bytes of values of the memory store (default 64 MB; <c>QCLI_CACHE_MAX_BYTES</c>).</summary>
    public long? MaxBytes { get; set; }

    /// <summary>Seconds (default 300; <c>QCLI_CACHE_DEFAULT_TTL</c>).</summary>
    public int? DefaultTtl { get; set; }

    /// <summary>Bytes of JSON of one entry (default 1 MB).</summary>
    public int? MaxEntryBytes { get; set; }

    private static int? EnvInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out var n) && n > 0 ? n : null;

    public string ResolveBackend() => (!string.IsNullOrWhiteSpace(Backend) ? Backend : Environment.GetEnvironmentVariable("QCLI_CACHE_BACKEND"))?.Trim().ToLowerInvariant() ?? "";
    public int ResolveMaxEntries() => MaxEntries ?? EnvInt("QCLI_CACHE_MAX_ENTRIES") ?? 10_000;
    public long ResolveMaxBytes() => MaxBytes ?? (long.TryParse(Environment.GetEnvironmentVariable("QCLI_CACHE_MAX_BYTES"), out var n) && n > 0 ? n : 67_108_864);
    public int ResolveDefaultTtl() => DefaultTtl ?? EnvInt("QCLI_CACHE_DEFAULT_TTL") ?? 300;
    public int ResolveMaxEntryBytes() => MaxEntryBytes ?? 1_048_576;
}
