using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Extensions;

/// <summary>
/// Extension methods for <see cref="IApplicationBuilder"/> to configure CLI WebSocket middleware.
/// </summary>
public static class WebApplicationExtensions
{
    /// <summary>
    /// Adds CLI middleware for WebSocket endpoints (events, logs and — when enabled — shell).
    /// Must be called after <c>UseWebSockets()</c>. Upgrades are checked against
    /// <see cref="QdServerOptions.AllowedOrigins"/> and, when the server is protected, require
    /// a <see cref="QdPrincipal"/> established by the authentication plugin.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The application builder for chaining.</returns>
    public static IApplicationBuilder UseQd(this IApplicationBuilder app)
    {
        if (app.ApplicationServices.GetService<QdServerOptions>()?.QdRoutes == false)
            throw new InvalidOperationException("UseQd() is not available: the CLI routes are turned off (WithoutQdRoutes)");
        LogShellConfiguration(app.ApplicationServices);
        LogAnonymousAdmin(app.ApplicationServices);

        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value;
            var options = context.RequestServices.GetService<QdServerOptions>() ?? new QdServerOptions();

            // Token-mode shell tickets: only here, so the users plugin's controller on the same path is never shadowed
            if (HttpMethods.IsPost(context.Request.Method) && string.Equals(path?.TrimEnd('/'), ShellTicketPath, StringComparison.OrdinalIgnoreCase)
                && options.EnableShell && QdShellAccess.ResolveMode(options.Shell, context.RequestServices.GetService<IQdAuthBridge>() != null) == QdShellAuthModes.Token)
            {
                await IssueShellTicketAsync(context, options);
                return;
            }
            var kind = path switch
            {
                "/ws/v1/qd/events" or "/ws/qd/events" or "/ws/v2/qd/events" => "events",
                "/ws/v1/qd/shell" or "/ws/qd/shell" => "shell",
                "/ws/v1/qd/logs" or "/ws/qd/logs" => "logs",
                "/ws/v1/qd" or "/ws/qd" => "terminal",
                _ => null,
            };

            QdPluginSocket? pluginSocket = null;
            if (kind == null && path != null && options.PluginSockets.TryGetValue(path, out pluginSocket)) kind = "plugin";

            // An unknown path under the socket prefixes is answered at once, with no upgrade
            if (kind == null && path != null && IsUnknownSocketPath(path))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (kind == null)
            {
                await next();
                return;
            }

            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Qodalis.Server.WebSocketMiddleware");
            var isShell = kind is "shell" or "terminal";

            if (isShell && !options.EnableShell && !context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (!context.WebSockets.IsWebSocketRequest)
            {
                logger.LogWarning("Non-WebSocket request to WebSocket endpoint: {Path}", path);
                context.Response.StatusCode = 400;
                return;
            }

            var origin = context.Request.Headers.Origin.FirstOrDefault();
            // A browser sends its Origin on every upgrade: it must be this server's own or a listed one, signed in or not
            // (the shell and plugin sockets keep their rule: checked when origins are listed, else their own close code)
            // (contract 23: every socket of the server, listed origins or not)
            if (!string.IsNullOrEmpty(origin) && !options.IsOriginAllowed(origin, context.Request, QdHostPolicy.Enforcing(options, context.RequestServices)))
            {
                logger.LogWarning("WebSocket upgrade rejected for {Path}: origin not allowed", path);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (isShell)
            {
                await HandleShellAsync(context, options, logger);
                return;
            }

            if (pluginSocket != null)
            {
                await HandlePluginSocketAsync(context, options, pluginSocket);
                return;
            }

            var principal = context.GetQdPrincipal();
            // The events socket needs a ticket whenever the server has a sign-in at all (an unprotected server with an auth plugin too)
            var eventsNeedSignIn = kind is "events" or "logs" && (options.RequireAuthentication || context.RequestServices.GetService<IQdAuthBridge>() != null);
            if (eventsNeedSignIn && principal == null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (kind == "events" && !context.RequestServices.GetRequiredService<IQdEventSocketManager>().CanAccept(principal))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            if (options.RequireAuthentication)
            {
                var rule = QdRoutePolicy.Resolve(context.Request.Method, path, options.RoutePermissions);
                if (principal == null)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (rule.Permission != null && !principal.Can(rule.Permission))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            var remoteAddress = context.Connection.RemoteIpAddress?.ToString();
            switch (kind)
            {
                case "events":
                {
                    logger.LogDebug("Event WebSocket connection accepted");
                    var manager = context.RequestServices.GetRequiredService<IQdEventSocketManager>();
                    var socket = await context.WebSockets.AcceptWebSocketAsync();
                    await manager.HandleConnectionAsync(socket, context.RequestAborted, remoteAddress, principal, path!.Contains("/ws/v2/", StringComparison.Ordinal) ? 2 : 1);
                    break;
                }
                case "logs":
                {
                    var logManager = context.RequestServices.GetRequiredService<IQdLogSocketManager>();
                    var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                    var levelFilter = context.Request.Query["level"].FirstOrDefault();
                    logger.LogDebug("Log WebSocket connection accepted (level={Level})", levelFilter ?? "all");
                    await logManager.HandleConnectionAsync(webSocket, levelFilter, context.RequestAborted, principal);
                    break;
                }
            }
        });

        return app;
    }

    private const string ShellTicketPath = "/api/v1/qd/sessions/ws-ticket";

    /// <summary><c>POST /api/v1/qd/sessions/ws-ticket</c> in shell token mode: the shell token as bearer buys a single-use 30-second ticket.</summary>
    private static async Task IssueShellTicketAsync(HttpContext context, QdServerOptions options)
    {
        var presented = QdShellAccess.PresentedBearerToken(context.Request, readQuery: false);
        if (presented == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
            return;
        }
        if (!QdShellAccess.TokenMatches(presented, options.Shell.Token))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "forbidden" });
            return;
        }
        var ticket = context.RequestServices.GetRequiredService<QdShellTickets>().Issue();
        context.Response.Headers.CacheControl = "no-store";
        if (ticket == null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "too many outstanding tickets" });
            return;
        }
        context.Response.StatusCode = StatusCodes.Status201Created;
        await context.Response.WriteAsJsonAsync(new { ticket, expiresIn = QdShellTickets.LifetimeSeconds });
    }

    /// <summary>Whether <paramref name="path"/> is under a socket prefix (<c>/ws/v&lt;n&gt;/qd/</c>, <c>/ws/qd/</c>) but no socket of this server.</summary>
    private static bool IsUnknownSocketPath(string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(path, @"^/ws/(v\d+/)?qd/.+", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Shell sockets (C1/C5): the upgrade is accepted and failures are reported with a close code
    /// (4404 disabled, 4401 login required/locked, 4403 forbidden) since browsers cannot read the
    /// HTTP status of a failed upgrade. Limits (4429) and timeouts (4408) are enforced by
    /// <see cref="IShellSessionManager"/>.
    /// </summary>
    private static async Task HandleShellAsync(HttpContext context, QdServerOptions options, ILogger logger)
    {
        var remoteAddress = context.Connection.RemoteIpAddress?.ToString();

        if (!options.EnableShell)
        {
            var disabled = await context.WebSockets.AcceptWebSocketAsync();
            await ShellSessionManager.CloseWithAsync(disabled, QdShellCloseCodes.Disabled, QdShellAccess.ShellDisabled);
            return;
        }

        var bridge = context.RequestServices.GetService<IQdAuthBridge>();
        var access = await QdShellAccess.AuthorizeAsync(context, options.Shell, bridge != null, logger,
            context.RequestServices.GetService<QdShellTickets>());
        var webSocket = await context.WebSockets.AcceptWebSocketAsync();

        if (!access.Allowed)
        {
            // Never log the presented token or the command.
            logger.LogInformation("Shell connection refused (auth={AuthMode}, remote={Remote}, code={Code}, reason={Reason})",
                access.Mode, remoteAddress, access.CloseCode, access.Reason);
            await ShellSessionManager.CloseWithAsync(webSocket, access.CloseCode, access.Reason);
            return;
        }

        var query = context.Request.Query;
        int.TryParse(query["cols"], out var cols);
        int.TryParse(query["rows"], out var rows);

        var shellManager = context.RequestServices.GetRequiredService<IShellSessionManager>();
        await shellManager.HandleShellSessionAsync(webSocket, new ShellSessionRequest
        {
            Cols = cols > 0 ? cols : 80,
            Rows = rows > 0 ? rows : 24,
            Command = query["cmd"].FirstOrDefault(),
            AuthMode = access.Mode,
            Principal = access.Principal,
            AuthBridge = access.Principal != null ? bridge : null,
            RemoteAddress = remoteAddress,
        }, context.RequestAborted);
    }

    /// <summary>
    /// A plugin's socket (<see cref="QdBuilder.AddSocket"/>), checked as the shell socket is: the origin was checked
    /// before (403), then the upgrade is accepted and a refusal closes it with a readable code: 4401 <c>login required</c>
    /// (a protected server, no valid ticket), 4403 <c>forbidden</c> (missing the socket's permission) or the auth plugin's
    /// own 403 text (host tokens, password change). A server without sign-in serves it to anyone.
    /// </summary>
    private static async Task HandlePluginSocketAsync(HttpContext context, QdServerOptions options, QdPluginSocket endpoint)
    {
        var principal = context.GetQdPrincipal();
        var failure = context.Items.TryGetValue(QdAuthFailure.ItemKey, out var f) ? f as QdAuthFailure : null;
        var code = 0;
        var reason = string.Empty;
        if (failure?.StatusCode == StatusCodes.Status403Forbidden)
        {
            (code, reason) = (QdShellCloseCodes.Forbidden, QdShellAccess.CloseReason(failure.Message));
        }
        else if (options.RequireAuthentication && principal == null)
        {
            (code, reason) = (QdShellCloseCodes.Unauthorized, QdShellAccess.LoginRequired);
        }
        else if (principal != null && endpoint.Permission != null && !principal.Can(endpoint.Permission))
        {
            // Whenever a caller is known (a ticket the users middleware accepted), whatever RequireAuthentication says
            (code, reason) = (QdShellCloseCodes.Forbidden, QdShellAccess.Forbidden);
        }

        var webSocket = await context.WebSockets.AcceptWebSocketAsync();
        if (code != 0)
        {
            await ShellSessionManager.CloseWithAsync(webSocket, code, reason);
            return;
        }

        var sessions = context.RequestServices.GetRequiredService<QdPluginSocketSessions>();
        await sessions.RunAsync(endpoint, new QdPluginSocketConnection(context, webSocket, principal),
            context.RequestServices.GetService<IQdAuthBridge>(), options.Shell.EffectiveSessionCheckInterval);
    }

    /// <summary>Startup WARNING when callers who are not signed in may install plugins and change settings.</summary>
    private static void LogAnonymousAdmin(IServiceProvider services)
    {
        var options = services.GetService<QdServerOptions>();
        if (options is not { AllowAnonymousAdmin: true } || options.RequireAuthentication) return;
        services.GetRequiredService<ILoggerFactory>().CreateLogger("Qodalis.Server.Security").LogWarning(
            "WARNING: AllowAnonymousAdmin is on and the server has no sign-in: anyone who can reach this server may install " +
            "server and Console plugins and change settings ({Permissions}), which runs code on it.",
            string.Join(", ", CliCommandPermissions.SignInRequired));
    }

    /// <summary>Startup diagnostics: ERROR when the shell is locked, WARNING when anonymous.</summary>
    private static void LogShellConfiguration(IServiceProvider services)
    {
        var options = services.GetService<QdServerOptions>();
        if (options is not { EnableShell: true }) return;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Qodalis.Server.Shell");
        var mode = QdShellAccess.ResolveMode(options.Shell, services.GetService<IQdAuthBridge>() != null);
        switch (mode)
        {
            case QdShellAuthModes.Locked:
                logger.LogError(
                    "The shell is enabled but locked: no access mode is configured, every shell connection will be refused (4401). " +
                    "Install the users plugin (shell:execute permission), or configure cli.EnableShell(o => o.Token = \"...\"), " +
                    "o.Authorize = ctx => ..., or (unsafe) o.AllowAnonymous = true.");
                break;
            case QdShellAuthModes.Anonymous:
                logger.LogWarning("WARNING: shell is enabled without authentication (AllowAnonymous): anyone who can reach this server gets a shell.");
                break;
            default:
                logger.LogInformation("Shell enabled (auth={AuthMode})", mode);
                break;
        }
    }
}
