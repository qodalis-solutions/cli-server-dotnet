using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Qodalis.Server.Security;

/// <summary>
/// Which <c>Host</c> an unprotected server answers (contract 21.2). DNS rebinding lets any page be "same origin" with a server it reaches by a name it
/// controls, so a server without sign-in (which treats every caller as its administrator) accepts a domain name only when it is listed
/// (<see cref="QdServerOptions.AllowedHosts"/>, <c>QD_ALLOWED_HOSTS</c>, or the host of an allowed origin; <c>*</c> accepts every name, for a deployment that
/// chose to). Loopback names and IP literals are always accepted. A protected server is not affected: a page that rebinds a name has no session.
/// </summary>
public static class QdHostPolicy
{
    /// <summary>The variable that lists the host names an unprotected server answers (comma separated).</summary>
    public const string EnvironmentVariable = "QD_ALLOWED_HOSTS";

    /// <summary>The host name of a <c>Host</c> header value, a URL or an origin: lower case, no port, no brackets of an IPv6 literal.</summary>
    public static string Hostname(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        var scheme = v.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0) v = v[(scheme + 3)..];
        var end = v.IndexOfAny(['/', '?', '#']);
        if (end >= 0) v = v[..end];
        if (v.StartsWith('['))
        {
            var close = v.IndexOf(']');
            return close < 0 ? v[1..] : v[1..close];
        }
        var colon = v.LastIndexOf(':');
        return colon >= 0 && v[(colon + 1)..].All(char.IsDigit) ? v[..colon] : v;
    }

    /// <summary><c>localhost</c>, <c>*.localhost</c> or an IP literal: a name no other site can point at the server from a browser's point of view.</summary>
    public static bool IsLoopbackOrIp(string hostname) =>
        hostname == "localhost" || hostname.EndsWith(".localhost", StringComparison.Ordinal) || IPAddress.TryParse(hostname, out _);

    /// <summary>The names an unprotected server accepts besides loopback and IP literals.</summary>
    public static IReadOnlyList<string> Names(QdServerOptions options) =>
    [
        .. options.AllowedHosts.Concat((Environment.GetEnvironmentVariable(EnvironmentVariable) ?? "").Split(','))
            .Concat(options.AllowedOrigins.Select(o => o.Contains('*') ? "" : o))
            .Select(Hostname).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal),
    ];

    /// <summary>Whether this server has no sign-in at all (decided live: an auth plugin may mount after the server was built).</summary>
    public static bool Enforcing(QdServerOptions options, IServiceProvider services) =>
        !options.RequireAuthentication && services.GetService<IQdAuthBridge>() == null;

    /// <summary>Whether a host name may reach an unprotected server.</summary>
    public static bool Knows(QdServerOptions options, string? host)
    {
        var name = Hostname(host);
        if (name.Length == 0 || IsLoopbackOrIp(name)) return true;
        foreach (var entry in Names(options))
        {
            if (entry == "*" || entry == name) return true;
            if (entry.StartsWith("*.", StringComparison.Ordinal) && name.EndsWith(entry[1..], StringComparison.Ordinal) && name.Length > entry.Length - 1) return true;
        }
        return false;
    }

    /// <summary>The rejection of an HTTP request or upgrade made to a name an unprotected server does not answer; null when it may go on.</summary>
    public static bool IsRefused(HttpContext context)
    {
        var options = context.RequestServices.GetService<QdServerOptions>();
        if (options == null || !Enforcing(options, context.RequestServices)) return false;
        // The probes of a load balancer or an ingress come with whatever Host it sends; they answer a fixed word and reveal nothing (contract 29.1 and section 32)
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && context.Request.Path.Value?.TrimEnd('/') is { } probe
            && (probe.Equals("/api/v1/qd/status/live", StringComparison.OrdinalIgnoreCase) || probe.Equals("/api/v1/qd/status/ready", StringComparison.OrdinalIgnoreCase))) return false;
        if (context.Request.Host.HasValue && !Knows(options, context.Request.Host.Host)) return true;
        // With forwarded hosts trusted (the host configured ForwardedHeaders with XForwardedHost) the app builds its URLs from the forwarded host, so that one
        // must be allowed as well as the Host the connection carries (contract 23). When the forwarded-headers middleware ran before this guard, the
        // Host is already the forwarded one and the connection's own is kept in X-Original-Host
        var forwarded = context.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>()?.Value;
        if (forwarded == null || !forwarded.ForwardedHeaders.HasFlag(Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost)) return false;
        foreach (var header in new[] { "X-Forwarded-Host", "X-Original-Host" })
            foreach (var value in context.Request.Headers[header])
                foreach (var host in (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (!Knows(options, host)) return true;
        return false;
    }
}

/// <summary>Puts the host guard first in the pipeline whatever order the host called its middleware in (it must also cover routes mapped before <c>UseQd()</c>).</summary>
internal sealed class QdHostGuardStartupFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (context, nextMiddleware) =>
        {
            if (QdHostPolicy.IsRefused(context))
            {
                // A browser gets the server's own 403 page; /api, /ws and every other request keep the JSON answer
                if (context.RequestServices.GetService<Qodalis.Server.ErrorPages.QdErrorPages>() is { } pages
                    && Qodalis.Server.ErrorPages.QdErrorPageText.WantsHtmlPage(context.Request.Method, context.Request.Headers.Accept.ToString())
                    && !Qodalis.Server.ErrorPages.QdErrorPageText.IsApiPath(context.Request.Path.Value))
                {
                    await pages.RenderAsync(context, Qodalis.Server.ErrorPages.QdErrorPageStatus.Forbidden);
                    return;
                }
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("""{"error":"forbidden: this host name is not allowed on a server without sign-in (set AllowedHosts or QD_ALLOWED_HOSTS)","code":"host_not_allowed"}""");
                return;
            }
            await nextMiddleware();
        });
        next(app);
    };
}
