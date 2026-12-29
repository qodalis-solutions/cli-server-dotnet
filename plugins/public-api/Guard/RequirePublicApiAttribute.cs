using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Http;
using Qodalis.Server.Plugin.Users.Authorization;
using Qodalis.Server.Plugin.Users.Models;

namespace Qodalis.Server.Plugin.PublicApi;

/// <summary>
/// Guards a host MVC controller or action as a public API route: a <c>host</c> token, the permission and the caller's
/// quota (see <see cref="PublicApiEndpointExtensions.RequirePublicApi{TBuilder}"/>).
/// <code>[RequirePublicApi("rates:read")]</code>
/// On a controller and on its action both apply: every permission is checked and the request is counted once.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class RequirePublicApiAttribute : Attribute, IAsyncAuthorizationFilter, IAsyncResourceFilter, IQdAuthorizeMetadata
{
    public RequirePublicApiAttribute() { }

    public RequirePublicApiAttribute(string permission) => Permission = permission;

    /// <summary>Required permission; null means any host token.</summary>
    public string? Permission { get; }

    /// <summary>Always true: only <c>host</c> tokens reach a public API route.</summary>
    public bool HostTokenOnly => true;

    /// <summary>
    /// Seconds the answer of a GET or HEAD is kept in the server's cache (namespace <c>public-api</c>); 0 (default): not cached. The cache sits after every guard on the
    /// route (all authorization filters have run), so a hit is served to a valid, counted token only: each hit counts in the quota like any request. By default the entry is the
    /// token's own (its id is part of the key; see <see cref="CacheShared"/>); a request without a token id, or with a <c>Cookie</c>, is never cached.
    /// <code>[RequirePublicApi("rates:read", CacheSeconds = 60, CacheTags = ["rates"])]</code>
    /// </summary>
    public int CacheSeconds { get; set; }

    /// <summary>Tags of the cached answers, to drop them with <c>IQdCache.Namespace("public-api").DeleteByTagAsync</c> or <c>InvalidateOn</c>.</summary>
    public string[] CacheTags { get; set; } = [];

    /// <summary>True: every token with this permission shares one entry per URL (an answer that does not depend on the caller). Default false: one entry per token.</summary>
    public bool CacheShared { get; set; }

    private QdResponseCacheFilter? _cache;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (CacheSeconds <= 0)
        {
            await next();
            return;
        }
        var filter = _cache ??= new QdResponseCacheFilter(context.HttpContext.RequestServices.GetRequiredService<IQdCache>().Namespace("public-api"), new QdResponseCacheOptions
        {
            Ttl = CacheSeconds,
            Tags = CacheTags,
            AfterGuard = true,
            Bypass = http => http.GetQdCaller()?.TokenId is null,
            Scope = CacheShared ? null : http => $"token:{http.GetQdCaller()?.TokenId}",
        });
        await filter.OnResourceExecutionAsync(context, next);
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var failure = await PublicApiGuardRunner.CheckAsync(context.HttpContext, Permission);
        if (failure is { } f)
            context.Result = f.Status == StatusCodes.Status499ClientClosedRequest
                ? new StatusCodeResult(f.Status)
                : new JsonResult(new ErrorResponse(f.Error)) { StatusCode = f.Status };
    }
}
