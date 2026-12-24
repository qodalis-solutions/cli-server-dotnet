using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Qodalis.Cli.Security;

/// <summary>
/// Global MVC filter: when <see cref="CliServerOptions.RequireAuthentication"/> is on, CLI routes
/// without an authenticated <see cref="CliPrincipal"/> answer 401 (fail closed even when the
/// authentication middleware is missing), and the route's permission is enforced (403).
/// Host routes outside the CLI namespace are not affected.
/// </summary>
public sealed class CliAuthenticationGuardFilter : IAsyncActionFilter, IOrderedFilter
{
    // Runs after plugin filters that may short-circuit first (e.g. 501 in external-auth mode).
    public int Order => int.MinValue + 2000;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;

        // MCP: the Origin check (403) and the method check (405) run before authentication.
        var mcp = Qodalis.Cli.Mcp.CliMcpGate.Check(http);
        if (mcp != null)
        {
            if (mcp.Allow != null) http.Response.Headers.Allow = mcp.Allow;
            context.Result = new JsonResult(new { error = mcp.Error }) { StatusCode = mcp.StatusCode };
            return;
        }

        if (CliAuthenticationGuard.Check(http) is { } refusal)
        {
            context.Result = refusal;
            return;
        }

        await next();
    }
}

/// <summary>
/// The authentication and permission check of <see cref="CliAuthenticationGuardFilter"/> on its own: 401 without a signed-in
/// user and 403 without the route's permission, when the server requires authentication.
/// </summary>
public static class CliAuthenticationGuard
{
    /// <summary>The refusal (401 or 403) for this request, or <c>null</c> when it may go on.</summary>
    public static JsonResult? Check(HttpContext http)
    {
        var options = http.RequestServices.GetService<CliServerOptions>();
        if (options?.RequireAuthentication != true) return null;
        var rule = CliRoutePolicy.Resolve(http.Request.Method, http.Request.Path.Value, options.RoutePermissions);
        if (!rule.IsCliRoute || rule.IsPublic) return null;
        var principal = http.GetCliPrincipal();
        if (principal == null) return new JsonResult(new { error = "unauthorized" }) { StatusCode = 401 };
        // auth/me tells an account the users plugin's ServerAccessPermission refuses so (serverAccess: false), without admin:access
        if (rule.Permission != null && !principal.Can(rule.Permission)
            && !(http.Items.TryGetValue(CliServerAccess.ItemKey, out var access) && access is false && CliServerAccess.IsAuthMe(http.Request.Method, http.Request.Path.Value)))
            return new JsonResult(new { error = $"permission denied: {rule.Permission}" }) { StatusCode = 403 };
        return null;
    }
}

/// <summary>
/// Runs the <see cref="CliAuthenticationGuard"/> check as an authorization filter, that is before model binding: an action that
/// takes a large body puts it on top, so a request that is not signed in is refused before its body is read.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class CliAuthorizeBeforeBodyAttribute : Attribute, IAsyncAuthorizationFilter
{
    /// <inheritdoc />
    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (CliAuthenticationGuard.Check(context.HttpContext) is { } refusal) context.Result = refusal;
        return Task.CompletedTask;
    }
}
