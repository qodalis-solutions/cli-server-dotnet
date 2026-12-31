using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Site;

/// <summary>Answers a <see cref="SiteException"/> with its status and <c>{ "error", "code", "field"?, ...extra }</c>; a store conflict as 409 <c>conflict</c>.</summary>
internal sealed class SiteErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var result = SiteHttp.ErrorResult(context.Exception);
        if (result == null) return;
        context.Result = result;
        context.ExceptionHandled = true;
    }
}

/// <summary>
/// The controllers read their bodies themselves (bounded, and a build upload or a file before any form parsing): MVC's form value providers would read and buffer a form or
/// multipart body before the action runs, so they are taken out for these controllers.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class SiteRawBodyAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var factories = context.ValueProviderFactories;
        for (var i = factories.Count - 1; i >= 0; i--)
            if (factories[i] is Microsoft.AspNetCore.Mvc.ModelBinding.FormValueProviderFactory or Microsoft.AspNetCore.Mvc.ModelBinding.FormFileValueProviderFactory or Microsoft.AspNetCore.Mvc.ModelBinding.JQueryFormValueProviderFactory)
                factories.RemoveAt(i);
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}

/// <summary>What the admin and the public controllers share: the caller of a request, the JSON an answer is written as and the bounded body readers.</summary>
internal static class SiteHttp
{
    private static readonly System.Text.Json.JsonSerializerOptions Out = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The caller of the request: the signed-in user with their permissions, or (a server without sign-in) one who may do everything.</summary>
    public static SiteCaller CallerOf(Microsoft.AspNetCore.Http.HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress?.ToString();
        return http.GetQdPrincipal() is { } principal
            ? new SiteCaller { Name = principal.UserName, UserId = principal.UserId, SignedIn = true, Can = principal.Can, Ip = ip, Explorer = SiteCaller.ExplorerOf(principal.UserId, principal.UserName, principal.Can, ip) }
            : new SiteCaller { Can = _ => true, Ip = ip };
    }

    /// <summary>The caller of a terminal command or an MCP tool.</summary>
    public static SiteCaller CallerOf(QdPrincipal? principal) =>
        principal == null ? SiteCaller.System : new SiteCaller { Name = principal.UserName, UserId = principal.UserId, SignedIn = true, Can = principal.Can, Explorer = SiteCaller.ExplorerOf(principal.UserId, principal.UserName, principal.Can, null) };

    /// <summary>Whether the server trusts a proxy's <c>X-Forwarded-*</c> headers (forwarded-header processing set the connection's address from them).</summary>
    public static bool TrustsProxy(Microsoft.AspNetCore.Http.HttpContext http) =>
        http.RequestServices.GetService(typeof(Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>)) is Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions> o
        && o.Value.KnownProxies.Count + o.Value.KnownNetworks.Count > 0 && (o.Value.ForwardedHeaders & Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor) != 0;

    public static ContentResult Json(System.Text.Json.Nodes.JsonNode? node, int status = 200) =>
        new() { Content = node?.ToJsonString(Out) ?? "null", ContentType = "application/json; charset=utf-8", StatusCode = status };

    public static IActionResult? ErrorResult(Exception ex) => ex switch
    {
        SiteException site => Json(site.ToJson(), site.Status),
        SiteRevisionConflictException or SiteStoreConflictException =>
            Json(new System.Text.Json.Nodes.JsonObject { ["error"] = "the same record was created or changed at the same moment; try again", ["code"] = "conflict" }, 409),
        _ => null,
    };

    /// <summary>The query as the service reads it: the first value of each name.</summary>
    public static Dictionary<string, string?> Query(Microsoft.AspNetCore.Http.IQueryCollection query) =>
        query.ToDictionary(p => p.Key, p => p.Value.Count > 0 ? (string?)p.Value[0] : null, StringComparer.Ordinal);

    /// <summary>Reads at most <paramref name="limit"/> bytes of the body; more is 413 <c>too_large</c>.</summary>
    public static async Task<byte[]> ReadBodyAsync(Microsoft.AspNetCore.Http.HttpRequest request, long limit, CancellationToken ct)
    {
        if (request.ContentLength > limit) throw new SiteException("the body is too large", 413, null, "too_large");
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit) throw new SiteException("the body is too large", 413, null, "too_large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>The JSON body of a request: an empty body, or one that is not JSON by its type, is <c>{}</c> (as Node's body parser); invalid JSON is 400.</summary>
    public static async Task<System.Text.Json.Nodes.JsonNode?> ReadJsonAsync(Microsoft.AspNetCore.Http.HttpRequest request, long limit, CancellationToken ct)
    {
        var bytes = await ReadBodyAsync(request, limit, ct);
        var type = request.ContentType ?? "";
        if (bytes.Length == 0 || !type.Contains("json", StringComparison.OrdinalIgnoreCase)) return new System.Text.Json.Nodes.JsonObject();
        try
        {
            var node = SiteDocuments.Parse(System.Text.Encoding.UTF8.GetString(bytes));
            // as a strict body parser: only an object or an array is a body
            if (node is not (System.Text.Json.Nodes.JsonObject or System.Text.Json.Nodes.JsonArray)) throw new System.Text.Json.JsonException("not an object");
            return node;
        }
        catch (System.Text.Json.JsonException)
        {
            throw new SiteException("the body is not valid JSON", 400, null, "invalid");
        }
    }
}
