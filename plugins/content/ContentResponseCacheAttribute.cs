using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Http;

namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// Keeps the public GET answers in the server's cache (namespace <c>content</c>, for the <c>cacheSeconds</c> setting; tags <c>content:articles</c> and
/// <c>content:article:&lt;slug&gt;</c>), never for a request with credentials (the response cache's rule). The comments of a site that identifies its readers
/// through the commenter hook differ per reader, so they are left out then. Every change drops the answers (<c>content:changed</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class ContentResponseCacheAttribute : Attribute, IFilterFactory
{
    public bool IsReusable => true;

    public IFilterMetadata CreateInstance(IServiceProvider services)
    {
        var options = services.GetRequiredService<ContentOptions>();
        return new QdResponseCacheFilter(services.GetRequiredService<IQdCache>().Namespace("content"), new QdResponseCacheOptions
        {
            TtlFor = () => options.MaxAgeSeconds,
            Tags = [ContentCacheTags.Articles],
            TagsFor = http => http.Request.RouteValues.TryGetValue("slug", out var raw) && raw is string slug ? [$"content:article:{slug}"] : [],
            Bypass = http => options.CommenterHook != null && (http.Request.Path.Value ?? "").EndsWith("/comments", StringComparison.Ordinal),
        });
    }
}
