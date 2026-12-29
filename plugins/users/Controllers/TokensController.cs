using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Controllers;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Plugin.Users.Controllers;

/// <summary>
/// API tokens resource (long-lived, revocable bearer tokens for MCP clients, CI and scripts):
/// <list type="bullet">
/// <item><c>GET    /tokens</c> — own tokens (<c>?all=true</c> with <c>tokens:read</c>: every user's)</item>
/// <item><c>POST   /tokens</c> — create (session only) → 201 <c>{ token, apiToken }</c>; the token is shown once</item>
/// <item><c>DELETE /tokens/{id}</c> — revoke (owner or <c>tokens:revoke</c>; otherwise 404) → 204</item>
/// </list>
/// Token creation answers 501 when an external auth adapter is configured (no sessions, no bearer tokens).
/// </summary>
[Route("api/v1/qd/tokens")]
public class TokensController : UsersControllerBase
{
    private readonly AuthService _auth;
    private readonly IUserStore _userStore;
    private readonly IApiTokenUsageProvider? _usage;
    private readonly ILogger<TokensController> _logger;

    public TokensController(AuthService auth, IUserStore userStore, ILogger<TokensController> logger,
        IApiTokenUsageProvider? usage = null)
    {
        _auth = auth;
        _userStore = userStore;
        _logger = logger;
        _usage = usage;
    }

    /// <summary>List the caller's tokens, or every user's tokens with <c>?all=true</c> (<c>tokens:read</c>).</summary>
    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] string? all, [FromQuery] string? q, [FromQuery] string? user)
    {
        var paged = QdListPage.TryRead(QdListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var caller = Auth;
        if (all != null && all != "true" && all != "false")
            throw UsersApiException.BadRequest("all must be true or false");
        var listAll = all == "true";
        // R1: an account without server access sees its own tokens only
        if (listAll && LacksServerAccess) throw ServerAccessDenied();
        if (listAll && !caller.Can(UsersPermissions.TokensRead))
            throw Denied(UsersPermissions.TokensRead);

        var tokens = await _auth.ListApiTokensAsync(listAll ? null : caller.User.Id);
        var names = new Dictionary<string, string> { [caller.User.Id] = caller.User.Name };
        foreach (var t in tokens)
        {
            if (!names.ContainsKey(t.UserId))
                names[t.UserId] = (await _userStore.GetUserAsync(t.UserId))?.Name ?? t.UserId;
        }
        var views = tokens.Select(t => AuthService.ToApiTokenView(t, names[t.UserId])).ToList();
        if (!paged)
        {
            await ApiTokenUsageViews.AddUsageAsync(_usage, views, _logger, HttpContext.RequestAborted);
            return JsonOk(views);
        }
        // paged: `q` over name and user, `user` (id or name); newest first; usage only for the page
        var found = views
            .Where(v => (string.IsNullOrEmpty(user) || v.UserId == user || string.Equals(v.UserName, user, StringComparison.OrdinalIgnoreCase)) && QdListPage.Matches(q, v.Name, v.UserName))
            .OrderByDescending(v => v.CreatedAt).ToList();
        var result = QdListPage.Of(found, page, size);
        var pageViews = result.Items.ToList();
        await ApiTokenUsageViews.AddUsageAsync(_usage, pageViews, _logger, HttpContext.RequestAborted);
        return JsonOk(new { items = pageViews, total = result.Total });
    }

    /// <summary>Create a token for the caller. Requires a session (403 with an API token).</summary>
    [HttpPost]
    [UsersCredentialEndpoint(ApiTokens = true)]
    public async Task<IActionResult> Create([FromBody] CreateApiTokenRequest request)
    {
        var caller = Auth;
        var (token, apiToken) = await _auth.CreateApiTokenAsync(caller, request);
        return Json(201, new CreateApiTokenResponse
        {
            Token = token,
            ApiToken = AuthService.ToApiTokenView(apiToken, caller.User.Name),
        });
    }

    /// <summary>Revoke a token: the owner, or a caller with <c>tokens:revoke</c>.</summary>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Revoke([FromRoute] string id)
    {
        var caller = Auth;
        if (LacksServerAccess)
        {
            // R1: only its own tokens, whatever tokens:revoke it holds
            var any = (await _auth.ListApiTokensAsync(null)).FirstOrDefault(t => t.Id == id);
            if (any != null && any.UserId != caller.User.Id) throw ServerAccessDenied();
            await _auth.RevokeApiTokenAsync(caller, id, canRevokeAny: false);
            return NoContent();
        }
        await _auth.RevokeApiTokenAsync(caller, id, caller.Can(UsersPermissions.TokensRevoke));
        return NoContent();
    }

    /// <summary>The users plugin's ServerAccessPermission is on and this caller does not hold it (self-service routes only).</summary>
    private bool LacksServerAccess =>
        HttpContext.Items.TryGetValue(Qodalis.Server.Security.QdServerAccess.ItemKey, out var access) && access is false;

    private static UsersApiException ServerAccessDenied() =>
        new(403, Qodalis.Server.Security.QdServerAccess.Message, Qodalis.Server.Security.QdServerAccess.Code);
}
