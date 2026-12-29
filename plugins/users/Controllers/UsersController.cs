using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Controllers;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;

namespace Qodalis.Server.Plugin.Users.Controllers;

/// <summary>
/// Users resource: CRUD, effective permissions, password change and verification.
/// </summary>
[Route("api/v1/qd/users")]
public class UsersController : UsersControllerBase
{
    private readonly UsersService _users;
    private readonly AuthService _auth;
    private readonly IpRateLimiter _limiter;

    public UsersController(UsersService users, AuthService auth, IpRateLimiter limiter)
    {
        _users = users;
        _auth = auth;
        _limiter = limiter;
    }

    /// <summary>List users (<c>?query=&amp;skip=&amp;take=</c>). Requires <c>users:read</c>.</summary>
    [HttpGet]
    [UsersPermission(UsersPermissions.UsersRead)]
    public async Task<IActionResult> GetAll([FromQuery] string? query, [FromQuery] int? skip, [FromQuery] int? take, [FromQuery] string? q, [FromQuery] string? group, [FromQuery] string? disabled)
    {
        if (!QdListPage.TryRead(QdListPage.QueryOf(this), out var page, out var size, out var bad))
            return bad ?? JsonOk(await _users.ListUsersAsync(query, skip, take));
        // paged: `q` over login and email, `group`, `disabled`; ordered by login
        if (!string.IsNullOrEmpty(disabled) && disabled != "true" && disabled != "false") throw UsersApiException.BadRequest("disabled must be true or false");
        var all = (await _users.ListUsersAsync(null, null, null))
            .Where(u => QdListPage.Matches(q ?? query, [u.Name, u.Email, .. u.Groups])
                && (string.IsNullOrEmpty(group) || u.Groups.Contains(group, StringComparer.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(disabled) || u.Disabled == (disabled == "true")))
            .OrderBy(u => QdListPage.Key(u.Name), StringComparer.Ordinal).ToList();
        var result = QdListPage.Of(all, page, size);
        return JsonOk(new { items = result.Items, total = result.Total });
    }

    /// <summary>The numbers of the users page: users, groups and live sessions. Requires <c>users:read</c>.</summary>
    [HttpGet("stats")]
    [UsersPermission(UsersPermissions.UsersRead)]
    public async Task<IActionResult> GetStats() => JsonOk(await _users.GetStatsAsync());

    /// <summary>Get a user by id or name. Requires <c>users:read</c> or self.</summary>
    [HttpGet("{idOrName}")]
    public async Task<IActionResult> Get([FromRoute] string idOrName) =>
        JsonOk(await ResolveReadableUserAsync(idOrName));

    /// <summary>Effective permissions of a user. Requires <c>users:read</c> or self.</summary>
    [HttpGet("{idOrName}/permissions")]
    public async Task<IActionResult> GetPermissions([FromRoute] string idOrName) =>
        JsonOk(await _users.GetUserPermissionsAsync(await ResolveReadableUserAsync(idOrName)));

    /// <summary>Create a user. Requires <c>users:create</c>.</summary>
    [HttpPost]
    [UsersPermission(UsersPermissions.UsersCreate)]
    [UsersStoreWrite(UsersStores.Users)]
    public async Task<IActionResult> Create([FromBody] CreateUserDto dto) =>
        Json(201, await _users.CreateUserAsync(dto, Auth));

    /// <summary>Update a user. Requires <c>users:update</c>; self may change only email and data.</summary>
    [HttpPut("{idOrName}")]
    [UsersStoreWrite(UsersStores.Users)]
    public async Task<IActionResult> Update([FromRoute] string idOrName, [FromBody] UpdateUserDto dto) =>
        JsonOk(await _users.UpdateUserAsync(idOrName, dto, Auth));

    /// <summary>Delete a user (cascades credentials and sessions). Requires <c>users:delete</c>.</summary>
    [HttpDelete("{idOrName}")]
    [UsersStoreWrite(UsersStores.Users)]
    [UsersPermission(UsersPermissions.UsersDelete)]
    public async Task<IActionResult> Delete([FromRoute] string idOrName)
    {
        await _users.DeleteUserAsync(idOrName, Auth);
        return NoContent();
    }

    /// <summary>Change a password. Self (with current password) or <c>users:update</c>; never with an API token (403).</summary>
    [HttpPut("{idOrName}/password")]
    [UsersStoreWrite(UsersStores.Users)]
    [UsersCredentialEndpoint]
    [UsersAllowPasswordChangeRequired]
    public async Task<IActionResult> ChangePassword([FromRoute] string idOrName, [FromBody] PasswordChangeRequest request)
    {
        var caller = Auth;
        if (caller.ApiToken != null)
            throw UsersApiException.Forbidden(AuthService.ApiTokensCannotChangePasswordsMessage);
        var target = await _users.FindUserAsync(idOrName);
        if (target != null && caller.IsSelf(target))
            _limiter.Acquire(HttpContext);
        await _users.ChangePasswordAsync(idOrName, request, caller);
        return NoContent();
    }

    /// <summary>
    /// Verify a user's password → <c>{ valid }</c>. Self or <c>users:update</c>.
    /// Failures count toward lockout and are audited.
    /// </summary>
    [HttpPost("{idOrName}/verify-password")]
    [UsersCredentialEndpoint]
    public async Task<IActionResult> VerifyPassword([FromRoute] string idOrName, [FromBody] VerifyPasswordRequest request)
    {
        var caller = Auth;
        var target = await _users.FindUserAsync(idOrName);
        var privileged = caller.Can(UsersPermissions.UsersUpdate);
        if (target == null)
            throw privileged ? UsersApiException.NotFound("user not found") : Denied(UsersPermissions.UsersUpdate);
        if (!privileged && !caller.IsSelf(target))
            throw Denied(UsersPermissions.UsersUpdate);
        if (string.IsNullOrEmpty(request.Password))
            throw UsersApiException.BadRequest("password is required");
        if (request.Password.Length > _auth.Options.MaxPasswordLength)
            throw UsersApiException.BadRequest("password is too long");

        _limiter.Acquire(HttpContext);
        var valid = await _auth.VerifyPasswordWithLockoutAsync(target, request.Password, caller.User.Name, caller.User.Id);
        return JsonOk(new VerifyResponse { Valid = valid });
    }

    private async Task<User> ResolveReadableUserAsync(string idOrName)
    {
        var caller = Auth;
        var privileged = caller.Can(UsersPermissions.UsersRead);
        var user = await _users.FindUserAsync(idOrName);
        if (user == null)
            throw privileged ? UsersApiException.NotFound("user not found") : Denied(UsersPermissions.UsersRead);
        if (!privileged && !caller.IsSelf(user))
            throw Denied(UsersPermissions.UsersRead);
        return user;
    }
}
