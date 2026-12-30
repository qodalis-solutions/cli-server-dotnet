using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The published sites themselves, served at the server's root by host name and path: the middleware the plugin adds in front of the host's pipeline (a startup filter, so
/// it needs no call in <c>Program.cs</c> and is reachable without signing in). GET and HEAD only, never <c>/api/</c>, <c>/ws/</c> or <c>/qd/</c>. It finds the site of the
/// request by host and path, then: a trailing slash is a 301 to the path without it; a file of the active version is a 200 (<c>ETag</c>, 304 on <c>If-None-Match</c>);
/// else a redirect is a 301; else the version's <c>/404</c> file with 404. A site without prefix and hosts hands the request on to the host application first (a route of the host or another plugin wins); what nobody serves comes back through <see cref="NotFoundOwner"/>, which answers with the site's 404. While maintenance is on (<c>server.errorPages</c>) a request a site would answer gets the server's 503 page.
/// A request path that could mean another host (<c>//x</c>, <c>/\x</c>, a backslash or a control character, also after one percent-decoding) is never redirected.
/// </summary>
public static partial class SiteServing
{
    /// <summary>Sent on every response of a site: no script, styles and images from the site, frames of two video hosts, forms to itself.</summary>
    public const string Csp =
        "default-src 'none'; img-src 'self' data: https:; font-src 'self'; style-src 'self'; frame-src https://www.youtube-nocookie.com https://player.vimeo.com; form-action 'self'; base-uri 'none'; frame-ancestors 'self'";

    [GeneratedRegex(@"^/(api|ws|qd)(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();

    [GeneratedRegex(@"^/[^/\\\u0000-\u001f\u007f]")]
    private static partial Regex SafeLocation();

    [GeneratedRegex(@"[\\\u0000-\u001f\u007f]")]
    private static partial Regex Hostile();

    [GeneratedRegex(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Absolute();

    /// <summary>The host name of a <c>Host</c> header value: lower case, no port, no brackets of an IPv6 literal.</summary>
    public static string HostnameOf(string? value) => QdHostPolicy.Hostname(value);

    /// <summary>
    /// An internal redirect target must stay on this server: <c>/</c> or one <c>/</c> followed by a character that is not <c>/</c>, <c>\</c> or a control character.
    /// A browser reads <c>//host</c> and <c>/\host</c> as another host, so such a Location is never sent.
    /// </summary>
    public static bool IsSafeInternalLocation(string location) => location == "/" || SafeLocation().IsMatch(location);

    /// <summary>A request path that is never redirected: after one percent-decoding it starts with <c>//</c> or <c>/\</c>, or it holds a backslash or a control character (raw or decoded); an undecodable path is unsafe.</summary>
    public static bool IsUnsafeRequestPath(string path)
    {
        string decoded;
        try
        {
            decoded = DecodeStrict(path);
        }
        catch (FormatException)
        {
            return true;
        }
        foreach (var p in new[] { path, decoded })
            if (p.StartsWith("//", StringComparison.Ordinal) || p.StartsWith("/\\", StringComparison.Ordinal) || Hostile().IsMatch(p)) return true;
        return false;
    }

    /// <summary><c>decodeURIComponent</c>: throws <see cref="FormatException"/> for a bad escape or bytes that are not UTF-8.</summary>
    private static string DecodeStrict(string value)
    {
        if (value.IndexOf('%') < 0) return value;
        var bytes = new List<byte>(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            if (value[i] == '%')
            {
                if (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])) throw new FormatException("bad escape");
                bytes.Add(Convert.ToByte(value.Substring(i + 1, 2), 16));
                i += 3;
                continue;
            }
            var start = i;
            while (i < value.Length && value[i] != '%') i++;
            bytes.AddRange(Encoding.UTF8.GetBytes(value.Substring(start, i - start)));
        }
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes.ToArray());
        }
        catch (ArgumentException)
        {
            throw new FormatException("not UTF-8");
        }
    }

    /// <summary>The site of a request: among the sites whose prefix matches, one that lists the host wins over one with no hosts, then the longest prefix.</summary>
    public static RoutingEntry? PickSite(IReadOnlyList<RoutingEntry> table, string host, string path) =>
        table.Where(s => (s.PathPrefix == "" || path == s.PathPrefix || path.StartsWith(s.PathPrefix + "/", StringComparison.Ordinal)) && (s.Hosts.Count == 0 || s.Hosts.Contains(host)))
            .OrderByDescending(s => s.Hosts.Count > 0).ThenByDescending(s => s.PathPrefix.Length).FirstOrDefault();

    private static void BaseHeaders(HttpResponse response, string cacheControl)
    {
        response.Headers.ContentSecurityPolicy = Csp;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        response.Headers.CacheControl = cacheControl;
    }

    /// <summary>The path and query of the request as the client sent them (escaped), without the path base.</summary>
    private static (string Path, string Search) RawTarget(HttpContext context)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!string.IsNullOrEmpty(raw) && raw[0] == '/')
        {
            var q = raw.IndexOf('?');
            var hash = raw.IndexOf('#');
            var path = q >= 0 ? raw[..q] : hash >= 0 ? raw[..hash] : raw;
            var search = q >= 0 ? (hash > q ? raw[q..hash] : raw[q..]) : "";
            var pathBase = context.Request.PathBase.Value ?? "";
            return (pathBase.Length > 0 && path.StartsWith(pathBase, StringComparison.Ordinal) ? path[pathBase.Length..] : path, search);
        }
        var p = context.Request.Path.ToUriComponent();
        return (p.Length == 0 ? "/" : p, context.Request.QueryString.Value ?? "");
    }

    /// <summary>
    /// The host name the request was made to, as the host application sees it. This middleware runs first in the pipeline (before the host's own <c>UseForwardedHeaders</c>),
    /// so <c>Request.Host</c> is still the connection's: when the host configured the forwarded headers with <c>X-Forwarded-Host</c> (the options the server's host gate reads too),
    /// the framework's own forwarded-headers middleware is run on a copy of the request (known proxies, forward limit and all), so a forged <c>X-Forwarded-Host</c> from an
    /// untrusted client, or on a host that did not enable it, is ignored exactly as there. The request itself is not changed.
    /// </summary>
    internal static async Task<string?> ResolveHostAsync(HttpContext context)
    {
        var request = context.Request;
        var options = context.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<ForwardedHeadersOptions>>();
        if (options == null || !options.Value.ForwardedHeaders.HasFlag(Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost) || !request.Headers.ContainsKey("X-Forwarded-Host"))
            return request.Host.Value;
        var copy = new DefaultHttpContext();
        copy.Request.Host = request.Host;
        copy.Request.Scheme = request.Scheme;
        copy.Connection.RemoteIpAddress = context.Connection.RemoteIpAddress;
        foreach (var name in new[] { "X-Forwarded-Host", "X-Forwarded-For", "X-Forwarded-Proto" })
            if (request.Headers.TryGetValue(name, out var values)) copy.Request.Headers[name] = values;
        var loggers = context.RequestServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>() ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        await new Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware(_ => Task.CompletedTask, loggers, options).Invoke(copy);
        return copy.Request.Host.Value;
    }

    /// <summary>The middleware: serves the request, or calls <paramref name="next"/> for what is not a site's.</summary>
    public static async Task HandleAsync(HttpContext context, Func<Task> next)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            await next();
            return;
        }
        var (path, search) = RawTarget(context);
        if (Reserved().IsMatch(path) || Reserved().IsMatch(request.Path.Value ?? ""))
        {
            await next();
            return;
        }
        // A host name the server does not answer is refused by its own guard, which runs after this one
        if (QdHostPolicy.IsRefused(context))
        {
            await next();
            return;
        }
        var service = context.RequestServices.GetService<SiteService>();
        if (service == null)
        {
            await next();
            return;
        }
        var ct = context.RequestAborted;
        var host = HostnameOf(await ResolveHostAsync(context));
        var site = PickSite(await service.RoutingTableAsync(ct), host, path);
        if (site == null)
        {
            await next();
            return;
        }
        var response = context.Response;
        // Maintenance: every site answers the server's 503 page (the Console, the API and the sockets are reserved above)
        var pages = service.Options.ErrorPages?.Invoke();
        if (pages?.IsMaintenance == true)
        {
            await pages.RenderAsync(context, Qodalis.Server.ErrorPages.QdErrorPageStatus.Maintenance);
            return;
        }
        var maxAge = $"public, max-age={service.CacheSeconds}";
        var unsafePath = IsUnsafeRequestPath(path) || IsUnsafeRequestPath(request.Path.Value ?? "");
        if (!unsafePath && path.Length > 1 && path.EndsWith('/'))
        {
            var trimmed = path.TrimEnd('/');
            var location = $"{(trimmed.Length == 0 ? "/" : trimmed)}{search}";
            if (IsSafeInternalLocation(location))
            {
                BaseHeaders(response, maxAge);
                Redirect(response, location);
                return;
            }
        }
        var rel = path[site.PathPrefix.Length..];
        if (rel.Length == 0) rel = "/";
        // an item page's own file (<parent path>/[key]) is a template: it is never sent as it is
        var file = unsafePath || rel.EndsWith("/[key]", StringComparison.Ordinal) ? null : await service.Store.GetVersionFileAsync(site.ActiveVersionId, rel, ct);
        if (file != null && RegionCollections(file) is { } fileCollections)
        {
            await SendFilledAsync(context, service, site, file, fileCollections, null, path + search, maxAge);
            return;
        }
        if (file != null)
        {
            BaseHeaders(response, rel.StartsWith("/assets/", StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : maxAge);
            response.Headers.ETag = file.Etag;
            if (request.Headers.IfNoneMatch.ToString() == file.Etag && file.Status == 200)
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            await Write(response, file.Status == 0 ? 200 : file.Status, TypeOf(file), file.Content, HttpMethods.IsHead(request.Method), ct);
            return;
        }
        var redirect = unsafePath ? null : await service.Store.FindRedirectAsync(site.SiteId, rel, ct);
        if (redirect != null)
        {
            var internalTarget = redirect.ToPath.StartsWith('/');
            var location = internalTarget ? site.PathPrefix + redirect.ToPath : redirect.ToPath;
            if (internalTarget ? IsSafeInternalLocation(location) : Absolute().IsMatch(location))
            {
                BaseHeaders(response, maxAge);
                Redirect(response, location);
                return;
            }
        }
        if (!unsafePath)
        {
            // an item page: <parent path>/<key>, filled with the row of that key (the order is file, static child, redirect, item, 404)
            var slash = rel.LastIndexOf('/');
            var key = rel[(slash + 1)..];
            var template = slash >= 0 && SiteData.IsSiteKey(key) ? await service.Store.GetVersionFileAsync(site.ActiveVersionId, $"{rel[..slash]}/[key]", ct) : null;
            if (template != null && RegionCollections(template) is { } templateCollections)
            {
                await SendFilledAsync(context, service, site, template, templateCollections, key, path + search, maxAge);
                return;
            }
        }
        // A root site without hosts hands the request on: a route of the host or another plugin may serve it. What nobody serves comes back through
        // NotFoundOwner (the server's not-found handler, after every route), which answers with this site's 404 page
        if (site.PathPrefix == "" && site.Hosts.Count == 0 && pages != null)
        {
            await next();
            return;
        }
        await SendNotFoundAsync(context, service, site, maxAge);
    }

    private static async Task SendNotFoundAsync(HttpContext context, SiteService service, RoutingEntry site, string cacheControl)
    {
        var notFound = await service.Store.GetVersionFileAsync(site.ActiveVersionId, "/404", context.RequestAborted);
        BaseHeaders(context.Response, cacheControl);
        await Write(context.Response, StatusCodes.Status404NotFound, "text/html; charset=utf-8", notFound?.Content ?? "Not found", HttpMethods.IsHead(context.Request.Method), context.RequestAborted);
    }

    /// <summary>
    /// Registered with <see cref="Qodalis.Server.ErrorPages.QdErrorPages.AddNotFoundOwner"/>: runs after every route of the server for a request nobody answered. A live site at the root
    /// without hosts answers its own 404 page for every address except <c>/api</c>, <c>/ws</c> and <c>/qd</c>; true when it did.
    /// </summary>
    public static Func<HttpContext, Task<bool>> NotFoundOwner(SiteService service) => async context =>
    {
        var request = context.Request;
        if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) || Reserved().IsMatch(request.Path.Value ?? "")) return false;
        var (path, _) = RawTarget(context);
        var site = PickSite(await service.RoutingTableAsync(context.RequestAborted), HostnameOf(await ResolveHostAsync(context)), path);
        if (site == null || site.PathPrefix != "" || site.Hosts.Count > 0) return false;
        await SendNotFoundAsync(context, service, site, $"public, max-age={service.CacheSeconds}");
        return true;
    };

    private static string TypeOf(VersionFileRecord file) =>
        (file.ContentType.StartsWith("text/", StringComparison.Ordinal) || file.ContentType.StartsWith("application/xml", StringComparison.Ordinal))
        && !file.ContentType.Contains("charset", StringComparison.OrdinalIgnoreCase)
            ? $"{file.ContentType}; charset=utf-8"
            : file.ContentType;

    private static void Redirect(HttpResponse response, string location)
    {
        response.StatusCode = StatusCodes.Status301MovedPermanently;
        response.Headers.Location = SiteLocation.Encode(location);
    }

    private static async Task Write(HttpResponse response, int status, string contentType, string content, bool head, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength = bytes.Length;
        if (!head) await response.Body.WriteAsync(bytes, ct);
    }

    /// <summary>Adds the serving middleware first in the pipeline, whatever order the host calls its own in.</summary>
    internal sealed class StartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) => HandleAsync(context, nextMiddleware));
            next(app);
        };
    }
}
