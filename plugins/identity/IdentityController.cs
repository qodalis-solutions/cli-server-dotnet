using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Users.Authorization;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Identity;

/// <summary>
/// The routes under <c>/api/v1/qd/identity</c>: <c>GET /providers</c>, <c>GET /{provider}/start</c> and <c>GET /{provider}/callback</c>
/// (public), and for signed-in callers <c>GET /links</c>, <c>POST /link-intents</c>, <c>DELETE /links/{provider}</c>, and for
/// administrators <c>GET /users/{id}/links</c> and <c>DELETE /users/{id}/links/{provider}</c>. Errors are <c>{ "error", "code" }</c>.
/// </summary>
[Route("api/v1/qd/identity")]
[IdentityActive]
public sealed class IdentityController(IdentityService service, IUserStore userStore, ILogger<IdentityController> logger) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static JsonResult Result(int status, object? body) => new(body, Json) { StatusCode = status };
    private static JsonResult Error(int status, string code, string message) => Result(status, new { error = message, code });

    private void NoStore() => Response.Headers.CacheControl = "no-store";

    private async Task<IActionResult> Guarded(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (IdentityApiException ex)
        {
            return Error(ex.Status, ex.Code, ex.Message);
        }
        catch (UsersApiException ex)
        {
            return Error(ex.StatusCode, ex.Code ?? (ex.StatusCode switch { 401 => "unauthorized", 403 => "forbidden", >= 500 => "internal_error", _ => "bad_request" }), ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("[identity] unhandled error: {Failure}", QdLogSafe.Failure(ex));
            return Error(500, "internal_error", "internal server error");
        }
    }

    /// <summary>The signed-in caller (a session or an API token); a failure carries a code.</summary>
    private async Task<(UsersAuthContext? Auth, IActionResult? Failure)> SignedInAsync(string? permission = null)
    {
        var failure = await QdAuthorization.CheckAsync(HttpContext, permission);
        if (failure is { } f)
        {
            var code = f.Status switch { 401 => "unauthorized", 403 => "forbidden", >= 500 => "internal_error", _ => "bad_request" };
            return (null, Error(f.Status, code, f.Error));
        }
        var auth = HttpContext.GetUsersAuth()!;
        // Host tokens belong to the host's own routes, never to the CLI's
        if (auth.IsHostToken) return (null, Error(403, "forbidden", AuthService.HostTokensCannotUseQdRoutesMessage));
        return (auth, null);
    }

    /// <summary>A session only: an API token (any kind, any scope) never changes sign-in methods.</summary>
    private async Task<(UsersAuthContext? Auth, IActionResult? Failure)> SessionAsync()
    {
        var (auth, failure) = await SignedInAsync();
        if (failure != null) return (null, failure);
        return auth!.ApiToken != null ? (null, Error(403, "forbidden", "API tokens cannot change sign-in methods")) : (auth, null);
    }

    /// <summary>The body as text (at most <paramref name="max"/> bytes, by Content-Length and by the bytes read); an empty or whitespace body is <c>{}</c>.</summary>
    private async Task<(string Body, bool TooLarge)> ReadBodyAsync(int max)
    {
        if (Request.ContentLength > max) return ("", true);
        using var ms = new MemoryStream();
        var buffer = new byte[1024];
        int n;
        while ((n = await Request.Body.ReadAsync(buffer)) > 0)
        {
            ms.Write(buffer, 0, n);
            if (ms.Length > max) return ("", true);
        }
        var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return (string.IsNullOrWhiteSpace(text) ? "{}" : text, false);
    }

    [HttpGet("providers")]
    public IActionResult Providers()
    {
        NoStore();
        return Result(200, service.PublicInfo());
    }

    [HttpGet("links")]
    public Task<IActionResult> Links() => Guarded(async () =>
    {
        var (auth, failure) = await SignedInAsync();
        if (failure != null) return failure;
        NoStore();
        return Result(200, await service.LinksViewAsync(auth!.User.Id));
    });

    [HttpPost("link-intents")]
    public Task<IActionResult> LinkIntents() => Guarded(async () =>
    {
        var (auth, failure) = await SessionAsync();
        if (failure != null) return failure;
        var (body, tooLarge) = await ReadBodyAsync(4096);
        if (tooLarge) return Error(413, "payload_too_large", "request body too large");
        string? provider;
        try
        {
            using var doc = JsonDocument.Parse(body);
            provider = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }
        catch (JsonException)
        {
            return Error(400, "bad_request", "invalid JSON body");
        }
        if (!IdentityProviders.IsValidId(provider)) return Error(400, "invalid_provider", "provider is required");
        if (service.Usable(provider) == null) return Error(404, "unknown_provider", "unknown provider");
        NoStore();
        var (intent, expiresIn) = service.CreateIntent(auth!.User.Id, provider!);
        return Result(200, new { intent, expiresIn });
    });

    [HttpPost("links/confirm")]
    public Task<IActionResult> Confirm() => Guarded(async () =>
    {
        var (auth, failure) = await SessionAsync();
        if (failure != null) return failure;
        var (body, tooLarge) = await ReadBodyAsync(8192);
        if (tooLarge) return Error(413, "payload_too_large", "request body too large");
        string? code;
        try
        {
            using var doc = JsonDocument.Parse(body);
            code = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        }
        catch (JsonException)
        {
            return Error(400, "bad_request", "invalid JSON body");
        }
        NoStore();
        return Result(200, new { link = await service.ConfirmLinkAsync(HttpContext, auth!.User.Id, auth.User.Name, code) });
    });

    [HttpDelete("links/{provider}")]
    public Task<IActionResult> Unlink(string provider) => Guarded(async () =>
    {
        var (auth, failure) = await SessionAsync();
        if (failure != null) return failure;
        await service.UnlinkAsync(auth!.User.Id, provider, auth.User.Name, auth.User.Id, true, Ip());
        return NoContent();
    });

    private async Task<(UsersAuthContext? Auth, User? User, IActionResult? Failure)> TargetAsync(string id, string permission)
    {
        var (auth, failure) = await SignedInAsync();
        if (failure != null) return (null, null, failure);
        if (!auth!.Can(permission)) return (null, null, Error(403, "forbidden", $"forbidden: missing permission {permission}"));
        var user = await userStore.GetUserAsync(id);
        return user == null ? (null, null, Error(404, "user_not_found", "user not found")) : (auth, user, null);
    }

    [HttpGet("users/{id}/links")]
    public Task<IActionResult> UserLinks(string id) => Guarded(async () =>
    {
        var (_, user, failure) = await TargetAsync(id, UsersPermissions.UsersRead);
        if (failure != null) return failure;
        NoStore();
        return Result(200, await service.LinksViewAsync(user!.Id));
    });

    [HttpDelete("users/{id}/links/{provider}")]
    public Task<IActionResult> UnlinkUser(string id, string provider) => Guarded(async () =>
    {
        var (auth, user, failure) = await TargetAsync(id, UsersPermissions.UsersUpdate);
        if (failure != null) return failure;
        // On your own account this is the own unlink: a session only, and the last sign-in method stays
        var own = user!.Id == auth!.User.Id;
        if (own && auth.ApiToken != null) return Error(403, "forbidden", "API tokens cannot change sign-in methods");
        await service.EnsureCanActOnAsync(auth.User.Id, auth.Permissions, user);
        await service.UnlinkAsync(user.Id, provider, auth.User.Name, auth.User.Id, own, Ip());
        return NoContent();
    });

    [HttpGet("{provider}/start")]
    public Task<IActionResult> Start(string provider) => Guarded(async () =>
    {
        var result = await service.StartAsync(HttpContext, provider);
        NoStore();
        Response.Headers.Append("Set-Cookie", result.SetCookie);
        return Redirect302(result.Location);
    });

    [HttpGet("{provider}/callback")]
    public async Task<IActionResult> Callback(string provider)
    {
        IdentityCallbackResult result;
        try
        {
            result = await service.CallbackAsync(HttpContext, provider);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("[identity] the callback failed: {Failure}", QdLogSafe.Failure(ex));
            result = new IdentityCallbackResult(IdentityReturnTo.WithQuery(IdentityReturnTo.Default, ("identityError", IdentityErrorCodes.ProviderError)), service.ClearCookieHeader(HttpContext));
        }
        NoStore();
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.Append("Set-Cookie", result.ClearCookie);
        return Redirect302(result.Location);
    }

    private string? Ip() => HttpContext.RequestServices.GetService(typeof(IpRateLimiter)) is IpRateLimiter limiter ? limiter.ClientIp(HttpContext) : null;

    private IActionResult Redirect302(string location)
    {
        Response.StatusCode = StatusCodes.Status302Found;
        // A header value is ASCII (Kestrel throws otherwise); the encoding is applied here for every redirect, and a bad value never throws out of the handler
        try
        {
            Response.Headers.Location = IdentityReturnTo.AsciiOnly(location);
        }
        catch (Exception ex)
        {
            logger.LogError("[identity] the redirect address was refused: {Failure}", QdLogSafe.Failure(ex));
            Response.Headers.Location = IdentityReturnTo.WithQuery(IdentityReturnTo.Default, ("identityError", IdentityErrorCodes.ProviderError));
        }
        return new EmptyResult();
    }
}

/// <summary>Answers 404 to every identity route while the plugin is not active (see <see cref="IdentityService.Active"/>).</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class IdentityActiveAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (context.HttpContext.RequestServices.GetService(typeof(IdentityService)) is IdentityService { Active: false })
        {
            context.Result = new NotFoundResult();
            return;
        }
        await next();
    }
}
