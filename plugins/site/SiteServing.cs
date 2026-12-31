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

    /// <summary>What every file of a theme or a block pack is sent with (spec "How the servers send theme and pack files").</summary>
    public const string ThemeFileCsp = "sandbox; default-src 'none'; style-src 'unsafe-inline'";

    /// <summary>
    /// The policy of a page that runs theme or pack scripts (spec "Safety of theme scripts"): the scripts only from their exact addresses, the page in a sandbox without <c>allow-same-origin</c> (so it has an origin of its
    /// own, and cannot read the Console's storage or cookies). Origins are written out because <c>'self'</c> is unreliable in a sandboxed page.
    /// </summary>
    public static string ScriptPageCsp(string origin, string prefix, IEnumerable<string> scripts, IEnumerable<string>? routes = null)
    {
        var assets = $"{origin}{prefix}/assets/";
        return string.Join("; ", [
            "default-src 'none'",
            $"script-src {string.Join(' ', scripts.Select(a => origin + a))}",
            $"style-src {assets}",
            "img-src 'self' data: https:",
            $"font-src {origin}",
            $"connect-src {string.Join(' ', new[] { $"{origin}/api/qd/site/public/" }.Concat((routes ?? []).Select(r => origin + r)))}",
            "media-src 'self' https:",
            "form-action 'self'",
            "frame-ancestors 'self'",
            "base-uri 'none'",
            "sandbox allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-top-navigation-by-user-activation",
        ]);
    }

    /// <summary>The policy of a page that runs only trusted scripts (the engine's forms file, a pack's, a bundled theme's): no sandbox, the scripts only from their exact addresses and the outside hosts named.</summary>
    public static string TrustedPageCsp(IEnumerable<string> scripts, IReadOnlyList<string> hosts, (string Origin, IReadOnlyList<string> Routes)? narrow = null)
    {
        var outside = hosts.Select(h => $"https://{h}").ToList();
        // `'self'` only where a script that needs it runs (the owner's, a trusted theme's); the engine's and the packs' reach the public routes of the site and the pack's own
        var connect = narrow is { } n ? string.Join(' ', new[] { $"{n.Origin}/api/qd/site/public/" }.Concat(n.Routes.Select(r => n.Origin + r))) : "'self'";
        return string.Join("; ", [
            "default-src 'none'",
            $"script-src {string.Join(' ', scripts.Concat(outside))}",
            "style-src 'self'",
            $"img-src 'self' data: https: {string.Join(' ', outside)}".Trim(),
            "font-src 'self'",
            $"connect-src {connect} {string.Join(' ', outside)}".Trim(),
            "frame-src https://www.youtube-nocookie.com https://player.vimeo.com",
            "form-action 'self'",
            "base-uri 'none'",
            "frame-ancestors 'self'",
        ]);
    }

    [GeneratedRegex(@"^/(api|ws|qd)(/|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Reserved();

    [GeneratedRegex(@"^/[^/\\\u0000-\u001f\u007f]", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SafeLocation();

    [GeneratedRegex(@"[\\\u0000-\u001f\u007f]", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Hostile();

    [GeneratedRegex(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Absolute();

    /// <summary>The host name of a <c>Host</c> header value: lower case, no port, no brackets of an IPv6 literal.</summary>
    public static string HostnameOf(string? value) => QdHostPolicy.Hostname(value).TrimEnd('.');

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

    private static string EscapeText(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");

    /// <summary>The page of a site in maintenance: the message (escaped), or a default sentence when it is empty.</summary>
    internal static string MaintenancePage(string message) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>Back soon</title></head><body><main style=\"font-family:system-ui,sans-serif;max-width:36rem;margin:20vh auto;padding:0 1rem\"><h1>Back soon</h1><p>"
        + EscapeText(message == "" ? "This site is being updated. Please come back in a few minutes." : message) + "</p></main></body></html>";

    /// <summary>What every file of a version that is not a page is sent with: a sandbox with nothing loadable, whatever the file holds.</summary>
    internal const string NonHtmlCsp = "sandbox; default-src 'none'";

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
    internal static async Task<string?> ResolveHostAsync(HttpContext context) => (await ResolveOriginAsync(context)).Host;

    /// <summary>The scheme and host the request was made to, resolved as <see cref="ResolveHostAsync"/> does (a forged <c>X-Forwarded-*</c> is ignored).</summary>
    internal static async Task<(string Scheme, string? Host)> ResolveOriginAsync(HttpContext context)
    {
        var request = context.Request;
        var options = context.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<ForwardedHeadersOptions>>();
        if (options == null || !options.Value.ForwardedHeaders.HasFlag(Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost) || !request.Headers.ContainsKey("X-Forwarded-Host"))
            return (request.Scheme, request.Host.Value);
        var copy = new DefaultHttpContext();
        copy.Request.Host = request.Host;
        copy.Request.Scheme = request.Scheme;
        copy.Connection.RemoteIpAddress = context.Connection.RemoteIpAddress;
        foreach (var name in new[] { "X-Forwarded-Host", "X-Forwarded-For", "X-Forwarded-Proto" })
            if (request.Headers.TryGetValue(name, out var values)) copy.Request.Headers[name] = values;
        var loggers = context.RequestServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>() ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        await new Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware(_ => Task.CompletedTask, loggers, options).Invoke(copy);
        return (copy.Request.Scheme, copy.Request.Host.Value);
    }

    /// <summary>
    /// Every host the request counts as being made to, the set the gate isolates on: the <c>Host</c> header, every value of <c>X-Forwarded-Host</c> (a comma-separated list, and repeated header lines) and the derived host
    /// (what the forwarded-headers options trust), as plain lower-case names without a port. A header can only add isolation, never take it away; <c>would_lock_out</c> asks the same set.
    /// </summary>
    internal static async Task<List<string>> RequestHostsAsync(HttpContext context)
    {
        var forwarded = context.Request.Headers["X-Forwarded-Host"].SelectMany(v => (v ?? "").Split(','));
        return new[] { context.Request.Host.Value }.Concat(forwarded).Append(await ResolveHostAsync(context))
            .Select(HostnameOf).Where(h => h.Length > 0).Distinct().ToList();
    }

    [GeneratedRegex(@"^/api/qd/site/public/media/([A-Za-z0-9_-]{1,64})/[^/]+\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PublicMedia();

    [GeneratedRegex(@"^/api/qd/site/public/forms/([A-Za-z0-9_-]{1,64})\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PublicForm();

    [GeneratedRegex(@"^/api/qd/site/public/sites/([A-Za-z0-9_-]{1,64})/actions/[A-Za-z0-9_-]{1,32}\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PublicAction();

    /// <summary>
    /// The gate of a site-only host (<c>isolateHost</c>), first in the pipeline. A request whose host (as <see cref="ResolveHostAsync"/> resolves it, lower case, no port, no dot at the end) is a host of a site on a site-only host is
    /// answered only with that host's sites: the pages and built assets (GET and HEAD, handed on to <see cref="HandleAsync"/>), the anonymous public routes of the sites that list the host (an upload, a form, an action) and the public
    /// routes the enabled block packs declare (handed on to the routes), and the 404 of the site for everything else: the Console, the private API, the sockets (an upgrade is never reached), Swagger, other plugins' routes,
    /// the public routes of other sites, every method but GET and HEAD (those get a plain JSON 404). Nothing after this middleware runs for such a request unless it is one of the above.
    /// </summary>
    private const string IsolatedHostItem = "qd.site.isolatedHost";
    private const string SnapshotItem = "qd.site.routingTable";

    public static async Task GateAsync(HttpContext context, Func<Task> next)
    {
        var service = context.RequestServices.GetService<SiteService>();
        if (service == null)
        {
            await next();
            return;
        }
        var ct = context.RequestAborted;
        // one snapshot of the table for the whole request: a change made while it is on its way cannot make two reads disagree
        var table = await service.FullRoutingTableAsync(ct);
        var isolated = SiteService.IsolatedSitesOf(table);
        if (isolated.Count == 0)
        {
            await next();
            return;
        }
        // the Host header, every value of X-Forwarded-Host (a comma-separated list, and repeated header lines) and the derived host (what the forwarded-headers options trust): a header can only add isolation, never take it away
        var candidates = await RequestHostsAsync(context);
        var host = candidates.FirstOrDefault(h => isolated.Any(e => e.Hosts.Contains(h)));
        if (host == null)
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
        // the page lookup that follows uses the same host as the gate
        context.Items[IsolatedHostItem] = host;
        context.Items[SnapshotItem] = table;
        var sites = SiteService.SitesOfHost(table, host);
        var path = context.Request.Path.Value ?? "";
        if (await IsPublicRouteOfAsync(service, path, sites, ct))
        {
            await next();
            return;
        }
        var (rawPath, _) = RawTarget(context);
        var live = sites.Where(e => e.ActiveVersionId != "").ToList();
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) && !Reserved().IsMatch(rawPath) && !Reserved().IsMatch(path) && PickSite(live, host, rawPath) != null)
        {
            await next();
            return;
        }
        // the site's own 404: the one of the site the request would have been for, else the first site of the host
        var owner = PickSite(live, host, rawPath) ?? sites.FirstOrDefault(e => e.IsolateHost) ?? sites[0];
        await SendIsolatedNotFoundAsync(context, service, owner);
    }

    /// <summary>Whether the path is a public route a site of the host owns: its upload, its form, its action, or a route an enabled block pack declares.</summary>
    private static async Task<bool> IsPublicRouteOfAsync(SiteService service, string path, IReadOnlyList<RoutingEntry> sites, CancellationToken ct)
    {
        if (!path.StartsWith(SiteConstants.PublicPrefix + "/", StringComparison.Ordinal))
            return PackRoute(service, path);
        string? siteId;
        if (PublicMedia().Match(path) is { Success: true } media) siteId = (await service.Store.GetMediaAsync(media.Groups[1].Value, ct))?.SiteId;
        else if (PublicForm().Match(path) is { Success: true } form) siteId = (await service.Store.GetFormAsync(form.Groups[1].Value, ct))?.SiteId;
        else if (PublicAction().Match(path) is { Success: true } action) siteId = action.Groups[1].Value;
        else return PackRoute(service, path);
        return siteId != null && sites.Any(e => e.SiteId == siteId);
    }

    /// <summary>A public route an enabled block pack declares: the exact address, or any address under one that ends in <c>/</c>.</summary>
    private static bool PackRoute(SiteService service, string path) =>
        path.StartsWith("/api/qd/", StringComparison.Ordinal) && !path.Contains("/../", StringComparison.Ordinal)
        && service.Blocks.EnabledRoutes().Any(r => r == path || (r.EndsWith('/') && path.StartsWith(r, StringComparison.Ordinal)));

    /// <summary>The 404 page of a site (its built <c>/404</c>, or a plain word without a live version) for a request the site-only host does not serve; not counted as a broken link, never cached.</summary>
    private static async Task SendIsolatedNotFoundAsync(HttpContext context, SiteService service, RoutingEntry site)
    {
        var notFound = site.ActiveVersionId == "" ? null : await service.Store.GetVersionFileAsync(site.ActiveVersionId, "/404", context.RequestAborted);
        BaseHeaders(context.Response, "no-store");
        // the answer depends on which host the request was for (the Host header and every forwarded one): a cache in front must not keep it for another
        context.Response.Headers.Append("Vary", "Host, X-Forwarded-Host");
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            // every other method: the plain JSON 404 (the page is for a visitor's GET)
            await Write(context.Response, StatusCodes.Status404NotFound, "application/json; charset=utf-8", """{"error":"not found","code":"not_found"}""", false, context.RequestAborted);
            return;
        }
        if (notFound != null) await ApplyPagePolicyAsync(context, service, site, notFound.Content);
        await Write(context.Response, StatusCodes.Status404NotFound, "text/html; charset=utf-8", notFound?.Content ?? "Not found", HttpMethods.IsHead(context.Request.Method), context.RequestAborted);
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
        var host = context.Items[IsolatedHostItem] as string ?? HostnameOf(await ResolveHostAsync(context));
        // on a site-only host the page lookup uses the snapshot the gate decided from
        var live = context.Items[SnapshotItem] is IReadOnlyList<RoutingEntry> snapshot ? snapshot.Where(e => e.ActiveVersionId != "").ToList() : await service.RoutingTableAsync(ct);
        var site = PickSite(live, host, path);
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
        // This site is in maintenance (a person or a flow set it): every address of it answers 503 with its message
        if (site.Maintenance != null)
        {
            BaseHeaders(response, "no-store");
            response.Headers.RetryAfter = "300";
            await Write(response, StatusCodes.Status503ServiceUnavailable, "text/html; charset=utf-8", MaintenancePage(site.Maintenance), HttpMethods.IsHead(request.Method), ct);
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
        var themeFile = file != null && SiteService.ThemeAsset.IsMatch(rel);
        // only a page (text/html by its path, never by what was stored) is filled and sent with the page policy
        var isPage = SiteService.ImpliedContentType(rel) == "text/html";
        // and the engine's own sitemap (it lists the items of a collection through a region), sent as any other file that is not a page
        if (file != null && file.Encoding != "base64" && !themeFile && (isPage || rel == SiteService.SitemapPath) && RegionCollections(file) is { } fileCollections)
        {
            await SendFilledAsync(context, service, site, file, fileCollections, null, path + search, maxAge);
            return;
        }
        if (file != null)
        {
            BaseHeaders(response, themeFile || SiteService.SiteStylesheet.IsMatch(rel) ? "public, max-age=31536000, immutable" : maxAge);
            // A file a theme or a plugin brought (an SVG above all) never runs anything, whatever the checks missed: sandboxed, nothing loadable, never sniffed
            if (isPage)
            {
                // the policy of a page is decided now, from the scripts it links and the current settings (a change of themeScripts needs no new publish)
                await ApplyPagePolicyAsync(context, service, site, file.Content);
            }
            else response.Headers.ContentSecurityPolicy = themeFile ? ThemeFileCsp : NonHtmlCsp;
            response.Headers.ETag = file.Etag;
            if (request.Headers.IfNoneMatch.ToString() == file.Etag && file.Status == 200)
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            // fonts, pictures and scripts of a theme are read by a sandboxed page, which has no origin: they carry no credentials
            if (themeFile) response.Headers.AccessControlAllowOrigin = "*";
            if (file.Encoding == "base64") await WriteBytes(response, file.Status == 0 ? 200 : file.Status, TypeOf(file), Convert.FromBase64String(file.Content), HttpMethods.IsHead(request.Method), ct);
            else await Write(response, file.Status == 0 ? 200 : file.Status, TypeOf(file), file.Content, HttpMethods.IsHead(request.Method), ct);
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

    /// <summary>The policy of a page that is not a plain stored file (the 404 page, a filled list or item page): decided as for any page, from the scripts the body links.</summary>
    internal static async Task ApplyPagePolicyAsync(HttpContext context, SiteService service, RoutingEntry site, string html)
    {
        var origin = await RequestOriginAsync(context, site.Hosts, site.BaseUrl, "");
        if (await service.PagePolicyAsync(site, site.ActiveVersionId, html, origin) is { } policy) context.Response.Headers.ContentSecurityPolicy = policy;
    }

    /// <summary>A name or an address literal with an optional port: the only shape of <c>Host</c> that is ever written into a policy.</summary>
    [GeneratedRegex(@"^(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*|\[[0-9A-Fa-f:.]{2,45}\])(?::[0-9]{1,5})?\z", RegexOptions.CultureInvariant, 200)]
    internal static partial Regex PlainHost();

    [GeneratedRegex(@":[0-9]{1,5}\z", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PortSuffix();

    /// <summary>
    /// <see cref="RequestOrigin"/> for a request, from the scheme and host the request was made to as <see cref="ResolveOriginAsync"/> resolves them (a forged <c>X-Forwarded-Host</c> is ignored).
    /// </summary>
    internal static async Task<string> RequestOriginAsync(HttpContext context, IReadOnlyList<string> hosts, string? baseUrl, string fallback)
    {
        var (scheme, host) = await ResolveOriginAsync(context);
        return RequestOrigin(scheme, host, hosts, baseUrl, fallback);
    }

    /// <summary>
    /// The origin (<c>scheme://host[:port]</c>) a page, a preview or the address check names in its policy, from the request (port of Node's <c>requestOrigin</c>): only a plain host (a name or address literal with an
    /// optional port, checked by pattern) is taken from the <c>Host</c> header, and when the site has hosts only one of them (any host when the site has none and no base address). Anything else (<c>a.com; script-src *</c>, or
    /// a host that is not the site's) is replaced by the site's own address: its base address, else its first host, else <paramref name="fallback"/> ("" for a page: the sandboxed page then loads no script rather than one
    /// from a stranger's address).
    /// </summary>
    internal static string RequestOrigin(string? requestScheme, string? hostHeader, IReadOnlyList<string> hosts, string? baseUrl, string fallback)
    {
        var scheme = string.Equals(requestScheme, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        var host = hostHeader ?? "";
        var own = hosts.Count == 0
            ? string.IsNullOrEmpty(baseUrl)
            : hosts.Any(h => string.Equals(h, PortSuffix().Replace(host, ""), StringComparison.OrdinalIgnoreCase));
        if (own && PlainHost().IsMatch(host)) return $"{scheme}://{host}";
        if (!string.IsNullOrEmpty(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
        {
            var authority = u.Host + (u.IsDefaultPort ? "" : ":" + u.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (PlainHost().IsMatch(authority)) return $"{u.Scheme}://{authority}";
        }
        return hosts.Count > 0 && PlainHost().IsMatch(hosts[0]) ? $"{scheme}://{hosts[0].ToLowerInvariant()}" : fallback;
    }

    private static async Task SendNotFoundAsync(HttpContext context, SiteService service, RoutingEntry site, string cacheControl)
    {
        var notFound = await service.Store.GetVersionFileAsync(site.ActiveVersionId, "/404", context.RequestAborted);
        // sampled, never awaited by the visitor: the event is for "tell me about broken links"
        if (HttpMethods.IsGet(context.Request.Method)) _ = service.ReportNotFoundAsync(site.SiteId, context.Request.Path.Value ?? "", context.Request.Headers.Referer.ToString());
        BaseHeaders(context.Response, cacheControl);
        if (notFound != null) await ApplyPagePolicyAsync(context, service, site, notFound.Content);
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

    /// <summary>The Content-Type a file of a version is sent as: the one its path implies (a fixed table: a page, <c>.css</c>, <c>.xml</c>, <c>.txt</c> and the built assets), never the type the upload or the store holds and never sniffed; a path the table does not know is <c>application/octet-stream</c>.</summary>
    private static string TypeOf(VersionFileRecord file) =>
        SiteService.ImpliedContentType(file.Path) is null ? "application/octet-stream" : SiteService.StoredContentType(file.Path, "");

    private static void Redirect(HttpResponse response, string location)
    {
        response.StatusCode = StatusCodes.Status301MovedPermanently;
        response.Headers.Location = SiteLocation.Encode(location);
    }

    private static Task Write(HttpResponse response, int status, string contentType, string content, bool head, CancellationToken ct) =>
        WriteBytes(response, status, contentType, Encoding.UTF8.GetBytes(content), head, ct);

    private static async Task WriteBytes(HttpResponse response, int status, string contentType, byte[] bytes, bool head, CancellationToken ct)
    {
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
            app.Use((context, nextMiddleware) => GateAsync(context, nextMiddleware));
            app.Use((context, nextMiddleware) => HandleAsync(context, nextMiddleware));
            next(app);
        };
    }
}
