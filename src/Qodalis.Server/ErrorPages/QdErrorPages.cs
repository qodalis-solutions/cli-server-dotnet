using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.ErrorPages;

/// <summary>
/// The plugin service <c>server.errorPages</c> (<see cref="Name"/>): the server's own pages (404, 403, 500, 503). The admin plugin plugs its settings in
/// (<see cref="Custom"/>, <see cref="Maintenance"/>, <see cref="ServerName"/>, <see cref="HomeUrl"/>); a plugin that owns an address (the site plugin) adds a
/// <see cref="NotFound"/> owner that answers an unmatched request before the server's page.
/// </summary>
public sealed class QdErrorPages
{
    /// <summary>The name the service is shared under.</summary>
    public const string Name = "server.errorPages";

    private readonly Func<string?> _appName;
    private readonly List<Func<HttpContext, Task<bool>>> _owners = [];

    /// <summary>Creates the service; <paramref name="appName"/> is the name the pages show when nothing else names the server.</summary>
    public QdErrorPages(Func<string?> appName) => _appName = appName;

    /// <summary>A customized page for a kind (the setting, else the builder's), or null for the built-in one.</summary>
    public Func<QdErrorPageStatus, string?>? Custom { get; set; }

    /// <summary>Whether maintenance is on.</summary>
    public Func<bool>? Maintenance { get; set; }

    /// <summary>The name shown on the pages (null: the app name).</summary>
    public Func<string?>? ServerName { get; set; }

    /// <summary>The start address a page links to (default <c>/</c>).</summary>
    public Func<HttpContext, Task<string>>? HomeUrl { get; set; }

    /// <summary>
    /// Plugins that own an address answer an unmatched request before the server's page: true when they did (the response is finished). Run after every route of the
    /// server, in the order added.
    /// </summary>
    public void AddNotFoundOwner(Func<HttpContext, Task<bool>> owner)
    {
        lock (_owners) _owners.Add(owner);
    }

    /// <summary>The owners, in the order added.</summary>
    public IReadOnlyList<Func<HttpContext, Task<bool>>> NotFound
    {
        get
        {
            lock (_owners) return [.. _owners];
        }
    }

    /// <summary>The reason a customized page is refused on save, or null when it is fine.</summary>
    public string? Refusal(object? html) => QdErrorPageText.Refusal(html);

    /// <summary>The built-in page of a kind in the language an <c>Accept-Language</c> value (or a language code) picks, tokens still in it.</summary>
    public string DefaultPage(QdErrorPageStatus status, string? language = null) => QdErrorPageText.DefaultPage(status, QdErrorPageText.PickLanguage(language));

    /// <summary>Whether maintenance is on now.</summary>
    public bool IsMaintenance => Maintenance?.Invoke() == true;

    /// <summary>Writes the page of a kind to the response.</summary>
    public async Task RenderAsync(HttpContext context, QdErrorPageStatus status)
    {
        var home = "/";
        try
        {
            if (HomeUrl != null) home = await HomeUrl(context);
        }
        catch (Exception)
        {
            home = "/";
        }
        string? configured = null;
        try
        {
            configured = ServerName?.Invoke();
        }
        catch (Exception)
        {
            // a failing name falls back to the app name
        }
        var name = (configured ?? _appName() ?? "").Trim();
        if (name.Length == 0) name = "Qodalis Server";
        var raw = context.Request.PathBase.Add(context.Request.Path).Value;
        var path = string.IsNullOrEmpty(raw) ? "/" : raw;
        if (path.Length > 500) path = path[..500];
        var html = Custom?.Invoke(status);
        if (string.IsNullOrWhiteSpace(html)) html = QdErrorPageText.DefaultPage(status, QdErrorPageText.PickLanguage(context.Request.Headers.AcceptLanguage.ToString()));
        var body = QdErrorPageText.Fill(html, path, (int)status, name, home);
        var response = context.Response;
        if (response.HasStarted) return;
        response.StatusCode = (int)status;
        response.ContentType = "text/html; charset=utf-8";
        var headers = response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = QdErrorPageText.Csp;
        headers["Referrer-Policy"] = "no-referrer";
        headers.Vary = "Accept, Accept-Language";
        headers.Remove("Content-Disposition");
        headers.Remove("ETag");
        if (status == QdErrorPageStatus.Maintenance) headers.RetryAfter = QdErrorPageText.MaintenanceRetryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var bytes = Encoding.UTF8.GetBytes(body);
        response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}

/// <summary>
/// What answers a request no route took and an error no handler took: the server's own page for a browser (<c>GET</c>/<c>HEAD</c> accepting <c>text/html</c>, outside
/// <c>/api</c> and <c>/ws</c>), the framework's answer otherwise; under <c>/api</c> and <c>/ws</c> always JSON (404 <c>not_found</c>, 500 <c>internal</c>, no detail). It wraps the whole
/// pipeline (a startup filter), so it runs after every route, also those mapped later. Order for an unmatched request: the plugins that own an address
/// (<see cref="QdErrorPages.NotFound"/>), maintenance (503), the 404 page.
/// </summary>
internal sealed class QdErrorPagesStartupFilter : IStartupFilter
{
    private static readonly System.Text.RegularExpressions.Regex Reserved = new(@"^/(api|ws|qd)(/|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    private static async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var pages = context.RequestServices.GetService<QdErrorPages>();
        try
        {
            await next();
        }
        catch (Exception ex) when (pages != null && !context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested && ex is not OperationCanceledException
            && ex is not Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            // The detail goes to the log once, never to the client
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Request").LogError("request failed: {Error}", Qodalis.Server.Secrets.QdLogSafe.Failure(ex));
            await AnswerErrorAsync(context, pages);
            return;
        }
        if (pages == null || context.Response.HasStarted) return;
        if (context.Response.StatusCode == StatusCodes.Status404NotFound && context.GetEndpoint() == null && context.Response.ContentLength == null && context.Response.ContentType == null)
            await AnswerNotFoundAsync(context, pages);
    }

    private static async Task AnswerErrorAsync(HttpContext context, QdErrorPages pages)
    {
        var request = context.Request;
        if (QdErrorPageText.IsApiPath(request.Path.Value))
        {
            await WriteJsonAsync(context, StatusCodes.Status500InternalServerError, """{"error":"Internal server error","code":"internal"}""");
            return;
        }
        if (QdErrorPageText.WantsHtmlPage(request.Method, request.Headers.Accept.ToString()))
        {
            await pages.RenderAsync(context, QdErrorPageStatus.ServerError);
            return;
        }
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    }

    private static async Task AnswerNotFoundAsync(HttpContext context, QdErrorPages pages)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        // Under /api and /ws an unknown path is JSON for every method, never a page
        if (QdErrorPageText.IsApiPath(path))
        {
            await WriteJsonAsync(context, StatusCodes.Status404NotFound, """{"error":"Not found","code":"not_found"}""");
            return;
        }
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return;
        if (!Reserved.IsMatch(path))
        {
            if (pages.IsMaintenance)
            {
                await pages.RenderAsync(context, QdErrorPageStatus.Maintenance);
                return;
            }
            foreach (var owner in pages.NotFound)
            {
                if (await owner(context) || context.Response.HasStarted) return;
            }
        }
        if (QdErrorPageText.WantsHtmlPage(request.Method, request.Headers.Accept.ToString()))
            await pages.RenderAsync(context, QdErrorPageStatus.NotFound);
    }

    /// <summary>Writes a JSON answer (no body for <c>HEAD</c>).</summary>
    internal static async Task WriteJsonAsync(HttpContext context, int status, string json)
    {
        var response = context.Response;
        if (response.HasStarted) return;
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}
