using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Users.Authorization;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Security;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Users.Middleware;

/// <summary>
/// Authenticates users-plugin routes and — with <see cref="UsersModuleOptions.ProtectServer"/> —
/// every CLI server route and WebSocket (see <see cref="QdRoutePolicy"/>). Sets a
/// <see cref="UsersAuthContext"/> and a core <see cref="QdPrincipal"/> on success.
/// <list type="bullet">
/// <item>HTTP: <c>Authorization: Bearer</c> session token or API token (<c>qd_pat_…</c>), or the external adapter.</item>
/// <item>WebSocket: single-use <c>?ticket=</c> from <c>POST /sessions/ws-ticket</c> (bearer tokens are never
/// accepted in query strings); in adapter mode the adapter may authenticate the upgrade directly
/// (a present Origin must then be allowed or same-origin).</item>
/// <item>CSRF: state-changing requests without a bearer token must not carry a disallowed
/// <c>Origin</c>; in adapter mode they must carry an allowed one. The request's own origin is always allowed.</item>
/// <item><c>host</c> API tokens are refused (403) on every users route and every non-public CLI route and socket, also
/// when the server is not protected; only the host's guards accept them.</item>
/// <item>Sessions with <c>mustChangePassword</c> may only read/end the current session and change their own password.</item>
/// </list>
/// </summary>
public class UsersAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<UsersAuthMiddleware> _logger;

    private const string Base = "/api/v1/qd";
    private const string SessionsPath = Base + "/sessions";

    private static readonly string[] UsersPrefixes =
    [
        Base + "/users",
        Base + "/sessions",
        Base + "/groups",
        Base + "/audit",
        Base + "/tokens",
        Base + "/link",
        Base + "/permissions",
    ];

    public UsersAuthMiddleware(RequestDelegate next, ILogger<UsersAuthMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task Invoke(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var method = context.Request.Method;

        // MCP: the Origin check (403) and the method check (405) run before authentication.
        if (await Qodalis.Server.Mcp.QdMcpGate.TryRejectAsync(context)) return;
        var options = context.RequestServices.GetRequiredService<UsersModuleOptions>();
        var serverOptions = context.RequestServices.GetService<QdServerOptions>() ?? new QdServerOptions();

        var isUsersRoute = IsUsersRoute(path);
        var rule = QdRoutePolicy.Resolve(method, path, serverOptions.RoutePermissions);
        // C1: with the users plugin the shell always needs a users session, even without ProtectServer.
        var isShellSocket = rule.IsWebSocket && rule.Permission == QdRoutePolicy.ShellExecute;
        // A plugin's socket (QdBuilder.AddSocket) answers like the shell: the failure is recorded and the endpoint accepts the
        // upgrade and closes it with a readable code (4401/4403), its permission checked there. A server that is not protected
        // only attaches the identity of a ticket the request carries.
        var isPluginSocket = rule.IsWebSocket && serverOptions.PluginSockets.ContainsKey(path);
        var closesWithCode = isShellSocket || isPluginSocket;
        // The events socket needs a ticket whenever there is a sign-in at all: an unprotected server attaches the identity of the ticket it carries
        var isEventsSocket = rule.IsWebSocket && path is "/ws/v1/qd/events" or "/ws/qd/events" or "/ws/v2/qd/events";
        // Host tokens never reach a non-public CLI route (users routes included), protected server or not; anonymous
        // and cli-token requests are unaffected. Only qd_pat_ bearers are looked up, in the token store alone.
        // Where the request is authenticated next, an expired host token is left to it (401, as any expired token).
        var authenticates = isUsersRoute || isShellSocket || (options.ProtectServer && rule.IsQdRoute)
            || ((isPluginSocket || isEventsSocket) && !string.IsNullOrEmpty(context.Request.Query["ticket"].FirstOrDefault()));
        if (rule.IsQdRoute && !rule.IsPublic && await IsHostTokenAsync(context, path, exceptExpired: authenticates))
        {
            await FailAsync(context, closesWithCode, 403, AuthService.HostTokensCannotUseQdRoutesMessage);
            return;
        }

        // A download ticket (GET/HEAD /api/qd/fs/download?ticket=) stands in for the sign-in: the identity is re-validated on every use and its permissions are read afresh
        if (options.ProtectServer && IsTicketedDownload(context, method, path))
        {
            // A ticket says how the file is delivered: exactly one of inline=1 or attachment=1, checked before the ticket is looked up (400, not 401)
            if ((context.Request.Query["inline"].FirstOrDefault() == "1") == (context.Request.Query["attachment"].FirstOrDefault() == "1"))
            {
                await WriteErrorAsync(context, 400, "A download ticket needs exactly one of inline=1 or attachment=1", "invalid_request");
                return;
            }
            var tickets = context.RequestServices.GetService<Qodalis.Server.FileSystem.FsDownloadTickets>();
            var live = tickets == null ? null : await tickets.ResolveAsync(context.Request.Query["ticket"].FirstOrDefault(), context.RequestAborted);
            if (live == null)
            {
                await WriteErrorAsync(context, 401, "The download ticket is not valid", "invalid_ticket");
                return;
            }
            if (options.ProtectServer && options.ServerAccessPermission is { Length: > 0 } ticketAccess && !live.Can(ticketAccess))
            {
                await WriteErrorAsync(context, 403, QdServerAccess.Message, QdServerAccess.Code);
                return;
            }
            if (!live.Can(QdRoutePolicy.FilesRead))
            {
                await WriteErrorAsync(context, 403, $"permission denied: {QdRoutePolicy.FilesRead}");
                return;
            }
            context.SetQdPrincipal(live);
            await _next(context);
            return;
        }

        // A plugin's public route (AddPublicRoute): anonymous, but a user's bearer token still tells who calls
        if (rule.OptionalIdentity)
        {
            await TryAttachIdentityAsync(context, options);
            await _next(context);
            return;
        }

        if (!authenticates)
        {
            await _next(context);
            return;
        }

        var bootstrap = context.RequestServices.GetService<UsersBootstrapService>();
        if (bootstrap != null)
            await bootstrap.EnsureSeededAsync();

        if (isUsersRoute && !LimitBody(context))
        {
            await WriteErrorAsync(context, 400, "request body too large");
            return;
        }

        var authService = context.RequestServices.GetRequiredService<AuthService>();
        var adapter = context.RequestServices.GetService<IExternalAuthAdapter>();
        var hasBearer = AuthService.BearerToken(context) != null;

        // B9: CSRF protection for state-changing requests that are not bearer-authenticated.
        if (IsStateChanging(method) && !hasBearer && !rule.IsWebSocket)
        {
            var origin = context.Request.Headers.Origin.FirstOrDefault();
            var originAllowed = serverOptions.IsOriginAllowed(origin, context.Request);
            if (!string.IsNullOrEmpty(origin) && serverOptions.AllowedOrigins.Count > 0 && !originAllowed)
            {
                await WriteErrorAsync(context, 403, "origin not allowed");
                return;
            }
            if (adapter != null && !rule.IsPublic && !IsCredentialEndpoint(method, path) && !originAllowed)
            {
                await WriteErrorAsync(context, 403, "origin not allowed");
                return;
            }
        }

        if (rule.IsPublic)
        {
            await _next(context);
            return;
        }

        // Credential endpoints answer 501 in external mode (handled by the controllers).
        if (adapter != null && IsCredentialEndpoint(method, path))
        {
            await _next(context);
            return;
        }

        UsersAuthContext? auth;
        try
        {
            if (rule.IsWebSocket)
            {
                auth = await authService.ConsumeTicketAsync(context.Request.Query["ticket"].FirstOrDefault());
                if (auth == null && adapter != null)
                {
                    // Adapter (cookie) auth rides along with cross-site upgrades: a present
                    // Origin must be allowed (or same-origin), otherwise this is CSWSH.
                    var origin = context.Request.Headers.Origin.FirstOrDefault();
                    if (!string.IsNullOrEmpty(origin) && !serverOptions.IsOriginAllowed(origin, context.Request))
                    {
                        await FailAsync(context, closesWithCode, 403, "origin not allowed");
                        return;
                    }
                    auth = await authService.AuthenticateRequestAsync(context, adapter);
                }
            }
            else
            {
                auth = await authService.AuthenticateRequestAsync(context, adapter);
            }
        }
        catch (UsersApiException ex)
        {
            _logger.LogDebug("Users auth failed for {Path}: {Reason}", path, ex.Message);
            await FailAsync(context, closesWithCode, ex.StatusCode, ex.Message);
            return;
        }

        if (auth == null)
        {
            await FailAsync(context, closesWithCode, 401, "unauthorized");
            return;
        }

        // Host tokens belong to the host's own guarded routes ([QdAuthorize]), never to the CLI's.
        if (auth.IsHostToken)
        {
            await FailAsync(context, closesWithCode, 403, AuthService.HostTokensCannotUseQdRoutesMessage);
            return;
        }

        if (auth.User.MustChangePassword && !IsAllowedWhilePasswordChangeRequired(method, path, auth.User))
        {
            await FailAsync(context, closesWithCode, 403, AuthService.PasswordChangeRequiredMessage);
            return;
        }

        // Server access (users option ServerAccessPermission): an account without it uses only the self-service routes.
        // Only a protected server applies it (R3: an unprotected one behaves as if the option were unset).
        var serverAccess = options.ProtectServer && options.ServerAccessPermission is { Length: > 0 } accessPermission ? auth.HasServerAccess(accessPermission) : (bool?)null;
        var lacksServerAccess = serverAccess == false;
        if (serverAccess != null) context.Items[QdServerAccess.ItemKey] = serverAccess.Value;
        if (lacksServerAccess && !await IsSelfServiceAsync(context, method, path, auth.User, serverOptions))
        {
            // events/logs upgrades: a bare 403 (no body); the shell and plugin sockets close with 4403 instead (FailAsync)
            if (rule.IsWebSocket && !closesWithCode)
            {
                context.Response.StatusCode = 403;
                return;
            }
            await FailAsync(context, closesWithCode, 403, QdServerAccess.Message, QdServerAccess.Code);
            return;
        }

        // The shell endpoint checks shell:execute itself and closes with 4403 (C5).
        // auth/me answers an account without server access (admin:access is not needed to be told so).
        if (!isUsersRoute && !closesWithCode && rule.Permission != null && !auth.Can(rule.Permission) && !(lacksServerAccess && IsAuthMe(method, path)))
        {
            if (rule.IsWebSocket)
            {
                context.Response.StatusCode = 403;
                return;
            }
            await WriteErrorAsync(context, 403, $"permission denied: {rule.Permission}");
            return;
        }

        context.SetUsersAuth(auth);
        var principal = auth.ToQdPrincipal();
        // Lets a shell opened by an adapter user be re-validated through the adapter later.
        if (rule.IsWebSocket && auth.ExternalRequest != null)
            authService.BindExternalRequest(principal, auth.ExternalRequest);
        context.SetQdPrincipal(principal);
        // Host code (e.g. a host processor's services) reads HttpContext.User; keep a user the host already set.
        if (options.SetHostUser && context.User.Identity?.IsAuthenticated != true)
            context.User = QdHostUser.Create(principal, auth.User.Email, auth.ApiToken);
        await _next(context);
    }

    /// <summary>
    /// The caller's identity on a public route: a user's bearer token (session or CLI token) is read and the principal
    /// set; anything else (no token, an invalid or expired one, a host token, a password change pending) leaves the
    /// request anonymous.
    /// </summary>
    private static bool IsTicketedDownload(HttpContext context, string method, string path) =>
        (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
        && string.Equals(path.TrimEnd('/'), "/api/qd/fs/download", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(context.Request.Query["ticket"].FirstOrDefault());

    private async Task TryAttachIdentityAsync(HttpContext context, UsersModuleOptions options)
    {
        if (AuthService.BearerToken(context) == null) return;
        try
        {
            var authService = context.RequestServices.GetRequiredService<AuthService>();
            var auth = await authService.AuthenticateRequestAsync(context, context.RequestServices.GetService<IExternalAuthAdapter>());
            if (auth == null || auth.IsHostToken || auth.User.MustChangePassword) return;
            // R4: an account without server access is anonymous on a public route
            if (options.ProtectServer && options.ServerAccessPermission is { Length: > 0 } access && !auth.HasServerAccess(access)) return;
            context.SetUsersAuth(auth);
            var principal = auth.ToQdPrincipal();
            context.SetQdPrincipal(principal);
            if (options.SetHostUser && context.User.Identity?.IsAuthenticated != true)
                context.User = QdHostUser.Create(principal, auth.User.Email, auth.ApiToken);
        }
        catch (Exception ex) when (ex is UsersApiException)
        {
            _logger.LogDebug("Optional identity ignored: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// The host-token check. A store that fails here is logged and ignored: the request goes on as it would without the
    /// check (an unprotected route passes; a protected one authenticates and reads the store again).
    /// </summary>
    private async Task<bool> IsHostTokenAsync(HttpContext context, string path, bool exceptExpired)
    {
        try
        {
            return await context.RequestServices.GetRequiredService<AuthService>().IsHostApiTokenAsync(context, exceptExpired);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Host-token check skipped for {Path}: the API token store failed: {Failure}", path, QdLogSafe.Failure(ex));
            return false;
        }
    }

    /// <summary>
    /// Shell sockets are not rejected here: the failure is recorded and the shell endpoint accepts
    /// the upgrade and closes it with a readable code (4401/4403). Other requests get an HTTP error.
    /// </summary>
    private async Task FailAsync(HttpContext context, bool isShellSocket, int status, string message, string? code = null)
    {
        if (isShellSocket)
        {
            context.Items[QdAuthFailure.ItemKey] = new QdAuthFailure(status, message);
            await _next(context);
            return;
        }
        await WriteErrorAsync(context, status, message, code);
    }

    private static bool LimitBody(HttpContext context)
    {
        if (context.Request.ContentLength > UsersValidation.MaxBodyBytes) return false;
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = UsersValidation.MaxBodyBytes;
        return true;
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string message, string? code = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(
            System.Text.Json.JsonSerializer.Serialize(new ErrorResponse(message, code)));
    }

    private static bool IsStateChanging(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method) || HttpMethods.IsPatch(method);

    private static bool IsAuthMe(string method, string path) => QdServerAccess.IsAuthMe(method, path);

    /// <summary>
    /// Routes an account without server access may still use: <c>GET auth/me</c>, sign-out, its own password change, its own
    /// API tokens and the routes registered with <c>QdBuilder.AddSelfServiceRoute</c> (the identity plugin's own-account
    /// routes among them).
    /// </summary>
    internal static async Task<bool> IsSelfServiceAsync(HttpContext context, string method, string path, User user, QdServerOptions serverOptions)
    {
        var trimmed = path.TrimEnd('/');
        if (IsAuthMe(method, trimmed)) return true;
        if (HttpMethods.IsDelete(method) && string.Equals(trimmed, SessionsPath + "/current", StringComparison.OrdinalIgnoreCase)) return true;
        // R1: the password route is self-service only when the id or name resolves to the caller's own account
        if (HttpMethods.IsPut(method) && PasswordTarget(trimmed) is { } target
            && context.RequestServices.GetService<UsersService>() is { } users
            && await users.FindUserAsync(target) is { } resolved && resolved.Id == user.Id) return true;
        var tokens = Base + "/tokens";
        if (trimmed.Equals(tokens, StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith(tokens + "/", StringComparison.OrdinalIgnoreCase)) return true;
        return serverOptions.SelfServiceRoutes.Any(r => r.Matches(method, trimmed));
    }

    /// <summary>GET/DELETE /sessions/current and PUT /users/{self}/password.</summary>
    internal static bool IsAllowedWhilePasswordChangeRequired(string method, string path, User user)
    {
        var trimmed = path.TrimEnd('/');
        if ((HttpMethods.IsGet(method) || HttpMethods.IsDelete(method)) &&
            string.Equals(trimmed, SessionsPath + "/current", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!HttpMethods.IsPut(method)) return false;
        var target = PasswordTarget(trimmed);
        return target != null &&
               (target == user.Id || string.Equals(target, user.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Logout, verify-password and password change: 501 in external mode.</summary>
    private static bool IsCredentialEndpoint(string method, string path)
    {
        var trimmed = path.TrimEnd('/');
        if (HttpMethods.IsDelete(method) && string.Equals(trimmed, SessionsPath + "/current", StringComparison.OrdinalIgnoreCase))
            return true;
        if (HttpMethods.IsPut(method) && PasswordTarget(trimmed) != null) return true;
        return HttpMethods.IsPost(method) && UserSubresource(trimmed, "verify-password") != null;
    }

    private static string? PasswordTarget(string trimmedPath) => UserSubresource(trimmedPath, "password");

    /// <summary>For <c>/users/{x}/{sub}</c> returns the unescaped <c>x</c>.</summary>
    private static string? UserSubresource(string trimmedPath, string sub)
    {
        const string prefix = Base + "/users/";
        if (!trimmedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var segments = trimmedPath[prefix.Length..].Split('/');
        return segments.Length == 2 && segments[1].Equals(sub, StringComparison.OrdinalIgnoreCase)
            ? Uri.UnescapeDataString(segments[0])
            : null;
    }

    /// <summary>
    /// Segment-aware prefix match: "/api/v1/qd/users" matches "/api/v1/qd/users"
    /// and "/api/v1/qd/users/..." but not "/api/v1/qd/users-something".
    /// </summary>
    private static bool IsUsersRoute(string path)
    {
        foreach (var prefix in UsersPrefixes)
        {
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
