using Microsoft.AspNetCore.Http;
using Qodalis.Cli.Abstractions.Http;

namespace Qodalis.Cli.Http;

/// <summary>What <see cref="CliHttpCacheExtensions.SendCachedAsync"/> sets on the response.</summary>
public sealed record CliSendCachedOptions(string CacheControl, string? ETag = null, DateTimeOffset? LastModified = null, string? Vary = null);

/// <summary>The HTTP caching helpers on ASP.NET (contract section 12).</summary>
public static class CliHttpCacheExtensions
{
    /// <summary>True when the request's validators say the client has the current representation (<see cref="CliHttpCache.NotModified"/>).</summary>
    public static bool IsNotModified(this HttpRequest request, CliValidators validators) =>
        CliHttpCache.NotModified(name => request.Headers.TryGetValue(name, out var v) && v.Count > 0 ? string.Join(',', v.ToArray()) : null, validators);

    /// <summary>
    /// Sets <c>ETag</c>, <c>Last-Modified</c>, <c>Cache-Control</c> and <c>Vary</c>; answers 304 without a body to a matching conditional GET or HEAD, else calls
    /// <paramref name="send"/>. Answers true when it sent the 304.
    /// </summary>
    public static async Task<bool> SendCachedAsync(this HttpContext context, CliSendCachedOptions options, Func<Task> send)
    {
        var response = context.Response;
        if (!string.IsNullOrEmpty(options.ETag)) response.Headers.ETag = options.ETag;
        if (options.LastModified is { } modified) response.Headers.LastModified = DateTimeOffset.FromUnixTimeSeconds(modified.ToUnixTimeSeconds()).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        response.Headers.CacheControl = options.CacheControl;
        if (!string.IsNullOrEmpty(options.Vary)) response.Headers.Vary = options.Vary;
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) && context.Request.IsNotModified(new CliValidators(options.ETag, options.LastModified)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }
        await send();
        return false;
    }
}
